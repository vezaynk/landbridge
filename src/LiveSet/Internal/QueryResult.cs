using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// The rows one query shows: those that pass its filter, cut to its window. After <see cref="Reset"/> a change costs work
/// for the rows it touches, not for the rows the query reads. Not thread-safe.
/// </summary>
internal sealed class QueryResult<TRow, TKey>(IEqualityComparer<TRow> rowComparer)
    where TRow : notnull
    where TKey : notnull
{
    private readonly Dictionary<TKey, TRow> _shown = [];
    private Func<TRow, bool>? _filter;
    private SortedWindow? _window;

    /// <summary>
    /// Whether <see cref="Apply"/> can follow on from the last <see cref="Reset"/>. False until then, after
    /// <see cref="Show"/>, and after a filter or comparer threw halfway.
    /// </summary>
    public bool CanApply { get; private set; }

    /// <summary>Evaluates the whole query over <paramref name="rows"/> and returns what that changes.</summary>
    public ChangeSet<TRow, TKey>? Reset(
        IEnumerable<KeyValuePair<TKey, TRow>> rows, Func<TRow, bool>? filter, IComparer<TRow>? order, int offset, int? limit)
    {
        CanApply = false;
        _filter = filter;
        _window = limit is not null || offset > 0 ? new SortedWindow(order, offset, limit) : null;
        var matching = new Dictionary<TKey, TRow>();
        foreach (var (key, row) in rows)
        {
            if (filter is null || filter(row))
            {
                matching[key] = row;
            }
        }

        if (_window is not null)
        {
            _window.Load(matching);
            matching = _window.Slice();
        }

        var changes = ShowCore(matching);
        CanApply = true;
        return changes;
    }

    /// <summary>Shows exactly <paramref name="rows"/>, which were filtered and cut elsewhere.</summary>
    public ChangeSet<TRow, TKey>? Show(Dictionary<TKey, TRow> rows)
    {
        CanApply = false;
        return ShowCore(rows);
    }

    /// <summary>Applies changes to the rows given to <see cref="Reset"/> and returns what they change in the result.</summary>
    public ChangeSet<TRow, TKey>? Apply(IChangeSet<TRow, TKey> changes)
    {
        if (!CanApply)
        {
            throw new InvalidOperationException("The result has to be reset first.");
        }

        CanApply = false;
        ChangeSet<TRow, TKey>? output = null;
        if (_window is not null)
        {
            if (_window.Apply(changes, _filter))
            {
                output = ShowCore(_window.Slice());
            }
        }
        else
        {
            foreach (var change in changes)
            {
                var isShown = _shown.TryGetValue(change.Key, out var shown);
                if (change.Reason != ChangeReason.Remove && (_filter is null || _filter(change.Current)))
                {
                    if (isShown && rowComparer.Equals(shown!, change.Current))
                    {
                        continue;
                    }

                    _shown[change.Key] = change.Current;
                    (output ??= []).Add(isShown
                        ? new Change<TRow, TKey>(ChangeReason.Update, change.Key, change.Current, Optional.Some(shown!))
                        : new Change<TRow, TKey>(ChangeReason.Add, change.Key, change.Current));
                }
                else if (isShown)
                {
                    _shown.Remove(change.Key);
                    (output ??= []).Add(new Change<TRow, TKey>(ChangeReason.Remove, change.Key, shown!));
                }
            }
        }

        CanApply = true;
        return output;
    }

    private ChangeSet<TRow, TKey>? ShowCore(Dictionary<TKey, TRow> target)
    {
        ChangeSet<TRow, TKey>? output = null;
        List<TKey>? removed = null;
        foreach (var key in _shown.Keys)
        {
            if (!target.ContainsKey(key))
            {
                (removed ??= []).Add(key);
            }
        }

        foreach (var key in removed ?? [])
        {
            if (_shown.Remove(key, out var previous))
            {
                (output ??= []).Add(new Change<TRow, TKey>(ChangeReason.Remove, key, previous));
            }
        }

        foreach (var (key, next) in target)
        {
            if (!_shown.TryGetValue(key, out var existing))
            {
                (output ??= []).Add(new Change<TRow, TKey>(ChangeReason.Add, key, next));
            }
            else if (!rowComparer.Equals(existing, next))
            {
                (output ??= []).Add(new Change<TRow, TKey>(ChangeReason.Update, key, next, Optional.Some(existing)));
            }
            else
            {
                continue;
            }

            _shown[key] = next;
        }

        return output;
    }

    /// <summary>Every matching row, kept sorted by (order, key, insertion sequence) so a change costs O(log n) to place.</summary>
    private sealed class SortedWindow(IComparer<TRow>? order, int offset, int? limit)
    {
        // Rows past this many positions are outside the window; null when there is no limit (offset only).
        private readonly long? _end = limit is { } max ? (long)offset + max : null;
        private readonly EntryComparer _comparer = new(order);
        private Dictionary<TKey, Entry> _entries = [];
        private SortedSet<Entry> _sorted = [];
        private long _nextSequence;

        // The last row inside a full window. When every changed row sorts after it both before and after the change, the
        // window's rows are untouched.
        private Entry? _boundary;

        public void Load(Dictionary<TKey, TRow> rows)
        {
            _entries = new Dictionary<TKey, Entry>(rows.Count);
            foreach (var (key, row) in rows)
            {
                _entries.Add(key, new Entry(key, row, _nextSequence++));
            }

            Sort();
        }

        /// <summary>Whether the window may have changed.</summary>
        public bool Apply(IChangeSet<TRow, TKey> changes, Func<TRow, bool>? filter)
        {
            // A batch that rewrites a large share of the rows (the initial load, a reset) is cheaper to apply to the key
            // map and re-sort in one pass than to place row by row.
            var rebuild = changes.Count > 32 && changes.Count >= _entries.Count / 2;
            var isTouched = rebuild;
            foreach (var change in changes)
            {
                var existed = _entries.Remove(change.Key, out var previous);
                if (existed)
                {
                    isTouched = isTouched || IsInside(previous);

                    // A comparer that is not deterministic can leave the entry unfindable; fall back to re-sorting from
                    // the key map rather than letting the set drift.
                    rebuild = rebuild || !_sorted.Remove(previous);
                }

                if (change.Reason == ChangeReason.Remove || (filter is not null && !filter(change.Current)))
                {
                    continue;
                }

                var next = new Entry(change.Key, change.Current, existed ? previous.Sequence : _nextSequence++);
                _entries[change.Key] = next;
                if (!rebuild)
                {
                    _sorted.Add(next);
                }

                isTouched = isTouched || IsInside(next);
            }

            if (rebuild)
            {
                Sort();
            }

            return isTouched || rebuild;
        }

        public Dictionary<TKey, TRow> Slice()
        {
            var rows = new Dictionary<TKey, TRow>();
            _boundary = null;
            long position = 0;
            foreach (var entry in _sorted)
            {
                if (position >= _end)
                {
                    break;
                }

                if (position >= offset)
                {
                    rows[entry.Key] = entry.Row;
                }

                position++;
                if (position == _end)
                {
                    _boundary = entry;
                }
            }

            return rows;
        }

        private bool IsInside(Entry entry) => _boundary is not { } last || _comparer.Compare(entry, last) <= 0;

        // The SortedSet constructor sorts once and builds a balanced tree in O(n), far cheaper than n inserts.
        private void Sort() => _sorted = new SortedSet<Entry>(_entries.Values, _comparer);
    }

    /// <param name="Sequence">Insertion order of the key, kept across updates; the last tie-breaker.</param>
    private readonly record struct Entry(TKey Key, TRow Row, long Sequence);

    /// <summary>Orders by the query order, then by key, then by <see cref="Entry.Sequence"/>, so two rows never compare equal.</summary>
    private sealed class EntryComparer(IComparer<TRow>? order) : IComparer<Entry>
    {
        private static readonly Comparer<TKey> KeyTieBreaker = Comparer<TKey>.Default;

        // Comparer<TKey>.Default throws ArgumentException for keys that implement neither comparable interface. The
        // first throw turns key comparison off for TKey; every earlier attempt also threw (and counted as a tie), so
        // ordering is stable. Any other exception from a key's CompareTo propagates and errors the query.
        private static volatile bool KeysComparable = true;

        public int Compare(Entry x, Entry y)
        {
            var c = order?.Compare(x.Row, y.Row) ?? 0;
            if (c != 0)
            {
                return c;
            }

            if (KeysComparable)
            {
                try
                {
                    c = KeyTieBreaker.Compare(x.Key, y.Key);
                }
                catch (ArgumentException)
                {
                    KeysComparable = false;
                    c = 0;
                }

                if (c != 0)
                {
                    return c;
                }
            }

            return x.Sequence.CompareTo(y.Sequence);
        }
    }
}
