using Galley.Core.Events;

namespace Galley.Core.Runs;

/// <summary>
/// The agents' own usage limits (a subscription's windows, e.g. five hours and seven days), as the agents report
/// them. Galley cannot raise them; it can only wait: work that would hit a used-up window is not started until
/// the window renews, and then goes on by itself.
/// </summary>
public static class UsageLimits
{
    /// <summary>A window that is used up now.</summary>
    public sealed record UsedUp(string Agent, string Window, DateTimeOffset? RenewsAt)
    {
        /// <summary>"claude-code's five_hour limit is used up; it renews at 16:30."</summary>
        public string Text(TimeZoneInfo zone) => $"{Agent}'s {Window} limit is used up"
            + (RenewsAt is { } at ? $"; it renews at {TimeZoneInfo.ConvertTime(at, zone):HH:mm}{(TimeZoneInfo.ConvertTime(at, zone).Date == TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date ? "" : $" on {TimeZoneInfo.ConvertTime(at, zone):d MMM}")}." : ".");
    }

    /// <summary>The window says no more work is taken (the agent refuses, or the share used reached the whole).</summary>
    public static bool IsUsedUp(LimitWindow window) => window.Status == "rejected" || window.Utilization >= 1;

    /// <summary>
    /// The agent's window that is used up at <paramref name="now"/>, or null. A report without a renewal time
    /// counts for an hour: after that the agent is tried again rather than left waiting for ever.
    /// </summary>
    public static UsedUp? Now(LimitsReported? limits, DateTimeOffset now) => limits?.Windows
        .Where(IsUsedUp)
        .Where(w => w.ResetsAt is { } at ? at > now : now - limits.OccurredAt < TimeSpan.FromHours(1))
        .OrderByDescending(w => w.ResetsAt ?? DateTimeOffset.MaxValue)
        .Select(w => new UsedUp(limits.Agent, w.Name, w.ResetsAt))
        .FirstOrDefault();
}
