using Galley.Core.Events;
using Galley.Desktop.ViewModels;

namespace Galley.Core.Tests.Desktop;

public sealed class MainWindowViewModelTests
{
    private readonly ListEventLog _log = new();

    private static RunStarted Started(string runId, string ticketId) => new()
    {
        RunId = runId, TicketId = ticketId, TicketTitle = "Title " + ticketId, Agent = "claude-code", WorkingDirectory = @"C:\repo",
    };

    [Fact]
    public async Task Shows_newest_run_first_and_selects_it_when_nothing_is_selected()
    {
        _log.Add(Started("r1", "T-1"));
        _log.Add(Started("r2", "T-2"));
        var vm = new MainWindowViewModel(_log, "galley.sqlite");

        await vm.RefreshAsync();

        Assert.Equal(["T-2", "T-1"], vm.Runs.Select(r => r.TicketId));
        Assert.Equal("T-2", vm.SelectedRun?.TicketId);
        Assert.Contains("2 runs · 2 running", vm.StatusText);
    }

    [Fact]
    public async Task New_events_update_the_run_and_append_to_the_selected_log()
    {
        _log.Add(Started("r1", "T-1"));
        var vm = new MainWindowViewModel(_log, "galley.sqlite");
        await vm.RefreshAsync();
        var appended = 0;
        vm.LinesAppended += (_, _) => appended++;

        _log.Add(new ToolCall { RunId = "r1", ToolCallId = "a", ToolName = "Read", InputJson = """{"file_path":"C:\\repo\\calc.py"}""" });
        _log.Add(new ToolResult { RunId = "r1", ToolCallId = "a", Output = "ok" });
        _log.Add(new RunFinished { RunId = "r1", Outcome = RunOutcome.Completed });
        await vm.RefreshAsync();

        Assert.Equal(["Run started: T-1 Title T-1", "Read  calc.py", "Completed"], vm.Lines.Select(l => l.Text));
        Assert.True(vm.SelectedRun!.IsCompleted);
        Assert.Equal(1, appended);
    }

    [Fact]
    public async Task Events_of_another_run_do_not_touch_the_selected_log()
    {
        _log.Add(Started("r1", "T-1"));
        var vm = new MainWindowViewModel(_log, "galley.sqlite");
        await vm.RefreshAsync();

        _log.Add(Started("r2", "T-2"));
        _log.Add(new AgentMessage { RunId = "r2", Text = "hello" });
        await vm.RefreshAsync();

        Assert.Equal("T-1", vm.SelectedRun?.TicketId);
        Assert.Single(vm.Lines);

        vm.SelectedRun = vm.Runs.First(r => r.TicketId == "T-2");
        Assert.Equal(["Run started: T-2 Title T-2", "hello"], vm.Lines.Select(l => l.Text));
    }

    [Fact]
    public async Task A_broken_log_is_reported_in_the_status_instead_of_crashing()
    {
        var vm = new MainWindowViewModel(new BrokenEventLog(), "galley.sqlite");

        await vm.RefreshAsync();

        Assert.StartsWith("Cannot read the event log", vm.StatusText);
    }

    private sealed class ListEventLog : IEventLog
    {
        private readonly List<StoredEvent> _events = [];

        public void Add(RunEvent e) => _events.Add(new StoredEvent(_events.Count + 1, e));

        public Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<StoredEvent> ReadRunAsync(string runId, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<StoredEvent> ReadAfterAsync(long afterSequence, CancellationToken cancellationToken = default) =>
            _events.Where(e => e.Sequence > afterSequence).ToList().ToAsyncEnumerable();
    }

    private sealed class BrokenEventLog : IEventLog
    {
        public Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<StoredEvent> ReadRunAsync(string runId, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<StoredEvent> ReadAfterAsync(long afterSequence, CancellationToken cancellationToken = default) =>
            throw new IOException("disk on fire");
    }
}
