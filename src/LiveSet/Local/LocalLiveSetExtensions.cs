using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet;

/// <summary>
/// Local tables: rows that live in the app, not on a server (TanStack DB's <c>localOnlyCollectionOptions</c>). Queries,
/// optimistic mutations and rollback work as for any table; mutations apply to the local rows (and the optional
/// <see cref="ILocalStore{TRow}"/>) instead of calling a backend. The source is
/// per scope: one set of rows per WebAssembly app, per Server circuit, or per test scope. With
/// <see cref="LiveTableBuilder{TRow, TKey}.Public"/> everyone on the server shares one set.
/// </summary>
public static class LocalLiveSetExtensions
{
    /// <summary>
    /// Makes the table local and in-memory: rows start as <paramref name="initialData"/> and are lost when the scope ends
    /// (or, if the table is <c>Public()</c>, when the app does).
    /// The table saves its own rows, so it can't have handlers such as <c>OnInsert</c>.
    /// </summary>
    /// <remarks>
    /// <c>.Local().Public()</c> shares the rows between all users of a server: each sees the others' changes at once. Any of
    /// them can read and change every row, since no handler checks who makes a change. The rows are in this process's
    /// memory: other servers have their own, and a restart loses them. They outlive the scope that wrote them, so a row added
    /// while a page is prerendered stays. In WebAssembly every tab is an app of its own, so
    /// there it changes nothing.
    /// </remarks>
    public static LiveTableBuilder<TRow, TKey> Local<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder, IEnumerable<TRow>? initialData = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        var rows = initialData is null ? null : initialData.ToArray();
        var shared = new ConditionalWeakTable<LiveSetContainer, LocalLiveSource<TRow, TKey>>();
        return Configure(builder, services => builder.Options.IsPublic
            ? shared.GetValue(services.GetRequiredService<LiveSetContainer>(), _ => Create(isShared: true))
            : Create(isShared: false));

        LocalLiveSource<TRow, TKey> Create(bool isShared) =>
            new(builder.Options.KeySelector, store: null, rows, () => builder.Options.Comparer) { IsShared = isShared };
    }

    /// <summary>
    /// Makes the table local, backed by <paramref name="store"/> (resolved per scope): rows are loaded from it when the
    /// table is first used and saved to it after each mutation. A failed save rolls the mutation back. The table can't have
    /// handlers such as <c>OnInsert</c>, and can't be <c>Public()</c>. Storage connectors build on this overload.
    /// </summary>
    public static LiveTableBuilder<TRow, TKey> Local<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder, Func<IServiceProvider, ILocalStore<TRow>> store)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(store);
        builder.AfterConfigure(static configured =>
        {
            if (configured.Options.IsPublic)
            {
                throw new InvalidOperationException(
                    $"The LiveSet table for {typeof(TRow).Name} saves its rows in a store that belongs to one user, such as the browser's, so it can't be Public(). Only Local() without a store can.");
            }
        });
        return Configure(builder, services => new LocalLiveSource<TRow, TKey>(builder.Options.KeySelector, store(services), initialData: null, () => builder.Options.Comparer));
    }

    private static LiveTableBuilder<TRow, TKey> Configure<TRow, TKey>(
        LiveTableBuilder<TRow, TKey> builder, Func<IServiceProvider, LocalLiveSource<TRow, TKey>> create)
        where TRow : notnull
        where TKey : notnull
    {
        var tableName = builder.Options.TableName;
        builder.Source(create);
        builder.AfterConfigure(configured =>
        {
            if (configured.Options is not { OnInsert: null, OnUpsert: null, OnUpdate: null, OnDelete: null, OnBatch: null })
            {
                throw new InvalidOperationException(
                    $"The LiveSet table for {typeof(TRow).Name} is local and saves its own rows, so it can't have OnInsert, OnUpsert, OnUpdate, OnDelete or OnBatch: " +
                    "they would replace that, and saved rows would be lost. To save somewhere else, pass an ILocalStore to Local(...) or use another connector.");
            }

            SetHandlers(configured, tableName);
        });
        return builder;
    }

    private static void SetHandlers<TRow, TKey>(LiveTableBuilder<TRow, TKey> builder, string? tableName)
        where TRow : notnull
        where TKey : notnull
    {
        builder
            .OnInsert(ctx => SourceOf<TRow, TKey>(ctx.Services, tableName).InsertAsync(ctx.Row, ctx.CancellationToken, ctx.BeforeLocalPublish, ctx.Transaction))
            .OnUpsert(ctx => SourceOf<TRow, TKey>(ctx.Services, tableName).UpsertAsync(ctx.Row, ctx.CancellationToken, ctx.BeforeLocalPublish, ctx.Transaction))
            .OnUpdate(ctx =>
            {
                var modified = ctx.Row;
                return SourceOf<TRow, TKey>(ctx.Services, tableName).UpdateAsync(ctx.Key, ctx.Change ?? (_ => modified), ctx.CancellationToken, ctx.BeforeLocalPublish, ctx.Transaction);
            })
            .OnDelete(ctx => SourceOf<TRow, TKey>(ctx.Services, tableName).DeleteAsync(ctx.Key, ctx.CancellationToken, ctx.BeforeLocalPublish, ctx.Transaction))
            .OnBatch(ctx => SourceOf<TRow, TKey>(ctx.Services, tableName).ApplyBatchAsync(ctx.Mutations, ctx.CancellationToken, ctx.BeforeLocalPublish, ctx.Transaction));
        builder.Options.IsBuiltInLocalPersistence = true;
    }

    // The handlers are registered once, but a source is per scope or per container: find it through the table's registration.
    private static LocalLiveSource<TRow, TKey> SourceOf<TRow, TKey>(IServiceProvider services, string? tableName)
        where TRow : notnull
        where TKey : notnull =>
        tableName is null
            ? (LocalLiveSource<TRow, TKey>)services.GetRequiredService<LiveTableRegistration<TRow, TKey>>().Factory
            : (LocalLiveSource<TRow, TKey>)services.GetRequiredKeyedService<LiveTableRegistration<TRow, TKey>>(tableName).Factory;
}
