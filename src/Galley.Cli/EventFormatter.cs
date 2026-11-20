using System.Globalization;
using System.Text.Json;
using Galley.Core.Events;

namespace Galley.Cli;

/// <summary>Turns run events into short, readable terminal lines.</summary>
public static class EventFormatter
{
    public static string Format(RunEvent e) => e switch
    {
        RunStarted s => $"run {s.RunId}\n  ticket {s.TicketId}: {s.TicketTitle}\n  agent  {s.Agent}{(s.Model is null ? "" : $" ({s.Model})")} in {s.WorkingDirectory}",
        AgentSessionStarted s => $"  session {s.SessionId} | Claude Code {s.AgentVersion} | {s.Model}",
        ToolCall c => $"  > {c.ToolName} {DescribeInput(c.InputJson)}",
        ToolResult { IsError: true } r => $"    ! {FirstLine(r.Output)}",
        ToolResult => "",
        AgentMessage m => Indent(m.Text),
        UsageReported u => $"  {Seconds(u.DurationMs)} | {u.Turns} turns | tokens in {Compact(u.InputTokens)} out {Compact(u.OutputTokens)} cache {Compact(u.CacheReadTokens + u.CacheWriteTokens)} | {Cost(u.CostUsd)}",
        RunFinished { Outcome: RunOutcome.Completed } => "done: completed",
        RunFinished { Outcome: RunOutcome.Stopped } => "done: stopped",
        RunFinished f => $"done: FAILED{(f.Error is null ? "" : $" ({f.Error})")}",
        _ => "",
    };

    /// <summary>The most telling part of a tool's input: a path, a command or a pattern.</summary>
    public static string DescribeInput(string inputJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(inputJson);
            foreach (var key in (string[])["file_path", "description", "command", "pattern", "path", "url"])
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(key, out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString()!;
                    return key == "file_path" ? Path.GetFileName(text) : FirstLine(text);
                }
            }
        }
        catch (JsonException)
        {
        }

        return "";
    }

    private static string Indent(string text) =>
        string.Join("\n", text.Split('\n').Select(line => "  | " + line.TrimEnd('\r')));

    private static string FirstLine(string text)
    {
        var line = text.Split('\n')[0].TrimEnd('\r');
        return line.Length <= 120 ? line : line[..120] + " [...]";
    }

    private static string Seconds(long ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";

    private static string Compact(long n) => n switch
    {
        >= 1_000_000 => (n / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (n / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k",
        _ => n.ToString(CultureInfo.InvariantCulture),
    };

    private static string Cost(decimal? usd) =>
        usd is { } value ? "$" + value.ToString("0.0000", CultureInfo.InvariantCulture) : "cost unknown";
}
