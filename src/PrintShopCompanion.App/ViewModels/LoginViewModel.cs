namespace PrintShopCompanion.App.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Infrastructure.Linking;
using PrintShopCompanion.Infrastructure.Backend;

/// <summary>
/// Login view model. The PRIMARY journey is email + password (the same
/// account used on the Printelyx web dashboard) — see <see cref="SignInAsync"/>.
/// After sign-in the user lands on the Device Link page to explicitly link
/// this PC to their shop (no pairing-code copy-paste in the normal flow).
///
/// <para><b>1. Email + password (PRIMARY, device-linking program):</b>
/// <see cref="SignInAsync"/> authenticates against <c>POST /api/v1/auth/login</c>,
/// persists the session (DPAPI, merge — device token preserved), and navigates
/// to Overview. The Device Link page (States A–E) is where the shopkeeper
/// then clicks "Link this device" — <c>POST /api/v1/agents/register</c> with
/// the account JWT + a stable machineId, the token returned once over TLS
/// straight to DPAPI, validated via <c>GET /api/v1/agents/me</c>.</para>
///
/// <para><b>2. Pairing-ticket pairing (RECOVERY PATH):</b> the shopkeeper
/// generates a 64-hex ticket on the web dashboard and pastes it here, or opens
/// the <c>printshop://pair?ticket=…</c> deep link — <see cref="PairWithTicketAsync"/>.
/// Kept for backward compatibility / migration / recovery; demoted from the
/// default journey by the device-linking program.</para>
///
/// <para><b>3. Paste-token pairing (LEGACY fallback):</b> <see cref="PairWithTokenAsync"/>.
/// Kept for shops that haven't adopted the pairing-ticket UI yet.</para>
/// </summary>
public partial class LoginViewModel : ObservableObject
{
    private readonly IShopBackend _shopBackend;
    private readonly IPrintShopBackend _printShopBackend;
    private readonly ICredentialStore _store;
    private readonly INavigationService _nav;
    private readonly SessionRestoreState _restoreState;

    public LoginViewModel(
        IShopBackend shopBackend,
        IPrintShopBackend printShopBackend,
        ICredentialStore store,
        INavigationService nav,
        SessionRestoreState restoreState)
    {
        _shopBackend = shopBackend;
        _printShopBackend = printShopBackend;
        _store = store;
        _nav = nav;
        _restoreState = restoreState;

        // Auto-sign-in status (login-first UX): the app now ALWAYS opens on
        // the Login screen; when saved credentials exist, the startup task
        // verifies them in the background and this banner shows the progress
        // ("Signing you in automatically…") or the reason it failed. The
        // Overview page is only entered AFTER credentials are verified — no
        // more flashing the orders page before any authentication happened.
        _restoreState.Changed += OnRestoreStateChanged;

        // Deep-link pairing (integration spec §7.3): when the OS launched the
        // app with a pairing URI (printshop://pair?ticket=…&shop=… from the
        // website's Add Device dialog, or the legacy printshopcompanion://
        // token link), pre-fill the pairing form ONCE. The user still
        // confirms by clicking "Pair this computer" — a URI is never
        // auto-consumed, because an untrusted process can launch the app
        // with an arbitrary URI.
        if (UriActivator.TryConsumePendingPairingRequest(out var pending))
        {
            if (!string.IsNullOrEmpty(pending.Ticket))
            {
                PairingTicket = pending.Ticket;
            }
            else if (!string.IsNullOrEmpty(pending.LegacyToken))
            {
                DeviceToken = pending.LegacyToken;
            }
        }
    }

    /// <summary>Unhook the state subscription (called from the view's Unloaded —
    /// the state is a singleton and outlives transient view models).</summary>
    public void Detach() => _restoreState.Changed -= OnRestoreStateChanged;

    private void OnRestoreStateChanged()
    {
        OnPropertyChanged(nameof(IsAutoSigningIn));
        OnPropertyChanged(nameof(AutoSignInMessage));
        OnPropertyChanged(nameof(ShowAutoSignIn));
        OnPropertyChanged(nameof(AutoSignInIsError));
    }

    // ──────────── Auto-sign-in banner (startup credential restore) ────────────
    public bool IsAutoSigningIn => _restoreState.InProgress;
    public string? AutoSignInMessage => _restoreState.Message;
    public bool ShowAutoSignIn => _restoreState.InProgress || _restoreState.Failed;
    public bool AutoSignInIsError => _restoreState.Failed;

    // ──────────── Pairing-ticket flow (v1 contract, recommended) ────────────
    [ObservableProperty] private string _pairingTicket = "";
    [ObservableProperty] private string _deviceName = Environment.MachineName;
    [ObservableProperty] private string? _ticketErrorMessage;
    [ObservableProperty] private bool _isPairingWithTicket;
    [ObservableProperty] private string? _pairedShopName;

    /// <summary>
    /// Pair with a pairing ticket (v1 contract §2). The shopkeeper obtains the
    /// ticket from the web dashboard (or via the <c>printshop://pair?ticket=...</c>
    /// deep link). PrintEXE exchanges the ticket for a device token +
    /// shop identity via <c>POST /api/v1/companion/pair</c>.
    /// <para>Maps the contract's ticket-specific error codes to user-facing
    /// states via <see cref="PairingTicketException"/>:</para>
    /// <list type="bullet">
    ///   <item><c>VALIDATION_ERROR</c> → "Pairing code must be 64 hex characters."</item>
    ///   <item><c>UNAUTHORIZED</c> (expired) → "Pairing code expired. Generate a new one on the website."</item>
    ///   <item><c>UNAUTHORIZED</c> (unknown) → "Pairing code not recognized. Generate a new one."</item>
    ///   <item><c>PAIRING_TICKET_CONSUMED</c> → "Pairing code already used. Generate a new one."</item>
    ///   <item><c>PAIRING_TICKET_UNAVAILABLE</c> → "Pairing code is no longer active. Generate a new one."</item>
    ///   <item><c>NOT_FOUND</c> → "The shop for this pairing code no longer exists. Contact support."</item>
    ///   <item><c>RATE_LIMITED</c> → "Too many attempts. Wait a minute and try again."</item>
    /// </list>
    /// </summary>
    public async Task PairWithTicketAsync()
    {
        TicketErrorMessage = null;
        PairedShopName = null;
        if (string.IsNullOrWhiteSpace(PairingTicket))
        {
            TicketErrorMessage = "Enter the 64-character pairing code from the web dashboard.";
            return;
        }
        if (string.IsNullOrWhiteSpace(DeviceName))
        {
            TicketErrorMessage = "Enter a name for this computer (e.g. Shop-Front-PC).";
            return;
        }

        // v0.7.21 (reverse route): a 73-char uuid-uuid DEVICE TOKEN pasted into
        // this (ticket) field would fail the local 64-hex check with a confusing
        // "must be 64 hex characters" error. Send it to the paste-token flow.
        // v1.0.0: sanitize FIRST (mid-string newlines from copying a wrapped
        // code are the #1 field failure).
        var trimmedCode = PairingSecretSanitizer.Clean(PairingTicket);
        if (trimmedCode.Length == 73 && trimmedCode.Count(c => c == '-') == 4 &&
            trimmedCode.All(c => c == '-' || (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
        {
            PairingTicket = "";
            DeviceToken = trimmedCode;
            await PairWithTokenAsync();
            return;
        }

        IsPairingWithTicket = true;
        try
        {
            var result = await _printShopBackend.PairWithTicketAsync(
                trimmedCode,
                DeviceName.Trim());
            PairedShopName = result.ShopName;
            // Clear the ticket from memory — it's single-use and now consumed.
            // The device token is DPAPI-persisted by PairWithTicketAsync →
            // PairWithDeviceTokenAsync; we do NOT keep the ticket.
            PairingTicket = "";
            // Phase 11 (P0 fix): pairing success must start the pipeline -
            // previously only the startup-restore path did, so a fresh pairing
            // produced a live-looking UI that processed no jobs until restart.
            if (App.Current is App app) { await app.OnPairingSucceededAsync(); }
            _nav.NavigateTo("Overview");
        }
        catch (PairingTicketException ex)
        {
            TicketErrorMessage = PairingTicketErrorMessages.Map(ex) ?? $"Pairing failed: {ex.Message}";
        }
        catch (Exception ex)
        {
            TicketErrorMessage = $"Pairing failed: {ex.Message}";
        }
        finally
        {
            IsPairingWithTicket = false;
        }
    }

    /// <summary>Clear the pairing-ticket form (used by a "Clear" button).</summary>
    public void ClearTicketForm()
    {
        PairingTicket = "";
        TicketErrorMessage = null;
        PairedShopName = null;
    }

    // ──────────── Paste-token flow (legacy fallback) ────────────
    [ObservableProperty] private string _deviceToken = "";
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private bool _isPairing;

    /// <summary>
    /// Pair with the device token obtained from the web dashboard's
    /// "Register new agent" flow. The shopkeeper pastes the token here;
    /// PrintEXE validates it via heartbeat + stores it DPAPI-encrypted.
    /// </summary>
    public async Task PairWithTokenAsync()
    {
        if (string.IsNullOrWhiteSpace(DeviceToken))
        {
            ErrorMessage = "Paste the device token from the web dashboard's Printer Setup page.";
            return;
        }

        // v0.7.21: the website's Printer Setup page hands the shopkeeper a
        // 64-hex PAIRING CODE. Pasting it into this (device-token) field sent it
        // as a Bearer credential -> guaranteed 401 "Unknown device token",
        // surfaced as the cryptic "Device token validation failed". Route the
        // paste to the ticket flow it actually belongs to.
        var trimmedSecret = PairingSecretSanitizer.Clean(DeviceToken);
        if (PairingInputClassifier.Classify(trimmedSecret) == PairingInputKind.PairingTicket)
        {
            DeviceToken = "";
            PairingTicket = trimmedSecret;
            if (string.IsNullOrWhiteSpace(DeviceName))
                DeviceName = Environment.MachineName;
            await PairWithTicketAsync();
            return;
        }

        ErrorMessage = null;
        IsPairing = true;
        try
        {
            await _printShopBackend.PairWithDeviceTokenAsync(trimmedSecret);
            // Phase 11 (P0 fix): see PairWithTicketAsync - start the pipeline
            // on pairing success.
            if (App.Current is App app) { await app.OnPairingSucceededAsync(); }
            _nav.NavigateTo("Overview");
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsPairing = false;
        }
    }

    // ──────────── Legacy email+password flow (kept for backward compat) ────────────
    [ObservableProperty] private string _email = "";
    [ObservableProperty] private string _password = "";

    /// <summary>
    /// Direct shopkeeper login (legacy). Used by HttpShopBackend against
    /// /api/v1/auth/login. Not the recommended flow for PrintEXE — prefer
    /// PairWithTicketAsync (v1 contract pairing-ticket flow).
    /// <para>Error mapping: network failures, timeouts and rate limiting get
    /// plain-language messages — the previous code surfaced raw exception
    /// strings ("No such host is known", HTTP status text), which read as
    /// "legacy login is broken" even when the cause was offline Wi-Fi.</para>
    /// </summary>
    public async Task SignInAsync()
    {
        if (string.IsNullOrWhiteSpace(Email) || string.IsNullOrWhiteSpace(Password))
        {
            ErrorMessage = "Enter your email and password.";
            return;
        }

        ErrorMessage = null;
        try
        {
            var session = await _shopBackend.LoginAsync(Email, Password);
            // Save credentials so the user doesn't need to log in every time.
            // MERGE into the existing bundle: StoredCredentials holds BOTH the
            // shopkeeper session and (if present) the paired device token —
            // saving a fresh bundle with only the Session silently wiped the
            // device token and broke the paired-device flow after a legacy
            // sign-in.
            var existing = await _store.LoadAsync();
            await _store.SaveAsync((existing ?? new StoredCredentials()) with { Session = session });
            _restoreState.Reset();
            // Phase 11 (P0 fix): legacy sign-in starts the LOCAL pipeline only
            // (session-only sign-in may be unpaired; the device-token cloud
            // connection stays stopped until pairing, same as the startup task).
            if (App.Current is App app) { await app.StartLocalPipelineAsync(); }
            // Device linking (Phase 3): land on the Device Link page when this
            // PC is not yet linked (State A — AuthenticatedUnlinked); the
            // shopkeeper clicks "Link this device" to register. If a device
            // token is already present (re-login on a linked PC), go straight
            // to Overview — the startup restore / DeviceLinkState will confirm
            // the link on the next heartbeat. No token is ever shown.
            var hasDeviceToken = existing?.DeviceToken is { Token: { Length: > 0 } };
            _nav.NavigateTo(hasDeviceToken ? "Overview" : "DeviceLink");
        }
        catch (PrintShopApiException ex)
        {
            ErrorMessage = ex.ErrorCode switch
            {
                "UNAUTHORIZED" => "Invalid email or password.",
                "RATE_LIMITED" => "Too many sign-in attempts. Please wait a minute and try again.",
                "VALIDATION_ERROR" => "Check the email address — it doesn't look valid.",
                _ => ex.Message,
            };
        }
        catch (HttpRequestException)
        {
            ErrorMessage = "Cannot reach the print shop server. Check your internet connection and try again.";
        }
        catch (TaskCanceledException)
        {
            ErrorMessage = "The server took too long to respond. Check your internet connection and try again.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Sign-in failed: {ex.Message}";
        }
    }
}
