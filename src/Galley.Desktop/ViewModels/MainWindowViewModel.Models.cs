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
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary), nameof(ChipText))]
    public partial string? Model { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary), nameof(ChipText))]
    public partial string? Effort { get; set; } = DefaultEffort;

    /// <summary>What an empty model stands for, by name (e.g. "Sonnet"), for <see cref="Summary"/>.</summary>
    public string DefaultName { get; set; } = "default model";

    /// <summary>The same, when it depends on other choices (the automatic reviewer follows the author's model).</summary>
    public Func<string>? DefaultNameSource { get; set; }

    public string DefaultText => DefaultNameSource?.Invoke() ?? DefaultName;

    /// <summary>A line under the menu, e.g. whose subscription these models run on.</summary>
    public string Note { get; set; } = "";

    /// <summary>How the agent is changed; null = the agent is fixed and the menu does not offer it.</summary>
    public Action<string>? SetAgent { get; set; }

    public bool CanPickAgent => SetAgent is not null;
    public IReadOnlyList<string> Agents => AgentNames.All;

    /// <summary>The agent whose models these are. Another agent's model means nothing to it, so changing the agent goes back to the default model.</summary>
    public string Agent
    {
        get => _agent();
        set
        {
            if (SetAgent is null || string.IsNullOrEmpty(value) || value == _agent())
            {
                return;
            }

            SetAgent(value);
            if (!_extras.Contains(_spec().Trim()))
            {
                _setSpec("");
            }

            Refresh();
        }
    }

    /// <summary>The model and effort in a few words, as chat apps show it on the model button: "Opus 5.5 · high".</summary>
    public string Summary => Model?.Trim() == Galley.Core.Review.IntentReview.Off && _extras.Contains(Galley.Core.Review.IntentReview.Off) ? "no review"
        : (string.IsNullOrWhiteSpace(Model) ? DefaultText : ModelText.NameOf(Model)) + (Effort is null or DefaultEffort ? "" : " · " + Effort);

    /// <summary>What the button says: the agent too, where it can be chosen.</summary>
    public string ChipText => CanPickAgent ? $"{Agent} · {Summary}" : Summary;

    /// <summary>Something the default depends on changed.</summary>
    public void SummaryChanged()
    {
        OnPropertyChanged(nameof(DefaultText));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ChipText));
    }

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

        OnPropertyChanged(nameof(Agent));
        SummaryChanged();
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

    public ModelPickViewModel AuthorModel => field ??= With(
        Pick(() => StartAgent, () => StartModel, v => StartModel = v, nameof(StartAgent), nameof(StartModel)),
        agent => StartAgent = agent);

    public ModelPickViewModel ReviewerModel => field ??= With(
        Pick(() => StartReviewAgent, () => StartReviewModel, v => StartReviewModel = v, nameof(StartReviewAgent), nameof(StartReviewModel), Galley.Core.Review.IntentReview.Off),
        agent => StartReviewAgent = agent,
        () => "auto: " + ModelText.NameOf(Galley.Core.Review.IntentReview.ReviewerModel(Trimmed(StartModel), null, StartReviewAgent)));

    public ModelPickViewModel RetroModelPick => field ??= With(
        Pick(() => RetroAgent, () => RetroModel, v => RetroModel = v, nameof(RetroAgent), nameof(RetroModel)),
        agent => RetroAgent = agent,
        () => ModelText.NameOf(DefaultRetroModel(RetroAgent)));

    public ModelPickViewModel AssistantModelPick => field ??= With(
        Pick(() => AssistantAgent, () => AssistantModel, v => AssistantModel = v, nameof(AssistantAgent), nameof(AssistantModel)),
        agent => AssistantAgent = agent,
        () => AssistantAgent == AgentNames.ClaudeCode ? ModelText.NameOf(Galley.Core.Assistant.AssistantDefaults.Model) : "default model",
        "The Assistant runs on your own subscription of the agent you choose. It reads your projects' code and uses Galley's tools; it cannot change files or run commands. "
        + "On Claude Code it has no other tools at all; on Cursor it is held by rules and stopped if it reads outside your projects.");

    private static ModelPickViewModel With(ModelPickViewModel pick, Action<string>? setAgent, Func<string>? defaultName = null, string note = "")
    {
        (pick.SetAgent, pick.DefaultNameSource, pick.Note) = (setAgent, defaultName, note);
        pick.SummaryChanged();
        return pick;
    }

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
            else if (e.PropertyName == nameof(StartModel))
            {
                pick.SummaryChanged(); // the automatic reviewer follows the author's model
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
                ModelText.Learn(_cursorModels);
                RefreshModelPicks();
            }

            if (await ListCursorModels() is { } listed && ModelCatalog.ParseCursor(listed) is { Count: > 0 } models)
            {
                _cursorModels = models;
                ModelText.Learn(_cursorModels);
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
