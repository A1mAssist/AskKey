using AskKey.Broker.Protocol;
using AskKey.Broker.Runtime;
using AskKey.Broker.Transport;

namespace AskKey.Broker.Tests;

public sealed class RuntimeExecutableSnapshotTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ChangedOrReplacedExecutableCannotResumeApprovedOperation(bool replace, bool lockDuringRetry)
    {
        using var target = new ExecutableFixture();
        var pending = true;
        var locked = false;
        var spawns = 0;
        var ticket = new BrokerApprovalTicket("request", "capability", BrokerRequestState.Pending, 0);
        var runtime = new BrokerTextRuntime(
            (_, _) =>
            {
                if (locked) throw new BrokerProviderException(BrokerProviderError.VaultLocked);
                return pending ? BrokerTextCredentialResolution.ApprovalRequired([ticket]) : Resolved();
            },
            afterSpawn: () => spawns++);
        using (var channel = NullRuntimeChannel.Create())
        {
            Assert.Equal(BrokerTextRunResult.ApprovalRequired("snapshot", [ticket]),
                runtime.Run(target.Request(), channel));
        }

        var written = File.GetLastWriteTimeUtc(target.Path);
        if (replace)
        {
            File.Move(target.Path, target.Path + ".approved");
            File.Copy(target.Path + ".approved", target.Path);
        }
        else
        {
            target.Mutate();
        }
        File.SetLastWriteTimeUtc(target.Path, written);
        pending = false;
        if (lockDuringRetry)
        {
            locked = true;
            using var lockedRetry = NullRuntimeChannel.Create();
            Assert.Equal(BrokerProviderError.VaultLocked,
                Assert.Throws<BrokerProviderException>(() => runtime.Run(target.Request(), lockedRetry)).Error);
            locked = false;
        }

        using var retry = NullRuntimeChannel.Create();
        var error = Assert.Throws<BrokerTextRuntimeException>(() => runtime.Run(target.Request(), retry));
        Assert.Equal(BrokerTextRuntimeError.ExecutableChanged, error.Error);
        using var replay = NullRuntimeChannel.Create();
        Assert.Same(error, Assert.Throws<BrokerTextRuntimeException>(() => runtime.Run(target.Request(), replay)));
        Assert.Equal(0, spawns);
        using var exclusive = File.OpenHandle(target.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void UnchangedApprovalRetryRunsOnceAndCompletedReceiptDoesNotRevalidate()
    {
        using var target = new ExecutableFixture();
        var resolutions = 0;
        var spawns = 0;
        var runtime = new BrokerTextRuntime(
            (_, _) => ++resolutions == 1
                ? BrokerTextCredentialResolution.ApprovalRequired(
                    [new BrokerApprovalTicket("request", "capability", BrokerRequestState.Pending, 0)])
                : Resolved(),
            afterSpawn: () => spawns++);
        using (var pending = NullRuntimeChannel.Create())
        {
            Assert.Equal(BrokerTextRunResult.Kind.ApprovalRequired,
                runtime.Run(target.Request(), pending).ResultKind);
        }
        using (var approved = NullRuntimeChannel.Create())
        {
            Assert.Equal(BrokerTextRunResult.Exited(0), runtime.Run(target.Request(), approved));
        }
        target.Mutate();
        using var replay = NullRuntimeChannel.Create();
        Assert.Equal(BrokerTextRunResult.Exited(0), runtime.Run(target.Request(), replay));
        Assert.Equal(2, resolutions);
        Assert.Equal(1, spawns);
    }

    [Fact]
    public void MutationAtTheSystemSpawnBoundaryRejectsAndCleansUpDelivery()
    {
        using var target = new ExecutableFixture();
        var finished = 0;
        var cleaned = 0;
        using var lease = new BrokerTextDeliveryLease(
            beginSpawnAuthorization: () => { },
            validate: () => { },
            endSpawnAuthorization: () => { },
            spawnDeadline: null,
            runtimeAuthorization: null,
            finish: () => finished++,
            cleanup: () => cleaned++);
        var runtime = new BrokerTextRuntime(
            (_, _) => Resolved(lease),
            beforeSystemSpawn: target.Mutate);

        using var channel = NullRuntimeChannel.Create();
        Assert.Equal(BrokerTextRuntimeError.ExecutableChanged,
            Assert.Throws<BrokerTextRuntimeException>(() => runtime.Run(target.Request(), channel)).Error);
        Assert.Equal(1, finished);
        Assert.Equal(1, cleaned);
        using var exclusive = File.OpenHandle(target.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("cancelled")]
    [InlineData("failed")]
    public void RejectedCancelledOrFailedApprovalDoesNotRetainAFileHandle(string outcome)
    {
        using var target = new ExecutableFixture();
        Exception failure = outcome switch
        {
            "denied" => new BrokerProviderException(BrokerProviderError.RequestRejected),
            "cancelled" => new BrokerCancellationException(),
            _ => new InvalidOperationException("synthetic resolver failure"),
        };
        var runtime = new BrokerTextRuntime((_, _) => throw failure);
        using var channel = NullRuntimeChannel.Create();
        Assert.Same(failure, Assert.ThrowsAny<Exception>(() => runtime.Run(target.Request(), channel)));
        using var exclusive = File.OpenHandle(target.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void ValidatedSpawnHandlePreventsWritesAndReplacementUntilDisposed()
    {
        using var target = new ExecutableFixture();
        var executable = BrokerRunExecutable.Capture(target.Path);
        using (executable.OpenForSpawn(target.Path))
        {
            Assert.Throws<IOException>(target.Mutate);
            Assert.Throws<IOException>(() => File.Move(target.Path, target.Path + ".moved"));
        }
        using var exclusive = File.OpenHandle(target.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void SameSizeMutationWithEveryTimestampRestoredCannotResumeApproval()
    {
        using var target = new ExecutableFixture();
        var pending = true;
        var spawns = 0;
        var runtime = new BrokerTextRuntime(
            (_, _) => pending
                ? BrokerTextCredentialResolution.ApprovalRequired(
                    [new BrokerApprovalTicket("request", "capability", BrokerRequestState.Pending, 0)])
                : Resolved(),
            afterSpawn: () => spawns++);
        using (var channel = NullRuntimeChannel.Create())
        {
            Assert.Equal(BrokerTextRunResult.Kind.ApprovalRequired,
                runtime.Run(target.Request(), channel).ResultKind);
        }
        var before = RuntimeExecutableNativeTestSupport.ReadBasicInfo(target.Path);
        var length = new FileInfo(target.Path).Length;
        target.Mutate();
        RuntimeExecutableNativeTestSupport.RestoreBasicInfo(target.Path, before);
        var restored = RuntimeExecutableNativeTestSupport.ReadBasicInfo(target.Path);
        Assert.Equal(before.CreationTime, restored.CreationTime);
        Assert.Equal(before.LastAccessTime, restored.LastAccessTime);
        Assert.Equal(before.LastWriteTime, restored.LastWriteTime);
        Assert.Equal(before.ChangeTime, restored.ChangeTime);
        Assert.Equal(length, new FileInfo(target.Path).Length);
        pending = false;

        using var retry = NullRuntimeChannel.Create();
        Assert.Equal(BrokerTextRuntimeError.ExecutableChanged,
            Assert.Throws<BrokerTextRuntimeException>(() => runtime.Run(target.Request(), retry)).Error);
        Assert.Equal(0, spawns);
        using var exclusive = File.OpenHandle(target.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void JunctionRetargetAfterValidationCannotRedirectTheSpawn()
    {
        using var target = new ExecutableFixture();
        var links = ProtocolTestSupport.NewDirectory();
        var alias = Path.Combine(links, "alias");
        var oldAlias = Path.Combine(links, "old-alias");
        var replacement = Path.Combine(links, "replacement");
        Directory.CreateDirectory(replacement);
        File.WriteAllText(Path.Combine(replacement, "approval-target.exe"), "replacement must never launch");
        try
        {
            RuntimeExecutableNativeTestSupport.CreateJunction(alias, target.DirectoryPath);
            var command = Path.Combine(alias, "approval-target.exe");
            var redirected = false;
            var runtime = new BrokerTextRuntime((_, _) => Resolved())
            {
                AfterExecutableValidation = () =>
                {
                    Directory.Move(alias, oldAlias);
                    RuntimeExecutableNativeTestSupport.CreateJunction(alias, replacement);
                    Assert.Equal("replacement must never launch", File.ReadAllText(command));
                    redirected = true;
                },
            };
            using var channel = NullRuntimeChannel.Create();
            Assert.Equal(BrokerTextRunResult.Exited(0), runtime.Run(new BrokerTextRunRequest(
                "junction-spawn", [command, "/c", "exit 0"], ["TOKEN"],
                workingDirectory: target.DirectoryPath), channel));
            Assert.True(redirected);
        }
        finally
        {
            if (Directory.Exists(alias)) Directory.Delete(alias);
            if (Directory.Exists(oldAlias)) Directory.Delete(oldAlias);
            Directory.Delete(links, recursive: true);
        }
    }

    [Fact]
    public void CanonicalAncestorsStayPinnedThroughSpawnAndAreReleasedAfterward()
    {
        using var target = new ExecutableFixture();
        var nested = Path.Combine(target.DirectoryPath, "bin");
        Directory.CreateDirectory(nested);
        var executable = Path.Combine(nested, "tool.exe");
        File.Copy(target.Path, executable);
        var checkedAncestors = 0;
        var runtime = new BrokerTextRuntime((_, _) => Resolved())
        {
            AfterExecutableValidation = () =>
            {
                foreach (var directory in new[] { nested, target.DirectoryPath })
                {
                    Assert.Throws<IOException>(() => Directory.Move(directory, directory + ".moved"));
                    checkedAncestors++;
                }
            },
        };
        using var channel = NullRuntimeChannel.Create();
        Assert.Equal(BrokerTextRunResult.Exited(0), runtime.Run(new BrokerTextRunRequest(
            "ancestor-spawn", [executable, "/c", "exit 0"], ["TOKEN"]), channel));
        Assert.Equal(2, checkedAncestors);
        Directory.Move(nested, nested + ".moved");
        Directory.Move(nested + ".moved", nested);
        Directory.Move(target.DirectoryPath, target.DirectoryPath + ".moved");
        Directory.Move(target.DirectoryPath + ".moved", target.DirectoryPath);
    }

    [Fact]
    public void FailureAfterExecutableValidationReleasesTheFileAndAncestors()
    {
        using var target = new ExecutableFixture();
        var failure = new InvalidOperationException("synthetic failure at the protected spawn boundary");
        var runtime = new BrokerTextRuntime((_, _) => Resolved())
        {
            AfterExecutableValidation = () => throw failure,
        };
        using var channel = NullRuntimeChannel.Create();
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => runtime.Run(target.Request(), channel)));
        using (File.OpenHandle(target.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Directory.Move(target.DirectoryPath, target.DirectoryPath + ".moved");
        Directory.Move(target.DirectoryPath + ".moved", target.DirectoryPath);
    }

    private static BrokerTextCredentialResolution Resolved(BrokerTextDeliveryLease? lease = null)
        => BrokerTextCredentialResolution.Resolved([new BrokerTextCredential("TOKEN", "synthetic")],
            deliveryLease: lease);

    private sealed class ExecutableFixture : IDisposable
    {
        private readonly string _directory = ProtocolTestSupport.NewDirectory();
        public string DirectoryPath => _directory;
        public string Path => global::System.IO.Path.Combine(_directory, "approval-target.exe");

        public ExecutableFixture()
            => File.Copy(global::System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path);

        public BrokerTextRunRequest Request()
            => new("snapshot", ["approval-target", "/c", "exit 0"], ["TOKEN"],
                workingDirectory: _directory,
                inheritedEnvironment: new Dictionary<string, string> { ["PATH"] = _directory, ["PATHEXT"] = ".EXE" });

        public void Mutate()
        {
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var first = stream.ReadByte();
            stream.Position = 0;
            stream.WriteByte((byte)(first ^ 1));
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
