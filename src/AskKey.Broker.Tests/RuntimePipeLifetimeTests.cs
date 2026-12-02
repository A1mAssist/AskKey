using AskKey.Broker.Approval;
using AskKey.Broker.Protocol;
using AskKey.Broker.Runtime;
using AskKey.Broker.Transport;

namespace AskKey.Broker.Tests;

public sealed class RuntimePipeLifetimeTests
{
    [Fact]
    public async Task SlowReadersReceiveAllStdoutAndStderrBeforeTheChannelCloses()
    {
        var directory = ProtocolTestSupport.NewDirectory();
        var expected = Enumerable.Repeat((byte)'x', 65536).ToArray();
        var file = Path.Combine(directory, "output.txt");
        await File.WriteAllBytesAsync(file, expected);
        try
        {
            var runtime = Runtime();
            using var server = Server(runtime.Run);
            using var channel = BrokerRuntimeChannel.CreateCaller();
            var run = Task.Run(() => ProtocolTestSupport.Client(server).Run(
                Request("type output.txt & type output.txt 1>&2", directory), channel));
            Assert.True(await channel.Connected.WaitAsync(TimeSpan.FromSeconds(10)));
            channel.Stdin.Dispose();
            var stdout = ReadSlowly(channel.Stdout);
            var stderr = ReadSlowly(channel.Stderr);
            Assert.Equal(BrokerTextRunResult.Exited(0), await run.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(expected, await stdout.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(expected, await stderr.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task DisconnectCancelsOutputBackpressureInsteadOfHanging()
    {
        var runtime = Runtime();
        using var server = Server(runtime.Run);
        using var channel = BrokerRuntimeChannel.CreateCaller();
        var run = Task.Run(() => ProtocolTestSupport.Client(server).Run(
            Request("for /L %i in (1,1,1000000) do @echo blocked-output"), channel));
        Assert.True(await channel.Connected.WaitAsync(TimeSpan.FromSeconds(10)));
        var firstByte = new byte[1];
        Assert.Equal(1, await channel.Stdout.ReadAsync(firstByte).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        // Stop consuming output, then disconnect the control pipe.
        channel.Control.Dispose();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TheNinthRuntimeRequestGetsTheCapacityErrorWithoutWaitingForChannelConnections()
    {
        using var entered = new CountdownEvent(BrokerLimits.MaximumConcurrentRequests);
        using var release = new ManualResetEventSlim();
        using var server = Server((_, _, _) =>
        {
            entered.Signal();
            release.Wait(TimeSpan.FromSeconds(15));
            return BrokerTextRunResult.Exited(0);
        });
        var channels = Enumerable.Range(0, BrokerLimits.MaximumConcurrentRequests)
            .Select(_ => BrokerRuntimeChannel.CreateCaller()).ToArray();
        var running = channels.Select(channel => Task.Factory.StartNew(
            () => ProtocolTestSupport.Client(server).Run(Request("exit 0"), channel),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            using var rejectedChannel = BrokerRuntimeChannel.CreateCaller();
            var closeInput = rejectedChannel.CloseStdinAfterConnectAsync();
            var exception = await Assert.ThrowsAsync<BrokerSocketException>(async () =>
                await Task.Run(() => ProtocolTestSupport.Client(server).Run(Request("exit 0"), rejectedChannel))
                    .WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(BrokerErrorCode.ResourceExhausted, exception.BrokerFailure);
            Assert.False(await rejectedChannel.Connected);
            await closeInput.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            release.Set();
            foreach (var channel in channels) channel.Dispose();
            await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static BrokerTextRuntime Runtime() => new((_, _) =>
        BrokerTextCredentialResolution.Resolved([new BrokerTextCredential("TOKEN", "synthetic")]));

    private static BrokerTextRunRequest Request(string command, string? directory = null) => new(
        Guid.NewGuid().ToString("N"), [Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d", "/c", command],
        ["TOKEN"], workingDirectory: directory ?? Environment.SystemDirectory);

    private static BrokerSocketServer Server(BrokerRequestHandler.TextRunProvider run)
    {
        var server = new BrokerSocketServer(ProtocolTestSupport.NewPipeName(), new BrokerRequestHandler(
            catalog: _ => [], requestStatus: (_, _) => null, textRun: run));
        server.Start();
        return server;
    }

    private static async Task<byte[]> ReadSlowly(Stream source)
    {
        using var result = new MemoryStream();
        var buffer = new byte[1024];
        int count;
        while ((count = await source.ReadAsync(buffer)) > 0)
        {
            result.Write(buffer, 0, count);
            await Task.Delay(5);
        }
        return result.ToArray();
    }
}
