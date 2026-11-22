using System.Globalization;
using CommunityToolkit.Mvvm.Input;

namespace Galley.Desktop.ViewModels;

/// <summary>What a step of a run was (concept 3b: plan · read · write · edit · test · think).</summary>
public enum StepKind
{
    Plan,
    Read,
    Edit,
    Run,
    Says,
    Error,
    Galley,
}

/// <summary>A step of a run (concept 3b): a tool call, or several reads in a row, with how long it took.</summary>
public sealed record StepViewModel(string N, StepKind Kind, string Text, string Time, bool IsLive, double Seconds)
{
    public string KindText => Kind switch
    {
        StepKind.Plan => "plan",
        StepKind.Read => "read",
        StepKind.Edit => "edit",
        StepKind.Run => "run",
        StepKind.Says => "says",
        StepKind.Error => "error",
        _ => "galley",
    };

    public bool IsPlan => Kind is StepKind.Plan or StepKind.Says;
    public bool IsRead => Kind == StepKind.Read;
    public bool IsEdit => Kind == StepKind.Edit;
    public bool IsRun => Kind == StepKind.Run;
    public bool IsError => Kind == StepKind.Error;
    public bool IsGalley => Kind == StepKind.Galley;
}

/// <summary>
/// The run detail screen (concept 3b): the ticket and the run in the header, the branch, its steps with
/// their time, the output, changes and transcript, and the intent with the checks.
/// </summary>
public sealed partial class MainWindowViewModel
{
    public bool IsRunDetail => SelectedProject is not null && Screen == ProjectScreen.RunDetail && SelectedRun is not null;

    [RelayCommand]
    private void OpenRunDetail()
    {
        if (SelectedRun is not null)
        {
            Screen = ProjectScreen.RunDetail;
            NotifyRunDetail();
        }
    }

    /// <summary>"agent · model · 12:30 · 35k tokens · $0.12" in the header.</summary>
    public string RunDetailStats => SelectedRun is not { } run ? ""
        : string.Join(" · ", new[]
        {
            run.AgentLine,
            run.Duration,
            run.Summary.Tokens > 0 ? (run.Summary.Tokens / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k tok" : null,
            run.Summary.CostUsd is not null ? run.Cost : null,
        }.Where(x => x is not null));

    /// <summary>Where the branch came from: "main a1b2c3d4".</summary>
    public string RunBase => SelectedRun?.Summary is { } s
        ? $"{s.BaseBranch ?? s.BaseRef ?? "base"} {(s.BaseCommit is { } commit ? commit[..Math.Min(8, commit.Length)] : "")}".Trim()
        : "";

    public string RunHead => SelectedRun is not { } run ? ""
        : run.IsRunning ? $"{run.Branch} · running"
        : run.HasCommit ? $"{run.Branch} · {run.Changes}"
        : $"{run.Branch} · {run.StatusText}";

    public bool RunLive => SelectedRun?.IsRunning == true;

    /// <summary>The run's steps, consecutive reads folded into one (concept: "2–9 read 8 files in …").</summary>
    public IReadOnlyList<StepViewModel> RunSteps
    {
        get
        {
            if (SelectedRun is not { } run)
            {
                return [];
            }

            var raw = Lines.Where(l => l.Kind is LineKind.Tool or LineKind.Message or LineKind.Error || (l.Kind == LineKind.Summary && !l.Text.StartsWith("Completed", StringComparison.Ordinal)))
                .Select(l => (Line: l, Kind: KindOf(l)))
                .ToList();
            var groups = new List<(int First, int Last, StepKind Kind, List<EventLineViewModel> Lines)>();
            var n = 0;
            foreach (var (line, kind) in raw)
            {
                n++;
                if (kind == StepKind.Read && groups.Count > 0 && groups[^1].Kind == StepKind.Read)
                {
                    var last = groups[^1];
                    last.Lines.Add(line);
                    groups[^1] = (last.First, n, kind, last.Lines);
                }
                else
                {
                    groups.Add((n, n, kind, [line]));
                }
            }

            var end = run.Summary.FinishedAt ?? (run.IsRunning ? DateTimeOffset.Now : run.Summary.LastEventAt);
            var steps = new List<StepViewModel>();
            for (var i = 0; i < groups.Count; i++)
            {
                var (first, last, kind, lines) = groups[i];
                var from = lines[0].At;
                var to = i + 1 < groups.Count ? groups[i + 1].Lines[0].At : end;
                var seconds = Math.Max(0, (to - from).TotalSeconds);
                var live = run.IsRunning && i == groups.Count - 1;
                steps.Add(new StepViewModel(
                    first == last ? first.ToString(CultureInfo.InvariantCulture) : $"{first}–{last}",
                    kind,
                    lines.Count == 1 ? StepText(lines[0]) : $"{lines.Count} reads: {string.Join(", ", lines.Select(l => StepText(l)).Distinct().Take(3))}{(lines.Count > 3 ? "…" : "")}",
                    live ? "live" : $"{(int)seconds / 60}:{(int)seconds % 60:00}",
                    live,
                    seconds));
            }

            return steps;
        }
    }

    /// <summary>The colour bar under the steps: where the time went.</summary>
    public IReadOnlyList<(StepKind Kind, double Seconds)> RunActivity => RunSteps.Select(s => (s.Kind, Math.Max(1, s.Seconds))).ToList();

    /// <summary>What the agent said and what failed (the dark output panel).</summary>
    public IReadOnlyList<EventLineViewModel> RunOutput => Lines.Where(l => !l.IsTool && l.Kind != LineKind.Info).TakeLast(200).ToList();

    private static StepKind KindOf(EventLineViewModel line)
    {
        switch (line.Kind)
        {
            case LineKind.Message:
                return StepKind.Says;
            case LineKind.Error:
                return StepKind.Error;
            case LineKind.Summary:
                return StepKind.Galley;
        }

        var tool = (line.ToolName ?? "").ToLowerInvariant();
        return tool switch
        {
            _ when tool.Contains("todo", StringComparison.Ordinal) || tool.Contains("plan", StringComparison.Ordinal) => StepKind.Plan,
            _ when tool.Contains("edit", StringComparison.Ordinal) || tool.Contains("write", StringComparison.Ordinal) || tool.Contains("replace", StringComparison.Ordinal) || tool.Contains("delete", StringComparison.Ordinal) => StepKind.Edit,
            _ when tool.Contains("bash", StringComparison.Ordinal) || tool.Contains("shell", StringComparison.Ordinal) || tool.Contains("terminal", StringComparison.Ordinal) || tool.Contains("powershell", StringComparison.Ordinal) => StepKind.Run,
            _ => StepKind.Read,
        };
    }

    /// <summary>The step without the tool's name for tools whose kind says it ("Read  calc.py" → "calc.py").</summary>
    private static string StepText(EventLineViewModel line)
    {
        if (line.Kind != LineKind.Tool)
        {
            return line.Kind == LineKind.Message ? $"\"{FirstLine(line.Text)}\"" : FirstLine(line.Text);
        }

        return string.IsNullOrEmpty(line.ToolDetail) ? line.ToolName ?? line.Text : line.ToolDetail;
    }

    private static string FirstLine(string text)
    {
        var first = text.ReplaceLineEndings("\n").Split('\n')[0];
        return first.Length > 140 ? first[..140] + "…" : first;
    }

    private void NotifyRunDetail()
    {
        foreach (var name in (string[])[nameof(IsRunDetail), nameof(RunDetailStats), nameof(RunBase), nameof(RunHead), nameof(RunLive), nameof(RunSteps), nameof(RunActivity), nameof(RunOutput), nameof(RunDetailChecks), nameof(RunDetailIntent)])
        {
            OnPropertyChanged(name);
        }
    }
}
