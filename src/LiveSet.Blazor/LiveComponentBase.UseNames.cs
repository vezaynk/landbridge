using System.ComponentModel;
using System.Runtime.CompilerServices;
using DynamicData;

namespace LiveSet.Blazor;

// The hook-style names from before 0.1.5, kept so that existing components compile and run unchanged.
public abstract partial class LiveComponentBase
{
    /// <summary>The earlier name of <c>LiveQuery</c>; both do the same.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected LiveQuery<TRow> UseLiveQuery<TRow, TKey>(
        ILiveTable<TRow, TKey> table,
        IComparer<TRow>? order = null,
        int? limit = null,
        object? dependencies = null,
        IEqualityComparer<TRow>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(table))] string? callerTable = null,
        [CallerArgumentExpression(nameof(order))] string? callerOrder = null,
        [CallerArgumentExpression(nameof(limit))] string? callerLimit = null,
        [CallerArgumentExpression(nameof(dependencies))] string? callerDependencies = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TRow : notnull
        where TKey : notnull =>
        LiveQuery(table, order, limit, dependencies, comparer, key, callerFile, callerLine, callerTable, callerOrder, callerLimit, callerDependencies, callerComparer);

    /// <summary>The earlier name of <c>LiveQuery</c>; both do the same.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected LiveQuery<TView> UseLiveQuery<TView, TKey>(
        Func<LiveStream<TView, TKey>> query,
        IComparer<TView>? order = null,
        int? limit = null,
        object? dependencies = null,
        IEqualityComparer<TView>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(query))] string? callerQuery = null,
        [CallerArgumentExpression(nameof(order))] string? callerOrder = null,
        [CallerArgumentExpression(nameof(limit))] string? callerLimit = null,
        [CallerArgumentExpression(nameof(dependencies))] string? callerDependencies = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TView : notnull
        where TKey : notnull =>
        LiveQuery(query, order, limit, dependencies, comparer, key, callerFile, callerLine, callerQuery, callerOrder, callerLimit, callerDependencies, callerComparer);

    /// <summary>The earlier name of <c>LiveQuery</c>; both do the same.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected LiveQuery<TView> UseLiveQuery<TView, TKey>(
        Func<IObservable<IChangeSet<TView, TKey>>> pipeline,
        IComparer<TView>? order = null,
        object? dependencies = null,
        IEqualityComparer<TView>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(pipeline))] string? callerPipeline = null,
        [CallerArgumentExpression(nameof(order))] string? callerOrder = null,
        [CallerArgumentExpression(nameof(dependencies))] string? callerDependencies = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TView : notnull
        where TKey : notnull =>
        LiveQuery(pipeline, order, dependencies, comparer, key, callerFile, callerLine, callerPipeline, callerOrder, callerDependencies, callerComparer);

    /// <summary>The earlier name of <c>LiveQuery</c>; both do the same.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected LiveQuery<TView> UseLiveQuery<TView, TKey>(
        Func<IObservable<IChangeSet<TView, TKey>>> pipeline,
        IReadOnlyList<ILiveStatus> waitFor,
        IComparer<TView>? order = null,
        object? dependencies = null,
        IEqualityComparer<TView>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(pipeline))] string? callerPipeline = null,
        [CallerArgumentExpression(nameof(waitFor))] string? callerWaitFor = null,
        [CallerArgumentExpression(nameof(order))] string? callerOrder = null,
        [CallerArgumentExpression(nameof(dependencies))] string? callerDependencies = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TView : notnull
        where TKey : notnull =>
        LiveQuery(pipeline, waitFor, order, dependencies, comparer, key, callerFile, callerLine, callerPipeline, callerWaitFor, callerOrder, callerDependencies, callerComparer);

    /// <summary>The earlier name of <c>LiveRow</c>; both do the same.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected LiveRow<TRow> UseLiveRow<TRow, TKey>(
        ILiveTable<TRow, TKey> table,
        TKey rowKey,
        IEqualityComparer<TRow>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(table))] string? callerTable = null,
        [CallerArgumentExpression(nameof(rowKey))] string? callerRowKey = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TRow : notnull
        where TKey : notnull =>
        LiveRow(table, rowKey, comparer, key, callerFile, callerLine, callerTable, callerRowKey, callerComparer);

    /// <summary>The earlier name of <c>LiveValue</c>; both do the same.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected LiveValue<T> UseLiveValue<T>(
        Func<IObservable<T>> value,
        T initial,
        object? dependencies = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(value))] string? callerValue = null,
        [CallerArgumentExpression(nameof(initial))] string? callerInitial = null,
        [CallerArgumentExpression(nameof(dependencies))] string? callerDependencies = null) =>
        LiveValue(value, initial, dependencies, key, callerFile, callerLine, callerValue, callerInitial, callerDependencies);
}
