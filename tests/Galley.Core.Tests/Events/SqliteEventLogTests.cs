using Galley.Core.Events;
using Microsoft.Data.Sqlite;

namespace Galley.Core.Tests.Events;

public sealed class SqliteEventLogTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "galley-tests", Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_directory, "events.sqlite");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task An_event_this_version_cannot_read_is_passed_on_as_unknown_and_reading_goes_on()
    {
        var log = await SqliteEventLog.OpenAsync(DatabasePath);
        await log.AppendAsync(new RunStarted { RunId = "r1", TicketId = "T-1", TicketTitle = "x", Agent = "claude-code", WorkingDirectory = "/p" });
        await using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            await connection.OpenAsync();
            foreach (var (id, type, payload) in new[]
                     {
                         ("e-new", "from_the_future", """{"type":"from_the_future","run_id":"r1","event_id":"3f0c0d5e-0000-0000-0000-000000000001","occurred_at":"2026-11-22T10:00:00+00:00","anything":1}"""),
                         ("e-bad", "garbage", "not json at all"),
                     })
            {
                await using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO events (event_id, run_id, type, occurred_at, payload_json) VALUES ($id, 'r1', $type, '2026-11-22T10:00:00+00:00', $payload)";
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$type", type);
                insert.Parameters.AddWithValue("$payload", payload);
                await insert.ExecuteNonQueryAsync();
            }
        }

        await log.AppendAsync(new RunFinished { RunId = "r1", Outcome = RunOutcome.Completed });

        var events = (await log.ReadAfterAsync(0).ToListAsync()).Select(s => s.Event).ToList();

        Assert.Equal(["RunStarted", "UnknownEvent", "UnknownEvent", "RunFinished"], events.Select(e => e.GetType().Name));
        Assert.Equal(("r1", "from_the_future"), (events[1].RunId, ((UnknownEvent)events[1]).Type));

        var projection = new Galley.Core.Runs.RunsProjection();
        foreach (var stored in await log.ReadAfterAsync(0).ToListAsync())
        {
            projection.Apply(stored);
        }

        Assert.Equal(Galley.Core.Runs.RunStatus.Completed, projection.Find("r1")!.Status); // the run's story is whole without them
    }

    [Fact]
    public async Task Every_event_type_round_trips_through_the_log()
    {
        var log = await SqliteEventLog.OpenAsync(DatabasePath);
        var at = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        RunEvent[] events =
        [
            new RunStarted { RunId = "r1", OccurredAt = at, TicketId = "T-001", TicketTitle = "Add sub", Agent = "claude-code", Model = "haiku", WorkingDirectory = @"C:\sandbox" },
            new AgentSessionStarted { RunId = "r1", OccurredAt = at, SessionId = "s-1", AgentVersion = "2.1.326", Model = "claude-haiku-5-5" },
            new AgentMessage { RunId = "r1", OccurredAt = at, Text = "Dodałem funkcję" },
            new ToolCall { RunId = "r1", OccurredAt = at, ToolCallId = "t1", ToolName = "Edit", InputJson = """{"file_path":"calc.py"}""" },
            new ToolResult { RunId = "r1", OccurredAt = at, ToolCallId = "t1", IsError = false, Output = "ok" },
            new UsageReported { RunId = "r1", OccurredAt = at, InputTokens = 6, OutputTokens = 690, CacheReadTokens = 87251, CacheWriteTokens = 45764, CostUsd = 0.0105m, Turns = 4, DurationMs = 8201 },
            new RunFinished { RunId = "r1", OccurredAt = at, Outcome = RunOutcome.Completed, Summary = "done" },
        ];

        foreach (var e in events)
        {
            await log.AppendAsync(e);
        }

        var stored = await log.ReadRunAsync("r1").ToListAsync();

        Assert.Equal(events, stored.Select(s => s.Event));
    }

    [Fact]
    public async Task Sequence_numbers_increase_and_reading_can_resume_after_one()
    {
        var log = await SqliteEventLog.OpenAsync(DatabasePath);

        var first = await log.AppendAsync(Message("r1", "one"));
        var second = await log.AppendAsync(Message("r1", "two"));
        var third = await log.AppendAsync(Message("r1", "three"));

        Assert.True(first < second && second < third);

        var after = await log.ReadRunAsync("r1", afterSequence: first).ToListAsync();
        Assert.Equal(["two", "three"], after.Select(s => ((AgentMessage)s.Event).Text));
    }

    [Fact]
    public async Task Reading_a_run_returns_only_its_own_events()
    {
        var log = await SqliteEventLog.OpenAsync(DatabasePath);
        await log.AppendAsync(Message("r1", "mine"));
        await log.AppendAsync(Message("r2", "other"));

        var stored = await log.ReadRunAsync("r1").ToListAsync();

        Assert.Equal("mine", Assert.IsType<AgentMessage>(Assert.Single(stored).Event).Text);
    }

    [Fact]
    public async Task Reading_after_a_sequence_returns_new_events_of_all_runs()
    {
        var log = await SqliteEventLog.OpenAsync(DatabasePath);
        var first = await log.AppendAsync(Message("r1", "old"));
        await log.AppendAsync(Message("r2", "new in r2"));
        await log.AppendAsync(Message("r1", "new in r1"));

        var after = await log.ReadAfterAsync(first).ToListAsync();

        Assert.Equal(["new in r2", "new in r1"], after.Select(s => ((AgentMessage)s.Event).Text));
    }

    [Fact]
    public async Task Events_survive_reopening_the_database()
    {
        var log = await SqliteEventLog.OpenAsync(DatabasePath);
        await log.AppendAsync(Message("r1", "persisted"));

        var reopened = await SqliteEventLog.OpenAsync(DatabasePath);
        var stored = await reopened.ReadRunAsync("r1").ToListAsync();

        Assert.Single(stored);
    }

    [Theory]
    [InlineData("UPDATE events SET type = 'tampered'")]
    [InlineData("DELETE FROM events")]
    public async Task The_database_rejects_changing_or_removing_events(string sql)
    {
        var log = await SqliteEventLog.OpenAsync(DatabasePath);
        await log.AppendAsync(Message("r1", "keep me"));

        await using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        var error = await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
        Assert.Contains("append-only", error.Message);
    }

    [Fact]
    public void Stored_json_uses_snake_case_type_names()
    {
        var json = EventJson.Serialize(new RunFinished { RunId = "r1", Outcome = RunOutcome.Stopped });

        Assert.Equal("run_finished", EventJson.TypeOf(json));
        Assert.Contains("\"outcome\":\"stopped\"", json);
        Assert.Contains("\"run_id\":\"r1\"", json);
    }

    private static AgentMessage Message(string runId, string text) => new() { RunId = runId, Text = text };
}
