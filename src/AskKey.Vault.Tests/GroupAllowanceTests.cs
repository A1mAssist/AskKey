using AskKey.Broker.Approval;
using Xunit;

namespace AskKey.Vault.Tests;

public sealed class GroupAllowanceTests
{
    [Fact]
    public void GroupSnapshotExcludesHiddenExpiredAndLaterMembersAndRevalidatesOnApproval()
    {
        using var directory = new TestDirectory();
        var key = TestCredentials.Key();
        using var store = TestCredentials.NewStore(directory.Combine("vault.db"), key);
        using var machine = new BrokerApprovalStateMachine(authenticate: _ => true);
        using var vault = new Vault(store, key, approvalRequests: machine, deliveryRoot: directory.Combine("delivery"));
        vault.BeginManagementSession(ManagementAuthenticator.Allow);
        vault.ResumeAgentAccess(ManagementAuthenticator.Allow);
        ManagedTextCredential Add(string name, CredentialPermission permission = CredentialPermission.Ask, DateTimeOffset? expiry = null)
            => vault.CreateTextCredential(new() { Name = name, Value = "synthetic", GroupName = "Group",
                Permission = permission, ExpiresAt = expiry }, ManagementAuthenticator.Allow);
        var first = Add("a"); var second = Add("b");
        Add("hidden", CredentialPermission.Hidden);
        Add("allowed", CredentialPermission.Allowed);
        Add("expired", expiry: DateTimeOffset.UtcNow.AddDays(-1));
        var request = new BrokerApprovalOperationRequest("op", first.Id, first.Id, BrokerApprovalOperation.Read, new string('a', 64));
        machine.Submit(request, BrokerCredentialDeadline.None);
        var pending = Assert.Single(machine.PendingRequests());
        var proposal = vault.PrepareGroupAllowance(pending)!;
        Assert.Equal(new[] { "a", "b" }, proposal.MemberNames.Order());
        var later = Add("later");
        vault.ApproveGroupAllowance(pending, proposal, TimeSpan.FromMinutes(5));
        Assert.Null(machine.TimedAllowanceDeadline(later.Id));
        Assert.NotNull(machine.TimedAllowanceDeadline(second.Id));
        vault.UpdateCredentialGroup(second.Id, null, ManagementAuthenticator.Allow);
        Assert.Null(machine.TimedAllowanceDeadline(second.Id));
        Assert.NotNull(machine.TimedAllowanceDeadline(first.Id));
        vault.RevokeTimedAllowances();

        var another = new BrokerApprovalOperationRequest("other", first.Id, first.Id, BrokerApprovalOperation.Read, new string('b', 64));
        machine.Submit(another, BrokerCredentialDeadline.None);
        pending = machine.PendingRequests().Single(p => p.Request.OperationId == "other");
        proposal = vault.PrepareGroupAllowance(pending)!;
        machine.ConfigureAuthentication(_ =>
        {
            vault.UpdateCredentialPermission(later.Id, CredentialPermission.Hidden, ManagementAuthenticator.Allow);
            return true;
        });
        Assert.Throws<VaultException>(() => vault.ApproveGroupAllowance(pending, proposal, TimeSpan.FromMinutes(5)));
        Assert.Empty(machine.ActiveTimedAllowances());
    }
}
