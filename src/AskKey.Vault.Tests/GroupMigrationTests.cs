using System.Text.Json;

namespace AskKey.Vault.Tests;

public sealed class GroupMigrationTests
{
    private sealed class Harness : IDisposable
    {
        public TestDirectory Root { get; } = new();
        public byte[] Key { get; } = TestCredentials.Key();
        public VaultStore Store { get; }
        public Vault Vault { get; }
        public string Legacy { get; }

        public Harness(params string[] legacyNames)
        {
            Store = TestCredentials.NewStore(Root.Combine("vault.db"), Key);
            Store.InsertCredential(TestCredentials.Text(Key, "Token", "synthetic", group: "Work"));
            Legacy = Convert.ToBase64String(VaultCrypto.Encrypt(JsonSerializer.SerializeToUtf8Bytes(legacyNames), Key));
            Store.SetConfigValue(VaultGroups.LegacyConfigKey, Legacy);
            Vault = new Vault(Store, Key, deliveryRoot: Root.Combine("delivery"));
            Vault.BeginManagementSession(ManagementAuthenticator.Allow);
        }

        public void Dispose()
        {
            Vault.Dispose();
            Root.Dispose();
        }
    }

    [Fact]
    public void ConfirmedMigrationKeepsReviewedEmptyGroupsAndAllAuthenticatedMemberGroups()
    {
        using var harness = new Harness("Keep empty", "Skip empty", "Work", "Archive", "Current empty");
        var recycled = TestCredentials.Text(harness.Key, "Recycled", "synthetic", group: "Archive");
        harness.Store.InsertCredential(recycled);
        harness.Store.RecycleCredential(recycled.Id, CredentialRecord.Timestamp(DateTimeOffset.UtcNow));
        harness.Store.SetConfigValue(VaultGroups.ConfigKey, VaultGroups.Encrypt(new[] { "Current empty" }, harness.Key));
        Assert.Equal(VaultErrorCode.ManagementAuthenticationRequired, Assert.Throws<VaultException>(() =>
            harness.Vault.PrepareLegacyCredentialGroupMigration(ManagementAuthenticator.Deny)).Code);
        var plan = Assert.IsType<LegacyCredentialGroupMigrationPlan>(
            harness.Vault.PrepareLegacyCredentialGroupMigration(ManagementAuthenticator.Allow));

        Assert.True(harness.Vault.HasLegacyCredentialGroups);
        Assert.Equal(new[] { "Keep empty", "Skip empty" }, plan.UnverifiedEmptyGroupNames);
        Assert.Throws<VaultException>(() => harness.Vault.ListCredentialGroups());
        Assert.Equal(VaultErrorCode.ManagementAuthenticationRequired, Assert.Throws<VaultException>(() =>
            harness.Vault.ConfirmLegacyCredentialGroupMigration(plan, new[] { "Keep empty" }, ManagementAuthenticator.Deny)).Code);
        Assert.Equal(VaultErrorCode.CredentialChanged, Assert.Throws<VaultException>(() =>
            harness.Vault.ConfirmLegacyCredentialGroupMigration(plan, new[] { "Unreviewed" }, ManagementAuthenticator.Allow)).Code);
        Assert.Equal(harness.Legacy, harness.Store.ConfigValue(VaultGroups.LegacyConfigKey));

        var confirmations = 0;
        harness.Vault.ConfirmLegacyCredentialGroupMigration(plan, new[] { "Keep empty" },
            new ManagementAuthenticator(reason =>
            {
                Assert.Equal("Recover legacy credential groups", reason);
                confirmations++;
                return true;
            }));

        Assert.Equal(1, confirmations);
        Assert.False(harness.Vault.HasLegacyCredentialGroups);
        Assert.Null(harness.Store.ConfigValue(VaultGroups.LegacyConfigKey));
        var expected = new[] { "Archive", "Current empty", "Keep empty", "Work" };
        Assert.Equal(expected, harness.Store.StoredCredentialGroups(harness.Key));
        Assert.Equal(expected, harness.Vault.ListCredentialGroups());
        Assert.Null(harness.Vault.PrepareLegacyCredentialGroupMigration(ManagementAuthenticator.Allow));
        var backup = harness.Vault.ExportBackup(ManagementAuthenticator.Allow, "test");
        using var recovery = BackupRecoveryKey.Parse(backup.RecoveryKey);
        using var snapshot = BackupFile.Open(backup.FileBytes, recovery);
        Assert.Equal(expected, snapshot.Groups);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("current")]
    [InlineData("credential")]
    public void ChangedLibraryCannotCommitAnOldReview(string changed)
    {
        using var harness = new Harness("Empty", "Work");
        var plan = Assert.IsType<LegacyCredentialGroupMigrationPlan>(
            harness.Vault.PrepareLegacyCredentialGroupMigration(ManagementAuthenticator.Allow));
        switch (changed)
        {
            case "legacy":
                harness.Store.SetConfigValue(VaultGroups.LegacyConfigKey,
                    Convert.ToBase64String(VaultCrypto.Encrypt("[\"Changed empty\"]", harness.Key)));
                break;
            case "current":
                harness.Store.SetConfigValue(VaultGroups.ConfigKey, VaultGroups.Encrypt(new[] { "Changed current" }, harness.Key));
                break;
            case "credential":
                harness.Store.InsertCredential(TestCredentials.Text(harness.Key, "Later", "synthetic", group: "Later group"));
                break;
        }
        var legacy = harness.Store.ConfigValue(VaultGroups.LegacyConfigKey);
        var current = harness.Store.ConfigValue(VaultGroups.ConfigKey);

        Assert.Equal(VaultErrorCode.CredentialChanged, Assert.Throws<VaultException>(() =>
            harness.Vault.ConfirmLegacyCredentialGroupMigration(plan, new[] { "Empty" }, ManagementAuthenticator.Allow)).Code);
        Assert.Equal(legacy, harness.Store.ConfigValue(VaultGroups.LegacyConfigKey));
        Assert.Equal(current, harness.Store.ConfigValue(VaultGroups.ConfigKey));
    }

    [Fact]
    public void FailedLegacyRemovalRollsBackTheVersionedWrite()
    {
        using var harness = new Harness("Empty", "Work");
        var plan = Assert.IsType<LegacyCredentialGroupMigrationPlan>(
            harness.Vault.PrepareLegacyCredentialGroupMigration(ManagementAuthenticator.Allow));
        harness.Store.Execute("""
            CREATE TRIGGER fail_legacy_group_removal BEFORE DELETE ON config
            WHEN OLD.key = 'credential_groups'
            BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;
            """);

        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            harness.Vault.ConfirmLegacyCredentialGroupMigration(plan, new[] { "Empty" }, ManagementAuthenticator.Allow));
        Assert.Equal(harness.Legacy, harness.Store.ConfigValue(VaultGroups.LegacyConfigKey));
        Assert.Null(harness.Store.ConfigValue(VaultGroups.ConfigKey));
        Assert.True(harness.Vault.HasLegacyCredentialGroups);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[\" padded \"]")]
    [InlineData("not json")]
    public void InvalidLegacyNamesStayInTheOriginalRecord(string json)
    {
        using var harness = new Harness();
        var legacy = Convert.ToBase64String(VaultCrypto.Encrypt(json, harness.Key));
        harness.Store.SetConfigValue(VaultGroups.LegacyConfigKey, legacy);

        Assert.Throws<VaultException>(() => harness.Vault.PrepareLegacyCredentialGroupMigration(ManagementAuthenticator.Allow));
        Assert.Equal(legacy, harness.Store.ConfigValue(VaultGroups.LegacyConfigKey));
        Assert.Null(harness.Store.ConfigValue(VaultGroups.ConfigKey));
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("oversized")]
    [InlineData("foreign")]
    [InlineData("credential")]
    public void DiscardRecoversUnreadableLegacyWithoutChangingAuthenticatedGroups(string invalidKind)
    {
        using var harness = new Harness();
        var recycled = TestCredentials.Text(harness.Key, "Recycled", "synthetic", group: "Archive");
        harness.Store.InsertCredential(recycled);
        harness.Store.RecycleCredential(recycled.Id, CredentialRecord.Timestamp(DateTimeOffset.UtcNow));
        var current = VaultGroups.Encrypt(new[] { "Current empty" }, harness.Key);
        harness.Store.SetConfigValue(VaultGroups.ConfigKey, current);
        harness.Store.SetConfigValue("unrelated", "retained");
        var legacy = invalidKind switch
        {
            "malformed" => "not base64",
            "oversized" => new string('A', VaultGroups.MaximumLegacyReviewCharacters + 1),
            "foreign" => Convert.ToBase64String(VaultCrypto.Encrypt("[\"Foreign empty\"]", TestCredentials.Key(2))),
            _ => Convert.ToBase64String(TestCredentials.Text(harness.Key, "Unrelated", "synthetic secret").EncryptedPayload),
        };
        harness.Store.SetConfigValue(VaultGroups.LegacyConfigKey, legacy);
        Assert.Throws<VaultException>(() => harness.Vault.PrepareLegacyCredentialGroupMigration(ManagementAuthenticator.Allow));
        Assert.Equal(legacy, harness.Store.ConfigValue(VaultGroups.LegacyConfigKey));

        var confirmations = 0;
        harness.Vault.DiscardLegacyCredentialGroups(new ManagementAuthenticator(reason =>
        {
            Assert.Equal("Discard unreadable legacy credential groups", reason);
            confirmations++;
            return true;
        }));

        Assert.Equal(1, confirmations);
        Assert.False(harness.Vault.HasLegacyCredentialGroups);
        Assert.Equal(current, harness.Store.ConfigValue(VaultGroups.ConfigKey));
        Assert.Equal("retained", harness.Store.ConfigValue("unrelated"));
        Assert.Equal(new[] { "Archive", "Current empty", "Work" }, harness.Vault.ListCredentialGroups());
        var backup = harness.Vault.ExportBackup(ManagementAuthenticator.Allow, "test");
        using var recovery = BackupRecoveryKey.Parse(backup.RecoveryKey);
        using var snapshot = BackupFile.Open(backup.FileBytes, recovery);
        Assert.Equal(new[] { "Archive", "Current empty", "Work" }, snapshot.Groups);
        Assert.Equal(2, snapshot.Credentials.Count);
    }

    [Fact]
    public void DiscardRequiresFreshAuthenticationAndAnActiveManagementSession()
    {
        using var harness = new Harness();
        const string legacy = "not base64";
        harness.Store.SetConfigValue(VaultGroups.LegacyConfigKey, legacy);

        Assert.Equal(VaultErrorCode.ManagementAuthenticationRequired, Assert.Throws<VaultException>(() =>
            harness.Vault.DiscardLegacyCredentialGroups(ManagementAuthenticator.Deny)).Code);
        Assert.Equal(legacy, harness.Store.ConfigValue(VaultGroups.LegacyConfigKey));
        Assert.Null(harness.Store.ConfigValue(VaultGroups.ConfigKey));

        harness.Vault.EndManagementSession();
        Assert.Equal(VaultErrorCode.ManagementAuthenticationRequired, Assert.Throws<VaultException>(() =>
            harness.Vault.DiscardLegacyCredentialGroups(ManagementAuthenticator.Allow)).Code);
        Assert.Equal(legacy, harness.Store.ConfigValue(VaultGroups.LegacyConfigKey));

        harness.Vault.BeginManagementSession(ManagementAuthenticator.Allow);
        harness.Vault.DiscardLegacyCredentialGroups(ManagementAuthenticator.Allow);
        Assert.Null(harness.Store.ConfigValue(VaultGroups.ConfigKey));
        Assert.Equal(new[] { "Work" }, harness.Vault.ListCredentialGroups());
    }

    [Fact]
    public void FailedDiscardRetainsLegacyAndReleasesTheExclusiveGate()
    {
        using var harness = new Harness();
        var wasPaused = harness.Vault.AgentAccessGate.IsPaused();
        const string legacy = "not base64";
        harness.Store.SetConfigValue(VaultGroups.LegacyConfigKey, legacy);
        harness.Store.Execute("""
            CREATE TRIGGER fail_legacy_group_discard BEFORE DELETE ON config
            WHEN OLD.key = 'credential_groups'
            BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;
            """);

        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            harness.Vault.DiscardLegacyCredentialGroups(ManagementAuthenticator.Allow));
        Assert.Equal(legacy, harness.Store.ConfigValue(VaultGroups.LegacyConfigKey));
        Assert.Equal(wasPaused, harness.Vault.AgentAccessGate.IsPaused());
        harness.Store.Execute("DROP TRIGGER fail_legacy_group_discard;");
        harness.Vault.DiscardLegacyCredentialGroups(ManagementAuthenticator.Allow);
        Assert.False(harness.Vault.HasLegacyCredentialGroups);
        Assert.Equal(wasPaused, harness.Vault.AgentAccessGate.IsPaused());
    }

    [Fact]
    public void ReviewBoundsAndManagementSessionAreRequired()
    {
        using var harness = new Harness();
        var tooMany = Enumerable.Range(0, VaultGroups.MaximumLegacyReviewGroups + 1).Select(index => $"Group {index}").ToArray();
        var legacy = Convert.ToBase64String(VaultCrypto.Encrypt(JsonSerializer.SerializeToUtf8Bytes(tooMany), harness.Key));
        harness.Store.SetConfigValue(VaultGroups.LegacyConfigKey, legacy);
        Assert.Throws<VaultException>(() => harness.Vault.PrepareLegacyCredentialGroupMigration(ManagementAuthenticator.Allow));
        Assert.Equal(legacy, harness.Store.ConfigValue(VaultGroups.LegacyConfigKey));
        Assert.Throws<VaultException>(() => VaultGroups.LegacyGroupsForReview(
            new string('A', VaultGroups.MaximumLegacyReviewCharacters + 1), harness.Key));

        harness.Vault.EndManagementSession();
        Assert.Equal(VaultErrorCode.ManagementAuthenticationRequired, Assert.Throws<VaultException>(() =>
            harness.Vault.PrepareLegacyCredentialGroupMigration(ManagementAuthenticator.Allow)).Code);
    }

    [Fact]
    public void AReviewCannotBeCommittedToAnotherVault()
    {
        using var source = new Harness("Empty");
        using var other = new Harness("Other empty");
        var plan = Assert.IsType<LegacyCredentialGroupMigrationPlan>(
            source.Vault.PrepareLegacyCredentialGroupMigration(ManagementAuthenticator.Allow));

        Assert.Equal(VaultErrorCode.CredentialChanged, Assert.Throws<VaultException>(() =>
            other.Vault.ConfirmLegacyCredentialGroupMigration(plan, new[] { "Empty" }, ManagementAuthenticator.Allow)).Code);
        Assert.Equal(other.Legacy, other.Store.ConfigValue(VaultGroups.LegacyConfigKey));
        Assert.Null(other.Store.ConfigValue(VaultGroups.ConfigKey));
    }
}
