using System.Globalization;
using SolarEdgeUploader.Core.Data;

namespace SolarEdgeUploader.Core.Upload;

/// <summary>
/// The exact entry last sent (or permanently rejected) for each PVOutput status key (<c>sent.json</c>). A status is
/// uploaded again only when its content changes, e.g. after SolarEdge revises a value.
/// </summary>
public sealed class SentLog(string path)
{
    private readonly Lock _gate = new();
    private Dictionary<string, string>? _entries;

    private Dictionary<string, string> Entries => _entries ??= JsonFile.Read<Dictionary<string, string>>(path) ?? [];

    public bool IsCurrent(Status status)
    {
        lock (_gate) return Entries.TryGetValue(status.Key, out var sent) && sent == status.ToBatchEntry();
    }

    public void MarkSent(IEnumerable<string> entries)
    {
        lock (_gate)
        {
            foreach (var e in entries) Entries[KeyOf(e)] = e;
            JsonFile.Write(path, Entries);
        }
    }

    public int Count { get { lock (_gate) return Entries.Count; } }

    /// <summary>Forgets statuses before <paramref name="oldestToKeep"/>.</summary>
    public void Prune(DateOnly oldestToKeep)
    {
        lock (_gate)
        {
            var cutoff = oldestToKeep.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var old = Entries.Keys.Where(k => string.CompareOrdinal(k[..8], cutoff) < 0).ToList();
            if (old.Count == 0) return;
            old.ForEach(k => Entries.Remove(k));
            JsonFile.Write(path, Entries);
        }
    }

    private static string KeyOf(string entry)
    {
        var second = entry.IndexOf(',', entry.IndexOf(',', StringComparison.Ordinal) + 1);
        return second < 0 ? entry : entry[..second];
    }
}
