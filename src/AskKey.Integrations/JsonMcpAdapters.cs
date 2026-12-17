using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AskKey.Integrations;

internal enum JsonMcpEntryState
{
    Absent,
    Matching,
    Different,
    Disabled,
    Duplicate,
}

internal sealed record JsonMcpEntryInspection(JsonMcpEntryState State, string? Shape = null);

internal sealed record JsonMcpClientStatus(bool Installed, bool Configured, bool Connected, string Message);

internal static class JsonMcpStatusText
{
    public static JsonMcpClientStatus FromException(JsonMcpAdapterException error)
        => new(error.Error != JsonMcpAdapterError.NotInstalled, false, false, error.Message);

    public static string ResultMessage(bool configured, bool connected)
        => connected
            ? "Connected and verified."
            : configured
                ? "The client configuration was found, but the connection is not verified."
                : "The client is not connected to Ask Key.";
}

/// <summary>GitHub Copilot CLI and VS Code Copilot harness share ~/.copilot.</summary>
public sealed class CopilotMCPAdapter
{
    public const string MinimumCliVersion = "1.0.122";
    public static readonly Version MinimumVSCode = new(1, 143, 0);

    private readonly string _home;
    private readonly string _helper;
    private readonly string _brokerPipeName;
    private readonly string _brokerPipeFile;
    private readonly CodexHelperSigning _signing;
    private readonly string? _cli;
    private readonly IReadOnlyList<string> _vscodeRoots;
    private readonly Func<string, bool> _brokerHealthy;

    public CopilotMCPAdapter(
        string homeDirectory,
        string backupDirectory,
        string helperPath,
        string brokerPipeName,
        string? cliExecutable = null,
        IReadOnlyList<string>? vscodeRoots = null,
        CodexHelperSigning? signing = null,
        string? brokerPipeFile = null,
        Func<string, bool>? brokerHealthy = null)
    {
        _home = Path.GetFullPath(homeDirectory);
        BackupDirectory = Path.GetFullPath(backupDirectory);
        _helper = helperPath;
        _brokerPipeName = brokerPipeName;
        _brokerPipeFile = brokerPipeFile ?? brokerPipeName;
        _signing = signing ?? CodexHelperSigning.Executable;
        _brokerHealthy = brokerHealthy ?? JsonMcpProbe.BrokerHealthy;
        _cli = cliExecutable is null
            ? JsonMcpProbe.FindOnPath("copilot.exe", "copilot.cmd", "copilot.bat")
            : (File.Exists(cliExecutable) ? cliExecutable : null);
        _vscodeRoots = vscodeRoots ?? DefaultVSCodeRoots();
        ConfigPath = Path.Combine(_home, ".copilot", "mcp-config.json");
        SettingsPath = Path.Combine(_home, ".copilot", "settings.json");
    }

    public string ConfigPath { get; }
    public string SettingsPath { get; }
    public string BackupDirectory { get; }

    internal JsonMcpClientStatus Status()
    {
        try
        {
            var detection = Detect();
            var state = Inspect().State;
            var configured = state is JsonMcpEntryState.Matching or JsonMcpEntryState.Disabled;
            var connected = state == JsonMcpEntryState.Matching && Verify(detection);
            return new(true, configured, connected, JsonMcpStatusText.ResultMessage(configured, connected));
        }
        catch (JsonMcpAdapterException error)
        {
            return JsonMcpStatusText.FromException(error);
        }
    }

    internal void Connect()
    {
        lock (typeof(CopilotMCPAdapter))
        {
            var detection = Detect();
            var snapshot = JsonMcpFile.Read(ConfigPath);
            var inspection = Inspect(snapshot);
            if (inspection.State is JsonMcpEntryState.Different or JsonMcpEntryState.Disabled)
            {
                throw new JsonMcpAdapterException(inspection.State == JsonMcpEntryState.Disabled
                    ? JsonMcpAdapterError.DisabledEntry
                    : JsonMcpAdapterError.ConflictingEntry);
            }
            if (inspection.State == JsonMcpEntryState.Matching) return;
            EnsureHelperAndBroker(detection.Cli);

            byte[] replacement;
            if (snapshot is null)
            {
                var root = new JsonObject
                {
                    ["mcpServers"] = new JsonObject { ["askkey"] = Entry() },
                };
                replacement = AppendNewline(JsoncEditor.Encode(root));
            }
            else
            {
                var editor = Parse(snapshot.Bytes);
                try
                {
                    replacement = editor.SetObjectMember(
                        new[] { "mcpServers" }, "askkey", JsoncEditor.Encode(Entry(), indented: false));
                }
                catch (JsonException)
                {
                    throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration);
                }
            }

            var written = JsonMcpFile.Publish(ConfigPath, BackupDirectory, "copilot-mcp", snapshot, replacement);
            if (Inspect(JsonMcpFile.Read(ConfigPath)).State != JsonMcpEntryState.Matching)
            {
                JsonMcpFile.Restore(ConfigPath, snapshot, written);
                throw new JsonMcpAdapterException(JsonMcpAdapterError.ReadbackFailed);
            }
            if (Verify(detection)) return;
            JsonMcpFile.Restore(ConfigPath, snapshot, written);
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "connection_failed");
        }
    }

    private JsonObject Entry() => new()
    {
        ["type"] = "local",
        ["command"] = _helper,
        ["args"] = new JsonArray("mcp"),
        ["tools"] = new JsonArray("*"),
    };

    private static byte[] AppendNewline(byte[] bytes)
    {
        var result = new byte[bytes.Length + 1];
        bytes.CopyTo(result, 0);
        result[^1] = (byte)'\n';
        return result;
    }

    private JsoncEditor Parse(byte[] bytes)
    {
        try { return JsoncEditor.Parse(bytes, allowJsonc: true); }
        catch (JsonException) { throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration); }
    }

    private JsonMcpEntryInspection Inspect(JsonMcpFileSnapshot? snapshot = null)
    {
        snapshot ??= JsonMcpFile.Read(ConfigPath);
        if (snapshot is null)
        {
            return SettingsDisabled() ? new(JsonMcpEntryState.Disabled) : new(JsonMcpEntryState.Absent);
        }
        var root = (JsonObject)Parse(snapshot.Bytes).RootValue;
        if (!root.TryGetPropertyValue("mcpServers", out var rawServers) || rawServers is null)
        {
            return SettingsDisabled() ? new(JsonMcpEntryState.Disabled) : new(JsonMcpEntryState.Absent);
        }
        if (rawServers is not JsonObject servers)
            throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration);
        if (!servers.TryGetPropertyValue("askkey", out var rawEntry)) return new(JsonMcpEntryState.Absent);
        if (!Owned(rawEntry)) return new(JsonMcpEntryState.Different);
        return SettingsDisabled() ? new(JsonMcpEntryState.Disabled) : new(JsonMcpEntryState.Matching);
    }

    private bool Owned(JsonNode? raw)
    {
        if (raw is not JsonObject entry || entry.Count != 4) return false;
        if (!JsoncEditor.IsString(entry["type"], "local") && !JsoncEditor.IsString(entry["type"], "stdio")) return false;
        if (!JsoncEditor.IsString(entry["command"], _helper)) return false;
        return OnlyString(entry["args"], "mcp") && OnlyString(entry["tools"], "*");
    }

    private static bool OnlyString(JsonNode? node, string expected)
        => node is JsonArray array && array.Count == 1 && JsoncEditor.IsString(array[0], expected);

    private bool SettingsDisabled()
    {
        var snapshot = JsonMcpFile.Read(SettingsPath);
        if (snapshot is null) return false;
        var root = (JsonObject)Parse(snapshot.Bytes).RootValue;
        if (!root.TryGetPropertyValue("disabledMcpServers", out var disabled) || disabled is null) return false;
        if (disabled is not JsonArray names
            || names.Any(name => name is not JsonValue value || !value.TryGetValue<string>(out _)))
        {
            throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration);
        }
        return names.Any(name => JsoncEditor.IsString(name, "askkey"));
    }

    private sealed record Detection(string? Cli, string? VscodeVersion);

    private Detection Detect()
    {
        var vscode = VscodeDetection();
        if (_cli is null)
        {
            return DetectionFromVscode(vscode);
        }
        var environment = JsonMcpProbe.Environment(_home, Path.GetDirectoryName(_cli), null, offline: true);
        var version = JsonMcpProbe.RunTool(_cli, new[] { "--version" }, environment, _home);
        if (version.TimedOut) throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsupportedVersion);
        if (version.Status != 0)
        {
            // The VS Code installation puts a copilot.exe shim on PATH even
            // when the optional CLI is not installed. That is not a CLI.
            var output = version.StdoutText + version.StderrText;
            if (output.Contains("GitHub Copilot CLI was not found", StringComparison.OrdinalIgnoreCase))
                return DetectionFromVscode(vscode);
            throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsupportedVersion);
        }
        var first = version.StdoutText.Replace("\r", "", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.None).FirstOrDefault() ?? "";
        var match = Regex.Match(first, @"^GitHub Copilot CLI ([0-9]+\.[0-9]+\.[0-9]+)\.?$");
        if (!match.Success || !JsonMcpProbe.IsVersionAtLeast(
                match.Groups[1].Value, Version.Parse(MinimumCliVersion))) 
            throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsupportedVersion);
        foreach (var command in new[] { "get", "list" })
        {
            var help = JsonMcpProbe.RunTool(
                _cli, new[] { "mcp", command, "--help" }, environment, _home);
            var text = help.StdoutText;
            if (help.TimedOut || help.Status != 0 || !text.Contains("--json", StringComparison.Ordinal)
                || !text.Contains("mcp " + command, StringComparison.OrdinalIgnoreCase))
            {
                throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsupportedVersion);
            }
        }
        return new(_cli, vscode.Supported);
    }

    private static Detection DetectionFromVscode((bool Found, string? Supported) vscode)
    {
        if (!vscode.Found) throw new JsonMcpAdapterException(JsonMcpAdapterError.NotInstalled);
        if (vscode.Supported is null) throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsupportedVersion);
        return new Detection(null, vscode.Supported);
    }

    private (bool Found, string? Supported) VscodeDetection()
    {
        var found = false;
        var newest = new Version(0, 0);
        string? supported = null;
        foreach (var root in _vscodeRoots)
        {
            var exe = Path.Combine(root, "Code.exe");
            if (!File.Exists(exe)) continue;
            found = true;
            var version = VscodeVersion(root, exe);
            if (version is null || !JsonMcpProbe.IsVersionAtLeast(version, MinimumVSCode)) continue;
            var parsed = Version.Parse(version);
            if (parsed > newest)
            {
                newest = parsed;
                supported = version;
            }
        }
        return (found, supported);
    }

    private static string? VscodeVersion(string root, string exe)
    {
        string? text = null;
        var package = Path.Combine(root, "resources", "app", "package.json");
        try
        {
            if (File.Exists(package))
            {
                var file = ClientConfigFileIO.ReadRegularFile(package, JsonMcpFile.MaximumBytes);
                if (JsonNode.Parse(file.Bytes)?["version"] is JsonValue value) value.TryGetValue<string>(out text);
            }
            if (text is null && File.Exists(exe)) text = FileVersionInfo.GetVersionInfo(exe).ProductVersion;
        }
        catch { return null; }
        if (text is null) return null;
        var plus = text.IndexOfAny(new[] { '-', '+' });
        if (plus >= 0) text = text[..plus];
        var parts = text.Split('.');
        return parts.Length >= 3 && parts.Take(3).All(p => p.Length > 0 && p.All(char.IsAsciiDigit))
            ? string.Join('.', parts.Take(3))
            : null;
    }

    private static IReadOnlyList<string> DefaultVSCodeRoots()
    {
        var roots = new List<string>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(local)) roots.Add(Path.Combine(local, "Programs", "Microsoft VS Code"));
        if (!string.IsNullOrEmpty(programFiles)) roots.Add(Path.Combine(programFiles, "Microsoft VS Code"));
        foreach (var command in new[] { "code.cmd", "code-insiders.cmd" })
        {
            var shim = JsonMcpProbe.FindOnPath(command);
            if (shim is null) continue;
            var root = Path.GetDirectoryName(Path.GetDirectoryName(shim));
            if (root is not null && !roots.Contains(root, StringComparer.OrdinalIgnoreCase)) roots.Add(root);
        }
        return roots;
    }

    private void EnsureHelperAndBroker(string? cli)
    {
        if (!HelperTrust.IsExecutableRegularFile(_helper) || !_signing.IsTrusted(_helper))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "helper_signature");
        var environment = JsonMcpProbe.Environment(
            _home, cli is null ? null : Path.GetDirectoryName(cli), _brokerPipeFile);
        if (!JsonMcpProbe.HelperReady(
                _helper, _home, _brokerPipeFile, _signing, MCPHelperContract.Identity.CopilotClient, environment))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "helper_contract");
        if (!_brokerHealthy(_brokerPipeName))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "broker_unhealthy");
    }

    private bool Verify(Detection detection)
    {
        try
        {
            if (Inspect().State != JsonMcpEntryState.Matching) return false;
            var cli = detection.Cli;
            var environment = JsonMcpProbe.Environment(
                _home, cli is null ? null : Path.GetDirectoryName(cli), _brokerPipeFile);
            if (!JsonMcpProbe.HelperReady(
                    _helper, _home, _brokerPipeFile, _signing, MCPHelperContract.Identity.CopilotClient, environment)
                || !_brokerHealthy(_brokerPipeName)) return false;
            if (cli is null) return true;
            var cliEnvironment = JsonMcpProbe.Environment(
                _home, Path.GetDirectoryName(cli), null, offline: true);
            var result = JsonMcpProbe.RunTool(
                cli, new[] { "mcp", "get", "askkey", "--json" }, cliEnvironment, _home);
            if (result.TimedOut || result.Status != 0) return false;
            var root = JsonNode.Parse(result.Stdout) as JsonObject;
            if (root is not JsonObject serverSet || serverSet.Count != 1
                || serverSet["askkey"] is not JsonObject reported) return false;
            var allowed = new HashSet<string> { "tools", "source", "command", "args", "enabled", "type" };
            if (reported.Any(pair => !allowed.Contains(pair.Key))) return false;
            if (!JsoncEditor.IsString(reported["source"], "user")
                || !JsoncEditor.IsTrue(reported["enabled"])) return false;
            if (reported.ContainsKey("type")
                && !JsoncEditor.IsString(reported["type"], "local")
                && !JsoncEditor.IsString(reported["type"], "stdio")) return false;
            return JsoncEditor.IsString(reported["command"], _helper)
                && OnlyString(reported["args"], "mcp") && OnlyString(reported["tools"], "*");
        }
        catch (Exception error) when (error is JsonMcpAdapterException or JsonException
            or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>Antigravity agy CLI, app and IDE share ~/.gemini/config.</summary>
public sealed class AntigravityMCPAdapter
{
    public static readonly Version MinimumCli = new(1, 5, 25);
    public static readonly Version MinimumApp = new(2, 0, 0);

    private readonly string _home;
    private readonly string _helper;
    private readonly string _brokerPipeName;
    private readonly string _brokerPipeFile;
    private readonly CodexHelperSigning _signing;
    private readonly string? _agy;
    private readonly Func<string, bool> _brokerHealthy;

    public AntigravityMCPAdapter(
        string homeDirectory,
        string backupDirectory,
        string helperPath,
        string brokerPipeName,
        string? agyExecutable = null,
        CodexHelperSigning? signing = null,
        string? brokerPipeFile = null,
        Func<string, bool>? brokerHealthy = null)
    {
        _home = Path.GetFullPath(homeDirectory);
        BackupDirectory = Path.GetFullPath(backupDirectory);
        _helper = helperPath;
        _brokerPipeName = brokerPipeName;
        _brokerPipeFile = brokerPipeFile ?? brokerPipeName;
        _signing = signing ?? CodexHelperSigning.Executable;
        _brokerHealthy = brokerHealthy ?? JsonMcpProbe.BrokerHealthy;
        _agy = agyExecutable is null ? FindAgy() : (File.Exists(agyExecutable) ? agyExecutable : null);
        ConfigPath = Path.Combine(_home, ".gemini", "config", "mcp_config.json");
    }

    public string ConfigPath { get; }
    public string BackupDirectory { get; }

    internal JsonMcpClientStatus Status()
    {
        try
        {
            var detection = Detect();
            var state = Inspect().State;
            var configured = state is JsonMcpEntryState.Matching or JsonMcpEntryState.Disabled;
            var connected = state == JsonMcpEntryState.Matching && Verify(detection);
            return new(true, configured, connected, JsonMcpStatusText.ResultMessage(configured, connected));
        }
        catch (JsonMcpAdapterException error)
        {
            return JsonMcpStatusText.FromException(error);
        }
    }

    internal void Connect()
    {
        lock (typeof(AntigravityMCPAdapter))
        {
            var detection = Detect();
            var snapshot = JsonMcpFile.Read(ConfigPath);
            var inspection = Inspect(snapshot);
            if (inspection.State is JsonMcpEntryState.Different or JsonMcpEntryState.Disabled)
            {
                throw new JsonMcpAdapterException(inspection.State == JsonMcpEntryState.Disabled
                    ? JsonMcpAdapterError.DisabledEntry
                    : JsonMcpAdapterError.ConflictingEntry);
            }
            if (inspection.State == JsonMcpEntryState.Matching) return;
            EnsureHelperAndBroker();

            var entry = new JsonObject
            {
                ["command"] = _helper,
                ["args"] = new JsonArray("mcp"),
            };
            byte[] replacement;
            if (snapshot is null)
            {
                var root = new JsonObject
                {
                    ["mcpServers"] = new JsonObject { ["askkey"] = entry },
                };
                replacement = AppendNewline(JsoncEditor.Encode(root));
            }
            else
            {
                var editor = Parse(snapshot.Bytes);
                try
                {
                    replacement = editor.SetObjectMember(
                        new[] { "mcpServers" }, "askkey", JsoncEditor.Encode(entry, indented: false));
                }
                catch (JsonException)
                {
                    throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration);
                }
            }

            var written = JsonMcpFile.Publish(ConfigPath, BackupDirectory, "antigravity-mcp", snapshot, replacement);
            if (Inspect(JsonMcpFile.Read(ConfigPath)).State != JsonMcpEntryState.Matching)
            {
                JsonMcpFile.Restore(ConfigPath, snapshot, written);
                throw new JsonMcpAdapterException(JsonMcpAdapterError.ReadbackFailed);
            }
            if (Verify(detection)) return;
            JsonMcpFile.Restore(ConfigPath, snapshot, written);
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "connection_failed");
        }
    }

    private static byte[] AppendNewline(byte[] bytes)
    {
        var result = new byte[bytes.Length + 1];
        bytes.CopyTo(result, 0);
        result[^1] = (byte)'\n';
        return result;
    }

    private JsoncEditor Parse(byte[] bytes)
    {
        try { return JsoncEditor.Parse(bytes, allowJsonc: false); }
        catch (JsonException) { throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration); }
    }

    private JsonMcpEntryInspection Inspect(JsonMcpFileSnapshot? snapshot = null)
    {
        snapshot ??= JsonMcpFile.Read(ConfigPath);
        if (snapshot is null) return new(JsonMcpEntryState.Absent);
        var root = (JsonObject)Parse(snapshot.Bytes).RootValue;
        if (!root.TryGetPropertyValue("mcpServers", out var serversNode) || serversNode is null)
            return new(JsonMcpEntryState.Absent);
        if (serversNode is not JsonObject servers)
            throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration);
        if (!servers.TryGetPropertyValue("askkey", out var entryNode)) return new(JsonMcpEntryState.Absent);
        if (entryNode is not JsonObject entry) return new(JsonMcpEntryState.Different);
        if (JsoncEditor.IsTrue(entry["disabled"])) return new(JsonMcpEntryState.Disabled);
        var effective = new JsonObject();
        foreach (var (key, value) in entry)
        {
            if (key == "disabled" && JsoncEditor.IsFalse(value)) continue;
            effective[key] = value?.DeepClone();
        }
        var matching = effective.Count == 2
            && JsoncEditor.IsString(effective["command"], _helper)
            && effective["args"] is JsonArray args && args.Count == 1 && JsoncEditor.IsString(args[0], "mcp");
        return new(matching ? JsonMcpEntryState.Matching : JsonMcpEntryState.Different);
    }

    private sealed record Detection(string? Agy, string? AppVersion);

    private Detection Detect()
    {
        var apps = SupportedApps();
        if (_agy is null)
        {
            if (apps.Count > 0) return new(null, apps.First().Version);
            if (AnyAppInstalled()) throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsupportedVersion);
            throw new JsonMcpAdapterException(JsonMcpAdapterError.NotInstalled);
        }
        var environment = JsonMcpProbe.Environment(_home, Path.GetDirectoryName(_agy), null);
        var version = JsonMcpProbe.RunTool(_agy, new[] { "--version" }, environment, _home);
        var text = version.StdoutText.Trim();
        if (version.TimedOut || version.Status != 0 || !JsonMcpProbe.IsVersionAtLeast(text, MinimumCli))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsupportedVersion);
        var help = JsonMcpProbe.RunTool(_agy, new[] { "mcp", "list", "--help" }, environment, _home);
        if (help.TimedOut || help.Status != 0
            || !help.StdoutText.Contains("mcp list", StringComparison.OrdinalIgnoreCase))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsupportedCli);
        return new(_agy, null);
    }

    private string? FindAgy()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string?[] candidates =
        [
            string.IsNullOrEmpty(local) ? null : Path.Combine(local, "agy", "bin", "agy.exe"),
            Path.Combine(_home, ".local", "bin", "agy.exe"),
            JsonMcpProbe.FindOnPath("agy.exe", "agy.cmd", "agy.bat"),
        ];
        return candidates.FirstOrDefault(path => path is not null && File.Exists(path));
    }

    private List<(string Path, string Version)> SupportedApps()
    {
        var result = new List<(string, string)>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var roots = new List<string>();
        if (!string.IsNullOrEmpty(local))
        {
            roots.Add(Path.Combine(local, "Programs", "Antigravity"));
            roots.Add(Path.Combine(local, "Programs", "Antigravity IDE"));
        }
        if (!string.IsNullOrEmpty(programFiles))
        {
            roots.Add(Path.Combine(programFiles, "Antigravity"));
            roots.Add(Path.Combine(programFiles, "Antigravity IDE"));
        }
        foreach (var root in roots)
        {
            foreach (var exe in new[] { "Antigravity.exe", "Antigravity IDE.exe" })
            {
                var path = Path.Combine(root, exe);
                if (!File.Exists(path)) continue;
                var version = NormalizeVersion(FileVersionInfo.GetVersionInfo(path).ProductVersion);
                if (version is not null && JsonMcpProbe.IsVersionAtLeast(version, MinimumApp))
                    result.Add((path, version));
            }
        }
        return result;
    }

    private bool AnyAppInstalled()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return new[]
        {
            Path.Combine(local, "Programs", "Antigravity", "Antigravity.exe"),
            Path.Combine(local, "Programs", "Antigravity IDE", "Antigravity IDE.exe"),
            Path.Combine(programFiles, "Antigravity", "Antigravity.exe"),
            Path.Combine(programFiles, "Antigravity IDE", "Antigravity IDE.exe"),
        }.Any(File.Exists);
    }

    private static string? NormalizeVersion(string? text)
    {
        if (text is null) return null;
        var plus = text.IndexOfAny(new[] { '-', '+' });
        if (plus >= 0) text = text[..plus];
        var parts = text.Split('.');
        return parts.Length >= 3 && parts.Take(3).All(p => p.Length > 0 && p.All(char.IsAsciiDigit))
            ? string.Join('.', parts.Take(3)) : null;
    }

    private bool Verify(Detection detection)
    {
        try
        {
            if (Inspect().State != JsonMcpEntryState.Matching) return false;
            if (detection.Agy is not null && !AgyListsEntry(detection.Agy)) return false;
            var environment = JsonMcpProbe.Environment(
                _home, detection.Agy is null ? null : Path.GetDirectoryName(detection.Agy), _brokerPipeFile);
            return JsonMcpProbe.HelperReady(
                    _helper, _home, _brokerPipeFile, _signing, MCPHelperContract.Identity.AntigravityClient, environment)
                && _brokerHealthy(_brokerPipeName);
        }
        catch (Exception error) when (error is JsonMcpAdapterException or JsonException
            or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool AgyListsEntry(string agy)
    {
        var environment = JsonMcpProbe.Environment(_home, Path.GetDirectoryName(agy), null);
        var listed = JsonMcpProbe.RunTool(agy, new[] { "mcp", "list" }, environment, _home);
        if (listed.TimedOut || listed.Status != 0) return false;
        var lines = listed.StdoutText.Replace("\r", "", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 1 && lines[0].Trim() == "No MCP servers configured.") return false;
        if (lines.Length < 2) return false;
        var header = Regex.Split(lines[0].Trim(), @"\s{2,}").Select(part => part.Trim()).ToArray();
        if (!header.SequenceEqual(new[] { "NAME", "TYPE", "STATUS", "COMMAND/URL" })) return false;
        var rows = new List<string[]>();
        foreach (var line in lines.Skip(1))
        {
            var cells = Regex.Split(line.Trim(), @"\s{2,}").Select(part => part.Trim()).ToArray();
            if (cells.Length != 4) return false;
            rows.Add(cells);
        }
        var askkey = rows.Where(row => row[0] == "askkey").ToArray();
        if (askkey.Length != 1) return false;
        var command = askkey[0][3];
        return askkey[0][1] == "stdio" && askkey[0][2] == "enabled"
            && (command == _helper + " mcp" || command == "\"" + _helper + "\" mcp");
    }

    private void EnsureHelperAndBroker()
    {
        if (!HelperTrust.IsExecutableRegularFile(_helper) || !_signing.IsTrusted(_helper))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "helper_signature");
        var environment = JsonMcpProbe.Environment(_home, _agy is null ? null : Path.GetDirectoryName(_agy), _brokerPipeFile);
        if (!JsonMcpProbe.HelperReady(
                _helper, _home, _brokerPipeFile, _signing, MCPHelperContract.Identity.AntigravityClient, environment))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "helper_contract");
        if (!_brokerHealthy(_brokerPipeName))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "broker_unhealthy");
    }
}

/// <summary>OpenCode global config in ~/.config/opencode; MCP only, no hook.</summary>
public sealed class OpenCodeMCPAdapter
{
    public const string MinimumVersion = "1.19.6";
    public const string Schema = "https://opencode.ai/config.json";

    private readonly string _home;
    private readonly string _helper;
    private readonly string _brokerPipeName;
    private readonly string _brokerPipeFile;
    private readonly CodexHelperSigning _signing;
    private readonly string? _executable;
    private readonly Func<string, bool> _brokerHealthy;

    public OpenCodeMCPAdapter(
        string homeDirectory,
        string backupDirectory,
        string helperPath,
        string brokerPipeName,
        string? executable = null,
        CodexHelperSigning? signing = null,
        string? brokerPipeFile = null,
        Func<string, bool>? brokerHealthy = null)
    {
        _home = Path.GetFullPath(homeDirectory);
        BackupDirectory = Path.GetFullPath(backupDirectory);
        _helper = helperPath;
        _brokerPipeName = brokerPipeName;
        _brokerPipeFile = brokerPipeFile ?? brokerPipeName;
        _signing = signing ?? CodexHelperSigning.Executable;
        _brokerHealthy = brokerHealthy ?? JsonMcpProbe.BrokerHealthy;
        _executable = executable is null
            ? FindExecutable()
            : (File.Exists(executable) ? executable : null);
        ConfigDirectory = Path.Combine(_home, ".config", "opencode");
        JsonPath = Path.Combine(ConfigDirectory, "opencode.json");
        JsoncPath = Path.Combine(ConfigDirectory, "opencode.jsonc");
        LegacyPath = Path.Combine(ConfigDirectory, "config.json");
    }

    public string ConfigDirectory { get; }
    public string JsonPath { get; }
    public string JsoncPath { get; }
    public string LegacyPath { get; }
    public string BackupDirectory { get; }
    public string DefaultConfigPath => JsonPath;

    internal JsonMcpClientStatus Status()
    {
        try
        {
            var executable = Detect();
            var (path, snapshot) = Target();
            var state = Inspect(snapshot).State;
            var configured = state != JsonMcpEntryState.Absent;
            var connected = state == JsonMcpEntryState.Matching && Verify(executable);
            return new(true, configured, connected, JsonMcpStatusText.ResultMessage(configured, connected));
        }
        catch (JsonMcpAdapterException error)
        {
            return JsonMcpStatusText.FromException(error);
        }
    }

    internal void Connect()
    {
        lock (typeof(OpenCodeMCPAdapter))
        {
            var executable = Detect();
            var (path, snapshot) = Target();
            var inspection = Inspect(snapshot);
            if (inspection.State is JsonMcpEntryState.Different or JsonMcpEntryState.Disabled
                or JsonMcpEntryState.Duplicate)
            {
                throw new JsonMcpAdapterException(inspection.State switch
                {
                    JsonMcpEntryState.Disabled => JsonMcpAdapterError.DisabledEntry,
                    JsonMcpEntryState.Duplicate => JsonMcpAdapterError.DuplicateEntry,
                    _ => JsonMcpAdapterError.ConflictingEntry,
                });
            }
            if (inspection.State == JsonMcpEntryState.Matching) return;
            EnsureHelperAndBroker(executable);

            var entry = new JsonObject
            {
                ["type"] = "local",
                ["command"] = new JsonArray(_helper, "mcp"),
            };
            byte[] replacement;
            if (snapshot is null)
            {
                var root = new JsonObject
                {
                    ["$schema"] = Schema,
                    ["mcp"] = new JsonObject
                    {
                        ["servers"] = new JsonObject { ["askkey"] = entry },
                    },
                };
                replacement = AppendNewline(JsoncEditor.Encode(root));
            }
            else
            {
                var editor = Parse(snapshot.Bytes);
                try
                {
                    replacement = editor.SetObjectMember(
                        new[] { "mcp", "servers" }, "askkey", JsoncEditor.Encode(entry, indented: false));
                }
                catch (JsonException)
                {
                    throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration);
                }
            }

            var written = JsonMcpFile.Publish(
                path, BackupDirectory, Path.GetFileName(path).Replace('.', '-'), snapshot, replacement);
            var readback = Inspect(JsonMcpFile.Read(path));
            if (readback.State != JsonMcpEntryState.Matching || readback.Shape != "v2")
            {
                JsonMcpFile.Restore(path, snapshot, written);
                throw new JsonMcpAdapterException(JsonMcpAdapterError.ReadbackFailed);
            }
            if (Verify(executable)) return;
            JsonMcpFile.Restore(path, snapshot, written);
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "connection_failed");
        }
    }

    private static byte[] AppendNewline(byte[] bytes)
    {
        var result = new byte[bytes.Length + 1];
        bytes.CopyTo(result, 0);
        result[^1] = (byte)'\n';
        return result;
    }

    private JsoncEditor Parse(byte[] bytes)
    {
        try { return JsoncEditor.Parse(bytes, allowJsonc: true); }
        catch (JsonException) { throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration); }
    }

    private string? FindExecutable()
    {
        string?[] candidates =
        [
            Path.Combine(_home, ".opencode", "bin", "opencode.exe"),
            Path.Combine(_home, ".opencode", "bin", "opencode.cmd"),
            Path.Combine(_home, ".local", "bin", "opencode.exe"),
            JsonMcpProbe.FindOnPath("opencode.exe", "opencode.cmd", "opencode.bat"),
        ];
        return candidates.FirstOrDefault(path => path is not null && File.Exists(path));
    }

    private string Detect()
    {
        if (_executable is null) throw new JsonMcpAdapterException(JsonMcpAdapterError.NotInstalled);
        var temporary = Path.Combine(Path.GetTempPath(), "askkey-opencode-" + Guid.NewGuid().ToString("N"));
        var tempHome = Path.Combine(temporary, "home");
        try
        {
            Directory.CreateDirectory(tempHome);
            var environment = JsonMcpProbe.Environment(
                tempHome, Path.GetDirectoryName(_executable), null);
            var result = JsonMcpProbe.RunTool(_executable, new[] { "--version" }, environment, temporary);
            var text = result.StdoutText.Trim();
            if (result.TimedOut || result.Status != 0
                || !JsonMcpProbe.IsVersionAtLeast(text, Version.Parse(MinimumVersion)))
                throw new JsonMcpAdapterException(JsonMcpAdapterError.UnsupportedVersion);
            return _executable;
        }
        finally
        {
            try { Directory.Delete(temporary, recursive: true); } catch { }
        }
    }

    private (string Path, JsonMcpFileSnapshot? Snapshot) Target()
    {
        var json = JsonMcpFile.Read(JsonPath);
        var jsonc = JsonMcpFile.Read(JsoncPath);
        if (json is null && jsonc is null) return (JsonPath, null);
        if (json is not null && jsonc is null) return (JsonPath, json);
        if (json is null && jsonc is not null) return (JsoncPath, jsonc);
        var jsonHasMcp = HasMcp(json!.Bytes);
        var jsoncHasMcp = HasMcp(jsonc!.Bytes);
        if (jsonHasMcp == jsoncHasMcp)
            throw new JsonMcpAdapterException(JsonMcpAdapterError.AmbiguousConfiguration);
        return jsonHasMcp ? (JsonPath, json) : (JsoncPath, jsonc);
    }

    private bool HasMcp(byte[] bytes)
    {
        var root = (JsonObject)Parse(bytes).RootValue;
        return root.ContainsKey("mcp");
    }

    private JsonMcpEntryInspection Inspect(JsonMcpFileSnapshot? snapshot, bool requireV2 = false)
    {
        if (snapshot is null) return new(JsonMcpEntryState.Absent);
        var root = (JsonObject)Parse(snapshot.Bytes).RootValue;
        if (!root.TryGetPropertyValue("mcp", out var mcpNode) || mcpNode is null)
            return new(JsonMcpEntryState.Absent);
        if (mcpNode is not JsonObject mcp)
            throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration);
        JsonObject? servers = null;
        if (mcp.TryGetPropertyValue("servers", out var serversNode) && serversNode is not null)
        {
            servers = serversNode as JsonObject
                ?? throw new JsonMcpAdapterException(JsonMcpAdapterError.InvalidConfiguration);
        }
        var flatExists = mcp.TryGetPropertyValue("askkey", out var flat);
        var nestedExists = servers is not null && servers.TryGetPropertyValue("askkey", out var nested);
        if (flatExists && nestedExists) return new(JsonMcpEntryState.Duplicate);
        if (!flatExists && !nestedExists) return new(JsonMcpEntryState.Absent);
        var entry = flatExists ? flat : servers!["askkey"];
        var shape = flatExists ? "v1" : "v2";
        return new(EntryState(entry), shape);
    }

    private JsonMcpEntryState EntryState(JsonNode? raw)
    {
        if (raw is not JsonObject entry) return JsonMcpEntryState.Different;
        if (JsoncEditor.IsFalse(entry["enabled"]) || JsoncEditor.IsTrue(entry["disabled"]))
            return JsonMcpEntryState.Disabled;
        var effective = new JsonObject();
        foreach (var (key, value) in entry)
        {
            if ((key == "enabled" && JsoncEditor.IsTrue(value))
                || (key == "disabled" && JsoncEditor.IsFalse(value))) continue;
            effective[key] = value?.DeepClone();
        }
        var matches = effective.Count == 2
            && JsoncEditor.IsString(effective["type"], "local")
            && effective["command"] is JsonArray command && command.Count == 2
            && JsoncEditor.IsString(command[0], _helper)
            && JsoncEditor.IsString(command[1], "mcp");
        return matches ? JsonMcpEntryState.Matching : JsonMcpEntryState.Different;
    }

    private bool Verify(string executable)
    {
        try
        {
            var (_, snapshot) = Target();
            var readback = Inspect(snapshot);
            if (readback.State != JsonMcpEntryState.Matching) return false;
            if (LoadLeavesFilesUnchanged())
            {
                var resolved = RunResolved(executable);
                if (!resolved) return false;
            }
            var environment = JsonMcpProbe.Environment(
                _home, Path.GetDirectoryName(executable), _brokerPipeFile);
            return JsonMcpProbe.HelperReady(
                    _helper, _home, _brokerPipeFile, _signing, MCPHelperContract.Identity.OpenCodeClient, environment)
                && _brokerHealthy(_brokerPipeName);
        }
        catch (Exception error) when (error is JsonMcpAdapterException or JsonException
            or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool LoadLeavesFilesUnchanged()
    {
        foreach (var path in new[] { JsonPath, JsoncPath, LegacyPath })
        {
            try
            {
                var snapshot = JsonMcpFile.Read(path);
                if (snapshot is null) continue;
                var root = Parse(snapshot.Bytes).RootValue as JsonObject;
                if (root is null || !root.ContainsKey("$schema")) return false;
            }
            catch (Exception error) when (error is JsonMcpAdapterException or JsonException)
            {
                return false;
            }
        }
        return true;
    }

    private bool RunResolved(string executable)
    {
        var directory = Path.Combine(Path.GetTempPath(), "askkey-opencode-resolve-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            var environment = JsonMcpProbe.Environment(_home, Path.GetDirectoryName(executable), null);
            var result = JsonMcpProbe.RunTool(
                executable, new[] { "debug", "config", "--pure" }, environment, directory, 4 * 1024 * 1024);
            if (result.TimedOut || result.Status != 0) return false;
            var root = JsonNode.Parse(result.Stdout) as JsonObject;
            if (root?["mcp"] is not JsonObject mcp) return false;
            var entries = new List<JsonNode?>();
            if (mcp.TryGetPropertyValue("askkey", out var flat)) entries.Add(flat);
            if (mcp["servers"] is JsonObject servers && servers.TryGetPropertyValue("askkey", out var nested))
                entries.Add(nested);
            if (entries.Count != 1 || entries[0] is not JsonObject entry) return false;
            var effective = new JsonObject();
            foreach (var (key, value) in entry)
            {
                if (key == "enabled" && JsoncEditor.IsTrue(value)) continue;
                effective[key] = value?.DeepClone();
            }
            return effective.Count == 2
                && JsoncEditor.IsString(effective["type"], "local")
                && effective["command"] is JsonArray command && command.Count == 2
                && JsoncEditor.IsString(command[0], _helper)
                && JsoncEditor.IsString(command[1], "mcp");
        }
        catch
        {
            return false;
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private void EnsureHelperAndBroker(string executable)
    {
        if (!HelperTrust.IsExecutableRegularFile(_helper) || !_signing.IsTrusted(_helper))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "helper_signature");
        var environment = JsonMcpProbe.Environment(_home, Path.GetDirectoryName(executable), _brokerPipeFile);
        if (!JsonMcpProbe.HelperReady(
                _helper, _home, _brokerPipeFile, _signing, MCPHelperContract.Identity.OpenCodeClient, environment))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "helper_contract");
        if (!_brokerHealthy(_brokerPipeName))
            throw new JsonMcpAdapterException(JsonMcpAdapterError.VerificationFailed, "broker_unhealthy");
    }
}
