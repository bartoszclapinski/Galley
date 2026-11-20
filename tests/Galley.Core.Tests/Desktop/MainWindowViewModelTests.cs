using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Tickets;
using Galley.Desktop.Services;
using Galley.Desktop.ViewModels;

namespace Galley.Core.Tests.Desktop;

public sealed class MainWindowViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "galley-vm-tests", Guid.NewGuid().ToString("N"));
    private readonly ListEventLog _log = new();
    private readonly Dictionary<string, IReadOnlyList<TicketFile>> _tickets = new(StringComparer.OrdinalIgnoreCase);
    private readonly FakeLauncher _launcher = new();
    private DateTimeOffset _now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private string ConfigPath => Path.Combine(_dir, "projects.json");
    private string Api => Path.Combine(_dir, "api");
    private string Web => Path.Combine(_dir, "web");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private Task<MainWindowViewModel> CreateAsync(params string[] projects) =>
        CreateAsync(projects.Select(p => new ProjectConfig { Path = p }).ToArray());

    private async Task<MainWindowViewModel> CreateAsync(params ProjectConfig[] projects)
    {
        var config = projects.Aggregate(new GalleyConfig { DailyBudgetUsd = 10m }, (c, p) => c.WithProject(p));
        await config.SaveAsync(ConfigPath);
        var vm = new MainWindowViewModel(_log, "galley.sqlite", ConfigPath,
            isHostAlive: _ => true,
            loadTickets: path => Task.FromResult(_tickets.GetValueOrDefault(Path.TrimEndingDirectorySeparator(path)) ?? []),
            now: () => _now,
            launcher: _launcher);
        await vm.RefreshAsync();
        return vm;
    }

    private void Tickets(string project, params string[] ids) =>
        _tickets[project] = ids.Select(id => new TicketFile($"{project}/.galley/tickets/{id}.md", new Ticket { Id = id, Title = "Title " + id, Intent = ["works"] }, null)).ToList();

    private void Run(string runId, string project, string ticket, RunOutcome? outcome, decimal cost = 0)
    {
        _log.Add(new RunStarted { RunId = runId, OccurredAt = _now, TicketId = ticket, TicketTitle = "Run " + ticket, Agent = "claude-code", WorkingDirectory = project });
        _log.Add(new WorktreeCreated { RunId = runId, OccurredAt = _now, RepositoryRoot = project, Path = $"/wt/{runId}", Branch = "galley/" + runId, BaseRef = "HEAD", BaseCommit = "b" });
        _log.Add(new ToolCall { RunId = runId, OccurredAt = _now, ToolCallId = "t", ToolName = "Read", InputJson = """{"file_path":"calc.py"}""" });
        if (outcome is { } o)
        {
            _log.Add(new UsageReported { RunId = runId, OccurredAt = _now, CostUsd = cost });
            _log.Add(new RunFinished { RunId = runId, OccurredAt = _now, Outcome = o });
        }
    }

    [Fact]
    public async Task Starts_on_the_overview_with_registered_projects()
    {
        var vm = await CreateAsync(Api, Web);

        Assert.True(vm.IsAllProjects);
        Assert.Equal(["api", "web"], vm.Projects.Select(p => p.Name));
        Assert.All(vm.Projects, p => Assert.True(p.IsRegistered));
    }

    [Fact]
    public async Task Plan_groups_tickets_by_state_with_needs_you_first()
    {
        Tickets(Api, "T-1", "T-2", "T-3", "T-4");
        Run("r2", Api, "T-2", RunOutcome.Completed);
        Run("r3", Api, "T-3", outcome: null);
        Run("r4", Api, "T-4", RunOutcome.Failed);
        var vm = await CreateAsync(Api);

        vm.SelectedProject = vm.Projects[0];

        Assert.Equal(
            ["NEEDS YOU · 1", "T-2", "RUNNING · 1", "T-3", "PLANNED · 1", "T-1", "FAILED OR STOPPED · 1", "T-4"],
            vm.SelectedProject.Rows.Select(r => r.IsHeader ? r.Header : r.TicketId));
        Assert.Equal("T-2", vm.SelectedRow?.TicketId); // first ticket is selected
    }

    [Fact]
    public async Task Selecting_a_ticket_shows_its_intent_runs_and_log()
    {
        Tickets(Api, "T-1");
        Run("old", Api, "T-1", RunOutcome.Failed);
        _now = _now.AddMinutes(5);
        Run("new", Api, "T-1", RunOutcome.Completed);
        var vm = await CreateAsync(Api);

        vm.SelectedProject = vm.Projects[0];

        Assert.Equal(["works"], vm.TicketIntent);
        Assert.Equal(["new", "old"], vm.TicketRuns.Select(r => r.RunId));
        Assert.Equal("new", vm.SelectedRun?.RunId);
        Assert.Contains(vm.Lines, l => l.Text == "Read  calc.py");
    }

    [Fact]
    public async Task Selection_survives_refreshes_and_a_new_run_of_the_ticket_takes_over()
    {
        Tickets(Api, "T-1", "T-2");
        var vm = await CreateAsync(Api);
        vm.SelectedProject = vm.Projects[0];
        vm.SelectedRow = vm.SelectedProject.Rows.Single(r => r.TicketId == "T-2");

        Run("r1", Api, "T-2", outcome: null);
        await vm.RefreshAsync();

        Assert.Equal("T-2", vm.SelectedRow?.TicketId); // T-2 moved from Planned to Running and stayed selected
        Assert.Equal("r1", vm.SelectedRun?.RunId);
    }

    [Fact]
    public async Task Group_headers_cannot_be_selected()
    {
        Tickets(Api, "T-1");
        var vm = await CreateAsync(Api);
        vm.SelectedProject = vm.Projects[0];

        vm.SelectedRow = vm.SelectedProject.Rows.First(r => r.IsHeader);

        Assert.Equal("T-1", vm.SelectedRow?.TicketId);
    }

    [Fact]
    public async Task Overview_lists_tickets_that_need_you_across_projects_and_opens_them()
    {
        Tickets(Api, "T-1");
        Tickets(Web, "W-1");
        Run("a", Api, "T-1", RunOutcome.Completed);
        Run("w", Web, "W-1", RunOutcome.Completed);
        var vm = await CreateAsync(Api, Web);

        Assert.Equal(["T-1", "W-1"], vm.NeedsYouRows.Select(r => r.TicketId).Order());

        vm.OpenCommand.Execute(vm.NeedsYouRows.Single(r => r.TicketId == "W-1"));

        Assert.Equal("web", vm.SelectedProject?.Name);
        Assert.Equal("W-1", vm.SelectedRow?.TicketId);
    }

    [Fact]
    public async Task Repositories_known_only_from_runs_appear_as_unregistered_projects()
    {
        Run("x", Web, "X-1", RunOutcome.Completed);
        var vm = await CreateAsync(Api);

        Assert.Equal(["api", "web"], vm.Projects.Select(p => p.Name));
        Assert.False(vm.Projects[1].IsRegistered);
        Assert.Equal("X-1", vm.Projects[1].Items.Single().TicketId);
    }

    [Fact]
    public async Task Header_shows_cost_against_the_daily_budget_and_limits()
    {
        Run("a", Api, "T-1", RunOutcome.Completed, cost: 2.5m);
        _log.Add(new LimitsReported
        {
            RunId = "a", Agent = "claude-code",
            Windows = [new LimitWindow { Name = "five_hour", Utilization = 0.62, ResetsAt = _now.AddHours(2) }, new LimitWindow { Name = "seven_day", Utilization = 0.9 }],
        });
        var vm = await CreateAsync(Api);

        Assert.Equal("$2.50", vm.CostToday);
        Assert.Equal("/ $10.00 today", vm.Budget);
        Assert.Equal(0.25, vm.BudgetFraction, 3);
        Assert.False(vm.IsOverBudget);
        Assert.Collection(vm.Limits,
            l => { Assert.Equal("claude 5h", l.Label); Assert.False(l.IsHigh); Assert.StartsWith("resets ", l.Resets); },
            l => { Assert.Equal("claude 7d", l.Label); Assert.True(l.IsHigh); });
    }

    [Fact]
    public async Task Adding_a_folder_that_is_not_a_repository_is_refused()
    {
        var vm = await CreateAsync(Array.Empty<string>());
        Directory.CreateDirectory(Path.Combine(_dir, "plain"));

        var error = await vm.AddProjectAsync(Path.Combine(_dir, "plain"));

        Assert.Contains("not a git repository", error);
        Assert.Empty((await GalleyConfig.LoadAsync(ConfigPath)).Projects);
    }

    [Fact]
    public async Task Run_starts_the_selected_ticket_with_the_project_defaults()
    {
        Tickets(Api, "T-1");
        var vm = await CreateAsync(new ProjectConfig { Path = Api, Model = "sonnet", BudgetUsd = 2m, Allow = ["Bash(dotnet test:*)"] });
        vm.SelectedProject = vm.Projects[0];

        Assert.Equal(("sonnet", "2.00"), (vm.StartModel, vm.StartBudget));
        Assert.True(vm.CanStart);

        vm.StartBudget = "0.75";
        vm.StartRunCommand.Execute(null);

        var request = Assert.Single(_launcher.Started);
        Assert.Equal($"{Api}/.galley/tickets/T-1.md", request.TicketPath);
        Assert.Equal(Api, request.ProjectPath);
        Assert.Equal(("sonnet", 0.75m), (request.Model, request.BudgetUsd));
        Assert.Equal(["Bash(dotnet test:*)"], request.Allow);
        Assert.StartsWith("Starting T-1", vm.StatusText);
    }

    [Fact]
    public async Task Run_is_refused_when_the_daily_budget_is_used_up()
    {
        Tickets(Api, "T-1", "T-2");
        Run("r", Api, "T-2", RunOutcome.Completed, cost: 10m);
        var vm = await CreateAsync(Api);
        vm.SelectedProject = vm.Projects[0];
        vm.SelectedRow = vm.SelectedProject.Rows.Single(r => r.TicketId == "T-1");

        Assert.False(vm.CanStart);
        Assert.Contains("budget", vm.StartBlockedReason);
        vm.StartRunCommand.Execute(null);
        Assert.Empty(_launcher.Started);
    }

    [Fact]
    public async Task Run_is_refused_for_a_running_ticket_and_for_a_bad_budget()
    {
        Tickets(Api, "T-1", "T-2");
        Run("r", Api, "T-2", outcome: null);
        var vm = await CreateAsync(Api);
        vm.SelectedProject = vm.Projects[0];

        vm.SelectedRow = vm.SelectedProject.Rows.Single(r => r.TicketId == "T-2");
        Assert.Equal("This ticket is already running.", vm.StartBlockedReason);

        vm.SelectedRow = vm.SelectedProject.Rows.Single(r => r.TicketId == "T-1");
        vm.StartBudget = "lots";
        Assert.Contains("positive amount", vm.StartBlockedReason);
    }

    [Fact]
    public async Task Stop_asks_the_running_run_to_stop_through_the_log()
    {
        Tickets(Api, "T-1");
        Run("r", Api, "T-1", outcome: null);
        var vm = await CreateAsync(Api);
        vm.SelectedProject = vm.Projects[0];
        Assert.True(vm.CanStop);

        await vm.StopRunCommand.ExecuteAsync(null);

        var request = Assert.IsType<StopRequested>(_log.Events.Last().Event);
        Assert.Equal(("r", "desktop"), (request.RunId, request.RequestedBy));
        Assert.Equal("stopping", vm.SelectedRun?.StatusText);
        Assert.False(vm.CanStop);
    }

    [Fact]
    public void Launcher_passes_ticket_project_budget_model_and_tools_to_galley_run()
    {
        var args = ProcessRunLauncher.BuildArguments(new LaunchRequest
        {
            TicketPath = "/p/.galley/tickets/T-1.md", ProjectPath = "/p", Model = " haiku ", BudgetUsd = 0.5m, Allow = ["Bash(npm test:*)"],
        });

        Assert.Equal(["run", "/p/.galley/tickets/T-1.md", "--cwd", "/p", "--budget", "0.5", "--model", "haiku", "--allow", "Bash(npm test:*)"], args);
    }

    [Fact]
    public async Task A_broken_log_is_reported_in_the_status_instead_of_crashing()
    {
        var vm = new MainWindowViewModel(new BrokenEventLog(), "galley.sqlite", ConfigPath, _ => true);

        await vm.RefreshAsync();

        Assert.StartsWith("Cannot refresh", vm.StatusText);
    }

    private sealed class FakeLauncher : IRunLauncher
    {
        public List<LaunchRequest> Started { get; } = [];

        public void Start(LaunchRequest request, Action<string> onEarlyExit) => Started.Add(request);
    }

    private sealed class ListEventLog : IEventLog
    {
        private readonly List<StoredEvent> _events = [];

        public IReadOnlyList<StoredEvent> Events => _events;

        public void Add(RunEvent e) => _events.Add(new StoredEvent(_events.Count + 1, e));

        public Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default)
        {
            Add(@event);
            return Task.FromResult((long)_events.Count);
        }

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
