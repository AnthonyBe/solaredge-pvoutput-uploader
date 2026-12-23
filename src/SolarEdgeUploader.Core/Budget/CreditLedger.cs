using SolarEdgeUploader.Core.Data;
using SolarEdgeUploader.Core.SolarEdge;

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
/// SolarEdge credits used this billing cycle. Since API 2.3.0 SolarEdge reports the account's balance
/// (<see cref="Sync"/>): its consumed count, allocation and cycle dates then replace the local figures, so calls made
/// by other apps on the developer account, mid-cycle upgrades and the real cycle dates are all accounted for. Between
/// syncs, and if the balance can't be read, each call is counted locally, with the cycle from Budget.BillingCycleDay.
/// </summary>
public sealed class CreditLedger
{
    private readonly string _path;
    private readonly string _lockPath;
    private readonly int _cycleDay;
    private readonly Lock _gate = new();
    private LedgerState _state;

    /// <param name="nowUtc">The current time, so a ledger holding SolarEdge's cycle dates starts in the right cycle.</param>
    public CreditLedger(string path, int cycleDay, DateOnly today, DateTimeOffset? nowUtc = null)
    {
        _path = path;
        _lockPath = path + ".lock";
        _cycleDay = cycleDay;
        using (FileLock.Acquire(_lockPath))
            _state = JsonFile.Read<LedgerState>(path) ?? new LedgerState { CycleStart = BillingCycle.StartFor(today, cycleDay) };
        Roll(today, nowUtc);
    }

    public DateOnly CycleStart { get { lock (_gate) return _state.CycleStart; } }
    public DateOnly NextCycleStart => BillingCycle.NextStart(CycleStart, _cycleDay);

    /// <summary>When credits renew: SolarEdge's cycle end once synced, otherwise local midnight at the next cycle day.</summary>
    public DateTimeOffset CycleEndUtc(Func<DateOnly, DateTimeOffset> localMidnight) =>
        Read(s => s.ServerCycleEndUtc) ?? localMidnight(NextCycleStart);

    /// <summary>The cycle's credit allocation: SolarEdge's (includes mid-cycle upgrades) once synced, otherwise <paramref name="configured"/>.</summary>
    public int Allocated(int configured) => Read(s => s.ServerAllocated) ?? configured;

    /// <summary>The last balance SolarEdge reported, and when, or null if it has never been read (or the cycle has rolled since).</summary>
    public (CreditBalance Balance, DateTimeOffset AtUtc)? LastBalance =>
        Read(s => s.ServerBalance is { } b && s.ServerSyncedUtc is { } at ? (b, at) : ((CreditBalance, DateTimeOffset)?)null);

    /// <summary>True when the cycle dates came from SolarEdge rather than Budget.BillingCycleDay.</summary>
    public bool HasServerCycle => Read(s => s.ServerCycleEndUtc) is not null;

    /// <summary>
    /// True while SolarEdge's balance is being read successfully. False when counting locally, which includes after a
    /// failed read, even though the last balance is kept.
    /// </summary>
    public bool BalanceAvailable => Read(s => s.BalanceAvailable);

    /// <summary>
    /// Goes up with every recorded call and every adopted balance. Compared around a balance read, to spot either
    /// happening during it.
    /// </summary>
    public long Revision => Read(s => s.Revision);

    public int Used => Read(s => s.Used);
    public int TokenRefreshes => Read(s => s.TokenRefreshes);
    public DateTimeOffset? LastPollUtc => Read(s => s.LastPollUtc);

    /// <summary>SolarEdge returned "Monthly credit limit reached" this cycle.</summary>
    public bool LimitReached => Read(s => s.LimitReached);

    /// <summary>
    /// Starts a new cycle (resetting counts) if <paramref name="today"/> is past the current one. If another process
    /// (e.g. the <c>test</c> command) has already started that cycle on disk, its counts are kept.
    /// <para>
    /// Once SolarEdge's cycle end is known, that decides instead (pass <paramref name="nowUtc"/>): each following
    /// cycle is assumed to run a month until the next sync confirms it. After a long downtime every expired cycle is
    /// skipped at once, so credits spent after the restart aren't reset by a later call.
    /// </para>
    /// </summary>
    public void Roll(DateOnly today, DateTimeOffset? nowUtc = null)
    {
        var start = BillingCycle.StartFor(today, _cycleDay);
        lock (_gate)
        {
            using var _ = FileLock.Acquire(_lockPath);
            Reload();
            if (_state.ServerCycleEndUtc is not null)
            {
                var rolled = RollServerCycle(_state, nowUtc);
                if (ReferenceEquals(rolled, _state)) return;
                _state = rolled;
                JsonFile.Write(_path, _state);
                return;
            }
            if (_state.CycleStart >= start && File.Exists(_path)) return;
            _state = _state.CycleStart >= start ? _state : new LedgerState { CycleStart = start, LastPollUtc = _state.LastPollUtc, Revision = _state.Revision };
            JsonFile.Write(_path, _state);
        }
    }

    /// <summary>The state for the SolarEdge cycle containing <paramref name="nowUtc"/>: <paramref name="s"/> itself if its cycle hasn't ended.</summary>
    private static LedgerState RollServerCycle(LedgerState s, DateTimeOffset? nowUtc)
    {
        if (s.ServerCycleEndUtc is not { } end || nowUtc is not { } now || now < end) return s;
        // Always counted from the end SolarEdge last gave, so a cycle ending on the 31st goes back to the 31st after a
        // shorter month.
        var anchor = s.ServerCycleAnchorUtc ?? end;
        var months = 1;
        while (anchor.AddMonths(months) <= now) months++;
        return new LedgerState
        {
            CycleStart = DateOnly.FromDateTime(anchor.AddMonths(months - 1).UtcDateTime),
            ServerCycleEndUtc = anchor.AddMonths(months),
            ServerCycleAnchorUtc = anchor,
            ServerAllocated = s.ServerAllocated,
            LastPollUtc = s.LastPollUtc,
            Revision = s.Revision + 1,   // a balance requested before the roll is out of date
        };
    }

    /// <param name="nowUtc">When the call finished: if credits have renewed since the last <see cref="Roll"/>, it counts in the new cycle.</param>
    public void RecordCall(int credits = 1, DateTimeOffset? nowUtc = null) => Update(s =>
    {
        s = RollServerCycle(s, nowUtc);
        s.Used += credits;
        s.Revision++;
        return s;
    });

    public void RecordTokenRefresh(bool countsAsCredit) => Update(s =>
    {
        s.TokenRefreshes++;
        if (countsAsCredit) s.Used++;
        return s;
    });

    public void RecordPoll(DateTimeOffset utc) => Update(s => { s.LastPollUtc = utc; return s; });

    public void MarkLimitReached() => Update(s => { s.LimitReached = true; return s; });

    /// <summary>
    /// Adopts SolarEdge's balance: its consumed count, allocation and cycle dates replace the local ones. The limit
    /// is "reached" when consumption is at SolarEdge's hard cap, or at the allocation (overage is never used: it's
    /// billed).
    /// </summary>
    /// <param name="revisionBefore">
    /// <see cref="Revision"/> from just before the balance was requested. If a call has been recorded since (by the
    /// <c>test</c> command, say), there's no telling whether the balance includes it; if another balance has been
    /// adopted, that one may be newer. Either way nothing is changed.
    /// </param>
    /// <returns>False if the balance was out of date and should be read again.</returns>
    public bool Sync(CreditBalance balance, DateTimeOffset nowUtc, long? revisionBefore = null)
    {
        var applied = false;
        Update(s =>
        {
            if (revisionBefore is { } before && s.Revision != before) return s;
            applied = true;
            return Adopt(s, balance, nowUtc);
        });
        return applied;
    }

    /// <summary>The balance couldn't be read: count locally until it can. SolarEdge's last known cycle and allocation are kept.</summary>
    public void MarkBalanceUnavailable()
    {
        if (BalanceAvailable) Update(s => { s.BalanceAvailable = false; return s; });
    }

    private static LedgerState Adopt(LedgerState s, CreditBalance balance, DateTimeOffset nowUtc)
    {
        var cycleStart = DateOnly.FromDateTime(balance.CycleStartUtc.UtcDateTime);
        var next = cycleStart == s.CycleStart ? s : new LedgerState { CycleStart = cycleStart, LastPollUtc = s.LastPollUtc, Revision = s.Revision };
        next.Used = (int)Math.Min(balance.Consumed, int.MaxValue);
        next.ServerAllocated = balance.Allocated is { } a ? (int)Math.Min(a, int.MaxValue) : null;
        next.ServerCycleEndUtc = balance.CycleEndUtc;
        next.ServerCycleAnchorUtc = balance.CycleEndUtc;
        next.Revision++;
        next.ServerBalance = balance;
        next.ServerSyncedUtc = nowUtc;
        next.BalanceAvailable = true;
        next.LimitReached = (balance.HardCap is { } cap && balance.Consumed >= cap)
                            || (balance.Allocated is { } alloc && balance.Consumed >= alloc);
        return next;
    }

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

    /// <summary>
    /// Adopts the on-disk state (another process may have written it). Every change is made to a freshly read copy
    /// under the file lock, so the file is always the newest, even when a sync has moved the cycle start earlier.
    /// </summary>
    private void Reload()
    {
        if (JsonFile.Read<LedgerState>(_path) is { } onDisk) _state = onDisk;
    }

    private sealed class LedgerState
    {
        public DateOnly CycleStart { get; set; }
        public int Used { get; set; }
        public int TokenRefreshes { get; set; }
        public bool LimitReached { get; set; }
        public DateTimeOffset? LastPollUtc { get; set; }
        public long Revision { get; set; }

        // From SolarEdge's credit balance (API 2.3.0), when it could be read.
        public int? ServerAllocated { get; set; }
        public DateTimeOffset? ServerCycleEndUtc { get; set; }
        public DateTimeOffset? ServerCycleAnchorUtc { get; set; }   // the last end SolarEdge itself reported
        public CreditBalance? ServerBalance { get; set; }
        public DateTimeOffset? ServerSyncedUtc { get; set; }
        public bool BalanceAvailable { get; set; }
    }
}
