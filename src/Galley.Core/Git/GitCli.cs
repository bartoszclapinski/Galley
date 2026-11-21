using System.Diagnostics;
using System.Text;

namespace Galley.Core.Git;

public sealed class GitException(string message) : Exception(message);

/// <summary>Runs command-line tools (git, gh) and captures their output as UTF-8.</summary>
public static class ProcessRunner
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string fileName, string workingDirectory, IEnumerable<string> args, string? stdin = null)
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
        foreach (var arg in args)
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
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin);
        }

        process.StandardInput.Close();

        await process.WaitForExitAsync();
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
