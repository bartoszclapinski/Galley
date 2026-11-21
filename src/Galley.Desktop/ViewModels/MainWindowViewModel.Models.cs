using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Galley.Core.Agents;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// One "model + effort" choice (author, reviewer, retro, Assistant). It edits a single string kept by the
/// window's view model (e.g. <c>claude-opus-5-5@high</c>), so everything that reads that string works as before.
/// The model can also be typed: a new model may exist before any list knows it.
/// </summary>
public sealed partial class ModelPickViewModel : ObservableObject
{
    public const string DefaultEffort = "default";

    private readonly Func<string> _agent;
    private readonly Func<string> _spec;
    private readonly Action<string> _setSpec;
    private readonly Func<string, IReadOnlyList<ModelChoice>> _catalog;
    private readonly IReadOnlyList<string> _extras;
    private bool _syncing;

    /// <param name="extras">Values that are not models but may stand in the field, e.g. "off" for the reviewer.</param>
    public ModelPickViewModel(Func<string> agent, Func<string> spec, Action<string> setSpec, Func<string, IReadOnlyList<ModelChoice>> catalog, params string[] extras)
    {
        (_agent, _spec, _setSpec, _catalog, _extras) = (agent, spec, setSpec, catalog, extras);
        Refresh();
    }

    public ObservableCollection<string> Models { get; } = [];
    public ObservableCollection<string> Efforts { get; } = [];

    /// <summary>The model's id; empty = the agent's (or Galley's) default.</summary>
    [ObservableProperty] public partial string? Model { get; set; } = "";

    [ObservableProperty] public partial string? Effort { get; set; } = DefaultEffort;

    /// <summary>The lists and the fields, again from the agent, the stored string and what is known about models.</summary>
    public void Refresh()
    {
        if (_syncing)
        {
            return;
        }

        _syncing = true;
        try
        {
            var choices = _catalog(_agent());
            Fill(Models, [.. choices.Select(c => c.Id), .. _extras]);
            var spec = _spec().Trim();
            var (model, effort) = _extras.Contains(spec) ? (spec, "") : ModelCatalog.Decompose(_agent(), spec, choices);
            Model = model;
            Fill(Efforts, EffortsOf(model).Select(Label).ToList());
            Effort = Label(effort);
        }
        finally
        {
            _syncing = false;
        }
    }

    partial void OnModelChanged(string? value)
    {
        if (_syncing)
        {
            return;
        }

        // Another model may offer other efforts: keep the chosen one when it still exists.
        _syncing = true;
        var offered = EffortsOf(value?.Trim() ?? "").Select(Label).ToList();
        Fill(Efforts, offered);
        Effort = offered.Contains(Effort ?? "") ? Effort
            : offered.FirstOrDefault(e => e is DefaultEffort or "medium" or "high") ?? offered.FirstOrDefault() ?? DefaultEffort;
        _syncing = false;
        Push();
    }

    partial void OnEffortChanged(string? value)
    {
        if (!_syncing && value is not null) // null: the list is being refilled
        {
            Push();
        }
    }

    private void Push()
    {
        var model = Model?.Trim() ?? "";
        var effort = Effort is null or DefaultEffort ? "" : Effort;
        _syncing = true;
        _setSpec(_extras.Contains(model) ? model : ModelCatalog.Compose(_agent(), model, effort));
        _syncing = false;
    }

    private IReadOnlyList<string> EffortsOf(string model) =>
        _extras.Contains(model) ? [""]
        : _catalog(_agent()).FirstOrDefault(c => c.Id == model)?.Efforts
          ?? (_agent() == AgentNames.Cursor ? [""] : ModelCatalog.ClaudeEfforts); // a typed Cursor id already says its effort

    private static string Label(string effort) => effort.Length == 0 ? DefaultEffort : effort;

    private static void Fill(ObservableCollection<string> list, IReadOnlyList<string> items)
    {
        if (!list.SequenceEqual(items))
        {
            list.Clear();
            foreach (var item in items)
            {
                list.Add(item);
            }
        }
    }
}

public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<ModelChoice> _cursorModels = [];
    private string? _modelsKey;

    /// <summary>How the Cursor CLI's model list is read (set by the app; tests leave it out).</summary>
    public Func<Task<string?>>? ListCursorModels { get; set; }

    public ModelPickViewModel AuthorModel => field ??= Pick(() => StartAgent, () => StartModel, v => StartModel = v, nameof(StartAgent), nameof(StartModel));

    public ModelPickViewModel ReviewerModel => field ??= Pick(() => StartReviewAgent, () => StartReviewModel, v => StartReviewModel = v, nameof(StartReviewAgent), nameof(StartReviewModel), Galley.Core.Review.IntentReview.Off);

    public ModelPickViewModel RetroModelPick => field ??= Pick(() => RetroAgent, () => RetroModel, v => RetroModel = v, nameof(RetroAgent), nameof(RetroModel));

    public ModelPickViewModel AssistantModelPick => field ??= Pick(() => AgentNames.ClaudeCode, () => AssistantModel, v => AssistantModel = v, "", nameof(AssistantModel));

    private readonly List<ModelPickViewModel> _picks = [];

    private ModelPickViewModel Pick(Func<string> agent, Func<string> spec, Action<string> setSpec, string agentProperty, string specProperty, params string[] extras)
    {
        var pick = new ModelPickViewModel(agent, spec, setSpec, ModelsFor, extras);
        _picks.Add(pick);
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == agentProperty || e.PropertyName == specProperty)
            {
                pick.Refresh();
            }
        };
        return pick;
    }

    /// <summary>
    /// An agent's models: the ones used on this computer first (most recent first), then the rest of what the
    /// agent offers — Cursor's own list from its CLI, the named current models for Claude Code.
    /// </summary>
    private IReadOnlyList<ModelChoice> ModelsFor(string agent)
    {
        var fallback = agent == AgentNames.Cursor ? (IReadOnlyList<string>)[""] : ModelCatalog.ClaudeEfforts;
        IReadOnlyList<ModelChoice> offered = agent == AgentNames.Cursor ? _cursorModels : ModelCatalog.ClaudeCode;
        if (_config.Models.TryGetValue(agent, out var added))
        {
            // The owner's own additions from projects.json.
            offered = [.. offered, .. added.Where(id => offered.All(c => c.Id != id)).Distinct().Select(id => new ModelChoice(id, fallback))];
        }

        var used = _projection.Runs.OrderByDescending(r => r.StartedAt)
            .SelectMany(r => new[] { (r.Agent, Model: r.RequestedModel), (Agent: r.Review?.Agent ?? "", Model: r.Review?.Model) })
            .Concat(_config.Projects.SelectMany(p => new[] { (Agent: p.Agent ?? AgentNames.ClaudeCode, p.Model), (Agent: p.ReviewAgent ?? AgentNames.ClaudeCode, Model: p.ReviewModel) }))
            .Where(u => u.Agent == agent && !string.IsNullOrWhiteSpace(u.Model) && u.Model != Galley.Core.Review.IntentReview.Off)
            .Select(u => ModelCatalog.Decompose(agent, u.Model, offered).Model)
            .Where(m => m.Length > 0)
            .Distinct()
            .ToList();
        return [.. used.Select(id => offered.FirstOrDefault(c => c.Id == id) ?? new ModelChoice(id, fallback)), .. offered.Where(c => !used.Contains(c.Id))];
    }

    /// <summary>Refills the model lists when runs were added or Cursor's list arrived.</summary>
    private void RefreshModelPicks()
    {
        var key = $"{_projection.Runs.Count}|{_cursorModels.Count}|{_config.Projects.Count}|{string.Join(",", _config.Models.SelectMany(m => m.Value))}";
        if (key != _modelsKey)
        {
            _modelsKey = key;
            foreach (var pick in _picks)
            {
                pick.Refresh();
            }
        }
    }

    private bool _cursorModelsAsked;

    /// <summary>
    /// Cursor's models: at once from the copy kept next to the settings, then fresh from the CLI in the background
    /// (it takes a few seconds), so the list is there at start and follows the account.
    /// </summary>
    private async Task LoadCursorModelsAsync()
    {
        if (_cursorModelsAsked || ListCursorModels is null)
        {
            return;
        }

        _cursorModelsAsked = true;
        var cache = Path.Combine(Path.GetDirectoryName(_configPath) ?? ".", "cursor-models.txt");
        try
        {
            if (File.Exists(cache))
            {
                _cursorModels = ModelCatalog.ParseCursor(await File.ReadAllTextAsync(cache));
                RefreshModelPicks();
            }

            if (await ListCursorModels() is { } listed && ModelCatalog.ParseCursor(listed) is { Count: > 0 } models)
            {
                _cursorModels = models;
                await File.WriteAllTextAsync(cache, listed);
                RefreshModelPicks();
            }
        }
        catch (IOException)
        {
            // the copy could not be read or written: the list is only fresher or staler
        }
    }
}
