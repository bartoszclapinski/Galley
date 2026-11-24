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
