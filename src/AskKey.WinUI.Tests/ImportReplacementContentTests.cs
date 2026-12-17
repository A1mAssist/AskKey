using AskKey.Vault;

namespace AskKeyApp.Tests;

public sealed class ImportReplacementContentTests
{
    [Fact]
    public void PreviewShowsAddsReplacementsRemovalsAndSavedMappingsWithoutValues()
    {
        var credential = new ManagedTextCredential
        {
            Id = "id", Name = "Deploy", UsageInstructions = "", PayloadKind = CredentialPayloadKind.Bundle,
            Components = new[]
            {
                new ManagedCredentialComponent
                {
                    Name = "Token", Kind = CredentialPayloadKind.Text,
                    Delivery = CredentialComponentDelivery.EnvironmentVariable("RESERVED"), Masked = false,
                    Value = new CredentialComponentValue.Text("old-secret"),
                },
                new ManagedCredentialComponent
                {
                    Name = "Removed", Kind = CredentialPayloadKind.Text, Delivery = CredentialComponentDelivery.None,
                },
            },
        };
        var imported = new[]
        {
            new CredentialComponentInput("New", new CredentialComponentValue.Text("new-secret"),
                CredentialComponentDelivery.EnvironmentVariable("RESERVED")),
            new CredentialComponentInput("TOKEN", new CredentialComponentValue.File("secret.pem", new byte[] { 1, 2 }),
                CredentialComponentDelivery.TemporaryFile("IMPORTED")),
        };

        var rows = ImportReplacementContent.Build(imported, credential);

        Assert.Equal(new[] { "New", "TOKEN", "Removed" }, rows.Select(row => row.Label));
        Assert.Contains("New\nkept in Ask Key only", rows[0].Text);
        Assert.Contains("Replaced\nDelivery: given to programs as environment variable RESERVED → given to programs as a temporary file (path in RESERVED)", rows[1].Text);
        Assert.Contains("Masking: Off", rows[1].Text);
        Assert.Contains("Removed", rows[2].Text);
        var shown = string.Join("\n", rows.Select(row => row.Text));
        Assert.DoesNotContain("old-secret", shown);
        Assert.DoesNotContain("new-secret", shown);
        Assert.DoesNotContain("secret.pem", shown);
        Assert.DoesNotContain("IMPORTED", shown);
    }

    [Fact]
    public void InvalidMappingsDoNotProduceAnApprovingPreview()
    {
        var credential = new ManagedTextCredential
        {
            Id = "id", Name = "Target", UsageInstructions = "", PayloadKind = CredentialPayloadKind.Bundle,
        };
        Assert.Throws<VaultException>(() => ImportReplacementContent.Build(new[]
        {
            new CredentialComponentInput("Item", new CredentialComponentValue.Text("secret"),
                CredentialComponentDelivery.EnvironmentVariable("INVALID-NAME")),
        }, credential));
    }
}
