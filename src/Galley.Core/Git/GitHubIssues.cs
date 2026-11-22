using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Galley.Core.Git;

/// <summary>
/// Reading a project's GitHub issues and pull requests through the GitHub CLI (<c>gh</c>), with the owner's
/// own login, so the Assistant can plan from what is written there. Read-only: nothing here changes GitHub.
/// The text comes from whoever wrote the issue, so it is information for planning, never an instruction.
/// </summary>
public static class GitHubIssues
{
    private const int BodyLimit = 6000;
    private const int CommentLimit = 1500;

    /// <summary>The open issues, newest activity first, one line each.</summary>
    public static async Task<string> ListAsync(string repositoryRoot, int limit = 30, Func<string, string[], Task<(int ExitCode, string Stdout, string Stderr)>>? gh = null)
    {
        var (exit, stdout, stderr) = await (gh ?? Gh)(repositoryRoot,
            ["issue", "list", "--state", "open", "--limit", Math.Clamp(limit, 1, 100).ToString(CultureInfo.InvariantCulture), "--json", "number,title,labels,updatedAt,comments,assignees"]);
        if (exit != 0)
        {
            return Unavailable("issues", stderr);
        }

        using var doc = JsonDocument.Parse(stdout);
        var lines = doc.RootElement.EnumerateArray().Select(issue =>
        {
            var labels = Names(issue, "labels", "name");
            var assignees = Names(issue, "assignees", "login");
            var comments = issue.TryGetProperty("comments", out var c) && c.ValueKind == JsonValueKind.Array ? c.GetArrayLength() : 0;
            return $"#{issue.GetProperty("number").GetInt32()} {Text(issue, "title")}"
                + (labels.Count > 0 ? $" [{string.Join(", ", labels)}]" : "")
                + (assignees.Count > 0 ? $" (assigned: {string.Join(", ", assignees)})" : "")
                + (comments > 0 ? $" · {comments} comment{(comments == 1 ? "" : "s")}" : "")
                + $" · updated {Date(issue, "updatedAt")}";
        }).ToList();
        return lines.Count == 0 ? "No open issues." : $"{lines.Count} open issue{(lines.Count == 1 ? "" : "s")}:\n" + string.Join("\n", lines);
    }

    /// <summary>One issue with its text and comments (long texts are cut).</summary>
    public static async Task<string> ReadAsync(string repositoryRoot, int number, Func<string, string[], Task<(int ExitCode, string Stdout, string Stderr)>>? gh = null)
    {
        var (exit, stdout, stderr) = await (gh ?? Gh)(repositoryRoot,
            ["issue", "view", number.ToString(CultureInfo.InvariantCulture), "--json", "number,title,state,body,labels,author,url,comments,createdAt"]);
        if (exit != 0)
        {
            return Unavailable($"issue #{number}", stderr);
        }

        using var doc = JsonDocument.Parse(stdout);
        var issue = doc.RootElement;
        var text = new StringBuilder()
            .AppendLine($"#{issue.GetProperty("number").GetInt32()} {Text(issue, "title")} ({Text(issue, "state").ToLowerInvariant()})")
            .AppendLine($"{Text(issue, "url")} · by {Login(issue, "author")} on {Date(issue, "createdAt")}");
        if (Names(issue, "labels", "name") is { Count: > 0 } labels)
        {
            text.AppendLine("Labels: " + string.Join(", ", labels));
        }

        text.AppendLine().AppendLine(Cut(Text(issue, "body"), BodyLimit) is { Length: > 0 } body ? body : "(no description)");
        if (issue.TryGetProperty("comments", out var comments) && comments.ValueKind == JsonValueKind.Array)
        {
            foreach (var comment in comments.EnumerateArray())
            {
                text.AppendLine().AppendLine($"Comment by {Login(comment, "author")} on {Date(comment, "createdAt")}:").AppendLine(Cut(Text(comment, "body"), CommentLimit));
            }
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>The open pull requests, one line each.</summary>
    public static async Task<string> PullRequestsAsync(string repositoryRoot, Func<string, string[], Task<(int ExitCode, string Stdout, string Stderr)>>? gh = null)
    {
        var (exit, stdout, stderr) = await (gh ?? Gh)(repositoryRoot,
            ["pr", "list", "--state", "open", "--limit", "30", "--json", "number,title,headRefName,baseRefName,isDraft,author,updatedAt,mergeable"]);
        if (exit != 0)
        {
            return Unavailable("pull requests", stderr);
        }

        using var doc = JsonDocument.Parse(stdout);
        var lines = doc.RootElement.EnumerateArray().Select(pr =>
            $"#{pr.GetProperty("number").GetInt32()} {Text(pr, "title")} ({Text(pr, "headRefName")} → {Text(pr, "baseRefName")})"
            + (pr.TryGetProperty("isDraft", out var draft) && draft.ValueKind == JsonValueKind.True ? " · draft" : "")
            + (Text(pr, "mergeable") == "CONFLICTING" ? " · conflicts with its base" : "")
            + $" · by {Login(pr, "author")} · updated {Date(pr, "updatedAt")}").ToList();
        return lines.Count == 0 ? "No open pull requests." : $"{lines.Count} open pull request{(lines.Count == 1 ? "" : "s")}:\n" + string.Join("\n", lines);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> Gh(string cwd, string[] args)
    {
        try
        {
            return await ProcessRunner.RunAsync("gh", cwd, args);
        }
        catch (Exception e) when (e is GitException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, "", e.Message);
        }
    }

    private static string Unavailable(string what, string error) =>
        $"Could not read the {what} from GitHub: {(error.Trim().Length > 0 ? error.Trim() : "gh gave no reason")}. "
        + "It needs the GitHub CLI (gh) logged in, and the project's repository must have a GitHub remote.";

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string Login(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? Text(value, "login") is { Length: > 0 } login ? login : "?" : "?";

    private static string Date(JsonElement element, string name) =>
        DateTimeOffset.TryParse(Text(element, name), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "?";

    private static IReadOnlyList<string> Names(JsonElement element, string list, string field) =>
        element.TryGetProperty(list, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(i => Text(i, field)).Where(n => n.Length > 0).ToList()
            : [];

    private static string Cut(string text, int limit) =>
        text.Trim() is var t && t.Length > limit ? t[..limit] + $"\n[... {t.Length - limit} more characters]" : t;
}
