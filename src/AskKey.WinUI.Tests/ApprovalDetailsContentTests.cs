using AskKey.Broker.Approval;
using AskKey.Broker.FileWrite;
using AskKey.Broker.Protocol;
using AskKey.Vault;
using Microsoft.Win32;

namespace AskKeyApp.Tests;

public sealed class ApprovalDetailsContentTests
{
    [Fact]
    public void ReadRowsNameTheRequesterAndShowTheDelivery()
    {
        var request = new BrokerApprovalOperationRequest("op", "credential", "credential",
            BrokerApprovalOperation.Read, "digest",
            credentialName: "Staging API", callerName: "Codex", callerPurpose: "Deploy staging",
            display: new BrokerApprovalOperationRequest.Display("deploy.sh", @"C:\repo", "deploy.sh",
                new[] { "STAGING_KEY" }, Array.Empty<string>()));
        var pending = new BrokerPendingApproval("request", "capability", request);

        var rows = ApprovalDetailsContent.Build(pending, null, null, null, false, 30);

        Assert.Contains(rows, row => row.Label == "Requested by" && row.Text.Contains("Codex"));
        Assert.Contains(rows, row => row.Label == "Purpose" && row.Text.Contains("Deploy staging"));
        Assert.Contains(rows, row => row.Label == "Command" && row.Code && row.Text == "deploy.sh");
        Assert.Contains(rows, row => row.Label == "Hands over" && row.Text.Contains("STAGING_KEY"));
    }

    [Fact]
    public void ModifyMarksReplacedValuesAndOnlyRevealsChangedValues()
    {
        var write = new BrokerCredentialWriteSummary
        {
            CredentialName = "Staging API",
            Operation = BrokerApprovalOperation.Modify,
            Before = new[]
            {
                Component("Token", "value-1"),
                Component("Region", "value-2"),
            },
            After = new[]
            {
                Component("Token", "value-3"),
                Component("Region", "value-2"),
            },
            BeforeDigest = "before",
            AfterDigest = "after",
        };
        var request = new BrokerApprovalOperationRequest("op", "credential", "credential",
            BrokerApprovalOperation.Modify, "digest",
            credentialName: "Staging API", callerName: "Codex");
        var pending = new BrokerPendingApproval("request", "capability", request);

        var rows = ApprovalDetailsContent.Build(pending, write, null, null, false, 30);

        Assert.True(ApprovalDetailsContent.HasRevealableValue(write));
        Assert.Contains(rows, row => row.Label == "Changes"
            && row.Text.Contains("Token · Replaced")
            && !row.Text.Contains("Region"));
    }

    [Fact]
    public void OrganizationMergeUsesTheBatchSummary()
    {
        var organization = new BrokerOrganizationSummary(new[]
        {
            new BrokerOrganizationSummary.Operation
            {
                OperationKind = BrokerOrganizationSummary.Kind.MergeGroup,
                From = "Old",
                To = "New",
                Members = 2,
                Nonvisible = 1,
                TargetMembers = 1,
                TargetNonvisible = 0,
            },
        });
        var request = new BrokerApprovalOperationRequest("op", "library", "library",
            BrokerApprovalOperation.Organize, "digest", callerName: "Codex");
        var pending = new BrokerPendingApproval("request", "capability", request);

        var rows = ApprovalDetailsContent.Build(pending, null, organization, null, false, 30);

        Assert.Contains(rows, row => row.Label == "Step 1"
            && row.Text.Contains("Codex asked to rename")
            && row.Text.Contains("Old")
            && row.Text.Contains("New"));
        Assert.Equal("1 step, one of which merges groups, affecting 1 hidden credential",
            ApprovalDetailsContent.Subtitle(pending, null, organization));
    }

    [Fact]
    public void DestructiveModifyUsesTheDestructiveAction()
    {
        var write = new BrokerCredentialWriteSummary
        {
            CredentialName = "Staging API",
            Operation = BrokerApprovalOperation.Modify,
            Before = new[] { Component("Token", "value-1") },
            After = Array.Empty<BrokerCredentialComponentSummary>(),
        };

        Assert.True(ApprovalDetailsContent.IsDestructive(BrokerApprovalOperation.Modify, write, null));
    }

    [Fact]
    public void DeleteIsDestructiveEvenWithoutAFrozenSummary()
    {
        Assert.True(ApprovalDetailsContent.IsDestructive(BrokerApprovalOperation.Delete, null, null));
    }

    [Fact]
    public void ValueOnlyModifyNamesTheReplacedValueAndUsesReplace()
    {
        var write = new BrokerCredentialWriteSummary
        {
            CredentialName = "Staging API",
            Operation = BrokerApprovalOperation.Modify,
            Before = new[] { Component("Token", "value-1") },
            After = new[] { Component("Token", "value-2") },
        };
        var request = new BrokerApprovalOperationRequest("op", "credential", "credential",
            BrokerApprovalOperation.Modify, "digest",
            credentialName: "Staging API", callerName: "Codex");
        var pending = new BrokerPendingApproval("request", "capability", request);

        Assert.True(ApprovalDetailsContent.IsValueOnlyModify(write));
        Assert.Equal("“Codex” wants to replace the value of “Staging API”",
            ApprovalDetailsContent.Title(pending, write));
    }

    [Theory]
    [InlineData(BrokerApprovalOperation.Create)]
    [InlineData(BrokerApprovalOperation.Modify)]
    [InlineData(BrokerApprovalOperation.Delete)]
    [InlineData(BrokerApprovalOperation.Organize)]
    public void MissingFrozenSummaryOffersNoApprovalPath(BrokerApprovalOperation operation)
    {
        Assert.False(ApprovalDetailsContent.CanApprove(operation, null, null, null));
        var pending = new BrokerPendingApproval("request", "capability",
            new BrokerApprovalOperationRequest("op", "id", "id", operation, "digest"));
        var rows = ApprovalDetailsContent.Build(pending, null, null, null, false, 30);
        Assert.Contains(rows, row => row.Text.Contains("unavailable"));
    }

    [Fact]
    public void ReadApprovalAndAvailableFrozenSummariesRemainUsable()
    {
        Assert.True(ApprovalDetailsContent.CanApprove(BrokerApprovalOperation.Read, null, null, null));
        Assert.True(ApprovalDetailsContent.CanApprove(BrokerApprovalOperation.Organize, null,
            new BrokerOrganizationSummary(Array.Empty<BrokerOrganizationSummary.Operation>()), null));
        var file = new BrokerFileWriteSummary
        {
            TargetId = "id", Operation = BrokerApprovalOperation.Modify, PayloadKind = BrokerCatalogPayloadKind.File,
            OriginalFilename = "file.pem", ByteCount = 4, Digest = "digest", PayloadMasked = true,
            State = BrokerRequestState.Pending,
        };
        Assert.True(ApprovalDetailsContent.CanApprove(BrokerApprovalOperation.Modify, null, null, file));
        Assert.False(ApprovalDetailsContent.CanApprove(BrokerApprovalOperation.Create, null, null, file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeliveryAndMaskingChangesShowBothStatesEvenWhenTheValueAlsoChanges(bool valueChanged)
    {
        var write = new BrokerCredentialWriteSummary
        {
            CredentialName = "Staging API", Operation = BrokerApprovalOperation.Modify,
            Before = new[] { Component("Token", "old", CredentialComponentDelivery.None) },
            After = new[] { Component("TOKEN", valueChanged ? "new" : "old",
                CredentialComponentDelivery.EnvironmentVariable("DEPLOY_KEY"), masked: false) },
        };
        var pending = new BrokerPendingApproval("request", "capability", new BrokerApprovalOperationRequest(
            "op", "id", "id", BrokerApprovalOperation.Modify, "digest", credentialName: write.CredentialName));

        var rows = ApprovalDetailsContent.Build(pending, write, null, null, false, 30);

        Assert.Contains(rows, row => row.Label == "Changes"
            && row.Text.Contains("Delivery: kept in Ask Key only, never given to agents → given to programs as environment variable DEPLOY_KEY")
            && row.Text.Contains("Masking: On → Off"));
        Assert.False(ApprovalDetailsContent.IsValueOnlyModify(write));
        Assert.Equal(valueChanged, ApprovalDetailsContent.HasRevealableValue(write));
    }

    private static BrokerCredentialComponentSummary Component(string name, string digest,
        CredentialComponentDelivery? delivery = null, bool masked = true) => new()
    {
        Name = name,
        PayloadKind = BrokerCatalogPayloadKind.Text,
        ByteCount = 4,
        Delivery = delivery ?? CredentialComponentDelivery.EnvironmentVariable("VALUE"),
        Masked = masked,
        ValueDigest = digest,
    };
}

public sealed class SessionPrivacyPolicyTests
{
    [Theory]
    [InlineData(SessionSwitchReason.SessionLock, true)]
    [InlineData(SessionSwitchReason.ConsoleDisconnect, true)]
    [InlineData(SessionSwitchReason.RemoteDisconnect, true)]
    [InlineData(SessionSwitchReason.SessionUnlock, false)]
    [InlineData(SessionSwitchReason.ConsoleConnect, false)]
    public void DetailedApprovalsAreHiddenWhileTheSessionIsAway(SessionSwitchReason reason, bool hidden)
    {
        Assert.Equal(hidden, SessionPrivacyPolicy.HidesDetailedApprovals(reason));
    }

    [Theory]
    [InlineData(SessionSwitchReason.SessionUnlock, true)]
    [InlineData(SessionSwitchReason.ConsoleConnect, true)]
    [InlineData(SessionSwitchReason.RemoteConnect, true)]
    [InlineData(SessionSwitchReason.SessionLock, false)]
    public void DetailedApprovalsReturnOnlyAfterTheSessionIsBack(SessionSwitchReason reason, bool restored)
    {
        Assert.Equal(restored, SessionPrivacyPolicy.RestoresDetailedApprovals(reason));
    }
}
