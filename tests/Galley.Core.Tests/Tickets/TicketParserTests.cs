using Galley.Core.Tickets;

namespace Galley.Core.Tests.Tickets;

public sealed class TicketParserTests
{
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
