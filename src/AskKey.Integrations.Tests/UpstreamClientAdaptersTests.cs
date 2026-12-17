using System.Text.Json.Nodes;
using System.Text;

namespace AskKey.Integrations.Tests;

public sealed class UpstreamClientAdaptersTests
{
    [Fact]
    public void JsoncEditorPreservesCommentsAndTrailingCommasWhenAddingANestedMember()
    {
        var original =
            """
            // opencode settings
            {
              "$schema": "https://opencode.ai/config.json",
              "mcp": {
                "other": {"type": "local", "command": ["other.exe"]},
              },
            }
            """;
        var editor = JsoncEditor.Parse(Encoding.UTF8.GetBytes(original), allowJsonc: true);
        var entry = JsoncEditor.Encode(new JsonObject
        {
            ["type"] = "local",
            ["command"] = new JsonArray("askkey.exe", "mcp"),
        }, indented: false);

        var after = editor.SetObjectMember(new[] { "mcp", "servers" }, "askkey", entry);
        var text = Encoding.UTF8.GetString(after);

        Assert.Contains("// opencode settings", text, StringComparison.Ordinal);
        Assert.Contains("other.exe", text, StringComparison.Ordinal);
        var reparsed = JsoncEditor.Parse(after, allowJsonc: true);
        var root = reparsed.RootValue.AsObject();
        var servers = root["mcp"]!["servers"]!.AsObject();
        Assert.True(servers.ContainsKey("askkey"), text);
        Assert.Equal("local", servers["askkey"]!["type"]!.GetValue<string>());
        Assert.NotNull(root["mcp"]!["other"]);
    }

    [Fact]
    public void CopilotHookUsesWindowsPowerShellAndIsIdempotent()
    {
        using var temp = new TempDirectory();
        var helper = TestFiles.WriteExecutable(temp.Combine("app", "askkey.exe"));
        var path = temp.Combine("home", ".copilot", "hooks", "askkey-discovery.json");
        var configuration = CommandDiscoveryClient.Copilot.Configuration(
            temp.Combine("home"), helper, temp.Combine("backups"));

        var plan = configuration.Preview();
        Assert.True(plan.Changed);
        configuration.Apply(plan);

        var document = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        var prompt = document["hooks"]!["userPromptSubmitted"]![0]!.AsObject();
        Assert.Contains("hook copilot", prompt["powershell"]!.GetValue<string>());
        Assert.Equal(
            "^(bash|askkey[-/]list_credentials)$",
            document["hooks"]!["preToolUse"]![0]!["matcher"]!.GetValue<string>());
        Assert.True(configuration.HasExpectedHook());
        Assert.False(configuration.Preview().Changed);
    }

    [Fact]
    public void AntigravityHookMergesItsTopLevelMemberAndKeepsOtherHooks()
    {
        using var temp = new TempDirectory();
        var helper = TestFiles.WriteExecutable(temp.Combine("app", "askkey.exe"));
        var path = temp.Write("home/.gemini/config/hooks.json",
            """
            {
              "review": {
                "SessionStart": [{"type":"command","command":"other.exe"}]
              },
              "enabled": true
            }
            """);
        var configuration = CommandDiscoveryClient.Antigravity.Configuration(
            temp.Combine("home"), helper, temp.Combine("backups"));

        configuration.Apply(configuration.Preview());

        var document = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        Assert.True(document["enabled"]!.GetValue<bool>());
        Assert.Equal("other.exe", document["review"]!["SessionStart"]![0]!["command"]!.GetValue<string>());
        var handler = document["askkey-discovery"]!["SessionStart"]![0]!.AsObject();
        Assert.Contains("hook antigravity", handler["command"]!.GetValue<string>());
        Assert.Equal(10, handler["timeout"]!.GetValue<int>());
        Assert.True(configuration.HasExpectedHook());
        Assert.False(configuration.Preview().Changed);
    }

    [Fact]
    public void CopilotConnectPreservesJsoncAndVerifiesThroughTheCli()
    {
        using var temp = new TempDirectory();
        var home = temp.Combine("home");
        Directory.CreateDirectory(home);
        var helper = TestFiles.InstallFixture(temp.Combine("home", ".askkey", "askkey.exe"));
        var copilot = TestFiles.InstallFixture(temp.Combine("home", ".bin", "copilot.exe"));
        temp.Write("home/.copilot/mcp-config.json",
            """
            // user comment
            {
              "mcpServers": {
                "other": {"command": "other.exe"}
              },
              "theme": "dark",
            }
            """);
        var connector = new AgentConnector(
            home, temp.Combine("support"), helper, "unused-pipe", "ok-test",
            signing: CodexHelperSigning.Development, copilotExecutable: copilot, brokerHealthy: _ => true);

        var connected = connector.Connect(AgentClientKind.Copilot);

        Assert.True(connected.Connected, connected.Message);
        var text = File.ReadAllText(temp.Combine("home", ".copilot", "mcp-config.json"));
        Assert.Contains("// user comment", text, StringComparison.Ordinal);
        Assert.Contains("other.exe", text, StringComparison.Ordinal);
        Assert.Contains("askkey", text, StringComparison.Ordinal);
        Assert.Contains("\"tools\"", text, StringComparison.Ordinal);
        var status = connector.Check(AgentClientKind.Copilot);
        Assert.True(status.Connected, status.Message);
        Assert.True(status.DiscoveryConfigured);
    }

    [Fact]
    public void CopilotRefusesAnExistingCustomEntryWithoutChangingIt()
    {
        using var temp = new TempDirectory();
        var home = temp.Combine("home");
        Directory.CreateDirectory(home);
        var helper = TestFiles.InstallFixture(temp.Combine("home", ".askkey", "askkey.exe"));
        var copilot = TestFiles.InstallFixture(temp.Combine("home", ".bin", "copilot.exe"));
        var original = "{\"mcpServers\":{\"askkey\":{\"command\":\"other.exe\",\"args\":[\"mcp\"]}}}\n";
        temp.Write("home/.copilot/mcp-config.json", original);
        var connector = new AgentConnector(
            home, temp.Combine("support"), helper, "unused-pipe", "ok-test",
            signing: CodexHelperSigning.Development, copilotExecutable: copilot, brokerHealthy: _ => true);

        var status = connector.Connect(AgentClientKind.Copilot);

        Assert.False(status.Connected);
        Assert.Equal(original, File.ReadAllText(temp.Combine("home", ".copilot", "mcp-config.json")));
        Assert.False(File.Exists(temp.Combine("home", ".copilot", "hooks", "askkey-discovery.json")));
    }

    [Fact]
    public void CopilotShimFallsBackToVSCodeWhenTheStandaloneCliIsNotInstalled()
    {
        using var temp = new TempDirectory();
        var home = temp.Combine("home");
        Directory.CreateDirectory(home);
        var helper = TestFiles.InstallFixture(temp.Combine("home", ".askkey", "askkey.exe"));
        var shim = TestFiles.InstallFixture(temp.Combine("home", ".bin", "copilot.exe"));
        temp.Write("home/copilot-shim-missing", "1");
        var root = temp.Combine("vscode");
        Directory.CreateDirectory(root);
        temp.Write("vscode/Code.exe", "fixture");
        temp.Write("vscode/resources/app/package.json", "{\"version\":\"1.150.0\"}");
        var adapter = new CopilotMCPAdapter(
            home, temp.Combine("support"), helper, "unused-pipe",
            cliExecutable: shim, vscodeRoots: new[] { root },
            signing: CodexHelperSigning.Development, brokerPipeFile: "ok-test", brokerHealthy: _ => true);

        adapter.Connect();

        var status = adapter.Status();
        Assert.True(status.Connected, status.Message);
        Assert.True(File.Exists(temp.Combine("home", ".copilot", "mcp-config.json")));
    }

    [Fact]
    public void AntigravityConnectVerifiesAndKeepsExistingServers()
    {
        using var temp = new TempDirectory();
        var home = temp.Combine("home");
        Directory.CreateDirectory(home);
        var helper = TestFiles.InstallFixture(temp.Combine("home", ".askkey", "askkey.exe"));
        var agy = TestFiles.InstallFixture(temp.Combine("home", ".bin", "agy.exe"));
        temp.Write("home/.gemini/config/mcp_config.json",
            "{\"mcpServers\":{\"other\":{\"command\":\"other.exe\",\"args\":[\"mcp\"]}}}\n");
        var connector = new AgentConnector(
            home, temp.Combine("support"), helper, "unused-pipe", "ok-test",
            signing: CodexHelperSigning.Development, agyExecutable: agy, brokerHealthy: _ => true);

        var connected = connector.Connect(AgentClientKind.Antigravity);

        Assert.True(connected.Connected, connected.Message);
        var config = JsonNode.Parse(File.ReadAllText(temp.Combine("home", ".gemini", "config", "mcp_config.json")))!;
        Assert.Equal("other.exe", config["mcpServers"]!["other"]!["command"]!.GetValue<string>());
        Assert.Equal(helper, config["mcpServers"]!["askkey"]!["command"]!.GetValue<string>());
        Assert.True(File.Exists(temp.Combine("home", ".gemini", "config", "hooks.json")));
        Assert.True(connector.Check(AgentClientKind.Antigravity).Connected);
    }

    [Fact]
    public void AntigravityBelowTheVerifiedFloorIsReportedButNotWritten()
    {
        using var temp = new TempDirectory();
        var home = temp.Combine("home");
        Directory.CreateDirectory(home);
        var helper = TestFiles.InstallFixture(temp.Combine("home", ".askkey", "askkey.exe"));
        var agy = TestFiles.InstallFixture(temp.Combine("home", ".bin", "agy.exe"));
        temp.Write("home/agy-version", "1.5.18");
        var connector = new AgentConnector(
            home, temp.Combine("support"), helper, "unused-pipe", "ok-test",
            signing: CodexHelperSigning.Development, agyExecutable: agy, brokerHealthy: _ => true);

        var status = connector.Check(AgentClientKind.Antigravity);
        var connect = connector.Connect(AgentClientKind.Antigravity);

        Assert.True(status.Installed);
        Assert.False(status.Connected);
        Assert.Contains("not verified", status.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(connect.Connected);
        Assert.False(File.Exists(temp.Combine("home", ".gemini", "config", "mcp_config.json")));
    }

    [Fact]
    public void OpenCodeConnectPreservesJsoncAndDoesNotInstallAHook()
    {
        using var temp = new TempDirectory();
        var home = temp.Combine("home");
        Directory.CreateDirectory(home);
        var helper = TestFiles.InstallFixture(temp.Combine("home", ".askkey", "askkey.exe"));
        var opencode = TestFiles.InstallFixture(temp.Combine("home", ".bin", "opencode.exe"));
        var original =
            """
            // opencode settings
            {
              "$schema": "https://opencode.ai/config.json",
              "mcp": {
                "other": {"type": "local", "command": ["other.exe"]},
              },
            }
            """;
        temp.Write("home/.config/opencode/opencode.jsonc", original);
        var connector = new AgentConnector(
            home, temp.Combine("support"), helper, "unused-pipe", "ok-test",
            signing: CodexHelperSigning.Development, opencodeExecutable: opencode, brokerHealthy: _ => true);

        var connected = connector.Connect(AgentClientKind.OpenCode);

        Assert.True(connected.Connected, connected.Message);
        Assert.True(connected.DiscoverySupported == false);
        var text = File.ReadAllText(temp.Combine("home", ".config", "opencode", "opencode.jsonc"));
        Assert.Contains("// opencode settings", text, StringComparison.Ordinal);
        Assert.Contains("other.exe", text, StringComparison.Ordinal);
        Assert.Contains("\"servers\"", text, StringComparison.Ordinal);
        Assert.False(File.Exists(temp.Combine("home", ".config", "opencode", "hooks.json")));
        Assert.True(connector.Check(AgentClientKind.OpenCode).Connected);
    }

    [Fact]
    public void OpenCodeRefusesBothEntryShapesAndPreservesTheFile()
    {
        using var temp = new TempDirectory();
        var home = temp.Combine("home");
        Directory.CreateDirectory(home);
        var helper = TestFiles.InstallFixture(temp.Combine("home", ".askkey", "askkey.exe"));
        var opencode = TestFiles.InstallFixture(temp.Combine("home", ".bin", "opencode.exe"));
        var original =
            "{\"mcp\":{\"askkey\":{\"type\":\"local\",\"command\":[\"a\",\"mcp\"]},\"servers\":{\"askkey\":{\"type\":\"local\",\"command\":[\"b\",\"mcp\"]}}}}\n";
        temp.Write("home/.config/opencode/opencode.json", original);
        var connector = new AgentConnector(
            home, temp.Combine("support"), helper, "unused-pipe", "ok-test",
            signing: CodexHelperSigning.Development, opencodeExecutable: opencode, brokerHealthy: _ => true);

        var status = connector.Connect(AgentClientKind.OpenCode);

        Assert.False(status.Connected);
        Assert.Equal(original, File.ReadAllText(temp.Combine("home", ".config", "opencode", "opencode.json")));
    }
}
