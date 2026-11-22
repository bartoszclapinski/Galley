using Galley.Core.Runs;

namespace Galley.Core.Tests.Runs;

public sealed class UsdTests
{
    [Theory]
    [InlineData("0.50", 0.50)]
    [InlineData("0,50", 0.50)] // a decimal comma, as typed on a Polish keyboard: never fifty dollars
    [InlineData("1,00", 1.00)]
    [InlineData(" 2 ", 2)]
    [InlineData("12", 12)]
    public void An_amount_is_read_with_a_point_or_a_comma_as_the_decimal_mark(string text, double expected)
    {
        Assert.True(Usd.TryParse(text, out var amount));
        Assert.Equal((decimal)expected, amount);
    }

    [Theory]
    [InlineData("1,000.50")] // thousands separators are not guessed at
    [InlineData("1.000,50")]
    [InlineData("1 000")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData(null)]
    public void Anything_ambiguous_or_not_positive_is_refused(string? text) =>
        Assert.False(Usd.TryParse(text, out _));
}
