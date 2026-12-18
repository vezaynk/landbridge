using System.Runtime.CompilerServices;
using LiveSet;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Fetch;

/// <summary>
/// Pull sources (TanStack DB's <c>queryCollectionOptions</c>). The table refetches after a mutation handler unless
/// <c>refetchAfterMutations</c> is <see langword="false"/>.
/// </summary>
public static class FetchLiveSetExtensions
{
    private static readonly ConditionalWeakTable<object, FetchShareMode> ShareModes = new();

    /// <summary>The <see cref="LiveSourceRef.Key"/> a <see cref="Public{TRow, TKey}"/> table resolves to.</summary>
    public const string DefaultKey = "fetch:default";

    /// <summary>
    /// Pulls snapshots from <paramref name="fetch"/> (for example <c>HttpClient.GetFromJsonAsync</c>). Each pull is the
    /// whole table; the table diffs it. Scopes in the same partition (<see cref="LiveContext.PartitionKey"/>: matching
    /// ordered authenticated identities and context values) share one pull; <see cref="Public{TRow, TKey}"/> is one pull
    /// for everyone.
    /// </summary>
    /// <param name="builder">The table.</param>
    /// <param name="fetch">
    /// Loads the current rows for the <see cref="FetchRequest"/>'s partition. Its services belong to the shared pull,
    /// not to the circuit that started it, so make the request as <see cref="FetchRequest.User"/>.
    /// </param>
    /// <param name="configure">Polling, stale-on-error and seed revalidation. Optional.</param>
    /// <param name="refetchAfterMutations">
    /// When <see langword="true"/> (default), each insert, update, delete and batch handler refetches after it returns,
    /// so the optimistic row is dropped only once the pulled rows are applied. Pass <see langword="false"/> when the
    /// handler refetches itself, or when it does not need to.
    /// </param>
    public static LiveTableBuilder<TRow, TKey> Fetch<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        Action<LiveFetchOptions>? configure = null,
        bool refetchAfterMutations = true)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(fetch);
        var options = new LiveFetchOptions();
        configure?.Invoke(options);
        var mode = new FetchShareMode();
        ShareModes.Remove(builder);
        ShareModes.Add(builder, mode);
        var states = new ConditionalWeakTable<object, FetchContainerState<TRow, TKey>>();
        Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>> factory = sp =>
        {
            var time = sp.GetRequiredService<TimeProvider>();
            var syncMode = builder.Options.SyncMode;
            var containerKey = (object?)sp.GetService<LiveSetContainer>()
                ?? (object?)sp.GetService<IServiceScopeFactory>()
                ?? sp;
            var state = states.GetValue(containerKey, _ => new FetchContainerState<TRow, TKey>(
                LiveSourceSharing.ByKey<TRow, TKey>(seedIsSynced: syncMode != LiveSyncMode.OnDemand),
                new FetchPartitions(time)));
            return state.Sharing.Share(new FetchLiveSource<TRow, TKey>(
                sp,
                builder.Options.KeySelector,
                fetch,
                options,
                time,
                mode,
                state.Partitions,
                syncMode));
        };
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
    /// One poll for every scope, not one per partition. The pull sees an anonymous user. The table's source key is
    /// <see cref="DefaultKey"/>. Call it after <see cref="Fetch{TRow, TKey}"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The table is not a <see cref="Fetch{TRow, TKey}"/> table.</exception>
    public static LiveTableBuilder<TRow, TKey> Public<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!ShareModes.TryGetValue(builder, out var mode))
        {
            throw new InvalidOperationException("Public() applies to a Fetch table. Call Fetch() first.");
        }

        mode.IsPublic = true;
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

    private sealed class FetchContainerState<TRow, TKey>(LiveSourceShare<TRow, TKey> sharing, FetchPartitions partitions)
        where TRow : notnull
        where TKey : notnull
    {
        public LiveSourceShare<TRow, TKey> Sharing { get; } = sharing;

        public FetchPartitions Partitions { get; } = partitions;
    }
}
