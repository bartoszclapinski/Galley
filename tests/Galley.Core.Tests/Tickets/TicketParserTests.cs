using Galley.Core.Tickets;

namespace Galley.Core.Tests.Tickets;

public sealed class TicketParserTests
{
    [Fact]
    public async Task One_odd_ticket_file_is_one_broken_row_and_never_an_unreadable_backlog()
    {
        var project = Directory.CreateTempSubdirectory("galley-tickets").FullName;
        var tickets = Directory.CreateDirectory(Path.Combine(project, ".galley", "tickets")).FullName;
        await File.WriteAllLinesAsync(Path.Combine(tickets, "T-001.md"), ["---", "id: T-001", "title: \"Good\"", "---", "", "## Intent", "- works"]);
        // The same key twice (for example a title with a line break written by an older version): the first counts.
        await File.WriteAllLinesAsync(Path.Combine(tickets, "T-002.md"), ["---", "id: T-002", "title: \"Fix login\"", "id: T-999", "---", "", "## Intent", "- works"]);
        await File.WriteAllLinesAsync(Path.Combine(tickets, "T-003.md"), ["no front matter at all"]);

        var files = await TicketStore.LoadAsync(project);

        Assert.Equal(["T-001", "T-002", null], files.Select(f => f.Ticket?.Id));
        Assert.NotNull(files[2].Error);

        // An id becomes part of folder and branch names: one that would leave its folder is a broken row too.
        foreach (var bad in (string[])[@"..\..\x", "a/b", "T:1", "T 1"])
        {
            Assert.Throws<FormatException>(() => TicketParser.Parse($"---\nid: {bad}\ntitle: t\n---\n"));
        }

        Assert.Equal("T_1.2-b", TicketParser.Parse("---\nid: T_1.2-b\ntitle: t\n---\n").Id);

        // And a title is written as one line, so it cannot add front-matter lines of its own.
        Assert.Equal("Fix login id: T-999 'now'", TicketWriter.OneLine("Fix login\r\nid: T-999 \"now\""));
    }

    private const string Sample = """
        ---
        id: T-001
        title: "Add a /health endpoint"
        ---

        ## Intent
        - GET /health returns 200 and {"status":"ok"}
        * The endpoint has a test

        - Existing tests still pass

        ## Context
        - not an intent line
        """;

    [Fact]
    public void Reads_front_matter_and_intent_lines()
    {
        var ticket = TicketParser.Parse(Sample);

        Assert.Equal("T-001", ticket.Id);
        Assert.Equal("Add a /health endpoint", ticket.Title);
        Assert.Equal(
            ["GET /health returns 200 and {\"status\":\"ok\"}", "The endpoint has a test", "Existing tests still pass"],
            ticket.Intent);
        Assert.StartsWith("## Intent", ticket.Body);
        Assert.Contains("## Context", ticket.Body);
    }

    [Fact]
    public void Ticket_without_intent_section_has_empty_intent()
    {
        var ticket = TicketParser.Parse("---\nid: T-2\ntitle: Tidy up\n---\nJust do it.");

        Assert.Empty(ticket.Intent);
        Assert.Equal("Just do it.", ticket.Body);
    }

    [Theory]
    [InlineData("no front matter")]
    [InlineData("---\nid: T-1\ntitle: never closed")]
    [InlineData("---\ntitle: missing id\n---\n")]
    [InlineData("---\nid: T-1\n---\n")]
    public void Malformed_tickets_are_rejected_with_a_clear_error(string markdown)
    {
        Assert.Throws<FormatException>(() => TicketParser.Parse(markdown));
    }
}
