using System.Security.Cryptography;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using AskKey.Guard;
using AskKey.Broker.Approval;
using AskKey.Broker.FileWrite;
using AskKey.Broker.Protocol;
using AskKey.Broker.Runtime;
using AskKey.Broker.Transport;
using AskKey.Vault;

namespace AskKeyApp;

/// <summary>The single rule for the global shortcut: a preference is worth keeping
/// only while the shortcut is actually registered. Keeping this decision out of
/// the Win32 call lets it be tested directly.</summary>
internal static class HotkeyPreference
{
    public static string ToPersist(string requested, bool registered, string current)
        => registered ? requested : current;
}

/// <summary>Owns the App process: vault lifecycle, Broker, approval queue, tray and hotkey.</summary>
public sealed class AppHost : IDisposable
{
    public static AppHost Current { get; private set; } = null!;

    private readonly DispatcherQueue _dispatcher;
    private readonly Preferences _preferences = new();
    private readonly ManagementPrompt _authentication = new();
    private readonly UpdateActivity _updateActivity = new();
    private MainWindow? _mainWindow;
    private TrayHost? _tray;
    private GlobalHotkey? _hotkey;
    private CredentialExpiryReminderHost? _expiryReminders;
    private BrokerSocketServer? _broker;
    private BrokerFileWriteCoordinator? _fileWrites;
    private BrokerTextRuntime? _textRuntime;
    private SessionSwitchEventHandler? _sessionSwitchHandler;
    private PowerModeChangedEventHandler? _powerModeChangedHandler;
    private ApprovalWindow? _activeApproval;
    private bool _sessionLocked;
    private bool _lockedApprovalReminderPosted;
    private bool _localEraseRecoveryNoticeShown;
    private bool _legacyGroupRecoveryNoticeShown;
    private bool _reviewingLegacyGroups;
    private bool _helloAutoAttempted;
    private int _unlockInProgress;
    private readonly object _unlockCooldownGate = new();
    private DateTimeOffset _unlockCooldownUntil;
    private bool _disposed;
    private bool _started;
    private AppUpdateService? _updates;
    private int _pendingCount;

    public AppHost(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        Current = this;
        _authentication.EnterActivity = _updateActivity.Enter;
        Loc.LanguageChanged += OnLanguageChanged;
    }

    public global::AskKey.Vault.Vault Vault { get; } = global::AskKey.Vault.Vault.Shared;
    public Preferences Preferences => _preferences;
    public int PendingCount => _pendingCount;
    public bool IsAgentAccessPaused { get; private set; }
    public bool NeedsLegacyGroupRecovery => !Vault.IsLocked && Vault.HasLegacyCredentialGroups;

    /// <summary>True when high security mode prevented the automatic unlock at startup.</summary>
    public bool IsLockedAtStartup { get; private set; }

    /// <summary>True while the unlock prompt is up because an Agent request arrived
    /// while the vault was locked. The request that triggered it already failed;
    /// the Agent retries once the user approves.</summary>
    internal bool IsUnlockInProgress => Volatile.Read(ref _unlockInProgress) != 0;

    /// <summary>How long to wait before asking again after the user dismissed the
    /// prompt. A waiting Agent retries in a loop, and a prompt per retry would be
    /// an unanswerable wall of dialogs.</summary>
    private static readonly TimeSpan UnlockRetryCooldown = TimeSpan.FromSeconds(30);

    public event Action? PendingChanged;
    public event Action? CredentialsChanged;
    public event Action? AgentAccessChanged;
    public event Action? BrokerStateChanged;
    public event Action? LockStateChanged;
    public event Action? SettingsChanged;
    internal event Action? ManagementSessionEnded;

    public string? BrokerFailure { get; private set; }
    public string? BrokerPipeName => _broker?.PipeName;

    public void Start()
    {
        if (_started) return;
        _started = true;
        try
        {
            try
            {
                Vault.Unlock();
            }
            catch (AppKeyStoreException error) when (error.Error is AppKeyStoreError.PassphraseRequired
                                                      or AppKeyStoreError.PassphraseCancelled)
            {
                // High security mode: start the tray and Broker but leave the vault locked
                // until the user enters the passphrase. Agent requests fail closed until then.
                IsLockedAtStartup = true;
            }
            // The authenticated policy owns these; settings.json no longer does, so a hand-edited
            // file cannot lengthen a session or switch off read authentication.
            ApplySecurityPreferences();
            ConfigureApprovals();
            StartBroker();
            StartTrayAndHotkey();
            StartSessionPrivacyMonitor();
            _expiryReminders = new CredentialExpiryReminderHost(
                Vault, _dispatcher, (title, text) => _tray?.ShowNotification(title, text, ShowCredentials));
            _expiryReminders.Start();
            IsAgentAccessPaused = IsLockedAtStartup || SafeIsAgentAccessPaused();
            _tray?.UpdatePaused(IsAgentAccessPaused);
            RefreshPendingCount();
            PurgeExpiredCredentials();
            StartUpdateCheck();
        }
        catch (Exception error)
        {
            BrokerFailure = error.Message;
            ShowError(error.Message);
        }

        var background = Environment.GetCommandLineArgs().Any(argument =>
            string.Equals(argument, "--background", StringComparison.OrdinalIgnoreCase));
        var showWindow = !_preferences.HasCompletedOnboarding || !background;
        if (showWindow) ShowMainWindow();
        ExplainLocalEraseRecovery(background: !showWindow);
        ExplainLegacyGroupRecovery(background: !showWindow);
        if (!IsLockedAtStartup) return;
        if (!showWindow)
        {
            // A background start must not pop a dialog, but the user should know why
            // Agent requests fail until they open the app. Name only the method this
            // vault actually has, or the lock screen contradicts the notification.
            var hint = Vault.IsGuardUnlockEnabled
                ? Loc.T("Open Ask Key to unlock it with Windows Hello or your passphrase.")
                : Loc.T("Open Ask Key and enter your passphrase to unlock.");
            _tray?.ShowNotification(Loc.T("Ask Key is locked"), hint, ShowMainWindow);
        }
    }

    public void ShowMainWindow()
    {
        _mainWindow ??= new MainWindow(this);
        _mainWindow.ShowFromTray();
        PromptHelloIfAvailable();
    }

    /// <summary>Once enrolled, Hello is the default way in; the lock screen calls this when shown.</summary>
    public void PromptHelloIfAvailable()
    {
        if (!Vault.IsLocked || _helloAutoAttempted || !Vault.IsGuardUnlockEnabled) return;
        // An Agent request already opened a prompt; a second one would race it.
        if (IsUnlockInProgress) return;
        _ = AutoUnlockAsync();
    }

    /// <summary>
    /// Auto-prompt path. A failed Hello — no PIN configured, or the container not ready
    /// right after resume — must not leave the passphrase hidden behind one dead button.
    /// </summary>
    private async Task AutoUnlockAsync()
    {
        if (await UnlockWithHelloAsync()) return;
        _mainWindow?.RevealPassphrase();
    }

    /// <summary>
    /// An Agent request arrived while the vault was locked. Bring the user to the
    /// unlock prompt so they do not have to hunt for the tray icon, and let the
    /// request retry. Windows Hello needs an owner window, so the main window comes
    /// forward with it; there is no way to ask for user presence silently.
    /// </summary>
    private void RequestUnlockForAgent()
    {
        if (Interlocked.CompareExchange(ref _unlockInProgress, 1, 0) != 0) return;
        if (!_dispatcher.TryEnqueue(() =>
            {
                _mainWindow ??= new MainWindow(this);
                // ShowFromTray, not ShowMainWindow: ShowMainWindow would also prompt
                // for Hello, and that would race the prompt this request started.
                _mainWindow.ShowFromTray();
                if (!Vault.IsGuardUnlockEnabled)
                {
                    // No Hello enrollment: the lock screen owns the passphrase entry.\n                    // Bring it forward so the user can type it. The cooldown applies\n                    // here too: a waiting Agent retries in a loop, and re-activating\n                    // the window on every retry would fight the user's own work.
                    _mainWindow.FocusLock();
                    CooldownUnlockForAgent();
                    Interlocked.Exchange(ref _unlockInProgress, 0);
                    return;
                }
                _ = UnlockForAgentRequestAsync();
            }))
        {
            Interlocked.Exchange(ref _unlockInProgress, 0);
        }
    }

    /// <summary>
    /// The user dismissed the prompt, so wait before asking again. A waiting Agent
    /// retries in a loop, and a prompt per retry would be an unanswerable wall of
    /// dialogs.
    /// </summary>
    private void CooldownUnlockForAgent()
    {
        var until = DateTimeOffset.UtcNow + UnlockRetryCooldown;
        lock (_unlockCooldownGate)
        {
            if (until > _unlockCooldownUntil) _unlockCooldownUntil = until;
        }
    }

    private bool UnlockCooldownActive()
    {
        lock (_unlockCooldownGate)
        {
            return DateTimeOffset.UtcNow < _unlockCooldownUntil;
        }
    }

    private async Task UnlockForAgentRequestAsync()
    {
        var unlocked = false;
        try
        {
            unlocked = await UnlockWithHelloAsync();
            if (!unlocked)
            {
                CooldownUnlockForAgent();
                _mainWindow?.RevealPassphrase();
            }
        }
        finally
        {
            // A cancelled or failed prompt must not stop the next Agent request from
            // trying again. A successful unlock keeps the flag, so the lock screen
            // does not prompt a second time.
            if (!unlocked) _helloAutoAttempted = false;
            Interlocked.Exchange(ref _unlockInProgress, 0);
        }
    }

    /// <summary>
    /// Fails an Agent request closed while the vault is locked, after asking the user
    /// to unlock. The request is never executed in this state, so the Agent can retry
    /// the identical request once the unlock succeeds.
    /// </summary>
    private void EnsureUnlockedForAgent()
    {
        if (!Vault.IsLocked) return;
        if (!UnlockCooldownActive()) RequestUnlockForAgent();
        throw new BrokerProviderException(BrokerProviderError.VaultLocked);
    }

    public void ShowPendingRequests()
    {
        if (!RequireUnlocked()) return;
        ShowMainWindow();
        _mainWindow?.ShowActivity(ActivitySection.Pending);
    }

    public void ShowSettings()
    {
        if (!RequireUnlocked()) return;
        ShowMainWindow();
        _mainWindow?.ShowSettings();
    }

    public void ShowCredentials()
    {
        if (!RequireUnlocked()) return;
        ShowMainWindow();
        _mainWindow?.ShowCredentials();
    }

    public void ShowAgentAccess()
    {
        if (!RequireUnlocked()) return;
        ShowMainWindow();
        _mainWindow?.ShowAgentAccess();
    }

    private void ExplainLocalEraseRecovery(bool background = false)
    {
        if (Vault.IsLocked || !Vault.HasUnverifiedLocalEraseJournal || _localEraseRecoveryNoticeShown) return;
        _localEraseRecoveryNoticeShown = true;
        var message = Loc.T("Automatic erase recovery stopped because its record could not be verified. Your vault data was kept. Open Settings to keep this library or start a new erase.");
        if (background)
            _tray?.ShowNotification(Loc.T("Automatic erase recovery stopped"), message, ShowSettings);
        else
            Dialogs.ShowInfo(message);
    }

    public void KeepLocalLibrary()
    {
        using var activity = BeginActivity();
        Vault.KeepLocalLibrary(new ManagementAuthenticator(reason => _authentication.Confirm(Loc.T(reason))));
        SettingsChanged?.Invoke();
        _mainWindow?.RefreshAll();
    }

    private void ExplainLegacyGroupRecovery(bool background = false)
    {
        if (!NeedsLegacyGroupRecovery || _legacyGroupRecoveryNoticeShown) return;
        _legacyGroupRecoveryNoticeShown = true;
        var message = Loc.T("Legacy groups need your review before group changes or backups can continue. Your credentials remain available. Open Settings to review legacy groups.");
        if (background)
            _tray?.ShowNotification(Loc.T("Review legacy groups"), message, ShowSettings);
        else
            Dialogs.ShowInfo(message);
    }

    public async Task<bool> ReviewLegacyCredentialGroupsAsync(Microsoft.UI.Xaml.Window? owner = null)
    {
        if (!NeedsLegacyGroupRecovery) return true;
        if (_reviewingLegacyGroups) return false;
        _reviewingLegacyGroups = true;
        using var activity = BeginActivity();
        try
        {
            var fresh = new ManagementAuthenticator(reason => _authentication.Confirm(Loc.T(reason)));
            LegacyCredentialGroupMigrationPlan? plan;
            try { plan = PrepareLegacyCredentialGroupReview(Vault, fresh); }
            catch (VaultException error) when (error.Code is VaultErrorCode.DatabaseError
                or VaultErrorCode.DecryptionFailed or VaultErrorCode.InvalidCredentialName)
            {
                if (!await Dialogs.ConfirmAsync(owner ?? _mainWindow, "Legacy groups could not be reviewed",
                        "Discard only the unreadable legacy group configuration? Empty group names stored only there will be lost. Verified groups and all credentials will be kept. Cancel keeps the original configuration.",
                        "Discard legacy configuration", destructive: true)) return false;
                Vault.DiscardLegacyCredentialGroups(fresh);
                NotifyCredentialsChanged();
                return true;
            }
            if (plan is null) return true;
            var selected = await Dialogs.SelectLegacyCredentialGroupsAsync(owner ?? _mainWindow,
                plan.UnverifiedEmptyGroupNames, this);
            if (selected is null) return false;
            Vault.ConfirmLegacyCredentialGroupMigration(plan, selected, fresh);
            NotifyCredentialsChanged();
            return true;
        }
        catch (VaultException error) when (error.Code == VaultErrorCode.ManagementAuthenticationRequired)
        {
            return false;
        }
        catch (Exception error)
        {
            ShowError(error.Message);
            return false;
        }
        finally { _reviewingLegacyGroups = false; }
    }

    internal static LegacyCredentialGroupMigrationPlan? PrepareLegacyCredentialGroupReview(
        global::AskKey.Vault.Vault vault, ManagementAuthenticator fresh)
    {
        // One immediate confirmation covers opening management and preparing this review.
        var confirmed = false;
        var review = new ManagementAuthenticator(reason => confirmed || (confirmed = fresh.Confirm(reason)));
        if (!vault.HasActiveManagementSession)
            vault.BeginManagementSession(review, "Review legacy credential groups");
        return vault.PrepareLegacyCredentialGroupMigration(review);
    }

    /// <summary>Every content entry point goes through the lock screen while the vault is locked.</summary>
    private bool RequireUnlocked()
    {
        if (!Vault.IsLocked) return true;
        ShowMainWindow();
        _mainWindow?.FocusLock();
        return false;
    }

    public void CompleteOnboarding(bool launchAtLogin)
    {
        _preferences.HasCompletedOnboarding = true;
        _preferences.LaunchAtLogin = launchAtLogin;
        _preferences.Save();
        try
        {
            StartupRegistration.Apply(launchAtLogin);
        }
        catch (Exception error)
        {
            ShowError(error.Message);
        }
    }

    public void HideMainWindow() => _mainWindow?.HideToTray();

    public void Quit()
    {
        _mainWindow?.AllowClose();
        App.Current.Shutdown();
    }

    public async Task EraseLocalDataAsync(string confirmation, LocalVaultEraseLanguage language)
    {
        using var activity = BeginActivity();
        // Erasing is irreversible and must never inherit an open management session's
        // approval, so this asks Windows Hello even while a session is valid.
        if (!_authentication.Confirm(Loc.T("Erase the local Ask Key vault"))) return;
        if (!await UnlockAsync()) return;
        if (!Vault.HasActiveManagementSession)
        {
            Vault.BeginManagementSession(new ManagementAuthenticator(_ => true));
        }
        var unenrolled = await TryUnenrollGuardAsync();
        Vault.DisableGuardUnlock();
        Vault.EraseLocalLibrary(confirmation, language, new ManagementAuthenticator(_ => true));
        _expiryReminders?.ClearLedger();
        _preferences.HasCompletedOnboarding = false;
        _preferences.Save();
        // Erase replaces the vault key, so an enrollment the service still holds can never
        // match a new one. Say so instead of leaving the user to find it out later.
        Dialogs.ShowInfo(unenrolled
            ? "Local Ask Key data was erased. Ask Key will close."
            : Loc.F("Local Ask Key data was erased, but the Ask Key Guard service still holds "
                + "this account's Windows Hello enrollment. Windows Hello unlock cannot be "
                + "enabled again on this PC until an administrator removes {0}.",
                GuardPaths.DataRoot(GuardProtocol.IsDevelopmentEnvironment)
                    + "\\users\\" + (CurrentUserSid() ?? "<your account>")));
        Quit();
    }

    /// <summary>
    /// The passphrase is the only factor that opens a high-security vault. When it is
    /// gone, erase the unreadable ciphertext and drop the enrollment that can never
    /// match a new vault key.
    /// </summary>
    public async Task ForgotPassphraseAsync()
    {
        using var activity = BeginActivity();
        // The vault is locked here, so there is no management session to inherit. Still,
        // a reset destroys data: require Windows Hello exactly like an ordinary erase.
        if (!_authentication.Confirm(Loc.T("Erase the local Ask Key vault"))) return;
        var reset = await TryResetGuardAsync();
        var language = Loc.Current == AppLanguage.SimplifiedChinese
            ? LocalVaultEraseLanguage.SimplifiedChinese
            : LocalVaultEraseLanguage.English;
        Vault.ResetLocalLibrary(language.ConfirmationText(), language);
        _expiryReminders?.ClearLedger();
        _preferences.HasCompletedOnboarding = false;
        _preferences.Save();
        await Dialogs.InfoAsync(_mainWindow, "Local data erased", reset
            ? "Local Ask Key data was erased. Ask Key will close; start it again to set up a new passphrase."
            : Loc.F("Local Ask Key data was erased, but the Ask Key Guard service still holds "
                + "this account's Windows Hello enrollment. Windows Hello unlock cannot be "
                + "enabled again on this PC until an administrator removes {0}.",
                GuardPaths.DataRoot(GuardProtocol.IsDevelopmentEnvironment)
                    + "\\users\\" + (CurrentUserSid() ?? "<your account>")));
        Quit();
    }

    /// <summary>Drops a dead enrollment; the old proof can never be presented again.</summary>
    private async Task<bool> TryResetGuardAsync()
    {
        try
        {
            var guard = new GuardClient();
            var status = await Task.Run(guard.Status);
            if (!status.Ok) return false;
            if (status.Enrolled != true) return true;
            var challenge = await Task.Run(guard.Challenge);
            if (!challenge.Ok || challenge.Nonce is null) return false;
            var response = await Task.Run(() => guard.Reset(challenge.Nonce));
            return response.Ok;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return false;
        }
    }

    public bool ConfirmManagement(string reason)
        => !ManagementAuthenticationPolicy.RequiresConfirmation(Vault.HasActiveManagementSession, reason)
            || _authentication.Confirm(Loc.T(reason));

    /// <summary>
    /// A fresh Windows Hello confirmation that never reuses the management session. Used for
    /// settings that lower a protection boundary: inside a valid session
    /// <see cref="ConfirmManagement"/> would make a downgrade a one-click, lasting change.
    /// </summary>
    public bool ConfirmSensitiveSetting(string reason)
        => _authentication.Confirm(Loc.T(reason));

    public ManagementAuthenticator ManagementAuthenticator(string _)
        => ManagementAuthenticationPolicy.From(
            reason => _authentication.Confirm(Loc.T(reason)),
            () => Vault.HasActiveManagementSession);

    public bool EnsureManagementSession(string reason)
    {
        try
        {
            if (Vault.HasActiveManagementSession) return true;
            AuthenticateAndBeginManagement(reason);
            return Vault.HasActiveManagementSession;
        }
        catch (Exception error)
        {
            ShowError(error.Message);
            return false;
        }
    }

    public ManagementAuthenticator AuthenticateAndBeginManagement(string reason)
    {
        if (Vault.IsLocked) Vault.Unlock();
        var authenticator = ManagementAuthenticator(reason);
        Vault.BeginManagementSession(authenticator, reason);
        return authenticator;
    }

    /// <summary>
    /// Opens the vault with Windows Hello when enrolled. The passphrase is entered on the
    /// lock screen, which owns the UI while the vault stays locked.
    /// </summary>
    public async Task<bool> UnlockAsync()
    {
        if (!Vault.IsLocked) return true;
        if (await UnlockWithHelloAsync()) return true;
        // Keep the workspace covered; the lock screen is the only way in.
        _mainWindow?.RevealPassphrase();
        LockStateChanged?.Invoke();
        return false;
    }

    public async Task<bool> UnlockWithHelloAsync()
    {
        if (!Vault.IsLocked) return true;
        if (!Vault.IsGuardUnlockEnabled) return false;
        _helloAutoAttempted = true;
        var (unlocked, _) = await TryGuardUnlockAsync();
        return unlocked;
    }

    public async Task<(bool Ok, string? Error)> UnlockWithPassphraseAsync(string? passphrase)
    {
        using var activity = BeginActivity();
        if (!Vault.IsLocked) return (true, null);
        try
        {
            await Task.Run(() => Vault.Unlock(passphrase));
            CompleteUnlock();
            return (true, null);
        }
        catch (AppKeyStoreException error) when (error.Error == AppKeyStoreError.SecurityFailure)
        {
            // A wrong passphrase fails the AES-GCM tag, which surfaces as SecurityFailure.
            return (false, "The passphrase is wrong. Try again.");
        }
        catch (Exception error)
        {
            return (false, string.IsNullOrWhiteSpace(error.Message) ? "Ask Key could not unlock." : error.Message);
        }
    }

    private void ApplySecurityPreferences()
    {
        _preferences.AdoptSecurityPolicy(Vault.EffectivePolicy);
        Vault.SetManagementSessionIdleLimit(TimeSpan.FromSeconds(_preferences.SessionTimeoutSeconds));
        Vault.UpdateDefaultTimedAllowanceMinutes(_preferences.DefaultTimedAllowanceMinutes);
        Vault.ApprovalRequests.SetReadAuthenticationEnabled(_preferences.ReadApprovalAuthenticationEnabled);
    }

    /// <summary>Shared post-unlock state: the passphrase and Hello are both proof of possession.</summary>
    private void CompleteUnlock()
    {
        Vault.BeginManagementSession(new global::AskKey.Vault.ManagementAuthenticator(_ => true));
        IsLockedAtStartup = false;
        // A locked start could only read the strict defaults; the real policy arrives now.
        ApplySecurityPreferences();
        IsAgentAccessPaused = SafeIsAgentAccessPaused();
        _tray?.UpdatePaused(IsAgentAccessPaused);
        ExplainLegacyGroupRecovery();
        NotifyCredentialsChanged();
        RefreshPendingCount();
        AgentAccessChanged?.Invoke();
        LockStateChanged?.Invoke();
        ExplainAdoptedPause();
        ExplainLocalEraseRecovery();
    }

    /// <summary>
    /// A library created before the security policy existed loads paused on the first
    /// launch after the update. Say so, otherwise the pause reads like tampering. The
    /// flag clears as soon as the user resumes, so this only ever appears once.
    /// </summary>
    private void ExplainAdoptedPause()
    {
        if (!Vault.EffectivePolicy.AdoptedFromMissingRecord) return;
        if (!IsAgentAccessPaused) return;
        _ = Dialogs.InfoAsync(_mainWindow,
            Loc.T("Agent access is paused after this update"),
            Loc.T("Ask Key now keeps Agent-access and security settings in an encrypted, "
                + "authenticated policy, and starts paused until you confirm it is you. "
                + "Choose Resume Agent access to turn Agent access back on."));
    }

    /// <summary>Hello-unlocked path. A cancel stops; any failure falls through to the passphrase.</summary>
    private async Task<(bool Unlocked, bool Canceled)> TryGuardUnlockAsync()
    {
        using var activity = BeginActivity();
        if (!Vault.IsGuardUnlockEnabled) return (false, false);
        try
        {
            var guard = new GuardClient();
            // The nonce is taken before the prompt so a slow Hello prompt cannot
            // outlive the challenge it has to answer.
            var challenge = await Task.Run(guard.Challenge);
            if (!challenge.Ok || challenge.Nonce is null) return (false, false);
            var verified = await HelloKeyManager.VerifyAsync(
                "Unlock Ask Key with Windows Hello");
            if (verified.Canceled) return (false, true);
            if (!verified.Ok) return (false, false);
            var unlocked = await Task.Run(() => guard.Consume(challenge.Nonce));
            if (!unlocked.Ok || unlocked.Kek is null) return (false, false);
            try
            {
                Vault.UnlockWithGuard(unlocked.Kek);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(unlocked.Kek);
            }
            CompleteUnlock();
            return (true, false);
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return (false, false);
        }
    }

    /// <summary>High security is confirmed with the passphrase; Hello is only the optional startup factor.</summary>
    public async Task EnableHighSecurityAsync()
    {
        using var activity = BeginActivity();
        if (Vault.IsHighSecurityEnabled) return;
        var passphrase = await Dialogs.PasswordAsync(_mainWindow, "Set a passphrase",
            "Use at least 8 characters", "Continue");
        if (passphrase is null) return;
        if (passphrase.Length < 8)
        {
            ShowError("Use at least 8 characters.");
            return;
        }
        var confirm = await Dialogs.PasswordAsync(_mainWindow, "Confirm the passphrase", "Enter it again", "Save");
        if (confirm is null) return;
        if (!string.Equals(passphrase, confirm, StringComparison.Ordinal))
        {
            ShowError("The passphrases do not match.");
            return;
        }
        try
        {
            await Task.Run(() => Vault.EnableHighSecurity(passphrase));
            var hello = await EnableGuardUnlockAsync();
            Dialogs.ShowInfo(hello.Ok
                ? "High security mode is on. Windows Hello unlocks Ask Key at startup; the passphrase remains the recovery."
                : "High security mode is on. Enter the passphrase at startup. Windows Hello unlock was not enabled.");
            SettingsChanged?.Invoke();
        }
        catch (Exception error)
        {
            ShowError(error.Message);
        }
    }

    public async Task ChangePassphraseAsync()
    {
        using var activity = BeginActivity();
        if (!Vault.IsPassphraseProtected)
        {
            ShowError("Turn on high security mode first.");
            return;
        }
        var current = await Dialogs.PasswordAsync(_mainWindow, "Change passphrase", "Current passphrase", "Continue");
        if (current is null) return;
        try
        {
            await Task.Run(() => Vault.VerifyPassphrase(current));
        }
        catch (AppKeyStoreException error) when (error.Error == AppKeyStoreError.SecurityFailure)
        {
            ShowError("The current passphrase is wrong.");
            return;
        }
        catch (Exception error)
        {
            ShowError(error.Message);
            return;
        }
        var change = await Dialogs.NewPassphraseAsync(_mainWindow);
        if (change is null) return;
        if (change.New.Length < 8)
        {
            ShowError("Use at least 8 characters.");
            return;
        }
        if (!string.Equals(change.New, change.Confirmation, StringComparison.Ordinal))
        {
            ShowError("The passphrases do not match.");
            return;
        }
        try
        {
            await Task.Run(() => Vault.ChangePassphrase(current, change.New));
            Dialogs.ShowInfo("Passphrase changed.");
            SettingsChanged?.Invoke();
        }
        catch (AppKeyStoreException error) when (error.Error == AppKeyStoreError.SecurityFailure)
        {
            ShowError("The current passphrase is wrong.");
        }
        catch (Exception error)
        {
            ShowError(error.Message);
        }
    }

    public async Task DisableHighSecurityAsync()
    {
        using var activity = BeginActivity();
        if (!Vault.IsHighSecurityEnabled) return;
        var passphrase = await Dialogs.PasswordAsync(_mainWindow, "Confirm your passphrase",
            "Enter your passphrase", "Turn off");
        if (passphrase is null) return;
        try
        {
            await Task.Run(() => Vault.DisableHighSecurity(passphrase));
            await TryUnenrollGuardAsync();
            Vault.DisableGuardUnlock();
            Dialogs.ShowInfo("High security mode is off. Ask Key unlocks with Windows DPAPI again.");
            SettingsChanged?.Invoke();
        }
        catch (Exception error)
        {
            ShowError(error.Message);
        }
    }

    /// <summary>The SID the guard service files this account's enrollment under.</summary>
    private static string? CurrentUserSid()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return identity.User?.Value;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes this account's guard enrollment before the vault key disappears.
    /// A failure here is not cosmetic: the service keeps the old vault-key proof,
    /// and erase replaces the vault key, so the stored proof could never match a
    /// new enrollment again. Callers that erase the vault must surface the failure.
    /// </summary>
    private async Task<bool> TryUnenrollGuardAsync()
    {
        if (Vault.IsLocked) return false;
        try
        {
            var guard = new GuardClient();
            var proof = Vault.CreateGuardEnrollmentProof();
            try
            {
                var response = await Task.Run(() => guard.Unenroll(proof));
                return response.Ok
                    || string.Equals(response.Error, GuardErrors.NotEnrolled, StringComparison.Ordinal);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(proof);
            }
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return false;
        }
    }

    /// <summary>
    /// Enrolls this account with the guard service and writes the guard copy of the
    /// vault key. High security stays enabled with the passphrase if this fails.
    /// </summary>
    public async Task<(bool Ok, string? Error)> EnableGuardUnlockAsync()
    {
        using var activity = BeginActivity();
        if (!Vault.IsHighSecurityEnabled) return (false, "Turn on high security mode first.");
        if (Vault.IsLocked) return (false, "Unlock Ask Key first.");
        if (!await HelloKeyManager.IsSupportedAsync())
            return (false, "Windows Hello is not set up for this account. Add a PIN in Windows Settings > Accounts > Sign-in options, then try again.");

        var guard = new GuardClient();
        try
        {
            var status = await Task.Run(guard.Status);
            if (!status.Ok)
                return (false, "Ask Key Guard is not available. Install the per-machine package to use Windows Hello unlock.");
        }
        catch (Exception error)
        {
            return (false, error.Message);
        }

        try
        {
            var challenge = await Task.Run(guard.Challenge);
            if (!challenge.Ok || challenge.Nonce is null)
                return (false, "Ask Key Guard did not issue a challenge.");
            var verified = await HelloKeyManager.VerifyAsync(
                "Turn on Windows Hello unlock for Ask Key");
            if (!verified.Ok) return (false, verified.Error);
            var proof = Vault.CreateGuardEnrollmentProof();
            GuardResponse enrolled;
            try
            {
                enrolled = await Task.Run(() => guard.ConsumeEnroll(challenge.Nonce, proof));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(proof);
            }
            if (!enrolled.Ok || enrolled.Kek is null)
                return (false, enrolled.Error == GuardErrors.BadProof
                    ? "Ask Key Guard rejected the enrollment for this vault key."
                    : "Ask Key Guard rejected the enrollment.");
            try
            {
                Vault.EnableGuardUnlock(enrolled.Kek);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(enrolled.Kek);
            }
            SettingsChanged?.Invoke();
            return (true, null);
        }
        catch (Exception error)
        {
            return (false, string.IsNullOrWhiteSpace(error.Message)
                ? "Windows Hello unlock could not be enabled."
                : error.Message);
        }
    }

    /// <summary>Removes the guard copy; the passphrase copy stays.</summary>
    public async Task DisableGuardUnlockAsync()
    {
        using var activity = BeginActivity();
        await TryUnenrollGuardAsync();
        Vault.DisableGuardUnlock();
        SettingsChanged?.Invoke();
    }

    public void ToggleAgentAccess()
    {
        if (!RequireUnlocked()) return;
        try
        {
            if (SafeIsAgentAccessPaused())
            {
                Vault.ResumeAgentAccess(ManagementAuthenticator(CredentialManagementCopy.ResumeReason));
                IsAgentAccessPaused = false;
            }
            else
            {
                Vault.PauseAgentAccess(ManagementAuthenticator(CredentialManagementCopy.PauseReason));
                IsAgentAccessPaused = true;
            }
            _tray?.UpdatePaused(IsAgentAccessPaused);
            AgentAccessChanged?.Invoke();
        }
        catch (Exception error)
        {
            ShowError(error.Message);
        }
    }

    public void RefreshPendingCount()
    {
        var count = Vault.ApprovalRequests.PendingRequests().Count;
        _pendingCount = count;
        if (count == 0) _lockedApprovalReminderPosted = false;
        _tray?.UpdatePendingCount(count);
        PendingChanged?.Invoke();
        if (count == 0) return;
        if (_sessionLocked)
        {
            ShowLockedApprovalReminder();
            return;
        }
        PresentNextApproval();
    }

    public BrokerCredentialWriteSummary? FrozenWriteSummary(BrokerPendingApproval pending)
    {
        try
        {
            return Vault.FrozenAgentWriteSummary(pending.Request.OperationId,
                pending.RequestId, pending.Capability);
        }
        catch (BrokerApprovalException)
        {
            return null;
        }
        catch (VaultException)
        {
            return null;
        }
    }

    public BrokerOrganizationSummary? FrozenOrganizationSummary(BrokerPendingApproval pending)
    {
        try
        {
            return Vault.FrozenAgentOrganizationSummary(pending.Request.OperationId,
                pending.RequestId, pending.Capability);
        }
        catch (BrokerApprovalException)
        {
            return null;
        }
        catch (VaultException)
        {
            return null;
        }
    }

    public BrokerFrozenFile RevealFileWrite(BrokerPendingApproval pending)
        => (_fileWrites ?? throw new BrokerFileWriteException(BrokerFileWriteError.RequestNotFound))
            .Reveal(pending.RequestId);

    public FrozenCredentialWrite RevealCredentialWrite(BrokerPendingApproval pending)
    {
        var authenticator = AuthenticateAndBeginManagement(CredentialManagementCopy.FrozenWriteRevealReason);
        return Vault.RevealFrozenCredentialWrite(pending.Request.OperationId,
            pending.RequestId, pending.Capability, authenticator);
    }

    public void NotifyCredentialsChanged()
    {
        CredentialsChanged?.Invoke();
        _mainWindow?.RefreshAll();
    }

    public void ShowError(string message) => Dialogs.ShowError(message);

    internal IDisposable BeginActivity() => _updateActivity.Enter();

    public AppUpdateService Updates => _updates ??= new AppUpdateService(
        VelopackUpdateFeed.TryCreate(), _updateActivity,
        () => Vault.ApprovalRequests.HasUnfinishedRequests || IsUnlockInProgress
            || _fileWrites?.HasPendingUploads == true);

    /// <summary>A published update is worth a tray balloon; a failed check is not worth
    /// an interruption. The manual button checks whether or not auto-check is on.</summary>
    private void StartUpdateCheck()
    {
        var updates = Updates;
        updates.UpdateFound += version => _dispatcher.TryEnqueue(() => _tray?.ShowNotification(
            Loc.F("Ask Key {0} is available", version),
            Loc.T("Open Settings to download and install it."),
            ShowSettings));
        if (!Preferences.AutoCheckUpdates) return;
        CheckUpdatesQuietly(updates);
    }

    internal void CheckUpdatesQuietly() => CheckUpdatesQuietly(Updates);

    private void CheckUpdatesQuietly(AppUpdateService updates) => _ = Task.Run(async () =>
    {
        try { await updates.CheckAsync(); }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
    });

    public void ApplyLanguage(string mode)
    {
        _preferences.LanguageMode = mode;
        _preferences.Save();
        Loc.SetMode(mode);
    }

    public void ApplyAppearance(string mode)
    {
        _preferences.AppearanceMode = mode;
        _preferences.Save();
        ThemeManager.Apply(mode, _mainWindow);
        _tray?.ApplyTheme(ThemeManager.IsDark);
    }

    private void OnLanguageChanged()
    {
        _mainWindow?.RefreshAll();
        _tray?.ApplyLanguage();
    }

    public void RetryBroker()
    {
        try
        {
            _broker?.Dispose();
            _broker = null;
            _fileWrites?.Dispose();
            _fileWrites = null;
            StartBroker();
            BrokerStateChanged?.Invoke();
        }
        catch (Exception error)
        {
            BrokerFailure = error.Message;
            ShowError(error.Message);
        }
    }

    public IReadOnlyList<BrokerPendingApproval> PendingApprovals()
        => Vault.ApprovalRequests.PendingRequests();

    public BrokerFileWriteSummary? FileWriteSummary(string requestId)
    {
        try
        {
            return _fileWrites?.Summary(requestId);
        }
        catch (BrokerFileWriteException)
        {
            return null;
        }
        catch (BrokerApprovalException)
        {
            return null;
        }
    }

    public void Decide(BrokerPendingApproval pending, BrokerApprovalDecision decision, GroupAllowanceProposal? group = null)
    {
        _ = Task.Run(() =>
        {
            try
            {
                using var activity = BeginActivity();
                if (decision.Kind != BrokerApprovalDecisionKind.Deny
                    && pending.Request.Operation != BrokerApprovalOperation.Read
                    && !ApprovalDetailsContent.CanApprove(pending.Request.Operation,
                        FrozenWriteSummary(pending), FrozenOrganizationSummary(pending), FileWriteSummary(pending.RequestId)))
                {
                    _dispatcher.TryEnqueue(() => ShowError(Loc.T("The frozen changes are unavailable. Reject this request and ask the Agent to submit it again.")));
                    return;
                }
                if (group is not null)
                    Vault.ApproveGroupAllowance(pending, group, decision.Duration!.Value);
                else Vault.ApprovalRequests.Decide(pending.RequestId, pending.Capability, decision);
                if (decision.Kind != BrokerApprovalDecisionKind.Deny
                    && FileWriteSummary(pending.RequestId) is { } summary)
                {
                    _fileWrites!.Commit(pending.RequestId, pending.Capability, summary.Digest);
                }
            }
            catch (BrokerApprovalException error) when (error.Error == BrokerApprovalError.AuthenticationFailed)
            {
                _dispatcher.TryEnqueue(() => PresentApproval(pending));
                return;
            }
            catch (Exception error)
            {
                _dispatcher.TryEnqueue(() => ShowError(error.Message));
            }
            _dispatcher.TryEnqueue(() =>
            {
                RefreshPendingCount();
                NotifyCredentialsChanged();
            });
        });
    }

    private void ConfigureApprovals()
    {
        Vault.ApprovalRequests.ConfigureAuthentication(ConfirmAgentApproval);
        Vault.ApprovalRequests.ConfigureObservers(
            _ => _dispatcher.TryEnqueue(() =>
            {
                if (_sessionLocked && _pendingCount > 0) ShowLockedApprovalReminder();
            }),
            _ => _dispatcher.TryEnqueue(RefreshPendingCount));
        Vault.ApprovalRequests.AddOperationStateChanged((_, _, _) =>
            _dispatcher.TryEnqueue(() =>
            {
                RefreshPendingCount();
                NotifyCredentialsChanged();
            }));
    }

    /// <summary>
    /// A read approval inherits the open management session: the user already proved
    /// presence with Windows Hello when they unlocked, and the session window is the
    /// reuse period they chose. A write approval always asks again, because it hands
    /// an Agent plaintext or grants a lasting permission.
    /// </summary>
    private bool ConfirmAgentApproval(BrokerAuthenticationPurpose purpose)
    {
        if (!ManagementAuthenticationPolicy.RequiresApprovalConfirmation(
                Vault.HasActiveManagementSession, purpose))
        {
            return true;
        }
        return _authentication.Confirm(Loc.T(purpose == BrokerAuthenticationPurpose.ReadApproval
            ? "Approve this Agent read request"
            : global::AskKey.Vault.CredentialManagementCopy.AgentWriteApprovalReason));
    }

    private async void PresentNextApproval()
    {
        var pending = Vault.ApprovalRequests.PendingRequests().FirstOrDefault();
        if (pending is not null) await PresentApprovalAsync(pending);
    }

    public void ReviewApproval(BrokerPendingApproval pending)
    {
        if (_sessionLocked || Vault.IsLocked)
        {
            ShowLockedApprovalReminder();
            return;
        }
        _ = PresentApprovalAsync(pending);
    }

    private void PresentApproval(BrokerPendingApproval pending) => _ = PresentApprovalAsync(pending);

    private async Task PresentApprovalAsync(BrokerPendingApproval pending)
    {
        if (_sessionLocked || Vault.IsLocked || _activeApproval is not null) return;
        _mainWindow ??= new MainWindow(this);
        var window = new ApprovalWindow(this, pending);
        WindowHelpers.SetOwner(window, _mainWindow);
        _activeApproval = window;
        try
        {
            await window.ShowAsync();
        }
        finally
        {
            _activeApproval = null;
        }
    }

    private void StartSessionPrivacyMonitor()
    {
        _sessionSwitchHandler = (_, args) => _dispatcher.TryEnqueue(() => ApplySessionSwitch(args.Reason));
        SystemEvents.SessionSwitch += _sessionSwitchHandler;
        _powerModeChangedHandler = (_, args) =>
        {
            if (args.Mode == PowerModes.Suspend) _dispatcher.TryEnqueue(ApplyPowerSuspend);
        };
        SystemEvents.PowerModeChanged += _powerModeChangedHandler;
    }

    private void ApplyPowerSuspend()
    {
        EndManagementSessionForPrivacy();
        if (Vault.EffectivePolicy.EndTimedAllowancesOnLock)
            Vault.RevokeTimedAllowances();
    }

    internal void EndManagementSessionForPrivacy()
    {
        Vault.EndManagementSession();
        ManagementSessionEnded?.Invoke();
        _activeApproval?.DismissForPrivacy();
    }

    private void ApplySessionSwitch(SessionSwitchReason reason)
    {
        if (SessionPrivacyPolicy.HidesDetailedApprovals(reason))
        {
            _sessionLocked = true;
            // The management window is user-presence bound; a screen lock or
            // disconnect ends it even though the vault key stays resident for the
            // Broker. The next management action must confirm again.
            EndManagementSessionForPrivacy();
            // The vault stays unlocked for the Broker; this only takes back the read
            // allowances the user chose to end at lock.
            if (Vault.EffectivePolicy.EndTimedAllowancesOnLock)
                Vault.RevokeTimedAllowances();
            RefreshPendingCount();
            return;
        }

        if (!SessionPrivacyPolicy.RestoresDetailedApprovals(reason) || !_sessionLocked) return;
        _sessionLocked = false;
        _lockedApprovalReminderPosted = false;
        RefreshPendingCount();
    }

    private void ShowLockedApprovalReminder()
    {
        if (_lockedApprovalReminderPosted) return;
        _lockedApprovalReminderPosted = true;
        _tray?.ShowNotification(
            Loc.T("Ask Key needs your attention"),
            Loc.T("Open Ask Key to review pending requests."),
            ShowPendingRequests);
    }

    private void StartBroker()
    {
        // Outside development the host and helper must sit in an official install root
        // with the expected layout; a helper dropped next to a rewritten host fails here.
        _ = AppPaths.RequireOfficialHelperPath();
        var runtimeDirectory = Path.GetDirectoryName(BrokerConfiguration.ResolvePipeNameFile())!;
        Directory.CreateDirectory(runtimeDirectory);
        var staging = Path.Combine(runtimeDirectory, "file-write-staging");
        _fileWrites = new BrokerFileWriteCoordinator(
            staging,
            Vault.ApprovalRequests,
            () => _authentication.Confirm(Loc.T(
                global::AskKey.Vault.CredentialManagementCopy.FrozenWriteRevealReason)),
            file => Vault.CommitAgentFileWrite(file),
            (credentialId, previousDigest, request) =>
                Vault.SubmitFileWriteApprovalIfCurrent(credentialId, previousDigest, request),
            name => Vault.NormalizeAgentCreateCredentialName(name),
            credentialId => Vault.BrokerFileContentDigest(credentialId),
            completedFileCommit: (requestId, capability, digest) =>
                Vault.CompletedAgentFileWrite(requestId, capability, digest));
        _textRuntime = new BrokerTextRuntime((request, cancellation) =>
            MapProvider(() => Vault.BrokerTextCredentials(request, cancellation)),
            beforeRequest: EnsureUnlockedForAgent);
        var handler = new BrokerRequestHandler(
            catalog: cancellation =>
            {
                // Outside the try: a locked vault is not a denied read, so it must not
                // be recorded as one.
                EnsureUnlockedForAgent();
                try
                {
                    var catalog = Vault.BrokerCredentialCatalog(cancellation);
                    Vault.RecordCredentialAccess(CredentialAccessEvent.Create(
                        DateTimeOffset.UtcNow, null, CredentialAccessOperation.Catalog,
                        CredentialAccessResult.Allowed, null, null));
                    return catalog;
                }
                catch (VaultException error) when (error.Code == VaultErrorCode.AgentAccessPaused)
                {
                    Vault.RecordCredentialAccess(CredentialAccessEvent.Create(
                        DateTimeOffset.UtcNow, null, CredentialAccessOperation.Catalog,
                        CredentialAccessResult.Denied, null, null));
                    throw new BrokerProviderException(BrokerProviderError.AgentAccessPaused);
                }
            },
            requestStatus: (requestId, capability) =>
            {
                // The file-write receipt lives in the encrypted store, so it needs the
                // key; the approval state machine does not. A locked vault must still
                // answer a status poll, or a waiting Agent could never learn that its
                // request was denied.
                if (!Vault.IsLocked
                    && Vault.CommittedAgentFileWriteStatus(requestId, capability) is { } completed)
                {
                    return completed;
                }
                try
                {
                    return Vault.ApprovalRequests.Status(requestId, capability);
                }
                catch (BrokerApprovalException error) when (error.Error == BrokerApprovalError.RequestNotFound)
                {
                    return Vault.BrokerRequests.Status(requestId, capability);
                }
            },
            catalogGroups: cancellation => Vault.BrokerCredentialGroups(cancellation),
            cancelRequest: (requestId, capability) =>
            {
                try
                {
                    return Vault.ApprovalRequests.Cancel(requestId, capability);
                }
                catch (BrokerApprovalException error) when (error.Error == BrokerApprovalError.RequestNotFound)
                {
                    return Vault.BrokerRequests.Cancel(requestId, capability);
                }
            },
            textRun: (request, channel, cancellation) => _textRuntime.Run(request, channel, cancellation),
            fileWrite: request =>
            {
                EnsureUnlockedForAgent();
                return _fileWrites.Handle(request);
            },
            submitTextWrite: (request, cancellation) =>
            {
                cancellation.Check();
                EnsureUnlockedForAgent();
                return MapProvider(() => Vault.RequestAgentTextWrite(request,
                    reference => _fileWrites.ResolveComponent(reference, request.OperationId)));
            },
            commitTextWrite: (request, requestId, capability) =>
            {
                EnsureUnlockedForAgent();
                return MapProvider(() => Vault.CommitAgentTextWrite(request, requestId, capability));
            },
            cancelTextWrite: (operationId, requestId, capability) =>
                MapProvider(() => Vault.CancelAgentTextWrite(operationId, requestId, capability)),
            enterActivity: () => _updateActivity.TryEnter()
                ?? throw new BrokerProviderException(BrokerProviderError.ResourceExhausted));

        var pipeName = "askkey-" + Guid.NewGuid().ToString("N");
        _broker = new BrokerSocketServer(pipeName, runtimeDirectory, handler, _ => { });
        _broker.Start();
        BrokerFailure = null;
        BrokerStateChanged?.Invoke();
    }

    private static T MapProvider<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (VaultException error)
        {
            throw new BrokerProviderException(error.Code switch
            {
                VaultErrorCode.AgentAccessPaused => BrokerProviderError.AgentAccessPaused,
                VaultErrorCode.VaultLocked => BrokerProviderError.VaultLocked,
                VaultErrorCode.CredentialUnavailable or VaultErrorCode.CredentialNotFound
                    => BrokerProviderError.RequestRejected,
                VaultErrorCode.CredentialNameConflict or VaultErrorCode.InvalidCredentialName
                    => BrokerProviderError.InvalidRequest,
                _ => BrokerProviderError.RequestRejected,
            });
        }
        catch (BrokerApprovalException error)
        {
            throw new BrokerProviderException(error.Error switch
            {
                BrokerApprovalError.CapacityReached => BrokerProviderError.ResourceExhausted,
                BrokerApprovalError.RequestNotFound => BrokerProviderError.RequestNotFound,
                BrokerApprovalError.AgentAccessPaused => BrokerProviderError.AgentAccessPaused,
                _ => BrokerProviderError.InvalidRequest,
            });
        }
    }

    private void StartTrayAndHotkey()
    {
        _mainWindow = new MainWindow(this);
        _tray = new TrayHost(WindowHelpers.Handle(_mainWindow),
            ShowMainWindow, ShowPendingRequests, ShowSettings, ToggleAgentAccess, Quit);
        _hotkey = new GlobalHotkey();
        _hotkey.Pressed += ShowMainWindow;
        var option = HotkeyOption.FromId(_preferences.HotkeyShortcut);
        if (!_hotkey.Register(option) && option != HotkeyOption.Disabled)
        {
            _mainWindow.HotkeyUnavailable();
        }
    }

    public void ApplyHotkey(string id)
    {
        var hotkey = _hotkey;
        var registered = hotkey is not null && hotkey.Register(HotkeyOption.FromId(id));
        var previous = _preferences.HotkeyShortcut;
        var persisted = HotkeyPreference.ToPersist(id, registered, previous);
        if (persisted != previous)
        {
            _preferences.HotkeyShortcut = persisted;
            _preferences.Save();
        }
        if (registered) return;
        if (hotkey is null) return;
        // The combination is owned by another program. Re-registering the previous
        // one keeps Ask Key's shortcut alive, and the refresh moves the combo box
        // back to it, so Settings cannot claim a shortcut that was never taken.
        hotkey.Register(HotkeyOption.FromId(persisted));
        _mainWindow?.HotkeyUnavailable();
        // MainWindow owns the settings view, so go through the refresh it exposes.
        _mainWindow?.RefreshAll();
    }

    private bool SafeIsAgentAccessPaused()
    {
        try
        {
            return Vault.IsAgentAccessPaused();
        }
        catch
        {
            return false;
        }
    }

    private void PurgeExpiredCredentials()
    {
        try
        {
            if (!Vault.IsLocked) Vault.PurgeExpiredRecycledCredentials();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loc.LanguageChanged -= OnLanguageChanged;
        if (_sessionSwitchHandler is not null)
        {
            SystemEvents.SessionSwitch -= _sessionSwitchHandler;
            _sessionSwitchHandler = null;
        }
        if (_powerModeChangedHandler is not null)
        {
            SystemEvents.PowerModeChanged -= _powerModeChangedHandler;
            _powerModeChangedHandler = null;
        }
        _expiryReminders?.Dispose();
        _hotkey?.Dispose();
        _tray?.Dispose();
        _fileWrites?.Dispose();
        _broker?.Dispose();
        _mainWindow?.AllowClose();
        _mainWindow?.Close();
        Vault.Dispose();
    }
}
