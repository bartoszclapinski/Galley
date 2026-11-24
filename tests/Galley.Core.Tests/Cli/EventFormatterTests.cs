using Galley.Cli;
using Galley.Core.Events;

namespace Galley.Core.Tests.Cli;

public sealed class EventFormatterTests
{
    [Theory]
    [InlineData("""{"file_path":"C:\\sandbox\\src\\calc.py"}""", "calc.py")]
    [InlineData("""{"command":"dotnet test\nsecond line"}""", "dotnet test")]
    [InlineData("""{"command":"cd x && python t.py","description":"Run the tests"}""", "Run the tests")]
    [InlineData("""{"pattern":"TODO"}""", "TODO")]
    [InlineData("""{"other":1}""", "")]
    [InlineData("not json", "")]
    public void Tool_input_is_described_by_its_most_telling_field(string inputJson, string expected)
    {
        Assert.Equal(expected, ToolInput.Describe(inputJson));
    }

    [Fact]
    public void Usage_line_shows_time_turns_tokens_and_cost()
    {
        var line = EventFormatter.Format(new UsageReported
        {
            RunId = "r1", DurationMs = 8201, Turns = 4, InputTokens = 1211, OutputTokens = 711,
            CacheReadTokens = 87251, CacheWriteTokens = 45764, CostUsd = 0.01050191m,
        });

        Assert.Equal("  8.2 s | 4 turns | tokens in 1.2k out 711 cache 133.0k | $0.0105", line);
    }

    [Fact]
    public void Successful_tool_results_are_silent_and_errors_are_shown()
    {
        Assert.Equal("", EventFormatter.Format(new ToolResult { RunId = "r1", ToolCallId = "t", Output = "fine" }));
        Assert.Equal("    ! boom", EventFormatter.Format(new ToolResult { RunId = "r1", ToolCallId = "t", IsError = true, Output = "boom\ndetails" }));
    }

    [Fact]
    public void Failed_run_shows_the_reason()
    {
        Assert.Equal("done: paused (Paused at the time limit (20 min); the work so far is committed.)",
            EventFormatter.Format(new RunFinished { RunId = "r1", Outcome = RunOutcome.Stopped, Paused = PauseReasons.TimeLimit, Error = "Paused at the time limit (20 min); the work so far is committed." }));
        Assert.Equal("done: FAILED (error_max_budget_usd)",
            EventFormatter.Format(new RunFinished { RunId = "r1", Outcome = RunOutcome.Failed, Error = "error_max_budget_usd" }));
    }
}
