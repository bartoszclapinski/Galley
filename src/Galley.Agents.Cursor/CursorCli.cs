using System.Text.RegularExpressions;

namespace Galley.Agents.Cursor;

/// <summary>How to start the Cursor CLI: a program and the arguments that come before Galley's own.</summary>
public sealed record CursorCommand(string FileName, IReadOnlyList<string> Prefix);

/// <summary>
/// Finds the Cursor CLI. On Windows its launcher (agent.cmd → PowerShell → node.exe index.js) would put
/// two shells between Galley and the agent, so Galley starts the bundled node.exe with index.js of the
/// newest installed version directly, as the launcher itself does. Elsewhere the launcher is started as is.
/// </summary>
public static partial class CursorCli
{
    public static CursorCommand Locate(string executable)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new CursorCommand(executable, []);
        }

        foreach (var directory in CandidateDirectories(executable))
        {
            if (NewestVersion(directory) is { } version
                && File.Exists(Path.Combine(version, "node.exe"))
                && File.Exists(Path.Combine(version, "index.js")))
            {
                return new CursorCommand(Path.Combine(version, "node.exe"), [Path.Combine(version, "index.js")]);
            }
        }

        // Not a Cursor install we recognise: start what was configured and let the start error explain.
        return new CursorCommand(executable, []);
    }

    /// <summary>Where the Cursor CLI keeps its own record of the sessions run in a directory (~/.cursor/projects/&lt;name&gt;).</summary>
    public static string SessionRecords(string workingDirectory, string? userHome = null) => Workspace.CursorProjectDirectory(workingDirectory, userHome);

    /// <summary>The models this Cursor account offers, as the CLI prints them ("id - Name" lines); null when it cannot be asked.</summary>
    public static async Task<string?> ListModelsAsync(string executable, CancellationToken cancellationToken = default)
    {
        var command = Locate(executable);
        var info = new System.Diagnostics.ProcessStartInfo(command.FileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = false, // not read here: redirected and unread it could fill its pipe and hold the listing up
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var argument in (string[])[.. command.Prefix, "--list-models"])
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            using var process = System.Diagnostics.Process.Start(info);
            if (process is null)
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                return process.ExitCode == 0 ? output : null;
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null; // Cursor is not installed: the list stays as it was
        }
    }

    /// <summary>The configured directory or launcher's directory, else every PATH entry with a Cursor launcher.</summary>
    private static IEnumerable<string> CandidateDirectories(string executable)
    {
        if (Directory.Exists(executable))
        {
            yield return executable;
            yield break;
        }

        if (Path.IsPathRooted(executable) || executable.Contains(Path.DirectorySeparatorChar) || executable.Contains('/'))
        {
            if (Path.GetDirectoryName(Path.GetFullPath(executable)) is { } parent)
            {
                yield return parent;
            }

            yield break;
        }

        // Only Cursor's own names may fall back to its other launcher; any other name must exist as given.
        var names = executable is "agent" or "cursor-agent"
            ? new[] { "agent.cmd", "agent.ps1", "cursor-agent.cmd", "cursor-agent.ps1" }
            : [executable + ".cmd", executable + ".ps1"];
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            // A "versions" directory tells Cursor's launcher apart from other programs called "agent".
            if (names.Any(n => File.Exists(Path.Combine(entry, n))) && Directory.Exists(Path.Combine(entry, "versions")))
            {
                yield return entry;
            }
        }
    }

    /// <summary>The newest version directory, named like "2026.11.19-f005e9d" (optionally with a build time).</summary>
    internal static string? NewestVersion(string installDirectory)
    {
        var versions = Path.Combine(installDirectory, "versions");
        if (!Directory.Exists(versions))
        {
            return null;
        }

        return Directory.EnumerateDirectories(versions)
            .Select(path => (Path: path, Key: VersionKey(Path.GetFileName(path))))
            .Where(v => v.Key is not null)
            .OrderByDescending(v => v.Key, StringComparer.Ordinal)
            .Select(v => v.Path)
            .FirstOrDefault();
    }

    /// <summary>A sortable key ("20261119-000000") or null for directories that are not versions (staged, previous).</summary>
    private static string? VersionKey(string name)
    {
        var match = VersionName().Match(name);
        if (!match.Success)
        {
            return null;
        }

        var date = $"{match.Groups[1].Value}{int.Parse(match.Groups[2].Value):00}{int.Parse(match.Groups[3].Value):00}";
        var time = match.Groups[4].Success ? match.Groups[4].Value.Replace("-", "") : "000000";
        return $"{date}-{time}";
    }

    [GeneratedRegex(@"^(\d{4})\.(\d{1,2})\.(\d{1,2})(?:-(\d{2}-\d{2}-\d{2}))?-[a-f0-9]+$")]
    private static partial Regex VersionName();
}
