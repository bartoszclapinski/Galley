using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Projects;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// The project's settings on the Agents screen: setup (runs in a new worktree before the agent starts, e.g. npm ci),
/// check (runs after the agent, e.g. dotnet test) and the profile a ticket's first round gets. The owner sets them here
/// instead of editing projects.json.
/// </summary>
public sealed partial class MainWindowViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveProjectCommands))]
    public partial string ProjectSetup { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveProjectCommands))]
    public partial string ProjectCheck { get; set; } = "";

    /// <summary>The default profile's name, or <see cref="NoProfile"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveProjectCommands))]
    public partial string? ProjectProfile { get; set; } = NoProfile;

    /// <summary>What was last shown from projects.json, so a refresh does not overwrite what the owner is typing.</summary>
    private (string? Path, string? Setup, string? Check, string? Profile) _shownCommands;

    private string? ProjectProfileToSave => _config.FindProfile(ProjectProfile)?.Name;

    /// <summary>The combo box empties it when it is first shown or its list is refilled: show what is saved again.</summary>
    partial void OnProjectProfileChanged(string? value)
    {
        if (value is null)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ProjectProfile ??= _config.FindProfile(SelectedProject?.Config?.Profile)?.Name ?? NoProfile);
        }
    }

    public bool CanSaveProjectCommands => SelectedProject is { IsRegistered: true } project
        && (Command(ProjectSetup) != project.Config!.Setup || Command(ProjectCheck) != project.Config.Check
            || ProjectProfileToSave != _config.FindProfile(project.Config.Profile)?.Name);

    private static string? Command(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Shows the saved commands when the project or the saved values changed; otherwise what is typed stays.</summary>
    private void SyncProjectCommands()
    {
        var project = SelectedProject;
        var saved = (project?.Path, project?.Config?.Setup, project?.Config?.Check, _config.FindProfile(project?.Config?.Profile)?.Name);
        OnPropertyChanged(nameof(CanSaveProjectCommands));
        if (saved == _shownCommands)
        {
            return;
        }

        _shownCommands = saved;
        ProjectSetup = saved.Setup ?? "";
        ProjectCheck = saved.Check ?? "";
        // Through null: the combo box got the value before its list was filled, and ignores the same value again.
        ProjectProfile = null;
        ProjectProfile = saved.Item4 ?? NoProfile;
    }

    /// <summary>The Assistant's request, approved: the given commands replace the project's (one left out stays).</summary>
    private async Task<string> SetProjectCommandsAsync(ProjectViewModel project, string? setup, string? check)
    {
        var config = await GalleyConfig.LoadAsync(_configPath);
        var own = config.Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, project.Path))
            ?? throw new InvalidOperationException($"{project.Name} is not in projects.json any more.");
        var updated = own with { Setup = setup ?? own.Setup, Check = check ?? own.Check };
        await (config with { Projects = config.Projects.Select(p => p == own ? updated : p).ToList() }).SaveAsync(_configPath);
        _lastBacklogLoad = DateTimeOffset.MinValue; // new settings: reload them (Project settings shows them after the refresh)
        return $"{project.Name}: setup {updated.Setup ?? "(none)"} · check {updated.Check ?? "(none)"}. New runs use them.";
    }

    [RelayCommand]
    private Task SaveProjectCommands() => !CanSaveProjectCommands || SelectedProject is not { } project ? Task.CompletedTask : RunActionAsync(async () =>
    {
        var config = await GalleyConfig.LoadAsync(_configPath);
        if (config.Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, project.Path)) is not { } own)
        {
            StatusText = $"{project.Name} is not in projects.json any more.";
            return;
        }

        var updated = own with { Setup = Command(ProjectSetup), Check = Command(ProjectCheck), Profile = ProjectProfileToSave };
        await (config with { Projects = config.Projects.Select(p => p == own ? updated : p).ToList() }).SaveAsync(_configPath);
        _shownCommands = (project.Path, updated.Setup, updated.Check, updated.Profile);
        ProjectSetup = updated.Setup ?? "";
        ProjectCheck = updated.Check ?? "";
        StatusText = $"{project.Name}: setup {updated.Setup ?? "(none)"} · check {updated.Check ?? "(none)"} · profile {updated.Profile ?? "(none)"}. New runs use them.";
        _lastBacklogLoad = DateTimeOffset.MinValue; // new settings: reload them
        await RefreshAsync();
    });
}
