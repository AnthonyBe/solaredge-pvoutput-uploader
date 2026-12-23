using System.Globalization;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Engine;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Budget;

/// <summary>When to poll next, and why.</summary>
/// <param name="MaxCalls">Credits this poll may spend: what's left, less what's reserved for later final polls.</param>
public sealed record PollPlan(DateTimeOffset NextPollUtc, TimeSpan Interval, int CreditsLeft, bool BudgetExhausted, string Reason, int MaxCalls = 0);

/// <summary>
/// Spreads the remaining credits of the billing cycle evenly over the polling time left in it, so the allowance lasts
/// the whole cycle whatever the season. On Free (daylight only), polling runs from the end of the first 15-minute
/// block after sunrise until sunset, plus one final poll after sunset; a credit per day is set aside for that final
/// poll. Recomputed before every poll, so it adapts to catch-ups, failed calls and a cycle that started part-way
/// through. While SolarEdge has had no inverter data for a while in daylight (an outage, see <see cref="DataOutage"/>),
/// it polls no more often than <see cref="BudgetOptions.OutagePollMinutes"/>, to save credits.
/// </summary>
public sealed class PollPlanner(BudgetOptions budget, SolarEdgeOptions solarEdge, DaylightWindows daylight)
{
    /// <summary>Credits each regular poll costs: inverter telemetry, plus meter telemetry if consumption is on.</summary>
    public int CreditsPerPoll => solarEdge.UploadConsumption ? 2 : 1;

    /// <summary>Credits planned for this cycle from uploader.json alone (allowance × BudgetFraction).</summary>
    public int PlannedCredits => (int)Math.Floor(budget.Limits.MonthlyCredits * budget.BudgetFraction);

    /// <summary>Credits planned for this cycle: SolarEdge's allocation (once synced, else the configured one) × BudgetFraction.</summary>
    public int PlannedCreditsFor(CreditLedger ledger) => (int)Math.Floor(ledger.Allocated(budget.Limits.MonthlyCredits) * budget.BudgetFraction);

    /// <param name="lastDataUtc">End of the newest inverter data received, to back off during an outage.</param>
    public PollPlan Plan(DateTimeOffset nowUtc, CreditLedger ledger, DateTimeOffset? lastDataUtc = null)
    {
        var cycleEnd = ledger.CycleEndUtc(daylight.LocalMidnight);
        var left = PlannedCreditsFor(ledger) - ledger.Used;
        var min = TimeSpan.FromMinutes(budget.MinPollMinutes);
        var max = TimeSpan.FromMinutes(budget.MaxPollMinutes);

        if (ledger.LimitReached || left < CreditsPerPoll)
        {
            var resume = NextWindowStart(cycleEnd) ?? cycleEnd;
            var why = ledger.LimitReached ? "SolarEdge reported the monthly credit limit" : "this cycle's planned credits are used up";
            return new PollPlan(resume, TimeSpan.Zero, Math.Max(left, 0), true, string.Create(CultureInfo.InvariantCulture, $"{why}; resuming when credits reset on {daylight.ToLocal(cycleEnd):yyyy-MM-dd HH:mm}"));
        }

        var pollingTime = PollingTimeBetween(nowUtc, cycleEnd);
        // Only while counting locally: when SolarEdge's balance is being read, whatever refreshes cost is already in it.
        var reserveForRefreshes = budget.CountTokenRefreshes && !ledger.BalanceAvailable ? (int)Math.Ceiling(pollingTime.TotalHours / 2) : 0;
        var reserveForFinalPolls = budget.EffectiveDaylightOnly ? FinalPollsBetween(nowUtc, cycleEnd) * CreditsPerPoll : 0;
        var affordablePolls = Math.Max(1, (left - reserveForRefreshes - reserveForFinalPolls) / CreditsPerPoll);
        var raw = TimeSpan.FromMinutes(Math.Ceiling(pollingTime.TotalMinutes / affordablePolls));
        var interval = raw < min ? min : raw > max ? max : raw;
        var everyText = $"every {interval.TotalMinutes:F0} min ({left} credits left this cycle)";
        if (DataOutage.IsOutage(daylight, budget, lastDataUtc, nowUtc))
        {
            var backoff = TimeSpan.FromMinutes(budget.OutagePollMinutes);
            if (interval < backoff) interval = backoff;
            var since = TimeZoneInfo.ConvertTime(lastDataUtc!.Value, daylight.Zone);
            everyText = string.Create(CultureInfo.InvariantCulture,
                $"no inverter data from SolarEdge since {since:yyyy-MM-dd HH:mm}; checking every {interval.TotalMinutes:F0} min to save credits");
        }

        var last = ledger.LastPollUtc;
        var candidate = last is null ? nowUtc : last.Value + interval;
        if (candidate < nowUtc) candidate = nowUtc;
        var unreserved = left - reserveForFinalPolls;

        // Inside a window: poll then.
        var date = daylight.LocalDate(candidate);
        var windows = daylight.PollingWindows(date, budget.EffectiveDaylightOnly);
        if (WindowContaining(candidate) is { } current)
            return RegularOrFinal(candidate, current, everyText);

        // Just after a window: one final poll once the last 15-minute block of the padded daylight period has
        // finished, so that block is fetched complete. Yesterday's windows are included because sunset + padding can
        // fall after midnight, and a restarted worker must still find that final poll. With no poll recorded yet
        // (first run after sunset), the final poll is still due.
        var ended = daylight.PollingWindows(date.AddDays(-1), budget.EffectiveDaylightOnly).Concat(windows)
            .Where(w => w.End <= candidate && w.Length > TimeSpan.Zero && !IsContinued(w))
            .Cast<TimeWindow?>()
            .MaxBy(w => w!.Value.End);
        if (ended is { } endedWindow)
        {
            var finalPoll = budget.EffectiveDaylightOnly ? daylight.FinalPollAfter(endedWindow) : QuarterHour.Ceil(endedWindow.End);
            if ((last is null || last.Value < finalPoll) && nowUtc < finalPoll + max)
                return new PollPlan(finalPoll > nowUtc ? finalPoll : nowUtc, interval, left, false, "final poll of the daylight period", Math.Max(1, unreserved));
        }

        // Before the next window: its first poll is a regular one, so it gets the same reserve check.
        if (NextWindowStart(candidate) is { } next && WindowContaining(next) is { } upcoming)
            return RegularOrFinal(next, upcoming, "waiting for daylight");
        return new PollPlan(candidate, interval, left, false, "waiting for daylight", Math.Max(1, unreserved));

        // A regular poll at `at`, unless that would spend credits set aside for final polls: then wait for the final
        // poll of the solar period, so the reserve is a real limit and not just pacing.
        PollPlan RegularOrFinal(DateTimeOffset at, TimeWindow window, string reason)
        {
            if (unreserved >= CreditsPerPoll)
                return new PollPlan(at, interval, left, false, reason, unreserved);
            var saved = FinalPollFor(window);
            return new PollPlan(saved > nowUtc ? saved : nowUtc, interval, left, false,
                $"final poll of the daylight period (the last {left} credits are kept for final polls)", CreditsPerPoll);
        }
    }

    private TimeWindow? WindowContaining(DateTimeOffset utc) =>
        daylight.PollingWindows(daylight.LocalDate(utc), budget.EffectiveDaylightOnly)
            .Where(w => w.Contains(utc)).Cast<TimeWindow?>().FirstOrDefault();

    /// <summary>
    /// True when <paramref name="window"/> was cut at local midnight and the same solar period carries on in the next
    /// day's first window (a padded evening past midnight, or the midnight sun). Its final poll is the continuation's.
    /// </summary>
    private bool IsContinued(TimeWindow window)
    {
        var date = daylight.LocalDate(window.Start);
        return window.End == daylight.LocalMidnight(date.AddDays(1))
            && daylight.PollingWindows(date.AddDays(1), budget.EffectiveDaylightOnly) is [var first, ..]
            && first.Start == window.End;
    }

    /// <summary>The final poll for the solar period <paramref name="window"/> belongs to, following it past midnight.</summary>
    public DateTimeOffset FinalPollFor(TimeWindow window)
    {
        for (var i = 0; i < 400 && IsContinued(window); i++)
            window = daylight.PollingWindows(daylight.LocalDate(window.End), budget.EffectiveDaylightOnly)[0];
        return daylight.FinalPollAfter(window);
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

    /// <summary>
    /// Final polls still to come before <paramref name="until"/>: one per solar period whose polling ends after
    /// <paramref name="from"/> (a window cut at midnight and carried on the next day counts once).
    /// </summary>
    public int FinalPollsBetween(DateTimeOffset from, DateTimeOffset until)
    {
        var count = 0;
        for (var d = daylight.LocalDate(from); daylight.LocalMidnight(d) < until; d = d.AddDays(1))
            count += daylight.PollingWindows(d, budget.EffectiveDaylightOnly).Count(w => w.End > from && w.End <= until && !IsContinued(w));
        return count;
    }

    /// <summary>About when the poll <paramref name="more"/> polls after <paramref name="poll"/> will be, at the same interval.</summary>
    public DateTimeOffset EstimatePoll(DateTimeOffset poll, TimeSpan interval, int more)
    {
        if (interval <= TimeSpan.Zero) interval = TimeSpan.FromMinutes(budget.MinPollMinutes);
        for (var i = 0; i < more; i++)
        {
            var next = poll + interval;
            if (WindowContaining(next) is null && WindowContaining(poll) is { } window)
                poll = FinalPollFor(window);   // the day's last regular poll is followed by its final poll
            else
                poll = NextWindowStart(next) ?? next;
        }
        return poll;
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
