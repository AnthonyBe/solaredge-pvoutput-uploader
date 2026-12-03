using SolarEdgeUploader.Core.Data;

namespace SolarEdgeUploader.Core.Budget;

/// <summary>
/// The SolarEdge billing cycle that contains a date. Credits reset on <c>cycleDay</c> each month; in shorter months a
/// day 29–31 anchor falls on the last day of the month.
/// </summary>
public static class BillingCycle
{
    public static DateOnly StartFor(DateOnly date, int cycleDay)
    {
        var thisMonth = Anchor(date.Year, date.Month, cycleDay);
        if (date >= thisMonth) return thisMonth;
        var prev = date.AddMonths(-1);
        return Anchor(prev.Year, prev.Month, cycleDay);
    }

    public static DateOnly NextStart(DateOnly cycleStart, int cycleDay)
    {
        var next = cycleStart.AddMonths(1);
        return Anchor(next.Year, next.Month, cycleDay);
    }

    private static DateOnly Anchor(int year, int month, int day) => new(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));
}

/// <summary>
/// Local count of SolarEdge credits used this billing cycle. The API doesn't report usage, so this is the only
/// record. Calls made by other apps on the same developer account aren't seen — lower Budget.BudgetFraction if you
/// share the account.
/// </summary>
public sealed class CreditLedger
{
    private readonly string _path;
    private readonly int _cycleDay;
    private readonly Lock _gate = new();
    private LedgerState _state;

    public CreditLedger(string path, int cycleDay, DateOnly today)
    {
        _path = path;
        _cycleDay = cycleDay;
        _state = JsonFile.Read<LedgerState>(path) ?? new LedgerState { CycleStart = BillingCycle.StartFor(today, cycleDay) };
        Roll(today);
    }

    public DateOnly CycleStart { get { lock (_gate) return _state.CycleStart; } }
    public DateOnly NextCycleStart => BillingCycle.NextStart(CycleStart, _cycleDay);
    public int Used { get { lock (_gate) { Reload(); return _state.Used; } } }
    public int TokenRefreshes { get { lock (_gate) return _state.TokenRefreshes; } }
    public DateTimeOffset? LastPollUtc { get { lock (_gate) return _state.LastPollUtc; } }

    /// <summary>SolarEdge returned "Monthly credit limit reached" this cycle.</summary>
    public bool LimitReached { get { lock (_gate) { Reload(); return _state.LimitReached; } } }

    /// <summary>Starts a new cycle (resetting counts) if <paramref name="today"/> is past the current one.</summary>
    public void Roll(DateOnly today)
    {
        lock (_gate)
        {
            var start = BillingCycle.StartFor(today, _cycleDay);
            if (start == _state.CycleStart) return;
            _state = new LedgerState { CycleStart = start, LastPollUtc = _state.LastPollUtc };
            Save();
        }
    }

    public void RecordCall(int credits = 1)
    {
        lock (_gate) { Reload(); _state.Used += credits; Save(); }
    }

    public void RecordTokenRefresh(bool countsAsCredit)
    {
        lock (_gate)
        {
            Reload();
            _state.TokenRefreshes++;
            if (countsAsCredit) _state.Used++;
            Save();
        }
    }

    public void RecordPoll(DateTimeOffset utc)
    {
        lock (_gate) { Reload(); _state.LastPollUtc = utc; Save(); }
    }

    public void MarkLimitReached()
    {
        lock (_gate) { Reload(); _state.LimitReached = true; Save(); }
    }

    private void Save() => JsonFile.Write(_path, _state);

    /// <summary>Picks up credits recorded by another process (e.g. the <c>test</c> command while the service runs).</summary>
    private void Reload()
    {
        if (JsonFile.Read<LedgerState>(_path) is { } onDisk && onDisk.CycleStart == _state.CycleStart) _state = onDisk;
    }

    private sealed class LedgerState
    {
        public DateOnly CycleStart { get; set; }
        public int Used { get; set; }
        public int TokenRefreshes { get; set; }
        public bool LimitReached { get; set; }
        public DateTimeOffset? LastPollUtc { get; set; }
    }
}
