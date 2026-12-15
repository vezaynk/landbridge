using LiveSet;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Fetch;

/// <summary>
/// Pull sources (TanStack DB's <c>queryCollectionOptions</c>). The table refetches after a mutation handler unless
/// <c>refetchAfterMutations</c> is <see langword="false"/>.
/// </summary>
public static class FetchLiveSetExtensions
{
    /// <summary>The <see cref="LiveSourceRef.Key"/> every <see cref="Fetch{TRow, TKey}"/> table resolves to.</summary>
    public const string DefaultKey = "fetch:default";

    /// <summary>
    /// Pulls snapshots from <paramref name="fetch"/> (for example <c>HttpClient.GetFromJsonAsync</c>). Each pull is the
    /// whole table; the table diffs it. <paramref name="fetch"/> receives the table's scope.
    /// </summary>
    /// <param name="builder">The table.</param>
    /// <param name="fetch">Loads the current rows.</param>
    /// <param name="configure">Polling, stale-on-error and seed revalidation. Optional.</param>
    /// <param name="refetchAfterMutations">
    /// When <see langword="true"/> (default), each insert, update, delete and batch handler refetches after it returns,
    /// so the optimistic row is dropped only once the pulled rows are applied. Pass <see langword="false"/> when the
    /// handler refetches itself, or when it does not need to.
    /// </param>
    public static LiveTableBuilder<TRow, TKey> Fetch<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        Func<IServiceProvider, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        Action<LiveFetchOptions>? configure = null,
        bool refetchAfterMutations = true)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(fetch);
        var options = new LiveFetchOptions();
        configure?.Invoke(options);
        Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>> factory = sp => new FetchLiveSource<TRow, TKey>(
            sp,
            builder.Options.KeySelector,
            fetch,
            options,
            sp.GetRequiredService<TimeProvider>());
        builder.Source(factory);
        if (refetchAfterMutations)
        {
            builder.AfterConfigure(b =>
            {
                if (ReferenceEquals(b.Options.SourceFactory, factory))
                {
                    WrapHandlers(b);
                }
            });
        }

        return builder;
    }

    /// <summary>
    /// Pulls <paramref name="table"/> again (reconnecting first if the source has ended) and completes when that pull
    /// has been applied.
    /// </summary>
    public static Task RefreshAsync<TRow, TKey>(
        this ILiveTable<TRow, TKey> table,
        CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table is not LiveTable<TRow, TKey> live)
        {
            throw new NotSupportedException($"The table implementation '{table.GetType().Name}' does not support RefreshAsync.");
        }

        return live.WaitForTokenAsync(FetchRefresh.Now, cancellationToken);
    }

    /// <summary>
    /// Pulls this table again after a write and completes when that pull has been applied. An in-flight pull does not
    /// count: it may have started before the write.
    /// </summary>
    public static Task RefetchAsync<TRow, TKey>(
        this MutationContext<TRow, TKey> context,
        CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.WaitForTxAsync(FetchRefresh.Now, cancellationToken);
    }

    /// <inheritdoc cref="RefetchAsync{TRow, TKey}(MutationContext{TRow, TKey}, CancellationToken)"/>
    public static Task RefetchAsync<TRow, TKey>(
        this BatchMutationContext<TRow, TKey> context,
        CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.WaitForTxAsync(FetchRefresh.Now, cancellationToken);
    }

    /// <summary>
    /// Pulls <paramref name="table"/> again from inside a multi-table transaction and completes when that pull has been
    /// applied.
    /// </summary>
    public static Task RefetchAsync<TRow, TKey>(
        this LiveTransactionContext context,
        ILiveTable<TRow, TKey> table,
        CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        return context.WaitForTxAsync(table, FetchRefresh.Now, cancellationToken);
    }

    private static void WrapHandlers<TRow, TKey>(LiveTableBuilder<TRow, TKey> builder)
        where TRow : notnull
        where TKey : notnull
    {
        if (builder.Options.OnInsert is { } insert)
        {
            builder.OnInsert(async ctx =>
            {
                await (insert(ctx) ?? Task.CompletedTask).ConfigureAwait(false);
                await ctx.RefetchAsync().ConfigureAwait(false);
            });
        }

        if (builder.Options.OnUpdate is { } update)
        {
            builder.OnUpdate(async ctx =>
            {
                await (update(ctx) ?? Task.CompletedTask).ConfigureAwait(false);
                await ctx.RefetchAsync().ConfigureAwait(false);
            });
        }

        if (builder.Options.OnDelete is { } delete)
        {
            builder.OnDelete(async ctx =>
            {
                await (delete(ctx) ?? Task.CompletedTask).ConfigureAwait(false);
                await ctx.RefetchAsync().ConfigureAwait(false);
            });
        }

        if (builder.Options.OnBatch is { } batch)
        {
            builder.OnBatch(async ctx =>
            {
                await (batch(ctx) ?? Task.CompletedTask).ConfigureAwait(false);
                await ctx.RefetchAsync().ConfigureAwait(false);
            });
        }
    }
}
