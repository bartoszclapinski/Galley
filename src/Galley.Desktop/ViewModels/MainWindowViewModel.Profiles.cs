using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Skills;

namespace Galley.Desktop.ViewModels;

/// <summary>One agent profile on the Agents screen, with how its runs went (all projects, last 30 days).</summary>
public sealed record ProfileCardViewModel(AgentProfile Profile, string Record, string SkillsText = "", string SkillsMissing = "")
{
    public bool HasSkills => SkillsText.Length > 0;
    public bool HasSkillsMissing => SkillsMissing.Length > 0;
    public string Name => Profile.Name;
    public string UseFor => Profile.UseFor ?? "";
    public bool HasUseFor => UseFor.Length > 0;

    private string ModelName => Profile.Model is not { } spec ? "default model"
        : spec.Split('@') is [var model, var effort] ? $"{ModelText.NameOf(model)} · {effort}" : ModelText.NameOf(spec);

    public string Settings => string.Join(" · ", new[]
    {
        Profile.Agent,
        ModelName,
        Profile.BudgetUsd is { } budget ? "$" + budget.ToString("0.00", CultureInfo.InvariantCulture) + " per run" : "no limit of its own",
        Profile.ReviewModel is not { } reviewer ? null
            : reviewer == Galley.Core.Review.IntentReview.Off ? "no review" : $"reviewed by {ModelText.NameOf(reviewer.Split('@')[0])}",
        string.IsNullOrWhiteSpace(Profile.Instruction) ? "no instruction" : "with an instruction",
    }.Where(s => s is not null));
}

/// <summary>A skill in the profile form, to tick or not.</summary>
public sealed partial class SkillChoiceViewModel(string name, string description, string problem) : ObservableObject
{
    public string Name => name;
    public string Description => description;
    public string Problem => problem;
    public bool HasProblem => problem.Length > 0;

    /// <summary>One with a problem cannot be given to a profile, only taken from it.</summary>
    public bool CanChange => !HasProblem || IsChecked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChange))]
    public partial bool IsChecked { get; set; }
}

/// <summary>
/// Agent profiles: the owner adds, changes and deletes them on the Agents screen (projects.json, "profiles"), and
/// picks one when starting a run. Picking one fills in its agent, model and budget, which can still be changed;
/// what stands in the fields is what runs.
/// </summary>
public sealed partial class MainWindowViewModel
{
    public const string NoProfile = "no profile";

    private bool _syncingProfiles;
    private decimal? _earlierBudget;
    private string? _editedProfile;

    // ── Picking one for a run ─────────────────────────────────────────────────

    public ObservableCollection<string> ProfileNames { get; } = [];
    public bool HasProfiles => _config.Profiles.Count > 0;

    /// <summary>The profile for the next run or round (null only while the list is refilled).</summary>
    [ObservableProperty] public partial string? StartProfile { get; set; } = NoProfile;

    private string? ProfileForLaunch => _config.FindProfile(StartProfile)?.Name;

    partial void OnStartProfileChanged(string? oldValue, string? newValue)
    {
        if (_syncingProfiles || newValue is null)
        {
            return;
        }

        if (_config.FindProfile(newValue) is { } profile)
        {
            (StartAgent, StartModel) = (KnownAgent(profile.Agent), profile.Model ?? "");
            (StartReviewAgent, StartReviewModel) = profile.ReviewModel is { } reviewer
                ? (KnownAgent(profile.ReviewAgent), reviewer)
                : (KnownAgent(SelectedProject?.Config?.ReviewAgent), SelectedProject?.Config?.ReviewModel ?? "");
            PrefillBudget(_earlierBudget);
            if (profile.BudgetUsd is { } budget)
            {
                StartBudget = budget.ToString("0.00", CultureInfo.InvariantCulture); // typing an amount ticks it
            }
        }
        else if (_config.FindProfile(oldValue) is not null)
        {
            // Back to no profile: the project's own settings again.
            (StartAgent, StartModel) = (KnownAgent(SelectedProject?.Config?.Agent), SelectedProject?.Config?.Model ?? "");
            (StartReviewAgent, StartReviewModel) = (KnownAgent(SelectedProject?.Config?.ReviewAgent), SelectedProject?.Config?.ReviewModel ?? "");
            PrefillBudget(_earlierBudget);
        }
    }

    /// <summary>The lists, again from the config. A pick stays as it is, unless its profile is gone.</summary>
    private void SyncProfiles()
    {
        string[] names = [NoProfile, .. _config.Profiles.Select(p => p.Name)];
        if (!ProfileNames.SequenceEqual(names))
        {
            var picked = StartProfile;
            var projectPicked = ProjectProfile; // the combo box clears it while the list is refilled
            _syncingProfiles = true;
            ProfileNames.Clear();
            foreach (var name in names)
            {
                ProfileNames.Add(name);
            }

            StartProfile = names.Contains(picked) ? picked : NoProfile;
            ProjectProfile = null; // through null: the combo box ignores the same value again after its list was refilled
            ProjectProfile = names.Contains(projectPicked) ? projectPicked : _config.FindProfile(SelectedProject?.Config?.Profile)?.Name ?? NoProfile;
            _syncingProfiles = false;
            OnPropertyChanged(nameof(StartProfile));
            OnPropertyChanged(nameof(ProjectProfile));
            OnPropertyChanged(nameof(HasProfiles));
        }

        RefreshProfileCards();
    }

    // ── The Agents screen ─────────────────────────────────────────────────────

    public ObservableCollection<ProfileCardViewModel> ProfileCards { get; } = [];

    private void RefreshProfileCards()
    {
        var skills = SkillLibrary.Load(GalleyHome);
        var since = _now().AddDays(-RecordDays);
        var cards = _config.Profiles.Select(profile =>
        {
            var runs = _projection.Runs.Where(r => r.EvaluationId is null && r.StartedAt >= since && string.Equals(r.Profile, profile.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var first = runs.Where(r => r.Round == 1 && r.Decision is not null).ToList();
            return new ProfileCardViewModel(profile, runs.Count == 0 ? "no runs yet" : string.Join(" · ", new[]
            {
                $"{runs.Count} run{(runs.Count == 1 ? "" : "s")}",
                first.Count == 0 ? null : Percent(first.Count(r => r.Decision!.Decision == TicketDecision.Merged), first.Count) + " accepted 1st round",
                "avg " + Average(runs.Select(r => (r.CostUsd, r.Tokens))),
            }.Where(s => s is not null)), SkillsText(profile, runs), MissingText(SkillLibrary.Pick(skills, profile.Skills).Missing));
        }).ToList();
        if (!ProfileCards.SequenceEqual(cards))
        {
            ProfileCards.Clear();
            foreach (var card in cards)
            {
                ProfileCards.Add(card);
            }
        }
    }

    /// <summary>The profile's skills, each with how many of the runs that got it opened it: one nobody opens does nothing.</summary>
    private static string SkillsText(AgentProfile profile, IReadOnlyList<Galley.Core.Runs.RunSummary> runs) => string.Join(" · ", profile.Skills.Select(name =>
    {
        var got = runs.Where(r => r.Skills.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))).ToList();
        return got.Count == 0 ? name : $"{name} (opened in {got.Count(r => r.SkillsOpened.Contains(name, StringComparer.OrdinalIgnoreCase))} of {got.Count})";
    }));

    private static string MissingText(IReadOnlyList<string> missing) =>
        missing.Count == 0 ? "" : $"Runs go without: {string.Join(", ", missing)} (not in the skills folder, or has a problem)";

    private string GalleyHome => Path.GetDirectoryName(Path.GetFullPath(_configPath))!;

    /// <summary>The skills to choose from in the form.</summary>
    public ObservableCollection<SkillChoiceViewModel> SkillChoices { get; } = [];

    public bool HasSkillChoices => SkillChoices.Count > 0;

    private void FillSkillChoices(IReadOnlyCollection<string> picked)
    {
        var skills = SkillLibrary.Load(GalleyHome);
        SkillChoices.Clear();
        foreach (var skill in skills)
        {
            SkillChoices.Add(new SkillChoiceViewModel(skill.Name, skill.Description, skill.Problem ?? "") { IsChecked = picked.Contains(skill.Name, StringComparer.OrdinalIgnoreCase) });
        }

        // One the profile names and the folder has not: shown, so that saving the form does not drop it unnoticed.
        foreach (var gone in picked.Where(name => !skills.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))))
        {
            SkillChoices.Add(new SkillChoiceViewModel(gone, "", "not in the skills folder") { IsChecked = true });
        }

        OnPropertyChanged(nameof(HasSkillChoices));
    }

    /// <summary>The folder was changed while the form was open.</summary>
    [RelayCommand]
    private void ReloadSkills() => FillSkillChoices(PickedSkills());

    private List<string> PickedSkills() => SkillChoices.Where(s => s.IsChecked).Select(s => s.Name).ToList();

    [RelayCommand]
    private void OpenSkillsFolder()
    {
        try
        {
            _openUrl(Directory.CreateDirectory(SkillLibrary.FolderFor(GalleyHome)).FullName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            StatusText = $"The skills folder could not be opened: {e.Message}";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProfileFormTitle), nameof(CanDeleteProfile))]
    public partial bool IsEditingProfile { get; set; }

    /// <summary>Delete was clicked once: the form asks before it deletes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDeleteProfile))]
    public partial bool IsDeletingProfile { get; set; }

    [ObservableProperty] public partial string ProfileName { get; set; } = "";
    [ObservableProperty] public partial string ProfileUseFor { get; set; } = "";
    [ObservableProperty] public partial string ProfileInstruction { get; set; } = "";
    [ObservableProperty] public partial string ProfileAgent { get; set; } = AgentNames.ClaudeCode;
    [ObservableProperty] public partial string ProfileModel { get; set; } = "";
    [ObservableProperty] public partial string ProfileBudget { get; set; } = "";
    [ObservableProperty] public partial string ProfileReviewAgent { get; set; } = AgentNames.ClaudeCode;

    /// <summary>Empty = the reviewer the project has; "off" = no review.</summary>
    [ObservableProperty] public partial string ProfileReviewModel { get; set; } = "";
    [ObservableProperty] public partial bool HasProfileBudget { get; set; }
    [ObservableProperty] public partial string ProfileError { get; set; } = "";

    public string ProfileFormTitle => _editedProfile is null ? "NEW PROFILE" : "EDIT PROFILE";
    public bool CanDeleteProfile => _editedProfile is not null && !IsDeletingProfile;

    public ModelPickViewModel ProfileModelPick => field ??= With(
        Pick(() => ProfileAgent, () => ProfileModel, v => ProfileModel = v, nameof(ProfileAgent), nameof(ProfileModel)),
        agent => ProfileAgent = agent);

    public ModelPickViewModel ProfileReviewerPick => field ??= With(
        Pick(() => ProfileReviewAgent, () => ProfileReviewModel, v => ProfileReviewModel = v, nameof(ProfileReviewAgent), nameof(ProfileReviewModel), Galley.Core.Review.IntentReview.Off),
        agent => ProfileReviewAgent = agent,
        () => "as the project");

    [RelayCommand]
    private void NewProfile() => EditForm(null);

    [RelayCommand]
    private void EditProfile(ProfileCardViewModel? card)
    {
        if (card is not null)
        {
            EditForm(card.Profile);
        }
    }

    private void EditForm(AgentProfile? profile)
    {
        _editedProfile = profile?.Name;
        ProfileName = profile?.Name ?? "";
        ProfileUseFor = profile?.UseFor ?? "";
        ProfileInstruction = profile?.Instruction ?? "";
        ProfileAgent = KnownAgent(profile?.Agent);
        ProfileModel = profile?.Model ?? "";
        ProfileReviewAgent = KnownAgent(profile?.ReviewAgent);
        ProfileReviewModel = profile?.ReviewModel ?? "";
        ProfileBudget = profile?.BudgetUsd?.ToString("0.00", CultureInfo.InvariantCulture) ?? "";
        HasProfileBudget = profile?.BudgetUsd is not null;
        FillSkillChoices(profile?.Skills ?? []);
        (ProfileError, IsDeletingProfile, IsEditingProfile) = ("", false, true);
        OnPropertyChanged(nameof(ProfileFormTitle));
        OnPropertyChanged(nameof(CanDeleteProfile));
    }

    [RelayCommand]
    private void CancelProfile() => (IsEditingProfile, IsDeletingProfile, ProfileError) = (false, false, "");

    [RelayCommand]
    private async Task SaveProfile()
    {
        var name = ProfileName.Trim();
        decimal budget = 0;
        if (name.Length is 0 or > 40 || name.Any(char.IsControl) || name.StartsWith('-'))
        {
            ProfileError = "Give the profile a name of at most 40 characters that does not start with a dash.";
        }
        else if (string.Equals(name, NoProfile, StringComparison.OrdinalIgnoreCase) || string.Equals(name, AgentProfile.None, StringComparison.OrdinalIgnoreCase))
        {
            ProfileError = $"\"{name}\" means running without a profile; choose another name.";
        }
        else if (HasProfileBudget && !TryParseBudget(ProfileBudget, out budget))
        {
            ProfileError = "The budget must be a positive amount in USD, e.g. 2.00; untick it for no limit.";
        }
        else
        {
            var saved = new AgentProfile
            {
                Name = name, UseFor = Trimmed(ProfileUseFor), Instruction = Trimmed(ProfileInstruction),
                Agent = ProfileAgent, Model = Trimmed(ProfileModel), BudgetUsd = HasProfileBudget ? budget : null,
                Skills = PickedSkills(),
                ReviewModel = Trimmed(ProfileReviewModel),
                ReviewAgent = Trimmed(ProfileReviewModel) is null ? null : ProfileReviewAgent,
            };
            await ChangeProfilesAsync(profiles =>
            {
                var at = profiles.FindIndex(p => string.Equals(p.Name, _editedProfile, StringComparison.OrdinalIgnoreCase));
                if (profiles.Where((_, i) => i != at).Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    return $"There is already a profile called \"{name}\".";
                }

                if (at >= 0)
                {
                    profiles[at] = saved;
                }
                else
                {
                    profiles.Add(saved);
                }

                return null;
            }, $"Profile {name} saved.");
        }
    }

    [RelayCommand]
    private void AskDeleteProfile() => IsDeletingProfile = true;

    [RelayCommand]
    private void KeepProfile() => IsDeletingProfile = false;

    /// <summary>Runs that had it keep its name in their history; nothing else is touched.</summary>
    [RelayCommand]
    private Task DeleteProfile() => !IsDeletingProfile ? Task.CompletedTask : ChangeProfilesAsync(profiles => // only as the answer to "delete it?"
    {
        profiles.RemoveAll(p => string.Equals(p.Name, _editedProfile, StringComparison.OrdinalIgnoreCase));
        return null;
    }, $"Profile {_editedProfile} deleted.");

    /// <param name="change">Changes the list; returns why it cannot, or null.</param>
    private async Task ChangeProfilesAsync(Func<List<AgentProfile>, string?> change, string done)
    {
        try
        {
            var config = await GalleyConfig.LoadAsync(_configPath); // what else changed in the file since stays
            var profiles = config.Profiles.ToList();
            if (change(profiles) is { } problem)
            {
                ProfileError = problem;
                return;
            }

            config = config with { Profiles = profiles };
            await config.SaveAsync(_configPath);
            _config = config;
            CancelProfile();
            SyncProfiles();
            StatusText = done;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ProfileError = $"projects.json could not be saved: {e.Message}";
        }
    }
}
