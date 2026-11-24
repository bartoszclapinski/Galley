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
    public async Task Missing_file_means_defaults()
    {
        var config = await GalleyConfig.LoadAsync(Path.Combine(_dir, "projects.json"));

        Assert.Equal(0m, config.DailyBudgetUsd); // no daily limit until the owner sets one
        Assert.Empty(config.Projects);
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
