using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Galley.Core.Events;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// Read-only view of all runs. Polls the event log for new events and replays them through
/// <see cref="RunsProjection"/>; it never keeps state of its own that the log does not have.
/// </summary>
public sealed partial class MainWindowViewModel(IEventLog eventLog, string eventLogPath) : ObservableObject
{
    private readonly RunsProjection _projection = new();
    private readonly Dictionary<string, RunItemViewModel> _items = [];
    private readonly Dictionary<string, List<EventLineViewModel>> _lines = [];
    private bool _refreshing;

    public string EventLogPath { get; } = eventLogPath;

    /// <summary>Newest first.</summary>
    public ObservableCollection<RunItemViewModel> Runs { get; } = [];

    public ObservableCollection<EventLineViewModel> Lines { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    public partial RunItemViewModel? SelectedRun { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Loading…";

    public bool HasSelection => SelectedRun is not null;

    /// <summary>Raised after lines were added to the selected run's log (the view scrolls to the end).</summary>
    public event EventHandler? LinesAppended;

    /// <summary>Reads events added since the last refresh. Safe to call often.</summary>
    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            var appendedToSelection = false;
            await foreach (var stored in eventLog.ReadAfterAsync(_projection.LastSequence))
            {
                appendedToSelection |= Apply(stored);
            }

            foreach (var item in Runs)
            {
                item.Tick();
            }

            SelectedRun ??= Runs.FirstOrDefault();

            var running = Runs.Count(r => r.IsRunning);
            StatusText = $"{Runs.Count} runs · {running} running · updated {DateTime.Now:HH:mm:ss}";

            if (appendedToSelection)
            {
                LinesAppended?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception e)
        {
            StatusText = $"Cannot read the event log: {e.Message}";
        }
        finally
        {
            _refreshing = false;
        }
    }

    partial void OnSelectedRunChanged(RunItemViewModel? value)
    {
        Lines.Clear();
        if (value is not null && _lines.TryGetValue(value.RunId, out var lines))
        {
            foreach (var line in lines)
            {
                Lines.Add(line);
            }
        }

        LinesAppended?.Invoke(this, EventArgs.Empty);
    }

    /// <returns>True when a line was added to the selected run.</returns>
    private bool Apply(StoredEvent stored)
    {
        var summary = _projection.Apply(stored);
        if (summary is null)
        {
            return false;
        }

        if (_items.TryGetValue(summary.RunId, out var item))
        {
            item.Update(summary);
        }
        else
        {
            item = new RunItemViewModel(summary);
            _items[summary.RunId] = item;
            _lines[summary.RunId] = [];
            Runs.Insert(0, item);
        }

        if (EventLineViewModel.From(stored.Event) is not { } line)
        {
            return false;
        }

        _lines[summary.RunId].Add(line);
        if (SelectedRun == item)
        {
            Lines.Add(line);
            return true;
        }

        return false;
    }
}
