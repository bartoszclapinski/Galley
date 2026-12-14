using Galley.Core.Events;
using Galley.Core.Retro;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Tickets;

public sealed class TicketWriterTests : IDisposable
{
    private readonly string _project = Path.Combine(Path.GetTempPath(), "galley-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_project))
        {
            Directory.Delete(_project, recursive: true);
        }
    }

    [Fact]
    public async Task A_security_sensitive_ticket_says_so_in_its_file_and_reads_back_that_way()
    {
        var marked = await TicketWriter.WriteAsync(_project, "Add sign-in", ["a wrong password is refused"], "In auth.py.", security: true);
        var plain = await TicketWriter.WriteAsync(_project, "Fix a typo", ["the typo is gone"], null);

        Assert.True((await TicketParser.LoadAsync(Path.Combine(TicketStore.Directory(_project), marked + ".md"))).Security);
        var other = await TicketParser.LoadAsync(Path.Combine(TicketStore.Directory(_project), plain + ".md"));
        Assert.False(other.Security);
        Assert.DoesNotContain("security", await File.ReadAllTextAsync(Path.Combine(TicketStore.Directory(_project), plain + ".md")));
    }

    [Fact]
    public async Task Tickets_written_at_the_same_moment_get_different_numbers_and_none_is_overwritten()
    {
        var ids = await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Task.Run(() => TicketWriter.WriteAsync(_project, $"Ticket {i}", ["works"], $"body {i}"))));

        Assert.Equal(8, ids.Distinct().Count());
        var files = Directory.GetFiles(TicketStore.Directory(_project), "T-*.md");
        Assert.Equal(8, files.Length);
        Assert.Equal(8, files.Select(File.ReadAllText).Select(t => t.Split("body ")[1][..1]).Distinct().Count()); // every body survived
    }

    [Fact]
    public async Task A_given_id_that_exists_is_refused_and_the_file_is_left_alone()
    {
        await TicketWriter.WriteAsync(_project, "First", ["a"], "first body", "T-007");

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => TicketWriter.WriteAsync(_project, "Second", ["b"], "second body", "T-007"));

        Assert.Contains("already exists", e.Message);
        Assert.Contains("first body", File.ReadAllText(Path.Combine(TicketStore.Directory(_project), "T-007.md")));
    }

    [Fact]
    public async Task Retro_tickets_written_at_the_same_moment_do_not_overwrite_each_other()
    {
        var retro = new RetroSummary
        {
            RetroId = "retro-1", ProjectPath = _project, StartedAt = DateTimeOffset.UtcNow,
            Started = new RetroStarted { RunId = "retro-1", ProjectPath = _project, Agent = "claude-code" },
        };
        RetroProposal Proposal(int i) => new() { Id = "P" + i, Title = "Rule " + i, Layer = ProposalLayer.Instructions, Change = "- rule " + i };

        var ids = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => Task.Run(() => RetroActions.CreateTicketAsync(retro, Proposal(i)))));

        Assert.Equal(6, ids.Distinct().Count());
        Assert.Equal(6, Directory.GetFiles(TicketStore.Directory(_project), "R-*.md").Select(File.ReadAllText).Select(t => t.Split("- rule ")[1][..1]).Distinct().Count());
    }
}
