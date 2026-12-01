using Galley.Core.Events;
using Galley.Core.Runs;

namespace Galley.Core.Tests.Runs;

public sealed class HeldWorkTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    private static WorkHeld Held(string id, string project, int minutes) => new()
    {
        RunId = id, OccurredAt = Now.AddMinutes(minutes), ProjectPath = project, Kind = "run", TicketId = "T-" + id, Summary = "T-" + id,
        Arguments = ["run", $"{project}/.galley/tickets/T-{id}.md", "--budget", "1.00"], PlannedUsd = 1m, Reason = "Today's budget is used up.", HeldBy = "desktop",
    };

    [Fact]
    public void Held_work_waits_in_the_order_it_was_asked_for_until_it_is_released()
    {
        var projection = new HeldWorkProjection();
        var sequence = 0L;
        void Add(RunEvent e) => projection.Apply(new StoredEvent(++sequence, e));

        Add(Held("b", "/p", 2));
        Add(Held("a", "/p", 1));
        Add(Held("x", "/other", 0));
        Assert.Equal(["a", "b"], projection.Waiting("/p").Select(h => h.RunId));

        Add(new WorkReleased { RunId = "a", OccurredAt = Now.AddMinutes(3), Started = true, ReleasedBy = "desktop" });
        Add(new WorkReleased { RunId = "x", OccurredAt = Now.AddMinutes(3), Started = false, ReleasedBy = "desktop", Outcome = "Discarded by the owner." });

        Assert.Equal(["b"], projection.Waiting("/p").Select(h => h.RunId));
        Assert.Empty(projection.Waiting("/other"));
    }

    private static PlanItem Ticket(TicketState state, string? latestRun = null, int startedMinutes = -10) => new()
    {
        TicketId = "T-a", Title = "t", State = state, SourcePath = "/p/.galley/tickets/T-a.md",
        LatestRun = latestRun is null ? null : new RunSummary
        {
            RunId = latestRun, TicketId = "T-a", TicketTitle = "t", Agent = "claude-code", WorkingDirectory = "/p",
            StartedAt = Now.AddMinutes(startedMinutes), Status = RunStatus.Completed,
        },
    };

    [Fact]
    public void Held_work_is_overtaken_when_its_ticket_moved_on()
    {
        var first = Held("a", "/p", 0); // a ticket's first run, held at Now
        var round = first with { Kind = "round", Arguments = ["run", "/p/.galley/tickets/T-a.md", "--continue", "r1", "--note", "fix"] };
        var review = first with { Kind = "review", Arguments = ["review", "r1", "--agent", "claude-code"] };

        // Still what was asked for.
        Assert.Null(HeldWorkProjection.Overtaken(first, Ticket(TicketState.Planned)));
        Assert.Null(HeldWorkProjection.Overtaken(first, Ticket(TicketState.Failed, "r0"))); // it failed before the hold: starting it again is what was asked
        Assert.Null(HeldWorkProjection.Overtaken(round, Ticket(TicketState.NeedsYou, "r1")));
        Assert.Null(HeldWorkProjection.Overtaken(review, Ticket(TicketState.InReview, "r1")));

        // Decided, running or gone meanwhile: never started.
        Assert.Contains("merged", HeldWorkProjection.Overtaken(round, Ticket(TicketState.Done, "r1")));
        Assert.Contains("dropped", HeldWorkProjection.Overtaken(first, Ticket(TicketState.Dropped)));
        Assert.Contains("running", HeldWorkProjection.Overtaken(review, Ticket(TicketState.Running, "r1")));
        Assert.Contains("gone", HeldWorkProjection.Overtaken(first, null));
        Assert.Contains("gone", HeldWorkProjection.Overtaken(first, Ticket(TicketState.Planned) with { SourcePath = null }));

        // Another run happened since: the round would continue an old run, the review would judge an old one, the first run is not the first any more.
        Assert.Contains("another run", HeldWorkProjection.Overtaken(round, Ticket(TicketState.NeedsYou, "r2")));
        Assert.Contains("another run", HeldWorkProjection.Overtaken(review, Ticket(TicketState.NeedsYou, "r2")));
        Assert.Contains("started another way", HeldWorkProjection.Overtaken(first, Ticket(TicketState.NeedsYou, "r9", startedMinutes: 5)));

        // A retro or an evaluation is about the project, not about one ticket's state.
        Assert.Null(HeldWorkProjection.Overtaken(first with { Kind = "retro", TicketId = null }, null));
        Assert.Null(HeldWorkProjection.Overtaken(first with { Kind = "evaluation" }, Ticket(TicketState.Done, "r1")));
    }

    [Fact]
    public async Task One_start_at_a_time_the_next_waits_until_the_first_lets_go()
    {
        var home = Directory.CreateTempSubdirectory("galley-lock").FullName;

        var first = await StartLock.AcquireAsync(home, TimeSpan.FromSeconds(5));
        Assert.NotNull(first);
        Assert.Null(await StartLock.AcquireAsync(home, TimeSpan.FromMilliseconds(400))); // held: the wait runs out

        var second = StartLock.AcquireAsync(home, TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        Assert.False(second.IsCompleted); // waiting
        first!.Dispose();
        first.Dispose(); // letting go twice is harmless
        using var got = await second;
        Assert.NotNull(got);
    }

    [Fact]
    public async Task Asking_twice_for_the_same_work_queues_it_once()
    {
        var log = new ListLog();

        Assert.True(await HeldWorkProjection.HoldAsync(log, Held("a", "/p", 0)));
        Assert.False(await HeldWorkProjection.HoldAsync(log, Held("a2", "/p", 1) with { TicketId = "T-a" })); // the same run of the same ticket
        Assert.True(await HeldWorkProjection.HoldAsync(log, Held("a3", "/p", 2) with { TicketId = "T-a", Kind = "review" }));
        Assert.True(await HeldWorkProjection.HoldAsync(log, Held("a4", "/other", 3) with { TicketId = "T-a" }));
        Assert.Equal(["a", "a3", "a4"], log.Events.Select(e => e.Event.RunId));

        await log.AppendAsync(new WorkReleased { RunId = "a", OccurredAt = Now.AddMinutes(4), Started = true, ReleasedBy = "desktop" });
        Assert.True(await HeldWorkProjection.HoldAsync(log, Held("a5", "/p", 5) with { TicketId = "T-a" })); // it started: it may be asked for again
    }

    private sealed class ListLog : IEventLog
    {
        public List<StoredEvent> Events { get; } = [];

        public Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default)
        {
            Events.Add(new StoredEvent(Events.Count + 1, @event));
            return Task.FromResult((long)Events.Count);
        }

        public IAsyncEnumerable<StoredEvent> ReadRunAsync(string runId, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<StoredEvent> ReadAfterAsync(long afterSequence, CancellationToken cancellationToken = default) =>
            Events.Where(e => e.Sequence > afterSequence).ToList().ToAsyncEnumerable();
    }

    [Fact]
    public void Held_work_keeps_its_command_line_in_the_log()
    {
        var held = Held("a", "/p", 0) with { SendBack = true, Note = "again", OpenBudget = true };

        var json = EventJson.Serialize(held);
        var back = Assert.IsType<WorkHeld>(EventJson.Deserialize(json));

        Assert.Equal("work_held", EventJson.TypeOf(json));
        Assert.Equal(held.Arguments, back.Arguments);
        Assert.Equal((true, "again", true, 1m), (back.SendBack, back.Note, back.OpenBudget, back.PlannedUsd));
    }
}
