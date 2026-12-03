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
    private readonly string _lockPath;
    private readonly int _cycleDay;
    private readonly Lock _gate = new();
    private LedgerState _state;

    public CreditLedger(string path, int cycleDay, DateOnly today)
    {
        _path = path;
        _lockPath = path + ".lock";
        _cycleDay = cycleDay;
        using (FileLock.Acquire(_lockPath))
            _state = JsonFile.Read<LedgerState>(path) ?? new LedgerState { CycleStart = BillingCycle.StartFor(today, cycleDay) };
        Roll(today);
    }

    public DateOnly CycleStart { get { lock (_gate) return _state.CycleStart; } }
    public DateOnly NextCycleStart => BillingCycle.NextStart(CycleStart, _cycleDay);
    public int Used => Read(s => s.Used);
    public int TokenRefreshes => Read(s => s.TokenRefreshes);
    public DateTimeOffset? LastPollUtc => Read(s => s.LastPollUtc);

    /// <summary>SolarEdge returned "Monthly credit limit reached" this cycle.</summary>
    public bool LimitReached => Read(s => s.LimitReached);

    /// <summary>
    /// Starts a new cycle (resetting counts) if <paramref name="today"/> is past the current one. If another process
    /// (e.g. the <c>test</c> command) has already started that cycle on disk, its counts are kept.
    /// </summary>
    public void Roll(DateOnly today)
    {
        var start = BillingCycle.StartFor(today, _cycleDay);
        lock (_gate)
        {
            using var _ = FileLock.Acquire(_lockPath);
            Reload();
            if (_state.CycleStart >= start && File.Exists(_path)) return;
            _state = _state.CycleStart >= start ? _state : new LedgerState { CycleStart = start, LastPollUtc = _state.LastPollUtc };
            JsonFile.Write(_path, _state);
        }
    }

    public void RecordCall(int credits = 1) => Update(s => { s.Used += credits; return s; });

    public void RecordTokenRefresh(bool countsAsCredit) => Update(s =>
    {
        s.TokenRefreshes++;
        if (countsAsCredit) s.Used++;
        return s;
    });

    public void RecordPoll(DateTimeOffset utc) => Update(s => { s.LastPollUtc = utc; return s; });

    public void MarkLimitReached() => Update(s => { s.LimitReached = true; return s; });

    private T Read<T>(Func<LedgerState, T> get)
    {
        lock (_gate)
        {
            using (FileLock.Acquire(_lockPath)) Reload();
            return get(_state);
        }
    }

    /// <summary>
    /// One read-change-save, under a cross-process file lock, so the service and a command run at the same time
    /// can't lose each other's increments.
    /// </summary>
    private void Update(Func<LedgerState, LedgerState> change)
    {
        lock (_gate)
        {
            using var _ = FileLock.Acquire(_lockPath);
            Reload();
            _state = change(_state);
            JsonFile.Write(_path, _state);
        }
    }

    /// <summary>Adopts the on-disk state when it's for the same or a later cycle (another process may have written it).</summary>
    private void Reload()
    {
        if (JsonFile.Read<LedgerState>(_path) is { } onDisk && onDisk.CycleStart >= _state.CycleStart) _state = onDisk;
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
