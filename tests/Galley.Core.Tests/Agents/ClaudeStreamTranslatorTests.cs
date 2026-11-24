using Galley.Agents.ClaudeCode;
using Galley.Core.Events;

namespace Galley.Core.Tests.Agents;

public sealed class ClaudeStreamTranslatorTests
{
    private static readonly string FixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-simple-edit.ndjson");

    private static List<RunEvent> TranslateFixture()
    {
        var translator = new ClaudeStreamTranslator("r1");
        return File.ReadLines(FixturePath).SelectMany(translator.Translate).ToList();
    }

    [Fact]
    public void Recorded_session_becomes_the_expected_sequence_of_events()
    {
        var events = TranslateFixture();

        Assert.Collection(events,
            e => Assert.IsType<AgentSessionStarted>(e),
            e => Assert.IsType<LimitsReported>(e),
            e => Assert.Equal("Read", Assert.IsType<ToolCall>(e).ToolName),
            e => Assert.IsType<ToolResult>(e),
            e => Assert.Equal("Edit", Assert.IsType<ToolCall>(e).ToolName),
            e => Assert.IsType<ToolResult>(e),
            e => Assert.Equal("Bash", Assert.IsType<ToolCall>(e).ToolName),
            e => Assert.IsType<ToolResult>(e),
            e => Assert.IsType<AgentMessage>(e),
            e => Assert.IsType<UsageReported>(e),
            e => Assert.Equal(RunOutcome.Completed, Assert.IsType<RunFinished>(e).Outcome));
        Assert.All(events, e => Assert.Equal("r1", e.RunId));
    }

    [Fact]
    public void Session_details_come_from_the_init_message()
    {
        var session = TranslateFixture().OfType<AgentSessionStarted>().Single();

        Assert.Equal("9e647c89-3a9e-4898-a381-15fd059e5d0e", session.SessionId);
        Assert.Equal("2.1.326", session.AgentVersion);
        Assert.Equal("claude-haiku-5-5", session.Model);
    }

    [Fact]
    public void Every_tool_result_answers_a_preceding_tool_call()
    {
        var events = TranslateFixture();
        var calls = events.OfType<ToolCall>().Select(c => c.ToolCallId).ToList();
        var results = events.OfType<ToolResult>().Select(r => r.ToolCallId).ToList();

        Assert.Equal(calls, results);
        Assert.Contains("calc.py", events.OfType<ToolCall>().First().InputJson);
        Assert.Contains("def add", events.OfType<ToolResult>().First().Output);
    }

    [Fact]
    public void Usage_sums_model_usage_and_takes_cost_from_the_result()
    {
        var usage = TranslateFixture().OfType<UsageReported>().Single();

        Assert.Equal(1211, usage.InputTokens);
        Assert.Equal(711, usage.OutputTokens);
        Assert.Equal(87251, usage.CacheReadTokens);
        Assert.Equal(45764, usage.CacheWriteTokens);
        Assert.Equal(0.0105m, Math.Round(usage.CostUsd!.Value, 4));
        Assert.Equal(4, usage.Turns);
        Assert.Equal(8201, usage.DurationMs);
    }

    [Fact]
    public void Rate_limit_event_becomes_usage_windows()
    {
        var limits = TranslateFixture().OfType<LimitsReported>().Single();

        Assert.Equal("claude-code", limits.Agent);
        Assert.Collection(limits.Windows,
            w =>
            {
                Assert.Equal("five_hour", w.Name);
                Assert.Equal(0.16, w.Utilization);
                Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1795186800), w.ResetsAt);
                Assert.Equal("allowed", w.Status);
            },
            w => Assert.Equal(("seven_day", 0.32), (w.Name, w.Utilization)));
    }

    [Fact]
    public void Final_text_becomes_the_run_summary()
    {
        var finished = TranslateFixture().OfType<RunFinished>().Single();

        Assert.Contains("sub(a, b)", finished.Summary);
        Assert.Null(finished.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":{}}""")]
    [InlineData("""{"type":"something_new_in_a_future_version"}""")]
    [InlineData("""{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"hmm"}]}}""")]
    public void Lines_without_meaning_for_the_log_produce_no_events(string line)
    {
        Assert.Empty(new ClaudeStreamTranslator("r1").Translate(line));
    }

    [Fact]
    public void Error_result_finishes_the_run_as_failed()
    {
        var translator = new ClaudeStreamTranslator("r1");

        var events = translator.Translate("""{"type":"result","subtype":"error_max_budget_usd","is_error":true,"num_turns":2}""").ToList();

        var finished = Assert.IsType<RunFinished>(events.Last());
        Assert.Equal(RunOutcome.Failed, finished.Outcome);
        Assert.Equal("error_max_budget_usd", finished.Error);
        Assert.Equal(PauseReasons.Budget, finished.Paused); // a limit was reached; Galley decides what that means
        Assert.True(translator.SawResult);
    }

    [Fact]
    public void Long_tool_output_is_truncated_and_array_content_is_joined()
    {
        var longText = new string('x', ClaudeStreamTranslator.MaxToolOutputLength + 100);
        var line = $$$"""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","is_error":true,"content":[{"type":"text","text":"{{{longText}}}"}]}]}}""";

        var result = Assert.IsType<ToolResult>(Assert.Single(new ClaudeStreamTranslator("r1").Translate(line)));

        Assert.True(result.IsError);
        Assert.EndsWith("[truncated]", result.Output);
        Assert.True(result.Output.Length < longText.Length);
    }
}
