using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AskKey.Broker.Transport;

namespace AskKey.Integrations;

public enum JsonMcpAdapterError
{
    NotInstalled,
    UnsupportedVersion,
    UnsupportedCli,
    UnsafeConfiguration,
    InvalidConfiguration,
    AmbiguousConfiguration,
    ConflictingEntry,
    DisabledEntry,
    DuplicateEntry,
    ConcurrentModification,
    WriteFailed,
    ReadbackFailed,
    VerificationFailed,
    RollbackFailed,
}

public sealed class JsonMcpAdapterException : Exception
{
    public JsonMcpAdapterException(JsonMcpAdapterError error, string? detail = null)
        : base(Describe(error, detail))
    {
        Error = error;
        Reason = detail;
    }

    public JsonMcpAdapterError Error { get; }
    public string? Reason { get; }

    private static string Describe(JsonMcpAdapterError error, string? detail) => error switch
    {
        JsonMcpAdapterError.NotInstalled => "The client is not installed, or its CLI is not on PATH.",
        JsonMcpAdapterError.UnsupportedVersion =>
            "This client version is not verified for automatic setup. Update the client and try again.",
        JsonMcpAdapterError.UnsupportedCli =>
            "This client CLI does not support the required MCP commands. Update the client and try again.",
        JsonMcpAdapterError.UnsafeConfiguration =>
            "Ask Key will not write a client configuration that is a link or special file.",
        JsonMcpAdapterError.InvalidConfiguration =>
            "The client configuration is not valid for automatic setup, so it was left unchanged.",
        JsonMcpAdapterError.AmbiguousConfiguration =>
            "Both OpenCode global configuration files are ambiguous, so they were left unchanged.",
        JsonMcpAdapterError.ConflictingEntry =>
            "An existing askkey entry belongs to another configuration and was left unchanged.",
        JsonMcpAdapterError.DisabledEntry =>
            "The askkey entry is disabled in this client and was left unchanged.",
        JsonMcpAdapterError.DuplicateEntry =>
            "Both OpenCode askkey entry shapes exist and were left unchanged.",
        JsonMcpAdapterError.ConcurrentModification =>
            "The client configuration changed after review and was left unchanged.",
        JsonMcpAdapterError.WriteFailed => "Ask Key could not write the client configuration.",
        JsonMcpAdapterError.ReadbackFailed => "The client configuration could not be verified after writing.",
        JsonMcpAdapterError.VerificationFailed =>
            $"The client configuration was not verified ({detail ?? "verification_failed"}).",
        _ => "Ask Key could not restore the previous client configuration. The managed backup was kept.",
    };
}

internal sealed record JsonMcpFileSnapshot(bool Exists, byte[] Bytes, int Mode);

internal static class JsonMcpFile
{
    public const int MaximumBytes = 1_048_576;

    public static JsonMcpFileSnapshot? Read(string path)
    {
        try
        {
            WindowsPathSafety.Inspect(
                Path.GetDirectoryName(path)!, CommandDiscoveryHookConfigurationError.UnsafeHooksFile);
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                if (WindowsFileSecurity.IsLinkOrReparse(path))
                    throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsafeConfiguration);
                return null;
            }
            if (WindowsFileSecurity.IsLinkOrReparse(path) || Directory.Exists(path))
                throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsafeConfiguration);
            var regular = ClientConfigFileIO.ReadRegularFile(path, MaximumBytes);
            return new JsonMcpFileSnapshot(true, regular.Bytes, regular.Mode);
        }
        catch (JsonMcpAdapterException) { throw; }
        catch (CommandDiscoveryHookConfigurationException)
        {
            throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsafeConfiguration);
        }
        catch (ClientConfigFileException exception)
        {
            throw new JsonMcpAdapterException(
                exception.Failure == ClientConfigFileFailure.TooLarge
                    ? JsonMcpAdapterError.UnsafeConfiguration
                    : exception.Failure == ClientConfigFileFailure.NotFound
                        ? JsonMcpAdapterError.InvalidConfiguration
                        : JsonMcpAdapterError.UnsafeConfiguration);
        }
    }

    public static JsonMcpFileSnapshot Publish(
        string path,
        string backupDirectory,
        string backupName,
        JsonMcpFileSnapshot? expected,
        byte[] replacement)
    {
        try
        {
            var parent = Path.GetDirectoryName(path)!;
            WindowsPathSafety.EnsureDirectory(parent, CommandDiscoveryHookConfigurationError.UnsafeHooksFile);
            WindowsPathSafety.EnsureDirectory(
                backupDirectory, CommandDiscoveryHookConfigurationError.UnsafeBackupDirectory);
            WindowsFileSecurity.ApplyMode(backupDirectory, WindowsFileSecurity.PrivateMode);
            EnsureUnchanged(path, expected);

            var backup = Path.Combine(backupDirectory, backupName + ".bak");
            var meta = Path.Combine(backupDirectory, backupName + ".mode");
            if (expected is not null)
            {
                ClientConfigFileIO.PublishAtomically(
                    expected.Bytes, backup, WindowsFileSecurity.PrivateMode, exclusive: false, ".askkey-json-backup-");
                ClientConfigFileIO.PublishAtomically(
                    global::System.Text.Encoding.UTF8.GetBytes(expected.Mode.ToString(global::System.Globalization.CultureInfo.InvariantCulture)),
                    meta, WindowsFileSecurity.PrivateMode, exclusive: false, ".askkey-json-backup-");
            }
            else
            {
                if (File.Exists(backup)) File.Delete(backup);
                if (File.Exists(meta)) File.Delete(meta);
            }

            var mode = expected?.Mode ?? WindowsFileSecurity.PrivateMode;
            ClientConfigFileIO.PublishAtomically(
                replacement, path, mode, exclusive: false, ".askkey-json-");
            var written = Read(path);
            if (written is null || written.Mode != mode || !written.Bytes.AsSpan().SequenceEqual(replacement))
            {
                throw new JsonMcpAdapterException(JsonMcpAdapterError.ReadbackFailed);
            }
            return written;
        }
        catch (JsonMcpAdapterException) { throw; }
        catch (ClientConfigFileException exception)
            when (exception.Failure == ClientConfigFileFailure.ExclusiveExists)
        {
            throw new JsonMcpAdapterException(JsonMcpAdapterError.ConcurrentModification);
        }
        catch (Exception exception) when (exception is ClientConfigFileException
            or CommandDiscoveryHookConfigurationException or IOException or UnauthorizedAccessException)
        {
            throw new JsonMcpAdapterException(JsonMcpAdapterError.WriteFailed);
        }
    }

    public static void Restore(
        string path,
        JsonMcpFileSnapshot? original,
        JsonMcpFileSnapshot written)
    {
        try
        {
            var current = Read(path);
            if (current is null || current.Mode != written.Mode
                || !current.Bytes.AsSpan().SequenceEqual(written.Bytes))
            {
                throw new JsonMcpAdapterException(JsonMcpAdapterError.RollbackFailed);
            }
            if (original is null)
            {
                File.Delete(path);
            }
            else
            {
                ClientConfigFileIO.PublishAtomically(
                    original.Bytes, path, original.Mode, exclusive: false, ".askkey-json-rollback-");
                var restored = Read(path);
                if (restored is null || restored.Mode != original.Mode
                    || !restored.Bytes.AsSpan().SequenceEqual(original.Bytes))
                {
                    throw new JsonMcpAdapterException(JsonMcpAdapterError.RollbackFailed);
                }
            }
        }
        catch (JsonMcpAdapterException) { throw; }
        catch
        {
            throw new JsonMcpAdapterException(JsonMcpAdapterError.RollbackFailed);
        }
    }

    private static void EnsureUnchanged(string path, JsonMcpFileSnapshot? expected)
    {
        var current = Read(path);
        if (expected is null)
        {
            if (current is not null)
                throw new JsonMcpAdapterException(JsonMcpAdapterError.ConcurrentModification);
            return;
        }
        if (current is null || current.Mode != expected.Mode
            || !current.Bytes.AsSpan().SequenceEqual(expected.Bytes))
        {
            throw new JsonMcpAdapterException(JsonMcpAdapterError.ConcurrentModification);
        }
    }
}

internal static class JsonMcpProbe
{
    public static Dictionary<string, string> Environment(
        string home,
        string? executableDirectory,
        string? brokerPipeFile,
        bool offline = false)
    {
        var result = IntegrationProcess.PortableEnvironment();
        var source = IntegrationProcess.CurrentEnvironment();
        foreach (var key in new[] { "SystemRoot", "ComSpec", "PATHEXT", "ProgramData" })
        {
            if (source.TryGetValue(key, out var value)) result[key] = value;
        }
        result["HOME"] = home;
        result["USERPROFILE"] = home;
        result["NO_COLOR"] = "1";
        if (executableDirectory is { Length: > 0 })
        {
            result.TryGetValue("PATH", out var path);
            result["PATH"] = executableDirectory + Path.PathSeparator + (path ?? "");
        }
        if (brokerPipeFile is not null) result[BrokerConfiguration.PipeOverrideVariable] = brokerPipeFile;
        if (offline) result["COPILOT_OFFLINE"] = "true";
        return result;
    }

    public static bool HelperReady(
        string helper,
        string workingDirectory,
        string brokerPipeFile,
        CodexHelperSigning signing,
        MCPHelperContract.Identity identity,
        IReadOnlyDictionary<string, string> environment)
    {
        if (!HelperTrust.IsExecutableRegularFile(helper) || !signing.IsTrusted(helper)) return false;
        var env = new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase)
        {
            [BrokerConfiguration.PipeOverrideVariable] = brokerPipeFile,
        };
        try
        {
            var result = IntegrationProcess.RunCaptured(
                helper, new[] { "mcp" }, env, workingDirectory,
                MCPHelperContract.RequestPayload(identity),
                TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(200), 1_048_576);
            if (result.TimedOut || result.Status != 0) return false;
            _ = MCPHelperContract.Inspect(result.StdoutText, identity);
            return true;
        }
        catch (Exception exception) when (exception is global::AskKey.System.RestrictedProcessException
            or MCPHelperContract.MCPHelperContractException)
        {
            return false;
        }
    }

    public static bool BrokerHealthy(string brokerPipeName)
    {
        try
        {
            var client = new BrokerSocketClient(brokerPipeName);
            var response = client.Send(new Broker.Protocol.BrokerRequest
            {
                Version = Broker.Protocol.BrokerProtocolVersion.Current,
                Method = "health",
            });
            return response.ResponseKind == Broker.Protocol.BrokerResponse.Kind.Success
                && response.Payload?.PayloadKind == Broker.Protocol.BrokerPayload.Kind.Health
                && response.Payload.Health?.Status == "ok";
        }
        catch
        {
            return false;
        }
    }

    public static RunResult RunTool(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string workingDirectory,
        int maximumBytes = 1_048_576,
        byte[]? input = null)
    {
        string target;
        IReadOnlyList<string> actualArguments;
        var extension = Path.GetExtension(executable).ToLowerInvariant();
        if (extension is ".cmd" or ".bat")
        {
            target = global::System.IO.Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.System), "cmd.exe");
            var line = "\"" + executable + "\" " + string.Join(' ', arguments.Select(QuoteCommandLine));
            actualArguments = new[] { "/d", "/s", "/c", "\"" + line + "\"" };
        }
        else
        {
            target = executable;
            actualArguments = arguments;
        }
        try
        {
            return IntegrationProcess.RunCaptured(
                target, actualArguments, environment, workingDirectory, input,
                TimeSpan.FromSeconds(12), TimeSpan.FromMilliseconds(300), maximumBytes);
        }
        catch (global::AskKey.System.RestrictedProcessException)
        {
            throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsupportedCli);
        }
    }

    private static string QuoteCommandLine(string value)
    {
        if (value.Length > 0 && value.All(c => !char.IsWhiteSpace(c) && c != '"')) return value;
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    public static string? FindOnPath(params string[] names)
    {
        var path = global::System.Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory.Trim().Trim('"'), name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    public static bool IsVersionAtLeast(string version, Version minimum, bool sameMajor = true)
    {
        var parts = version.Split('.');
        if (parts.Length != 3
            || parts.Any(part => part.Length is 0 or > 9 || part.Any(c => c is < '0' or > '9'))) return false;
        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor)
            || !int.TryParse(parts[2], out var patch)) return false;
        if (sameMajor && major != minimum.Major) return false;
        return new Version(major, minor, patch) >= minimum;
    }
}
