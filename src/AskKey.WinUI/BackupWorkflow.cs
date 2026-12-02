using AskKey.Integrations;
using AskKey.Vault;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AskKeyApp;

internal static class BackupWorkflow
{
    internal static async Task ExportAsync(AppHost host)
    {
        try
        {
            using var activity = host.BeginActivity();
            var backup = await Task.Run(() => host.Vault.ExportBackup(
                host.ManagementAuthenticator(CredentialManagementCopy.ExportBackupReason), AskKeyVersion.Current));
            if (!await SaveRecoveryKeyAsync(backup.RecoveryKey)) return;
            var path = await FilePicker.SaveBackupAsync();
            if (path is null) return;
            await Task.Run(() => backup.Save(path));
            await Dialogs.InfoAsync(App.CurrentWindow, "Backup saved",
                Loc.F("Encrypted backup saved to {0}", path));
        }
        catch (Exception error) { host.ShowError(Message(error)); }
    }

    internal static async Task<bool> ImportAsync(AppHost host)
    {
        try
        {
            using var activity = host.BeginActivity();
            var path = await FilePicker.PickAsync("Restore encrypted backup", [".askkeybackup"]);
            if (path is null) return false;
            var key = await Dialogs.PasswordAsync(App.CurrentWindow, "Restore encrypted backup", "Recovery key", "Preview import");
            if (string.IsNullOrWhiteSpace(key)) return false;
            var plan = await Task.Run(() => host.Vault.PrepareBackupImport(path, key, Loc.T("from backup")));
            key = null;
            if (!await PreviewAsync(plan)) return false;
            await Task.Run(() => host.Vault.ImportBackup(plan,
                host.ManagementAuthenticator(CredentialManagementCopy.ImportBackupReason)));
            host.NotifyCredentialsChanged();
            await Dialogs.InfoAsync(App.CurrentWindow, "Backup imported",
                Loc.F("Imported {0} credentials. Skipped {1} existing or expired entries.", plan.ImportedCount, plan.SkippedCount));
            return true;
        }
        catch (Exception error) { host.ShowError(Message(error)); return false; }
    }

    internal static ContentDialog RecoveryKeyDialog(string key)
    {
        var fields = new StackPanel { Spacing = 14, MaxWidth = 460 };
        fields.Children.Add(Text("Keep this recovery key separately from the backup. It is shown only now and is required to restore it."));
        fields.Children.Add(new TextBlock { Text = key, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            FontSize = 19, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        var copy = new Button { Content = Loc.T("Copy recovery key") };
        copy.Click += (_, _) => ClipboardSafety.Copy(key);
        fields.Children.Add(copy);
        var savedRow = new Grid { ColumnSpacing = 12 };
        savedRow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        savedRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var savedLabel = Text("I saved the recovery key in a safe place");
        savedLabel.VerticalAlignment = VerticalAlignment.Center;
        var saved = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
        { IsChecked = false, Style = (Style)Application.Current.Resources["SettingsSwitchStyle"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(saved, savedLabel.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(saved, "BackupKeySavedToggle");
        Grid.SetColumn(saved, 1);
        savedRow.Children.Add(savedLabel);
        savedRow.Children.Add(saved);
        fields.Children.Add(savedRow);
        var dialog = Dialog("Save your recovery key", fields, "Save backup");
        dialog.IsPrimaryButtonEnabled = false;
        saved.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
        saved.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        return dialog;
    }

    private static async Task<bool> SaveRecoveryKeyAsync(string key)
        => await RecoveryKeyDialog(key).ShowAsync() == ContentDialogResult.Primary;

    internal static ContentDialog PreviewDialog(BackupImportPlan plan)
    {
        var fields = new StackPanel { Spacing = 12, MaxWidth = 460 };
        fields.Children.Add(Text(Loc.F("Backup created: {0}", plan.CreatedAt.ToLocalTime().ToString("g", Loc.Culture))));
        fields.Children.Add(Text(Loc.F("Credentials to import: {0} ({1} in recycle bin)\nEntries to skip: {2}\nNew groups: {3}",
            plan.ImportedCount, plan.RecycledCount, plan.SkippedCount, plan.NewGroupCount)));
        fields.Children.Add(Text("Existing credentials stay unchanged. Hidden credentials remain hidden."));
        if (plan.DowngradedCount > 0)
            fields.Children.Add(Text(Loc.F("Permanent grants changed to Ask: {0}", plan.DowngradedCount)));
        if (plan.Renamed.Count > 0)
        {
            fields.Children.Add(Text("Same name, different content — imported with these names:"));
            fields.Children.Add(new ScrollViewer { MaxHeight = 150, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = Text(string.Join('\n', plan.Renamed)) });
        }
        var dialog = Dialog("Preview import", fields, "Import backup");
        dialog.IsPrimaryButtonEnabled = plan.ImportedCount > 0 || plan.NewGroupCount > 0;
        return dialog;
    }

    private static async Task<bool> PreviewAsync(BackupImportPlan plan)
        => await PreviewDialog(plan).ShowAsync() == ContentDialogResult.Primary;
    private static TextBlock Text(string text) => new() { Text = Loc.T(text), TextWrapping = TextWrapping.Wrap };
    private static ContentDialog Dialog(string title, object content, string action) => new()
    {
        XamlRoot = App.CurrentWindow!.Content.XamlRoot, Title = Loc.T(title), Content = content,
        PrimaryButtonText = Loc.T(action), CloseButtonText = Loc.T("Cancel"), DefaultButton = ContentDialogButton.None,
        RequestedTheme = ((FrameworkElement)App.CurrentWindow.Content).RequestedTheme,
    };

    internal static string Message(Exception error) => error is BackupException backup ? backup.Error switch
    {
        BackupError.InvalidRecoveryKey => "Enter the 28-character recovery key supplied with this backup.",
        BackupError.RecoveryKeyTypo => "The recovery key has a typing error. Check it and try again.",
        BackupError.CannotOpen => "The recovery key does not match, or the backup is damaged.",
        BackupError.NewerVersion => "This backup needs a newer version of Ask Key.",
        BackupError.InvalidContents => "The backup contains invalid credential data. Nothing was imported.",
        BackupError.TooLarge => "Backups must be smaller than 128 MiB.",
        _ => "Your library changed after the preview. Preview the backup again before importing.",
    } : error.Message;
}
