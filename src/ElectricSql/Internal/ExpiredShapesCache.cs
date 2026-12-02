namespace ElectricSql.Internal;

/// <summary>
/// Remembers handles that received 409 so a stale CDN response for the old handle can be detected and bypassed.
/// One per <see cref="ElectricClient"/> (or standalone stream), so unrelated clients never share state. Bounded LRU.
/// </summary>
internal sealed class ExpiredShapesCache
{
    private const int MaxEntries = 250;
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Handle, long LastUsed)> _entries = new(StringComparer.Ordinal);
    private long _clock;

    public string? GetExpiredHandle(string shapeKey)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(shapeKey, out var entry))
            {
                return null;
            }

            _entries[shapeKey] = entry with { LastUsed = ++_clock };
            return entry.Handle;
        }
    }

    public void MarkExpired(string shapeKey, string handle)
    {
        lock (_gate)
        {
            _entries[shapeKey] = (handle, ++_clock);
            if (_entries.Count > MaxEntries)
            {
                _entries.Remove(_entries.MinBy(e => e.Value.LastUsed).Key);
            }
        }
    }

    public void Delete(string shapeKey)
    {
        lock (_gate)
        {
            _entries.Remove(shapeKey);
        }
    }
}
