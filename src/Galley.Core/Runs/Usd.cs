using System.Globalization;

namespace Galley.Core.Runs;

/// <summary>Reading an amount of money the owner typed (a budget). A budget is a hard limit, so nothing is guessed.</summary>
public static class Usd
{
    /// <summary>
    /// A positive amount such as "0.50" or "0,50". The point and the comma both mean the decimal mark; thousands
    /// separators are refused, so "0,50" can never turn into 50.
    /// </summary>
    public static bool TryParse(string? text, out decimal amount)
    {
        amount = 0;
        var value = text?.Trim().Replace(',', '.') ?? "";
        return value.Count(c => c == '.') <= 1
            && decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount)
            && amount > 0;
    }

    /// <summary>A limit the owner typed: a positive amount, or 0 for "no limit" (then <paramref name="limit"/> is null).</summary>
    public static bool TryParseLimit(string? text, out decimal? limit)
    {
        limit = null;
        if (TryParse(text, out var amount))
        {
            limit = amount;
            return true;
        }

        var value = text?.Trim().Replace(',', '.') ?? "";
        return value.Count(c => c == '.') <= 1
            && decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var zero) && zero == 0;
    }
}
