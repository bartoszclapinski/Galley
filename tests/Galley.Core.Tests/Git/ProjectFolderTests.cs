using Galley.Core.Git;

namespace Galley.Core.Tests.Git;

/// <summary>Uses real git on throwaway folders in the temp directory.</summary>
public sealed class ProjectFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "galley-folder-tests", Guid.NewGuid().ToString("N"));

    public ProjectFolderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal); // git marks objects read-only
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Folder(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static Task<string> Git(string dir, params string[] args) => GitCli.RunAsync(dir, args);

    /// <summary>The test machine's global identity must not decide the outcome (CI has none).</summary>
    private static async Task Identity(string repo, string name = "Owner", string email = "owner@example.com")
    {
        await Git(repo, "config", "user.name", name);
        await Git(repo, "config", "user.email", email);
    }

    [Fact]
    public async Task A_plain_folder_becomes_a_repository_and_its_files_go_into_the_first_commit()
    {
        var folder = Folder("Markdock");
        await File.WriteAllTextAsync(Path.Combine(folder, "CLAUDE.md"), "# brief\n");
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "secret.txt\n");
        await File.WriteAllTextAsync(Path.Combine(folder, "secret.txt"), "token\n");

        Assert.Equal(FolderGit.NotRepository, (await ProjectFolder.InspectAsync(folder)).Git);

        await ProjectFolder.InitAsync(folder);
        await Identity(folder);
        var before = await ProjectFolder.InspectAsync(folder);
        Assert.Equal(FolderGit.NoCommit, before.Git);
        Assert.False(before.InsideOtherRepository);
        Assert.Equal([".gitignore", "CLAUDE.md"], before.FilesToCommit); // what the owner sees before the click; the ignored file is not there
        Assert.Equal("Owner <owner@example.com>", before.Identity);

        var commit = await ProjectFolder.FirstCommitAsync(folder, "Markdock");

        Assert.Equal(commit, await Git(folder, "rev-parse", "HEAD"));
        Assert.Equal("main", await Git(folder, "branch", "--show-current"));
        Assert.Equal(".gitignore\nCLAUDE.md", await Git(folder, "ls-files"));
        Assert.Equal("Owner", await Git(folder, "log", "-1", "--format=%an"));
        Assert.Equal(FolderGit.Ready, (await ProjectFolder.InspectAsync(folder)).Git);
        await Assert.ThrowsAsync<GitException>(() => ProjectFolder.FirstCommitAsync(folder, "Markdock")); // only once
        await Assert.ThrowsAsync<GitException>(() => ProjectFolder.InitAsync(folder));
    }

    [Fact]
    public async Task An_empty_folder_gets_a_readme_with_the_projects_name()
    {
        var folder = Folder("empty");
        await ProjectFolder.InitAsync(folder);
        await Identity(folder);

        await ProjectFolder.FirstCommitAsync(folder, "New Thing");

        Assert.Equal("README.md", await Git(folder, "ls-files"));
        Assert.Equal("# New Thing\n", await File.ReadAllTextAsync(Path.Combine(folder, "README.md")));
    }

    [Fact]
    public async Task Without_a_git_identity_the_first_commit_is_refused_and_says_how_to_set_one()
    {
        var folder = Folder("anonymous");
        await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "a\n");
        await ProjectFolder.InitAsync(folder);
        await Identity(folder, name: "", email: "");

        Assert.Null((await ProjectFolder.InspectAsync(folder)).Identity);
        var refused = await Assert.ThrowsAsync<GitException>(() => ProjectFolder.FirstCommitAsync(folder, "anonymous"));
        Assert.Contains("git config --global user.name", refused.Message);
        Assert.Equal(FolderGit.NoCommit, (await ProjectFolder.InspectAsync(folder)).Git); // nothing was committed
    }

    [Fact]
    public async Task A_folder_inside_another_repository_says_so_and_names_that_repository()
    {
        var outer = Folder("outer");
        await Git(outer, "init", "--quiet", "-b", "main");
        await Identity(outer);
        await File.WriteAllTextAsync(Path.Combine(outer, "x.txt"), "x\n");
        await Git(outer, "add", "--all");
        await Git(outer, "commit", "--quiet", "-m", "x");
        await Git(outer, "remote", "add", "origin", "git@github.com:someone/outer.git");
        var inner = Path.Combine(outer, "sub");
        Directory.CreateDirectory(inner);

        var inspection = await ProjectFolder.InspectAsync(inner);

        Assert.Equal(FolderGit.Ready, inspection.Git);
        Assert.True(inspection.InsideOtherRepository);
        Assert.Equal(Path.GetFullPath(outer), inspection.RepositoryRoot);
        Assert.Equal("someone/outer", inspection.GitHubRepository);
        Assert.False((await ProjectFolder.InspectAsync(outer)).InsideOtherRepository);
    }

    [Theory]
    [InlineData("https://github.com/bob/markdock.git", "bob/markdock")]
    [InlineData("https://github.com/bob/markdock", "bob/markdock")]
    [InlineData("https://bob@github.com/bob/mark.dock/", "bob/mark.dock")]
    [InlineData("git@github.com:my-org/notes.git", "my-org/notes")]
    [InlineData("ssh://git@github.com/my-org/notes.git", "my-org/notes")]
    [InlineData("https://gitlab.com/bob/markdock.git", null)]
    [InlineData("https://github.com/bob", null)]
    [InlineData(@"F:\repos\bare.git", null)]
    public void Tells_a_GitHub_origin_from_any_other(string url, string? expected) =>
        Assert.Equal(expected, ProjectFolder.GitHubName(url));
}
