using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace AskKey.Vault.Tests;

public sealed class BackupTests
{
    private static Vault Open(TestDirectory directory, byte seed = 1)
    {
        var key = TestCredentials.Key(seed);
        var vault = new Vault(TestCredentials.NewStore(directory.Combine("vault.db"), key), key,
            deliveryRoot: directory.Combine("delivery"));
        vault.BeginManagementSession(ManagementAuthenticator.Allow);
        return vault;
    }

    [Fact]
    public void RoundTripPreservesMaterialGroupsAndTrashButNotPermanentPermissions()
    {
        using var sourceDirectory = new TestDirectory();
        using var targetDirectory = new TestDirectory();
        using var source = Open(sourceDirectory);
        using var target = Open(targetDirectory, 8);
        source.CreateCredentialGroup("Empty", ManagementAuthenticator.Allow);
        source.CreateTextCredential(new() { Name = "Token", Value = "never-on-disk", PrivateNotes = "private",
            GroupName = "Services", Permission = CredentialPermission.Allowed, EnvironmentVariable = "TOKEN" }, ManagementAuthenticator.Allow);
        source.CreateFileCredential(new() { Name = "Key file", Snapshot = new("key.pem", [1, 2, 3]),
            Permission = CredentialPermission.Hidden }, ManagementAuthenticator.Allow);
        source.CreateBundleCredential(new() { Name = "Bundle", Components = [
            new("User", new CredentialComponentValue.Text("name"), CredentialComponentDelivery.None, false),
            new("File", new CredentialComponentValue.File("cert", [4, 5]), CredentialComponentDelivery.TemporaryFile("CERT"))] }, ManagementAuthenticator.Allow);
        var removed = source.CreateTextCredential(new() { Name = "Trash", Value = "old" }, ManagementAuthenticator.Allow);
        source.DeleteTextCredential(removed.Id, ManagementAuthenticator.Allow);
        var backup = source.ExportBackup(ManagementAuthenticator.Allow, "1.0.5");
        Assert.False(TestCredentials.ContainsBytes(backup.FileBytes, Encoding.UTF8.GetBytes("never-on-disk")));
        var path = sourceDirectory.Combine("roundtrip.askkeybackup");
        File.WriteAllText(path, "previous backup");
        backup.Save(path);
        var plan = target.PrepareBackupImport(path, backup.RecoveryKey);
        Assert.Equal(4, plan.ImportedCount);
        Assert.Equal(1, plan.RecycledCount);
        Assert.Equal(1, plan.DowngradedCount);
        target.ImportBackup(plan, ManagementAuthenticator.Allow);
        var credentials = target.ListTextCredentials();
        var token = target.RevealTextCredential(credentials.Single(c => c.Name == "Token").Id, ManagementAuthenticator.Allow);
        Assert.Equal("never-on-disk", token.Value);
        Assert.Equal("private", token.PrivateNotes);
        Assert.Equal("TOKEN", token.EnvironmentVariable);
        Assert.Equal(CredentialPermission.Ask, token.Permission);
        var file = target.RevealTextCredential(credentials.Single(c => c.Name == "Key file").Id, ManagementAuthenticator.Allow);
        Assert.Equal(CredentialPermission.Hidden, file.Permission);
        Assert.Equal(new byte[] { 1, 2, 3 }, file.FileBytes);
        var bundle = target.RevealTextCredential(credentials.Single(c => c.Name == "Bundle").Id, ManagementAuthenticator.Allow);
        Assert.False(bundle.Components[0].Masked);
        Assert.Equal(CredentialDeliveryKind.None, bundle.Components[0].Delivery.Kind);
        Assert.Equal("Trash", Assert.Single(target.ListRecycledTextCredentials()).Name);
        Assert.Contains("Empty", target.ListCredentialGroups());
        var repeated = target.PrepareBackupImport(backup.FileBytes, backup.RecoveryKey);
        Assert.Equal(0, repeated.ImportedCount);
        Assert.Equal(4, repeated.SkippedCount);
    }

    [Fact]
    public void ConflictsAreRenamedIdempotentlyAndRecycledDuplicatesStayRecycled()
    {
        using var a = new TestDirectory(); using var b = new TestDirectory();
        using var source = Open(a); using var target = Open(b);
        source.CreateTextCredential(new() { Name = "Token", Value = "incoming" }, ManagementAuthenticator.Allow);
        source.CreateTextCredential(new() { Name = "Deleted", Value = "same" }, ManagementAuthenticator.Allow);
        target.CreateTextCredential(new() { Name = "Token", Value = "existing" }, ManagementAuthenticator.Allow);
        var recycled = target.CreateTextCredential(new() { Name = "Deleted", Value = "same" }, ManagementAuthenticator.Allow);
        target.DeleteTextCredential(recycled.Id, ManagementAuthenticator.Allow);
        var backup = source.ExportBackup(ManagementAuthenticator.Allow, "test");
        var plan = target.PrepareBackupImport(backup.FileBytes, backup.RecoveryKey);
        Assert.Equal("Token (from backup)", Assert.Single(plan.Renamed));
        Assert.Equal(1, plan.SkippedCount);
        target.ImportBackup(plan, ManagementAuthenticator.Allow);
        Assert.Single(target.ListRecycledTextCredentials());
        var repeated = target.PrepareBackupImport(backup.FileBytes, backup.RecoveryKey);
        Assert.Equal(0, repeated.ImportedCount);
        Assert.Equal(2, repeated.SkippedCount);
    }

    [Fact]
    public void FreshAuthenticationAndUnchangedLibraryAreRequiredForCommit()
    {
        using var a = new TestDirectory(); using var b = new TestDirectory();
        using var source = Open(a); using var target = Open(b);
        source.CreateTextCredential(new() { Name = "Token", Value = "secret" }, ManagementAuthenticator.Allow);
        Assert.Throws<VaultException>(() => source.ExportBackup(ManagementAuthenticator.Deny, "test"));
        var backup = source.ExportBackup(ManagementAuthenticator.Allow, "test");
        var plan = target.PrepareBackupImport(backup.FileBytes, backup.RecoveryKey);
        Assert.Throws<VaultException>(() => target.ImportBackup(plan, ManagementAuthenticator.Deny));
        Assert.Empty(target.ListTextCredentials());
        target.CreateCredentialGroup("Changed", ManagementAuthenticator.Allow);
        Assert.Equal(BackupError.LibraryChanged, Assert.Throws<BackupException>(() =>
            target.ImportBackup(plan, ManagementAuthenticator.Allow)).Error);
        Assert.Empty(target.ListTextCredentials());
        target.EndManagementSession();
        plan = target.PrepareBackupImport(backup.FileBytes, backup.RecoveryKey);
        target.ImportBackup(plan, ManagementAuthenticator.Allow);
        Assert.Throws<VaultException>(() => target.PrepareBackupImport(backup.FileBytes, backup.RecoveryKey));
    }

    [Fact]
    public void FileAuthenticationAndRecoveryKeyChecksumRejectWrongInputs()
    {
        using var directory = new TestDirectory(); using var vault = Open(directory);
        var backup = vault.ExportBackup(ManagementAuthenticator.Allow, "test");
        using var wrongKey = BackupRecoveryKey.Generate();
        Assert.Equal(BackupError.CannotOpen, Assert.Throws<BackupException>(() =>
            vault.PrepareBackupImport(backup.FileBytes, wrongKey.Text)).Error);
        var tampered = backup.FileBytes.ToArray(); tampered[^1] ^= 1;
        Assert.Equal(BackupError.CannotOpen, Assert.Throws<BackupException>(() =>
            vault.PrepareBackupImport(tampered, backup.RecoveryKey)).Error);
        tampered = backup.FileBytes.ToArray(); tampered[13] ^= 1;
        Assert.Equal(BackupError.CannotOpen, Assert.Throws<BackupException>(() =>
            vault.PrepareBackupImport(tampered, backup.RecoveryKey)).Error);
        var typo = backup.RecoveryKey[..^1] + (backup.RecoveryKey[^1] == '0' ? '1' : '0');
        Assert.Equal(BackupError.RecoveryKeyTypo, Assert.Throws<BackupException>(() => BackupRecoveryKey.Parse(typo)).Error);
        using var parsed = BackupRecoveryKey.Parse(backup.RecoveryKey.ToLowerInvariant().Replace('-', ' '));
        Assert.Equal(backup.RecoveryKey, parsed.Text);
    }

    [Fact]
    public void SnapshotRejectsUnknownFieldsDuplicateNamesAndInvalidComponentMapping()
    {
        using var directory = new TestDirectory(); using var vault = Open(directory);
        vault.CreateTextCredential(new() { Name = "Token", Value = "secret" }, ManagementAuthenticator.Allow);
        var backup = vault.ExportBackup(ManagementAuthenticator.Allow, "test");
        using var key = BackupRecoveryKey.Parse(backup.RecoveryKey);
        using var snapshot = BackupFile.Open(backup.FileBytes, key);
        var node = JsonNode.Parse(snapshot.Encode())!;
        node["unknown"] = true;
        Assert.Throws<BackupException>(() => BackupSnapshot.Decode(Encoding.UTF8.GetBytes(node.ToJsonString())));
        node.AsObject().Remove("unknown");
        var credentials = node["credentials"]!.AsArray();
        credentials.Add(credentials[0]!.DeepClone());
        Assert.Throws<BackupException>(() => BackupSnapshot.Decode(Encoding.UTF8.GetBytes(node.ToJsonString())));
        credentials.RemoveAt(1);
        credentials[0]!["components"]![0]!["delivery"] = new JsonObject { ["type"] = "temporaryFile", ["name"] = "TOKEN" };
        Assert.Throws<BackupException>(() => BackupSnapshot.Decode(Encoding.UTF8.GetBytes(node.ToJsonString())));
    }

    [Fact]
    public void FailedInsertRollsBackEveryCredentialAndNewGroup()
    {
        using var a = new TestDirectory(); using var b = new TestDirectory();
        using var source = Open(a); using var target = Open(b);
        source.CreateTextCredential(new() { Name = "First", Value = "one", GroupName = "New group" }, ManagementAuthenticator.Allow);
        source.CreateTextCredential(new() { Name = "Second", Value = "two" }, ManagementAuthenticator.Allow);
        var backup = source.ExportBackup(ManagementAuthenticator.Allow, "test");
        var plan = target.PrepareBackupImport(backup.FileBytes, backup.RecoveryKey);
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={b.Combine("vault.db")}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail_second BEFORE INSERT ON credentials WHEN (SELECT COUNT(*) FROM credentials) = 1 BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;";
        command.ExecuteNonQuery();
        Assert.ThrowsAny<Exception>(() => target.ImportBackup(plan, ManagementAuthenticator.Allow));
        Assert.Empty(target.ListTextCredentials());
        Assert.Empty(target.ListCredentialGroups());
    }
}
