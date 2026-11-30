using System.Runtime.CompilerServices;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Runs;
using Galley.Core.Skills;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Runs;

public sealed class SkillsTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("galley-skills-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new DirectoryInfo(_home).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.Attributes = FileAttributes.Normal;
        }

        Directory.Delete(_home, recursive: true);
    }

    private string Write(string path, string text)
    {
        var full = Path.Combine(_home, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    private void Tdd() => Write("skills/tdd/SKILL.md", "---\nname: tdd\ndescription: For changes of behavior\n---\nTest first.");

    [Theory]
    [InlineData("---\nname: x\ndescription: Plain: with a colon\n---\nbody", "Plain: with a colon")]
    [InlineData("---\r\ndescription: \"Quoted\"\r\n---\r\n", "Quoted")]
    [InlineData("\uFEFF---\ndescription: >-\n  Over two\n  lines\nname: x\n---\n", "Over two lines")]
    [InlineData("---\nname: x\n---\ndescription: in the body", "")]
    [InlineData("no front matter", "")]
    [InlineData("---\ndescription: not closed", "")]
    [InlineData("", "")]
    [InlineData("---\n---", "")]
    public void Reads_the_description(string markdown, string expected) => Assert.Equal(expected, SkillLibrary.Description(markdown));

    [Fact]
    public void Lists_the_skills_and_says_what_is_wrong_with_one()
    {
        Assert.Empty(SkillLibrary.Load(_home));
        Tdd();
        Write("skills/bare/notes.txt", "");
        Write("skills/two words/SKILL.md", "---\ndescription: d\n---");
        Write("skills/vague/SKILL.md", "just text");
        Write("skills/big/SKILL.md", "---\ndescription: d\n---\n" + new string('x', (int)SkillLibrary.MaxBytes));

        var skills = SkillLibrary.Load(_home);

        Assert.Equal(["bare", "big", "tdd", "two words", "vague"], skills.Select(s => s.Name));
        Assert.Equal(["tdd"], skills.Where(s => s.IsUsable).Select(s => s.Name));
        Assert.Contains("too big", skills[1].Problem);
        var (found, missing) = SkillLibrary.Pick(skills, ["TDD", "vague", "gone"]);
        Assert.Equal("tdd", Assert.Single(found).Name);
        Assert.Equal(["vague", "gone"], missing);
    }

    [Fact]
    public void Put_copies_the_files_with_a_version_that_follows_their_content_and_Remove_leaves_nothing()
    {
        Tdd();
        File.SetAttributes(Write("skills/tdd/scripts/run.ps1", "echo"), FileAttributes.ReadOnly);
        Write("skills/tdd/.git/config", "not copied");
        var worktree = Directory.CreateDirectory(Path.Combine(_home, "w")).FullName;

        var first = Assert.Single(RunSkills.Put(worktree, SkillLibrary.Load(_home)));
        Assert.True(File.Exists(Path.Combine(worktree, ".galley-skills", "tdd", "scripts", "run.ps1")));
        Assert.False(Directory.Exists(Path.Combine(worktree, ".galley-skills", "tdd", ".git")));

        // A killed run left its copies: the next one replaces them.
        Assert.Equal(first, Assert.Single(RunSkills.Put(worktree, SkillLibrary.Load(_home))));
        Write("skills/tdd/SKILL.md", "---\ndescription: d\n---\nchanged");
        Assert.NotEqual(first, Assert.Single(RunSkills.Put(worktree, SkillLibrary.Load(_home))));
        Assert.Empty(RunSkills.Put(worktree, []));
        Assert.Empty(Directory.EnumerateFileSystemEntries(worktree));
    }

    [Fact]
    public void A_folder_of_the_projects_own_is_never_replaced()
    {
        Tdd();
        var own = Write("w/.galley-skills/mine.txt", "mine");
        Assert.Throws<IOException>(() => RunSkills.Put(Path.Combine(_home, "w"), SkillLibrary.Load(_home)));
        Assert.Empty(RunSkills.Put(Path.Combine(_home, "w"), []));
        Assert.True(File.Exists(own));
    }

    [Theory]
    [InlineData("""{"file_path":"C:\\w\\.galley-skills\\tdd\\SKILL.md"}""", true)]
    [InlineData("""{"command":"cat .galley-skills/tdd/SKILL.md"}""", true)]
    [InlineData("""{"file_path":".galley-skills/tdd-more/SKILL.md"}""", false)]
    [InlineData("""{"pattern":".galley-skills/*"}""", false)]
    public void Tells_which_tool_call_opened_a_skill(string input, bool opened) => Assert.Equal(opened, RunSkills.Opens(input, "tdd"));

    /// <summary>With real git: the agent has the skill while it works, and nothing of it reaches the commit, the check or the review.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_agent_gets_the_skills_and_none_of_it_is_committed(bool agentCrashes)
    {
        Tdd();
        var repo = Directory.CreateDirectory(Path.Combine(_home, "repo")).FullName;
        await GitCli.RunAsync(repo, "init", "-q", "-b", "main");
        Write("repo/a.txt", "a");
        await GitCli.RunAsync(repo, "add", "-A");
        await GitCli.RunAsync(repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "a");
        var adapter = new SkillAdapter(agentCrashes);
        var check = new SeesSkills();
        var log = await SqliteEventLog.OpenAsync(Path.Combine(_home, "galley.sqlite"));
        var coordinator = new RunCoordinator(log, adapter, new GitWorktrees(Path.Combine(_home, "worktrees")), _home, checks: check);
        var ticket = new Ticket { Id = "T-1", Title = "t", Intent = ["x"], Body = "b" };

        var events = new List<RunEvent>();
        await foreach (var stored in coordinator.RunAsync(ticket, new RunSettings { WorkingDirectory = repo, Check = "check", Skills = SkillLibrary.Load(_home) }))
        {
            events.Add(stored.Event);
        }

        var created = events.OfType<WorktreeCreated>().Single();
        Assert.Equal("tdd", Assert.Single(created.Skills).Name);
        Assert.Contains("- .galley-skills/tdd/SKILL.md: For changes of behavior", adapter.Prompt);
        Assert.True(adapter.SawSkill);
        Assert.Equal("", adapter.Status); // git does not see them even while they are there
        Assert.False(check.Saw);
        Assert.Equal(agentCrashes ? RunOutcome.Failed : RunOutcome.Completed, events.OfType<RunFinished>().Single().Outcome);
        Assert.Single(events.OfType<ChangesCommitted>());
        Assert.Equal("a.txt\nwork.txt", (await GitCli.RunAsync(created.Path, "ls-tree", "-r", "--name-only", "HEAD")).Replace("\r\n", "\n").Trim());
        Assert.False(Directory.Exists(Path.Combine(created.Path, ".galley-skills")));
    }

    private sealed class SkillAdapter(bool crashes) : IAgentAdapter
    {
        public string Name => "fake";
        public string Prompt = "";
        public string Status = "?";
        public bool SawSkill;

        public async IAsyncEnumerable<RunEvent> RunAsync(AgentRunRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Prompt = request.Prompt;
            SawSkill = File.Exists(Path.Combine(request.WorkingDirectory, ".galley-skills", "tdd", "SKILL.md"));
            Status = await GitCli.RunAsync(request.WorkingDirectory, "status", "--porcelain");
            File.WriteAllText(Path.Combine(request.WorkingDirectory, "work.txt"), "w");
            File.Delete(Path.Combine(request.WorkingDirectory, ".galley-skills", ".gitignore")); // even when it meddles
            if (crashes)
            {
                throw new InvalidOperationException("boom");
            }

            yield return new RunFinished { RunId = request.RunId, Outcome = RunOutcome.Completed };
        }
    }

    private sealed class SeesSkills : ICheckRunner
    {
        public bool Saw;

        public Task<CheckFinished> RunAsync(string runId, string command, string workingDirectory, CancellationToken cancellationToken = default)
        {
            Saw = Directory.Exists(Path.Combine(workingDirectory, ".galley-skills"));
            return Task.FromResult(new CheckFinished { RunId = runId, Command = command, Passed = true, Output = "" });
        }
    }
}
