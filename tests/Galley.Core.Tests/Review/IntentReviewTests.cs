using Galley.Core.Events;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Review;

public sealed class IntentReviewTests
{
    private static readonly IReadOnlyList<string> Intent = ["mul(a, b) returns a * b", "div by zero raises ValueError"];

    [Fact]
    public void A_security_sensitive_ticket_gets_the_security_checklist_and_no_other_does()
    {
        var ticket = new Galley.Core.Tickets.Ticket { Id = "T-1", Title = "t", Body = "b", Intent = Intent };

        var marked = IntentReview.BuildPrompt(ticket with { Security = true }, "+everything", null);
        Assert.Contains("marked security-sensitive", marked);
        Assert.Contains("a finding that starts with \"security:\"", marked);
        Assert.Contains("a check that fails open", marked);

        Assert.DoesNotContain("security-sensitive", IntentReview.BuildPrompt(ticket, "+everything", null));
    }

    [Fact]
    public void A_later_round_is_reviewed_against_what_was_said_before()
    {
        var ticket = new Galley.Core.Tickets.Ticket { Id = "T-1", Title = "t", Body = "b", Intent = Intent };
        ReviewFinished Said(string[] findings, string[] notes, IntentStatus second = IntentStatus.Met) => new()
        {
            RunId = "r", Agent = "claude-code", Findings = findings, Notes = notes,
            Intent = [new IntentVerdict { Line = Intent[0], Status = IntentStatus.Met }, new IntentVerdict { Line = Intent[1], Status = second, Reason = "returns None" }],
        };
        var earlier = new EarlierRounds(3,
            [Said(["an old finding, fixed in round 2"], ["rename tmp"]), Said(["Refund ignores the tenant"], ["a space is missing", "rename tmp"], IntentStatus.Partly)],
            OwnerNote: "Keep the old API", PreviousCommit: "abc") { DiffSince = "+round three" };

        var prompt = IntentReview.BuildPrompt(ticket, "+everything", null, earlier: earlier);

        Assert.Contains("This is round 3 of the ticket.", prompt);
        Assert.Contains("1. Intent \"div by zero raises ValueError\": partly. returns None", prompt);
        Assert.Contains("2. Refund ignores the tenant", prompt);
        Assert.DoesNotContain("an old finding", prompt); // only the last review's list is checked; older ones were fixed or carried over
        Assert.Contains("Keep the old API", prompt);
        Assert.Equal(1, prompt.Split("- rename tmp").Length - 1); // every earlier note once
        Assert.Contains("- a space is missing", prompt);
        Assert.Contains("\"Still open:\"", prompt);
        Assert.Contains("Do not repeat earlier notes.", prompt);
        Assert.True(prompt.IndexOf("+round three", StringComparison.Ordinal) < prompt.IndexOf("+everything", StringComparison.Ordinal));

        // What the owner dismissed is not on the list to check, and the reviewer is told to leave it alone.
        var dismissed = IntentReview.BuildPrompt(ticket, "+everything", null, earlier: earlier with { Dismissed = ["Refund ignores the tenant"] });
        Assert.DoesNotContain("2. Refund ignores the tenant", dismissed);
        Assert.Contains("decided are not problems", dismissed);
        Assert.Contains("- Refund ignores the tenant", dismissed);

        // A first round, and a round whose earlier reviews all failed, are reviewed as before.
        Assert.DoesNotContain("This is round", IntentReview.BuildPrompt(ticket, "+everything", null));
        Assert.DoesNotContain("Earlier rounds", IntentReview.BuildPrompt(ticket, "+everything", null,
            earlier: new EarlierRounds(2, [IntentReview.Failed("r", "claude-code", null, null, "no budget")])));
    }

    [Fact]
    public void The_projects_map_is_saved_read_back_and_given_to_the_agent_and_the_reviewer()
    {
        var project = Directory.CreateTempSubdirectory("galley-map").FullName;
        try
        {
            Assert.Null(ProjectMap.Read(project));
            Assert.False(ProjectMap.Exists(project));

            ProjectMap.WriteAsync(project, "# calc\r\n- src/calc.py: the functions\r\n").GetAwaiter().GetResult();

            Assert.True(ProjectMap.Exists(project));
            var map = ProjectMap.Read(project);
            Assert.Equal("# calc\n- src/calc.py: the functions", map);

            var ticket = new Ticket { Id = "T-1", Title = "t", Body = "b", Intent = Intent };
            var author = Galley.Core.Runs.RunCoordinator.BuildPrompt(ticket, map: map);
            Assert.Contains("A map of the project, written for agents (from .galley/map.md", author);
            Assert.Contains("- src/calc.py: the functions", author);
            Assert.Contains("- src/calc.py: the functions", IntentReview.BuildPrompt(ticket, "+diff", null, map: map));

            Assert.DoesNotContain("map of the project", Galley.Core.Runs.RunCoordinator.BuildPrompt(ticket)); // none: nothing is said
            Assert.Contains("was cut after", Galley.Core.Runs.RunCoordinator.BuildPrompt(ticket, map: new string('x', ProjectMap.MaxChars + 10)));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public void Notes_are_kept_apart_from_findings_and_a_review_without_them_still_reads()
    {
        var review = IntentReview.Parse("r1", "claude-code", "opus", Intent,
            """{"intent":[],"findings":["Refund ignores the tenant"],"notes":["A space is missing after = in main.js", "  "],"summary":"One real problem."}""", 0.1m);

        Assert.Equal(["Refund ignores the tenant"], review.Findings);
        Assert.Equal(["A space is missing after = in main.js"], review.Notes);

        // An answer without a list of findings is not a review that found nothing: it is not a review.
        var notOne = IntentReview.Parse("r1", "claude-code", "opus", Intent, """{"summary":"All good.","status":"ok"}""", null);
        Assert.NotNull(notOne.Error);

        var old = IntentReview.Parse("r1", "claude-code", "opus", Intent, """{"intent":[],"findings":["x"],"summary":"s"}""", null);
        Assert.Equal((1, 0), (old.Findings.Count, old.Notes.Count)); // an answer without notes: nothing is lost

        Assert.Contains("\"notes\"", IntentReview.Schema);
        var prompt = IntentReview.BuildPrompt(new Galley.Core.Tickets.Ticket { Id = "T-1", Title = "t", Body = "b", Intent = Intent }, "diff", null);
        Assert.Contains("- notes:", prompt);
        Assert.Contains("when in doubt it is a note", prompt);
        Assert.Contains("try to disprove it", prompt);
        Assert.Contains("including code the diff did not touch", prompt);
    }

    [Fact]
    public void Verdicts_are_matched_to_intent_lines_by_number()
    {
        var review = IntentReview.Parse("r1", "claude-code", "sonnet", Intent, """
            {"intent":[
              {"line":2,"status":"partly","reason":"Raises ZeroDivisionError."},
              {"line":1,"status":"met","reason":"calc.py:4"}],
             "findings":["  __pycache__ was committed. ", ""],
             "summary":"Mostly there."}
            """, 0.04m);

        Assert.Null(review.Error);
        Assert.Collection(review.Intent,
            v => Assert.Equal((Intent[0], IntentStatus.Met, "calc.py:4"), (v.Line, v.Status, v.Reason)),
            v => Assert.Equal((Intent[1], IntentStatus.Partly), (v.Line, v.Status)));
        Assert.Equal(["__pycache__ was committed."], review.Findings);
        Assert.Equal(("Mostly there.", 0.04m), (review.Summary, review.CostUsd));
    }

    [Fact]
    public void A_line_the_reviewer_skipped_counts_as_missed()
    {
        var review = IntentReview.Parse("r1", "claude-code", null, Intent,
            """{"intent":[{"line":1,"status":"met","reason":"ok"},{"line":7,"status":"met","reason":"no such line"}],"findings":[],"summary":""}""", null);

        Assert.Equal([IntentStatus.Met, IntentStatus.Missed], review.Intent.Select(v => v.Status));
    }

    [Fact]
    public void Json_wrapped_in_prose_or_a_code_fence_is_still_read()
    {
        var review = IntentReview.Parse("r1", "cursor", "claude-opus-5-5-high", Intent,
            "**English:** fine.\n\n```json\n{\"intent\":[{\"line\":1,\"status\":\"met\",\"reason\":\"ok\"}],\"findings\":[],\"summary\":\"s\"}\n```", null);

        Assert.Null(review.Error);
        Assert.Equal(IntentStatus.Met, review.Intent[0].Status);
    }

    [Fact]
    public void An_answer_that_is_not_json_is_an_error()
    {
        var review = IntentReview.Parse("r1", "claude-code", null, Intent, "Looks good to me!", 0.01m);

        Assert.NotNull(review.Error);
        Assert.Empty(review.Intent);
        Assert.Equal(0.01m, review.CostUsd);
    }

    [Fact]
    public void Protected_files_are_galleys_own_and_the_projects_and_the_reviewer_is_told_about_them()
    {
        const string diff = "diff --git a/calc.py b/calc.py\n@@\n+x\ndiff --git a/.galley/instructions.md b/.galley/instructions.md\n@@\n+y\ndiff --git a/tests/conftest.py b/tests/conftest.py\n@@\n-z\n";

        var changed = ProtectedPaths.Changed(ProtectedPaths.FilesInDiff(diff), ["tests/conftest.py", ".github/"]);

        Assert.Equal([".galley/instructions.md", "tests/conftest.py"], changed);
        Assert.Empty(ProtectedPaths.Changed(["calc.py", "tests/test_calc.py", "galley/notes.md"], ["tests/conftest.py"]));
        Assert.Equal([".github/workflows/ci.yml"], ProtectedPaths.Changed([@".github\workflows\ci.yml"], [".github/"]));

        var ticket = new Galley.Core.Tickets.Ticket { Id = "T-1", Title = "x", Intent = Intent };
        var prompt = IntentReview.BuildPrompt(ticket, diff, null, null, changed);
        Assert.Contains("touches protected files", prompt);
        Assert.Contains("- .galley/instructions.md", prompt);
        Assert.DoesNotContain("protected files", IntentReview.BuildPrompt(ticket, diff, null));
    }

    [Fact]
    public void An_answer_with_the_wrong_kinds_of_values_is_a_failed_review_not_a_crash()
    {
        var review = IntentReview.Parse("r1", "cursor", null, Intent,
            """{"intent":[{"line":1,"status":7,"reason":{"text":"x"}}],"findings":[1,{"a":2}],"summary":42}""", null);

        Assert.NotNull(review.Error);
        Assert.Empty(review.Intent);
    }

    [Theory]
    [InlineData("haiku", null, "opus")]
    [InlineData("claude-haiku-4-5", null, "opus")]
    [InlineData("sonnet", null, "opus")]
    [InlineData("claude-sonnet-5-5@high", null, "opus")]
    [InlineData("claude-fable-5-2", null, "opus")]
    [InlineData("opus", null, "claude-fable-5-2")] // never a weaker model judging a stronger one
    [InlineData("claude-opus-5-5@max", null, "claude-fable-5-2")]
    [InlineData(null, null, "opus")]
    [InlineData("haiku", "sonnet", "sonnet")] // the owner's own choice always wins
    [InlineData("haiku", "off", null)]
    [InlineData("haiku", "OFF", null)]
    [InlineData("haiku", "", "opus")]
    public void The_reviewer_is_a_strong_model_other_than_the_authors_unless_set(string? author, string? configured, string? expected) =>
        Assert.Equal(expected, IntentReview.ReviewerModel(author, configured));

    [Theory]
    [InlineData("composer-2.5", null, "claude-opus-5-5-high")]
    [InlineData("claude-opus-5-5-high", null, "claude-sonnet-5-thinking-high")]
    [InlineData("composer-2.5", "grok-4.7-high", "grok-4.7-high")]
    public void A_cursor_reviewer_defaults_to_a_strong_model(string? author, string? configured, string expected) =>
        Assert.Equal(expected, IntentReview.ReviewerModel(author, configured, "cursor"));

    [Fact]
    public void The_prompt_numbers_the_intent_and_cuts_long_diffs()
    {
        var ticket = new Ticket { Id = "T-1", Title = "Calc", Intent = Intent, Body = "## Intent\n- x" };

        var prompt = IntentReview.BuildPrompt(ticket, new string('+', IntentReview.MaxDiffChars + 10), check: null);

        Assert.Contains("1. mul(a, b) returns a * b", prompt);
        Assert.Contains("2. div by zero raises ValueError", prompt);
        Assert.Contains("The diff was cut", prompt);
    }

    [Fact]
    public void The_projection_keeps_the_check_and_review_and_adds_the_review_cost_to_the_run()
    {
        var projection = new RunsProjection();
        var sequence = 0;
        void Apply(RunEvent e) => projection.Apply(new StoredEvent(++sequence, e));

        Apply(new RunStarted { RunId = "r1", TicketId = "T-1", TicketTitle = "Calc", Agent = "claude-code", WorkingDirectory = "C:\\p" });
        Apply(new UsageReported { RunId = "r1", CostUsd = 0.10m });
        Apply(new CheckFinished { RunId = "r1", Command = "pytest", Passed = true, ExitCode = 0 });
        Apply(new ReviewFinished { RunId = "r1", Agent = "claude-code", CostUsd = 0.05m });

        var run = projection.Find("r1")!;
        Assert.True(run.Check!.Passed);
        Assert.NotNull(run.Review);
        Assert.Equal(0.15m, run.CostUsd);
    }

    [Fact]
    public void Check_and_review_events_survive_a_round_trip_through_json()
    {
        var review = new ReviewFinished
        {
            RunId = "r1", Agent = "claude-code", Model = "sonnet",
            Intent = [new IntentVerdict { Line = "a", Status = IntentStatus.Partly, Reason = "b" }],
            Findings = ["c"],
        };

        var json = EventJson.Serialize(review);
        var back = Assert.IsType<ReviewFinished>(EventJson.Deserialize(json));

        Assert.Contains("\"type\":\"review_finished\"", json);
        Assert.Contains("\"status\":\"partly\"", json);
        Assert.Equal(IntentStatus.Partly, Assert.Single(back.Intent).Status);
        Assert.IsType<CheckFinished>(EventJson.Deserialize(EventJson.Serialize(new CheckFinished { RunId = "r1", Command = "x", Passed = true })));
    }
}

public sealed class ShellCheckRunnerTests
{
    [Fact]
    public async Task A_passing_command_reports_its_output()
    {
        var result = await new ShellCheckRunner().RunAsync("r1", "echo all good", Path.GetTempPath());

        Assert.True(result.Passed);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("all good", result.Output);
    }

    [Fact]
    public async Task A_failing_command_reports_its_exit_code_and_error_output()
    {
        var result = await new ShellCheckRunner().RunAsync("r1", "echo broken 1>&2 && exit 3", Path.GetTempPath());

        Assert.False(result.Passed);
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("broken", result.Output);
    }

    [Fact]
    public async Task A_check_that_takes_too_long_is_cut_off()
    {
        var command = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 >nul" : "sleep 30";

        var result = await new ShellCheckRunner(TimeSpan.FromMilliseconds(500)).RunAsync("r1", command, Path.GetTempPath());

        Assert.False(result.Passed);
        Assert.True(result.TimedOut);
        Assert.Null(result.ExitCode);
    }
}
