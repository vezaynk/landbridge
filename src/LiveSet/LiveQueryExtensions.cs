using System.Reactive.Linq;
using DynamicData;

namespace LiveSet;

/// <summary>Query operators for LiveSet change sets (spec §7).</summary>
public static class LiveQueryExtensions
{
    /// <summary>Suppresses updates whose new value equals the previous one (spec §7.1).</summary>
    public static IObservable<IChangeSet<T, TKey>> DistinctRecords<T, TKey>(
        this IObservable<IChangeSet<T, TKey>> source, IEqualityComparer<T>? comparer = null)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        var c = comparer ?? EqualityComparer<T>.Default;
        return source.IgnoreUpdateWhen((current, previous) => c.Equals(current, previous));
    }

    /// <summary>Filters by a predicate over the row and a reactive parameter; re-evaluates when the parameter changes.</summary>
    public static IObservable<IChangeSet<T, TKey>> Filter<T, TKey, TVar>(
        this IObservable<IChangeSet<T, TKey>> source, IObservable<TVar> variable, Func<T, TVar, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(variable);
        ArgumentNullException.ThrowIfNull(predicate);
        return source.Filter(variable.Select(v => (Func<T, bool>)(row => predicate(row, v))));
    }

    /// <summary>Filters by a predicate over the row and two reactive parameters.</summary>
    public static IObservable<IChangeSet<T, TKey>> Filter<T, TKey, T1, T2>(
        this IObservable<IChangeSet<T, TKey>> source,
        (IObservable<T1> First, IObservable<T2> Second) variables,
        Func<T, T1, T2, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);
        return source.Filter(variables.First.CombineLatest(variables.Second, (a, b) => (Func<T, bool>)(row => predicate(row, a, b))));
    }

    /// <summary>Filters by a predicate over the row and three reactive parameters.</summary>
    public static IObservable<IChangeSet<T, TKey>> Filter<T, TKey, T1, T2, T3>(
        this IObservable<IChangeSet<T, TKey>> source,
        (IObservable<T1> First, IObservable<T2> Second, IObservable<T3> Third) variables,
        Func<T, T1, T2, T3, bool> predicate)
        where T : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);
        return source.Filter(variables.First.CombineLatest(variables.Second, variables.Third, (a, b, c) => (Func<T, bool>)(row => predicate(row, a, b, c))));
    }
}
