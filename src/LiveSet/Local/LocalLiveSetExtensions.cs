using Microsoft.Extensions.DependencyInjection;

namespace LiveSet;

/// <summary>
/// Local tables: rows that live in the app, not on a server (TanStack DB's <c>localOnlyCollectionOptions</c>). Queries,
/// optimistic mutations and rollback work as for any table; mutations apply to the local rows (and the optional
/// <see cref="ILocalStore{TRow}"/>) instead of calling a backend. The source is
/// per scope: one set of rows per WebAssembly app, per Server circuit, or per test scope.
/// </summary>
public static class LocalLiveSetExtensions
{
    /// <summary>
    /// Makes the table local and in-memory: rows start as <paramref name="initialData"/> and are lost when the scope ends.
    /// Sets the table's source and its insert, update and delete handlers.
    /// </summary>
    public static LiveTableBuilder<TRow, TKey> Local<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder, IEnumerable<TRow>? initialData = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        var rows = initialData is null ? null : initialData.ToArray();
        return Configure(builder, _ => new LocalLiveSource<TRow, TKey>(builder.Options.KeySelector, store: null, rows, () => builder.Options.Comparer));
    }

    /// <summary>
    /// Makes the table local, backed by <paramref name="store"/> (resolved per scope): rows are loaded from it when the
    /// table is first used and saved to it after each mutation. A failed save rolls the mutation back. Storage
    /// connectors build on this overload.
    /// </summary>
    public static LiveTableBuilder<TRow, TKey> Local<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder, Func<IServiceProvider, ILocalStore<TRow>> store)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(store);
        return Configure(builder, services => new LocalLiveSource<TRow, TKey>(builder.Options.KeySelector, store(services), initialData: null, () => builder.Options.Comparer));
    }

    private static LiveTableBuilder<TRow, TKey> Configure<TRow, TKey>(
        LiveTableBuilder<TRow, TKey> builder, Func<IServiceProvider, LocalLiveSource<TRow, TKey>> create)
        where TRow : notnull
        where TKey : notnull
    {
        var tableName = builder.Options.TableName;
        builder
            .Source(create)
            .OnInsert(ctx => SourceOf<TRow, TKey>(ctx.Services, tableName).InsertAsync(ctx.Modified!, ctx.CancellationToken, ctx.BeforeLocalPublish))
            .OnUpdate(ctx =>
            {
                var modified = ctx.Modified!;
                return SourceOf<TRow, TKey>(ctx.Services, tableName).UpdateAsync(ctx.Key, ctx.Change ?? (_ => modified), ctx.CancellationToken, ctx.BeforeLocalPublish);
            })
            .OnDelete(ctx => SourceOf<TRow, TKey>(ctx.Services, tableName).DeleteAsync(ctx.Key, ctx.CancellationToken, ctx.BeforeLocalPublish))
            .OnBatch(ctx => SourceOf<TRow, TKey>(ctx.Services, tableName).ApplyBatchAsync(ctx.Mutations, ctx.CancellationToken, ctx.BeforeLocalPublish));
        builder.Options.IsBuiltInLocalPersistence = true;
        return builder;
    }

    // The handlers are registered once, but the source is per scope: find this scope's through the table's registration.
    private static LocalLiveSource<TRow, TKey> SourceOf<TRow, TKey>(IServiceProvider services, string? tableName)
        where TRow : notnull
        where TKey : notnull =>
        tableName is null
            ? (LocalLiveSource<TRow, TKey>)services.GetRequiredService<LiveTableRegistration<TRow, TKey>>().Factory
            : (LocalLiveSource<TRow, TKey>)services.GetRequiredKeyedService<LiveTableRegistration<TRow, TKey>>(tableName).Factory;
}
