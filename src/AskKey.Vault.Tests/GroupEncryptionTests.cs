using System.Security.Cryptography;
using System.Text.Json;

namespace AskKey.Vault.Tests;

public sealed class GroupEncryptionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTripUsesAnIndependentVersionedKeyAndConfigPurpose(bool empty)
    {
        var key = TestCredentials.Key();
        var originalKey = key.ToArray();
        var groups = empty ? Array.Empty<string>() : new[] { "Empty", "Work", "研究" };
        var value = VaultGroups.Encrypt(groups, key);
        var encrypted = Convert.FromBase64String(value);

        Assert.Equal("credential_groups_v2", VaultGroups.ConfigKey);
        Assert.Equal(groups, VaultGroups.StoredGroups(value, key));
        Assert.Equal(originalKey, key);
        Assert.Throws<VaultException>(() => VaultCrypto.DecryptData(encrypted, key));
        Assert.Throws<VaultException>(() => VaultGroups.StoredGroups(value, TestCredentials.Key(2)));

        var groupKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, Array.Empty<byte>(),
            "AskKey credential groups v2"u8.ToArray());
        var plaintext = new byte[encrypted.Length - 28];
        using var aes = new AesGcm(groupKey, 16);
        aes.Decrypt(encrypted.AsSpan(0, 12), encrypted.AsSpan(12, plaintext.Length),
            encrypted.AsSpan(encrypted.Length - 16), plaintext, "AskKey config\0credential_groups_v2"u8);
        Assert.Equal(groups, JsonSerializer.Deserialize<string[]>(plaintext));
    }

    [Fact]
    public void CredentialCiphertextCannotBeSubstitutedForGroupConfiguration()
    {
        using var directory = new TestDirectory();
        var key = TestCredentials.Key();
        using var store = TestCredentials.NewStore(directory.Combine("vault.db"), key);
        var record = TestCredentials.Text(key, "Token", "[\"Injected group\"]");
        store.InsertCredential(record);
        var substituted = Convert.ToBase64String(record.EncryptedPayload);
        store.SetConfigValue(VaultGroups.ConfigKey, substituted);

        Assert.Equal(VaultErrorCode.DecryptionFailed,
            Assert.Throws<VaultException>(() => store.StoredCredentialGroups(key)).Code);
        Assert.Equal(substituted, store.ConfigValue(VaultGroups.ConfigKey));
        Assert.NotNull(store.FetchCredential(record.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DerivedKeyAloneDoesNotAuthenticateTheGroupPurpose(bool otherPurpose)
    {
        var key = TestCredentials.Key();
        var groupKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, Array.Empty<byte>(),
            "AskKey credential groups v2"u8.ToArray());
        var associatedData = otherPurpose ? "AskKey config\0other_config_v2"u8.ToArray() : Array.Empty<byte>();
        var foreign = VaultCrypto.Encrypt("[\"Injected group\"]"u8, groupKey, associatedData);

        Assert.Equal(VaultErrorCode.DecryptionFailed, Assert.Throws<VaultException>(() =>
            VaultGroups.StoredGroups(Convert.ToBase64String(foreign), key)).Code);
    }

    [Fact]
    public void InvalidVaultKeyLengthIsRejectedForReadsAndWrites()
    {
        var groups = new[] { "Work" };
        var value = VaultGroups.Encrypt(groups, TestCredentials.Key());
        Assert.Throws<VaultException>(() => VaultGroups.Encrypt(groups, new byte[31]));
        Assert.Throws<VaultException>(() => VaultGroups.StoredGroups(value, new byte[31]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyGroupsRemainIntactAndRequireConfirmedRecovery(bool hasVersionedGroups)
    {
        using var directory = new TestDirectory();
        var key = TestCredentials.Key();
        using var store = TestCredentials.NewStore(directory.Combine("vault.db"), key);
        var record = TestCredentials.Text(key, "Token", "synthetic", group: "Work");
        store.InsertCredential(record);
        var legacy = Convert.ToBase64String(VaultCrypto.Encrypt("[\"Empty legacy group\",\"Work\"]", key));
        store.SetConfigValue(VaultGroups.LegacyConfigKey, legacy);
        var versioned = hasVersionedGroups ? VaultGroups.Encrypt(new[] { "Empty current group" }, key) : null;
        store.SetConfigValue(VaultGroups.ConfigKey, versioned);
        using var vault = new Vault(store, key, deliveryRoot: directory.Combine("delivery"));
        vault.BeginManagementSession(ManagementAuthenticator.Allow);

        Assert.Equal("Work", Assert.Single(vault.ListTextCredentials()).GroupName);
        var error = Assert.Throws<VaultException>(() => vault.ListCredentialGroups());
        Assert.Equal(VaultErrorCode.DatabaseError, error.Code);
        Assert.Contains("confirmed recovery", error.Message);
        Assert.Throws<VaultException>(() => vault.CreateCredentialGroup("New", ManagementAuthenticator.Allow));
        Assert.Throws<VaultException>(() => vault.DeleteCredentialGroup("Work", ManagementAuthenticator.Allow));
        Assert.Throws<VaultException>(() => vault.ExportBackup(ManagementAuthenticator.Allow, "test"));
        vault.ResumeAgentAccess(ManagementAuthenticator.Allow);
        Assert.Throws<VaultException>(() => vault.BrokerCredentialGroups());
        Assert.Equal(legacy, store.ConfigValue(VaultGroups.LegacyConfigKey));
        Assert.Equal(versioned, store.ConfigValue(VaultGroups.ConfigKey));
        Assert.Equal("Work", VaultCrypto.Decrypt(store.FetchCredential(record.Id)!.EncryptedGroupName!, key));
    }

    [Fact]
    public void AuthenticatedCredentialGroupsWorkWithoutStoredConfiguration()
    {
        using var directory = new TestDirectory();
        var key = TestCredentials.Key();
        using var store = TestCredentials.NewStore(directory.Combine("vault.db"), key);
        store.InsertCredential(TestCredentials.Text(key, "Token", "synthetic", group: "Work"));
        using var vault = new Vault(store, key, deliveryRoot: directory.Combine("delivery"));
        vault.BeginManagementSession(ManagementAuthenticator.Allow);

        Assert.Empty(store.StoredCredentialGroups(key));
        Assert.Equal(new[] { "Work" }, vault.ListCredentialGroups());
        Assert.Null(store.ConfigValue(VaultGroups.ConfigKey));
    }

    [Fact]
    public void LegacyConfigAddedAfterBackupPreviewInvalidatesTheCommit()
    {
        using var sourceDirectory = new TestDirectory();
        using var targetDirectory = new TestDirectory();
        var sourceKey = TestCredentials.Key();
        var targetKey = TestCredentials.Key(2);
        using var sourceStore = TestCredentials.NewStore(sourceDirectory.Combine("vault.db"), sourceKey);
        using var targetStore = TestCredentials.NewStore(targetDirectory.Combine("vault.db"), targetKey);
        using var source = new Vault(sourceStore, sourceKey, deliveryRoot: sourceDirectory.Combine("delivery"));
        using var target = new Vault(targetStore, targetKey, deliveryRoot: targetDirectory.Combine("delivery"));
        source.BeginManagementSession(ManagementAuthenticator.Allow);
        target.BeginManagementSession(ManagementAuthenticator.Allow);
        source.CreateCredentialGroup("Incoming empty group", ManagementAuthenticator.Allow);
        var backup = source.ExportBackup(ManagementAuthenticator.Allow, "test");
        var plan = target.PrepareBackupImport(backup.FileBytes, backup.RecoveryKey);
        var legacy = Convert.ToBase64String(VaultCrypto.Encrypt("[\"Existing empty group\"]", targetKey));
        targetStore.SetConfigValue(VaultGroups.LegacyConfigKey, legacy);

        Assert.Equal(BackupError.LibraryChanged, Assert.Throws<BackupException>(() =>
            target.ImportBackup(plan, ManagementAuthenticator.Allow)).Error);
        Assert.Equal(legacy, targetStore.ConfigValue(VaultGroups.LegacyConfigKey));
        Assert.Null(targetStore.ConfigValue(VaultGroups.ConfigKey));
        Assert.Empty(targetStore.FetchAllCredentialsIncludingRecycled());
    }
}
