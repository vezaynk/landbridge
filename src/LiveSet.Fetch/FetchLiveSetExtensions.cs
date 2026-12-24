using System.Runtime.CompilerServices;
using DynamicData.Kernel;
using LiveSet;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Fetch;

/// <summary>
/// Collects direct incremental writes (upserts and deletes) applied to a <c>.Fetch</c> table's synced store
/// (TanStack DB's <c>collection.utils.writeBatch</c>).
/// </summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public interface ILiveFetchWriteBatch<TRow, in TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>Upserts <paramref name="row"/> into the synced store.</summary>
    void Upsert(TRow row);

    /// <summary>Upserts <paramref name="rows"/> into the synced store.</summary>
    void UpsertRange(IEnumerable<TRow> rows);

    /// <summary>Deletes <paramref name="key"/> from the synced store.</summary>
    void Delete(TKey key);

    /// <summary>Deletes <paramref name="keys"/> from the synced store.</summary>
    void DeleteRange(IEnumerable<TKey> keys);
}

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
    /// for everyone. A partition is who the user is, not every claim: if the server decides which rows to return by another
    /// claim (a role, an organization, a second factor), add it with <c>WithContext</c>, or two sessions of one user share
    /// rows that only one of them may see.
    /// </summary>
    /// <param name="builder">The table.</param>
    /// <param name="fetch">
    /// Loads the current rows for the <see cref="FetchRequest"/>'s partition. Its services belong to the shared pull,
    /// not to the circuit that started it, so make the request as <see cref="FetchRequest.User"/>.
    /// </param>
    /// <param name="configure">Polling, stale-on-error and seed revalidation. Optional.</param>
    /// <param name="refetchAfterMutations">
    /// When <see langword="true"/> (default), each insert, update, delete and batch handler that did not apply a direct
    /// synced write (<c>WriteUpsert</c>, <c>WriteDelete</c>, <c>WriteBatch</c>) refetches after it returns, so the
    /// optimistic row is dropped only once the pulled rows are applied. Handlers that call <c>WriteUpsert</c>,
    /// <c>WriteDelete</c> or <c>WriteBatch</c> automatically skip this post-handler refetch. Pass <see langword="false"/>
    /// when a handler neither applies direct writes nor needs an automatic refetch.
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
            var state = mode is { IsPerScope: true, IsPublic: false } ? NewState() : states.GetValue(containerKey, _ => NewState());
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

    /// <inheritdoc cref="Fetch{TRow, TKey}(LiveTableBuilder{TRow, TKey}, Func{FetchRequest, CancellationToken, Task{IEnumerable{TRow}}}, Action{LiveFetchOptions}?, bool)"/>
    /// <remarks>For a call that returns an array, a list or another collection, such as <c>http.GetFromJsonAsync&lt;List&lt;Todo&gt;&gt;(url, ct)</c>.</remarks>
    /// <typeparam name="TRow">The row type.</typeparam>
    /// <typeparam name="TKey">The row key type.</typeparam>
    /// <typeparam name="TRows">The collection <paramref name="fetch"/> returns. <see langword="null"/> is a failed pull.</typeparam>
    public static LiveTableBuilder<TRow, TKey> Fetch<TRow, TKey, TRows>(
        this LiveTableBuilder<TRow, TKey> builder,
        Func<FetchRequest, CancellationToken, Task<TRows>> fetch,
        Action<LiveFetchOptions>? configure = null,
        bool refetchAfterMutations = true)
        where TRow : notnull
        where TKey : notnull
        where TRows : IEnumerable<TRow>?
    {
        ArgumentNullException.ThrowIfNull(fetch);

        // A null result is reported by the pull itself.
        return builder.Fetch(async (request, ct) => (IEnumerable<TRow>)(await fetch(request, ct).ConfigureAwait(false))!, configure, refetchAfterMutations);
    }

    /// <summary>
    /// One poll for every scope, not one per partition. The pull sees an anonymous user. The table's source key is
    /// <see cref="DefaultKey"/>. Call it after <see cref="Fetch{TRow, TKey}(LiveTableBuilder{TRow, TKey}, Func{FetchRequest, CancellationToken, Task{IEnumerable{TRow}}}, Action{LiveFetchOptions}?, bool)"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The table is not a <see cref="Fetch{TRow, TKey}(LiveTableBuilder{TRow, TKey}, Func{FetchRequest, CancellationToken, Task{IEnumerable{TRow}}}, Action{LiveFetchOptions}?, bool)"/> table.</exception>
    public static LiveTableBuilder<TRow, TKey> Public<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!ShareModes.TryGetValue(builder, out var mode))
        {
            throw new InvalidOperationException("Public() applies to a Fetch or Postgrest table, and is called after Fetch(...) or Postgrest(...). Other connectors have their own option, such as Supabase(..., o => o.Public()).");
        }

        mode.IsPublic = true;
        return builder;
    }

    /// <summary>Makes every scope pull for itself, unless the table is <see cref="Public{TRow, TKey}"/>.</summary>
    internal static void PerScope(object builder)
    {
        if (ShareModes.TryGetValue(builder, out var mode))
        {
            mode.IsPerScope = true;
        }
    }

    /// <summary>Whether everyone shares the table's rows. Ask once the table is configured.</summary>
    internal static bool IsPublic(object builder) => ShareModes.TryGetValue(builder, out var mode) && mode.IsPublic;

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

    /// <summary>
    /// Pulls <paramref name="table"/> again from inside a paced-mutation persist callback and completes when that pull
    /// has been applied across every merged transaction touching <paramref name="table"/>.
    /// </summary>
    public static Task RefetchAsync<TRow, TKey>(
        this LivePacedContext context,
        ILiveTable<TRow, TKey> table,
        CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        var hasMutations = false;
        for (var i = 0; i < context.Transactions.Count; i++)
        {
            if (context.Transactions[i].MutationsFor(table).Count > 0)
            {
                hasMutations = true;
                break;
            }
        }

        return hasMutations
            ? context.WaitForTxAsync(table, FetchRefresh.Now, cancellationToken)
            : context.Transactions[0].RefetchAsync(table, cancellationToken);
    }

    /// <summary>
    /// Directly upserts <paramref name="row"/> into this <c>.Fetch</c> table's synced store (for example from a REST
    /// <c>200 OK</c> / <c>201 Created</c> or GraphQL mutation payload), retires the active transaction's optimistic
    /// overlay in the same scope turn, and skips the automatic post-handler refetch even when
    /// <c>refetchAfterMutations</c> is <see langword="true"/> (TanStack DB's <c>writeUpsert</c>).
    /// </summary>
    /// <remarks>
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteUpsert<TRow, TKey>(this MutationContext<TRow, TKey> context, TRow row)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(row);
        context.WriteBatch(b => b.Upsert(row));
    }

    /// <summary>
    /// Directly deletes <paramref name="key"/> from this <c>.Fetch</c> table's synced store, retires the active
    /// transaction's optimistic overlay in the same scope turn, and skips the automatic post-handler refetch even when
    /// <c>refetchAfterMutations</c> is <see langword="true"/> (TanStack DB's <c>writeDelete</c>).
    /// </summary>
    /// <remarks>
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteDelete<TRow, TKey>(this MutationContext<TRow, TKey> context, TKey key)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(key);
        context.WriteBatch(b => b.Delete(key));
    }

    /// <summary>
    /// Applies a batch of direct upserts and deletes to this <c>.Fetch</c> table's synced store atomically, retires
    /// the active transaction's optimistic overlay for the written keys in the same scope turn, and skips the automatic
    /// post-handler refetch even when <c>refetchAfterMutations</c> is <see langword="true"/> (TanStack DB's <c>writeBatch</c>).
    /// </summary>
    /// <remarks>
    /// <paramref name="write"/> runs synchronously to stage the batch and must not block on asynchronous scope turns.
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteBatch<TRow, TKey>(
        this MutationContext<TRow, TKey> context,
        Action<ILiveFetchWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(write);
        Func<TimeSpan, CancellationToken, Task>? refresh;
        if (context.Participant is LiveTable<TRow, TKey> live)
        {
            refresh = ExecuteOnLiveTable(live, context.Transaction, context.Context, Optional.Some(context.Key), write);
        }
        else
        {
            refresh = ExecuteOnDetachedFence(context.Fence, context.RegisterFenceProbe, write, createRefreshWaiter: true);
        }

        context.HasDirectSourceWrite = true;
        if (refresh is not null)
        {
            context.AddDirectWriteRefresh(refresh);
        }
    }

    /// <inheritdoc cref="WriteUpsert{TRow, TKey}(MutationContext{TRow, TKey}, TRow)"/>
    public static void WriteUpsert<TRow, TKey>(this BatchMutationContext<TRow, TKey> context, TRow row)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(row);
        context.WriteBatch(b => b.Upsert(row));
    }

    /// <inheritdoc cref="WriteDelete{TRow, TKey}(MutationContext{TRow, TKey}, TKey)"/>
    public static void WriteDelete<TRow, TKey>(this BatchMutationContext<TRow, TKey> context, TKey key)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(key);
        context.WriteBatch(b => b.Delete(key));
    }

    /// <inheritdoc cref="WriteBatch{TRow, TKey}(MutationContext{TRow, TKey}, Action{ILiveFetchWriteBatch{TRow, TKey}})"/>
    public static void WriteBatch<TRow, TKey>(
        this BatchMutationContext<TRow, TKey> context,
        Action<ILiveFetchWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(write);
        Func<TimeSpan, CancellationToken, Task>? refresh;
        if (context.Participant is LiveTable<TRow, TKey> live)
        {
            refresh = ExecuteOnLiveTable(live, context.AllTransactions, context.Context, Optional<TKey>.None, write);
        }
        else
        {
            refresh = ExecuteOnDetachedFence(context.Fence, context.RegisterFenceProbe, write, createRefreshWaiter: true);
        }

        context.HasDirectSourceWrite = true;
        if (refresh is not null)
        {
            context.AddDirectWriteRefresh(refresh);
        }
    }

    /// <summary>
    /// Directly upserts <paramref name="row"/> into <paramref name="table"/>'s <c>.Fetch</c> synced store from inside a
    /// multi-table transaction and retires <paramref name="table"/>'s optimistic overlay for that key in the same scope turn.
    /// </summary>
    /// <remarks>
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteUpsert<TRow, TKey>(
        this LiveTransactionContext context,
        ILiveTable<TRow, TKey> table,
        TRow row)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(row);
        context.WriteBatch(table, b => b.Upsert(row));
    }

    /// <summary>
    /// Directly deletes <paramref name="key"/> from <paramref name="table"/>'s <c>.Fetch</c> synced store from inside a
    /// multi-table transaction and retires <paramref name="table"/>'s optimistic overlay for that key in the same scope turn.
    /// </summary>
    /// <remarks>
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteDelete<TRow, TKey>(
        this LiveTransactionContext context,
        ILiveTable<TRow, TKey> table,
        TKey key)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(key);
        context.WriteBatch(table, b => b.Delete(key));
    }

    /// <summary>
    /// Applies a batch of direct upserts and deletes to <paramref name="table"/>'s <c>.Fetch</c> synced store atomically
    /// from inside a multi-table transaction and retires <paramref name="table"/>'s optimistic overlay for the written keys
    /// in the same scope turn.
    /// </summary>
    /// <remarks>
    /// <paramref name="write"/> runs synchronously to stage the batch and must not block on asynchronous scope turns.
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteBatch<TRow, TKey>(
        this LiveTransactionContext context,
        ILiveTable<TRow, TKey> table,
        Action<ILiveFetchWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(write);
        if (table is not LiveTable<TRow, TKey> live)
        {
            throw new NotSupportedException($"The table implementation '{table.GetType().Name}' does not support Fetch direct writes.");
        }

        var refresh = ExecuteOnLiveTable(live, context.AllTransactions, context.OriginContext, Optional<TKey>.None, write);
        if (refresh is not null)
        {
            context.AddPostPersistRefresh(ct => refresh(TimeSpan.FromSeconds(30), ct));
        }
    }

    /// <summary>
    /// Directly upserts <paramref name="row"/> into <paramref name="table"/>'s <c>.Fetch</c> synced store from inside a
    /// paced-mutation persist callback and retires <paramref name="table"/>'s optimistic overlay for that key across all
    /// merged calls in the same scope turn.
    /// </summary>
    /// <remarks>
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteUpsert<TRow, TKey>(
        this LivePacedContext context,
        ILiveTable<TRow, TKey> table,
        TRow row)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(row);
        context.WriteBatch(table, b => b.Upsert(row));
    }

    /// <summary>
    /// Directly deletes <paramref name="key"/> from <paramref name="table"/>'s <c>.Fetch</c> synced store from inside a
    /// paced-mutation persist callback and retires <paramref name="table"/>'s optimistic overlay for that key across all
    /// merged calls in the same scope turn.
    /// </summary>
    /// <remarks>
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteDelete<TRow, TKey>(
        this LivePacedContext context,
        ILiveTable<TRow, TKey> table,
        TKey key)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(key);
        context.WriteBatch(table, b => b.Delete(key));
    }

    /// <summary>
    /// Applies a batch of direct upserts and deletes to <paramref name="table"/>'s <c>.Fetch</c> synced store atomically
    /// from inside a paced-mutation persist callback and retires <paramref name="table"/>'s optimistic overlay for the
    /// written keys across all merged calls in the same scope turn.
    /// </summary>
    /// <remarks>
    /// <paramref name="write"/> runs synchronously to stage the batch and must not block on asynchronous scope turns.
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteBatch<TRow, TKey>(
        this LivePacedContext context,
        ILiveTable<TRow, TKey> table,
        Action<ILiveFetchWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(write);
        if (table is not LiveTable<TRow, TKey> live)
        {
            throw new NotSupportedException($"The table implementation '{table.GetType().Name}' does not support Fetch direct writes.");
        }

        var txs = new LiveTransaction[context.Transactions.Count];
        for (var i = 0; i < context.Transactions.Count; i++)
        {
            txs[i] = context.Transactions[i].Transaction;
        }

        var refresh = ExecuteOnLiveTable(live, txs, context.Transactions[0].OriginContext, Optional<TKey>.None, write);
        if (refresh is not null)
        {
            context.Transactions[0].AddPostPersistRefresh(ct => refresh(TimeSpan.FromSeconds(30), ct));
        }
    }

    /// <summary>
    /// Directly upserts <paramref name="row"/> into <paramref name="table"/>'s <c>.Fetch</c> synced store (for example from
    /// a single-entity GraphQL <c>node(id)</c> query or a push notification), protecting the key against stale in-flight polls.
    /// </summary>
    /// <remarks>
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteUpsert<TRow, TKey>(this ILiveTable<TRow, TKey> table, TRow row)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(row);
        table.WriteBatch(b => b.Upsert(row));
    }

    /// <summary>
    /// Directly deletes <paramref name="key"/> from <paramref name="table"/>'s <c>.Fetch</c> synced store (for example from
    /// a push notification), protecting the key against stale in-flight polls.
    /// </summary>
    /// <remarks>
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteDelete<TRow, TKey>(this ILiveTable<TRow, TKey> table, TKey key)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(key);
        table.WriteBatch(b => b.Delete(key));
    }

    /// <summary>
    /// Applies a batch of direct upserts and deletes to <paramref name="table"/>'s <c>.Fetch</c> synced store atomically
    /// (for example fanning out a multi-entity response or push payload), protecting written keys against stale in-flight polls.
    /// </summary>
    /// <remarks>
    /// <paramref name="write"/> runs synchronously to stage the batch and must not block on asynchronous scope turns.
    /// Direct writes apply to the current partition's shared <c>.Fetch</c> snapshot. On a <see cref="Public{TRow, TKey}"/>
    /// table, that snapshot is shared across all scopes; feed only authoritative server responses into direct writes.
    /// </remarks>
    public static void WriteBatch<TRow, TKey>(
        this ILiveTable<TRow, TKey> table,
        Action<ILiveFetchWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(write);
        if (table is not LiveTable<TRow, TKey> live)
        {
            throw new NotSupportedException($"The table implementation '{table.GetType().Name}' does not support Fetch direct writes.");
        }

        ExecuteOnLiveTable(live, transactions: null, originContext: null, Optional<TKey>.None, write);
    }

    /// <summary>
    /// A writer for rows pushed from outside a handler (SignalR, server-sent events) that is tied to the source
    /// <paramref name="table"/> reads now. Create it when you subscribe to the push channel. If the user or tenant has
    /// changed by the time a push arrives, the writer refuses it, where <c>table.WriteUpsert</c> would put the old
    /// user's row into the new one's shared rows.
    /// </summary>
    /// <exception cref="InvalidOperationException">The table's context has not resolved yet, so there is no source to bind to.</exception>
    public static LiveFetchWriter<TRow, TKey> BindWriter<TRow, TKey>(this ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table is not LiveTable<TRow, TKey> live)
        {
            throw new NotSupportedException($"The table implementation '{table.GetType().Name}' does not support Fetch direct writes.");
        }

        var context = live.CurrentContext
            ?? throw new InvalidOperationException("The table's user or context has not resolved yet. Bind the writer after the table has loaded.");
        return new LiveFetchWriter<TRow, TKey>(write => ExecuteOnLiveTable(live, transactions: null, context, Optional<TKey>.None, write));
    }

    private static Func<TimeSpan, CancellationToken, Task>? ExecuteOnLiveTable<TRow, TKey>(
        LiveTable<TRow, TKey> live,
        LiveTransaction? transaction,
        LiveContext? originContext,
        Optional<TKey> contextKey,
        Action<ILiveFetchWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull =>
        ExecuteOnLiveTable(live, transaction is null ? null : [transaction], originContext, contextKey, write);

    private static Func<TimeSpan, CancellationToken, Task>? ExecuteOnLiveTable<TRow, TKey>(
        LiveTable<TRow, TKey> live,
        IReadOnlyList<LiveTransaction>? transactions,
        LiveContext? originContext,
        Optional<TKey> contextKey,
        Action<ILiveFetchWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        long writeSeq = 0;
        var refresh = live.ExecuteDirectSourceWrite<IFetchWriteTarget<TRow, TKey>, FetchWriteBatchCollector<TRow, TKey>, Func<TimeSpan, CancellationToken, Task>>(
            transactions,
            originContext,
            contextKey,
            resolveTarget: static fence => ResolveFetchWriteTarget<TRow, TKey>(fence),
            collectOutsideGate: target =>
            {
                var collector = new FetchWriteBatchCollector<TRow, TKey>(target.KeySelector);
                write(collector);
                return collector.Count == 0
                    ? ((FetchWriteBatchCollector<TRow, TKey>, HashSet<TKey>, HashSet<TKey>)?)null
                    : (collector, collector.TouchedKeys, collector.BuildUpsertedKeySet());
            },
            prepareDelivery: (target, _) =>
            {
                writeSeq = FetchRefresh.NextStart();
                var seq = writeSeq;
                return () => target.IsDirectWriteDeliveredOrSeen(seq);
            },
            deliver: (target, collector) =>
                target.ApplyDirectWrite(writeSeq, collector.BuildOrderedChanges(), collector.ChangeMap, createRefreshWaiter: transactions is { Count: > 0 }));

        return refresh is null
            ? null
            : (fallbackTimeout, ct) => live.AwaitDirectWriteRefreshAsync(refresh, fallbackTimeout, ct);
    }

    private static Func<TimeSpan, CancellationToken, Task>? ExecuteOnDetachedFence<TRow, TKey>(
        object? fence,
        Action<Func<bool>>? registerFenceProbe,
        Action<ILiveFetchWriteBatch<TRow, TKey>> write,
        bool createRefreshWaiter = false)
        where TRow : notnull
        where TKey : notnull
    {
        var target = ResolveFetchWriteTarget<TRow, TKey>(fence);
        var collector = new FetchWriteBatchCollector<TRow, TKey>(target.KeySelector);
        write(collector);
        if (collector.Count == 0)
        {
            return null;
        }

        var writeSeq = FetchRefresh.NextStart();
        registerFenceProbe?.Invoke(() => target.IsDirectWriteDeliveredOrSeen(writeSeq));
        return target.ApplyDirectWrite(writeSeq, collector.BuildOrderedChanges(), collector.ChangeMap, createRefreshWaiter);
    }

    private static IFetchWriteTarget<TRow, TKey> ResolveFetchWriteTarget<TRow, TKey>(object? fence)
        where TRow : notnull
        where TKey : notnull =>
        fence as IFetchWriteTarget<TRow, TKey>
        ?? throw new InvalidOperationException(
            $"Direct synced writes (WriteUpsert, WriteDelete, WriteBatch) require a LiveSet.Fetch table; the source for {typeof(TRow).Name} does not support Fetch direct writes.");

    /// <summary>
    /// The refetch LiveSet adds after a handler. The handler returned, so the server has the write: if the list can't be
    /// read back (an error, or a pull slower than the fence timeout), failing the transaction would take a saved row off
    /// the screen and invite a duplicate retry. Keep what was saved in the synced rows instead; the next pull that
    /// succeeds replaces it. A failed pull still reaches <see cref="LiveFetchOptions.OnPollError"/>, and a handler that
    /// awaits <c>RefetchAsync</c> itself still sees the exception.
    /// </summary>
    private static async Task RefetchOrKeepAsync(
        Func<CancellationToken, Task> refetch,
        LiveTransaction transaction,
        Action keep,
        CancellationToken cancellationToken)
    {
        try
        {
            await refetch(default).ConfigureAwait(false);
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

    private static void WriteAccepted<TRow, TKey>(IReadOnlyList<TableMutation<TRow, TKey>> mutations, ILiveFetchWriteBatch<TRow, TKey> batch)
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
                    await RefetchOrKeepAsync(ctx.RefetchAsync, ctx.Transaction, () => ctx.WriteUpsert(ctx.Row), ctx.CancellationToken).ConfigureAwait(false);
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
                    await RefetchOrKeepAsync(ctx.RefetchAsync, ctx.Transaction, () => ctx.WriteUpsert(ctx.Row), ctx.CancellationToken).ConfigureAwait(false);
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
                    await RefetchOrKeepAsync(ctx.RefetchAsync, ctx.Transaction, () => ctx.WriteDelete(ctx.Key), ctx.CancellationToken).ConfigureAwait(false);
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
                    await RefetchOrKeepAsync(ctx.RefetchAsync, ctx.Transaction, () => ctx.WriteBatch(b => WriteAccepted(ctx.Mutations, b)), ctx.CancellationToken).ConfigureAwait(false);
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

    private sealed class FetchWriteBatchCollector<TRow, TKey>(Func<TRow, TKey> keySelector) : ILiveFetchWriteBatch<TRow, TKey>
        where TRow : notnull
        where TKey : notnull
    {
        private readonly List<TKey> _order = [];

        public Dictionary<TKey, (bool HasRow, TRow? Row)> ChangeMap { get; } = new(EqualityComparer<TKey>.Default);

        public HashSet<TKey> TouchedKeys { get; } = new(EqualityComparer<TKey>.Default);

        public int Count => ChangeMap.Count;

        public void Upsert(TRow row)
        {
            ArgumentNullException.ThrowIfNull(row);
            var key = keySelector(row);
            ArgumentNullException.ThrowIfNull(key);
            if (TouchedKeys.Add(key))
            {
                _order.Add(key);
            }

            ChangeMap[key] = (true, row);
        }

        public void UpsertRange(IEnumerable<TRow> rows)
        {
            ArgumentNullException.ThrowIfNull(rows);
            foreach (var row in rows)
            {
                Upsert(row);
            }
        }

        public void Delete(TKey key)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (TouchedKeys.Add(key))
            {
                _order.Add(key);
            }

            ChangeMap[key] = (false, default);
        }

        public void DeleteRange(IEnumerable<TKey> keys)
        {
            ArgumentNullException.ThrowIfNull(keys);
            foreach (var key in keys)
            {
                Delete(key);
            }
        }

        public List<FetchDirectWriteChange<TRow, TKey>> BuildOrderedChanges()
        {
            var result = new List<FetchDirectWriteChange<TRow, TKey>>(_order.Count);
            foreach (var key in _order)
            {
                var (hasRow, row) = ChangeMap[key];
                result.Add(new FetchDirectWriteChange<TRow, TKey>(key, hasRow, row));
            }

            return result;
        }

        public HashSet<TKey> BuildUpsertedKeySet()
        {
            var set = new HashSet<TKey>(EqualityComparer<TKey>.Default);
            foreach (var (key, (hasRow, _)) in ChangeMap)
            {
                if (hasRow)
                {
                    set.Add(key);
                }
            }

            return set;
        }
    }
}
