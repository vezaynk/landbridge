namespace ElectricSql.Internal;

/// <summary>Drops live changes already included in a subset snapshot. Port of the TypeScript client's <c>SnapshotTracker</c>.</summary>
internal sealed class SnapshotTracker
{
    private readonly Dictionary<long, Entry> _active = [];

    public bool IsEmpty => _active.Count == 0;

    public void Add(SnapshotMetadata metadata, HashSet<string> keys) =>
        _active[metadata.SnapshotMark] = new Entry(metadata.Xmin, metadata.Xmax, [.. metadata.XipList], keys, ParseLsn(metadata.DatabaseLsn));

    public void Clear() => _active.Clear();

    public bool ShouldReject(ChangeMessage message)
    {
        if (_active.Count == 0)
        {
            return false;
        }

        var txids = message.Txids;
        if (txids.Count == 0)
        {
            return false;
        }

        // Once a transaction at or past a snapshot's xmax arrives, every later change postdates that snapshot.
        foreach (var (mark, entry) in _active.ToList())
        {
            if (LatestXid8(txids, entry.Xmax) >= entry.Xmax)
            {
                _active.Remove(mark);
            }
        }

        foreach (var entry in _active.Values)
        {
            if (!entry.Keys.Contains(message.Key))
            {
                continue;
            }

            var xid = LatestXid8(txids, entry.Xmax);
            if (xid < entry.Xmin || (xid < entry.Xmax && !entry.Xip.Contains(xid)))
            {
                return true;
            }
        }

        return false;
    }

    public void LastSeenLsn(string? lsn)
    {
        if (_active.Count == 0 || ParseLsn(lsn) is not { } seen)
        {
            return;
        }

        foreach (var (mark, entry) in _active.ToList())
        {
            if (entry.DatabaseLsn is { } db && db <= seen)
            {
                _active.Remove(mark);
            }
        }
    }

    // Electric sends 32-bit xids in change headers; widen them relative to the snapshot's 64-bit xid8 values.
    private static ulong LatestXid8(IReadOnlyList<long> txids, ulong reference)
    {
        ulong latest = 0;
        var any = false;
        foreach (var xid in txids)
        {
            var delta = unchecked((int)((ulong)xid - reference));
            var xid8 = unchecked((ulong)((long)reference + delta));
            if (!any || xid8 > latest)
            {
                latest = xid8;
                any = true;
            }
        }

        return latest;
    }

    private static ulong? ParseLsn(string? lsn) => ulong.TryParse(lsn, out var value) ? value : null;

    private sealed record Entry(ulong Xmin, ulong Xmax, HashSet<ulong> Xip, HashSet<string> Keys, ulong? DatabaseLsn);
}
