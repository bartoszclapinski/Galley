using Galley.Core.Git;

namespace Galley.Core.Tests.Git;

public sealed class GitHubIssuesTests
{
    private static Func<string, string[], Task<(int, string, string)>> Gh(string json, List<string[]>? calls = null) => (_, args) =>
    {
        calls?.Add(args);
        return Task.FromResult((0, json, ""));
    };

    [Fact]
    public async Task Open_issues_are_listed_one_line_each()
    {
        var calls = new List<string[]>();
        const string json = """
            [{"number":15,"title":"Smaller installer","labels":[{"name":"enhancement"}],"assignees":[],"comments":[{"body":"x"},{"body":"y"}],"updatedAt":"2026-11-20T10:00:00Z"},
             {"number":12,"title":"Global hotkey","labels":[],"assignees":[{"login":"me"}],"comments":[],"updatedAt":"2026-11-01T08:00:00Z"}]
            """;

        var text = await GitHubIssues.ListAsync("/repo", 30, Gh(json, calls));

        Assert.Equal("2 open issues:\n#15 Smaller installer [enhancement] · 2 comments · updated 2026-11-20\n#12 Global hotkey (assigned: me) · updated 2026-11-01", text);
        Assert.Equal(["issue", "list", "--state", "open"], calls.Single().Take(4)); // only reads
        Assert.Equal("No open issues.", await GitHubIssues.ListAsync("/repo", 30, Gh("[]")));
    }

    [Fact]
    public async Task One_issue_comes_with_its_text_and_comments_cut_when_long()
    {
        var body = new string('b', 7000);
        var json = $$"""
            {"number":15,"title":"Smaller installer","state":"OPEN","url":"https://github.com/o/r/issues/15","author":{"login":"ann"},"createdAt":"2026-11-10T09:00:00Z",
             "labels":[{"name":"enhancement"}],"body":"{{body}}","comments":[{"author":{"login":"bob"},"createdAt":"2026-11-11T09:00:00Z","body":"Try 7z."}]}
            """;

        var text = await GitHubIssues.ReadAsync("/repo", 15, Gh(json));

        Assert.StartsWith("#15 Smaller installer (open)\nhttps://github.com/o/r/issues/15 · by ann on 2026-11-10", text.ReplaceLineEndings("\n"));
        Assert.Contains("Labels: enhancement", text);
        Assert.Contains("[... 1000 more characters]", text);
        Assert.Contains("Comment by bob on 2026-11-11:", text);
        Assert.EndsWith("Try 7z.", text);
    }

    [Fact]
    public async Task Without_gh_or_a_remote_the_answer_says_what_is_needed_instead_of_failing()
    {
        var text = await GitHubIssues.ListAsync("/repo", 30, (_, _) => Task.FromResult((1, "", "no git remotes found")));

        Assert.Contains("Could not read the issues from GitHub: no git remotes found.", text);
        Assert.Contains("GitHub CLI (gh) logged in", text);
    }

    [Fact]
    public async Task Open_pull_requests_show_their_branches_and_conflicts()
    {
        const string json = """
            [{"number":7,"title":"Add export","headRefName":"galley/T-001","baseRefName":"main","isDraft":false,"mergeable":"CONFLICTING","author":{"login":"me"},"updatedAt":"2026-11-22T10:00:00Z"}]
            """;

        Assert.Equal("1 open pull request:\n#7 Add export (galley/T-001 → main) · conflicts with its base · by me · updated 2026-11-22",
            await GitHubIssues.PullRequestsAsync("/repo", Gh(json)));
    }
}
