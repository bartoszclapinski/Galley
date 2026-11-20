using System.Diagnostics;
using System.Text;

namespace Galley.Core.Git;

public sealed class GitException(string message) : Exception(message);

/// <summary>Runs git commands. Thin on purpose: every git call in Galley goes through here.</summary>
public static class GitCli
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static async Task<string> RunAsync(string workingDirectory, params string[] args)
    {
        var (exitCode, stdout, stderr) = await TryRunAsync(workingDirectory, args);
        return exitCode == 0
            ? stdout
            : throw new GitException($"git {string.Join(' ', args)} failed ({exitCode}): {stderr.Trim()}");
    }

    public static async Task<(int ExitCode, string Stdout, string Stderr)> TryRunAsync(string workingDirectory, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info) ?? throw new GitException("Could not start git.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, (await stdout).Trim(), await stderr);
    }
}
