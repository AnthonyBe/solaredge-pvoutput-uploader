using SolarEdgeUploader.Core.Budget;
using SolarEdgeUploader.Core.Config;
using SolarEdgeUploader.Core.Data;
using SolarEdgeUploader.Core.SolarEdge;
using SolarEdgeUploader.Core.Time;
using static SolarEdgeUploader.Core.Tests.TestSupport;

namespace SolarEdgeUploader.Core.Tests;

public class BillingCycleTests
{
    [Theory]
    [InlineData("2026-12-03", 1, "2026-12-01")]
    [InlineData("2026-12-03", 15, "2026-11-15")]
    [InlineData("2026-12-15", 15, "2026-12-15")]
    [InlineData("2026-02-28", 31, "2026-02-28")]   // anchor 31 falls on the last day of February
    [InlineData("2026-02-27", 31, "2026-01-31")]
    [InlineData("2026-03-30", 31, "2026-02-28")]
    public void Cycle_start(string date, int day, string expected) =>
        Assert.Equal(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            BillingCycle.StartFor(DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), day));

    [Fact]
    public void Next_cycle_start_follows_the_anchor_through_short_months() =>
        Assert.Equal(new DateOnly(2026, 3, 31), BillingCycle.NextStart(new DateOnly(2026, 2, 28), 31));
}

public class CreditLedgerTests
{
    [Fact]
    public void Counts_persist_and_reset_when_the_cycle_rolls()
    {
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 3));
        ledger.RecordCall();
        ledger.RecordCall(2);
        ledger.RecordTokenRefresh(countsAsCredit: true);
        ledger.RecordTokenRefresh(countsAsCredit: false);
        ledger.MarkLimitReached();

        var reopened = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 20));
        Assert.Equal(4, reopened.Used);
        Assert.Equal(2, reopened.TokenRefreshes);
        Assert.True(reopened.LimitReached);

        reopened.Roll(new DateOnly(2027, 1, 1));
        Assert.Equal(0, reopened.Used);
        Assert.False(reopened.LimitReached);
        Assert.Equal(new DateOnly(2027, 1, 1), reopened.CycleStart);
    }

    [Fact]
    public void Credits_recorded_by_another_process_are_seen()
    {
        using var dir = new TempDir();
        var service = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 3));
        service.RecordCall();
        var testCommand = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 12, 3));
        testCommand.RecordCall();

        service.RecordCall();
        Assert.Equal(3, service.Used);
    }
}

public class PollPlannerTests
{
    private static (PollPlanner Planner, CreditLedger Ledger, TempDir Dir) Make(BudgetOptions budget, SolarEdgeOptions? se = null, DateOnly? today = null)
    {
        var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), budget.BillingCycleDay, today ?? new DateOnly(2026, 12, 1));
        return (new PollPlanner(budget, se ?? new SolarEdgeOptions(), SydneyDays), ledger, dir);
    }

    [Fact]
    public void Free_tier_in_a_Sydney_summer_polls_about_every_16_minutes_and_fits_the_allowance()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions());
        using (dir)
        {
            var plan = planner.Plan(Local(2026, 12, 1, 10), ledger);

            Assert.False(plan.BudgetExhausted);
            Assert.InRange(plan.Interval.TotalMinutes, 15, 18);
            Assert.Equal(1700, planner.PlannedCredits);

            // Polls over the whole cycle stay within the planned credits (refreshes are free by default).
            var pollingMinutes = planner.PollingTimeBetween(Local(2026, 12, 1, 0), Local(2027, 1, 1, 0)).TotalMinutes;
            Assert.InRange(pollingMinutes / plan.Interval.TotalMinutes, 1500, 1700);
        }
    }

    [Fact]
    public void Counting_token_refreshes_reserves_credits_for_them_and_slows_polling()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions { CountTokenRefreshes = true });
        using (dir)
        {
            var plan = planner.Plan(Local(2026, 12, 1, 10), ledger);
            Assert.InRange(plan.Interval.TotalMinutes, 18, 24);

            // Polls + one refresh every 2 hours of polling still fit the planned credits.
            var pollingMinutes = planner.PollingTimeBetween(Local(2026, 12, 1, 0), Local(2027, 1, 1, 0)).TotalMinutes;
            var credits = pollingMinutes / plan.Interval.TotalMinutes + pollingMinutes / 120;
            Assert.InRange(credits, 1500, 1700);
        }
    }

    [Fact]
    public void Default_budget_doesnt_count_token_refreshes() => Assert.False(new BudgetOptions().CountTokenRefreshes);

    [Fact]
    public void Free_tier_in_winter_can_afford_the_15_minute_minimum()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions(), today: new DateOnly(2026, 6, 1));
        using (dir) Assert.Equal(15, planner.Plan(Local(2026, 6, 1, 10), ledger).Interval.TotalMinutes);
    }

    [Fact]
    public void Consumption_doubles_the_cost_of_a_poll_and_slows_polling()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions(), new SolarEdgeOptions { UploadConsumption = true });
        using (dir)
        {
            Assert.Equal(2, planner.CreditsPerPoll);
            Assert.InRange(planner.Plan(Local(2026, 12, 1, 10), ledger).Interval.TotalMinutes, 30, 40);   // about twice the generation-only interval
        }
    }

    [Fact]
    public void Paid_tiers_poll_at_the_minimum_interval_around_the_clock()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions { Tier = ApiTier.BusinessStarter });
        using (dir)
        {
            var night = planner.Plan(Local(2026, 12, 1, 2), ledger);
            Assert.Equal(15, night.Interval.TotalMinutes);
            Assert.Equal(Local(2026, 12, 1, 2), night.NextPollUtc);
        }
    }

    [Fact]
    public void At_night_on_free_the_next_poll_waits_for_the_daylight_window()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions());
        using (dir)
        {
            var plan = planner.Plan(Local(2026, 12, 1, 23), ledger);
            Assert.Equal(SydneyDays.PollingWindows(new DateOnly(2026, 12, 2), true).Single().Start, plan.NextPollUtc);
        }
    }

    [Fact]
    public void Next_poll_is_one_interval_after_the_last_one()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions());
        using (dir)
        {
            ledger.RecordPoll(Local(2026, 12, 1, 10));
            var plan = planner.Plan(Local(2026, 12, 1, 10, 1), ledger);
            Assert.Equal(Local(2026, 12, 1, 10) + plan.Interval, plan.NextPollUtc);
        }
    }

    [Fact]
    public void A_final_poll_is_made_at_the_end_of_the_daylight_window()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions());
        using (dir)
        {
            var window = SydneyDays.PollingWindows(new DateOnly(2026, 12, 1), true).Single();   // ends at sunset
            var end = window.End;
            var lastBlockEnd = SydneyDays.FinalPollAfter(window);
            var paddedEnd = SydneyDays.DaylightPeriods(new DateOnly(2026, 12, 1)).Single().End;
            Assert.Equal(TelemetryParser.CeilToQuarterHour(paddedEnd), lastBlockEnd);   // last block of sunset + padding

            ledger.RecordPoll(end - TimeSpan.FromMinutes(5));
            var plan = planner.Plan(end - TimeSpan.FromMinutes(4), ledger);
            Assert.Equal(lastBlockEnd, plan.NextPollUtc);   // no polls between sunset and the final poll
            Assert.Contains("final", plan.Reason, StringComparison.Ordinal);

            ledger.RecordPoll(lastBlockEnd);
            Assert.Equal(SydneyDays.PollingWindows(new DateOnly(2026, 12, 2), true).Single().Start, planner.Plan(lastBlockEnd + TimeSpan.FromMinutes(1), ledger).NextPollUtc);
        }
    }

    [Fact]
    public void A_first_run_after_sunset_still_makes_the_final_poll()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions());
        using (dir)
        {
            var window = SydneyDays.PollingWindows(new DateOnly(2026, 12, 1), true).Single();
            var plan = planner.Plan(window.End + TimeSpan.FromMinutes(10), ledger);   // nothing recorded yet

            Assert.Equal(SydneyDays.FinalPollAfter(window), plan.NextPollUtc);
            Assert.Contains("final", plan.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Credits_reserved_for_final_polls_are_not_spent_on_regular_polls()
    {
        var budget = new BudgetOptions { MonthlyCredits = 100, BudgetFraction = 1.0 };
        var (planner, ledger, dir) = Make(budget);
        using (dir)
        {
            var day = new DateOnly(2026, 12, 31);                       // last day of the cycle: one final poll to come
            var window = SydneyDays.PollingWindows(day, true).Single();
            var noon = Local(2026, 12, 31, 12);
            ledger.RecordPoll(noon - TimeSpan.FromHours(3));            // longer ago than MaxPollMinutes
            ledger.RecordCall(98);

            Assert.Equal(noon, planner.Plan(noon, ledger).NextPollUtc);   // 2 left: one regular poll, one final

            ledger.RecordCall();                                          // 1 left: it's the final poll's
            var plan = planner.Plan(noon, ledger);
            Assert.Equal(SydneyDays.FinalPollAfter(window), plan.NextPollUtc);
            Assert.Contains("kept for final polls", plan.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_first_poll_of_a_window_respects_the_final_poll_reserve()
    {
        var budget = new BudgetOptions { MonthlyCredits = 100, BudgetFraction = 1.0 };
        var (planner, ledger, dir) = Make(budget);
        using (dir)
        {
            var window = SydneyDays.PollingWindows(new DateOnly(2026, 12, 31), true).Single();
            var night = Local(2026, 12, 31, 2);
            ledger.RecordPoll(night - TimeSpan.FromHours(5));
            ledger.RecordCall(99);                                   // 1 left, and it's the final poll's

            var plan = planner.Plan(night, ledger);

            Assert.Equal(SydneyDays.FinalPollAfter(window), plan.NextPollUtc);   // not the window start
            Assert.Equal(1, plan.MaxCalls);
        }
    }

    [Fact]
    public void Regular_polls_may_spend_only_unreserved_credits()
    {
        var budget = new BudgetOptions { MonthlyCredits = 100, BudgetFraction = 1.0 };
        var (planner, ledger, dir) = Make(budget);
        using (dir)
        {
            var noon = Local(2026, 12, 30, 12);                      // two final polls still to come
            ledger.RecordPoll(noon - TimeSpan.FromHours(3));
            ledger.RecordCall(95);

            Assert.Equal(3, planner.Plan(noon, ledger).MaxCalls);    // 5 left − 2 reserved
        }
    }

    [Fact]
    public void A_window_cut_at_midnight_gets_one_final_poll_after_the_real_sunset()
    {
        // Fairbanks in June: the sun sets after local midnight, so the polling window is cut at midnight and carries on.
        var fairbanks = new DaylightWindows(new LocationOptions { Latitude = 64.84, Longitude = -147.72, DaylightPaddingMinutes = 30 },
            TimeZoneInfo.FindSystemTimeZoneById("America/Anchorage"));
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 6, 1));
        var planner = new PollPlanner(new BudgetOptions(), new SolarEdgeOptions(), fairbanks);

        var day = new DateOnly(2026, 6, 20);
        var evening = fairbanks.PollingWindows(day, true)[^1];
        var morning = fairbanks.PollingWindows(day.AddDays(1), true)[0];
        Assert.Equal(evening.End, morning.Start);                    // cut at midnight, same solar period

        Assert.Equal(fairbanks.FinalPollAfter(morning), planner.FinalPollFor(evening));   // after the real sunset, ~00:30+
        Assert.Equal(1, planner.FinalPollsBetween(evening.Start, morning.End + TimeSpan.FromMinutes(1)));   // reserved once
    }

    [Fact]
    public void A_final_poll_after_midnight_is_still_found_after_a_restart()
    {
        // Madrid in June with 3 hours' padding: sunset ~21:50, so the final poll is after midnight.
        var madrid = new DaylightWindows(new LocationOptions { Latitude = 40.42, Longitude = -3.70, DaylightPaddingMinutes = 180 },
            TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid"));
        using var dir = new TempDir();
        var ledger = new CreditLedger(dir.File("credits.json"), 1, new DateOnly(2026, 6, 1));
        var planner = new PollPlanner(new BudgetOptions(), new SolarEdgeOptions(), madrid);

        var window = madrid.PollingWindows(new DateOnly(2026, 6, 21), true).Single();
        var finalPoll = madrid.FinalPollAfter(window);
        Assert.Equal(new DateOnly(2026, 6, 22), madrid.LocalDate(finalPoll));

        ledger.RecordPoll(window.End - TimeSpan.FromMinutes(5));
        var plan = planner.Plan(finalPoll - TimeSpan.FromMinutes(10), ledger);   // restarted just after midnight

        Assert.Equal(finalPoll, plan.NextPollUtc);
        Assert.Contains("final", plan.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Exhausted_budget_waits_for_the_next_cycle()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions());
        using (dir)
        {
            ledger.RecordCall(1700);
            var plan = planner.Plan(Local(2026, 12, 20, 10), ledger);
            Assert.True(plan.BudgetExhausted);
            Assert.Equal(SydneyDays.PollingWindows(new DateOnly(2027, 1, 1), true).Single().Start, plan.NextPollUtc);
        }
    }

    [Fact]
    public void A_reported_credit_limit_also_stops_polling()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions());
        using (dir)
        {
            ledger.MarkLimitReached();
            Assert.True(planner.Plan(Local(2026, 12, 20, 10), ledger).BudgetExhausted);
        }
    }

    [Fact]
    public void Late_in_the_cycle_with_credits_to_spare_polling_speeds_up_to_the_minimum()
    {
        var (planner, ledger, dir) = Make(new BudgetOptions());
        using (dir)
        {
            ledger.RecordCall(1000);
            Assert.Equal(15, planner.Plan(Local(2026, 12, 29, 10), ledger).Interval.TotalMinutes);
        }
    }

    [Fact]
    public void Custom_limits_override_the_tier()
    {
        var b = new BudgetOptions { Tier = ApiTier.Custom, MonthlyCredits = 1_000_000, CallsPerMinute = 500 };
        Assert.Equal(new TierLimits(1_000_000, 500), b.Limits);
        Assert.Equal(new TierLimits(2_000, 10), new BudgetOptions().Limits);
        Assert.Equal(new TierLimits(400_000, 100), new BudgetOptions { Tier = ApiTier.BusinessPro }.Limits);
    }
}

public class CoveragePlannerTests
{
    private static CoveragePlanner Planner(int backfillDays = 0, bool donation = false) =>
        new(SydneyDays, new BudgetOptions { InitialBackfillDays = backfillDays }, new PvOutputOptions { DonationMode = donation });

    private static TimeWindow DaylightOf(int month, int day) => SydneyDays.DaylightPeriods(new DateOnly(2026, month, day)).Single();

    [Fact]
    public void First_run_fetches_today_from_the_start_of_daylight()
    {
        var now = Local(2026, 12, 3, 11);
        var r = Planner().Plan(now, null).Single();
        Assert.Equal(QuarterHour.Floor(DaylightOf(12, 3).Start), r.Start);   // from the block boundary
        Assert.Equal(now, r.End);
    }

    [Fact]
    public void A_regular_poll_rereads_the_overlap_only()
    {
        var now = Local(2026, 12, 3, 11, 20);
        var r = Planner().Plan(now, Local(2026, 12, 3, 11)).Single();
        Assert.Equal(Local(2026, 12, 3, 10, 30), r.Start);
        Assert.Equal(now, r.End);
    }

    [Fact]
    public void The_overnight_gap_is_skipped_and_yesterdays_overlap_is_not_refetched()
    {
        var yesterdayEnd = FinalPollCoverage(DaylightOf(12, 2).End);
        var now = DaylightOf(12, 3).Start + TimeSpan.FromMinutes(20);
        var r = Planner().Plan(now, yesterdayEnd).Single();
        Assert.Equal(QuarterHour.Floor(DaylightOf(12, 3).Start), r.Start);   // from the block boundary
    }

    [Fact]
    public void Days_missed_while_the_service_was_off_are_fetched_in_12_hour_chunks_of_daylight()
    {
        var now = Local(2026, 12, 3, 9);
        var r = Planner().Plan(now, Local(2026, 12, 1, 12));

        Assert.All(r, w => Assert.True(w.Length <= CoveragePlanner.MaxRequestSpan));
        Assert.Equal(Local(2026, 12, 1, 11, 30), r[0].Start);          // overlap before the last fetch
        Assert.Equal(TelemetryParser.CeilToQuarterHour(DaylightOf(12, 1).End), r[0].End);   // to the end of the last block
        Assert.Equal(QuarterHour.Floor(DaylightOf(12, 2).Start), r[1].Start);   // 15+ hours of summer daylight: two chunks
        Assert.Equal(QuarterHour.Floor(DaylightOf(12, 2).Start) + CoveragePlanner.MaxRequestSpan, r[2].Start);
        Assert.Equal(TelemetryParser.CeilToQuarterHour(DaylightOf(12, 2).End), r[2].End);
        Assert.Equal(QuarterHour.Floor(DaylightOf(12, 3).Start), r[3].Start);
        Assert.Equal(now, r[3].End);
    }

    [Theory]
    [InlineData(false, 14)]
    [InlineData(true, 90)]
    public void Nothing_older_than_pvoutput_accepts_is_requested(bool donation, int days)
    {
        var now = Local(2026, 12, 31, 12);
        var r = Planner(donation: donation).Plan(now, Local(2026, 6, 1, 12));
        var oldestDay = SydneyDays.LocalDate(r[0].Start);
        Assert.Equal(new DateOnly(2026, 12, 31).AddDays(-(days - 1)), oldestDay);
    }

    [Fact]
    public void Initial_backfill_days_reach_back_on_first_run()
    {
        var r = Planner(backfillDays: 2).Plan(Local(2026, 12, 3, 11), null);
        Assert.Equal(QuarterHour.Floor(DaylightOf(12, 1).Start), r[0].Start);
    }

    [Fact]
    public void Nothing_is_requested_at_night()
    {
        var evening = Local(2026, 12, 3, 23);
        Assert.Empty(Planner().Plan(evening, FinalPollCoverage(DaylightOf(12, 3).End)));
    }

    [Fact]
    public void Covered_after_fetch_rewinds_to_the_window_in_progress() =>
        Assert.Equal(Local(2026, 12, 3, 11, 15), CoveragePlanner.CoveredAfterFetch(Local(2026, 12, 3, 11, 22)));

    /// <summary>Coverage after the day's final poll, made once the window's last 15-minute block has finished.</summary>
    private static DateTimeOffset FinalPollCoverage(DateTimeOffset windowEnd) => TelemetryParser.CeilToQuarterHour(windowEnd);
}
