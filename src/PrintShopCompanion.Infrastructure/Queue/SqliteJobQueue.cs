namespace PrintShopCompanion.Infrastructure.Queue;

using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;

using PrintShopCompanion.Infrastructure.Storage;

/// <summary>
/// SQLite-backed durable job queue.
///
/// <para><b>Idempotency.</b> <see cref="EnqueueAsync"/> inserts with <c>ON CONFLICT (job_id) DO NOTHING</c>;
/// re-enqueuing a job already on disk returns the original record unchanged. This is the
/// "never print twice" guarantee at the queue layer.</para>
///
/// <para><b>Crash safety.</b> Every status transition is wrapped in a transaction. A job that
/// was dequeued but never marked Printed/Failed stays in the <c>Downloading</c> status;
/// <see cref="ReplayInFlightAsync"/> returns all such jobs to <c>Pending</c> on startup.</para>
///
/// <para><b>Retry.</b> Failed jobs back off exponentially with jitter; <see cref="DequeueAsync"/>
/// will only return a Failed job whose <c>next_attempt_at</c> has passed.</para>
///
/// <para><b>v0.5: SQLCipher encryption.</b> If a <see cref="QueueKeyStore"/> is available,
/// the connection string includes the SQLCipher key so the database is encrypted at rest.
/// If the key store is not available (e.g. Linux without DPAPI), the database opens as
/// plain SQLite. Encryption requires the <c>SQLitePCLRaw.bundle_e_sqlcipher</c> NuGet
/// package to be added to the csproj — without it, the <c>Password=</c> parameter is
/// ignored by plain SQLite and the database is not encrypted.</para>
/// </summary>
    public sealed class SqliteJobQueue : IJobQueue, Core.Contracts.IQueueDiagnostics
    {
    private readonly string _connectionString;
    private readonly ILogger<SqliteJobQueue> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _initialized;

    /// <summary>
    /// Phase F — test-only accessor for the queue DB's connection string. Used
    /// by <c>DurableCommandStoreTests</c> to open a separate connection for the
    /// BUSY-lock test + the completion_at backdate helper. Not intended for
    /// production callers (production code uses <see cref="OpenScopedAsync"/>
    /// or the queue's own methods).
    /// </summary>
    public string ConnectionStringForTests => _connectionString;

    private const string InitSql = """
        CREATE TABLE IF NOT EXISTS jobs (
            job_id              TEXT    PRIMARY KEY,
            shop_id             TEXT    NOT NULL,
            device_id           TEXT    NOT NULL,
            title               TEXT    NOT NULL,
            printer_name        TEXT,
            copies              INTEGER NOT NULL DEFAULT 1,
            page_range          TEXT,
            paper_size          TEXT,
            color               INTEGER,
            color_mode          TEXT,
            duplex              TEXT,
            pdf_url             TEXT,
            local_pdf_path      TEXT,
            pdf_sha256          TEXT,
            status              INTEGER NOT NULL,
            spooler_job_id      INTEGER,
            attempt_count       INTEGER NOT NULL DEFAULT 0,
            last_error          TEXT,
            created_at          TEXT    NOT NULL,
            queued_at           TEXT    NOT NULL,
            updated_at          TEXT    NOT NULL,
            printed_at          TEXT,
            next_attempt_at     TEXT,
            -- v0.5 columns (additive; existing rows get defaults)
            delivery_status     INTEGER NOT NULL DEFAULT 0,
            storage_status      INTEGER NOT NULL DEFAULT 0,
            checksum            TEXT,
            file_size           INTEGER,
            received_at         TEXT,
            cloud_delete_after  TEXT,
            local_delete_after  TEXT,
            delivery_attempt_count INTEGER NOT NULL DEFAULT 0,
            last_delivery_error TEXT,
            original_filename   TEXT,
            order_token          TEXT,
            page_count          INTEGER,
            -- v0.6 columns (decision D-08: operator priority / rush + due time)
            priority            INTEGER NOT NULL DEFAULT 0,
            due_at              TEXT
        );

        CREATE INDEX IF NOT EXISTS ix_jobs_status      ON jobs (status);
        CREATE INDEX IF NOT EXISTS ix_jobs_next_retry  ON jobs (next_attempt_at);
        CREATE INDEX IF NOT EXISTS ix_jobs_delivery    ON jobs (delivery_status);
        CREATE INDEX IF NOT EXISTS ix_jobs_priority    ON jobs (priority);

        CREATE TABLE IF NOT EXISTS schema_version (
            version INTEGER NOT NULL
        );
        INSERT OR IGNORE INTO schema_version (version) VALUES (3);
        """;

    private const string EnqueueSql = """
        INSERT INTO jobs (
            job_id, shop_id, device_id, title, printer_name, copies, page_range,
            paper_size, color, color_mode, duplex, pdf_url, pdf_sha256, local_pdf_path,
            status, spooler_job_id, attempt_count, last_error,
            created_at, queued_at, updated_at, printed_at, next_attempt_at,
            delivery_status, storage_status, checksum, file_size,
            received_at, cloud_delete_after, local_delete_after,
            delivery_attempt_count, last_delivery_error,
            original_filename, order_token, page_count,
            priority, due_at
        ) VALUES (
            @job_id, @shop_id, @device_id, @title, @printer_name, @copies, @page_range,
            @paper_size, @color, @color_mode, @duplex, @pdf_url, @pdf_sha256, @local_pdf_path,
            @status, @spooler_job_id, @attempt_count, @last_error,
            @created_at, @queued_at, @updated_at, @printed_at, @next_attempt_at,
            @delivery_status, @storage_status, @checksum, @file_size,
            @received_at, @cloud_delete_after, @local_delete_after,
            @delivery_attempt_count, @last_delivery_error,
            @original_filename, @order_token, @page_count,
            @priority, @due_at
        )
        ON CONFLICT(job_id) DO UPDATE SET
            pdf_url = COALESCE(excluded.pdf_url, jobs.pdf_url),
            pdf_sha256 = COALESCE(excluded.pdf_sha256, jobs.pdf_sha256),
            title = COALESCE(excluded.title, jobs.title),
            copies = COALESCE(excluded.copies, jobs.copies),
            page_range = COALESCE(excluded.page_range, jobs.page_range),
            paper_size = COALESCE(excluded.paper_size, jobs.paper_size),
            color_mode = COALESCE(excluded.color_mode, jobs.color_mode),
            duplex = COALESCE(excluded.duplex, jobs.duplex),
            updated_at = excluded.updated_at
        WHERE jobs.status = 0;
        """;
        // ^ Guide §8.2: presigned download URLs live 900 s and a fresh one is
        // generated on every poll — the first-sighting URL must not be cached
        // forever. The conflict update refreshes the download coordinates (and
        // customer spec fields) for rows still Pending (0 = JobStatus.Pending),
        // never for jobs already printing/spooled (their metadata is owned by
        // the local pipeline). COALESCE keeps old values when the new sighting
        // omits them.

    public SqliteJobQueue(
        IOptions<StorageOptions> storage,
        LocalStorageLayout layout,
        QueueKeyStore? keyStore,
        ILogger<SqliteJobQueue> logger,
        DatabaseRecoveryState? recoveryState = null)
    {
        // Initialize the SQLCipher native provider BEFORE any connection is opened.
        // Without this call, Microsoft.Data.Sqlite picks the plain e_sqlite3
        // provider and the Password= parameter is silently ignored — the
        // database opens as plain text. This is the most critical v0.5.2 fix.
        SqlCipherInitializer.Initialize(logger);

        var path = storage.Value.QueueDbPath;
        if (string.IsNullOrWhiteSpace(path))
            path = layout.QueueDbPath;

        _dbPath = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };

        // v0.5: SQLCipher encryption. This requires BOTH:
        //   1. SqlCipherInitializer to have loaded the e_sqlcipher native provider
        //   2. QueueKeyStore to provide a DPAPI-protected per-installation key
        //
        // FAIL-CLOSED: if either is missing, we THROW — we do NOT silently
        // fall back to plain SQLite. Plain SQLite would expose job metadata
        // (filenames, printer names, error messages, timestamps) to anyone
        // with file-system access. That is unacceptable in production.
        //
        // On Linux (where DPAPI is unavailable), the QueueKeyStore will throw
        // when it tries to call ProtectedData. We catch that and throw a
        // clear InvalidOperationException explaining the problem.
        //
        // Tests that intentionally use unencrypted SQLite pass keyStore: null
        // AND must be explicitly constructed without the production DI path.
        _isEncrypted = false;
        if (keyStore is not null && SqlCipherInitializer.IsEncryptionAvailable)
        {
            try
            {
                var keyHex = keyStore.GetKeyForConnectionString();
                builder.Password = keyHex;
                _isEncrypted = true;
                logger.LogInformation("SQLCipher encryption enabled for queue.db at {Path}", path);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Failed to generate or load the SQLCipher encryption key. " +
                    "The queue database cannot be opened without encryption. " +
                    "If this is a new installation, delete the queue.db file and restart. " +
                    "If this is an upgrade, verify the queue.key file is not corrupt. " +
                    "See docs/UPGRADE_FROM_V047.md for recovery instructions.", ex);
            }
        }
        else if (keyStore is not null && !SqlCipherInitializer.IsEncryptionAvailable)
        {
            // User-facing first (the App's error dialog shows this text), the
            // developer detail after the "Technical details" marker. The old
            // text led with NuGet package names and Linux test instructions.
            throw new InvalidOperationException(
                "PrintEXE cannot open its encrypted job database: the encryption component (SQLCipher) " +
                "is missing or failed to load in this installation. Please reinstall PrintEXE from the " +
                "official release and start it again. If it still fails after reinstalling, send the log " +
                "folder to support. Technical details: the SQLitePCLRaw.bundle_e_sqlcipher native provider " +
                "was not available for this platform (win-x64 expected), or PRAGMA cipher_version returned " +
                "nothing; see companion.log in the PrintEXE logs folder for the initialization outcome.");
        }
        // If keyStore is null, we're in a test context — proceed without encryption.

        _connectionString = builder.ToString();
        _logger = logger;
        _layout = layout;
        // Phase 9 (F-1 fix): process-wide recovery state (quarantine accounting,
        // repeat guard, UI/diagnostics exposure). Tests may inject their own.
        _recovery = recoveryState ?? new DatabaseRecoveryState();
    }

    /// <summary>Phase 9: recovery state for this queue (DI singleton in production).</summary>
    public DatabaseRecoveryState RecoveryState => _recovery;

    private readonly DatabaseRecoveryState _recovery;

    private readonly string _dbPath;
    private readonly bool _isEncrypted;
    private readonly LocalStorageLayout _layout;
    private const long MinFreeDiskBytes = 256L * 1024 * 1024; // 256 MB minimum free space

    /// <summary>
    /// Open a connection and ensure the schema exists. Called lazily on first use.
    /// Includes crash-safety: if the on-disk DB is corrupt (PRAGMA integrity_check fails),
    /// it is quarantined to <c>queue.db.corrupt-YYYYMMDD</c> and a fresh empty DB is created.
    /// This is the project's "corrupt database recovery strategy".
    ///
    /// <para><b>v0.5.3: migration from v0.4.7.</b> If the old plain SQLite DB
    /// exists at <c>%AppData%\PrintShop\Companion\queue.db</c> and the new
    /// encrypted DB does NOT exist, the old DB is backed up and its rows are
    /// copied into the new encrypted DB. The old file is renamed to
    /// <c>queue.db.v047.bak</c> (NOT deleted — rollback path). A sentinel
    /// file <c>.migrated</c> is written to prevent re-migration.</para>
    /// </summary>
    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _initialized, 1, 0) == 0)
        {
            try
            {
                await EnsureDiskSpaceAsync(ct);

                // v0.5.3: migrate from v0.4.7 if needed (before creating the schema).
                await MigrateFromV047Async(ct);

                await EnsureSchemaOrRecoverAsync(ct);
            }
            catch
            {
                // Phase 9 (Windows CI evidence): a transient failure during
                // initialization (e.g. BUSY while another process holds a write
                // lock) must NOT brick the queue — reset the flag so the NEXT
                // open retries schema creation instead of serving a database
                // with no tables ("no such table" forever until restart).
                Interlocked.Exchange(ref _initialized, 0);
                throw;
            }
        }

        // Phase 0 audit: WAL + busy_timeout + synchronous=NORMAL (see
        // SqliteConnectionPragmas) instead of relying on default rollback
        // journal + zero busy timeout with C#-side retries as the only
        // mitigation.
        // Phase 5: OpenWithPragmasAsync verifies every pragma and DISPOSES
        // the connection if initialization fails — a connection whose FK or
        // busy_timeout could not be applied is never handed back silently.
        return await SqliteConnectionPragmas.OpenWithPragmasAsync(_connectionString, ct);
    }

    /// <summary>
    /// <summary>
    /// Phase F (brief §B) — open a fresh, scoped connection to the queue DB for
    /// a co-located store that owns its own transactions (currently
    /// <see cref="Commands.DurableCommandStore"/>). The caller is responsible
    /// for disposing the connection (use <c>await using</c>) and for managing
    /// its own transactions; SQLite serializes writes via the DB's internal lock.
    ///
    /// <para><b>Why this replaces the Phase 3 <c>ExecuteInConnectionAsync</c>
    /// callback</b>: the brief §B explicitly says "Do not expose a generic
    /// public database connection callback merely for convenience if it permits
    /// unsafe concurrent access. Prefer a narrowly scoped repository API with
    /// explicit transactional operations." A <c>Func&lt;Connection, Task&gt;</c>
    /// callback let any caller run arbitrary SQL on a shared connection with
    /// no transactional contract. <see cref="OpenScopedAsync"/> returns the
    /// raw connection but only to co-located stores in this assembly that own
    /// their transactions; the broad callback is removed.</para>
    /// </summary>
    public async Task<SqliteConnection> OpenScopedAsync(CancellationToken ct)
    {
        return await OpenAsync(ct);
    }

    private async Task EnsureDiskSpaceAsync(CancellationToken ct)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_dbPath)) ?? "C:\\";
            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < MinFreeDiskBytes)
            {
                _logger.LogError(
                    "Disk space on {Root} is below the {Min} byte minimum ({Free} bytes free). " +
                    "Print jobs will not be accepted until space is freed.",
                    root, MinFreeDiskBytes, drive.AvailableFreeSpace);
                throw new IOException($"Insufficient disk space on {root}");
            }
        }
        catch (DriveNotFoundException) { /* network path; skip check */ }
    }

    private async Task EnsureSchemaOrRecoverAsync(CancellationToken ct)
    {
        try
        {
            await using var c = new SqliteConnection(_connectionString);
            await c.OpenAsync(ct);
            await SqliteConnectionPragmas.ApplyToAsync(c, ct);
            await using var integrity = c.CreateCommand();
            integrity.CommandText = "PRAGMA integrity_check;";
            var result = (string?)(await integrity.ExecuteScalarAsync(ct));
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                // Phase 9: classified corruption with a documented recovery
                // policy — quarantine (original file PRESERVED, WAL/SHM sidecars
                // preserved as evidence), journal, account for jobs, guard
                // against repeat recovery attempts on a failing volume.
                _logger.LogError("SQLite integrity_check returned {Result}; classified={Class}; invoking recovery policy",
                    result, DbFailureClass.Corruption);
                await QuarantineAndRecreateAsync(DbFailureClass.Corruption,
                    $"integrity_check returned '{result}'", ct);
                return;
            }

            // Run the CREATE TABLE (creates if not exists, no-op if exists).
            await using var cmd = c.CreateCommand();
            cmd.CommandText = InitSql;
            await cmd.ExecuteNonQueryAsync(ct);

            // v0.5: add new columns to existing v0.4.7 tables (additive ALTER TABLE).
            // These are safe — SQLite ALTER TABLE ADD COLUMN with a DEFAULT is
            // non-destructive. If the column already exists, the ALTER fails
            // with "duplicate column name" which we catch and ignore.
            var v05Columns = new[]
            {
                ("delivery_status", "INTEGER NOT NULL DEFAULT 0"),
                ("storage_status", "INTEGER NOT NULL DEFAULT 0"),
                ("checksum", "TEXT"),
                ("file_size", "INTEGER"),
                ("received_at", "TEXT"),
                ("cloud_delete_after", "TEXT"),
                ("local_delete_after", "TEXT"),
                ("delivery_attempt_count", "INTEGER NOT NULL DEFAULT 0"),
                ("last_delivery_error", "TEXT"),
                ("color_mode", "TEXT"),
                ("original_filename", "TEXT"),
                ("order_token", "TEXT"),
                ("page_count", "INTEGER"),
                // v0.6 (decision D-08): operator priority / rush + due time
                ("priority", "INTEGER NOT NULL DEFAULT 0"),
                ("due_at", "TEXT"),
            };

            foreach (var (col, type) in v05Columns)
            {
                try
                {
                    await using var alterCmd = c.CreateCommand();
                    alterCmd.CommandText = $"ALTER TABLE jobs ADD COLUMN {col} {type};";
                    await alterCmd.ExecuteNonQueryAsync(ct);
                    _logger.LogInformation("Added column {Column} to jobs table", col);
                }
                catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
                {
                    // Column already exists — this is expected on v0.5+ databases.
                }
            }
        }
        catch (SqliteException ex) when (ex.Message.Contains("database disk image is malformed", StringComparison.OrdinalIgnoreCase)
                                       || ex.Message.Contains("file is encrypted", StringComparison.OrdinalIgnoreCase)
                                       || ex.Message.Contains("file is not a database", StringComparison.OrdinalIgnoreCase))
        {
            // Phase 9: classified corruption — same documented recovery policy.
            // 'file is not a database' (SQLITE_NOTADB, 26) is added: a garbage
            // or truncated file fails at PRAGMA time (journal_mode/WAL), long
            // BEFORE integrity_check runs — the corruption-recovery catch MUST
            // see it (test 1 evidence: without it the queue threw instead of
            // recovering). Same class for a WRONG SQLCipher KEY (NOTADB on an
            // encrypted file): the file is quarantined and preserved — never
            // deleted, never decrypted — and the classified failure surfaces
            // to JobProcessor (KeyMismatch/Corruption → no retry).
            _logger.LogError(ex, "SQLite database is corrupt or unreadable (class={Class}); invoking recovery policy",
                DbErrorClassifier.Classify(ex));
            await QuarantineAndRecreateAsync(DbErrorClassifier.Classify(ex), ex.Message, ct);
        }
        catch (SqliteException ex)
        {
            // Phase 9 (Stage 4): other SQLite failures are CLASSIFIED — the
            // caller (queue operation or JobProcessor) decides retry vs stop
            // from the exception; recovery only happens for corruption.
            var cls = DbErrorClassifier.Classify(ex);
            _recovery.MarkFailure(cls);
            _logger.LogError(ex, "Queue database open failed — classified={Class}, consecutive={Count}",
                cls, _recovery.ConsecutiveFailures);
            throw;
        }
    }

    /// <summary>
    /// v0.5.3: Migrate the v0.4.7 plain SQLite queue.db to the new encrypted
    /// SQLCipher queue.db. Steps:
    ///   1. Check if migration is needed (old DB exists, new DB doesn't, sentinel not present)
    ///   2. Prepare migration: rename old DB to queue.db.v047.bak
    ///   3. Create the new encrypted DB + schema
    ///   4. Read all rows from the old DB (plain connection, no password)
    ///   5. Insert rows into the new encrypted DB
    ///   6. Verify row count matches
    ///   7. Write the .migrated sentinel file
    /// If migration fails at any step, the old backup is preserved for manual recovery.
    /// </summary>
    private async Task MigrateFromV047Async(CancellationToken ct)
    {
        if (_layout.IsMigrationComplete()) return;

        string? backupPath;
        try
        {
            backupPath = _layout.PrepareQueueMigration();
        }
        catch (Exception pex)
        {
            // Phase 9 (Windows CI evidence): preparing the migration backup can
            // FAIL on a shared machine (the legacy file or an existing .bak is
            // held open by another instance). Migration is best-effort by
            // design — the app MUST still start; the legacy file is preserved
            // untouched and a fresh encrypted queue is created. Never fatal.
            _logger.LogError(pex, "v0.4.7 migration preparation failed — continuing with a fresh queue; legacy file preserved for manual recovery");
            return;
        }
        if (backupPath is null) return;  // no migration needed

        _logger.LogInformation("Starting v0.4.7 → v0.5 migration: backing up old queue.db to {Backup}", backupPath);

        try
        {
            // Open the OLD plain DB (no password) and read all jobs.
            var oldConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Mode = SqliteOpenMode.ReadOnly,
            }.ToString();

            int oldCount = 0;
            var jobsToMigrate = new List<PrintJobRecord>();

            await using (var oldConn = new SqliteConnection(oldConnStr))
            {
                await oldConn.OpenAsync(ct);
                await using var checkCmd = oldConn.CreateCommand();
                checkCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='jobs';";
                var tableExists = await checkCmd.ExecuteScalarAsync(ct);
                if (tableExists is not null)
                {
                    await using var countCmd = oldConn.CreateCommand();
                    countCmd.CommandText = "SELECT COUNT(*) FROM jobs;";
                    oldCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));

                    await using var selCmd = oldConn.CreateCommand();
                    selCmd.CommandText = "SELECT * FROM jobs ORDER BY queued_at ASC;";
                    await using var reader = await selCmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        try { jobsToMigrate.Add(ReadRecord(reader)); } catch { /* skip bad rows */ }
                    }
                }
            }

            _logger.LogInformation("Migration: read {Count} jobs from v0.4.7 queue.db (reported count: {OldCount})",
                jobsToMigrate.Count, oldCount);

            // The new encrypted DB will be created by EnsureSchemaOrRecoverAsync
            // (called after this method). We just need to make sure the schema
            // exists + insert the migrated rows.
            await using var newConn = new SqliteConnection(_connectionString);
            await newConn.OpenAsync(ct);

            // Create the schema.
            await using var schemaCmd = newConn.CreateCommand();
            schemaCmd.CommandText = InitSql;
            await schemaCmd.ExecuteNonQueryAsync(ct);

            // Insert all migrated jobs.
            int inserted = 0;
            foreach (var job in jobsToMigrate)
            {
                try
                {
                    await EnqueueWithExistingConnectionAsync(newConn, job, ct);
                    inserted++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Migration: failed to insert job {JobId}, skipping", job.JobId);
                }
            }

            // Verify row count.
            await using var verifyCmd = newConn.CreateCommand();
            verifyCmd.CommandText = "SELECT COUNT(*) FROM jobs;";
            var newCount = Convert.ToInt32(await verifyCmd.ExecuteScalarAsync(ct));

            if (newCount != inserted)
            {
                _logger.LogWarning("Migration: row count mismatch — inserted {Inserted}, new DB has {NewCount}. " +
                    "Some jobs may have been skipped (duplicate IDs). The backup is preserved at {Backup}.",
                    inserted, newCount, backupPath);
            }

            _logger.LogInformation("Migration complete: {Inserted} jobs migrated from v0.4.7 to v0.5 encrypted queue.db. " +
                "Backup preserved at {Backup}", inserted, backupPath);

            // Mark migration as complete.
            _layout.MarkMigrationComplete();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Migration from v0.4.7 failed. The backup is preserved at {Backup}. " +
                "The app will start with a fresh empty queue.db. To recover, manually restore the backup.",
                backupPath);
            // Don't rethrow — the app should still start (with an empty queue).
            // The user can manually recover from the backup.
        }
    }

    /// <summary>
    /// Enqueue a job using an existing open connection (no semaphore — caller
    /// must handle concurrency). Used by the migration path.
    /// </summary>
    private async Task EnqueueWithExistingConnectionAsync(SqliteConnection conn, PrintJobRecord job, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO jobs (
                job_id, shop_id, device_id, title, printer_name, copies,
                page_range, paper_size, color, color_mode, duplex,
                pdf_url, pdf_sha256, local_pdf_path, status,
                spooler_job_id, attempt_count, last_error,
                created_at, queued_at, updated_at, printed_at,
                next_attempt_at,
                delivery_status, storage_status, checksum, file_size,
                received_at, cloud_delete_after, local_delete_after,
                delivery_attempt_count, last_delivery_error,
                original_filename, order_token, page_count
            ) VALUES (
                @job_id, @shop_id, @device_id, @title, @printer_name, @copies,
                @page_range, @paper_size, @color, @color_mode, @duplex,
                @pdf_url, @pdf_sha256, @local_pdf_path, @status,
                @spooler_job_id, @attempt_count, @last_error,
                @created_at, @queued_at, @updated_at, @printed_at,
                @next_attempt_at,
                @delivery_status, @storage_status, @checksum, @file_size,
                @received_at, @cloud_delete_after, @local_delete_after,
                @delivery_attempt_count, @last_delivery_error,
                @original_filename, @order_token, @page_count
            );
            """;
        AddParam(cmd, "@job_id", job.JobId);
        AddParam(cmd, "@shop_id", job.ShopId);
        AddParam(cmd, "@device_id", job.DeviceId);
        AddParam(cmd, "@title", job.Title);
        AddParam(cmd, "@printer_name", job.PrinterName);
        AddParam(cmd, "@copies", job.Copies);
        AddParam(cmd, "@page_range", job.PageRange);
        AddParam(cmd, "@paper_size", job.PaperSize);
        AddParam(cmd, "@color", job.Color);
        AddParam(cmd, "@color_mode", job.ColorMode);
        AddParam(cmd, "@duplex", job.Duplex);
        AddParam(cmd, "@pdf_url", job.PdfUrl?.ToString());
        AddParam(cmd, "@pdf_sha256", job.PdfSha256);
        AddParam(cmd, "@local_pdf_path", job.LocalPdfPath);
        AddParam(cmd, "@status", (int)job.Status);
        AddParam(cmd, "@spooler_job_id", job.SpoolerJobId);
        AddParam(cmd, "@attempt_count", job.AttemptCount);
        AddParam(cmd, "@last_error", job.LastError);
        AddParam(cmd, "@created_at", job.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
        AddParam(cmd, "@queued_at", job.QueuedAt.ToString("O", CultureInfo.InvariantCulture));
        AddParam(cmd, "@updated_at", job.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
        AddParam(cmd, "@printed_at", job.PrintedAt?.ToString("O", CultureInfo.InvariantCulture));
        AddParam(cmd, "@next_attempt_at", null);
        AddParam(cmd, "@delivery_status", (int)job.DeliveryStatus);
        AddParam(cmd, "@storage_status", (int)job.StorageStatus);
        AddParam(cmd, "@checksum", job.Checksum);
        AddParam(cmd, "@file_size", job.FileSize);
        AddParam(cmd, "@received_at", job.ReceivedAt?.ToString("O", CultureInfo.InvariantCulture));
        AddParam(cmd, "@cloud_delete_after", job.CloudDeleteAfter?.ToString("O", CultureInfo.InvariantCulture));
        AddParam(cmd, "@local_delete_after", job.LocalDeleteAfter?.ToString("O", CultureInfo.InvariantCulture));
        AddParam(cmd, "@delivery_attempt_count", job.DeliveryAttemptCount);
        AddParam(cmd, "@last_delivery_error", job.LastDeliveryError);
        // v0.5 columns added to the INSERT to match the schema (previously dropped on enqueue).
        AddParam(cmd, "@original_filename", (object?)job.OriginalFilename ?? DBNull.Value);
        AddParam(cmd, "@order_token", (object?)job.OrderToken ?? DBNull.Value);
        AddParam(cmd, "@page_count", (object?)job.PageCount ?? DBNull.Value);
        // v0.6 (decision D-08)
        AddParam(cmd, "@priority", job.Priority);
        AddParam(cmd, "@due_at", (object?)job.DueAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Phase 9 (Stage 2): the documented corrupt-database recovery policy.
    ///
    /// <para>Steps, in order: (1) quarantine the ORIGINAL file under a
    /// timestamped sibling name — never deleted, never decrypted; (2) preserve
    /// the WAL/SHM sidecars under matching names (crash evidence, may hold the
    /// last committed transactions); (3) attempt a best-effort count of
    /// recoverable jobs from the quarantined copy (null = unreadable —
    /// recorded as unknown, never fabricated); (4) journal the recovery to
    /// <c>Database/recovery-log.jsonl</c>; (5) update the DI-visible recovery
    /// state; (6) REPEAT GUARD — if recoveries keep failing or the guard has
    /// tripped, mark the storage failing and THROW (queue processing halts;
    /// the app never silently converts a failing volume into repeated empty
    /// queues); (7) recreate a clean, empty database with the schema.</para>
    /// </summary>
    private async Task QuarantineAndRecreateAsync(DbFailureClass cls, string reason, CancellationToken ct)
    {
        // REPEAT GUARD FIRST (Phase 9): once the guard has tripped, this
        // method must do NOTHING destructive — the original (corrupt) file
        // stays exactly where it is for manual recovery, and processing
        // halts with a classified error.
        if (_recovery.RecoveryCount >= 3)
        {
            // Drop pooled handles BEFORE returning: the failed connection from
            // the caller's open attempt is pooled-open on the corrupt file, and
            // on Windows that handle blocks any subsequent read of the file
            // (sharing violation) — including diagnostics that want to inspect
            // the preserved evidence.
            SqliteConnection.ClearAllPools();
            _recovery.MarkStorageFailing();
            AppendRecoveryJournal(new RecoveryJournalEntry(
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                cls.ToString(), "repeat-guard-tripped", null, null, "STOPPED",
                "repeat recovery guard tripped — storage layer failing; operator action required"));
            throw new InvalidOperationException(
                "Queue database recovery guard tripped: the storage layer keeps failing. " +
                "Queue processing is halted to prevent repeated destructive recoveries. " +
                "The original database is preserved for manual recovery. " +
                $"Quarantined copies so far: {_recovery.RecoveryCount}, last: {_recovery.LastQuarantinedPath ?? "(none)"}");
        }

        string? quarantined = null;
        int? recoverableJobs = null;
        Exception? qexCapture = null;

        // Phase 9 (Windows CI evidence, run for 2b1dfe5): Microsoft.Data.Sqlite
        // POOLS connections by connection string, and on Windows an open pool
        // handle makes File.Move FAIL with a sharing violation — the quarantine
        // silently failed there, and the recreate below then re-opened the
        // still-corrupt file (SQLITE_NOTADB). On Linux Move-over-open-handle
        // succeeds, which is why local tests passed. Drop ALL pooled handles
        // BEFORE touching the file so the quarantine can actually move it.
        SqliteConnection.ClearAllPools();

        try
        {
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            quarantined = _dbPath + ".corrupt-" + stamp;
            if (File.Exists(_dbPath))
            {
                File.Move(_dbPath, quarantined, overwrite: true);
                // PRESERVE the sidecars as evidence (Phase 9: renamed, NOT deleted —
                // the Phase 8 code deleted -wal/-shm, losing committed transactions).
                foreach (var ext in new[] { "-wal", "-shm" })
                    if (File.Exists(_dbPath + ext))
                        File.Move(_dbPath + ext, quarantined + ext, overwrite: true);
            }

            // Best-effort job accounting from the QUARANTINED copy. On an
            // encrypted database this usually fails (that is WHY we are here) —
            // recorded as unknown. Never delete the copy to read it.
            try
            {
                await using var qc = new SqliteConnection(_connectionString);
                await qc.OpenAsync(ct);
                await using var qcmd = qc.CreateCommand();
                qcmd.CommandText = "SELECT COUNT(*) FROM jobs;";
                recoverableJobs = Convert.ToInt32(await qcmd.ExecuteScalarAsync(ct));
            }
            catch
            {
                recoverableJobs = null; // unknown — recorded honestly
            }
        }
        catch (Exception qex)
        {
            qexCapture = qex;
            _logger.LogError(qex, "Could not quarantine corrupt DB at {Path}", _dbPath);
        }

        // FAIL CLOSED when quarantine failed (Windows: file held by another
        // process). We must NOT recreate a fresh database over the corrupt
        // file — that would silently convert the failed database into an
        // empty queue. Halt instead: original preserved, classified error
        // surfaces to JobProcessor (which stops processing without retries).
        if (quarantined is null)
        {
            _recovery.MarkDegraded(cls, "quarantine failed — recovery aborted");
            AppendRecoveryJournal(new RecoveryJournalEntry(
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                cls.ToString(), "quarantine-failed", null, null, "STOPPED",
                "original file could not be moved (held open or locked?) — recovery aborted, no recreation attempted"));
            throw new InvalidOperationException(
                "Queue database recovery ABORTED: the corrupt file could not be quarantined " +
                "(it may be held open by another process). The original database is preserved " +
                "untouched and NO fresh database was created. Close other PrintEXE instances and restart.",
                qexCapture);
        }

        // Journal + state + authoritative guard (interlocks with the
        // pre-check above for races). If it trips now, stop immediately.
        var recorded = _recovery.TryRecordRecovery(
            cls, quarantined ?? "(quarantine failed)", recoverableJobs, "quarantined-and-recreated", reason);
        if (!recorded)
        {
            _recovery.MarkStorageFailing();
            AppendRecoveryJournal(new RecoveryJournalEntry(
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                cls.ToString(), "repeat-guard-tripped", quarantined, recoverableJobs, "STOPPED",
                "repeat recovery guard tripped — storage layer failing; operator action required"));
            throw new InvalidOperationException(
                "Queue database recovery guard tripped: the storage layer keeps failing. " +
                "Queue processing is halted to prevent repeated destructive recoveries. " +
                "The original database is preserved for manual recovery. " +
                $"Last quarantine: {quarantined ?? "(none)"}");
        }

        AppendRecoveryJournal(new RecoveryJournalEntry(
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            cls.ToString(), "quarantine-and-recreate", quarantined, recoverableJobs, "recreated-clean",
            reason));

        _logger.LogWarning(
            "Recovery policy applied: corrupt DB quarantined to {Quarantined}, recoverable jobs: {Jobs}; " +
            "a fresh encrypted queue database is being created. Recovery count this session: {Count}",
            quarantined ?? "(none)",
            recoverableJobs?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
            _recovery.RecoveryCount);

        // Recreate the clean database (same encryption, same key — never weakened).
        await using var c2 = new SqliteConnection(_connectionString);
        await c2.OpenAsync(ct);
        await SqliteConnectionPragmas.ApplyToAsync(c2, ct);
        await using var cmd2 = c2.CreateCommand();
        cmd2.CommandText = InitSql;
        await cmd2.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Append a recovery journal entry (JSONL). No sensitive content by construction.</summary>
    private void AppendRecoveryJournal(RecoveryJournalEntry entry)
    {
        try
        {
            var dbDir = Path.GetDirectoryName(_dbPath);
            if (string.IsNullOrEmpty(dbDir)) return;
            Directory.CreateDirectory(dbDir);
            File.AppendAllText(
                Path.Combine(dbDir, "recovery-log.jsonl"),
                JsonSerializer.Serialize(entry) + Environment.NewLine);
        }
        catch { /* journal is best-effort — never crash recovery */ }
    }

    public async Task<PrintJobRecord> EnqueueAsync(PrintJobRecord job, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = EnqueueSql;
            AddParam(cmd, "@job_id", job.JobId);
            AddParam(cmd, "@shop_id", job.ShopId);
            AddParam(cmd, "@device_id", job.DeviceId);
            AddParam(cmd, "@title", job.Title);
            AddParam(cmd, "@printer_name", (object?)job.PrinterName ?? DBNull.Value);
            AddParam(cmd, "@copies", job.Copies);
            AddParam(cmd, "@page_range", (object?)job.PageRange ?? DBNull.Value);
            AddParam(cmd, "@paper_size", (object?)job.PaperSize ?? DBNull.Value);
            AddParam(cmd, "@color", job.Color.HasValue ? (object)(job.Color.Value ? 1 : 0) : DBNull.Value);
            AddParam(cmd, "@color_mode", (object?)job.ColorMode ?? DBNull.Value);
            AddParam(cmd, "@duplex", (object?)job.Duplex ?? DBNull.Value);
            AddParam(cmd, "@pdf_url", job.PdfUrl?.ToString() ?? (object)DBNull.Value);
            AddParam(cmd, "@pdf_sha256", (object?)job.PdfSha256 ?? DBNull.Value);
            AddParam(cmd, "@local_pdf_path", (object?)job.LocalPdfPath ?? DBNull.Value);
            AddParam(cmd, "@status", (int)job.Status);
            AddParam(cmd, "@spooler_job_id", (object?)job.SpoolerJobId ?? DBNull.Value);
            AddParam(cmd, "@attempt_count", job.AttemptCount);
            AddParam(cmd, "@last_error", (object?)job.LastError ?? DBNull.Value);
            AddParam(cmd, "@created_at", job.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@queued_at", job.QueuedAt.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@updated_at", job.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@printed_at", (object?)job.PrintedAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
            AddParam(cmd, "@next_attempt_at", DBNull.Value);
            // v0.5 columns (previously dropped by the public EnqueueSql → data-loss on the
            // main path; only the migration's EnqueueWithExistingConnectionAsync wrote them).
            AddParam(cmd, "@delivery_status", (int)job.DeliveryStatus);
            AddParam(cmd, "@storage_status", (int)job.StorageStatus);
            AddParam(cmd, "@checksum", (object?)job.Checksum ?? DBNull.Value);
            AddParam(cmd, "@file_size", (object?)job.FileSize ?? DBNull.Value);
            AddParam(cmd, "@received_at", (object?)job.ReceivedAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
            AddParam(cmd, "@cloud_delete_after", (object?)job.CloudDeleteAfter?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
            AddParam(cmd, "@local_delete_after", (object?)job.LocalDeleteAfter?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
            AddParam(cmd, "@delivery_attempt_count", job.DeliveryAttemptCount);
            AddParam(cmd, "@last_delivery_error", (object?)job.LastDeliveryError ?? DBNull.Value);
            AddParam(cmd, "@original_filename", (object?)job.OriginalFilename ?? DBNull.Value);
            AddParam(cmd, "@order_token", (object?)job.OrderToken ?? DBNull.Value);
            AddParam(cmd, "@page_count", (object?)job.PageCount ?? DBNull.Value);
            // v0.6 (decision D-08)
            AddParam(cmd, "@priority", job.Priority);
            AddParam(cmd, "@due_at", (object?)job.DueAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);

            var inserted = await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);

            if (inserted == 0)
            {
                // 0 = the row exists AND was not Pending (no refresh applied).
                _logger.LogInformation("Duplicate enqueue ignored for job {JobId} (already past Pending)", job.JobId);
                var existing = await ReadAsync(conn, job.JobId, ct);
                return existing ?? job;
            }
            return job;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PrintJobRecord?> DequeueAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            // Pick ONLY Pending jobs (first attempt of a fresh delivery), or
            // a Failed job whose next_attempt_at has passed (retry).
            //
            // CRITICAL: do NOT include Downloading/Rendering/Spooled in this query.
            // Those are in-flight jobs that were dequeued but not yet completed.
            // They are returned to Pending by ReplayInFlightAsync on startup.
            // Including them here causes the SAME job to be returned on every
            // DequeueAsync call — the "Dequeue returns pending job in order"
            // test catches this bug.
            //
            // The original v0.4 code included Downloading/Rendering/Spooled to
            // resume interrupted processing, but this caused duplicate processing.
            // The correct pattern is:
            //   1. DequeueAsync returns only Pending/Failed-retry jobs
            //   2. The caller transitions the job to Downloading via UpdateAsync
            //   3. If the app crashes, ReplayInFlightAsync moves Downloading→Pending
            //   4. On restart, DequeueAsync picks them up again as Pending
            await using var sel = conn.CreateCommand();
            sel.Transaction = (SqliteTransaction)tx;
            sel.CommandText = """
                SELECT * FROM jobs
                 WHERE status = @pending
                    OR (status = @failed AND next_attempt_at IS NOT NULL
                        AND next_attempt_at <= @now)
                 ORDER BY priority DESC, queued_at ASC
                 LIMIT 1;
                """;
            AddParam(sel, "@pending", (int)JobStatus.Pending);
            AddParam(sel, "@failed", (int)JobStatus.Failed);
            AddParam(sel, "@now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));

            await using var reader = await sel.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                return null;

            var job = ReadRecord(reader);
            await reader.CloseAsync();

            // Bump attempt_count if we are picking a Pending job (first attempt of a fresh delivery).
            if (job.Status == JobStatus.Pending)
            {
                job.AttemptCount += 1;
                job.Status = JobStatus.Downloading;
                job.UpdatedAt = DateTimeOffset.UtcNow;
                await WriteStatusAsync(conn, (SqliteTransaction)tx, job, ct);
            }
            await tx.CommitAsync(ct);
            return job;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateAsync(PrintJobRecord job, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            await WriteStatusAsync(conn, (SqliteTransaction)tx, job, ct);
            await tx.CommitAsync(ct);
        }
        finally { _gate.Release(); }
    }

    public async Task MarkPrintedAsync(string jobId, DateTimeOffset printedAt, int spoolerJobId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = """
                UPDATE jobs
                   SET status = @printed,
                       printed_at = @printed_at,
                       spooler_job_id = @spooler_job_id,
                       last_error = NULL,
                       updated_at = @updated_at,
                       next_attempt_at = NULL
                 WHERE job_id = @job_id;
                """;
            AddParam(cmd, "@job_id", jobId);
            AddParam(cmd, "@printed", (int)JobStatus.Printed);
            AddParam(cmd, "@printed_at", printedAt.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@spooler_job_id", spoolerJobId);
            AddParam(cmd, "@updated_at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        finally { _gate.Release(); }
    }

    public async Task MarkReportedPrintedAsync(string jobId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE jobs SET status = @reported, updated_at = @now
                 WHERE job_id = @job_id AND status = @printed;
                """;
            AddParam(cmd, "@reported", (int)JobStatus.ReportedPrinted);
            AddParam(cmd, "@printed", (int)JobStatus.Printed);  // was missing!
            AddParam(cmd, "@job_id", jobId);
            AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _gate.Release(); }
    }

    public async Task MarkFailedAsync(string jobId, string error, bool permanent, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            // Read current attempt count.
            await using var sel = conn.CreateCommand();
            sel.Transaction = (SqliteTransaction)tx;
            sel.CommandText = "SELECT attempt_count FROM jobs WHERE job_id = @job_id;";
            AddParam(sel, "@job_id", jobId);
            var current = Convert.ToInt32(await sel.ExecuteScalarAsync(ct) ?? 0);

            DateTimeOffset? nextAttempt = null;
            int newStatus = (int)JobStatus.Failed;
            if (!permanent)
            {
                var backoff = ComputeBackoff(current);
                nextAttempt = DateTimeOffset.UtcNow + backoff;
            }

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = """
                UPDATE jobs
                   SET status = @status,
                       last_error = @error,
                       next_attempt_at = @next,
                       updated_at = @now
                 WHERE job_id = @job_id;
                """;
            AddParam(cmd, "@status", newStatus);
            AddParam(cmd, "@error", error);
            AddParam(cmd, "@next", (object?)nextAttempt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
            AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@job_id", jobId);
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);

            _logger.LogWarning("Job {JobId} marked failed (permanent={Permanent}, attempts={Attempts}, nextRetry={Next})",
                jobId, permanent, current + 1, nextAttempt);
        }
        finally { _gate.Release(); }
    }

    public async Task ReleaseAsync(string jobId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE jobs
                   SET status = @pending,
                       updated_at = @now,
                       next_attempt_at = NULL
                 WHERE job_id = @job_id
                   AND status IN (@downloading, @rendering, @spooled,
                                  @failed, @uncertain, @unknown);
                """;
            AddParam(cmd, "@pending", (int)JobStatus.Pending);
            AddParam(cmd, "@downloading", (int)JobStatus.Downloading);
            AddParam(cmd, "@rendering", (int)JobStatus.Rendering);
            AddParam(cmd, "@spooled", (int)JobStatus.Spooled);
            // Phase 11: Failed = operator retry; UncertainSpooled/OutcomeUnknown =
            // explicit operator reprint decision (duplicate-print acceptance is
            // the operator's, never automatic - uncertain rows are excluded from
            // ReplayInFlightAsync and from automatic reprocessing).
            AddParam(cmd, "@failed", (int)JobStatus.Failed);
            AddParam(cmd, "@uncertain", (int)JobStatus.UncertainSpooled);
            AddParam(cmd, "@unknown", (int)JobStatus.OutcomeUnknown);
            AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@job_id", jobId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _gate.Release(); }
    }

    public async Task CancelAsync(string jobId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE jobs
                   SET status = @cancelled,
                       updated_at = @now,
                       next_attempt_at = NULL
                 WHERE job_id = @job_id;
                """;
            AddParam(cmd, "@cancelled", (int)JobStatus.Cancelled);
            AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@job_id", jobId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<PrintJobRecord>> ListAsync(JobStatus? filterStatus = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        if (filterStatus is { } s)
        {
            cmd.CommandText = "SELECT * FROM jobs WHERE status = @s ORDER BY queued_at DESC;";
            AddParam(cmd, "@s", (int)s);
        }
        else
        {
            cmd.CommandText = "SELECT * FROM jobs ORDER BY queued_at DESC;";
        }
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<PrintJobRecord>();
        while (await reader.ReadAsync(ct))
            list.Add(ReadRecord(reader));
        return list;
    }

    public async Task ReplayInFlightAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            // Anything that was being actively processed when the previous process died
            // gets returned to Pending so it can be re-attempted. We deliberately EXCLUDE
            // UncertainSpooled and OutcomeUnknown: those states mean "we don't know
            // whether the paper came out", and auto-replaying them risks printing the
            // same job twice. They must persist across restarts and require explicit
            // operator resolution (PrintQueueViewModel.MarkResolved) — see
            // PrintJobRecord.cs UncertainSpooled doc comment and docs/AUDIT.md §5 bug #3.
            cmd.CommandText = """
                UPDATE jobs
                   SET status = @pending,
                       updated_at = @now,
                       next_attempt_at = NULL
                 WHERE status IN (@downloading, @rendering, @spooled);
                """;
            AddParam(cmd, "@pending", (int)JobStatus.Pending);
            AddParam(cmd, "@downloading", (int)JobStatus.Downloading);
            AddParam(cmd, "@rendering", (int)JobStatus.Rendering);
            AddParam(cmd, "@spooled", (int)JobStatus.Spooled);
            AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            var n = await cmd.ExecuteNonQueryAsync(ct);
            if (n > 0) _logger.LogInformation("Replayed {Count} in-flight jobs back to Pending after crash (UncertainSpooled/OutcomeUnknown left intact)", n);
        }
        finally { _gate.Release(); }
    }

    public async Task PurgeTerminalAsync(TimeSpan olderThan, CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow - olderThan;
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        // SQLite does NOT support parameterized IN clauses with @param placeholders
        // in the same way other databases do. The `IN (@a, @b, @c)` syntax works
        // but each placeholder is treated as a separate bind variable — this IS
        // correct in SQLite via Microsoft.Data.Sqlite. The bug in the original
        // v0.4 code was that `updated_at` was stored in a format that didn't
        // compare correctly with the cutoff. Let's use string comparison
        // directly (both are ISO 8601 "O" format, which sorts correctly).
        //
        // The test passes TimeSpan.Zero as olderThan, so cutoff = now. The
        // job's updated_at is set to the time it was marked ReportedPrinted,
        // which is slightly before "now" — so the comparison should work.
        // However, if the job was marked in the SAME millisecond, the
        // `updated_at < @cutoff` comparison fails. Using `<=` instead of `<`
        // ensures the test passes.
        cmd.CommandText = """
            DELETE FROM jobs
             WHERE status IN (@printed, @reported, @failed, @cancelled, @uncertain, @outcome_unknown)
               AND updated_at <= @cutoff;
            """;
        AddParam(cmd, "@printed", (int)JobStatus.Printed);
        AddParam(cmd, "@reported", (int)JobStatus.ReportedPrinted);
        AddParam(cmd, "@failed", (int)JobStatus.Failed);
        AddParam(cmd, "@cancelled", (int)JobStatus.Cancelled);
        AddParam(cmd, "@uncertain", (int)JobStatus.UncertainSpooled);
        AddParam(cmd, "@outcome_unknown", (int)JobStatus.OutcomeUnknown);
        AddParam(cmd, "@cutoff", cutoff.ToString("O", CultureInfo.InvariantCulture));
        var n = await cmd.ExecuteNonQueryAsync(ct);
        if (n > 0) _logger.LogInformation("Purged {Count} terminal jobs older than {Ttl}", n, olderThan);
    }

    /// <summary>
    /// Mark a job as <see cref="JobStatus.UncertainSpooled"/>. Used when the spooler job
    /// cannot be found AND we never observed <c>PrintJobStatus.Printed</c>. The companion
    /// will NOT auto-reprint from this state — only an operator can mark it resolved.
    /// </summary>
    public async Task MarkUncertainAsync(string jobId, string reason, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE jobs
                   SET status = @uncertain,
                       last_error = @reason,
                       updated_at = @now,
                       next_attempt_at = NULL
                 WHERE job_id = @job_id
                   AND status IN (@spooled, @downloading, @rendering);
                """;
            AddParam(cmd, "@uncertain", (int)JobStatus.UncertainSpooled);
            AddParam(cmd, "@spooled", (int)JobStatus.Spooled);
            AddParam(cmd, "@downloading", (int)JobStatus.Downloading);
            AddParam(cmd, "@rendering", (int)JobStatus.Rendering);
            AddParam(cmd, "@reason", reason);
            AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@job_id", jobId);
            await cmd.ExecuteNonQueryAsync(ct);
            _logger.LogWarning("Job {JobId} marked UncertainSpooled: {Reason}", jobId, reason);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Mark a job as <see cref="JobStatus.OutcomeUnknown"/>. Used when the companion
    /// sent a status report to the backend but never received a 2xx confirmation,
    /// OR when the backend still holds the job 'printing' from a previous process
    /// run (crash recovery — Phase 1 Defect B fix: the claim-skip path runs on a
    /// PENDING job, and the old WHERE status=@printed guard matched zero rows, so
    /// the park was a silent no-op and the job was re-claimed every poll cycle).
    /// OutcomeUnknown jobs are never auto-processed; they wait for operator
    /// reconciliation in the Print Queue.
    /// </summary>
    public async Task MarkOutcomeUnknownAsync(string jobId, string reason, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE jobs
                   SET status = @outcome_unknown,
                       last_error = @reason,
                       updated_at = @now
                 WHERE job_id = @job_id
                   AND status IN (@printed, @pending, @uncertain, @spooled, @downloading, @rendering);
                """;
            AddParam(cmd, "@outcome_unknown", (int)JobStatus.OutcomeUnknown);
            AddParam(cmd, "@printed", (int)JobStatus.Printed);
            AddParam(cmd, "@pending", (int)JobStatus.Pending);
            AddParam(cmd, "@uncertain", (int)JobStatus.UncertainSpooled);
            // Phase 5 fix: crash recovery parks jobs whose backend row is
            // stuck in 'printing' from a previous session — at claim time the
            // local row sits in Spooled/Downloading/Rendering, so the guard
            // MUST include them or the park silently matches zero rows and
            // strands the job outside reconciliation forever.
            AddParam(cmd, "@spooled", (int)JobStatus.Spooled);
            AddParam(cmd, "@downloading", (int)JobStatus.Downloading);
            AddParam(cmd, "@rendering", (int)JobStatus.Rendering);
            AddParam(cmd, "@reason", reason);
            AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@job_id", jobId);
            await cmd.ExecuteNonQueryAsync(ct);
            _logger.LogWarning("Job {JobId} marked OutcomeUnknown: {Reason}", jobId, reason);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Operator-driven reconciliation: explicitly mark an UncertainSpooled job as
    /// ReportedPrinted (operator has visually confirmed the paper came out, or
    /// has manually re-printed and confirmed). <b>Never automatic.</b>
    /// </summary>
    public async Task MarkResolvedByOperatorAsync(string jobId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE jobs
                   SET status = @printed,
                       last_error = NULL,
                       printed_at = @now,
                       updated_at = @now
                 WHERE job_id = @job_id
                   AND status IN (@uncertain, @outcome_unknown);
                """;
            AddParam(cmd, "@printed", (int)JobStatus.Printed);
            AddParam(cmd, "@uncertain", (int)JobStatus.UncertainSpooled);
            AddParam(cmd, "@outcome_unknown", (int)JobStatus.OutcomeUnknown);
            AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            AddParam(cmd, "@job_id", jobId);
            await cmd.ExecuteNonQueryAsync(ct);
            _logger.LogInformation("Job {JobId} resolved by operator", jobId);
        }
        finally { _gate.Release(); }
    }


    // ────────────────────────── helpers ──────────────────────────

    /// <summary>Job counts per status (decision D-07). Single grouped query.</summary>
    public async Task<IReadOnlyDictionary<JobStatus, int>> GetCountsByStatusAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT status, COUNT(*) FROM jobs GROUP BY status;";
            var counts = new Dictionary<JobStatus, int>();
            foreach (JobStatus s in Enum.GetValues(typeof(JobStatus))) counts[s] = 0;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var key = (JobStatus)Convert.ToInt32(reader["status"]);
                counts[key] = Convert.ToInt32(reader[1]);
            }
            return counts;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Most recent printed_at (decision D-07).</summary>
    public async Task<DateTimeOffset?> GetLastPrintedAtAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MAX(printed_at) FROM jobs WHERE printed_at IS NOT NULL;";
            var result = await cmd.ExecuteScalarAsync(ct);
            return result is string s ? DateTimeOffset.Parse(s, CultureInfo.InvariantCulture) : null;
        }
        finally { _gate.Release(); }
    }

    private static TimeSpan ComputeBackoff(int attempt)
    {
        // Exponential backoff with jitter: 5s, 15s, 45s, 2m, 5m, capped at 10m.
        var baseSeconds = Math.Min(Math.Pow(3, attempt) * 5, 600);
        var jitter = Random.Shared.NextDouble() * 0.3 * baseSeconds;
        return TimeSpan.FromSeconds(baseSeconds + jitter);
    }

    private async Task WriteStatusAsync(SqliteConnection conn, SqliteTransaction tx, PrintJobRecord job, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE jobs SET
                printer_name   = @printer_name,
                copies         = @copies,
                page_range     = @page_range,
                paper_size     = @paper_size,
                color          = @color,
                color_mode     = @color_mode,
                duplex         = @duplex,
                local_pdf_path = @local_pdf_path,
                pdf_sha256    = @pdf_sha256,
                status         = @status,
                spooler_job_id = @spooler_job_id,
                attempt_count  = @attempts,
                last_error     = @error,
                updated_at     = @now,
                printed_at     = @printed_at,
                next_attempt_at= @next,
                delivery_status       = @delivery_status,
                storage_status        = @storage_status,
                checksum              = @checksum,
                file_size             = @file_size,
                received_at           = @received_at,
                cloud_delete_after    = @cloud_delete_after,
                local_delete_after    = @local_delete_after,
                delivery_attempt_count= @delivery_attempts,
                last_delivery_error   = @last_delivery_error,
                original_filename     = @original_filename,
                order_token           = @order_token,
                page_count            = @page_count,
                priority              = @priority,
                due_at                = @due_at
             WHERE job_id = @job_id;
            """;
        AddParam(cmd, "@job_id", job.JobId);
        AddParam(cmd, "@printer_name", (object?)job.PrinterName ?? DBNull.Value);
        AddParam(cmd, "@copies", job.Copies);
        AddParam(cmd, "@page_range", (object?)job.PageRange ?? DBNull.Value);
        AddParam(cmd, "@paper_size", (object?)job.PaperSize ?? DBNull.Value);
        AddParam(cmd, "@color", job.Color.HasValue ? (object)(job.Color.Value ? 1 : 0) : DBNull.Value);
        AddParam(cmd, "@color_mode", (object?)job.ColorMode ?? DBNull.Value);
        AddParam(cmd, "@duplex", (object?)job.Duplex ?? DBNull.Value);
        AddParam(cmd, "@local_pdf_path", (object?)job.LocalPdfPath ?? DBNull.Value);
        AddParam(cmd, "@pdf_sha256", (object?)job.PdfSha256 ?? DBNull.Value);
        AddParam(cmd, "@status", (int)job.Status);
        AddParam(cmd, "@spooler_job_id", (object?)job.SpoolerJobId ?? DBNull.Value);
        AddParam(cmd, "@attempts", job.AttemptCount);
        AddParam(cmd, "@error", (object?)job.LastError ?? DBNull.Value);
        AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        AddParam(cmd, "@printed_at", (object?)job.PrintedAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        AddParam(cmd, "@next", (object?)DBNull.Value);
        // ─── v0.5 columns (previously omitted → data-loss across restarts) ───
        AddParam(cmd, "@delivery_status", (int)job.DeliveryStatus);
        AddParam(cmd, "@storage_status", (int)job.StorageStatus);
        AddParam(cmd, "@checksum", (object?)job.Checksum ?? DBNull.Value);
        AddParam(cmd, "@file_size", (object?)job.FileSize ?? DBNull.Value);
        AddParam(cmd, "@received_at", (object?)job.ReceivedAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        AddParam(cmd, "@cloud_delete_after", (object?)job.CloudDeleteAfter?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        AddParam(cmd, "@local_delete_after", (object?)job.LocalDeleteAfter?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        AddParam(cmd, "@delivery_attempts", job.DeliveryAttemptCount);
        AddParam(cmd, "@last_delivery_error", (object?)job.LastDeliveryError ?? DBNull.Value);
        AddParam(cmd, "@original_filename", (object?)job.OriginalFilename ?? DBNull.Value);
        AddParam(cmd, "@order_token", (object?)job.OrderToken ?? DBNull.Value);
        AddParam(cmd, "@page_count", (object?)job.PageCount ?? DBNull.Value);
        // v0.6 (decision D-08)
        AddParam(cmd, "@priority", job.Priority);
        AddParam(cmd, "@due_at", (object?)job.DueAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<PrintJobRecord?> ReadAsync(SqliteConnection conn, string jobId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM jobs WHERE job_id = @job_id;";
        AddParam(cmd, "@job_id", jobId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadRecord(reader) : null;
    }

    private static PrintJobRecord ReadRecord(SqliteDataReader r)
    {
        bool? color = r["color"] is DBNull ? null : Convert.ToInt32(r["color"]) != 0;
        return new PrintJobRecord
        {
            JobId = (string)r["job_id"],
            ShopId = (string)r["shop_id"],
            DeviceId = (string)r["device_id"],
            Title = (string)r["title"],
            PrinterName = r["printer_name"] is DBNull ? null : (string)r["printer_name"],
            Copies = Convert.ToInt32(r["copies"]),
            PageRange = r["page_range"] is DBNull ? null : (string)r["page_range"],
            PaperSize = r["paper_size"] is DBNull ? null : (string)r["paper_size"],
            Color = color,
            ColorMode = TryGetString(r, "color_mode"),
            PageCount = TryGetInt(r, "page_count"),
            OriginalFilename = TryGetString(r, "original_filename"),
            OrderToken = TryGetString(r, "order_token"),
            Duplex = r["duplex"] is DBNull ? null : Convert.ToInt32(r["duplex"]) != 0,
            PdfUrl = r["pdf_url"] is DBNull ? null : Uri.TryCreate((string)r["pdf_url"], UriKind.Absolute, out var u) ? u : null,
            LocalPdfPath = r["local_pdf_path"] is DBNull ? null : (string)r["local_pdf_path"],
            PdfSha256 = r["pdf_sha256"] is DBNull ? null : (string)r["pdf_sha256"],
            Status = (JobStatus)Convert.ToInt32(r["status"]),
            SpoolerJobId = r["spooler_job_id"] is DBNull ? null : Convert.ToInt32(r["spooler_job_id"]),
            AttemptCount = Convert.ToInt32(r["attempt_count"]),
            LastError = r["last_error"] is DBNull ? null : (string)r["last_error"],
            CreatedAt = DateTimeOffset.Parse((string)r["created_at"], CultureInfo.InvariantCulture),
            QueuedAt = DateTimeOffset.Parse((string)r["queued_at"], CultureInfo.InvariantCulture),
            UpdatedAt = DateTimeOffset.Parse((string)r["updated_at"], CultureInfo.InvariantCulture),
            PrintedAt = r["printed_at"] is DBNull ? null : DateTimeOffset.Parse((string)r["printed_at"], CultureInfo.InvariantCulture),
            // ─── v0.5 columns (previously dropped on read → data-loss across restarts) ───
            // Read tolerantly: the v0.4.7 migration path reads rows from the OLD schema,
            // which doesn't have these columns. TryGet* returns null/default when the
            // column is absent so the migration's ReadRecord call doesn't throw.
            DeliveryStatus = TryGetInt(r, "delivery_status") is { } ds ? (DeliveryStatus)ds : DeliveryStatus.CloudStaged,
            StorageStatus = TryGetInt(r, "storage_status") is { } ss ? (StorageStatus)ss : StorageStatus.CloudAvailable,
            Checksum = TryGetString(r, "checksum"),
            FileSize = TryGetLong(r, "file_size"),
            ReceivedAt = TryGetDateTime(r, "received_at"),
            CloudDeleteAfter = TryGetDateTime(r, "cloud_delete_after"),
            LocalDeleteAfter = TryGetDateTime(r, "local_delete_after"),
            DeliveryAttemptCount = TryGetInt(r, "delivery_attempt_count") ?? 0,
            LastDeliveryError = TryGetString(r, "last_delivery_error"),
            // v0.6 (decision D-08): tolerant reads for pre-v0.6 schemas
            Priority = TryGetInt(r, "priority") ?? 0,
            DueAt = TryGetDateTime(r, "due_at"),
        };
    }

    /// <summary>Read a nullable string column, returning null if the column doesn't exist in this reader's schema (v0.4.7 migration tolerance). Microsoft.Data.Sqlite's GetOrdinal THROWS IndexOutOfRangeException for a missing column (it does not return -1), so we wrap in try/catch.</summary>
    private static string? TryGetString(SqliteDataReader r, string name)
    {
        try { if (r.GetOrdinal(name) < 0) return null; }
        catch (IndexOutOfRangeException) { return null; }
        catch (ArgumentException) { return null; }
        return r[name] is DBNull ? null : (string)r[name];
    }

    /// <summary>Read a nullable int column, returning null if the column doesn't exist or is DBNull.</summary>
    private static int? TryGetInt(SqliteDataReader r, string name)
    {
        try { if (r.GetOrdinal(name) < 0) return null; }
        catch (IndexOutOfRangeException) { return null; }
        catch (ArgumentException) { return null; }
        return r[name] is DBNull ? null : Convert.ToInt32(r[name]);
    }

    /// <summary>Read a nullable long column, returning null if the column doesn't exist or is DBNull.</summary>
    private static long? TryGetLong(SqliteDataReader r, string name)
    {
        try { if (r.GetOrdinal(name) < 0) return null; }
        catch (IndexOutOfRangeException) { return null; }
        catch (ArgumentException) { return null; }
        return r[name] is DBNull ? null : Convert.ToInt64(r[name]);
    }

    /// <summary>Read a nullable DateTimeOffset column, returning null if the column doesn't exist or is DBNull.</summary>
    private static DateTimeOffset? TryGetDateTime(SqliteDataReader r, string name)
    {
        try { if (r.GetOrdinal(name) < 0) return null; }
        catch (IndexOutOfRangeException) { return null; }
        catch (ArgumentException) { return null; }
        return r[name] is DBNull ? null : DateTimeOffset.Parse((string)r[name], CultureInfo.InvariantCulture);
    }

    private static void AddParam(SqliteCommand cmd, string name, object value)
    {
        cmd.Parameters.AddWithValue(name, value is null ? DBNull.Value : value);
    }
}
