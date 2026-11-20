using System.Runtime.CompilerServices;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Runs;

public sealed class RunCoordinatorTests
{
    private static readonly Ticket Ticket = new()
    {
        Id = "T-001",
        Title = "Add sub",
        Intent = ["sub(5, 3) returns 2"],
        Body = "## Intent\n- sub(5, 3) returns 2",
    };

    private static readonly RunSettings Settings = new() { WorkingDirectory = @"C:\sandbox", Model = "haiku", MaxBudgetUsd = 0.5m };

    [Fact]
    public async Task Records_run_started_then_every_agent_event_in_order()
    {
        var log = new InMemoryEventLog();
        var adapter = new FakeAdapter(id => [
            new AgentMessage { RunId = id, Text = "working" },
            new RunFinished { RunId = id, Outcome = RunOutcome.Completed },
        ]);

        var yielded = await new RunCoordinator(log, adapter, "home").RunAsync(Ticket, Settings).ToListAsync();

        Assert.Equal(log.Events, yielded);
        Assert.Collection(yielded.Select(s => s.Event),
            e => Assert.Equal("T-001", Assert.IsType<RunStarted>(e).TicketId),
            e => Assert.IsType<AgentMessage>(e),
            e => Assert.IsType<RunFinished>(e));
        Assert.Single(yielded.Select(s => s.Event.RunId).Distinct());
    }

    [Fact]
    public async Task Passes_ticket_and_settings_to_the_agent()
    {
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Completed }]);

        await new RunCoordinator(new InMemoryEventLog(), adapter, "home").RunAsync(Ticket, Settings).ToListAsync();

        var request = adapter.LastRequest!;
        Assert.StartsWith("T-001-", request.RunId);
        Assert.Contains("Add sub", request.Prompt);
        Assert.Contains("sub(5, 3) returns 2", request.Prompt);
        Assert.Equal(0.5m, request.MaxBudgetUsd);
        Assert.Equal("haiku", request.Model);
        Assert.Equal(Path.Combine("home", "runs", request.RunId, "native.ndjson"), request.NativeLogPath);
    }

    [Fact]
    public async Task Events_produced_after_stopping_are_still_recorded()
    {
        var log = new InMemoryEventLog();
        using var stop = new CancellationTokenSource();
        var adapter = new FakeAdapter(id => [new RunFinished { RunId = id, Outcome = RunOutcome.Stopped }], beforeEvents: stop.Cancel);

        await new RunCoordinator(log, adapter, "home").RunAsync(Ticket, Settings, stop.Token).ToListAsync();

        Assert.Equal(RunOutcome.Stopped, Assert.IsType<RunFinished>(log.Events.Last().Event).Outcome);
    }

    [Fact]
    public void Prompt_asks_for_an_intent_report_only_when_there_is_intent()
    {
        Assert.Contains("Intent line", RunCoordinator.BuildPrompt(Ticket));
        Assert.DoesNotContain("Intent line", RunCoordinator.BuildPrompt(Ticket with { Intent = [], Body = "Tidy up." }));
    }

    private sealed class FakeAdapter(Func<string, RunEvent[]> events, Action? beforeEvents = null) : IAgentAdapter
    {
        public AgentRunRequest? LastRequest { get; private set; }
        public string Name => "fake";

        public async IAsyncEnumerable<RunEvent> RunAsync(AgentRunRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            beforeEvents?.Invoke();
            foreach (var e in events(request.RunId))
            {
                await Task.Yield();
                yield return e;
            }
        }
    }

    private sealed class InMemoryEventLog : IEventLog
    {
        public List<StoredEvent> Events { get; } = [];

        public Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default)
        {
            Events.Add(new StoredEvent(Events.Count + 1, @event));
            return Task.FromResult((long)Events.Count);
        }

        public IAsyncEnumerable<StoredEvent> ReadRunAsync(string runId, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            Events.Where(e => e.Event.RunId == runId && e.Sequence > afterSequence).ToAsyncEnumerable();

        public IAsyncEnumerable<StoredEvent> ReadAfterAsync(long afterSequence, CancellationToken cancellationToken = default) =>
            Events.Where(e => e.Sequence > afterSequence).ToAsyncEnumerable();
    }
}
