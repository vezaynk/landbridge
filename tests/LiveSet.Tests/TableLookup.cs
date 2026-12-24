using DynamicData.Kernel;

namespace LiveSet;

internal static class TableLookup
{
    /// <summary><see cref="ILiveTable{TRow, TKey}.TryGet"/> as an expression, to assert on.</summary>
    public static Optional<TRow> Lookup<TRow, TKey>(this ILiveTable<TRow, TKey> table, TKey key)
        where TRow : notnull
        where TKey : notnull =>
        table.TryGet(key, out var row) ? Optional.Some(row) : Optional<TRow>.None;
}
