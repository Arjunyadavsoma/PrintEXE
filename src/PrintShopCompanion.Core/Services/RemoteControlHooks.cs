namespace PrintShopCompanion.Core.Services;

/// <summary>
/// Unified device control — host-wired hooks for the two invasive remote
/// commands (restart_cloud_connection, request_application_restart).
///
/// The infrastructure layer wires RestartCloudConnection to the Socket.IO
/// client's ForceReconnect (real behavior, no host needed). The host
/// application (WPF App) may additionally wire RequestApplicationRestart —
/// until it does, that command fails with an explicit "not wired" message
/// (honest limitation, never a fake success).
/// </summary>
public sealed class RemoteControlHooks
{
    /// <summary>Restart the cloud connection (socket + next heartbeat). Returns a human-readable result.</summary>
    public Func<CancellationToken, Task<string>>? RestartCloudConnection { get; set; }

    /// <summary>Request a safe application restart (after in-flight prints). Returns a human-readable result.</summary>
    public Func<CancellationToken, Task<string>>? RequestApplicationRestart { get; set; }
}
