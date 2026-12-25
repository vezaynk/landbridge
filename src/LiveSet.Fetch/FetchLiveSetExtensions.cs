using System.Runtime.CompilerServices;
using DynamicData.Kernel;
using LiveSet;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Fetch;

/// <summary>
/// Pull sources (TanStack DB's <c>queryCollectionOptions</c>). The table is read again after a mutation handler unless
/// <see cref="LiveFetchOptions.RefreshAfterMutations"/> is <see langword="false"/>.
/// </summary>
public static class FetchLiveSetExtensions
{
    /// <summary>The <see cref="LiveSourceRef.Key"/> a <see cref="LiveTableBuilder{TRow, TKey}.Public"/> table resolves to.</summary>
    public const string DefaultKey = "fetch:default";

    /// <summary>
    /// Pulls snapshots from <paramref name="fetch"/> (for example <c>HttpClient.GetFromJsonAsync</c>). Each pull is the
    /// whole table; the table diffs it. Scopes in the same partition (<see cref="LiveContext.PartitionKey"/>: matching
    /// ordered authenticated identities and context values) share one pull; <see cref="LiveTableBuilder{TRow, TKey}.Public"/> is one pull
    /// for everyone. A partition is who the user is, not every claim: if the server decides which rows to return by another
    /// claim (a role, an organization, a second factor), add it with <c>WithContext</c>, or two sessions of one user share
    /// rows that only one of them may see.
    /// </summary>
    /// <param name="builder">The table.</param>
    /// <param name="fetch">
    /// Loads the current rows for the <see cref="FetchRequest"/>'s partition. Its services belong to the shared pull,
    /// not to the circuit that started it, so make the request as <see cref="FetchRequest.User"/>.
    /// </param>
    /// <param name="configure">Polling, refreshing after a handler, stale-on-error and seed revalidation. Optional.</param>
    public static LiveTableBuilder<TRow, TKey> Fetch<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        Action<LiveFetchOptions>? configure = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(fetch);
        var options = new LiveFetchOptions();
        configure?.Invoke(options);
        return FetchCore(builder, fetch, options, isPerScope: false);
    }

    /// <param name="builder">The table.</param>
    /// <param name="fetch">Loads the rows.</param>
    /// <param name="options">The options.</param>
    /// <param name="isPerScope">
    /// Every scope pulls for itself, with its own services, unless the table is public. For a server that decides by more
    /// than who the user is.
    /// </param>
    internal static LiveTableBuilder<TRow, TKey> FetchCore<TRow, TKey>(
        LiveTableBuilder<TRow, TKey> builder,
        Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        bool isPerScope)
        where TRow : notnull
        where TKey : notnull
    {
        var states = new ConditionalWeakTable<object, FetchContainerState<TRow, TKey>>();
        Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>> factory = sp =>
        {
            var time = sp.GetRequiredService<TimeProvider>();
            var syncMode = builder.Options.SyncMode;
            var mode = builder.Options.IsPublic ? FetchShareMode.Public : isPerScope ? FetchShareMode.PerScope : FetchShareMode.PerPartition;
            var containerKey = (object?)sp.GetService<LiveSetContainer>()
                ?? (object?)sp.GetService<IServiceScopeFactory>()
                ?? sp;
            var state = mode == FetchShareMode.PerScope ? NewState() : states.GetValue(containerKey, _ => NewState());
            return state.Sharing.Share(new FetchLiveSource<TRow, TKey>(
                sp,
                builder.Options.KeySelector,
                fetch,
                options,
                time,
                mode,
                state.Partitions,
                syncMode,
                builder.Options.GetColumnResolver()));

            FetchContainerState<TRow, TKey> NewState() => new(
                LiveSourceSharing.ByKey<TRow, TKey>(seedIsSynced: syncMode != LiveSyncMode.OnDemand),
                new FetchPartitions(time));
        };
        builder.Source(factory);
        if (options.RefreshAfterMutations)
        {
            builder.AfterConfigure(WrapHandlers);
        }

        return builder;
    }

    /// <inheritdoc cref="Fetch{TRow, TKey}(LiveTableBuilder{TRow, TKey}, Func{FetchRequest, CancellationToken, Task{IEnumerable{TRow}}}, Action{LiveFetchOptions}?)"/>
    /// <remarks>For a call that returns an array, a list or another collection, such as <c>http.GetFromJsonAsync&lt;List&lt;Todo&gt;&gt;(url, ct)</c>.</remarks>
    /// <typeparam name="TRow">The row type.</typeparam>
    /// <typeparam name="TKey">The row key type.</typeparam>
    /// <typeparam name="TRows">The collection <paramref name="fetch"/> returns. <see langword="null"/> is a failed pull.</typeparam>
    public static LiveTableBuilder<TRow, TKey> Fetch<TRow, TKey, TRows>(
        this LiveTableBuilder<TRow, TKey> builder,
        Func<FetchRequest, CancellationToken, Task<TRows>> fetch,
        Action<LiveFetchOptions>? configure = null)
        where TRow : notnull
        where TKey : notnull
        where TRows : IEnumerable<TRow>?
    {
        ArgumentNullException.ThrowIfNull(fetch);

        // A null result is reported by the pull itself.
        return builder.Fetch(async (request, ct) => (IEnumerable<TRow>)(await fetch(request, ct).ConfigureAwait(false))!, configure);
    }

    /// <summary>
    /// The refresh LiveSet adds after a handler. The handler returned, so the server has the write: if the list can't be
    /// read back (an error, or a pull slower than the fence timeout), failing the transaction would take a saved row off
    /// the screen and invite a duplicate retry. Keep what was saved in the synced rows instead; the next pull that
    /// succeeds replaces it. A failed pull still reaches <see cref="LiveFetchOptions.OnPollError"/>, and a handler that
    /// awaits <c>RefreshAsync</c> itself still sees the exception.
    /// </summary>
    private static async Task RefreshOrKeepAsync(
        Func<CancellationToken, Task> refresh,
        LiveTransaction transaction,
        Action keep,
        CancellationToken cancellationToken)
    {
        try
        {
            await refresh(default).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Any reason the list can't be read back is the same to a write the server accepted.
        catch (Exception ex) when (!WasAborted(ex))
#pragma warning restore CA1031
        {
            try
            {
                keep();
            }
            catch (Exception writeError) when (!WasAborted(writeError))
            {
                // The source has ended, so there are no synced rows to write to. The write still succeeded.
            }
        }

        // The user or tenant changed, or the scope ended: the transaction was failed for that reason, not by the pull.
        bool WasAborted(Exception ex) =>
            ex is LiveContextChangedException or ObjectDisposedException
            || transaction.State == LiveTransactionState.Failed
            || cancellationToken.IsCancellationRequested;
    }

    private static void WriteAccepted<TRow, TKey>(IReadOnlyList<TableMutation<TRow, TKey>> mutations, ILiveWriteBatch<TRow, TKey> batch)
        where TRow : notnull
        where TKey : notnull
    {
        foreach (var mutation in mutations)
        {
            if (mutation.Kind == LiveMutationKind.Delete)
            {
                batch.Delete(mutation.Key);
            }
            else
            {
                batch.Upsert(mutation.Row);
            }
        }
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
                if (!ctx.HasDirectSourceWrite)
                {
                    await RefreshOrKeepAsync(ctx.RefreshAsync, ctx.Transaction, () => ctx.WriteUpsert(ctx.Row), ctx.CancellationToken).ConfigureAwait(false);
                }
            });
        }

        if (builder.Options.OnUpsert is { } upsert)
        {
            builder.OnUpsert(async ctx =>
            {
                await (upsert(ctx) ?? Task.CompletedTask).ConfigureAwait(false);
                if (!ctx.HasDirectSourceWrite)
                {
                    await RefreshOrKeepAsync(ctx.RefreshAsync, ctx.Transaction, () => ctx.WriteUpsert(ctx.Row), ctx.CancellationToken).ConfigureAwait(false);
                }
            });
        }

        if (builder.Options.OnUpdate is { } update)
        {
            builder.OnUpdate(async ctx =>
            {
                await (update(ctx) ?? Task.CompletedTask).ConfigureAwait(false);
                if (!ctx.HasDirectSourceWrite)
                {
                    await RefreshOrKeepAsync(ctx.RefreshAsync, ctx.Transaction, () => ctx.WriteUpsert(ctx.Row), ctx.CancellationToken).ConfigureAwait(false);
                }
            });
        }

        if (builder.Options.OnDelete is { } delete)
        {
            builder.OnDelete(async ctx =>
            {
                await (delete(ctx) ?? Task.CompletedTask).ConfigureAwait(false);
                if (!ctx.HasDirectSourceWrite)
                {
                    await RefreshOrKeepAsync(ctx.RefreshAsync, ctx.Transaction, () => ctx.WriteDelete(ctx.Key), ctx.CancellationToken).ConfigureAwait(false);
                }
            });
        }

        if (builder.Options.OnBatch is { } batch)
        {
            builder.OnBatch(async ctx =>
            {
                await (batch(ctx) ?? Task.CompletedTask).ConfigureAwait(false);
                if (!ctx.HasDirectSourceWrite)
                {
                    await RefreshOrKeepAsync(ctx.RefreshAsync, ctx.Transaction, () => ctx.WriteBatch(b => WriteAccepted(ctx.Mutations, b)), ctx.CancellationToken).ConfigureAwait(false);
                }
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
