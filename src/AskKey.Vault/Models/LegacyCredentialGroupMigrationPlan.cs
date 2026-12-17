namespace AskKey.Vault;

public sealed class LegacyCredentialGroupMigrationPlan
{
    internal Vault Owner { get; }
    internal byte[] LibraryKey { get; }
    internal string ExpectedState { get; }

    /// <summary>Unverified legacy names. Only names explicitly selected by the user may be recovered.</summary>
    public IReadOnlyList<string> UnverifiedEmptyGroupNames { get; }

    internal LegacyCredentialGroupMigrationPlan(Vault owner, byte[] libraryKey, string expectedState,
        IEnumerable<string> unverifiedEmptyGroupNames)
    {
        Owner = owner;
        LibraryKey = libraryKey;
        ExpectedState = expectedState;
        UnverifiedEmptyGroupNames = Array.AsReadOnly(unverifiedEmptyGroupNames.ToArray());
    }
}
