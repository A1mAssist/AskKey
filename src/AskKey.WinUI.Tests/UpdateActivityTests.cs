using AskKey.Broker.Approval;
using AskKey.Broker.Protocol;
using AskKey.Broker.Transport;

namespace AskKeyApp.Tests;

public sealed class UpdateActivityTests
{
    [Fact]
    public void BrokerWorkHoldsTheGateAndFailureReleasesIt()
    {
        var activity = new UpdateActivity();
        var handler = new BrokerRequestHandler(catalog: _ =>
        {
            Assert.Null(activity.TryBeginInstall(() => false));
            throw new BrokerProviderException(BrokerProviderError.RequestRejected);
        }, requestStatus: (_, _) => null, enterActivity: () => activity.TryEnter()
            ?? throw new BrokerProviderException(BrokerProviderError.ResourceExhausted));
        Assert.Equal(BrokerResponse.Failure(BrokerErrorCode.RequestRejected), handler.Handle(new() { Version = 1, Method = "catalog" }));
        using var install = activity.TryBeginInstall(() => false);
        Assert.NotNull(install);
        Assert.Equal(BrokerResponse.Failure(BrokerErrorCode.ResourceExhausted), handler.Handle(new() { Version = 1, Method = "catalog" }));
    }

    [Fact]
    public void AuthenticationHoldsTheGateUntilItReturns()
    {
        var activity = new UpdateActivity();
        var prompt = new ManagementPrompt(_ =>
        {
            Assert.Null(activity.TryBeginInstall(() => false));
            return false;
        }) { EnterActivity = activity.Enter };
        Assert.False(prompt.Confirm("synthetic"));
        using var install = activity.TryBeginInstall(() => false);
        Assert.NotNull(install);
    }
}
