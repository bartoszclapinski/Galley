using Galley.Core.Runs;
using Galley.Desktop.ViewModels;

namespace Galley.Core.Tests.Desktop;

public sealed class RunItemViewModelTests
{
    private static readonly RunSummary Running = new()
    {
        RunId = "r1", TicketId = "T-1", TicketTitle = "t", Agent = "claude-code", WorkingDirectory = @"C:\repo",
        StartedAt = DateTimeOffset.UtcNow, HostProcessId = 1234,
    };

    [Fact]
    public void A_running_run_whose_host_is_gone_is_abandoned()
    {
        var item = new RunItemViewModel(Running, isHostAlive: _ => false);

        Assert.True(item.IsAbandoned);
        Assert.False(item.IsRunning);
        Assert.Equal("abandoned", item.StatusText);
    }

    [Fact]
    public void An_abandoned_run_stops_its_clock_at_the_last_event()
    {
        var started = DateTimeOffset.UtcNow.AddHours(-1);
        var item = new RunItemViewModel(Running with { StartedAt = started, LastEventAt = started.AddSeconds(13) }, isHostAlive: _ => false);

        Assert.Equal("00:13", item.Duration);
    }

    [Fact]
    public void A_running_run_with_a_live_host_is_running()
    {
        var item = new RunItemViewModel(Running, isHostAlive: _ => true);

        Assert.True(item.IsRunning);
        Assert.False(item.IsAbandoned);
    }

    [Fact]
    public void A_finished_run_is_never_abandoned()
    {
        var item = new RunItemViewModel(Running with { Status = RunStatus.Completed }, isHostAlive: _ => false);

        Assert.False(item.IsAbandoned);
        Assert.Equal("completed", item.StatusText);
    }

    [Fact]
    public void Our_own_process_counts_as_a_live_host()
    {
        var item = new RunItemViewModel(Running with { HostProcessId = Environment.ProcessId });

        Assert.True(item.IsRunning);
    }

    [Fact]
    public void Changes_describe_the_commit_or_its_absence()
    {
        Assert.Equal("committed abcdef12: 2 files, +10 −1",
            new RunItemViewModel(Running with { Status = RunStatus.Completed, Commit = "abcdef1234567", FilesChanged = 2, Insertions = 10, Deletions = 1 }).Changes);
        Assert.Equal("no changes committed", new RunItemViewModel(Running with { Status = RunStatus.Failed }).Changes);
        Assert.Equal("", new RunItemViewModel(Running, _ => true).Changes);
    }
}
