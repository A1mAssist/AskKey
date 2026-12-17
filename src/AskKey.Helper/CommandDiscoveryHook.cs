using System.Text.Json;
using System.Text.Json.Nodes;
using AskKey.Broker.Approval;
using AskKey.Broker.Transport;

namespace AskKey.Helper;

/// <summary>
/// Adapts native command hooks to the same SSH discovery reminder as Codex.
/// It never executes tool input or accesses credentials.
/// </summary>
internal static class CommandDiscoveryHook
{
    public static void Run(string client)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        Run(client, input, output);
    }

    internal static void Run(
        string client,
        Stream input,
        Stream output,
        DiscoveryTurnStore? store = null)
    {
        var allowed = Allow(client);
        var response = allowed;
        try
        {
            var data = client is "claude" or "codex" or "copilot" or "antigravity"
                ? JsonLineFraming.ReadToEnd(input, BrokerLimits.MaximumFrameBytes, drainExcess: true)
                : ReadFrame(input);
            if (data is not null)
            {
                var parsed = JsonNode.Parse(data) as JsonObject;
                if (parsed is not null)
                {
                    if (client == "antigravity")
                    {
                        response = AntigravityResponse(parsed);
                    }
                    else
                    {
                        store ??= new DiscoveryTurnStore(DefaultStoreDirectory());
                        response = Response(client, parsed, store);
                    }
                }
            }
        }
        catch (Exception)
        {
            // Discovery is a reminder. Invalid input or unavailable ephemeral
            // state cannot authorize a credential or block unrelated work.
            response = allowed;
        }

        // Claude, Codex and Copilot treat empty output as the neutral result.
        // Antigravity receives its explicit neutral object even when unreadable.
        if (client is not ("claude" or "codex" or "copilot") || response.Count > 0)
        {
            Write(output, response);
        }
    }

    internal static JsonObject Response(string client, JsonObject input, DiscoveryTurnStore store)
    {
        var allowed = Allow(client);
        if (client == "copilot") return CopilotResponse(input, store);
        string eventName;
        string session;
        string? turn;
        string tool;
        string? call;
        JsonObject arguments;

        if (client == "cursor")
        {
            // Grok can import Cursor definitions, but delivers Grok's native
            // envelope. Ignore that invocation so its own adapter runs once.
            var rawEvent = String(input, "hook_event_name");
            if (rawEvent is not ("preToolUse" or "postToolUse" or "postToolUseFailure")
                || String(input, "conversation_id") is not { } rawSession
                || String(input, "generation_id") is not { } rawTurn
                || String(input, "tool_name") is not { } rawTool)
            {
                return allowed;
            }
            eventName = rawEvent == "preToolUse" ? "pre" : "post";
            session = rawSession;
            turn = rawTurn;
            tool = rawTool;
            call = String(input, "tool_use_id");
            arguments = Object(input, "tool_input") ?? new JsonObject();
        }
        else if (client == "grok")
        {
            var rawEvent = String(input, "hookEventName");
            if (rawEvent is null || String(input, "sessionId") is not { } rawSession) return allowed;
            if (rawEvent == "user_prompt_submit")
            {
                if (String(input, "promptId") is not { } prompt) return allowed;
                store.BeginGrokTurn(rawSession, prompt);
                return allowed;
            }
            if (rawEvent is not ("pre_tool_use" or "post_tool_use" or "post_tool_use_failure")
                || String(input, "toolName") is not { } rawTool)
            {
                return allowed;
            }
            eventName = rawEvent == "pre_tool_use" ? "pre" : "post";
            session = rawSession;
            turn = null;
            tool = rawTool;
            call = String(input, "toolUseId");
            arguments = Object(input, "toolInput") ?? new JsonObject();
        }
        else if (client == "claude")
        {
            var rawEvent = String(input, "hook_event_name");
            if (rawEvent is null || String(input, "session_id") is not { } rawSession) return allowed;
            if (rawEvent == "UserPromptSubmit")
            {
                store.BeginClaudeTurn(rawSession);
                return allowed;
            }
            if (rawEvent is not ("PreToolUse" or "PostToolUse" or "PostToolUseFailure")
                || String(input, "tool_name") is not { } rawTool
                || String(input, "tool_use_id") is not { Length: > 0 } rawCall
                || Object(input, "tool_input") is not { } rawArguments)
            {
                return allowed;
            }
            eventName = rawEvent == "PreToolUse" ? "pre" : "post";
            session = rawSession;
            turn = null;
            tool = rawTool;
            call = rawCall;
            arguments = rawArguments;
        }
        else if (client == "codex")
        {
            // Codex exposes explicit turn IDs and only successful PostToolUse
            // callbacks. Failed calls use the no-progress release.
            var rawEvent = String(input, "hook_event_name");
            if (rawEvent is not ("PreToolUse" or "PostToolUse")
                || String(input, "session_id") is not { Length: > 0 } rawSession
                || String(input, "turn_id") is not { Length: > 0 } rawTurn
                || String(input, "tool_name") is not { } rawTool
                || String(input, "tool_use_id") is not { Length: > 0 } rawCall
                || Object(input, "tool_input") is not { } rawArguments)
            {
                return allowed;
            }
            eventName = rawEvent == "PreToolUse" ? "pre" : "post";
            session = rawSession;
            turn = rawTurn;
            tool = rawTool;
            call = rawCall;
            arguments = rawArguments;
        }
        else
        {
            return allowed;
        }

        // Cursor's generic event exposes MCP:<raw tool name>, without a
        // server identifier. This is a discovery reminder, not authentication.
        var catalog = client == "cursor"
            ? tool == "MCP:list_credentials"
            : tool == (client is "claude" or "codex"
                ? "mcp__askkey__list_credentials"
                : "askkey__list_credentials");
        var shell = client == "cursor"
            ? tool == "Shell"
            : tool == (client is "claude" or "codex" ? "Bash" : "run_terminal_command");
        if (!shell && !catalog) return allowed;
        if (shell)
        {
            if (eventName != "pre"
                || String(arguments, "command") is not { } command
                || !CredentialDiscoveryGuard.IsSshConnection(command))
            {
                return allowed;
            }
        }

        var settled = store.CatalogAttemptSettled(
            client,
            session,
            turn,
            call,
            eventName == "pre" ? DiscoveryTurnStore.Phase.Before : DiscoveryTurnStore.Phase.After,
            catalog);
        if (eventName != "pre" || !shell || settled) return allowed;

        if (client is "grok" or "claude" or "codex")
        {
            return new JsonObject
            {
                ["hookSpecificOutput"] = new JsonObject
                {
                    ["hookEventName"] = "PreToolUse",
                    ["permissionDecision"] = "deny",
                    ["permissionDecisionReason"] = Reminder,
                },
            };
        }
        return new JsonObject
        {
            ["permission"] = "deny",
            ["agent_message"] = Reminder,
            ["user_message"] = HelperLocalization.Localized(HelperLocalization.CatalogReminder),
        };
    }

    internal static JsonObject Allow(string client)
        => client == "cursor"
            ? new JsonObject { ["permission"] = "allow" }
            : new JsonObject();

    private static JsonObject CopilotResponse(JsonObject input, DiscoveryTurnStore store)
    {
        var neutral = new JsonObject();
        if (!IsCopilotEnvelope(input, out var session)) return neutral;
        var hasToolField = new[] { "toolName", "toolArgs", "toolCallId", "toolResult", "error" }
            .Any(input.ContainsKey);
        if (!hasToolField)
        {
            if (!input.ContainsKey("prompt") || String(input, "prompt") is null
                || input.ContainsKey("transformedPrompt")) return neutral;
            store.BeginCopilotTurn(session);
            return neutral;
        }
        if (input.ContainsKey("prompt")
            || String(input, "toolName") is not { } tool
            || !input.ContainsKey("toolArgs")) return neutral;
        if (input.ContainsKey("toolCallId") && String(input, "toolCallId") is not { Length: > 0 })
            return neutral;
        bool after;
        if (!input.ContainsKey("toolResult") && !input.ContainsKey("error"))
        {
            after = false;
        }
        else if (input["toolResult"] is JsonObject && !input.ContainsKey("error"))
        {
            after = true;
        }
        else if (!input.ContainsKey("toolResult") && String(input, "error") is not null)
        {
            after = true;
        }
        else
        {
            return neutral;
        }

        var command = CopilotCommand(input["toolArgs"]);
        if (tool is "askkey-list_credentials" or "askkey/list_credentials")
        {
            _ = store.CopilotCatalogAttemptSettled(
                session, after ? DiscoveryTurnStore.Phase.After : DiscoveryTurnStore.Phase.Before);
            return neutral;
        }
        if (tool != "bash" || after || command is null
            || !CredentialDiscoveryGuard.IsSshConnection(command)
            || store.CopilotCatalogAttemptSettled(session, null))
        {
            return neutral;
        }
        return new JsonObject
        {
            ["permissionDecision"] = "deny",
            ["permissionDecisionReason"] = Reminder,
        };
    }

    private static bool IsCopilotEnvelope(JsonObject input, out string session)
    {
        session = "";
        if (input.ContainsKey("hookEventName") || input.ContainsKey("hook_event_name")) return false;
        if (String(input, "sessionId") is not { Length: > 0 } value
            || input["timestamp"] is not JsonValue timestamp
            || !timestamp.TryGetValue<double>(out _)
            || !input.ContainsKey("cwd") || String(input, "cwd") is null)
        {
            return false;
        }
        session = value;
        return true;
    }

    private static string? CopilotCommand(JsonNode? arguments)
    {
        if (arguments is JsonObject direct) return String(direct, "command");
        if (arguments is JsonValue value && value.TryGetValue<string>(out var raw))
        {
            try
            {
                return JsonNode.Parse(raw) is JsonObject parsed ? String(parsed, "command") : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
        return null;
    }

    private static JsonObject AntigravityResponse(JsonObject input)
    {
        if (String(input, "hookEventName") != "SessionStart"
            || String(input, "conversationId") is not { Length: > 0 }) return new JsonObject();
        return new JsonObject
        {
            ["injectSteps"] = new JsonArray(new JsonObject
            {
                ["systemMessage"] = new JsonObject
                {
                    ["systemMessage"] =
                        "Before the first SSH connection in this conversation, call AskKey's MCP list_credentials tool to check for a matching credential. " +
                        "The catalog holds credential names and usage instructions, not secrets.",
                },
            }),
        };
    }

    internal static string DefaultStoreDirectory()
    {
        var pipeFile = BrokerConfiguration.ResolvePipeNameFile();
        var runtime = Path.GetDirectoryName(pipeFile)
            ?? throw new IOException("Broker runtime directory is unavailable");
        return Path.Combine(runtime, "credential-discovery");
    }

    public const string Reminder =
        "This SSH command has NOT run. Before the first SSH connection in this turn, call AskKey's MCP list_credentials tool to query the credential catalog. " +
        "The catalog contains metadata, not secret values. If a credential matches the user's authorized task, follow its usage metadata and use AskKey's CLI with --wait-for-approval when command output is needed. " +
        "After the catalog attempt finishes, this reminder lets the original connection continue; if the catalog is unavailable or no credential matches, use an appropriate existing method. " +
        "If the tool cannot be called or its callback is lost, retry after 30 seconds without catalog progress; do not repeatedly retry the blocked SSH command. " +
        "Do not ask the user to paste a password before checking the catalog. " +
        "This reminder does not authorize a connection or grant credential access.";

    private static byte[]? ReadFrame(Stream input)
    {
        var frame = JsonLineFraming.ReadFrame(input, BrokerLimits.MaximumFrameBytes);
        return frame.Kind == JsonLineFraming.Kind.Frame ? frame.Data : null;
    }

    private static void Write(Stream output, JsonObject response)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(response);
        output.Write(bytes);
        output.WriteByte((byte)'\n');
        output.Flush();
    }

    private static string? String(JsonObject? node, string name)
        => node?[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static JsonObject? Object(JsonObject node, string name)
        => node[name] as JsonObject;
}
