using System.Text.Json;
using Galley.Core.Events;

namespace Galley.Agents.ClaudeCode;

/// <summary>
/// Translates Claude Code stream-json lines into run events. Pure: no I/O, so it can be
/// tested on recorded streams. Unknown or malformed lines produce no events; the native
/// log keeps them.
/// </summary>
public sealed class ClaudeStreamTranslator(string runId)
{
    /// <summary>Tool output longer than this is cut in the event log (the native log has it all).</summary>
    public const int MaxToolOutputLength = 4000;

    public bool SawResult { get; private set; }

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
                "assistant" => AssistantContent(root).ToList(),
                "user" => ToolResults(root).ToList(),
                "result" => Result(root),
                "rate_limit_event" => Limits(root),
                _ => [],
            };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException)
        {
            return []; // a line in a shape this was not written for (a value of another kind) is skipped, like one that is not JSON
        }
    }

    private AgentSessionStarted SessionStarted(JsonElement root) => new()
    {
        RunId = runId,
        SessionId = GetString(root, "session_id") ?? "",
        AgentVersion = GetString(root, "claude_code_version"),
        Model = GetString(root, "model"),
    };

    private IEnumerable<RunEvent> AssistantContent(JsonElement root)
    {
        foreach (var block in ContentBlocks(root))
        {
            switch (GetString(block, "type"))
            {
                case "text" when GetString(block, "text") is { Length: > 0 } text:
                    yield return new AgentMessage { RunId = runId, Text = text };
                    break;
                case "tool_use":
                    yield return new ToolCall
                    {
                        RunId = runId,
                        ToolCallId = GetString(block, "id") ?? "",
                        ToolName = GetString(block, "name") ?? "",
                        InputJson = block.TryGetProperty("input", out var input) ? input.GetRawText() : "{}",
                    };
                    break;
            }
        }
    }

    private IEnumerable<RunEvent> ToolResults(JsonElement root)
    {
        foreach (var block in ContentBlocks(root))
        {
            if (GetString(block, "type") != "tool_result")
            {
                continue;
            }

            yield return new ToolResult
            {
                RunId = runId,
                ToolCallId = GetString(block, "tool_use_id") ?? "",
                IsError = block.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True,
                Output = Truncate(ToolOutputText(block)),
            };
        }
    }

    private RunEvent[] Limits(JsonElement root)
    {
        if (!root.TryGetProperty("rate_limit_info", out var info)
            || !info.TryGetProperty("unifiedWindows", out var windows)
            || windows.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var list = windows.EnumerateObject()
            .Where(w => w.Value.ValueKind == JsonValueKind.Object)
            .Select(w => new LimitWindow
            {
                Name = w.Name,
                Utilization = w.Value.TryGetProperty("utilization", out var u) && u.TryGetDouble(out var d) ? d : 0,
                ResetsAt = GetLong(w.Value, "resetsAt") is > 0 and var at ? DateTimeOffset.FromUnixTimeSeconds(at) : null,
                Status = GetString(w.Value, "status"),
            })
            .ToList();

        return list.Count == 0 ? [] : [new LimitsReported { RunId = runId, Agent = "claude-code", Windows = list }];
    }

    private RunEvent[] Result(JsonElement root)
    {
        SawResult = true;

        long input = 0, output = 0, cacheRead = 0, cacheWrite = 0;
        if (root.TryGetProperty("modelUsage", out var modelUsage) && modelUsage.ValueKind == JsonValueKind.Object)
        {
            foreach (var model in modelUsage.EnumerateObject())
            {
                input += GetLong(model.Value, "inputTokens");
                output += GetLong(model.Value, "outputTokens");
                cacheRead += GetLong(model.Value, "cacheReadInputTokens");
                cacheWrite += GetLong(model.Value, "cacheCreationInputTokens");
            }
        }

        var usage = new UsageReported
        {
            RunId = runId,
            InputTokens = input,
            OutputTokens = output,
            CacheReadTokens = cacheRead,
            CacheWriteTokens = cacheWrite,
            CostUsd = root.TryGetProperty("total_cost_usd", out var cost) && cost.TryGetDecimal(out var c) ? c : null,
            Turns = (int)GetLong(root, "num_turns"),
            DurationMs = GetLong(root, "duration_ms"),
        };

        var failed = root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True;
        var subtype = GetString(root, "subtype");
        var finished = new RunFinished
        {
            RunId = runId,
            Outcome = failed || subtype != "success" ? RunOutcome.Failed : RunOutcome.Completed,
            Summary = GetString(root, "result"),
            Error = failed || subtype != "success" ? subtype ?? "error" : null,
            Paused = subtype == "error_max_budget_usd" ? PauseReasons.Budget : null,
        };

        return [usage, finished];
    }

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

    private static string ToolOutputText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var content))
        {
            return "";
        }

        return content.ValueKind switch
        {
            JsonValueKind.String => content.GetString() ?? "",
            JsonValueKind.Array => string.Join("\n", content.EnumerateArray()
                .Select(part => GetString(part, "text"))
                .Where(text => text is not null)),
            _ => content.GetRawText(),
        };
    }

    private static string Truncate(string text) =>
        text.Length <= MaxToolOutputLength ? text : text[..MaxToolOutputLength] + "\n[truncated]";

    private static string? GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long GetLong(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt64(out var number) ? number : 0;
}
