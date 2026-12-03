using Microsoft.Extensions.Logging;
using SolarEdgeUploader.Core.Config;

namespace SolarEdgeUploader.Core.Upload;

/// <summary>Outcome of one upload pass.</summary>
public sealed record UploadSummary(int Sent, int Rejected, int Pending, string? StoppedBecause)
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

        // Resume batches split on an earlier pass (keeping only entries still pending, in their current form),
        // then everything else in normal-size batches.
        var pendingSet = pending.ToHashSet(StringComparer.Ordinal);
        var carried = _carryOver.Select(b => b.Where(pendingSet.Contains).ToList()).Where(b => b.Count > 0).ToList();
        var inCarried = carried.SelectMany(b => b).ToHashSet(StringComparer.Ordinal);
        var queue = new Queue<List<string>>(carried.Concat(
            pending.Where(e => !inCarried.Contains(e)).Chunk(options.BatchSize).Select(c => c.ToList())));
        _carryOver = [];

        int sentCount = 0, rejected = 0, unconfirmed = 0;
        while (queue.Count > 0)
        {
            var batch = queue.Peek();
            if (options.DryRun)
            {
                logger.LogInformation("DRY RUN >>> {Entries}", string.Join(';', batch));
                batch.ForEach(e => _dryRunShown[SentLog.KeyOf(e)] = e);
                queue.Dequeue();
                sentCount += batch.Count;
                continue;
            }

            if (!TryTakeRequestSlot())
                return Stop("PVOutput hourly request limit reached");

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
                    sentCount += confirmed.Count;
                    var missing = batch.Count - confirmed.Count;
                    if (missing > 0)
                    {
                        unconfirmed += missing;
                        logger.LogWarning("PVOutput didn't confirm {Missing} of {Count} statuses; they'll be sent again later", missing, batch.Count);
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

        return new UploadSummary(sentCount, rejected, unconfirmed, null);

        UploadSummary Stop(string why)
        {
            _carryOver = queue.ToList();
            var left = queue.Sum(b => b.Count) + unconfirmed;
            logger.LogWarning("Upload paused with {Pending} statuses pending: {Reason}", left, why);
            return new UploadSummary(sentCount, rejected, left, why);
        }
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
