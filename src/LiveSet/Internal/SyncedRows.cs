using System.Diagnostics.CodeAnalysis;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// The rows a table's source has, before unsaved changes and <c>VisibleWhen</c>. Nearly all of them are also the rows the
/// table shows, which are in its own cache already, so this holds only the ones that differ and reads the others there.
/// </summary>
/// <remarks>
/// <para>
/// A new source starts with rows of its own, since the table still shows those of the source before it.
/// <see cref="ShareWithShown"/> drops the ones that are shown once the table has switched. From then on, the table calls
/// <see cref="KeepBeforeShowing"/> before it changes any row it shows, and <see cref="DropShown"/> after, so a row reads
/// the same here whatever the table does.
/// </para>
/// <para>Guarded by the scope's gate, like the table.</para>
/// </remarks>
/// <param name="shown">The rows the table shows.</param>
/// <param name="keyComparer">Compares keys.</param>
/// <param name="isCopy">Whether a row is a copy of another, so that either will do.</param>
/// <param name="own">The rows to start with.</param>
internal sealed class SyncedRows<TRow, TKey>(
    SourceCache<TRow, TKey> shown, IEqualityComparer<TKey> keyComparer, Func<TRow, TRow, bool> isCopy, Dictionary<TKey, TRow>? own = null)
    where TRow : notnull
    where TKey : notnull
{
    // All rows, until they are shared.
    private Dictionary<TKey, TRow>? _own = own ?? new(keyComparer);

    // Once they are: the synced row of each key where it isn't the row shown. None: shown, but not synced.
    private Dictionary<TKey, Optional<TRow>> _different = new(keyComparer);

    /// <summary>How many rows are held here rather than read from the shown ones.</summary>
    public int HeldCount => _own?.Count ?? _different.Count;

    public TRow this[TKey key]
    {
        set
        {
            if (_own is { } own)
            {
                own[key] = value;
            }
            else
            {
                _different[key] = Optional.Some(value);
            }
        }
    }

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TRow row)
    {
        if (_own is { } own)
        {
            return own.TryGetValue(key, out row);
        }

        if (!_different.TryGetValue(key, out var found))
        {
            found = shown.Lookup(key);
        }

        row = found.HasValue ? found.Value : default;
        return found.HasValue;
    }

    public bool ContainsKey(TKey key) => TryGetValue(key, out _);

    public bool Remove(TKey key)
    {
        if (_own is { } own)
        {
            return own.Remove(key);
        }

        if (!ContainsKey(key))
        {
            return false;
        }

        _different[key] = Optional<TRow>.None;
        return true;
    }

    /// <summary>A copy of all rows.</summary>
    public Dictionary<TKey, TRow> ToDictionary()
    {
        if (_own is { } own)
        {
            return new(own, keyComparer);
        }

        var rows = new Dictionary<TKey, TRow>(shown.KeyValues, keyComparer);
        foreach (var (key, row) in _different)
        {
            if (row.HasValue)
            {
                rows[key] = row.Value;
            }
            else
            {
                rows.Remove(key);
            }
        }

        return rows;
    }

    /// <summary>The keys of all rows. May include keys of rows that are shown but not synced.</summary>
    public IEnumerable<TKey> KeysAndShownKeys => _own is { } own
        ? own.Keys
        : shown.Keys.Concat(_different.Keys.Where(key => !shown.Lookup(key).HasValue));

    /// <summary>Holds on to the synced rows of <paramref name="keys"/>, whose shown rows are about to change.</summary>
    public void KeepBeforeShowing(IEnumerable<TKey>? keys)
    {
        if (_own is not null || keys is null)
        {
            return;
        }

        foreach (var key in keys)
        {
            if (!_different.ContainsKey(key))
            {
                _different.Add(key, shown.Lookup(key));
            }
        }
    }

    /// <summary>Lets go of the rows of <paramref name="keys"/> that are shown now.</summary>
    public void DropShown(IEnumerable<TKey> keys)
    {
        if (_own is not null || _different.Count == 0)
        {
            return;
        }

        foreach (var key in keys)
        {
            if (_different.TryGetValue(key, out var synced) && IsSame(synced, shown.Lookup(key)))
            {
                _different.Remove(key);
            }
        }

        // A large change passes through here, and a dictionary never shrinks by itself.
        if (_different.Count == 0 && _different.EnsureCapacity(0) > 64)
        {
            _different = new(keyComparer);
        }
    }

    /// <summary>Lets go of every row that is shown. Rows that are values are kept: sharing them would save nothing.</summary>
    public void ShareWithShown()
    {
        if (_own is not { } own || typeof(TRow).IsValueType)
        {
            return;
        }

        var different = new Dictionary<TKey, Optional<TRow>>(keyComparer);
        foreach (var (key, row) in own)
        {
            if (!IsSame(Optional.Some(row), shown.Lookup(key)))
            {
                different.Add(key, Optional.Some(row));
            }
        }

        foreach (var key in shown.Keys)
        {
            if (!own.ContainsKey(key))
            {
                different.Add(key, Optional<TRow>.None);
            }
        }

        _different = different;
        _own = null;
    }

    private bool IsSame(Optional<TRow> synced, Optional<TRow> shown) =>
        synced.HasValue == shown.HasValue && (!synced.HasValue || ReferenceEquals(synced.Value, shown.Value) || isCopy(synced.Value, shown.Value));
}
