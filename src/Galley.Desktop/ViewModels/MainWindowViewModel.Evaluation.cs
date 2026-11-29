using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Retro;
using Galley.Core.Runs;
using Galley.Desktop.Services;

namespace Galley.Desktop.ViewModels;

/// <summary>One earlier ticket in an evaluation: what the original run did and what the new runs did.</summary>
public sealed record EvaluationRowViewModel(string TicketId, string Original, IReadOnlyList<string> Evaluated);

/// <summary>
/// An R ticket (an accepted instructions change) can be tried on the earlier tickets its retro proposal
/// cited, before its pull request is merged.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private readonly EvaluationProjection _evaluations = new();
    private Func<Task>? _evaluationAction;

    [ObservableProperty] public partial bool IsEvaluable { get; set; }
    [ObservableProperty] public partial string EvaluationPlanText { get; set; } = "";
    [ObservableProperty] public partial string EvaluationRepeat { get; set; } = "1";
    [ObservableProperty] public partial string? EvaluationBlockedReason { get; set; }
    [ObservableProperty] public partial string EvaluationStatus { get; set; } = "";
    [ObservableProperty] public partial bool HasEvaluation { get; set; }

    public ObservableCollection<EvaluationRowViewModel> EvaluationRows { get; } = [];

    public bool CanEvaluate => EvaluationBlockedReason is null && !IsBusy;

    partial void OnEvaluationBlockedReasonChanged(string? value) => OnPropertyChanged(nameof(CanEvaluate));
    partial void OnEvaluationRepeatChanged(string value) => RefreshEvaluation();

    /// <summary>Evaluating spends money (or plan usage), so it always asks first, with an estimate.</summary>
    [RelayCommand]
    private Task Evaluate()
    {
        RefreshEvaluation();
        return _evaluationAction is { } start && CanEvaluate
            ? RequestAsync(() => CanEvaluate, true, () => $"Run the evaluation? {EvaluationPlanText}", start)
            : Task.CompletedTask;
    }

    private void RefreshEvaluation()
    {
        _evaluationAction = null;
        if (Ticket is not { } item || SelectedProject is not { } project
            || Evaluation.ProposalFor(_retros.Retros, item.TicketId) is not var (_, proposal))
        {
            IsEvaluable = false;
            HasEvaluation = false;
            SetEvaluationRows([]);
            return;
        }

        IsEvaluable = true;
        var runs = _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path)).ToList();
        var tickets = project.TicketFiles.Where(f => f.Ticket is not null).Select(f => f.Ticket!.Id);
        var originals = Evaluation.Originals(proposal, runs, tickets);
        var repeatOk = int.TryParse(EvaluationRepeat, NumberStyles.None, CultureInfo.InvariantCulture, out var repeat) && repeat is > 0 and <= 10;
        var (usd, tokens) = Evaluation.Estimate(originals, repeatOk ? repeat : 1);
        EvaluationPlanText = originals.Count == 0 ? "" :
            $"Repeats {string.Join(", ", originals.Select(r => r.TicketId))} ×{(repeatOk ? repeat : 1)} with the new instructions; "
            + $"the originals cost about {Money(usd)}{(tokens > 0 ? $" and {tokens:N0} tokens" : "")}, plus the reviews.";

        var latest = _evaluations.Latest(project.Path, item.TicketId);
        var running = latest is { Finished: null } && _isProcessAlive(latest.Started.HostProcessId, latest.Started.OccurredAt);
        EvaluationBlockedReason =
            item.LatestRun is not { Commit: not null } ? "Run this ticket first: the evaluation uses the instructions on its branch."
            : originals.Count == 0 ? "None of the proposal's evidence runs can be repeated."
            : running ? "An evaluation is running."
            : !repeatOk ? "Repeat must be a number from 1 to 10."
            : !TryParseBudget(RunBudgetText, out _) ? "An evaluation needs a budget of its own: tick Budget and type an amount in USD, e.g. 1.00."
            : null; // today's budget does not block: an evaluation it does not cover waits

        if (EvaluationBlockedReason is null)
        {
            _evaluationAction = async () =>
            {
                TryParseBudget(RunBudgetText, out var budget);
                var request = new EvaluationLaunchRequest { ProjectPath = project.Path, TicketId = item.TicketId, Repeat = repeat, BudgetUsd = budget };
                var planned = originals.Sum(o => DailyBudget.Planned(budget, o.Agent, project.Config?.ReviewAgent ?? Galley.Core.Agents.AgentNames.ClaudeCode)) * repeat;
                if (BudgetRefusal(planned) is { } hold)
                {
                    await HoldAsync(project, "evaluation", item.TicketId, $"Evaluation of {item.TicketId}", request.Arguments, planned, openBudget: false, hold);
                    return;
                }

                _launcher.StartEvaluation(request, reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason));
                StatusText = $"Evaluating {item.TicketId}…";
            };
        }

        HasEvaluation = latest is not null;
        if (latest is null)
        {
            EvaluationStatus = "";
            SetEvaluationRows([]);
            return;
        }

        var report = Evaluation.Report(latest.Started, runs);
        EvaluationStatus = (latest.Finished, report.Verdict) switch
        {
            ({ Error: { } error }, _) => $"Evaluation failed: {error}",
            (null, _) when !running => "The evaluation was interrupted. " + report.Reason,
            (_, EvaluationVerdict.Pending) => "Evaluating… " + report.Reason,
            (_, var verdict) => $"{Verdict(verdict)}: {report.Reason}. One repeat per ticket is a hint, not proof.",
        };

        SetEvaluationRows(report.Rows
            .Select(row => new EvaluationRowViewModel(row.TicketId, "before  " + Describe(row.Original), row.Evaluated.Select(m => "after   " + Describe(m)).ToList()))
            .ToList());
    }

    private string _evaluationRowsKey = "";

    /// <summary>Replaces the rows only when they changed, so the list does not flicker on every refresh.</summary>
    private void SetEvaluationRows(IReadOnlyList<EvaluationRowViewModel> rows)
    {
        var key = string.Join("|", rows.Select(r => r.TicketId + r.Original + string.Join(",", r.Evaluated)));
        if (key == _evaluationRowsKey)
        {
            return;
        }

        _evaluationRowsKey = key;
        EvaluationRows.Clear();
        foreach (var row in rows)
        {
            EvaluationRows.Add(row);
        }
    }

    private static string Verdict(EvaluationVerdict verdict) => verdict switch
    {
        EvaluationVerdict.Better => "Better",
        EvaluationVerdict.Worse => "Worse",
        _ => "No clear change",
    };

    private static string Describe(RunMetrics m) =>
        $"{m.Status.ToString().ToLowerInvariant()} · check {(m.CheckPassed is null ? "–" : m.CheckPassed.Value ? "passed" : "failed")} · "
        + $"intent {m.IntentMet}/{m.IntentTotal} · findings {m.Findings} · refused {m.Refusals} · "
        + (m.CostUsd is { } c ? "$" + c.ToString("0.000", CultureInfo.InvariantCulture) : $"{m.Tokens:N0} tokens");
}
