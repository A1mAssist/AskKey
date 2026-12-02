using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AskKeyApp;

internal static class FilePicker
{
    public static async Task<string?> PickAsync(string title, string[]? extensions = null)
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            ViewMode = PickerViewMode.List,
        };
        foreach (var extension in extensions ?? new[] { ".env", ".txt", ".json", ".yaml", ".yml", ".toml", ".pem", ".key", "*" })
            picker.FileTypeFilter.Add(extension);
        var window = App.CurrentWindow;
        if (window is null) return null;
        InitializeWithWindow.Initialize(picker, WindowHelpers.Handle(window));
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public static async Task<string?> SaveBackupAsync()
    {
        var window = App.CurrentWindow;
        if (window is null) return null;
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = $"AskKey-{DateTime.Now:yyyy-MM-dd}",
        };
        picker.FileTypeChoices.Add(Loc.T("Encrypted backup"), new List<string> { ".askkeybackup" });
        InitializeWithWindow.Initialize(picker, WindowHelpers.Handle(window));
        return (await picker.PickSaveFileAsync())?.Path;
    }
}
