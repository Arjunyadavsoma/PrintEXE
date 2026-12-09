namespace PrintShopCompanion.Infrastructure.Connection;

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Infrastructure.Storage;

/// <summary>
/// Durable record of IN-FLIGHT remote commands (contract §7). The GET that
/// fetches a command flips it requested → delivered server-side — if the
/// process then crashes before reporting, the command will never come back
/// through a poll. This journal is the only path to the honest
/// <c>outcome_unknown</c> report on the next startup.
///
/// <para>Crash semantics on <see cref="RecoverOrphansAsync"/>:</para>
/// <list type="bullet">
///  <item>A command left non-terminal by a crash/restart → reported
///  <c>outcome_unknown</c> ("the operator must resolve it; never auto
///  re-executed") — the contract's terminal, never-retry state.</item>
///  <item><c>restart_application</c> with a live restart marker → reported
///  <c>succeeded</c> — the running process after the restart IS the
///  definitive success evidence (contract §8: the post-restart heartbeat
///  is the success signal); the marker is consumed.</item>
/// </list>
///
/// <para>Storage: one JSON file, crash-safe writes (serialize → .tmp in the
/// same directory → backup the old file to .bak → atomic rename). Only
/// non-terminal entries are retained — the journal stays tiny.</para>
/// </summary>
public sealed class CommandJournal
{
    private readonly LocalStorageLayout _layout;
    private readonly ILogger<CommandJournal> _logger;
    private readonly object _lock = new();
    private List<JournalEntry> _entries = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed class JournalEntry
    {
        [JsonPropertyName("commandId")] public string CommandId { get; set; } = "";
        [JsonPropertyName("commandType")] public string CommandType { get; set; } = "";
        [JsonPropertyName("startedAt")] public DateTimeOffset StartedAt { get; set; }
        [JsonPropertyName("terminal")] public bool Terminal { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
    }

    private sealed class JournalFile
    {
        [JsonPropertyName("entries")] public List<JournalEntry> Entries { get; set; } = new();
    }

    public CommandJournal(LocalStorageLayout layout, ILogger<CommandJournal> logger)
    {
        _layout = layout;
        _logger = logger;
        Load();
    }

    private string JournalPath => Path.Combine(_layout.Root, "command-journal.json");
    private string RestartMarkerPath => Path.Combine(_layout.Root, "restart-pending.json");

    // ─── load / save ──────────────────────────────────────────────────────

    private void Load()
    {
        lock (_lock)
        {
            _entries = new List<JournalEntry>();
            try
            {
                if (!File.Exists(JournalPath)) return;
                var doc = JsonSerializer.Deserialize<JournalFile>(File.ReadAllText(JournalPath), Json);
                if (doc?.Entries is { } loaded)
                    _entries = loaded.Where(e => !string.IsNullOrEmpty(e.CommandId)).ToList();
            }
            catch (Exception ex)
            {
                // A corrupt journal never blocks startup — worst case we lose the
                // crash-report trail for commands that were in flight.
                _logger.LogWarning(ex, "Command journal could not be read — starting empty");
                _entries = new List<JournalEntry>();
            }
        }
    }

    private void Save()
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(_layout.Root);
                var doc = new JournalFile { Entries = _entries };
                var json = JsonSerializer.Serialize(doc, Json);
                var tmp = JournalPath + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(JournalPath)) File.Replace(tmp, JournalPath, JournalPath + ".bak");
                else File.Move(tmp, JournalPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Command journal save failed (non-fatal — crash reporting degrades)");
            }
        }
    }

    // ─── marking ──────────────────────────────────────────────────────────

    public Task MarkExecutingAsync(PendingCommand command, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _entries.RemoveAll(e => e.CommandId == command.Id);
            _entries.Add(new JournalEntry
            {
                CommandId = command.Id,
                CommandType = command.CommandType,
                StartedAt = DateTimeOffset.UtcNow,
                Terminal = false,
            });
        }
        Save();
        return Task.CompletedTask;
    }

    public Task MarkTerminalAsync(string commandId, string status, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var entry = _entries.FirstOrDefault(e => e.CommandId == commandId);
            if (entry is null) return Task.CompletedTask;
            entry.Terminal = true;
            entry.Status = status;
            // Retention: terminal entries are pruned — only in-flight ones matter.
            _entries.RemoveAll(e => e.Terminal && e.CommandId == commandId);
        }
        Save();
        return Task.CompletedTask;
    }

    // ─── restart marker (restart_application evidence) ─────────────────────

    public void WriteRestartMarker(string commandId)
    {
        try
        {
            Directory.CreateDirectory(_layout.Root);
            File.WriteAllText(RestartMarkerPath, JsonSerializer.Serialize(new { commandId }, Json));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Restart marker could not be written — the restart will be reported outcome_unknown");
        }
    }

    private string? ConsumeRestartMarker()
    {
        try
        {
            if (!File.Exists(RestartMarkerPath)) return null;
            var raw = File.ReadAllText(RestartMarkerPath);
            File.Delete(RestartMarkerPath);
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("commandId", out var id) ? id.GetString() : null;
        }
        catch { return null; }
    }

    // ─── orphan recovery (startup) ────────────────────────────────────────

    public delegate Task ReportAsync(string commandId, string status, string? result);

    /// <summary>
    /// Called once at startup: every command left non-terminal by the previous
    /// session is reported honestly — <c>outcome_unknown</c> (terminal, never
    /// auto re-executed; the operator resolves it), except a restart_application
    /// whose restart marker is live (that restart SUCCEEDED — we are its evidence).
    /// </summary>
    public async Task RecoverOrphansAsync(ReportAsync reportAsync, CancellationToken ct = default)
    {
        List<JournalEntry> orphans;
        lock (_lock)
        {
            orphans = _entries.Where(e => !e.Terminal).ToList();
        }
        if (orphans.Count == 0) { ConsumeRestartMarker(); return; }

        _logger.LogWarning("{Count} in-flight command(s) from the previous session — reporting outcome_unknown (operator resolution)", orphans.Count);
        var restartCommandId = ConsumeRestartMarker();
        foreach (var orphan in orphans)
        {
            try
            {
                if (orphan.CommandType == "restart_application" && orphan.CommandId == restartCommandId)
                {
                    await reportAsync(orphan.CommandId, "succeeded",
                        "{\"note\":\"process restarted; the post-restart heartbeat is the success evidence\"}");
                    _logger.LogInformation("restart_application {Id} reported succeeded (restart marker was live)", orphan.CommandId);
                }
                else
                {
                    await reportAsync(orphan.CommandId, "outcome_unknown",
                        "{\"note\":\"the process crashed or restarted before the command's result could be confirmed; the operator must resolve it manually\"}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Orphan report for {Id} failed — the server will show it as never re-reported", orphan.CommandId);
            }
        }
        lock (_lock)
        {
            foreach (var orphan in orphans)
                _entries.RemoveAll(e => e.CommandId == orphan.CommandId);
        }
        Save();
    }
}
