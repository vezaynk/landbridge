using System.Reactive.Linq;

namespace LiveSet;

internal static class LiveScopeExtensions
{
    /// <summary>
    /// The gate that reactive inputs of a query over <paramref name="table"/> must enter first, or <see langword="null"/>
    /// when they need none. Queries that may use a registered index or load subsets need the gate while they hold their
    /// own locks. A plain eager query never does, so setting its parameter must not wait for a delivery in progress.
    /// </summary>
    public static LiveScope? ReactiveInputScope<TRow, TKey>(this ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull =>
        table is ILiveSubsetTable<TRow, TKey> subsets && (subsets.SyncMode != LiveSyncMode.Eager || subsets.HasRegisteredIndexes)
            ? subsets.Scope
            : null;

    /// <summary>
    /// Delivers <paramref name="source"/> inside <paramref name="scope"/>'s gate. Row deliveries take the scope gate
    /// first and a query's own locks (or an Rx operator's) second. A reactive parameter set on another thread would take
    /// them the other way round and deadlock, so every reactive input passes through here, with the gate
    /// <see cref="ReactiveInputScope"/> names, before it reaches any such lock.
    /// </summary>
    public static IObservable<T> InScope<T>(this IObservable<T> source, LiveScope? scope) =>
        scope is null
            ? source
            : Observable.Create<T>(observer => source.Subscribe(
                value =>
                {
                    using (scope.Enter())
                    {
                        observer.OnNext(value);
                    }
                },
                error =>
                {
                    using (scope.Enter())
                    {
                        observer.OnError(error);
                    }
                },
                () =>
                {
                    using (scope.Enter())
                    {
                        observer.OnCompleted();
                    }
                }));
}
