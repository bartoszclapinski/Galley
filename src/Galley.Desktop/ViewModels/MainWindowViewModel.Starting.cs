using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// A ticket whose run was just launched. The run is in the log a second or more later, and until then the
/// ticket looks as it did before the click: without this mark a second click would start a second agent in
/// the same worktree. Every way of starting sets it; it is gone when the ticket's latest run or state changed,
/// when the start failed, or after the grace time.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<string, (DateTimeOffset At, string Seen)> _starting = new(StringComparer.OrdinalIgnoreCase);

    private static string SeenOf(PlanItem item) => $"{item.LatestRun?.RunId}|{item.State}";

    private void MarkStarting(string projectPath, PlanItem item) => _starting[PlanKey(projectPath, item.TicketId)] = (_now(), SeenOf(item));

    private bool IsStarting(string projectPath, PlanItem item)
    {
        var key = PlanKey(projectPath, item.TicketId);
        if (!_starting.TryGetValue(key, out var mark))
        {
            return false;
        }

        if (mark.Seen == SeenOf(item) && _now() - mark.At <= StartGrace)
        {
            return true;
        }

        _starting.Remove(key);
        return false;
    }

    /// <summary>What a launch says when its process could not start the run: the ticket can be started again at once.</summary>
    private Action<string> StartFailed(string projectPath, string ticketId) => reason => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        _starting.Remove(PlanKey(projectPath, ticketId));
        StatusText = reason;
    });
}
