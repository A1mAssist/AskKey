namespace AskKey.Vault;

public sealed class BackupExport
{
    public byte[] FileBytes { get; }
    public string RecoveryKey { get; }
    internal BackupExport(byte[] fileBytes, string recoveryKey) => (FileBytes, RecoveryKey) = (fileBytes, recoveryKey);
    public override string ToString() => "BackupExport(redacted)";

    public void Save(string path)
    {
        path = Path.GetFullPath(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(FileBytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public sealed class BackupImportPlan
{
    public int ImportedCount => Records.Count;
    public int RecycledCount => Records.Count(r => r.DeletedAt is not null);
    public int SkippedCount { get; }
    public int DowngradedCount { get; }
    public int NewGroupCount { get; }
    public IReadOnlyList<string> Renamed { get; }
    public DateTimeOffset CreatedAt { get; }
    internal Vault Owner { get; }
    internal byte[] LibraryKey { get; }
    internal IReadOnlyList<CredentialRecord> Records { get; }
    internal string[] Groups { get; }
    internal string ExpectedState { get; }
    internal bool Committed { get; set; }

    internal BackupImportPlan(Vault owner, byte[] libraryKey, IReadOnlyList<CredentialRecord> records,
        string[] groups, string expectedState, int skipped, int downgraded, int newGroups,
        List<string> renamed, DateTimeOffset createdAt)
    {
        Owner = owner; LibraryKey = libraryKey; Records = records; Groups = groups; ExpectedState = expectedState;
        SkippedCount = skipped; DowngradedCount = downgraded; NewGroupCount = newGroups;
        Renamed = renamed.AsReadOnly(); CreatedAt = createdAt;
    }
}
