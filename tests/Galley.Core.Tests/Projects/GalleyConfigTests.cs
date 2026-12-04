using Galley.Core.Projects;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Projects;

public sealed class GalleyConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "galley-config-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task Keys_galley_does_not_know_are_named_and_kept_when_the_file_is_saved()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "projects.json");
        await File.WriteAllTextAsync(path, """{"daily_budget": 5, "projects": [{"path": "C:\\repo", "chek": "npm test"}]}""");

        var config = await GalleyConfig.LoadAsync(path);
        Assert.Equal(0m, config.DailyBudgetUsd); // the mistyped key set nothing
        Assert.Contains("daily_budget", config.UnknownKeyNote);
        Assert.Contains("chek (project repo)", config.UnknownKeyNote);

        await (config with { DailyBudgetUsd = 7m }).SaveAsync(path);
        var saved = await File.ReadAllTextAsync(path);
        Assert.Contains("\"daily_budget\": 5", saved); // still there for the owner to correct
        Assert.Contains("\"chek\": \"npm test\"", saved);
        Assert.Null((await GalleyConfig.LoadAsync(Path.Combine(_dir, "none.json"))).UnknownKeyNote);
    }

    [Fact]
    public async Task Missing_file_means_defaults()
    {
        var config = await GalleyConfig.LoadAsync(Path.Combine(_dir, "projects.json"));

        Assert.Equal(0m, config.DailyBudgetUsd); // no daily limit until the owner sets one
        Assert.Empty(config.Projects);
    }

    [Fact]
    public async Task A_file_edited_by_hand_may_have_comments_and_a_comma_too_many_and_a_broken_one_is_an_unreadable_file()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "projects.json");
        await File.WriteAllTextAsync(path, """
            {
              // raised for the week
              "daily_budget_usd": 40,
              "projects": [ { "path": "F:\\Repos\\One", }, ],
            }
            """);

        var config = await GalleyConfig.LoadAsync(path);
        Assert.Equal((40m, @"F:\Repos\One"), (config.DailyBudgetUsd, config.Projects.Single().Path));

        // Half-saved, or a typo: one kind of failure, and an IOException, so a watcher that tolerates a file it
        // cannot read tolerates this as well instead of failing the run it watches.
        await File.WriteAllTextAsync(path, """{ "daily_budget_usd": 40, "projects": [ """);
        var error = await Assert.ThrowsAsync<ConfigUnreadableException>(() => GalleyConfig.LoadAsync(path));
        Assert.IsAssignableFrom<IOException>(error);
        Assert.Contains("not valid JSON", error.Message);

        // Saving leaves no temp file behind and replaces the broken file.
        await config.SaveAsync(path);
        Assert.Equal(["projects.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
        Assert.Equal(40m, (await GalleyConfig.LoadAsync(path)).DailyBudgetUsd);
    }

    [Fact]
    public async Task Saves_and_loads_projects_with_their_run_defaults()
    {
        var path = Path.Combine(_dir, "projects.json");
        var config = new GalleyConfig { DailyBudgetUsd = 15m }
            .WithProject(new ProjectConfig { Path = @"C:\repos\api", Model = "sonnet", BudgetUsd = 2m, Allow = ["Bash(dotnet test:*)"] });

        await config.SaveAsync(path);
        var loaded = await GalleyConfig.LoadAsync(path);

        Assert.Equal(15m, loaded.DailyBudgetUsd);
        var project = Assert.Single(loaded.Projects);
        Assert.Equal(("sonnet", 2m), (project.Model, project.BudgetUsd));
        Assert.Equal(["Bash(dotnet test:*)"], project.Allow);
        Assert.Contains("\"daily_budget_usd\"", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public void The_same_project_is_not_added_twice()
    {
        var config = new GalleyConfig()
            .WithProject(new ProjectConfig { Path = Path.Combine(_dir, "api") })
            .WithProject(new ProjectConfig { Path = Path.Combine(_dir, "api") + Path.DirectorySeparatorChar });

        Assert.Single(config.Projects);
    }

    [Fact]
    public void Display_name_defaults_to_the_folder_name()
    {
        Assert.Equal("api", new ProjectConfig { Path = Path.Combine(_dir, "api") + Path.DirectorySeparatorChar }.DisplayName);
        Assert.Equal("Ledger", new ProjectConfig { Path = Path.Combine(_dir, "api"), Name = "Ledger" }.DisplayName);
    }

    [Fact]
    public async Task Ticket_store_reads_the_backlog_and_reports_broken_files()
    {
        var project = Path.Combine(_dir, "repo");
        var tickets = TicketStore.Directory(project);
        Directory.CreateDirectory(tickets);
        await File.WriteAllTextAsync(Path.Combine(tickets, "T-002.md"), "---\nid: T-002\ntitle: Second\n---\n");
        await File.WriteAllTextAsync(Path.Combine(tickets, "T-001.md"), "---\nid: T-001\ntitle: First\n---\n");
        await File.WriteAllTextAsync(Path.Combine(tickets, "broken.md"), "no front matter");
        await File.WriteAllTextAsync(Path.Combine(tickets, "notes.txt"), "ignored");

        var files = await TicketStore.LoadAsync(project);

        Assert.Equal([null, "T-001", "T-002"], files.Select(f => f.Ticket?.Id)); // sorted by file name
        Assert.NotNull(files[0].Error);
    }

    [Fact]
    public async Task A_project_without_a_backlog_has_no_tickets()
    {
        Assert.Empty(await TicketStore.LoadAsync(Path.Combine(_dir, "empty")));
    }
}
