using System.Globalization;
using SolarEdgeUploader.Core.Time;

namespace SolarEdgeUploader.Core.Data;

/// <summary>
/// Fetched SolarEdge buckets, one JSON file per local day (<c>buckets-yyyy-MM-dd.json</c>). Statuses are always
/// rebuilt from here, so a revised SolarEdge value or a restart never loses the day's running energy total.
/// </summary>
public sealed class BucketStore(string directory, DaylightWindows days)
{
    private const string Prefix = "buckets-";
    private readonly Lock _gate = new();

    /// <summary>Merges buckets in; returns the local dates that changed.</summary>
    public IReadOnlySet<DateOnly> Merge(IEnumerable<Bucket> buckets)
    {
        var changed = new HashSet<DateOnly>();
        lock (_gate)
        {
            foreach (var group in buckets.GroupBy(b => days.LocalDate(b.StartUtc)))
            {
                var day = LoadLocked(group.Key);
                var dirty = false;
                foreach (var b in group)
                {
                    var merged = day.TryGetValue(b.StartUtc, out var existing) ? existing.MergeWith(b) : b;
                    if (merged != existing) { day[b.StartUtc] = merged; dirty = true; }
                }
                if (!dirty) continue;
                JsonFile.Write(PathFor(group.Key), day.Values.OrderBy(b => b.StartUtc).ToList());
                changed.Add(group.Key);
            }
        }
        return changed;
    }

    /// <summary>The day's buckets in time order.</summary>
    public IReadOnlyList<Bucket> Load(DateOnly date)
    {
        lock (_gate) return LoadLocked(date).Values.OrderBy(b => b.StartUtc).ToList();
    }

    public IReadOnlyList<DateOnly> StoredDates()
    {
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, Prefix + "*.json")
            .Select(f => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(f)[Prefix.Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateOnly?)null)
            .OfType<DateOnly>()
            .Order()
            .ToList();
    }

    /// <summary>Deletes days older than <paramref name="oldestToKeep"/>.</summary>
    public void Prune(DateOnly oldestToKeep)
    {
        lock (_gate)
            foreach (var d in StoredDates().Where(d => d < oldestToKeep))
                File.Delete(PathFor(d));
    }

    private Dictionary<DateTimeOffset, Bucket> LoadLocked(DateOnly date) =>
        (JsonFile.Read<List<Bucket>>(PathFor(date)) ?? []).ToDictionary(b => b.StartUtc);

    private string PathFor(DateOnly date) => Path.Combine(directory, Prefix + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json");
}
