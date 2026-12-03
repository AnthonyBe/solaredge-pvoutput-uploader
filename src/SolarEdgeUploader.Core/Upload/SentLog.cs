using System.Globalization;
using SolarEdgeUploader.Core.Data;

namespace SolarEdgeUploader.Core.Upload;

/// <summary>
/// The exact entry last sent (or permanently rejected) for each PVOutput status key. A status is uploaded again only
/// when its content changes, e.g. after SolarEdge revises a value.
/// </summary>
/// <remarks>
/// Entries are recorded in memory first. If writing the file fails, the log stays dirty and the write is retried on
/// the next pass (<see cref="Flush"/>), so statuses PVOutput already accepted aren't sent again.
/// </remarks>
public sealed class SentLog(string path)
{
    private readonly Lock _gate = new();
    private Dictionary<string, string>? _entries;
    private bool _dirty;

    private Dictionary<string, string> Entries => _entries ??= JsonFile.Read<Dictionary<string, string>>(path) ?? [];

    public bool IsCurrent(Status status)
    {
        lock (_gate) return Entries.TryGetValue(status.Key, out var sent) && sent == status.ToBatchEntry();
    }

    /// <summary>Records entries and writes the file. Throws if the write fails; the entries stay recorded and dirty.</summary>
    public void MarkSent(IEnumerable<string> entries)
    {
        lock (_gate)
        {
            foreach (var e in entries) Entries[KeyOf(e)] = e;
            _dirty = true;
            FlushLocked();
        }
    }

    /// <summary>Writes the file if an earlier write failed.</summary>
    public void Flush()
    {
        lock (_gate) FlushLocked();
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
            _dirty = true;
            FlushLocked();
        }
    }

    private void FlushLocked()
    {
        if (!_dirty) return;
        JsonFile.Write(path, Entries);
        _dirty = false;
    }

    /// <summary>"yyyyMMdd,HH:mm" from a batch entry.</summary>
    internal static string KeyOf(string entry)
    {
        var second = entry.IndexOf(',', entry.IndexOf(',', StringComparison.Ordinal) + 1);
        return second < 0 ? entry : entry[..second];
    }
}
