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
/// PVOutput's per-hour request limit. If PVOutput rejects a whole batch (HTTP 400), the batch is split to find the
/// bad status, which is logged and skipped so it can't block everything after it.
/// </summary>
public sealed class StatusUploader(IPvOutputApi api, SentLog sent, PvOutputOptions options, TimeProvider time, ILogger logger)
{
    private readonly Queue<DateTimeOffset> _requests = new();

    public async Task<UploadSummary> UploadAsync(IEnumerable<Status> statuses, CancellationToken ct)
    {
        var pending = statuses
            .Where(s => !sent.IsCurrent(s))
            .OrderBy(s => s.Date).ThenBy(s => s.Time)
            .Select(s => s.ToBatchEntry())
            .ToList();
        if (pending.Count == 0) return new UploadSummary(0, 0, 0, null);

        int sentCount = 0, rejected = 0;
        var queue = new Queue<List<string>>(pending.Chunk(options.BatchSize).Select(c => c.ToList()));

        while (queue.Count > 0)
        {
            if (!TryTakeRequestSlot())
                return Stop("PVOutput hourly request limit reached");

            var batch = queue.Peek();
            if (options.DryRun)
            {
                logger.LogInformation("DRY RUN >>> {Entries}", string.Join(';', batch));
                queue.Dequeue();
                sent.MarkSent(batch);
                sentCount += batch.Count;
                continue;
            }

            logger.LogInformation(">>> {Entries}", string.Join(';', batch));
            var result = await api.AddBatchStatusAsync(batch, ct);
            logger.LogInformation("<<< {Outcome} {Message}", result.Outcome,
                result.Message ?? string.Join(';', result.Accepted.Select(kv => $"{kv.Key},{(kv.Value ? 1 : 0)}")));

            switch (result.Outcome)
            {
                case BatchOutcome.Success:
                    queue.Dequeue();
                    sent.MarkSent(batch);
                    sentCount += batch.Count;
                    break;

                case BatchOutcome.Rejected when batch.Count > 1:
                    // Find the culprit: split and try each half.
                    queue.Dequeue();
                    var half = batch.Count / 2;
                    var rest = queue.ToList();
                    queue.Clear();
                    queue.Enqueue(batch[..half]);
                    queue.Enqueue(batch[half..]);
                    rest.ForEach(queue.Enqueue);
                    break;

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
                    return Stop($"PVOutput unreachable: {result.Message}");
            }
        }

        return new UploadSummary(sentCount, rejected, 0, null);

        UploadSummary Stop(string why)
        {
            var left = queue.Sum(b => b.Count);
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
