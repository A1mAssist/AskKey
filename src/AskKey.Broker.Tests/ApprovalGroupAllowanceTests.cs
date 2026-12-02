namespace AskKey.Broker.Tests;

public sealed class ApprovalGroupAllowanceTests
{
    private static BrokerApprovalOperationRequest Request(string id, BrokerApprovalOperation operation = BrokerApprovalOperation.Read)
        => new(Guid.NewGuid().ToString(), id, id, operation, new string('a', 64));
    private sealed class Scope : IDisposable { public void Dispose() { } }

    [Fact]
    public void FrozenGroupCoversOnlyReadsAndRevokeFromMemberEndsWholeGroupIncludingRuntime()
    {
        using var machine = new BrokerApprovalStateMachine(authenticate: _ => true);
        var first = machine.Submit(Request("a"));
        var alreadyPending = machine.Submit(Request("b"));
        var expiry = DateTimeOffset.UtcNow.AddMinutes(2);
        machine.DecideGroup(first.RequestId, first.Capability, TimeSpan.FromMinutes(10), "Services",
            new Dictionary<string, DateTimeOffset?> { ["a"] = null, ["b"] = expiry }, () => new Scope());
        var allowance = Assert.Single(machine.ActiveTimedAllowances());
        Assert.Equal("Services", allowance.Group);
        Assert.Equal(expiry, allowance.ExpiresAt);
        Assert.Equal(BrokerRequestState.Approved, machine.Status(alreadyPending.RequestId, alreadyPending.Capability));
        var secondRequest = Request("b");
        var second = machine.Submit(secondRequest);
        Assert.Equal(BrokerRequestState.Approved, second.State);
        using var runtime = machine.ConsumeForRuntime([new(second.RequestId, second.Capability, secondRequest)]);
        var cleaned = false;
        runtime!.RegisterCleanup(() => cleaned = true);
        Assert.Equal(BrokerRequestState.Pending, machine.Submit(Request("later")).State);
        Assert.Equal(BrokerRequestState.Pending, machine.Submit(Request("b", BrokerApprovalOperation.Modify)).State);
        Assert.True(machine.RevokeTimedAllowance("b"));
        Assert.True(cleaned);
        Assert.Empty(machine.ActiveTimedAllowances());
        Assert.Equal(BrokerRequestState.Cancelled, machine.Status(first.RequestId, first.Capability));
        Assert.Equal(BrokerRequestState.Cancelled, machine.Status(alreadyPending.RequestId, alreadyPending.Capability));
    }

    [Fact]
    public void MutationRemovesOnlyAffectedMemberAndLockClearsRest()
    {
        using var machine = new BrokerApprovalStateMachine(authenticate: _ => true);
        var first = machine.Submit(Request("a"));
        machine.DecideGroup(first.RequestId, first.Capability, TimeSpan.FromMinutes(5), "Services",
            new Dictionary<string, DateTimeOffset?> { ["a"] = null, ["b"] = null }, () => new Scope());
        machine.CancelPending("a");
        Assert.Equal("b", Assert.Single(Assert.Single(machine.ActiveTimedAllowances()).CredentialIds));
        Assert.Equal(BrokerRequestState.Pending, machine.Submit(Request("a")).State);
        Assert.Equal(BrokerRequestState.Approved, machine.Submit(Request("b")).State);
        machine.RevokeAllTimedAllowances();
        Assert.Empty(machine.ActiveTimedAllowances());
    }

    [Fact]
    public void GroupValidationHappensAfterAuthenticationAndCanRejectWholeGrant()
    {
        var authenticated = false;
        using var machine = new BrokerApprovalStateMachine(authenticate: _ => authenticated = true);
        var ticket = machine.Submit(Request("a"));
        Assert.Throws<InvalidOperationException>(() => machine.DecideGroup(ticket.RequestId, ticket.Capability,
            TimeSpan.FromMinutes(5), "Services", new Dictionary<string, DateTimeOffset?> { ["a"] = null }, () =>
            {
                Assert.True(authenticated);
                throw new InvalidOperationException("changed");
            }));
        Assert.Empty(machine.ActiveTimedAllowances());
        Assert.Equal(BrokerRequestState.Pending, machine.Status(ticket.RequestId, ticket.Capability));
    }

    [Fact]
    public void ApprovedUnconsumedTicketsKeepUpdateBusyUntilTheyExpire()
    {
        var now = DateTimeOffset.UtcNow;
        using var machine = new BrokerApprovalStateMachine(clock: () => now, authenticate: _ => true);
        var ticket = machine.Submit(Request("a"));
        Assert.True(machine.HasUnfinishedRequests);
        machine.Decide(ticket.RequestId, ticket.Capability, BrokerApprovalDecision.Once);
        Assert.True(machine.HasUnfinishedRequests);
        now += TimeSpan.FromMinutes(6);
        Assert.False(machine.HasUnfinishedRequests);
    }

    [Fact]
    public void LockDuringAuthenticationCannotGrantANewGroupAllowanceAfterRevocation()
    {
        using var machine = new BrokerApprovalStateMachine();
        machine.ConfigureAuthentication(_ => { machine.RevokeAllTimedAllowances(); return true; });
        var ticket = machine.Submit(Request("a"));
        Assert.Throws<BrokerApprovalException>(() => machine.DecideGroup(ticket.RequestId, ticket.Capability,
            TimeSpan.FromMinutes(5), "Services", new Dictionary<string, DateTimeOffset?> { ["a"] = null }, () => new Scope()));
        Assert.Empty(machine.ActiveTimedAllowances());
    }
}
