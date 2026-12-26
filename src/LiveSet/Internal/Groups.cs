using System.Runtime.InteropServices;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>The groups of one <c>GroupBy</c> subscription. Not thread-safe.</summary>
internal sealed class Groups<TRow, TKey, TGroupKey, TResult>(Func<TRow, TGroupKey> groupKey, LiveGroupItem<TRow, TGroupKey, TResult> item)
    where TRow : notnull
    where TKey : notnull
    where TGroupKey : notnull
    where TResult : notnull
{
    // The row as it was added: a change's own Previous may be a version that an equality check kept from getting here.
    private readonly Dictionary<TKey, (TRow Row, Group Group)> _rows = [];
    private readonly Dictionary<TGroupKey, Group> _groups = [];

    public IChangeSet<TResult, TGroupKey> Apply(IChangeSet<TRow, TKey> changes)
    {
        HashSet<Group> touched = [];
        foreach (var change in changes)
        {
            if (_rows.Remove(change.Key, out var before))
            {
                before.Group.Remove(before.Row);
                touched.Add(before.Group);
            }

            if (change.Reason != ChangeReason.Remove)
            {
                var key = groupKey(change.Current);
                ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(_groups, key, out _);
                group ??= new Group(key, item);
                group.Add(change.Current);
                touched.Add(group);
                _rows.Add(change.Key, (change.Current, group));
            }
        }

        var output = new ChangeSet<TResult, TGroupKey>();
        foreach (var group in touched)
        {
            var shown = group.Shown;
            if (group.Count == 0)
            {
                _groups.Remove(group.Key);
                if (shown.HasValue)
                {
                    output.Add(new Change<TResult, TGroupKey>(ChangeReason.Remove, group.Key, shown.Value));
                }

                continue;
            }

            var next = group.Item();
            if (!shown.HasValue)
            {
                output.Add(new Change<TResult, TGroupKey>(ChangeReason.Add, group.Key, next));
            }
            else if (!EqualityComparer<TResult>.Default.Equals(shown.Value, next))
            {
                output.Add(new Change<TResult, TGroupKey>(ChangeReason.Update, group.Key, next, shown));
            }
            else
            {
                continue;
            }

            group.Shown = Optional.Some(next);
        }

        return output;
    }

    private sealed class Group
    {
        private readonly RunningTotal<TRow>[] _totals;
        private readonly Func<TGroupKey, TResult> _item;

        public Group(TGroupKey key, LiveGroupItem<TRow, TGroupKey, TResult> item)
        {
            Key = key;
            (_totals, _item) = item.Start();
        }

        public TGroupKey Key { get; }

        public int Count { get; private set; }

        /// <summary>The item subscribers have.</summary>
        public Optional<TResult> Shown { get; set; }

        public TResult Item() => _item(Key);

        public void Add(TRow row)
        {
            Count++;
            foreach (var total in _totals)
            {
                total.Add(row);
            }
        }

        public void Remove(TRow row)
        {
            Count--;
            foreach (var total in _totals)
            {
                total.Remove(row);
            }
        }
    }
}

/// <summary>A total that follows the rows of one group.</summary>
internal abstract class RunningTotal<TRow>
{
    public abstract void Add(TRow row);

    /// <summary>Takes out a row that was added before.</summary>
    public abstract void Remove(TRow row);
}

/// <inheritdoc/>
internal abstract class RunningTotal<TRow, TValue> : RunningTotal<TRow>
{
    /// <summary>The total. Read only while the group has rows.</summary>
    public abstract TValue Value { get; }
}

internal sealed class CountTotal<TRow>(Func<TRow, bool>? predicate) : RunningTotal<TRow, int>
{
    private int _count;

    public override int Value => _count;

    public override void Add(TRow row) => _count += predicate is null || predicate(row) ? 1 : 0;

    public override void Remove(TRow row) => _count -= predicate is null || predicate(row) ? 1 : 0;
}

internal sealed class LongSumTotal<TRow>(Func<TRow, long?> value) : RunningTotal<TRow, long>
{
    // Wider than the result, so that the order in which rows come and go can't overflow it.
    private Int128 _sum;

    public override long Value => checked((long)_sum);

    public override void Add(TRow row) => _sum += value(row) ?? 0;

    public override void Remove(TRow row) => _sum -= value(row) ?? 0;
}

internal sealed class DecimalSumTotal<TRow>(Func<TRow, decimal?> value) : RunningTotal<TRow, decimal>
{
    private decimal _sum;

    /// <summary>How many rows have a value.</summary>
    public int Count { get; private set; }

    public override decimal Value => _sum;

    public override void Add(TRow row)
    {
        if (value(row) is { } added)
        {
            _sum += added;
            Count++;
        }
    }

    public override void Remove(TRow row)
    {
        if (value(row) is { } removed)
        {
            _sum -= removed;
            Count--;
        }
    }
}

internal sealed class AverageTotal<TRow, TValue>(Func<TRow, decimal?> value, Func<decimal?, TValue> result) : RunningTotal<TRow, TValue>
{
    private readonly DecimalSumTotal<TRow> _sum = new(value);

    public override TValue Value => result(_sum.Count == 0 ? null : _sum.Value / _sum.Count);

    public override void Add(TRow row) => _sum.Add(row);

    public override void Remove(TRow row) => _sum.Remove(row);
}

/// <summary>
/// The first value in an order. Keeps every distinct value, so the next one is known when the first goes. That includes
/// values the order treats as equal ("a" and "A"), so that the one shown is always a row's.
/// </summary>
internal sealed class FirstTotal<TRow, TValue>(Func<TRow, TValue> value, IComparer<TValue> order) : RunningTotal<TRow, TValue>
{
    private readonly SortedSet<Entry> _values = new(Comparer<Entry>.Create((a, b) => order.Compare(a.Value, b.Value)));

    public override TValue Value => _values.Min is { } first ? first.Value : default!;

    public override void Add(TRow row)
    {
        if (value(row) is { } added)
        {
            var entry = new Entry(added);
            if (_values.TryGetValue(entry, out var known))
            {
                known.Add(added);
            }
            else
            {
                _values.Add(entry);
            }
        }
    }

    public override void Remove(TRow row)
    {
        if (value(row) is { } removed && _values.TryGetValue(new Entry(removed), out var known) && !known.Remove(removed))
        {
            _values.Remove(known);
        }
    }

    /// <summary>The values that are in the same place in the order: nearly always one, with how many rows have it.</summary>
    private sealed class Entry(TValue value)
    {
        private int _count = 1;

        // The other ones. In a tuple, since a dictionary's key can't be null as far as the compiler knows.
        private Dictionary<ValueTuple<TValue>, int>? _others;

        public TValue Value { get; private set; } = value;

        public void Add(TValue added)
        {
            if (EqualityComparer<TValue>.Default.Equals(added, Value))
            {
                _count++;
                return;
            }

            CollectionsMarshal.GetValueRefOrAddDefault(_others ??= [], new(added), out _)++;
        }

        /// <summary>Takes out a value that was added. False if none is left.</summary>
        public bool Remove(TValue removed)
        {
            if (!EqualityComparer<TValue>.Default.Equals(removed, Value))
            {
                if (_others is not null && _others.TryGetValue(new(removed), out var count))
                {
                    if (count > 1)
                    {
                        _others[new(removed)] = count - 1;
                    }
                    else
                    {
                        _others.Remove(new(removed));
                    }
                }

                return true;
            }

            if (--_count > 0)
            {
                return true;
            }

            if (_others is not { Count: > 0 })
            {
                return false;
            }

            var (next, rows) = _others.First();
            _others.Remove(next);
            (Value, _count) = (next.Item1, rows);
            return true;
        }
    }
}
