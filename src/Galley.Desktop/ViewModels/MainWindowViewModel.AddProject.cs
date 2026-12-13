using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Git;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// Add project: a folder becomes a project in a few steps on one panel (folder, git repository, first commit,
/// GitHub). Local steps run on a click; a step that leaves the machine (creating or connecting a GitHub
/// repository) is asked first, naming exactly what happens.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>For tests: how the GitHub CLI is reached (default: the real gh).</summary>
    public GitHubConnect GitHub { get; set; } = new();

    /// <summary>For tests: how a folder is looked at (default: git).</summary>
    public Func<string, Task<FolderInspection>> InspectFolder { get; set; } = ProjectFolder.InspectAsync;

    [ObservableProperty]
    public partial bool IsAddingProject { get; set; }

    /// <summary>Connect to GitHub, opened from the header of a project that has no origin: the GitHub step alone.</summary>
    [ObservableProperty]
    public partial bool IsConnectingGitHub { get; set; }

    /// <summary>The selected project's repository as last looked at (on selection); null while unknown.</summary>
    [ObservableProperty]
    public partial FolderInspection? SelectedProjectGit { get; set; }

    public bool CanOpenConnectGitHub => SelectedProjectGit is { Git: FolderGit.Ready, Origin: null } && !IsConnectingGitHub;

    /// <summary>Said once in the header: an origin elsewhere than GitHub leaves runs working but pull requests not.</summary>
    public string? SelectedOriginNote => SelectedProjectGit is { Origin: { } origin, GitHubRepository: null }
        ? $"origin {origin} is not on GitHub: runs work, pull requests do not"
        : null;

    [ObservableProperty]
    public partial FolderInspection? NewFolder { get; set; }

    [ObservableProperty]
    public partial string NewProjectName { get; set; } = "";

    [ObservableProperty]
    public partial GitHubAccount? GitHubAccount { get; set; }

    public ObservableCollection<string> GitHubOwners { get; } = [];

    [ObservableProperty]
    public partial string? GitHubOwner { get; set; }

    [ObservableProperty]
    public partial string GitHubRepositoryName { get; set; } = "";

    [ObservableProperty]
    public partial string GitHubUrl { get; set; } = "";

    [ObservableProperty]
    public partial bool GitHubCreateChosen { get; set; } = true;

    [ObservableProperty]
    public partial bool GitHubConnectChosen { get; set; }

    [ObservableProperty]
    public partial bool GitHubNotNowChosen { get; set; }

    [ObservableProperty]
    public partial bool GitHubPrivate { get; set; } = true;

    [ObservableProperty]
    public partial bool IsAddProjectBusy { get; set; }

    [ObservableProperty]
    public partial string? AddProjectError { get; set; }

    [ObservableProperty]
    public partial string? AddProjectConfirmText { get; set; }

    private Func<Task>? _addProjectConfirmed;

    public bool HasNewFolder => NewFolder is not null;
    public bool HasAddProjectError => AddProjectError is not null;
    public bool IsAddProjectConfirming => AddProjectConfirmText is not null;

    public string NewFolderText => NewFolder?.Folder ?? "no folder chosen";

    public string NewGitText => NewFolder switch
    {
        null => "choose a folder first",
        { Git: FolderGit.NotRepository } => "not a git repository",
        { Git: FolderGit.NoCommit } => "a git repository without a commit yet",
        _ => "a git repository with commits",
    };

    /// <summary>The chosen folder lies inside another repository: that repository as a whole becomes the project.</summary>
    public string? NewFolderInsideText => NewFolder is { InsideOtherRepository: true, RepositoryRoot: { } root }
        ? $"This folder is inside the repository {root}. That whole repository becomes the project."
        : null;

    public bool CanCreateRepository => NewFolder is { Git: FolderGit.NotRepository } && !IsAddProjectBusy;
    public bool CanMakeFirstCommit => NewFolder is { Git: FolderGit.NoCommit, Identity: not null } && !IsAddProjectBusy;
    public bool ShowFirstCommit => NewFolder is { Git: FolderGit.NoCommit };

    /// <summary>What the first commit takes, so the owner sees it before the click.</summary>
    public string? NewFilesText => NewFolder is not { Git: FolderGit.NoCommit } folder ? null
        : folder.FilesToCommit.Count == 0 ? "The folder is empty: the first commit gets a README.md with the project's name."
        : $"{folder.FilesToCommit.Count} file(s) go into the first commit (files .gitignore lists are left out): "
          + string.Join(", ", folder.FilesToCommit.Take(12))
          + (folder.FilesToCommit.Count > 12 ? $" … and {folder.FilesToCommit.Count - 12} more" : "");

    public string? NewIdentityProblem => NewFolder is { Git: FolderGit.NoCommit, Identity: null } ? ProjectFolder.NoIdentity : null;

    public string NewGitHubText => NewFolder switch
    {
        { Git: not FolderGit.Ready } or null => "after the first commit",
        { GitHubRepository: { } name } => $"connected: {name}",
        { Origin: { } origin } => $"origin is {origin}, which is not on GitHub: runs work, pull requests do not",
        _ => "not connected",
    };

    /// <summary>The GitHub choices are open: a repository with commits and no origin yet.</summary>
    public bool ShowGitHubChoices => NewFolder is { Git: FolderGit.Ready, Origin: null };

    public string? GitHubAccountText => GitHubAccount switch
    {
        null => ShowGitHubChoices ? "asking gh who you are…" : null,
        { Account: { } account } => $"gh: logged in as {account}",
        { Problem: var problem } => problem,
    };

    public bool HasGitHubProblem => GitHubAccount is { Account: null };
    public bool CanCreateOnGitHub => ShowGitHubChoices && GitHubCreateChosen && GitHubAccount is { Account: not null } && GitHubOwner is not null && !IsAddProjectBusy;
    public bool CanConnectGitHub => ShowGitHubChoices && GitHubConnectChosen && GitHubUrl.Trim().Length > 0 && !IsAddProjectBusy;

    public bool CanFinishAddProject => NewFolder is { Git: FolderGit.Ready } folder && !IsAddProjectBusy && !IsAddProjectConfirming
        && (folder.Origin is not null || GitHubNotNowChosen) && NewProjectName.Trim().Length > 0;

    /// <summary>Why Add project is greyed out, said next to it.</summary>
    public string? AddProjectHint => NewFolder switch
    {
        null => "Choose the project's folder, or create a new one.",
        { Git: not FolderGit.Ready } => "The project needs a git repository with a first commit.",
        { Origin: null } when !GitHubNotNowChosen => "Create or connect the GitHub repository, or choose Not now (pull requests need GitHub).",
        _ when NewProjectName.Trim().Length == 0 => "Give the project a name.",
        _ => null,
    };

    [RelayCommand]
    private Task OpenConnectGitHub()
    {
        if (SelectedProject is not { } project || SelectedProjectGit is not { Git: FolderGit.Ready, Origin: null } git)
        {
            return Task.CompletedTask;
        }

        IsAddingProject = false;
        ResetGitHubChoices();
        NewFolder = git;
        NewProjectName = project.Name;
        IsConnectingGitHub = true;
        return AddProjectStepAsync(() => Task.CompletedTask); // looks again and asks gh who the owner is
    }

    [RelayCommand]
    private void CloseConnectGitHub()
    {
        IsConnectingGitHub = false;
        AddProjectConfirmText = null;
        _addProjectConfirmed = null;
    }

    /// <summary>Looks at the newly selected project's repository: whether Connect to GitHub is offered.</summary>
    private async Task CheckSelectedProjectGitAsync(ProjectViewModel? project)
    {
        SelectedProjectGit = null;
        IsConnectingGitHub = false;
        if (project is not { IsRegistered: true })
        {
            return;
        }

        try
        {
            var git = await InspectFolder(project.Path);
            if (SelectedProject == project)
            {
                SelectedProjectGit = git;
            }
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // not offered; the project's own problems are said elsewhere
        }
    }

    [RelayCommand]
    private void OpenAddProject()
    {
        IsConnectingGitHub = false;
        ResetGitHubChoices();
        NewFolder = null;
        NewProjectName = "";
        IsAddingProject = true;
        NotifyAddProject();
    }

    private void ResetGitHubChoices()
    {
        GitHubAccount = null;
        GitHubOwners.Clear();
        GitHubOwner = null;
        GitHubUrl = "";
        GitHubCreateChosen = true;
        GitHubConnectChosen = false;
        GitHubNotNowChosen = false;
        GitHubPrivate = true;
        AddProjectError = null;
        AddProjectConfirmText = null;
        _addProjectConfirmed = null;
    }

    [RelayCommand]
    private void CancelAddProject()
    {
        IsAddingProject = false;
        AddProjectConfirmText = null;
        _addProjectConfirmed = null;
    }

    /// <summary>The owner picked a folder: it is looked at (nothing changes in it yet).</summary>
    public Task ChooseNewFolderAsync(string folder) => AddProjectStepAsync(async () =>
    {
        var previous = NewFolder;
        NewFolder = await ProjectFolder.InspectAsync(folder);
        var name = Path.GetFileName(FolderRoot(NewFolder));
        if (NewProjectName.Trim().Length == 0 || previous is not null && NewProjectName == Path.GetFileName(FolderRoot(previous)))
        {
            NewProjectName = name;
        }
    });

    /// <summary>A new, empty folder named after the project, inside <paramref name="parent"/>.</summary>
    public Task CreateNewFolderAsync(string parent) => AddProjectStepAsync(async () =>
    {
        var name = NewProjectName.Trim();
        if (name.Length == 0)
        {
            throw new InvalidOperationException("Give the project a name first: the new folder is called after it.");
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
        {
            throw new InvalidOperationException($"\"{name}\" cannot be a folder name.");
        }

        var folder = Path.Combine(parent, name);
        if (Directory.Exists(folder) || File.Exists(folder))
        {
            throw new InvalidOperationException($"{folder} exists already. Choose it with Choose folder, or give the project another name.");
        }

        Directory.CreateDirectory(folder);
        NewFolder = await ProjectFolder.InspectAsync(folder);
    });

    [RelayCommand]
    private Task CreateRepository() => NewFolder is { } folder
        ? AddProjectStepAsync(() => ProjectFolder.InitAsync(folder.Folder))
        : Task.CompletedTask;

    [RelayCommand]
    private Task MakeFirstCommit() => NewFolder is { RepositoryRoot: { } root }
        ? AddProjectStepAsync(() => ProjectFolder.FirstCommitAsync(root, NewProjectName.Trim().Length > 0 ? NewProjectName.Trim() : Path.GetFileName(root)))
        : Task.CompletedTask;

    [RelayCommand]
    private void CreateOnGitHub()
    {
        if (NewFolder is not { RepositoryRoot: { } root } || GitHubOwner is not { } owner || GitHubAccount?.Account is not { } account)
        {
            return;
        }

        var name = GitHubRepositoryName.Trim();
        if (GitHubConnect.NameProblem(name) is { } problem)
        {
            AddProjectError = problem;
            return;
        }

        var visibility = GitHubPrivate ? "a private" : "a PUBLIC";
        var who = GitHubPrivate ? "only you and the people you invite" : "anyone on the internet";
        AskAddProject(
            $"Create {visibility} repository {owner}/{name} on GitHub (as {account}) and push this folder's commits to it? {char.ToUpper(who[0])}{who[1..]} will see them.",
            () => GitHub.CreateAsync(root, owner, name, GitHubPrivate));
    }

    [RelayCommand]
    private void ConnectGitHub()
    {
        if (NewFolder is not { RepositoryRoot: { } root })
        {
            return;
        }

        var url = GitHubUrl.Trim();
        if (ProjectFolder.GitHubName(url) is not { } name)
        {
            AddProjectError = "That is not the address of a GitHub repository (e.g. https://github.com/you/project).";
            return;
        }

        AskAddProject(
            $"Connect this folder to {name} on GitHub and push the commits it does not have yet? If {name} has commits of its own that are not in this folder, Galley stops and changes nothing.",
            () => GitHubConnect.ConnectAsync(root, url));
    }

    [RelayCommand]
    private async Task ConfirmAddProjectStep()
    {
        var step = _addProjectConfirmed;
        AddProjectConfirmText = null;
        _addProjectConfirmed = null;
        if (step is not null)
        {
            await AddProjectStepAsync(step);
        }
    }

    [RelayCommand]
    private void CancelAddProjectStep()
    {
        AddProjectConfirmText = null;
        _addProjectConfirmed = null;
    }

    [RelayCommand]
    private async Task FinishAddProject()
    {
        if (!CanFinishAddProject || NewFolder?.RepositoryRoot is not { } root)
        {
            return;
        }

        var error = await AddProjectAsync(root, NewProjectName.Trim());
        if (error is not null)
        {
            AddProjectError = error;
            return;
        }

        IsAddingProject = false;
        StatusText = $"{NewProjectName.Trim()} added.";
    }

    private void AskAddProject(string question, Func<Task> step)
    {
        AddProjectError = null;
        _addProjectConfirmed = step;
        AddProjectConfirmText = question;
    }

    /// <summary>One step at a time; what went wrong is said on the panel, and the folder is looked at again after every step.</summary>
    private async Task AddProjectStepAsync(Func<Task> step)
    {
        if (IsAddProjectBusy)
        {
            return;
        }

        IsAddProjectBusy = true;
        AddProjectError = null;
        try
        {
            await step();
            if (NewFolder is { } folder)
            {
                NewFolder = await ProjectFolder.InspectAsync(folder.Folder);
            }

            if (IsConnectingGitHub && NewFolder is { Origin: not null } connected)
            {
                SelectedProjectGit = connected;
                IsConnectingGitHub = false;
                StatusText = $"{NewProjectName} is connected to GitHub: {connected.GitHubRepository ?? connected.Origin}.";
                return;
            }

            if (ShowGitHubChoices && GitHubAccount is null or { Account: null } && NewFolder is { } ready)
            {
                await LoadGitHubAccountAsync(ready.Folder);
            }
        }
        catch (Exception e) when (e is GitException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            AddProjectError = e.Message;
        }
        finally
        {
            IsAddProjectBusy = false;
        }
    }

    /// <summary>Asks gh again (after the owner logged in, say).</summary>
    [RelayCommand]
    private Task RecheckGitHub() => NewFolder is { } folder ? AddProjectStepAsync(() => LoadGitHubAccountAsync(folder.Folder)) : Task.CompletedTask;

    private async Task LoadGitHubAccountAsync(string cwd)
    {
        GitHubAccount = null;
        var account = await GitHub.AccountAsync(cwd);
        GitHubOwners.Clear();
        if (account.Account is { } login)
        {
            GitHubOwners.Add(login);
            foreach (var org in account.Organizations)
            {
                GitHubOwners.Add(org);
            }
        }

        GitHubOwner = account.Account;
        GitHubAccount = account;
    }

    private static string FolderRoot(FolderInspection folder) =>
        Core.Projects.ProjectPaths.Normalize(folder.RepositoryRoot ?? folder.Folder);

    partial void OnNewFolderChanged(FolderInspection? value) => NotifyAddProject();
    partial void OnIsConnectingGitHubChanged(bool value) => OnPropertyChanged(nameof(CanOpenConnectGitHub));

    partial void OnSelectedProjectGitChanged(FolderInspection? value)
    {
        OnPropertyChanged(nameof(CanOpenConnectGitHub));
        OnPropertyChanged(nameof(SelectedOriginNote));
    }
    partial void OnGitHubAccountChanged(GitHubAccount? value) => NotifyAddProject();
    partial void OnGitHubOwnerChanged(string? value) => NotifyAddProject();
    partial void OnGitHubUrlChanged(string value) => NotifyAddProject();
    // One of the three; the choices sit in different panels, so they are kept apart here, not by a radio group.
    partial void OnGitHubNotNowChosenChanged(bool value) => Choose(value, () => { GitHubCreateChosen = false; GitHubConnectChosen = false; });
    partial void OnGitHubCreateChosenChanged(bool value) => Choose(value, () => { GitHubConnectChosen = false; GitHubNotNowChosen = false; });
    partial void OnGitHubConnectChosenChanged(bool value) => Choose(value, () => { GitHubCreateChosen = false; GitHubNotNowChosen = false; });

    private void Choose(bool chosen, Action others)
    {
        if (chosen)
        {
            others();
        }

        NotifyAddProject();
    }
    partial void OnIsAddProjectBusyChanged(bool value) => NotifyAddProject();
    partial void OnAddProjectErrorChanged(string? value) => OnPropertyChanged(nameof(HasAddProjectError));
    partial void OnAddProjectConfirmTextChanged(string? value) => NotifyAddProject();

    partial void OnNewProjectNameChanged(string value)
    {
        GitHubRepositoryName = string.Join("-", value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        NotifyAddProject();
    }

    private void NotifyAddProject()
    {
        foreach (var name in (string[])[
            nameof(HasNewFolder), nameof(IsAddProjectConfirming), nameof(NewFolderText), nameof(NewGitText), nameof(NewFolderInsideText),
            nameof(CanCreateRepository), nameof(CanMakeFirstCommit), nameof(ShowFirstCommit), nameof(NewFilesText), nameof(NewIdentityProblem),
            nameof(NewGitHubText), nameof(ShowGitHubChoices), nameof(GitHubAccountText), nameof(HasGitHubProblem), nameof(CanCreateOnGitHub),
            nameof(CanConnectGitHub), nameof(CanFinishAddProject), nameof(AddProjectHint)])
        {
            OnPropertyChanged(name);
        }
    }
}
