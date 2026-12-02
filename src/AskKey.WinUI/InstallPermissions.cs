using System.Diagnostics;

namespace AskKeyApp;

internal static class InstallPermissions
{
    internal static void RestoreCurrentInstall()
    {
        var directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "AskKey", "current");
        if (!string.Equals(directory, expected, StringComparison.OrdinalIgnoreCase)) return;
        if ((File.GetAttributes(Path.GetDirectoryName(directory)!) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The installation directory must not be a reparse point.");
        RestoreInheritance(directory);
    }

    internal static void RestoreInheritance(string directory)
    {
        var entries = Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
        });
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0
            || entries.Any(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            throw new IOException("The installation tree must not contain reparse points.");

        // Moving Velopack's private staging directory preserves its ACL instead of Program Files'.
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "icacls.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { directory, "/reset", "/T", "/Q" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Could not restore installation permissions.");
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("Could not restore installation permissions.");
    }
}
