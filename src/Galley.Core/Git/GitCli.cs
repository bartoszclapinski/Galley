using System.Diagnostics;
using System.Text;

namespace Galley.Core.Git;

public sealed class GitException(string message) : Exception(message);

/// <summary>Runs command-line tools (git, gh) and captures their output as UTF-8.</summary>
public static class ProcessRunner
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// How long a git or gh command may take. One that takes longer is stuck (a dead connection, a credential
    /// helper waiting for an answer): it is stopped and reported as failed, instead of holding a run or the app.
    /// </summary>
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The exit code reported for a command that was stopped because it did not finish in time.</summary>
    public const int TimedOut = -1;

    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string fileName, string workingDirectory, IEnumerable<string> args, string? stdin = null, TimeSpan? timeout = null)
    {
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            // Always our own stdin (closed when there is nothing to send): a child must never inherit the
            // parent's stdin, which may be a protocol pipe (e.g. galley mcp) that git would wait on.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // Nobody is there to answer a question: a command that would ask for a password or a choice fails instead.
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GCM_INTERACTIVE"] = "Never";
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        // Some of git's answers are read as text ("3 files changed", "not found"): they come in English whatever
        // language git is set to, and file names come as they are, not quoted and escaped.
        info.Environment["LC_ALL"] = "C";
        info.Environment["GIT_CONFIG_COUNT"] = "1";
        info.Environment["GIT_CONFIG_KEY_0"] = "core.quotePath";
        info.Environment["GIT_CONFIG_VALUE_0"] = "false";
        var arguments = args.ToList();
        foreach (var arg in arguments)
        {
            info.ArgumentList.Add(arg);
        }

        if (!Directory.Exists(workingDirectory))
        {
            throw new GitException($"Directory does not exist: {workingDirectory}");
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new GitException($"Could not start {fileName}.");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new GitException($"Could not start {fileName}: {e.Message}");
        }

        using var _ = process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin);
            }

            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It exited before reading its input (gh not logged in, say): what it wrote to stderr is the error, below.
        }

        var allowed = timeout ?? Timeout;
        using var limit = new CancellationTokenSource(allowed);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // it ended just now
            }

            return (TimedOut, "", $"{fileName} {string.Join(' ', arguments.Take(3))} did not finish in {allowed.TotalSeconds:0} seconds and was stopped.");
        }

        return (process.ExitCode, (await stdout).Trim(), await stderr);
    }
}

/// <summary>Runs git commands. Thin on purpose: every git call in Galley goes through here.</summary>
public static class GitCli
{
    public static async Task<string> RunAsync(string workingDirectory, params string[] args)
    {
        var (exitCode, stdout, stderr) = await TryRunAsync(workingDirectory, args);
        return exitCode == 0
            ? stdout
            : throw new GitException($"git {string.Join(' ', args)} failed ({exitCode}): {stderr.Trim()}");
    }

    public static Task<(int ExitCode, string Stdout, string Stderr)> TryRunAsync(string workingDirectory, params string[] args) =>
        ProcessRunner.RunAsync("git", workingDirectory, args);
}
