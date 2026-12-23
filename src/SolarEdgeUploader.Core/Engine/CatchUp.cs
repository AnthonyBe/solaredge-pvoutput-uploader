using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Data;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Engine;

/// <summary>
/// Where a catch-up is up to: the service was off (or is on its first run with a backfill), so there's daylight data it
/// hasn't asked SolarEdge for yet. Used for the log and <c>status</c>.
/// </summary>
/// <param name="Consumption">True once generation has caught up and only consumption is behind.</param>
/// <param name="FetchedUntilUtc">Everything before this has been fetched; null on the first run.</param>
/// <param name="NextFromUtc">Start of what the next poll fetches (it can re-read a little that's already fetched).</param>
/// <param name="NextToUtc">End of what the next poll fetches.</param>
/// <param name="RequestsLeft">SolarEdge requests (1 credit each) until everything is up to date.</param>
/// <param name="PollsLeft">Polls that takes, at the most requests allowed per poll.</param>
public sealed record CatchUp(bool Consumption, DateTimeOffset? FetchedUntilUtc, DateTimeOffset NextFromUtc, DateTimeOffset NextToUtc,
    int RequestsLeft, int MaxRequestsPerPoll, int PollsLeft)
{
    /// <summary>
    /// Whether a stream fetched up to <paramref name="fetchedUntilUtc"/> is further behind, in daylight, than normal
    /// polling (or the slower polling during an outage) ever leaves it.
    /// </summary>
    public static bool IsBehind(DaylightWindows days, BudgetOptions budget, DateTimeOffset? fetchedUntilUtc, DateTimeOffset nowUtc) =>
        fetchedUntilUtc is { } until
        && days.SunUpTimeBetween(until, nowUtc) >= TimeSpan.FromMinutes(60 + Math.Max(budget.MaxPollMinutes, budget.OutagePollMinutes));

    /// <param name="work">The requests still to make for the stream that's behind, oldest first.</param>
    internal static CatchUp From(bool consumption, DateTimeOffset? fetchedUntilUtc, IReadOnlyList<TimeWindow> work, int totalRequests, int perPoll)
    {
        var next = work.Take(perPoll).ToList();
        return new CatchUp(consumption, fetchedUntilUtc, next[0].Start, next[^1].End, totalRequests, perPoll, (totalRequests + perPoll - 1) / perPoll);
    }
}
