using System.Globalization;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Budget;

/// <summary>When to poll next, and why.</summary>
public sealed record PollPlan(DateTimeOffset NextPollUtc, TimeSpan Interval, int CreditsLeft, bool BudgetExhausted, string Reason);

/// <summary>
/// Spreads the remaining credits of the billing cycle evenly over the polling time left in it (daylight only on
/// Free), so the allowance lasts the whole cycle whatever the season. Recomputed before every poll, so it adapts
/// to catch-ups, failed calls and a cycle that started part-way through.
/// </summary>
public sealed class PollPlanner(BudgetOptions budget, SolarEdgeOptions solarEdge, DaylightWindows daylight)
{
    /// <summary>Credits each regular poll costs: inverter telemetry, plus meter telemetry if consumption is on.</summary>
    public int CreditsPerPoll => solarEdge.UploadConsumption ? 2 : 1;

    /// <summary>Credits planned for this cycle (allowance × BudgetFraction).</summary>
    public int PlannedCredits => (int)Math.Floor(budget.Limits.MonthlyCredits * budget.BudgetFraction);

    public PollPlan Plan(DateTimeOffset nowUtc, CreditLedger ledger)
    {
        var cycleEnd = daylight.LocalMidnight(ledger.NextCycleStart);
        var left = PlannedCredits - ledger.Used;
        var min = TimeSpan.FromMinutes(budget.MinPollMinutes);
        var max = TimeSpan.FromMinutes(budget.MaxPollMinutes);

        if (ledger.LimitReached || left < CreditsPerPoll)
        {
            var resume = NextWindowStart(cycleEnd) ?? cycleEnd;
            var why = ledger.LimitReached ? "SolarEdge reported the monthly credit limit" : "this cycle's planned credits are used up";
            return new PollPlan(resume, TimeSpan.Zero, Math.Max(left, 0), true, string.Create(CultureInfo.InvariantCulture, $"{why}; resuming when credits reset on {ledger.NextCycleStart:yyyy-MM-dd}"));
        }

        var pollingTime = PollingTimeBetween(nowUtc, cycleEnd);
        var reserveForRefreshes = budget.CountTokenRefreshes ? (int)Math.Ceiling(pollingTime.TotalHours / 2) : 0;
        var affordablePolls = Math.Max(1, (left - reserveForRefreshes) / CreditsPerPoll);
        var raw = TimeSpan.FromMinutes(Math.Ceiling(pollingTime.TotalMinutes / affordablePolls));
        var interval = raw < min ? min : raw > max ? max : raw;

        var last = ledger.LastPollUtc;
        var candidate = last is null ? nowUtc : last.Value + interval;
        if (candidate < nowUtc) candidate = nowUtc;

        // Inside a window: poll then.
        var windows = daylight.PollingWindows(daylight.LocalDate(candidate), budget.EffectiveDaylightOnly);
        if (windows.Any(w => w.Contains(candidate)))
            return new PollPlan(candidate, interval, left, false, $"every {interval.TotalMinutes:F0} min ({left} credits left this cycle)");

        // Just after a window: one final poll once its last 15-minute block has finished, so that block is fetched complete.
        if (windows.LastOrDefault(w => w.End <= candidate) is { Length.Ticks: > 0 } ended)
        {
            var finalPoll = SolarEdge.TelemetryParser.CeilToQuarterHour(ended.End);
            if (last is { } l && l < finalPoll && nowUtc < finalPoll + max)
                return new PollPlan(finalPoll > nowUtc ? finalPoll : nowUtc, interval, left, false, "final poll of the daylight period");
        }

        var next = NextWindowStart(candidate) ?? candidate;
        return new PollPlan(next, interval, left, false, "waiting for daylight");
    }

    /// <summary>Total polling-window time from <paramref name="from"/> until <paramref name="until"/>.</summary>
    public TimeSpan PollingTimeBetween(DateTimeOffset from, DateTimeOffset until)
    {
        var total = TimeSpan.Zero;
        var range = new TimeWindow(from, until);
        for (var d = daylight.LocalDate(from); daylight.LocalMidnight(d) < until; d = d.AddDays(1))
            foreach (var w in daylight.PollingWindows(d, budget.EffectiveDaylightOnly))
                if (range.Intersect(w) is { } overlap)
                    total += overlap.Length;
        return total;
    }

    /// <summary>The first moment at or after <paramref name="from"/> that falls inside a polling window.</summary>
    public DateTimeOffset? NextWindowStart(DateTimeOffset from)
    {
        var day = daylight.LocalDate(from);
        for (var i = 0; i < 400; i++, day = day.AddDays(1))
        {
            foreach (var w in daylight.PollingWindows(day, budget.EffectiveDaylightOnly))
            {
                if (w.Contains(from)) return from;
                if (w.Start >= from) return w.Start;
            }
        }
        return null;
    }
}
