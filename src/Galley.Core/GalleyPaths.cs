namespace Galley.Core;

/// <summary>Where Galley keeps its data. Shared by the CLI and the desktop app.</summary>
public static class GalleyPaths
{
    /// <summary>GALLEY_HOME, or ~/.galley.</summary>
    public static string Home =>
        Environment.GetEnvironmentVariable("GALLEY_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".galley");

    public static string EventLog => Path.Combine(Home, "galley.sqlite");

    /// <summary>Projects and settings.</summary>
    public static string Config => Path.Combine(Home, "projects.json");

    /// <summary>Run worktrees live here, outside the projects: worktrees/&lt;repo&gt;/&lt;run-id&gt;.</summary>
    public static string Worktrees => Path.Combine(Home, "worktrees");
}
