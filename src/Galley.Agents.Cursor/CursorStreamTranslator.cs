using System.Text.Json;
using Galley.Core.Events;

namespace Galley.Agents.Cursor;

/// <summary>
/// Translates Cursor CLI stream-json lines (<c>agent -p --output-format stream-json</c>) into run
/// events. Pure: no I/O, so it can be tested on recorded streams. Unknown or malformed lines produce
/// no events; the native log keeps them. Cursor reports tokens but no cost and no plan limits.
/// </summary>
public sealed class CursorStreamTranslator(string runId)
{
    /// <summary>Tool output longer than this is cut in the event log (the native log has it all).</summary>
    public const int MaxToolOutputLength = 4000;

    private int _turns;

    public bool SawResult { get; private set; }

    /// <summary>The kind of the tool call translated last, as Cursor names it (<c>readToolCall</c>, <c>mcpToolCall</c>, …).</summary>
    public string? LastToolKind { get; private set; }

    public IEnumerable<RunEvent> Translate(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            return GetString(root, "type") switch
            {
                "system" when GetString(root, "subtype") == "init" => [SessionStarted(root)],
                "assistant" => Assistant(root),
                "tool_call" when GetString(root, "subtype") == "started" => Tool(root, completed: false),
                "tool_call" when GetString(root, "subtype") == "completed" => Tool(root, completed: true),
                "result" => Result(root),
                _ => [],
            };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException)
        {
            return []; // a line in a shape this was not written for is skipped, like one that is not JSON
        }
    }

    private AgentSessionStarted SessionStarted(JsonElement root) => new()
    {
        RunId = runId,
        SessionId = GetString(root, "session_id") ?? "",
        Model = GetString(root, "model"),
    };

    private RunEvent[] Assistant(JsonElement root)
    {
        _turns++;
        var text = string.Concat(ContentBlocks(root)
            .Where(b => GetString(b, "type") == "text")
            .Select(b => GetString(b, "text") ?? "")).Trim();
        return text.Length == 0 ? [] : [new AgentMessage { RunId = runId, Text = text }];
    }

    /// <summary>
    /// A tool call carries its kind as the single key of <c>tool_call</c>, e.g. <c>readToolCall</c>,
    /// with <c>args</c> and, once completed, <c>result</c> (<c>success</c>, <c>rejected</c> or <c>error</c>).
    /// </summary>
    private RunEvent[] Tool(JsonElement root, bool completed)
    {
        if (!root.TryGetProperty("tool_call", out var toolCall) || toolCall.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var kind = toolCall.EnumerateObject().FirstOrDefault(p => p.Value.ValueKind == JsonValueKind.Object
            && (p.Name.EndsWith("ToolCall", StringComparison.Ordinal) || p.Name == "function"));
        if (kind.Value.ValueKind != JsonValueKind.Object)
        {
            // A kind of call this code has not seen: still a tool call, so it is recorded and watched like any other.
            kind = toolCall.EnumerateObject().FirstOrDefault(p => p.Value.ValueKind == JsonValueKind.Object);
        }

        if (kind.Value.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        LastToolKind = kind.Name;

        var id = GetString(root, "call_id") ?? "";
        var body = kind.Value;
        if (!completed)
        {
            return
            [
                new ToolCall
                {
                    RunId = runId,
                    ToolCallId = id,
                    ToolName = ToolName(kind.Name, body),
                    InputJson = body.TryGetProperty("args", out var args) ? args.GetRawText() : body.TryGetProperty("arguments", out var a) ? a.GetRawText() : "{}",
                },
            ];
        }

        if (!body.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
        {
            return [new ToolResult { RunId = runId, ToolCallId = id, Output = "" }];
        }

        var (isError, output) = result switch
        {
            _ when result.TryGetProperty("success", out var success) => (false, SuccessText(success)),
            _ when result.TryGetProperty("rejected", out var rejected) => (true, Rejected(rejected)),
            _ when result.TryGetProperty("error", out var error) => (true, ErrorText(error)),
            _ => (false, result.GetRawText()),
        };
        return [new ToolResult { RunId = runId, ToolCallId = id, IsError = isError, Output = Truncate(output) }];
    }

    private RunEvent[] Result(JsonElement root)
    {
        SawResult = true;
        root.TryGetProperty("usage", out var usage);
        var failed = root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True;
        var subtype = GetString(root, "subtype");
        return
        [
            new UsageReported
            {
                RunId = runId,
                InputTokens = GetLong(usage, "inputTokens"),
                OutputTokens = GetLong(usage, "outputTokens"),
                CacheReadTokens = GetLong(usage, "cacheReadTokens"),
                CacheWriteTokens = GetLong(usage, "cacheWriteTokens"),
                CostUsd = null, // Cursor bills the plan; it reports no cost
                Turns = _turns,
                DurationMs = GetLong(root, "duration_ms"),
            },
            new RunFinished
            {
                RunId = runId,
                Outcome = failed || subtype != "success" ? RunOutcome.Failed : RunOutcome.Completed,
                Summary = GetString(root, "result"),
                Error = failed || subtype != "success" ? subtype ?? "error" : null,
            },
        ];
    }

    /// <summary>"readToolCall" → "Read", "shellToolCall" → "Shell"; MCP and custom tools keep their own name.</summary>
    private static string ToolName(string key, JsonElement body)
    {
        if (key == "function" || key == "mcpToolCall")
        {
            return GetString(body, "name") ?? GetString(body, "toolName") ?? key;
        }

        var name = key.EndsWith("ToolCall", StringComparison.Ordinal) ? key[..^"ToolCall".Length] : key;
        return name.Length == 0 ? key : char.ToUpperInvariant(name[0]) + name[1..];
    }

    private static string SuccessText(JsonElement success)
    {
        if (success.ValueKind != JsonValueKind.Object)
        {
            return success.ToString();
        }

        foreach (var key in (string[])["content", "stdout", "output", "message"])
        {
            if (GetString(success, key) is { } text)
            {
                var stderr = GetString(success, "stderr");
                return string.IsNullOrWhiteSpace(stderr) ? text : text + "\n" + stderr;
            }
        }

        return success.GetRawText();
    }

    private static string Rejected(JsonElement rejected)
    {
        var what = GetString(rejected, "command") ?? GetString(rejected, "path") ?? "";
        var reason = GetString(rejected, "reason");
        return $"Not allowed: {what}{(string.IsNullOrWhiteSpace(reason) ? "" : $" ({reason})")}".TrimEnd();
    }

    private static string ErrorText(JsonElement error) =>
        error.ValueKind == JsonValueKind.Object ? GetString(error, "error") ?? GetString(error, "message") ?? error.GetRawText() : error.ToString();

    private static IEnumerable<JsonElement> ContentBlocks(JsonElement root)
    {
        if (root.TryGetProperty("message", out var message)
            && message.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                yield return block;
            }
        }
    }

    private static string Truncate(string text) =>
        text.Length <= MaxToolOutputLength ? text : text[..MaxToolOutputLength] + "\n[...]";

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long GetLong(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetInt64(out var n) ? n : 0;
}
