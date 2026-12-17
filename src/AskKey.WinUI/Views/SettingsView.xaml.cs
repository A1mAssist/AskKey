using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using AskKey.Integrations;
using AskKey.Vault;

namespace AskKeyApp;

public partial class SettingsView : UserControl
{
    private const string RepositoryUrl = "https://github.com/A1mAssist/AskKey";
    private sealed record AllowanceOption(int Minutes, string Label);
    private sealed record UnlockDurationOption(int Minutes, string Label);
    private static string EraseConfirmation => EraseLanguage.ConfirmationText();
    private static LocalVaultEraseLanguage EraseLanguage =>
        Loc.Current == AppLanguage.SimplifiedChinese ? LocalVaultEraseLanguage.SimplifiedChinese : LocalVaultEraseLanguage.English;
    private readonly AppHost _host;
    private bool _loading;
    private CancellationTokenSource? _updateCancellation;

    public SettingsView(AppHost host)
    {
        _host = host;
        InitializeComponent();
        Loaded += (_, _) => Refresh();
        RefreshUpdateRow();
    }

    private void RefreshUpdateRow()
    {
        if (_updateCancellation is not null) return;
        var probe = _host.Updates.State;
        var available = probe.State == UpdateState.Available;
        UpdateInstallButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        CheckUpdateButton.IsEnabled = _host.Updates.IsSupported;
        var notes = ReleaseNotes.Select(probe.ReleaseNotes ?? "", Loc.Current == AppLanguage.SimplifiedChinese);
        ReleaseNotesText.Text = ReleaseNotes.PlainText(notes);
        ReleaseNotesPanel.Visibility = available && notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusText.Text = probe.State switch
        {
            UpdateState.Available => Loc.F("Version {0} is available.", probe.Version),
            // "Off" outranks a stale probe result: with auto-check off, a cached
            // UpToDate says nothing about what Ask Key is currently doing.
            _ when !_host.Preferences.AutoCheckUpdates => Loc.T("Automatic update checks are off."),
            UpdateState.UpToDate => Loc.T("Ask Key is up to date."),
            _ => Loc.T("This build cannot check for updates. Install the full package to enable them."),
        };
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = Loc.T("Checking for updates…");
        try
        {
            var probe = await _host.Updates.CheckAsync();
            if (probe.State == UpdateState.Unavailable)
            {
                UpdateStatusText.Text = Loc.T("Ask Key could not reach the update feed. Try again later.");
            }
        }
        catch (Exception error)
        {
            _host.ShowError(error.Message);
        }
        finally
        {
            RefreshUpdateRow();
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCancellation is not null) return;
        if (!await Dialogs.ConfirmAsync(App.CurrentWindow, Loc.T("Install the update"),
                Loc.T("Ask Key will close and reopen. Your credentials stay on this PC."),
                destructive: false)) return;
        using var cancellation = new CancellationTokenSource();
        _updateCancellation = cancellation;
        UpdateInstallButton.IsEnabled = false;
        CheckUpdateButton.IsEnabled = false;
        CancelUpdateButton.Visibility = Visibility.Visible;
        // Velopack reports download progress on a worker thread, so the text must be
        // marshalled onto the UI thread.
        void OnProgress(int percent) => DispatcherQueue.TryEnqueue(() =>
            UpdateStatusText.Text = Loc.F("Downloading the update… {0}%", percent));
        try
        {
            // Applies and exits this process, so nothing may follow it.
            await _host.Updates.DownloadAndRestartAsync(OnProgress,
                () => DispatcherQueue.TryEnqueue(() => UpdateStatusText.Text =
                    Loc.T("Waiting for approvals, running requests and authentication to finish…")), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            _host.ShowError(error.Message);
            RefreshUpdateRow();
        }
        finally
        {
            _updateCancellation = null;
            UpdateInstallButton.IsEnabled = true;
            CancelUpdateButton.Visibility = Visibility.Collapsed;
            RefreshUpdateRow();
        }
    }

    private void CancelUpdate_Click(object sender, RoutedEventArgs e) => _updateCancellation?.Cancel();

    private async void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        foreach (var button in BackupButtons.Children.OfType<Button>()) button.IsEnabled = false;
        try { await BackupWorkflow.ExportAsync(_host); }
        finally { foreach (var button in BackupButtons.Children.OfType<Button>()) button.IsEnabled = true; }
    }

    private async void ImportBackup_Click(object sender, RoutedEventArgs e)
    {
        foreach (var button in BackupButtons.Children.OfType<Button>()) button.IsEnabled = false;
        try { await BackupWorkflow.ImportAsync(_host); }
        finally { foreach (var button in BackupButtons.Children.OfType<Button>()) button.IsEnabled = true; }
    }

    public void Refresh()
    {
        _loading = true;
        try
        {
            AboutVersionText.Text = Loc.F("Ask Key for Windows {0}", AskKeyVersion.Current);
            RefreshUpdateRow();
            RefreshChoices();
            var preferences = _host.Preferences;
            LaunchToggle.IsChecked = preferences.LaunchAtLogin;
            AutoCheckUpdatesToggle.IsChecked = preferences.AutoCheckUpdates;
            HotkeyCombo.SelectedItem = HotkeyCombo.Items.OfType<HotkeyOption>()
                .FirstOrDefault(option => option.Id == preferences.HotkeyShortcut);
            AllowanceCombo.SelectedItem = AllowanceCombo.Items.OfType<AllowanceOption>()
                .FirstOrDefault(option => option.Minutes ==
                    (preferences.TimedAllowanceEnabled ? preferences.DefaultTimedAllowanceMinutes : 0))
                ?? AllowanceCombo.Items.OfType<AllowanceOption>().First();
            AllowanceLockToggle.IsChecked = preferences.EndTimedAllowancesOnLock;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AccessRecordsButton, Loc.T("Access records"));
            // The switch shows no text, so its accessible name comes from the row title.
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LaunchToggle, Loc.T("Launch at login"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ReadAuthToggle,
                Loc.T("Confirm before reading a credential"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AllowanceLockToggle,
                Loc.T("End timed allowances on lock"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HighSecurityToggle, Loc.T("High security mode"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AutoCheckUpdatesToggle,
                Loc.T("Check for updates automatically"));
            SelectTag(AppearanceCombo, preferences.AppearanceMode);
            SelectTag(LanguageCombo, preferences.LanguageMode);
            ErasePromptText.Text = Loc.F("Type {0} to confirm", EraseConfirmation);
            UnlockDurationCombo.SelectedItem = UnlockDurationCombo.Items.OfType<UnlockDurationOption>()
                .FirstOrDefault(option => option.Minutes * 60 == preferences.SessionTimeoutSeconds)
                ?? UnlockDurationCombo.Items.OfType<UnlockDurationOption>().First();
            ReadAuthToggle.IsChecked = preferences.ReadApprovalAuthenticationEnabled;
            var highSecurity = _host.Vault.IsHighSecurityEnabled;
            HighSecurityToggle.IsChecked = highSecurity;
            HighSecurityText.Text = Loc.T(highSecurity
                ? (_host.Vault.IsGuardUnlockEnabled
                    ? "A passphrase wraps the vault key. Windows Hello unlocks it at startup."
                    : "A passphrase wraps the vault key. Enter it once each launch; sensitive actions use Windows Hello.")
                : "Windows DPAPI wraps the vault key. Any program running as you can unwrap it.");
            ChangePassphraseRow.Visibility = ChangePassphraseDivider.Visibility =
                _host.Vault.IsPassphraseProtected ? Visibility.Visible : Visibility.Collapsed;
            var helloUnlock = _host.Vault.IsGuardUnlockEnabled;
            HelloUnlockToggle.IsChecked = helloUnlock;
            HelloUnlockToggle.IsEnabled = highSecurity;
            HelloUnlockText.Text = Loc.T(highSecurity
                ? (helloUnlock
                    ? "Windows Hello unlocks Ask Key at startup."
                    : "Use Windows Hello at startup. Requires the per-machine Ask Key Guard service.")
                : "Turn on high security mode first.");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                HelloUnlockToggle, Loc.T("Windows Hello unlock"));
            DataFolderText.Text = VaultConfiguration.Default.LocalApplicationDataDirectory;
            EraseRecoveryPanel.Visibility = _host.Vault.HasUnverifiedLocalEraseJournal ? Visibility.Visible : Visibility.Collapsed;
            LegacyGroupsPanel.Visibility = _host.NeedsLegacyGroupRecovery ? Visibility.Visible : Visibility.Collapsed;
            EraseConfirmPanel.Visibility = Visibility.Collapsed;
            EraseWordBox.Text = "";
            EraseFailureText.Visibility = Visibility.Collapsed;
            EraseConfirmButton.IsEnabled = false;
            EraseButton.IsEnabled = true;

            BrokerFailurePanel.Visibility = string.IsNullOrWhiteSpace(_host.BrokerFailure) ? Visibility.Collapsed : Visibility.Visible;
            BrokerFailureText.Text = Loc.T(_host.BrokerFailure ?? "");

            AccessRecordFailureText.Visibility = Visibility.Collapsed;
            if (_host.Vault.HasActiveManagementSession && _host.Vault.HasCredentialAccessRecordWriteFailure())
            {
                AccessRecordFailureText.Text = Loc.T("Ask Key could not persist the latest access record. Agent operations continue, but the audit history may be incomplete.");
                AccessRecordFailureText.Visibility = Visibility.Visible;
            }
        }
        catch
        {
        }
        finally
        {
            _loading = false;
        }
    }

    private void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enabled = LaunchToggle.IsChecked == true;
        _host.Preferences.LaunchAtLogin = enabled;
        _host.Preferences.Save();
        try { StartupRegistration.Apply(enabled); }
        catch (Exception error) { _host.ShowError(error.Message); }
    }

    private void AutoCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enabled = AutoCheckUpdatesToggle.IsChecked == true;
        _host.Preferences.AutoCheckUpdates = enabled;
        _host.Preferences.Save();
        // Turning it on should not wait for the next launch.
        if (enabled) _host.CheckUpdatesQuietly();
    }

    private void Hotkey_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || HotkeyCombo.SelectedItem is not HotkeyOption option) return;
        _host.ApplyHotkey(option.Id);
    }

    private void Allowance_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || AllowanceCombo.SelectedItem is not AllowanceOption option) return;
        var enabled = option.Minutes > 0;
        _host.Preferences.TimedAllowanceEnabled = enabled;
        if (enabled) _host.Preferences.DefaultTimedAllowanceMinutes = option.Minutes;
        SaveSecuritySettings("Manage timed allowances");
    }

    private void SaveSecuritySettings(string reason)
    {
        try { _host.Preferences.SaveSecuritySettings(_host, reason); }
        catch (Exception error) { _host.ShowError(error.Message); }
        finally
        {
            _host.Preferences.AdoptSecurityPolicy(_host.Vault.EffectivePolicy);
            Refresh();
        }
    }

    private void AllowanceLock_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _host.Preferences.EndTimedAllowancesOnLock = AllowanceLockToggle.IsChecked == true;
        SaveSecuritySettings("Manage timed allowance lock behavior");
    }

    private void UnlockDuration_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || UnlockDurationCombo.SelectedItem is not UnlockDurationOption option) return;
        _host.Preferences.SessionTimeoutSeconds = option.Minutes * 60;
        SaveSecuritySettings("Manage the management session window");
    }

    private void Appearance_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || AppearanceCombo.SelectedItem is not ComboBoxItem item) return;
        var mode = item.Tag as string ?? "system";
        _host.ApplyAppearance(mode);
    }

    private void Language_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageCombo.SelectedItem is not ComboBoxItem item) return;
        _host.ApplyLanguage(item.Tag as string ?? AppLanguage.System);
    }

    private void RefreshChoices()
    {
        HotkeyCombo.ItemsSource = HotkeyOption.AllLocalized;
        AllowanceCombo.ItemsSource = new[]
        {
            new AllowanceOption(0, Loc.T("Off")),
            new AllowanceOption(5, Loc.F("{0} minutes", 5)),
            new AllowanceOption(10, Loc.F("{0} minutes", 10)),
            new AllowanceOption(15, Loc.F("{0} minutes", 15)),
        };
        UnlockDurationCombo.ItemsSource = new[]
        {
            new UnlockDurationOption(5, Loc.F("{0} minutes", 5)),
            new UnlockDurationOption(15, Loc.F("{0} minutes", 15)),
            new UnlockDurationOption(30, Loc.F("{0} minutes", 30)),
            new UnlockDurationOption(60, Loc.F("{0} minutes", 60)),
        };
    }

    private static void SelectTag(ComboBox combo, string tag)
    {
        var selected = combo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.Ordinal))
            ?? combo.Items.OfType<ComboBoxItem>().FirstOrDefault();
        combo.SelectedItem = null;
        combo.SelectedItem = selected;
    }

    private async void HighSecurity_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            // The toggle already flipped; both flows re-read the real state in Refresh().
            if (_host.Vault.IsHighSecurityEnabled)
            {
                await _host.DisableHighSecurityAsync();
            }
            else
            {
                await _host.EnableHighSecurityAsync();
            }
        }
        catch (Exception error)
        {
            _host.ShowError(error.Message);
        }
        finally
        {
            Refresh();
        }
    }

    private async void ChangePassphrase_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        await _host.ChangePassphraseAsync();
        Refresh();
    }

    private async void HelloUnlock_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            if (HelloUnlockToggle.IsChecked == true)
            {
                var result = await _host.EnableGuardUnlockAsync();
                // A canceled Hello prompt is not an error; the toggle simply returns.
                if (result.Error is { } error) _host.ShowError(error);
            }
            else
            {
                await _host.DisableGuardUnlockAsync();
            }
        }
        catch (Exception error)
        {
            _host.ShowError(error.Message);
        }
        finally
        {
            Refresh();
        }
    }

    private async void ReadAuth_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enabled = ReadAuthToggle.IsChecked == true;
        if (!enabled)
        {
            var warning = Loc.T("Turning this off lets one click release Agent read requests without confirming it is you. Credential changes still require authentication.");
            if (!await Dialogs.ConfirmAsync(App.CurrentWindow, Loc.T("Confirm before reading a credential"),
                    warning, destructive: true))
            {
                _loading = true;
                ReadAuthToggle.IsChecked = true;
                _loading = false;
                return;
            }
            if (!_host.ConfirmSensitiveSetting("Disable system authentication for read approvals"))
            {
                _loading = true;
                ReadAuthToggle.IsChecked = true;
                _loading = false;
                return;
            }
        }
        _host.Preferences.ReadApprovalAuthenticationEnabled = enabled;
        SaveSecuritySettings("Manage read approval authentication");
    }

    private void OpenAccessRecords_Click(object sender, RoutedEventArgs e)
    {
        if (App.CurrentWindow is MainWindow window) window.ShowActivity(ActivitySection.AccessRecords);
    }

    private async void ClearAccess_Click(object sender, RoutedEventArgs e)
    {
        if (!await Dialogs.ConfirmAsync(App.CurrentWindow, Loc.T("Clear access records"),
                Loc.T("Clear all Ask Key access records? This cannot be undone."), destructive: true)) return;
        try
        {
            _host.Vault.ClearCredentialAccessRecords(_host.AuthenticateAndBeginManagement("Clear Ask Key access records"));
            _host.NotifyCredentialsChanged();
        }
        catch (Exception error)
        {
            _host.ShowError(error.Message);
        }
    }

    private void KeepLibrary_Click(object sender, RoutedEventArgs e)
    {
        try { _host.KeepLocalLibrary(); }
        catch (Exception error) { _host.ShowError(error.Message); }
    }

    private async void ReviewLegacyGroups_Click(object sender, RoutedEventArgs e)
        => await _host.ReviewLegacyCredentialGroupsAsync();

    private void Erase_Click(object sender, RoutedEventArgs e)
    {
        EraseFailureText.Visibility = Visibility.Collapsed;
        EraseConfirmPanel.Visibility = Visibility.Visible;
        EraseWordBox.Text = "";
        EraseButton.IsEnabled = false;
        EraseWordBox.Focus(FocusState.Programmatic);
    }

    private void EraseCancel_Click(object sender, RoutedEventArgs e)
    {
        EraseConfirmPanel.Visibility = Visibility.Collapsed;
        EraseWordBox.Text = "";
        EraseFailureText.Visibility = Visibility.Collapsed;
        EraseButton.IsEnabled = true;
    }

    private void EraseWord_TextChanged(object sender, TextChangedEventArgs e)
        => EraseConfirmButton.IsEnabled = string.Equals(EraseWordBox.Text, EraseConfirmation, StringComparison.Ordinal);

    private async void EraseConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (!string.Equals(EraseWordBox.Text, EraseConfirmation, StringComparison.Ordinal)) return;
        try
        {
            await _host.EraseLocalDataAsync(EraseConfirmation, EraseLanguage);
        }
        catch (Exception error)
        {
            EraseFailureText.Text = Loc.T(error.Message);
            EraseFailureText.Visibility = Visibility.Visible;
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = VaultConfiguration.Default.LocalApplicationDataDirectory;
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception error)
        {
            _host.ShowError(error.Message);
        }
    }

    private void OpenGitHub_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(RepositoryUrl) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            _host.ShowError(error.Message);
        }
    }

    private void RetryBroker_Click(object sender, RoutedEventArgs e)
    {
        _host.RetryBroker();
        Refresh();
    }
}
