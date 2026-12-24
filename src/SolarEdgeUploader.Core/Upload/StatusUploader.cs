using Microsoft.Extensions.Logging;
using SolarEdgeUploader.Core.Config;

namespace SolarEdgeUploader.Core.Upload;

/// <summary>Outcome of one upload pass.</summary>
/// <param name="FirstSent">Oldest status PVOutput accepted in this pass, as local "yyyy-MM-dd HH:mm"; null if none.</param>
/// <param name="LastSent">Newest status PVOutput accepted in this pass.</param>
/// <param name="FirstPending">Oldest status still waiting, if known.</param>
/// <param name="RetryAtUtc">When to try the pending statuses again; null if there are none.</param>
/// <param name="DoneByUtc">
/// Set only when the program's own hourly cap paused the upload: about when everything now pending will have been sent.
/// </param>
public sealed record UploadSummary(int Sent, int Rejected, int Pending, string? StoppedBecause, string? FirstSent = null, string? LastSent = null,
    string? FirstPending = null, DateTimeOffset? RetryAtUtc = null, DateTimeOffset? DoneByUtc = null)
{
    public bool HasPending => Pending > 0;
}

/// <summary>
/// Sends statuses that PVOutput hasn't got yet (or that changed) with <c>addbatchstatus</c>, oldest first, within
/// <c>PvOutput.MaxRequestsPerHour</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Only statuses PVOutput lists in its reply are recorded as sent; anything it doesn't confirm stays pending.</item>
/// <item>If PVOutput rejects a whole batch (HTTP 400), the batch is split to find the bad status, which is logged and
/// skipped so it can't block everything after it. A split that's interrupted (e.g. by the hourly cap) is resumed on the
/// next pass rather than started again.</item>
/// <item>Dry runs are tracked in memory only, so turning <c>DryRun</c> off uploads everything for real.</item>
/// </list>
/// </remarks>
public sealed class StatusUploader(IPvOutputApi api, SentLog sent, PvOutputOptions options, TimeProvider time, ILogger logger)
{
    /// <summary>How soon to try again after PVOutput couldn't take an upload.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    private readonly Queue<DateTimeOffset> _requests = new();
    private readonly Dictionary<string, string> _dryRunShown = [];
    private List<List<string>> _carryOver = [];

    public async Task<UploadSummary> UploadAsync(IEnumerable<Status> statuses, CancellationToken ct)
    {
        sent.Flush();
        var pending = statuses
            .Where(s => !sent.IsCurrent(s) && !(options.DryRun && _dryRunShown.TryGetValue(s.Key, out var shown) && shown == s.ToBatchEntry()))
            .OrderBy(s => s.Date).ThenBy(s => s.Time)
            .Select(s => s.ToBatchEntry())
            .ToList();
        if (pending.Count == 0)
        {
            _carryOver = [];
            return new UploadSummary(0, 0, 0, null);
        }

        var queue = new Queue<List<string>>(BuildBatches(pending));
        _carryOver = [];

        int sentCount = 0, rejected = 0;
        var unconfirmed = new List<string>();
        string? firstKey = null, lastKey = null;
        while (queue.Count > 0)
        {
            var batch = queue.Peek();
            if (options.DryRun)
            {
                logger.LogInformation("DRY RUN >>> {Entries}", string.Join(';', batch));
                batch.ForEach(e => _dryRunShown[SentLog.KeyOf(e)] = e);
                queue.Dequeue();
                CountSent(batch);
                continue;
            }

            if (!TryTakeRequestSlot())
                return StopAtHourlyCap();

            logger.LogInformation(">>> {Entries}", string.Join(';', batch));
            var result = await api.AddBatchStatusAsync(batch, ct);
            logger.LogInformation("<<< {Outcome} {Message}", result.Outcome,
                result.Message ?? string.Join(';', result.Accepted.Select(kv => $"{kv.Key},{(kv.Value ? 1 : 0)}")));

            switch (result.Outcome)
            {
                case BatchOutcome.Success:
                {
                    queue.Dequeue();
                    var confirmed = batch.Where(e => result.Accepted.ContainsKey(SentLog.KeyOf(e))).ToList();
                    if (confirmed.Count > 0) sent.MarkSent(confirmed);
                    CountSent(confirmed);
                    var missing = batch.Count - confirmed.Count;
                    if (missing > 0)
                    {
                        unconfirmed.AddRange(batch.Except(confirmed));
                        logger.LogWarning("PVOutput didn't confirm {Missing} of {Count} statuses; they stay pending", missing, batch.Count);
                    }
                    if (confirmed.Count == 0) return Stop("PVOutput's reply didn't confirm any status");
                    break;
                }

                case BatchOutcome.Rejected when batch.Count > 1:
                {
                    // Find the culprit: split and try each half first.
                    queue.Dequeue();
                    var half = batch.Count / 2;
                    var rest = queue.ToList();
                    queue.Clear();
                    queue.Enqueue(batch[..half]);
                    queue.Enqueue(batch[half..]);
                    rest.ForEach(queue.Enqueue);
                    break;
                }

                case BatchOutcome.Rejected:
                    logger.LogWarning("PVOutput rejected {Entry}: {Message}. Skipping it.", batch[0], result.Message);
                    queue.Dequeue();
                    sent.MarkSent(batch);
                    rejected++;
                    break;

                case BatchOutcome.Unauthorized:
                    return Stop($"PVOutput refused the API key or system id: {result.Message}");
                case BatchOutcome.RateLimited:
                    return Stop($"PVOutput rate limit: {result.Message}");
                default:
                    return Stop($"PVOutput unreachable or unexpected reply: {result.Message}");
            }
        }

        return Summary(null) with { RetryAtUtc = unconfirmed.Count > 0 ? time.GetUtcNow() + RetryDelay : null };

        void CountSent(List<string> entries)
        {
            sentCount += entries.Count;
            foreach (var key in entries.Select(SentLog.KeyOf))
            {
                if (firstKey is null || string.CompareOrdinal(key, firstKey) < 0) firstKey = key;
                if (lastKey is null || string.CompareOrdinal(key, lastKey) > 0) lastKey = key;
            }
        }

        UploadSummary Summary(string? why)
        {
            var left = queue.SelectMany(b => b).Concat(unconfirmed).ToList();
            return new UploadSummary(sentCount, rejected, left.Count, why, Readable(firstKey), Readable(lastKey),
                Readable(left.Select(SentLog.KeyOf).Min(StringComparer.Ordinal)));
        }

        UploadSummary Stop(string why)
        {
            _carryOver = queue.ToList();
            return Summary(why) with { RetryAtUtc = time.GetUtcNow() + RetryDelay };
        }

        // Waits until enough of the hour's requests have expired to send the rest (or a full hour's worth) in one go, but
        // never much longer than for the first, in case they're spread out and the oldest day is about to be too old.
        UploadSummary StopAtHourlyCap()
        {
            var cap = options.MaxRequestsPerHour;
            var batches = queue.Count + (unconfirmed.Count + options.BatchSize - 1) / options.BatchSize;
            var retryAt = RetryAt(_requests, batches);
            return Stop($"this hour's {cap} PVOutput requests are used up (PvOutput.MaxRequestsPerHour)") with
            {
                RetryAtUtc = retryAt,
                DoneByUtc = EstimateDone(batches),
            };
        }
    }

    private DateTimeOffset RetryAt(Queue<DateTimeOffset> requests, int batches)
    {
        var enough = requests.ElementAt(Math.Min(batches, options.MaxRequestsPerHour) - 1);
        var latest = requests.Peek() + RetryDelay;
        return (enough < latest ? enough : latest) + TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1);
    }

    /// <summary>When the last batch goes, following the same retries as the real thing and assuming each request succeeds at once.</summary>
    private DateTimeOffset EstimateDone(int batches)
    {
        var requests = new Queue<DateTimeOffset>(_requests);
        while (true)
        {
            var at = RetryAt(requests, batches);
            while (requests.Count > 0 && at - requests.Peek() >= TimeSpan.FromHours(1)) requests.Dequeue();
            for (; batches > 0 && requests.Count < options.MaxRequestsPerHour; batches--) requests.Enqueue(at);
            if (batches == 0) return at;
        }
    }

    /// <summary>"yyyyMMdd,HH:mm" as "yyyy-MM-dd HH:mm", the way the rest of the log shows times.</summary>
    private static string? Readable(string? key) => key is { Length: 14 } ? $"{key[..4]}-{key[4..6]}-{key[6..8]} {key[9..]}" : key;

    /// <summary>
    /// Batches in strict time order. Entries from a batch split on an earlier pass (still pending in their current
    /// form) stay together as far as time order allows, so an interrupted bisection resumes; everything else goes in
    /// normal-size batches. A carried batch is only broken where an older or newer pending entry falls inside it.
    /// </summary>
    private List<List<string>> BuildBatches(List<string> pendingInTimeOrder)
    {
        var carriedBatchOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < _carryOver.Count; i++)
            foreach (var e in _carryOver[i])
                carriedBatchOf.TryAdd(e, i);

        var batches = new List<List<string>>();
        var current = new List<string>();
        var currentId = int.MinValue;
        foreach (var entry in pendingInTimeOrder)
        {
            var id = carriedBatchOf.TryGetValue(entry, out var i) ? i : -1;
            if (current.Count > 0 && (id != currentId || (id == -1 && current.Count == options.BatchSize)))
            {
                batches.Add(current);
                current = [];
            }
            currentId = id;
            current.Add(entry);
        }
        if (current.Count > 0) batches.Add(current);
        return batches;
    }

    /// <summary>Sliding one-hour window capped at PvOutput.MaxRequestsPerHour.</summary>
    private bool TryTakeRequestSlot()
    {
        var now = time.GetUtcNow();
        while (_requests.Count > 0 && now - _requests.Peek() >= TimeSpan.FromHours(1)) _requests.Dequeue();
        if (_requests.Count >= options.MaxRequestsPerHour) return false;
        _requests.Enqueue(now);
        return true;
    }
}
