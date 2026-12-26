using System.Reactive.Linq;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary><c>GroupBy</c> with totals that follow the rows.</summary>
public static class LiveGroupByExtensions
{
    /// <summary>
    /// Groups the rows of <paramref name="stream"/> and shows one item per group, made from totals such as a count or a sum.
    /// A change costs work for the rows and groups it touches, not for every row. A group without rows is gone.
    /// </summary>
    /// <param name="stream">The rows. If the query is cut to a page, only the rows on it count.</param>
    /// <param name="groupKey">What the rows of a group have in common. It is also the item's key.</param>
    /// <param name="totals">Picks the totals and makes the item from them. Runs once, when the query is built.</param>
    /// <example>
    /// <code>
    /// sessions.GroupBy(
    ///     s =&gt; s.ScopeId,
    ///     g =&gt; g.Select(
    ///         g.Count(), g.Count(s =&gt; s.State == "running"), g.Max(s =&gt; s.UpdatedAt),
    ///         (scopeId, total, running, lastActive) =&gt; new ScopeSummary(scopeId, total, running, lastActive)))
    /// </code>
    /// </example>
    public static LiveStream<TResult, TGroupKey> GroupBy<TRow, TKey, TGroupKey, TResult>(
        this LiveStream<TRow, TKey> stream,
        Func<TRow, TGroupKey> groupKey,
        Func<LiveGroup<TRow, TGroupKey>, LiveGroupItem<TRow, TGroupKey, TResult>> totals)
        where TRow : notnull
        where TKey : notnull
        where TGroupKey : notnull
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(groupKey);
        ArgumentNullException.ThrowIfNull(totals);
        var item = totals(new LiveGroup<TRow, TGroupKey>());
        ArgumentNullException.ThrowIfNull(item, nameof(totals));
        var changes = Observable.Create<IChangeSet<TResult, TGroupKey>>(observer =>
        {
            var groups = new Groups<TRow, TKey, TGroupKey, TResult>(groupKey, item);

            // Select turns an exception of the app's lambdas into the query's error. Nothing to say is no change.
            return stream.Changes.Select(groups.Apply).Where(static c => c.Count > 0).SubscribeSafe(observer);
        });
        return new LiveStream<TResult, TGroupKey>(changes, stream.Sources);
    }

    /// <summary>
    /// Groups all rows of <paramref name="table"/>, unsaved changes included, and shows one item per group. An on-demand
    /// table loads all its rows for it, so that the totals are complete; to count fewer, start from a <c>Where</c>.
    /// </summary>
    /// <inheritdoc cref="GroupBy{TRow, TKey, TGroupKey, TResult}(LiveStream{TRow, TKey}, Func{TRow, TGroupKey}, Func{LiveGroup{TRow, TGroupKey}, LiveGroupItem{TRow, TGroupKey, TResult}})"/>
    public static LiveStream<TResult, TGroupKey> GroupBy<TRow, TKey, TGroupKey, TResult>(
        this ILiveTable<TRow, TKey> table,
        Func<TRow, TGroupKey> groupKey,
        Func<LiveGroup<TRow, TGroupKey>, LiveGroupItem<TRow, TGroupKey, TResult>> totals)
        where TRow : notnull
        where TKey : notnull
        where TGroupKey : notnull
        where TResult : notnull =>
        table.Query().GroupBy(groupKey, totals);
}

/// <summary>The totals a <c>GroupBy</c> can show for each group. Pass the ones you want to <c>Select</c>.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TGroupKey">What the rows of a group have in common.</typeparam>
public sealed class LiveGroup<TRow, TGroupKey>
    where TRow : notnull
    where TGroupKey : notnull
{
    internal LiveGroup()
    {
    }

    /// <summary>How many rows the group has.</summary>
    public LiveTotal<TRow, int> Count() => new(static () => new CountTotal<TRow>(null));

    /// <summary>How many of the group's rows match <paramref name="predicate"/>.</summary>
    public LiveTotal<TRow, int> Count(Func<TRow, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return new(() => new CountTotal<TRow>(predicate));
    }

    /// <summary>The sum of <paramref name="value"/>. For a <see cref="double"/>, convert it to <see cref="decimal"/>: rows come and go, and rounding errors would add up.</summary>
    public LiveTotal<TRow, long> Sum(Func<TRow, long> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(() => new LongSumTotal<TRow>(row => value(row)));
    }

    /// <summary>The sum of <paramref name="value"/>, leaving out nulls (0 if there is nothing else).</summary>
    public LiveTotal<TRow, long> Sum(Func<TRow, long?> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(() => new LongSumTotal<TRow>(value));
    }

    /// <inheritdoc cref="Sum(Func{TRow, long})"/>
    public LiveTotal<TRow, decimal> Sum(Func<TRow, decimal> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(() => new DecimalSumTotal<TRow>(row => value(row)));
    }

    /// <inheritdoc cref="Sum(Func{TRow, long?})"/>
    public LiveTotal<TRow, decimal> Sum(Func<TRow, decimal?> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(() => new DecimalSumTotal<TRow>(value));
    }

    /// <summary>The average of <paramref name="value"/>.</summary>
    public LiveTotal<TRow, decimal> Average(Func<TRow, decimal> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(() => new AverageTotal<TRow, decimal>(row => value(row), static average => average!.Value));
    }

    /// <summary>The average of <paramref name="value"/>, leaving out nulls (null if there is nothing else).</summary>
    public LiveTotal<TRow, decimal?> Average(Func<TRow, decimal?> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(() => new AverageTotal<TRow, decimal?>(value, static average => average));
    }

    /// <summary>The smallest <paramref name="value"/>, leaving out nulls (null if there is nothing else).</summary>
    /// <remarks>If <paramref name="comparer"/> treats different values as equal, such as "a" and "A", it is one that a row has.</remarks>
    public LiveTotal<TRow, TValue> Min<TValue>(Func<TRow, TValue> value, IComparer<TValue>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var order = comparer ?? Comparer<TValue>.Default;
        return new(() => new FirstTotal<TRow, TValue>(value, order));
    }

    /// <summary>The largest <paramref name="value"/>, leaving out nulls (null if there is nothing else).</summary>
    /// <remarks>If <paramref name="comparer"/> treats different values as equal, such as "a" and "A", it is one that a row has.</remarks>
    public LiveTotal<TRow, TValue> Max<TValue>(Func<TRow, TValue> value, IComparer<TValue>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var ascending = comparer ?? Comparer<TValue>.Default;
        var order = Comparer<TValue>.Create((a, b) => ascending.Compare(b, a));
        return new(() => new FirstTotal<TRow, TValue>(value, order));
    }

    /// <summary>Makes each group's item from its key and one total.</summary>
    public LiveGroupItem<TRow, TGroupKey, TResult> Select<T1, TResult>(
        LiveTotal<TRow, T1> total,
        Func<TGroupKey, T1, TResult> item)
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(total);
        ArgumentNullException.ThrowIfNull(item);
        return new(() =>
        {
            var t1 = total.Start();
            return ([t1], key => item(key, t1.Value));
        });
    }

    /// <summary>Makes each group's item from its key and two totals.</summary>
    public LiveGroupItem<TRow, TGroupKey, TResult> Select<T1, T2, TResult>(
        LiveTotal<TRow, T1> total1,
        LiveTotal<TRow, T2> total2,
        Func<TGroupKey, T1, T2, TResult> item)
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(total1);
        ArgumentNullException.ThrowIfNull(total2);
        ArgumentNullException.ThrowIfNull(item);
        return new(() =>
        {
            var (t1, t2) = (total1.Start(), total2.Start());
            return ([t1, t2], key => item(key, t1.Value, t2.Value));
        });
    }

    /// <summary>Makes each group's item from its key and three totals.</summary>
    public LiveGroupItem<TRow, TGroupKey, TResult> Select<T1, T2, T3, TResult>(
        LiveTotal<TRow, T1> total1,
        LiveTotal<TRow, T2> total2,
        LiveTotal<TRow, T3> total3,
        Func<TGroupKey, T1, T2, T3, TResult> item)
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(total1);
        ArgumentNullException.ThrowIfNull(total2);
        ArgumentNullException.ThrowIfNull(total3);
        ArgumentNullException.ThrowIfNull(item);
        return new(() =>
        {
            var (t1, t2, t3) = (total1.Start(), total2.Start(), total3.Start());
            return ([t1, t2, t3], key => item(key, t1.Value, t2.Value, t3.Value));
        });
    }

    /// <summary>Makes each group's item from its key and four totals.</summary>
    public LiveGroupItem<TRow, TGroupKey, TResult> Select<T1, T2, T3, T4, TResult>(
        LiveTotal<TRow, T1> total1,
        LiveTotal<TRow, T2> total2,
        LiveTotal<TRow, T3> total3,
        LiveTotal<TRow, T4> total4,
        Func<TGroupKey, T1, T2, T3, T4, TResult> item)
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(total1);
        ArgumentNullException.ThrowIfNull(total2);
        ArgumentNullException.ThrowIfNull(total3);
        ArgumentNullException.ThrowIfNull(total4);
        ArgumentNullException.ThrowIfNull(item);
        return new(() =>
        {
            var (t1, t2, t3, t4) = (total1.Start(), total2.Start(), total3.Start(), total4.Start());
            return ([t1, t2, t3, t4], key => item(key, t1.Value, t2.Value, t3.Value, t4.Value));
        });
    }

    /// <summary>Makes each group's item from its key and five totals.</summary>
    public LiveGroupItem<TRow, TGroupKey, TResult> Select<T1, T2, T3, T4, T5, TResult>(
        LiveTotal<TRow, T1> total1,
        LiveTotal<TRow, T2> total2,
        LiveTotal<TRow, T3> total3,
        LiveTotal<TRow, T4> total4,
        LiveTotal<TRow, T5> total5,
        Func<TGroupKey, T1, T2, T3, T4, T5, TResult> item)
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(total1);
        ArgumentNullException.ThrowIfNull(total2);
        ArgumentNullException.ThrowIfNull(total3);
        ArgumentNullException.ThrowIfNull(total4);
        ArgumentNullException.ThrowIfNull(total5);
        ArgumentNullException.ThrowIfNull(item);
        return new(() =>
        {
            var (t1, t2, t3, t4, t5) = (total1.Start(), total2.Start(), total3.Start(), total4.Start(), total5.Start());
            return ([t1, t2, t3, t4, t5], key => item(key, t1.Value, t2.Value, t3.Value, t4.Value, t5.Value));
        });
    }

    /// <summary>Makes each group's item from its key and six totals.</summary>
    public LiveGroupItem<TRow, TGroupKey, TResult> Select<T1, T2, T3, T4, T5, T6, TResult>(
        LiveTotal<TRow, T1> total1,
        LiveTotal<TRow, T2> total2,
        LiveTotal<TRow, T3> total3,
        LiveTotal<TRow, T4> total4,
        LiveTotal<TRow, T5> total5,
        LiveTotal<TRow, T6> total6,
        Func<TGroupKey, T1, T2, T3, T4, T5, T6, TResult> item)
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(total1);
        ArgumentNullException.ThrowIfNull(total2);
        ArgumentNullException.ThrowIfNull(total3);
        ArgumentNullException.ThrowIfNull(total4);
        ArgumentNullException.ThrowIfNull(total5);
        ArgumentNullException.ThrowIfNull(total6);
        ArgumentNullException.ThrowIfNull(item);
        return new(() =>
        {
            var (t1, t2, t3, t4, t5, t6) = (total1.Start(), total2.Start(), total3.Start(), total4.Start(), total5.Start(), total6.Start());
            return ([t1, t2, t3, t4, t5, t6], key => item(key, t1.Value, t2.Value, t3.Value, t4.Value, t5.Value, t6.Value));
        });
    }
}

/// <summary>A total of a group's rows, such as <see cref="LiveGroup{TRow, TGroupKey}.Count()"/>. Pass it to <c>Select</c>.</summary>
public sealed class LiveTotal<TRow, TValue>
{
    internal LiveTotal(Func<RunningTotal<TRow, TValue>> start) => Start = start;

    internal Func<RunningTotal<TRow, TValue>> Start { get; }
}

/// <summary>What a <c>GroupBy</c> shows for each group: the result of <c>Select</c> on <see cref="LiveGroup{TRow, TGroupKey}"/>.</summary>
public sealed class LiveGroupItem<TRow, TGroupKey, TResult>
{
    internal LiveGroupItem(Func<(RunningTotal<TRow>[] Totals, Func<TGroupKey, TResult> Item)> start) => Start = start;

    /// <summary>Totals for a new group, and the function that makes its item from them.</summary>
    internal Func<(RunningTotal<TRow>[] Totals, Func<TGroupKey, TResult> Item)> Start { get; }
}
