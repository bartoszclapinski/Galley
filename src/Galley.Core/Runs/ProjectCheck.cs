using System.Diagnostics;
using System.Text;
using Galley.Core.Events;

namespace Galley.Core.Runs;

/// <summary>Runs a project's check command (its tests, a build, a linter) in a run's worktree.</summary>
public interface ICheckRunner
{
    Task<CheckFinished> RunAsync(string runId, string command, string workingDirectory, CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs the check through the system shell (cmd on Windows, sh elsewhere), so the command is written
/// the way the owner would type it. Deterministic: a script decides, not a model.
/// </summary>
public sealed class ShellCheckRunner(TimeSpan? timeout = null) : ICheckRunner
{
    private const int OutputLines = 60;
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(15);

    public async Task<CheckFinished> RunAsync(string runId, string command, string workingDirectory, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows())
        {
            info.FileName = "cmd.exe";
            info.Arguments = $"/d /s /c \"{command}\""; // cmd's own quoting: /s strips exactly the outer quotes
        }
        else
        {
            info.FileName = "/bin/sh";
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(command);
        }

        var output = new Queue<string>();
        void Add(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (output)
            {
                output.Enqueue(line);
                if (output.Count > OutputLines)
                {
                    output.Dequeue();
                }
            }
        }

        string Tail()
        {
            lock (output)
            {
                return string.Join("\n", output).Trim();
            }
        }

        var clock = Stopwatch.StartNew();
        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => Add(e.Data);
        process.ErrorDataReceived += (_, e) => Add(e.Data);
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new CheckFinished { RunId = runId, Command = command, Passed = false, Output = $"Could not start the check: {e.Message}" };
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
            process.WaitForExit(); // drains the redirected output
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // already exited
            }

            var timedOut = !cancellationToken.IsCancellationRequested;
            return new CheckFinished
            {
                RunId = runId,
                Command = command,
                Passed = false,
                TimedOut = timedOut,
                DurationMs = clock.ElapsedMilliseconds,
                Output = Join(Tail(), timedOut ? $"The check did not finish within {_timeout.TotalMinutes:0} minutes." : "The check was stopped."),
            };
        }

        return new CheckFinished
        {
            RunId = runId,
            Command = command,
            Passed = process.ExitCode == 0,
            ExitCode = process.ExitCode,
            DurationMs = clock.ElapsedMilliseconds,
            Output = Tail(),
        };
    }

    private static string Join(string output, string note) => output.Length == 0 ? note : output + "\n" + note;
}
