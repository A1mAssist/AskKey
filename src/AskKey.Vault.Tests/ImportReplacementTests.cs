using AskKey.Vault;

namespace AskKey.Vault.Tests;

public sealed class ImportReplacementTests
{
    [Fact]
    public void MatchingNamesKeepDeliveryAndMaskingAfterUnicodeNormalization()
    {
        var existing = new[]
        {
            Stored("Café", CredentialComponentDelivery.None, masked: false),
            Stored("Path", CredentialComponentDelivery.TemporaryFile("OLD_PATH")),
        };
        var imported = new[]
        {
            Input(" CAFE\u0301 ", "new-value", "NEW_TOKEN"),
            Input("PATH", "new-path", "NEW_PATH"),
        };

        var saved = CredentialImportReplacement.Components(imported, existing);

        Assert.Equal(CredentialComponentDelivery.None, saved[0].Delivery);
        Assert.False(saved[0].Masked);
        Assert.Equal(CredentialComponentDelivery.TemporaryFile("OLD_PATH"), saved[1].Delivery);
        Assert.True(saved[1].Masked);
        Assert.Equal("new-value", Assert.IsType<CredentialComponentValue.Text>(saved[0].Value).Value);
    }

    [Fact]
    public void NewItemsCannotTakeRetainedMappingsEvenWhenTheyAppearFirst()
    {
        var existing = new[] { Stored("Token", CredentialComponentDelivery.EnvironmentVariable("RESERVED")) };
        var imported = new[]
        {
            Input("New", "new", "RESERVED"),
            Input("TOKEN", "replacement", "TOKEN"),
            Input("Free", "free", "FREE"),
        };

        var saved = CredentialBundleValidator.ValidatedComponents(CredentialImportReplacement.Components(imported, existing));

        Assert.Equal(CredentialComponentDelivery.None, saved[0].Delivery);
        Assert.Equal(CredentialComponentDelivery.EnvironmentVariable("RESERVED"), saved[1].Delivery);
        Assert.Equal(CredentialComponentDelivery.EnvironmentVariable("FREE"), saved[2].Delivery);
    }

    [Fact]
    public void FileReplacementsKeepTheVariableAsATemporaryFilePath()
    {
        var existing = new[] { Stored("Token", CredentialComponentDelivery.EnvironmentVariable("OLD_TOKEN"), masked: false) };
        var imported = new[]
        {
            new CredentialComponentInput("TOKEN", new CredentialComponentValue.File("key.pem", new byte[] { 1, 2 }),
                CredentialComponentDelivery.TemporaryFile("NEW_FILE")),
        };

        var saved = Assert.Single(CredentialBundleValidator.ValidatedComponents(
            CredentialImportReplacement.Components(imported, existing)));

        Assert.Equal(CredentialComponentDelivery.TemporaryFile("OLD_TOKEN"), saved.Delivery);
        Assert.False(saved.Masked);
    }

    [Fact]
    public void ReplacementKeepsCredentialMetadataAndRecomputesMappingsFromTheStoredRecord()
    {
        using var root = new TestDirectory();
        var key = TestCredentials.Key();
        var store = TestCredentials.NewStore(root.Combine("library.db"), key);
        using var vault = new Vault(store, key, deliveryRoot: root.Combine("deliveries"));
        vault.BeginManagementSession(ManagementAuthenticator.Allow);
        var expiry = DateTimeOffset.UtcNow.AddDays(30);
        var created = vault.CreateBundleCredential(new BundleCredentialInput
        {
            Name = "Import Target",
            Components = new[] { Input("Token", "old", "INITIAL") },
            UsageInstructions = "keep guidance",
            PrivateNotes = "keep notes",
            GroupName = "Keep Group",
            Permission = CredentialPermission.Hidden,
            ExpiresAt = expiry,
        }, ManagementAuthenticator.Allow);
        var current = store.FetchCredential(created.Id)!;
        current.EncryptedPayload = VaultCrypto.Encrypt(CredentialComponentsCodec.Encode(new[]
        {
            new CredentialComponentInput("Token", new CredentialComponentValue.Text("current"),
                CredentialComponentDelivery.None, masked: false),
        }), key);
        store.UpdateCredential(current);

        vault.ReplaceImportedBundleCredential(created.Id, new[] { Input("TOKEN", "imported", "ATTEMPTED") },
            ManagementAuthenticator.Allow);
        var saved = vault.RevealTextCredential(created.Id, ManagementAuthenticator.Allow);

        Assert.Equal(created.Name, saved.Name);
        Assert.Equal(created.GroupName, saved.GroupName);
        Assert.Equal(created.Permission, saved.Permission);
        Assert.Equal(created.ExpiresAt, saved.ExpiresAt);
        Assert.Equal("keep guidance", saved.UsageInstructions);
        Assert.Equal("keep notes", saved.PrivateNotes);
        var component = Assert.Single(saved.Components);
        Assert.Equal(CredentialComponentDelivery.None, component.Delivery);
        Assert.False(component.Masked);
        Assert.Equal("imported", Assert.IsType<CredentialComponentValue.Text>(component.Value).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacySingleCredentialsProjectTheirMappingWhenConvertedToBundles(bool file)
    {
        using var root = new TestDirectory();
        var key = TestCredentials.Key();
        var store = TestCredentials.NewStore(root.Combine("library.db"), key);
        using var vault = new Vault(store, key, deliveryRoot: root.Combine("deliveries"));
        vault.BeginManagementSession(ManagementAuthenticator.Allow);
        var created = file
            ? vault.CreateFileCredential(new FileCredentialInput
            {
                Name = "Legacy File", EnvironmentVariable = "LEGACY", Snapshot = new FileImport.FrozenFile("old.pem", new byte[] { 1 }),
            }, ManagementAuthenticator.Allow)
            : vault.CreateTextCredential(new TextCredentialInput
            {
                Name = "Legacy Text", EnvironmentVariable = "LEGACY", Value = "old",
            }, ManagementAuthenticator.Allow);

        vault.ReplaceImportedBundleCredential(created.Id, new[] { Input("legacy", "replacement", "IMPORTED") },
            ManagementAuthenticator.Allow);
        var saved = vault.RevealTextCredential(created.Id, ManagementAuthenticator.Allow);

        Assert.Equal(CredentialPayloadKind.Bundle, saved.PayloadKind);
        Assert.Null(saved.EnvironmentVariable);
        Assert.Null(saved.OriginalFilename);
        Assert.Null(saved.ByteSize);
        Assert.Null(saved.ContentDigest);
        Assert.Equal(file ? CredentialComponentDelivery.TemporaryFile("LEGACY")
            : CredentialComponentDelivery.EnvironmentVariable("LEGACY"), Assert.Single(saved.Components).Delivery);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutgoingHistoricalMaterialIsNotValidatedAgainstCurrentImportLimits(bool bundle)
    {
        using var root = new TestDirectory();
        var key = TestCredentials.Key();
        var store = TestCredentials.NewStore(root.Combine("library.db"), key);
        using var vault = new Vault(store, key, deliveryRoot: root.Combine("deliveries"));
        vault.BeginManagementSession(ManagementAuthenticator.Allow);
        var record = TestCredentials.Text(key, "Historical", bundle ? "" : new string('x', CredentialBundleValidator.MaximumMaterialBytes + 1),
            environment: "VALUE");
        if (bundle)
        {
            record.PayloadKind = "bundle";
            record.EncryptedPayload = VaultCrypto.Encrypt(CredentialComponentsCodec.Encode(
                Enumerable.Range(0, CredentialBundleValidator.MaximumComponents + 1)
                    .Select(index => Input("Item" + index, "old", "ITEM_" + index)).ToArray()), key);
        }
        store.InsertCredential(record);

        vault.ReplaceImportedBundleCredential(record.Id, new[] { Input("VALUE", "new", "IMPORTED") }, ManagementAuthenticator.Allow);

        var saved = vault.RevealTextCredential(record.Id, ManagementAuthenticator.Allow);
        Assert.Equal("new", Assert.IsType<CredentialComponentValue.Text>(Assert.Single(saved.Components).Value).Value);
    }

    [Fact]
    public void ReviewedReplacementKeepsTheReviewedMappingsAndMasking()
    {
        using var root = new TestDirectory();
        var key = TestCredentials.Key();
        var store = TestCredentials.NewStore(root.Combine("library.db"), key);
        using var vault = new Vault(store, key, deliveryRoot: root.Combine("deliveries"));
        vault.BeginManagementSession(ManagementAuthenticator.Allow);
        var created = vault.CreateBundleCredential(new BundleCredentialInput
        {
            Name = "Reviewed", Components = new[]
            {
                new CredentialComponentInput("Token", new CredentialComponentValue.Text("old"),
                    CredentialComponentDelivery.None, masked: false),
            },
        }, ManagementAuthenticator.Allow);
        var preview = vault.PreviewImportedBundleReplacement(created.Id);
        Assert.Null(Assert.Single(preview.Credential.Components).Value);

        vault.ReplaceImportedBundleCredential(created.Id, new[] { Input("TOKEN", "new", "IMPORTED") },
            ManagementAuthenticator.Allow, preview);

        var saved = Assert.Single(vault.RevealTextCredential(created.Id, ManagementAuthenticator.Allow).Components);
        Assert.Equal(CredentialComponentDelivery.None, saved.Delivery);
        Assert.False(saved.Masked);
        Assert.Equal("new", Assert.IsType<CredentialComponentValue.Text>(saved.Value).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangesAfterPreviewOrDuringAuthenticationRefuseReplacement(bool duringAuthentication)
    {
        using var root = new TestDirectory();
        var key = TestCredentials.Key();
        var store = TestCredentials.NewStore(root.Combine("library.db"), key);
        using var vault = new Vault(store, key, deliveryRoot: root.Combine("deliveries"));
        vault.BeginManagementSession(ManagementAuthenticator.Allow);
        var created = vault.CreateBundleCredential(new BundleCredentialInput
        {
            Name = "Changing", Components = new[] { Input("Token", "old", "REVIEWED") },
        }, ManagementAuthenticator.Allow);
        var preview = vault.PreviewImportedBundleReplacement(created.Id);
        void ChangeStoredCredential()
        {
            var record = store.FetchCredential(created.Id)!;
            record.EncryptedPayload = VaultCrypto.Encrypt(CredentialComponentsCodec.Encode(new[]
            {
                new CredentialComponentInput("Token", new CredentialComponentValue.Text("concurrent"),
                    CredentialComponentDelivery.EnvironmentVariable("UNREVIEWED"), masked: false),
            }), key);
            store.UpdateCredential(record);
        }
        if (!duringAuthentication) ChangeStoredCredential();
        vault.EndManagementSession();
        var prompts = 0;
        var auth = new ManagementAuthenticator(_ =>
        {
            prompts++;
            if (duringAuthentication) ChangeStoredCredential();
            return true;
        });
        vault.BeginManagementSession(auth, "Import a credential");
        var beforeFailure = store.FetchCredential(created.Id)!;

        var error = Assert.Throws<VaultException>(() => vault.ReplaceImportedBundleCredential(created.Id,
            new[] { Input("TOKEN", "imported", "IMPORTED") }, auth, preview));

        Assert.Equal(VaultErrorCode.CredentialChanged, error.Code);
        Assert.Equal(1, prompts);
        var afterFailure = store.FetchCredential(created.Id)!;
        Assert.Equal(beforeFailure.AuthenticationTag, afterFailure.AuthenticationTag);
        Assert.Equal(beforeFailure.EncryptedPayload, afterFailure.EncryptedPayload);
        Assert.Equal(beforeFailure.UpdatedAt, afterFailure.UpdatedAt);
        var saved = Assert.Single(vault.RevealTextCredential(created.Id, ManagementAuthenticator.Allow).Components);
        Assert.Equal(CredentialComponentDelivery.EnvironmentVariable("UNREVIEWED"), saved.Delivery);
        Assert.False(saved.Masked);
        Assert.Equal("concurrent", Assert.IsType<CredentialComponentValue.Text>(saved.Value).Value);

        var refreshed = vault.PreviewImportedBundleReplacement(created.Id);
        vault.ReplaceImportedBundleCredential(created.Id, new[] { Input("TOKEN", "imported", "IMPORTED") }, auth, refreshed);
        saved = Assert.Single(vault.RevealTextCredential(created.Id, ManagementAuthenticator.Allow).Components);
        Assert.Equal(CredentialComponentDelivery.EnvironmentVariable("UNREVIEWED"), saved.Delivery);
        Assert.False(saved.Masked);
        Assert.Equal("imported", Assert.IsType<CredentialComponentValue.Text>(saved.Value).Value);
    }

    [Fact]
    public void ReplacementWithoutAManagementSessionLeavesTheOriginalMaterialIntact()
    {
        using var root = new TestDirectory();
        var key = TestCredentials.Key();
        var store = TestCredentials.NewStore(root.Combine("library.db"), key);
        using var vault = new Vault(store, key, deliveryRoot: root.Combine("deliveries"));
        vault.BeginManagementSession(ManagementAuthenticator.Allow);
        var created = vault.CreateBundleCredential(new BundleCredentialInput
        {
            Name = "Keep", Components = new[] { Input("Token", "old", "OLD") },
        }, ManagementAuthenticator.Allow);

        vault.EndManagementSession();
        Assert.Throws<VaultException>(() => vault.ReplaceImportedBundleCredential(created.Id,
            new[] { Input("Token", "new", "NEW") }, ManagementAuthenticator.Deny));

        vault.BeginManagementSession(ManagementAuthenticator.Allow);
        var saved = Assert.Single(vault.RevealTextCredential(created.Id, ManagementAuthenticator.Allow).Components);
        Assert.Equal("old", Assert.IsType<CredentialComponentValue.Text>(saved.Value).Value);
        Assert.Equal(CredentialComponentDelivery.EnvironmentVariable("OLD"), saved.Delivery);
    }

    private static CredentialComponentInput Input(string name, string value, string variable)
        => new(name, new CredentialComponentValue.Text(value), CredentialComponentDelivery.EnvironmentVariable(variable));

    private static ManagedCredentialComponent Stored(string name, CredentialComponentDelivery delivery, bool masked = true)
        => new() { Name = name, Kind = CredentialPayloadKind.Text, Delivery = delivery, Masked = masked };
}
