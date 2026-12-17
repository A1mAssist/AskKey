using System.Text;
using System.Text.Json.Nodes;
using AskKey.Broker.Transport;

namespace AskKey.Helper.Tests;

public sealed class HookTests
{
    [Fact]
    public void CodexSshIsDeniedThenReleasedAfterCatalogAttempt()
    {
        using var temp = new TempDirectory();
        var store = new DiscoveryTurnStore(temp.Combine("credential-discovery"));
        var first = RunHook("codex", CodexInput("PreToolUse", "Bash", "ssh-call-1", "ssh host"), store);
        var firstResponse = Single(first);
        Assert.Equal(
            "deny",
            firstResponse["hookSpecificOutput"]!["permissionDecision"]!.GetValue<string>());

        Assert.Equal(string.Empty, RunHook("codex", CodexInput(
            "PreToolUse", "mcp__askkey__list_credentials", "catalog-1", "{}"), store));
        Assert.Equal(string.Empty, RunHook("codex", CodexInput(
            "PostToolUse", "mcp__askkey__list_credentials", "catalog-1", "{}"), store));
        Assert.Equal(string.Empty, RunHook("codex", CodexInput(
            "PreToolUse", "Bash", "ssh-call-2", "ssh host"), store));
    }

    [Fact]
    public void CursorSshDenialHasCursorShapeAndNonSshAllows()
    {
        using var temp = new TempDirectory();
        var store = new DiscoveryTurnStore(temp.Combine("credential-discovery"));
        var denied = RunHook("cursor", CursorInput("Shell", "ssh host"), store);
        var response = Single(denied);
        Assert.Equal("deny", response["permission"]!.GetValue<string>());
        Assert.Contains("This SSH command has NOT run", response["agent_message"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(response["user_message"]!.GetValue<string>()));

        var allowed = RunHook("cursor", CursorInput("Shell", "ls -la"), store);
        Assert.Equal("allow", Single(allowed)["permission"]!.GetValue<string>());
    }

    [Fact]
    public void ClaudeAndGrokSshDenialsUsePreToolUseShape()
    {
        using var temp = new TempDirectory();
        var store = new DiscoveryTurnStore(temp.Combine("credential-discovery"));
        var claude = Single(RunHook("claude", new JsonObject
        {
            ["hook_event_name"] = "PreToolUse",
            ["session_id"] = "claude-session",
            ["tool_name"] = "Bash",
            ["tool_use_id"] = "claude-call",
            ["tool_input"] = new JsonObject { ["command"] = "ssh host" },
        }, store));
        Assert.Equal(
            "deny",
            claude["hookSpecificOutput"]!["permissionDecision"]!.GetValue<string>());

        var grok = Single(RunHook("grok", new JsonObject
        {
            ["hookEventName"] = "pre_tool_use",
            ["sessionId"] = "grok-session",
            ["toolName"] = "run_terminal_command",
            ["toolUseId"] = "grok-call",
            ["toolInput"] = new JsonObject { ["command"] = "ssh host" },
        }, store));
        Assert.Equal(
            "deny",
            grok["hookSpecificOutput"]!["permissionDecision"]!.GetValue<string>());
    }

    [Fact]
    public void ThirtySecondsWithoutCatalogProgressReleasesTheReminder()
    {
        using var temp = new TempDirectory();
        var now = 1000d;
        var store = new DiscoveryTurnStore(temp.Combine("credential-discovery"), () => now);
        var blocked = Single(RunHook("codex", CodexInput(
            "PreToolUse", "Bash", "ssh-call-1", "ssh host"), store));
        Assert.Equal("deny", blocked["hookSpecificOutput"]!["permissionDecision"]!.GetValue<string>());

        now += 31;
        Assert.Equal(string.Empty, RunHook("codex", CodexInput(
            "PreToolUse", "Bash", "ssh-call-2", "ssh host"), store));
    }

    [Fact]
    public void DiscoveryStateStoresOnlyHashesTimestampsAndCompletion()
    {
        using var temp = new TempDirectory();
        var store = new DiscoveryTurnStore(temp.Combine("credential-discovery"), () => 1000d);
        _ = RunHook("codex", CodexInput(
            "PreToolUse", "mcp__askkey__list_credentials", "catalog-1", "{}", "session-secret", "turn-secret"), store);
        _ = RunHook("codex", CodexInput(
            "PostToolUse", "mcp__askkey__list_credentials", "catalog-1", "{}", "session-secret", "turn-secret"), store);

        var statePath = Path.Combine(store.Directory, "state.json");
        Assert.True(File.Exists(statePath));
        Assert.True(BrokerAcl.IsPrivateDirectory(store.Directory));
        Assert.True(HelperProcess.IsPrivateFile(statePath));
        var state = File.ReadAllText(statePath);
        Assert.True(Encoding.UTF8.GetByteCount(state) <= 1_048_576);
        Assert.DoesNotContain("session-secret", state, StringComparison.Ordinal);
        Assert.DoesNotContain("turn-secret", state, StringComparison.Ordinal);
        Assert.Contains("\"completed\":true", state, StringComparison.Ordinal);
    }

    [Fact]
    public void HelperLocalizationSelectsChineseAndEnglish()
    {
        Assert.Equal(
            "Ask Key：连接前先查询凭证目录。",
            HelperLocalization.Localized(HelperLocalization.CatalogReminder, new[] { "zh-CN" }));
        Assert.Equal(
            HelperLocalization.CatalogReminder,
            HelperLocalization.Localized(HelperLocalization.CatalogReminder, new[] { "en-US" }));
    }

    [Fact]
    public void InvalidHookInputAndStateFailOpen()
    {
        using var temp = new TempDirectory();
        var stateDirectory = temp.Combine("credential-discovery");
        Directory.CreateDirectory(stateDirectory);
        File.WriteAllText(Path.Combine(stateDirectory, "state.json"), "{bad json");
        var store = new DiscoveryTurnStore(stateDirectory);
        var output = RunHook("codex", CodexInput(
            "PreToolUse", "Bash", "call", "ssh host"), store);
        Assert.Equal(string.Empty, output);

        var cursor = RunHookRaw("cursor", "{bad json");
        Assert.Equal("allow", Single(cursor)["permission"]!.GetValue<string>());
    }

    [Fact]
    public void CopilotPromptCatalogCompletionReleasesTheFollowingSsh()
    {
        using var temp = new TempDirectory();
        var store = new DiscoveryTurnStore(temp.Combine("credential-discovery"), () => 1000d);
        Assert.Equal(string.Empty, RunHook("copilot", CopilotPrompt("session-a"), store));
        var denied = Single(RunHook("copilot", CopilotTool(
            "bash", new JsonObject { ["command"] = "ssh host" }, after: false, "session-a"), store));
        Assert.Equal("deny", denied["permissionDecision"]!.GetValue<string>());
        Assert.Contains("This SSH command has NOT run", denied["permissionDecisionReason"]!.GetValue<string>());

        Assert.Equal(string.Empty, RunHook("copilot", CopilotTool(
            "askkey-list_credentials", new JsonObject(), after: false, "session-a"), store));
        Assert.Equal(string.Empty, RunHook("copilot", CopilotTool(
            "askkey-list_credentials", new JsonObject(), after: true, "session-a"), store));
        Assert.Equal(string.Empty, RunHook("copilot", CopilotTool(
            "bash", new JsonObject { ["command"] = "ssh host" }, after: false, "session-a"), store));
    }

    [Fact]
    public void CopilotAcceptsStringToolArgsAndSettlesOnAnUnmatchedCompletion()
    {
        using var temp = new TempDirectory();
        var store = new DiscoveryTurnStore(temp.Combine("credential-discovery"), () => 1000d);
        Assert.Equal(string.Empty, RunHook("copilot", CopilotPrompt("session-b"), store));
        var denied = Single(RunHook("copilot", CopilotTool(
            "bash", "{\"command\":\"ssh host\"}", after: false, "session-b"), store));
        Assert.Equal("deny", denied["permissionDecision"]!.GetValue<string>());
        Assert.Equal(string.Empty, RunHook("copilot", CopilotTool(
            "askkey/list_credentials", new JsonObject(), after: true, "session-b"), store));
        Assert.Equal(string.Empty, RunHook("copilot", CopilotTool(
            "bash", new JsonObject { ["command"] = "ssh host" }, after: false, "session-b"), store));
    }

    [Fact]
    public void CopilotRejectsForeignEnvelopesWithoutCreatingState()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("credential-discovery");
        var store = new DiscoveryTurnStore(directory, () => 1000d);
        var foreign = CopilotTool("bash", new JsonObject { ["command"] = "ssh host" }, false, "s");
        foreign["hookEventName"] = "PreToolUse";
        Assert.Equal(string.Empty, RunHook("copilot", foreign, store));
        var boolTimestamp = CopilotPrompt("s");
        boolTimestamp["timestamp"] = true;
        Assert.Equal(string.Empty, RunHook("copilot", boolTimestamp, store));
        Assert.False(File.Exists(Path.Combine(directory, "state.json")));
    }

    [Fact]
    public void AntigravityOnlyRemindsOnNativeSessionStartAndAlwaysWritesAnObject()
    {
        var reminder = Single(RunHookRaw("antigravity", "{\"hookEventName\":\"SessionStart\",\"conversationId\":\"c1\"}"));
        var step = reminder["injectSteps"]![0]!["systemMessage"]!["systemMessage"]!.GetValue<string>();
        Assert.Contains("list_credentials", step, StringComparison.Ordinal);
        Assert.Equal("{}\n", RunHookRaw("antigravity", "{\"hookEventName\":\"PreToolUse\",\"conversationId\":\"c1\"}"));
        Assert.Equal("{}\n", RunHookRaw("antigravity", "{bad json"));
    }

    [Fact]
    public void OversizedDocumentHookInputIsDrainedToEofBeforeReturningNeutral()
    {
        var size = 2 * 1024 * 1024;
        using var input = new RepeatingStream(size, (byte)' ');
        using var output = new MemoryStream();
        CommandDiscoveryHook.Run("claude", input, output);
        Assert.Equal(size, input.Position);
        Assert.Equal(string.Empty, Encoding.UTF8.GetString(output.ToArray()));
    }

    private static string RunHook(string client, JsonObject input, DiscoveryTurnStore store)
        => RunHookRaw(client, input.ToJsonString(), store);

    private static string RunHookRaw(string client, string input, DiscoveryTurnStore? store = null)
    {
        using var inputStream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var outputStream = new MemoryStream();
        CommandDiscoveryHook.Run(client, inputStream, outputStream, store);
        return Encoding.UTF8.GetString(outputStream.ToArray());
    }

    private static JsonObject CodexInput(
        string eventName,
        string tool,
        string call,
        string command,
        string session = "session",
        string turn = "turn")
        => new()
        {
            ["hook_event_name"] = eventName,
            ["session_id"] = session,
            ["turn_id"] = turn,
            ["tool_name"] = tool,
            ["tool_use_id"] = call,
            ["tool_input"] = tool == "Bash"
                ? new JsonObject { ["command"] = command }
                : new JsonObject(),
        };

    private static JsonObject CursorInput(string tool, string command)
        => new()
        {
            ["hook_event_name"] = "preToolUse",
            ["conversation_id"] = "conversation",
            ["generation_id"] = "generation",
            ["tool_name"] = tool,
            ["tool_use_id"] = "cursor-call",
            ["tool_input"] = new JsonObject { ["command"] = command },
        };

    private static JsonObject CopilotPrompt(string session) => new()
    {
        ["sessionId"] = session,
        ["timestamp"] = 1000,
        ["cwd"] = "C:\\work",
        ["prompt"] = "check the server",
    };

    private static JsonObject CopilotTool(
        string tool, JsonNode arguments, bool after, string session)
    {
        var input = new JsonObject
        {
            ["sessionId"] = session,
            ["timestamp"] = 1000,
            ["cwd"] = "C:\\work",
            ["toolName"] = tool,
            ["toolArgs"] = arguments,
        };
        if (after) input["toolResult"] = new JsonObject();
        return input;
    }

    private static JsonObject Single(string output)
        => JsonNode.Parse(output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Single())!.AsObject();

    private sealed class RepeatingStream(int length, byte value) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => _position = (int)value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var take = Math.Min(count, length - _position);
            Array.Fill(buffer, value, offset, take);
            _position += take;
            return take;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
