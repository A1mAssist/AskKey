using System.Text.Json.Nodes;

namespace AskKey.Vault.Tests;

public sealed class LocalEraseJournalTests
{
    [Fact]
    public void SignedCheckpointsRoundTripAndEachEraseGetsANewNonce()
    {
        using var root = new TestDirectory();
        var path = root.Combine("lifecycle", "erase.journal");
        var key = TestCredentials.Key(71);
        string? nonce = null;
        using (var journal = new FileLocalVaultEraseJournalStore(path, key))
        {
            foreach (var state in Enum.GetValues<LocalVaultEraseState>())
            {
                journal.Save(state);
                using var reopened = new FileLocalVaultEraseJournalStore(path, key);
                Assert.Equal(state, reopened.Load());
                var savedNonce = JsonNode.Parse(File.ReadAllText(path))!["Nonce"]!.GetValue<string>();
                nonce ??= savedNonce;
                Assert.Equal(nonce, savedNonce);
                Assert.True(PrivateFileSystem.IsPrivateFile(path));
            }
        }
        using var nextErase = new FileLocalVaultEraseJournalStore(path, key);
        nextErase.Save(LocalVaultEraseState.Confirmed);
        Assert.NotEqual(nonce, JsonNode.Parse(File.ReadAllText(path))!["Nonce"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("state")]
    [InlineData("nonce")]
    [InlineData("tag")]
    [InlineData("version")]
    [InlineData("foreignKey")]
    [InlineData("legacy")]
    [InlineData("oversized")]
    public void UnauthenticatedOrModifiedRecordsFailClosed(string change)
    {
        using var root = new TestDirectory();
        var path = root.Combine("lifecycle", "erase.journal");
        var key = TestCredentials.Key(72);
        using var journal = new FileLocalVaultEraseJournalStore(path, key);
        journal.Save(LocalVaultEraseState.Confirmed);
        var envelope = JsonNode.Parse(File.ReadAllText(path))!;
        switch (change)
        {
            case "state": envelope["State"] = "deliveriesCleared"; break;
            case "nonce": envelope["Nonce"] = Convert.ToBase64String(new byte[32]); break;
            case "tag": envelope["Tag"] = Convert.ToBase64String(new byte[32]); break;
            case "version": envelope["Version"] = 2; break;
        }
        File.WriteAllText(path, change switch
        {
            "legacy" => "\"deliveriesCleared\"",
            "oversized" => new string(' ', 4097),
            _ => envelope.ToJsonString(),
        });
        using var reader = new FileLocalVaultEraseJournalStore(path,
            change == "foreignKey" ? TestCredentials.Key(73) : key);
        Assert.Equal(LocalVaultEraseError.InvalidJournal,
            Assert.Throws<LocalVaultEraseException>(() => reader.Load()).Error);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void ColdUnlockKeepsCredentialsWhenTheEraseJournalCannotBeVerified()
    {
        using var root = new TestDirectory();
        var config = new VaultConfiguration(root.Combine("appdata"), root.Combine("local"));
        PrivateFileSystem.CreatePrivateDirectory(config.ApplicationSupportDirectory);
        var key = TestCredentials.Key(74);
        var keys = new MemoryAppKeyStore { AppKey = key.ToArray() };
        string credentialId;
        using (var original = new Vault(TestCredentials.NewStore(config.VaultFile, key), key,
                   configuration: config, keyStore: keys, deliveryRoot: root.Combine("delivery1")))
        {
            original.BeginManagementSession(ManagementAuthenticator.Allow);
            credentialId = original.CreateTextCredential(new TextCredentialInput
                { Name = "Keep me", Value = "preserved" }, ManagementAuthenticator.Allow).Id;
        }
        using var journal = new FileLocalVaultEraseJournalStore(config.LocalEraseJournalFile, key);
        journal.Save(LocalVaultEraseState.Confirmed);
        File.WriteAllText(config.LocalEraseJournalFile, "\"deliveriesCleared\"");

        using var restarted = new Vault(TestCredentials.NewStore(root.Combine("dummy.db"), key),
            configuration: config, keyStore: keys, deliveryRoot: root.Combine("delivery2"));
        restarted.Unlock();

        Assert.False(restarted.IsLocked);
        Assert.True(restarted.HasUnverifiedLocalEraseJournal);
        restarted.BeginManagementSession(ManagementAuthenticator.Allow);
        Assert.Equal("preserved", restarted.RevealTextCredential(credentialId,
            ManagementAuthenticator.Allow).Value);
        Assert.NotNull(keys.AppKey);
        Assert.Equal(LocalVaultEraseError.AuthenticationRequired,
            Assert.Throws<LocalVaultEraseException>(() => restarted.KeepLocalLibrary(
                new ManagementAuthenticator(_ => false))).Error);
        Assert.True(File.Exists(config.LocalEraseJournalFile));

        restarted.KeepLocalLibrary(ManagementAuthenticator.Allow);

        Assert.False(restarted.HasUnverifiedLocalEraseJournal);
        Assert.False(File.Exists(config.LocalEraseJournalFile));
        Assert.True(File.Exists(config.VaultFile));
        Assert.Equal("preserved", restarted.RevealTextCredential(credentialId,
            ManagementAuthenticator.Allow).Value);
    }

    [Fact]
    public void AJournalCannotResumeWithoutTheVaultKey()
    {
        using var root = new TestDirectory();
        var config = new VaultConfiguration(root.Combine("appdata"), root.Combine("local"));
        PrivateFileSystem.CreatePrivateDirectory(config.ApplicationSupportDirectory);
        var key = TestCredentials.Key(75);
        using var vault = new Vault(TestCredentials.NewStore(config.VaultFile, key),
            configuration: config, keyStore: new MemoryAppKeyStore { AppKey = key },
            deliveryRoot: root.Combine("delivery"));
        using var journal = new FileLocalVaultEraseJournalStore(config.LocalEraseJournalFile, key);
        journal.Save(LocalVaultEraseState.DeliveriesCleared);

        Assert.Equal(LocalVaultEraseError.InvalidJournal,
            Assert.Throws<LocalVaultEraseException>(() => vault.RecoverInterruptedLocalErase()).Error);
        Assert.True(File.Exists(config.VaultFile));
        Assert.True(File.Exists(config.LocalEraseJournalFile));
    }

    [Fact]
    public void AVerifiedCheckpointResumesAfterAColdUnlock()
    {
        using var root = new TestDirectory();
        var config = new VaultConfiguration(root.Combine("appdata"), root.Combine("local"));
        PrivateFileSystem.CreatePrivateDirectory(config.ApplicationSupportDirectory);
        var key = TestCredentials.Key(78);
        var keys = new MemoryAppKeyStore { AppKey = key.ToArray() };
        using (var original = new Vault(TestCredentials.NewStore(config.VaultFile, key), key,
                   configuration: config, keyStore: keys, deliveryRoot: root.Combine("delivery1")))
        {
            original.BeginManagementSession(ManagementAuthenticator.Allow);
            original.CreateTextCredential(new() { Name = "Confirmed erase", Value = "delete synthetic" },
                ManagementAuthenticator.Allow);
        }
        using var journal = new FileLocalVaultEraseJournalStore(config.LocalEraseJournalFile, key);
        journal.Save(LocalVaultEraseState.DeliveriesCleared);
        using var restarted = new Vault(TestCredentials.NewStore(root.Combine("dummy.db"), key),
            configuration: config, keyStore: keys, deliveryRoot: root.Combine("delivery2"));

        restarted.Unlock();

        Assert.False(restarted.HasUnverifiedLocalEraseJournal);
        Assert.False(File.Exists(config.LocalEraseJournalFile));
        Assert.NotEqual(key, keys.AppKey);
        restarted.BeginManagementSession(ManagementAuthenticator.Allow);
        Assert.Empty(restarted.ListTextCredentials());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProtectedColdUnlockDoesNotTrustALegacyEraseCheckpoint(bool useGuard)
    {
        using var root = new TestDirectory();
        var config = new VaultConfiguration(root.Combine("appdata"), root.Combine("local"));
        PrivateFileSystem.CreatePrivateDirectory(config.ApplicationSupportDirectory);
        var key = TestCredentials.Key(77);
        var kek = TestCredentials.Key(117);
        const string passphrase = "synthetic test passphrase";
        string id;
        using (var original = new Vault(TestCredentials.NewStore(config.VaultFile, key), key,
                   configuration: config, keyStore: DpapiAppKeyStore.ForConfiguration(config),
                   deliveryRoot: root.Combine("delivery1")))
        {
            original.BeginManagementSession(ManagementAuthenticator.Allow);
            id = original.CreateTextCredential(new() { Name = "Protected", Value = "keep protected" },
                ManagementAuthenticator.Allow).Id;
            original.EnableHighSecurity(passphrase);
            original.EnableGuardUnlock(kek);
        }
        using var journal = new FileLocalVaultEraseJournalStore(config.LocalEraseJournalFile, key);
        journal.Save(LocalVaultEraseState.Confirmed);
        File.WriteAllText(config.LocalEraseJournalFile, "\"deliveriesCleared\"");
        using var restarted = new Vault(TestCredentials.NewStore(root.Combine("dummy.db"), key),
            configuration: config, keyStore: DpapiAppKeyStore.ForConfiguration(config),
            deliveryRoot: root.Combine("delivery2"));

        if (useGuard) restarted.UnlockWithGuard(kek);
        else restarted.Unlock(passphrase);

        Assert.False(restarted.IsLocked);
        Assert.True(restarted.HasUnverifiedLocalEraseJournal);
        Assert.True(restarted.IsPassphraseProtected);
        Assert.True(restarted.IsGuardUnlockEnabled);
        restarted.BeginManagementSession(ManagementAuthenticator.Allow);
        Assert.Equal("keep protected", restarted.RevealTextCredential(id,
            ManagementAuthenticator.Allow).Value);
    }

    [Fact]
    public void ANewConfirmedResetCanReplaceAnUnverifiedJournalWithoutTheOldKey()
    {
        using var root = new TestDirectory();
        var config = new VaultConfiguration(root.Combine("appdata"), root.Combine("local"));
        PrivateFileSystem.CreatePrivateDirectory(config.ApplicationSupportDirectory);
        var key = TestCredentials.Key(76);
        var keys = new MemoryAppKeyStore { AppKey = key };
        using var vault = new Vault(TestCredentials.NewStore(config.VaultFile, key),
            configuration: config, keyStore: keys, deliveryRoot: root.Combine("delivery"));
        using var journal = new FileLocalVaultEraseJournalStore(config.LocalEraseJournalFile, key);
        journal.Save(LocalVaultEraseState.Confirmed);
        File.WriteAllText(config.LocalEraseJournalFile, "\"deliveriesCleared\"");

        Assert.Equal(LocalVaultEraseError.ConfirmationMismatch,
            Assert.Throws<LocalVaultEraseException>(() => vault.ResetLocalLibrary("wrong",
                LocalVaultEraseLanguage.English)).Error);
        Assert.True(File.Exists(config.VaultFile));
        vault.ResetLocalLibrary("ERASE", LocalVaultEraseLanguage.English);

        Assert.False(File.Exists(config.VaultFile));
        Assert.False(File.Exists(config.LocalEraseJournalFile));
        Assert.Null(keys.AppKey);
    }
}
