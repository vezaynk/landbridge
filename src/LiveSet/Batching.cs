using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet;

/// <summary>The kind of row mutation inside a batch or multi-table transaction.</summary>
public enum LiveMutationKind
{
    /// <summary>Inserts a row.</summary>
    Insert,

    /// <summary>Updates an existing row via a pure transform lambda.</summary>
    Update,

    /// <summary>Deletes an existing row.</summary>
    Delete,
}

/// <summary>One staged row mutation inside a <see cref="BatchMutationContext{TRow, TKey}"/> or <see cref="LiveTransactionContext"/>.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public sealed class TableMutation<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    internal TableMutation(LiveMutationKind kind, TKey key, TRow? original, TRow? modified, Func<TRow, TRow>? change)
    {
        Kind = kind;
        Key = key;
        Original = original;
        Modified = modified;
        Change = change;
    }

    /// <summary>The mutation kind (<see cref="LiveMutationKind.Insert"/>, <see cref="LiveMutationKind.Update"/>, <see cref="LiveMutationKind.Delete"/>).</summary>
    public LiveMutationKind Kind { get; }

    /// <summary>The row key.</summary>
    public TKey Key { get; }

    /// <summary>The effective row immediately before this mutation (<see langword="default"/> for an insert of a new key).</summary>
    public TRow? Original { get; }

    /// <summary>The effective row immediately after this mutation (<see langword="default"/> for a delete).</summary>
    public TRow? Modified { get; }

    /// <summary>The pure transform function for <see cref="LiveMutationKind.Update"/>, or <see langword="null"/>.</summary>
    public Func<TRow, TRow>? Change { get; }
}

/// <summary>What a table's <c>OnBatch</c> handler (or inline <c>Batch</c> persist callback) receives.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public sealed class BatchMutationContext<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly object? _fence;
    private readonly TimeSpan _fenceTimeout;

    internal BatchMutationContext(
        LiveTransaction transaction,
        IReadOnlyList<TableMutation<TRow, TKey>> mutations,
        IServiceProvider services,
        ClaimsPrincipal user,
        object? fence,
        TimeSpan fenceTimeout,
        CancellationToken cancellationToken)
    {
        Transaction = transaction;
        Mutations = mutations;
        Services = services;
        User = user;
        _fence = fence;
        _fenceTimeout = fenceTimeout;
        CancellationToken = cancellationToken;
    }

    /// <summary>The atomic transaction being persisted.</summary>
    public LiveTransaction Transaction { get; }

    /// <summary>The ordered mutations staged in this batch.</summary>
    public IReadOnlyList<TableMutation<TRow, TKey>> Mutations { get; }

    /// <summary>The scope's services.</summary>
    public IServiceProvider Services { get; }

    /// <summary>The principal the batch was made as.</summary>
    public ClaimsPrincipal User { get; }

    /// <summary>The context snapshot the batch was made under, when available.</summary>
    public LiveContext? Context { get; init; }

    /// <summary>Cancelled when the scope is disposed or the transaction is aborted by a context change.</summary>
    public CancellationToken CancellationToken { get; }

    internal Action? BeforeLocalPublish { get; init; }

    internal Action<Func<bool>>? RegisterFenceProbe { get; init; }

    internal object? Fence => _fence;

    internal bool HasDirectSourceWrite { get; set; }

    internal Func<TimeSpan, CancellationToken, Task>? PendingDirectWriteRefresh { get; private set; }

    internal void AddDirectWriteRefresh(Func<TimeSpan, CancellationToken, Task> refresh)
    {
        if (PendingDirectWriteRefresh is not { } existing)
        {
            PendingDirectWriteRefresh = refresh;
            return;
        }

        PendingDirectWriteRefresh = async (timeout, ct) =>
        {
            await existing(timeout, ct).ConfigureAwait(false);
            await refresh(timeout, ct).ConfigureAwait(false);
        };
    }

    internal Task ConsumeDirectWriteRefreshAsync(CancellationToken cancellationToken = default)
    {
        var refresh = PendingDirectWriteRefresh;
        PendingDirectWriteRefresh = null;
        if (refresh is null)
        {
            return Task.CompletedTask;
        }

        var effective = cancellationToken.CanBeCanceled ? cancellationToken : CancellationToken;
        return refresh(_fenceTimeout, effective);
    }

    /// <summary>The table, so a fence wait can reconnect a terminated source (spec §5).</summary>
    internal ILiveTransactionParticipant? Participant { get; init; }

    /// <summary>Waits until <paramref name="token"/> has synced into this table's collection.</summary>
    public Task WaitForTxAsync<TTxToken>(TTxToken token, CancellationToken cancellationToken = default)
    {
        var effective = cancellationToken.CanBeCanceled ? cancellationToken : CancellationToken;
        if (Participant is { } participant)
        {
            return participant.WaitForFenceAsync(Transaction, token, effective);
        }

        if (_fence is not ITxFence<TTxToken> fence)
        {
            throw new InvalidOperationException($"This table's source has no ITxFence<{typeof(TTxToken).Name}>.");
        }

        if (_fence is ITxFenceDeliveryProbe<TTxToken> probe)
        {
            RegisterFenceProbe?.Invoke(() => probe.IsDeliveringOrSeen(token));
        }

        return fence.WaitForTxAsync(token, _fenceTimeout, effective);
    }
}

/// <summary>Collects optimistic mutations for one <see cref="ILiveTable{TRow, TKey}"/> batch.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public interface ILiveTableBatch<TRow, in TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>Stages an optimistic insert.</summary>
    void Insert(TRow row);

    /// <summary>
    /// Stages an optimistic update. <paramref name="change"/> must be pure, deterministic, and preserve the row key because
    /// LiveSet may replay it as synced rows change while the transaction is pending.
    /// </summary>
    void Update(TKey key, Func<TRow, TRow> change);

    /// <summary>Stages an optimistic delete.</summary>
    void Delete(TKey key);
}

/// <summary>Collects optimistic mutations across one or more tables in an atomic <see cref="ILiveTransactions"/> transaction.</summary>
public interface ILiveTransactionBuilder
{
    /// <summary>The current scope's service provider.</summary>
    IServiceProvider Services { get; }

    /// <summary>Resolves <see cref="ILiveTable{TRow, TKey}"/> (or the named table under <paramref name="name"/>) from the current scope.</summary>
    ILiveTable<TRow, TKey> Table<TRow, TKey>(string? name = null)
        where TRow : notnull
        where TKey : notnull;

    /// <summary>Stages an optimistic insert on <paramref name="table"/>.</summary>
    void Insert<TRow, TKey>(ILiveTable<TRow, TKey> table, TRow row)
        where TRow : notnull
        where TKey : notnull;

    /// <summary>
    /// Stages an optimistic update on <paramref name="table"/>. <paramref name="change"/> must be pure and deterministic
    /// because LiveSet may replay it as synced rows change while the transaction is pending.
    /// </summary>
    void Update<TRow, TKey>(ILiveTable<TRow, TKey> table, TKey key, Func<TRow, TRow> change)
        where TRow : notnull
        where TKey : notnull;

    /// <summary>Stages an optimistic delete on <paramref name="table"/>.</summary>
    void Delete<TRow, TKey>(ILiveTable<TRow, TKey> table, TKey key)
        where TRow : notnull
        where TKey : notnull;
}

/// <summary>Context passed to custom persistence callbacks of <see cref="ILiveTransactions.Execute"/> and <see cref="LiveAction{TInput}"/>.</summary>
public sealed class LiveTransactionContext
{
    private readonly Dictionary<object, object> _mutationsByTable;

    internal LiveTransactionContext(
        LiveTransaction transaction,
        IServiceProvider services,
        ClaimsPrincipal user,
        Dictionary<object, object> mutationsByTable,
        CancellationToken cancellationToken)
    {
        Transaction = transaction;
        Services = services;
        User = user;
        _mutationsByTable = mutationsByTable;
        CancellationToken = cancellationToken;
    }

    /// <summary>The atomic transaction being persisted.</summary>
    public LiveTransaction Transaction { get; }

    /// <summary>The scope's service provider.</summary>
    public IServiceProvider Services { get; }

    /// <summary>The principal the transaction was started as.</summary>
    public ClaimsPrincipal User { get; }

    /// <summary>Cancelled when the scope is disposed or any participating table aborts the transaction.</summary>
    public CancellationToken CancellationToken { get; }

    internal LiveContext? OriginContext { get; init; }

    private List<Func<CancellationToken, Task>>? _postPersistRefreshes;

    internal bool HasPostPersistRefreshes => _postPersistRefreshes is { Count: > 0 };

    internal void AddPostPersistRefresh(Func<CancellationToken, Task> refresh)
    {
        (_postPersistRefreshes ??= []).Add(refresh);
    }

    internal async Task AwaitPostPersistRefreshesAsync()
    {
        var refreshes = _postPersistRefreshes;
        _postPersistRefreshes = null;
        if (refreshes is not { Count: > 0 })
        {
            return;
        }

        for (var i = 0; i < refreshes.Count; i++)
        {
            await refreshes[i](CancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Returns the staged mutations for <paramref name="table"/> (empty if <paramref name="table"/> was not mutated).</summary>
    public IReadOnlyList<TableMutation<TRow, TKey>> MutationsFor<TRow, TKey>(ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return _mutationsByTable.TryGetValue(table, out var list)
            ? (IReadOnlyList<TableMutation<TRow, TKey>>)list
            : [];
    }

    internal IEnumerable<ILiveTransactionParticipant> Participants => _mutationsByTable.Keys.OfType<ILiveTransactionParticipant>();

    /// <summary>Waits until <paramref name="token"/> has synced into <paramref name="table"/>'s collection.</summary>
    public Task WaitForTxAsync<TRow, TKey, TTxToken>(ILiveTable<TRow, TKey> table, TTxToken token, CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table is not ILiveTransactionParticipant participant)
        {
            throw new InvalidOperationException($"The table implementation '{table.GetType().Name}' does not support transaction fences.");
        }

        var effectiveToken = cancellationToken.CanBeCanceled ? cancellationToken : CancellationToken;
        return participant.WaitForFenceAsync(Transaction, token, effectiveToken);
    }
}

/// <summary>
/// Scoped service for multi-row and cross-table atomic optimistic transactions (TanStack DB's <c>createTransaction</c>
/// and <c>createOptimisticAction</c>). Registered automatically by <see cref="LiveSetServiceCollectionExtensions.AddLiveSet"/>.
/// </summary>
public interface ILiveTransactions
{
    /// <summary>
    /// Stages all mutations recorded by <paramref name="mutate"/> atomically across every touched table, then persists
    /// them with <paramref name="persist"/> (or two-phase local persistence for <c>.Local()</c> / browser-storage tables,
    /// or the single table's <c>OnBatch</c> / item handlers when only one table is mutated). Multi-table transactions
    /// over custom non-local handlers require a <paramref name="persist"/> callback.
    /// </summary>
    LiveTransaction Execute(Action<ILiveTransactionBuilder> mutate, Func<LiveTransactionContext, Task>? persist = null);

    /// <summary>
    /// Creates a reusable domain action (TanStack DB's <c>createOptimisticAction</c>) bound to this scope.
    /// </summary>
    LiveAction<TInput> CreateAction<TInput>(
        Action<TInput, ILiveTransactionBuilder> mutate,
        Func<TInput, LiveTransactionContext, Task>? persist = null);

    /// <summary>
    /// Creates paced optimistic mutations (TanStack DB's <c>createPacedMutations</c>): each call applies
    /// <paramref name="onMutate"/>'s changes at once, and <paramref name="strategy"/> decides when
    /// <paramref name="persist"/> runs (debounce and throttle merge calls into one persist). Dispose the result when done.
    /// </summary>
    LivePacedMutations<TInput> CreatePacedMutations<TInput>(
        Action<TInput, ILiveTransactionBuilder> onMutate,
        Func<LivePacedContext, Task> persist,
        LivePacingStrategy strategy);
}

/// <summary>
/// A named, reusable optimistic domain action (TanStack DB's <c>createOptimisticAction</c>): applies multi-row or
/// multi-table optimistic updates immediately and persists the domain command as a single atomic unit.
/// </summary>
/// <typeparam name="TInput">The action's argument type.</typeparam>
public sealed class LiveAction<TInput>
{
    private readonly ILiveTransactions _transactions;
    private readonly Action<TInput, ILiveTransactionBuilder> _mutate;
    private readonly Func<TInput, LiveTransactionContext, Task>? _persist;

    internal LiveAction(
        ILiveTransactions transactions,
        Action<TInput, ILiveTransactionBuilder> mutate,
        Func<TInput, LiveTransactionContext, Task>? persist)
    {
        _transactions = transactions;
        _mutate = mutate;
        _persist = persist;
    }

    /// <summary>Applies the optimistic mutations synchronously and starts persistence in the background.</summary>
    public LiveTransaction Invoke(TInput input) =>
        _transactions.Execute(
            tx => _mutate(input, tx),
            _persist is null ? null : ctx => _persist(input, ctx));

    /// <summary>Invokes the action and awaits <see cref="LiveTransaction.IsPersisted"/>.</summary>
    public Task ExecuteAsync(TInput input) => Invoke(input).IsPersisted;
}

/// <summary>Batching, snapshot and action-registration extensions.</summary>
public static class LiveBatchExtensions
{
    /// <summary>Returns an immutable snapshot of <paramref name="table"/>'s currently visible effective rows.</summary>
    public static IReadOnlyList<TRow> Snapshot<TRow, TKey>(this ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table is ILiveTableBatchTarget<TRow, TKey> target)
        {
            return target.ReadSnapshot();
        }

        var items = new List<TRow>();
        using (table.Connect().Subscribe(changes =>
        {
            foreach (var c in changes)
            {
                if (c.Reason != DynamicData.ChangeReason.Remove)
                {
                    items.Add(c.Current);
                }
            }
        }))
        {
        }

        return items;
    }

    /// <summary>
    /// Applies multiple optimistic mutations to <paramref name="table"/> in one atomic diff and persists them in a
    /// single call (using <paramref name="persist"/>, or the table's <c>OnBatch</c> handler when <paramref name="persist"/>
    /// is <see langword="null"/>; single-mutation batches may also use <c>OnInsert</c> / <c>OnUpdate</c> / <c>OnDelete</c>).
    /// Rolls the entire batch back if validation or persistence fails.
    /// </summary>
    public static LiveTransaction Batch<TRow, TKey>(
        this ILiveTable<TRow, TKey> table,
        Action<ILiveTableBatch<TRow, TKey>> mutate,
        Func<BatchMutationContext<TRow, TKey>, Task>? persist = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(mutate);
        if (table is not ILiveTableBatchTarget<TRow, TKey> target)
        {
            throw new NotSupportedException($"The table implementation '{table.GetType().Name}' does not support Batch.");
        }

        var collector = new SingleTableBatchCollector<TRow, TKey>(target.KeySelector);
        mutate(collector);
        return target.ExecuteBatch(collector.Operations, persist);
    }

    /// <summary>
    /// Registers a scoped <see cref="LiveAction{TInput}"/> in DI so components and services can inject domain-specific
    /// optimistic actions directly.
    /// </summary>
    public static LiveSetBuilder AddAction<TInput>(
        this LiveSetBuilder builder,
        Action<TInput, ILiveTransactionBuilder> mutate,
        Func<TInput, LiveTransactionContext, Task>? persist = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(mutate);
        builder.Services.AddScoped(sp => sp.GetRequiredService<ILiveTransactions>().CreateAction(mutate, persist));
        return builder;
    }

    private sealed class SingleTableBatchCollector<TRow, TKey>(Func<TRow, TKey> keySelector) : ILiveTableBatch<TRow, TKey>
        where TRow : notnull
        where TKey : notnull
    {
        public List<StagedOp<TRow, TKey>> Operations { get; } = [];

        public void Insert(TRow row)
        {
            ArgumentNullException.ThrowIfNull(row);
            Operations.Add(new StagedOp<TRow, TKey>(LiveMutationKind.Insert, keySelector(row), row, null));
        }

        public void Update(TKey key, Func<TRow, TRow> change)
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(change);
            Operations.Add(new StagedOp<TRow, TKey>(LiveMutationKind.Update, key, default, change));
        }

        public void Delete(TKey key)
        {
            ArgumentNullException.ThrowIfNull(key);
            Operations.Add(new StagedOp<TRow, TKey>(LiveMutationKind.Delete, key, default, null));
        }
    }
}

internal static class LiveSequence
{
    private static long s_value;

    public static long Next() => Interlocked.Increment(ref s_value);
}

internal readonly record struct StagedOp<TRow, TKey>(LiveMutationKind Kind, TKey Key, TRow? Row, Func<TRow, TRow>? Change)
    where TRow : notnull
    where TKey : notnull;

internal interface ILiveTransactionParticipant
{
    long ParticipantOrderId { get; }

    bool SupportsAtomicCrossTableDefaultPersist { get; }

    bool SupportsMultiMutationDefaultPersist { get; }

    IDisposable HoldParticipant();

    void PublishStagedParticipantUnderGate(LiveTransaction transaction);

    void DiscardUnpublishedParticipantUnderGate(LiveTransaction transaction);

    void DrainParticipantAborts();

    void UpdateAttachmentParticipant();

    void CompleteParticipant(LiveTransaction transaction);

    void CompleteParticipantUnderGate(LiveTransaction transaction);

    void RollBackParticipant(LiveTransaction transaction, Exception error);

    void RollBackParticipantUnderGate(LiveTransaction transaction, Exception error);

    void ClearIntraGroupSupersedingDeletesUnderGate(HashSet<LiveTransaction> mergedTransactions);

    Task PersistParticipantDefaultAsync(LiveTransaction transaction, CancellationToken cancellationToken);

    Task<ILocalPreparedBatch?> PrepareLocalParticipantAsync(LiveTransaction transaction, CancellationToken cancellationToken);

    Task WaitForFenceAsync<TTxToken>(LiveTransaction transaction, TTxToken token, CancellationToken cancellationToken);
}

internal interface ILiveTableBatchTarget<TRow, TKey> : ILiveTransactionParticipant
    where TRow : notnull
    where TKey : notnull
{
    Func<TRow, TKey> KeySelector { get; }

    IReadOnlyList<TRow> ReadSnapshot();

    LiveTransaction ExecuteBatch(IReadOnlyList<StagedOp<TRow, TKey>> operations, Func<BatchMutationContext<TRow, TKey>, Task>? persist);

    LiveMutationKind? FindUnpersistable(IReadOnlyList<StagedOp<TRow, TKey>> operations);

    IReadOnlyList<TableMutation<TRow, TKey>> StageParticipantUnderGate(
        LiveTransaction transaction,
        IReadOnlyList<StagedOp<TRow, TKey>> operations,
        CancellationToken cancellationToken,
        out LiveContext? context);
}

internal sealed class LiveTransactionRunner(IServiceProvider services, LiveScope scope, ILiveContext liveContext, TimeProvider time) : ILiveTransactions, IDisposable
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());
    private readonly CancellationTokenSource _scopeCts = new();
    private readonly LiveScope _scope = scope;
    private bool _disposed;

    /// <summary>The scope's gate, the same instance the scope's tables use.</summary>
    internal LiveScope Scope => _scope;

    public IServiceProvider Services => services;

    public LiveAction<TInput> CreateAction<TInput>(
        Action<TInput, ILiveTransactionBuilder> mutate,
        Func<TInput, LiveTransactionContext, Task>? persist = null)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new LiveAction<TInput>(this, mutate, persist);
    }

    public LivePacedMutations<TInput> CreatePacedMutations<TInput>(
        Action<TInput, ILiveTransactionBuilder> onMutate,
        Func<LivePacedContext, Task> persist,
        LivePacingStrategy strategy)
    {
        ArgumentNullException.ThrowIfNull(onMutate);
        ArgumentNullException.ThrowIfNull(persist);
        ArgumentNullException.ThrowIfNull(strategy);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new LivePacedMutations<TInput>(this, onMutate, persist, strategy, time, _scope);
    }

    public LiveTransaction Execute(Action<ILiveTransactionBuilder> mutate, Func<LiveTransactionContext, Task>? persist = null)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var builder = new Builder(services);
        mutate(builder);

        var transaction = new LiveTransaction(LiveSequence.Next(), time.GetUtcNow());
        if (builder.Plans.Count == 0 && persist is null)
        {
            transaction.TryComplete();
            return transaction;
        }

        if (persist is null)
        {
            // Every participant first: a table that can't persist a mutation at all is reported as such, whatever
            // order the callback touched the tables in.
            foreach (var plan in builder.Plans)
            {
                plan.EnsureDefaultPersistence();
            }

            foreach (var plan in builder.Plans)
            {
                if (builder.Plans.Count > 1 && !plan.Participant.SupportsAtomicCrossTableDefaultPersist)
                {
                    throw new InvalidOperationException(
                        "A multi-table transaction touching tables with custom persistence handlers requires an explicit 'persist' callback so earlier tables cannot commit before a later table fails.");
                }

                if (plan.OperationCount > 1 && !plan.Participant.SupportsMultiMutationDefaultPersist)
                {
                    throw new InvalidOperationException(
                        "Batching multiple mutations on a table with custom item handlers requires an OnBatch handler on the table or an explicit 'persist' callback.");
                }
            }
        }

        transaction.IsMultiTable = true;
        transaction.SetState(LiveTransactionState.Persisting);

        var abortCts = CancellationTokenSource.CreateLinkedTokenSource(_scopeCts.Token);
        var participantsGate = new Lock();
        var stagedParticipants = new List<ILiveTransactionParticipant>(builder.Plans.Count);
        var mutationsByTable = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
        LiveContext? capturedContext = null;
        ClaimsPrincipal? capturedUser = null;

        transaction.ConfigureCoordinator(abortCts, (error, initiator) =>
        {
            ILiveTransactionParticipant[] snapshot;
            lock (participantsGate)
            {
                snapshot = [.. stagedParticipants];
            }

            using (_scope.Enter())
            {
                foreach (var participant in snapshot)
                {
                    if (!ReferenceEquals(participant, initiator))
                    {
                        participant.RollBackParticipantUnderGate(transaction, error);
                    }
                }
            }

            foreach (var participant in snapshot)
            {
                if (!ReferenceEquals(participant, initiator))
                {
                    participant.DrainParticipantAborts();
                    participant.UpdateAttachmentParticipant();
                }
            }
        });

        var holds = new List<IDisposable>(builder.Plans.Count);
        var contextMismatch = false;
        try
        {
            foreach (var plan in builder.Plans)
            {
                holds.Add(plan.Participant.HoldParticipant());
            }

            try
            {
                using (_scope.Enter())
                {
                    foreach (var plan in builder.Plans)
                    {
                        if (transaction.State == LiveTransactionState.Failed || abortCts.IsCancellationRequested)
                        {
                            break;
                        }

                        lock (participantsGate)
                        {
                            stagedParticipants.Add(plan.Participant);
                        }

                        var mutations = plan.StageUnderGate(transaction, abortCts.Token, out var tableContext);
                        if (tableContext is not null)
                        {
                            if (capturedContext is not null &&
                                (tableContext.Sequence != capturedContext.Sequence || !ReferenceEquals(tableContext, capturedContext)))
                            {
                                contextMismatch = true;
                                break;
                            }

                            capturedContext = tableContext;
                            capturedUser = tableContext.User;
                        }

                        mutationsByTable[plan.TableKey] = mutations;

                        if (transaction.State == LiveTransactionState.Failed || abortCts.IsCancellationRequested)
                        {
                            break;
                        }
                    }

                    if (contextMismatch || transaction.State == LiveTransactionState.Failed || abortCts.IsCancellationRequested)
                    {
                        foreach (var participant in stagedParticipants)
                        {
                            participant.DiscardUnpublishedParticipantUnderGate(transaction);
                        }
                    }
                    else
                    {
                        foreach (var participant in stagedParticipants)
                        {
                            participant.PublishStagedParticipantUnderGate(transaction);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ILiveTransactionParticipant[] snapshot;
                lock (participantsGate)
                {
                    snapshot = [.. stagedParticipants];
                }

                using (_scope.Enter())
                {
                    foreach (var participant in snapshot)
                    {
                        participant.DiscardUnpublishedParticipantUnderGate(transaction);
                    }
                }

                foreach (var participant in snapshot)
                {
                    participant.DrainParticipantAborts();
                }

                transaction.TryFail(ex);
                abortCts.Dispose();
                throw;
            }
            finally
            {
                foreach (var participant in stagedParticipants)
                {
                    participant.DrainParticipantAborts();
                }
            }
        }
        finally
        {
            for (var i = holds.Count - 1; i >= 0; i--)
            {
                holds[i].Dispose();
            }
        }

        if (contextMismatch || transaction.State == LiveTransactionState.Failed || abortCts.IsCancellationRequested)
        {
            FailAll(stagedParticipants, transaction, transaction.AbortError ?? new LiveContextChangedException());
            abortCts.Dispose();
            return transaction;
        }

        capturedContext ??= ResolveCurrentContext();
        capturedUser ??= capturedContext?.User ?? Anonymous;
        var context = new LiveTransactionContext(transaction, services, capturedUser, mutationsByTable, abortCts.Token)
        {
            OriginContext = capturedContext,
        };

        Task persistTask;
        try
        {
            persistTask = (persist is not null
                ? persist(context)
                : PersistAllParticipantsDefaultAsync(stagedParticipants, transaction, abortCts.Token)) ?? Task.CompletedTask;
        }
#pragma warning disable CA1031 // Handler exceptions roll back all participants and fault IsPersisted.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            FailAll(stagedParticipants, transaction, ex);
            abortCts.Dispose();
            return transaction;
        }

        if (persistTask.IsCompletedSuccessfully && !context.HasPostPersistRefreshes)
        {
            CompleteAll(stagedParticipants, transaction);
            abortCts.Dispose();
        }
        else
        {
            _ = AwaitMultiTableAsync(stagedParticipants, transaction, persistTask, context, abortCts);
        }

        return transaction;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _scopeCts.Cancel();
        }
        catch (AggregateException)
        {
        }
    }

    private LiveContext? ResolveCurrentContext()
    {
        LiveContext? found = null;
        using (liveContext.Context.Subscribe(c => found = c, _ => { }))
        {
        }

        return found;
    }

    private static Task PersistAllParticipantsDefaultAsync(
        List<ILiveTransactionParticipant> participants,
        LiveTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (participants.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (participants.Count == 1)
        {
            return participants[0].PersistParticipantDefaultAsync(transaction, cancellationToken);
        }

        return RunTwoPhaseLocalAsync(participants, transaction, cancellationToken);

        static async Task RunTwoPhaseLocalAsync(
            List<ILiveTransactionParticipant> list,
            LiveTransaction tx,
            CancellationToken ct)
        {
            var ordered = list.OrderBy(static p => p.ParticipantOrderId).ToArray();
            var prepared = new List<ILocalPreparedBatch>(ordered.Length);
            try
            {
                foreach (var participant in ordered)
                {
                    var item = await participant.PrepareLocalParticipantAsync(tx, ct).ConfigureAwait(false);
                    if (item is not null)
                    {
                        prepared.Add(item);
                    }
                }

                foreach (var item in prepared)
                {
                    if (ct.IsCancellationRequested || tx.State == LiveTransactionState.Failed)
                    {
                        throw tx.AbortError ?? new OperationCanceledException(ct);
                    }

                    await item.SaveStoreAsync(ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || tx.State == LiveTransactionState.Failed)
                    {
                        throw tx.AbortError ?? new OperationCanceledException(ct);
                    }
                }

                if (ct.IsCancellationRequested || tx.State == LiveTransactionState.Failed)
                {
                    throw tx.AbortError ?? new OperationCanceledException(ct);
                }

                foreach (var item in prepared)
                {
                    item.PublishAndRelease();
                }
            }
            catch (Exception primaryEx)
            {
                List<Exception>? revertErrors = null;
                foreach (var item in prepared)
                {
                    try
                    {
                        await item.RollbackAndReleaseAsync().ConfigureAwait(false);
                    }
                    catch (Exception revertEx)
                    {
                        (revertErrors ??= [primaryEx]).Add(revertEx);
                    }
                }

                if (revertErrors is not null)
                {
                    throw new AggregateException(
                        "Rolling back an earlier local store after a cross-table save failure also failed.",
                        revertErrors);
                }

                throw;
            }
        }
    }

    private async Task AwaitMultiTableAsync(
        List<ILiveTransactionParticipant> participants,
        LiveTransaction transaction,
        Task persistTask,
        LiveTransactionContext context,
        CancellationTokenSource abortCts)
    {
        try
        {
            await persistTask.ConfigureAwait(false);
            if (context.HasPostPersistRefreshes)
            {
                await context.AwaitPostPersistRefreshesAsync().ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Handler exceptions roll back all participants and fault IsPersisted.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            FailAll(participants, transaction, ex);
            abortCts.Dispose();
            return;
        }

        CompleteAll(participants, transaction);
        abortCts.Dispose();
    }

    private void CompleteAll(
        List<ILiveTransactionParticipant> participants,
        LiveTransaction transaction)
    {
        if (transaction.State == LiveTransactionState.Failed)
        {
            return;
        }

        using (_scope.Enter())
        {
            if (transaction.State == LiveTransactionState.Failed)
            {
                return;
            }

            foreach (var participant in participants)
            {
                participant.CompleteParticipantUnderGate(transaction);
            }

            transaction.TryComplete();
        }

        foreach (var participant in participants)
        {
            participant.DrainParticipantAborts();
            participant.UpdateAttachmentParticipant();
        }
    }

    private void FailAll(
        List<ILiveTransactionParticipant> participants,
        LiveTransaction transaction,
        Exception error)
    {
        using (_scope.Enter())
        {
            foreach (var participant in participants)
            {
                participant.RollBackParticipantUnderGate(transaction, error);
            }

            transaction.TryFail(error);
        }

        foreach (var participant in participants)
        {
            participant.DrainParticipantAborts();
            participant.UpdateAttachmentParticipant();
        }
    }

    private interface ITablePlan
    {
        object TableKey { get; }

        int OperationCount { get; }

        ILiveTransactionParticipant Participant { get; }

        /// <summary>Throws <see cref="LiveMissingHandlerException"/> if a staged mutation has nothing to persist it without a persist callback.</summary>
        void EnsureDefaultPersistence();

        object StageUnderGate(LiveTransaction transaction, CancellationToken cancellationToken, out LiveContext? context);
    }

    private sealed class TablePlan<TRow, TKey>(ILiveTable<TRow, TKey> table, ILiveTableBatchTarget<TRow, TKey> target) : ITablePlan
        where TRow : notnull
        where TKey : notnull
    {
        public object TableKey => table;

        public int OperationCount => Operations.Count;

        public ILiveTransactionParticipant Participant => target;

        public void EnsureDefaultPersistence()
        {
            if (target.FindUnpersistable(Operations) is { } kind)
            {
                throw new LiveMissingHandlerException(
                    kind,
                    $"{LiveTable<TRow, TKey>.Describe(kind)} on ILiveTable<{typeof(TRow).Name}, {typeof(TKey).Name}> in Execute(...) has nothing to persist it: " +
                    $"the table has no OnBatch or On{kind} handler and no persist callback was passed. Pass persist to " +
                    "Execute(...), or configure the table's handlers.");
            }
        }

        public List<StagedOp<TRow, TKey>> Operations { get; } = [];

        public object StageUnderGate(LiveTransaction transaction, CancellationToken cancellationToken, out LiveContext? context) =>
            target.StageParticipantUnderGate(transaction, Operations, cancellationToken, out context);
    }

    private sealed class Builder(IServiceProvider services) : ILiveTransactionBuilder
    {
        private readonly Dictionary<object, ITablePlan> _byTable = new(ReferenceEqualityComparer.Instance);

        public IServiceProvider Services => services;

        public List<ITablePlan> Plans { get; } = [];

        public ILiveTable<TRow, TKey> Table<TRow, TKey>(string? name = null)
            where TRow : notnull
            where TKey : notnull =>
            name is null
                ? services.GetRequiredService<ILiveTable<TRow, TKey>>()
                : services.GetRequiredKeyedService<ILiveTable<TRow, TKey>>(name);

        public void Insert<TRow, TKey>(ILiveTable<TRow, TKey> table, TRow row)
            where TRow : notnull
            where TKey : notnull
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(row);
            var plan = GetOrCreatePlan(table);
            plan.Operations.Add(new StagedOp<TRow, TKey>(LiveMutationKind.Insert, targetKey(table, row), row, null));
        }

        public void Update<TRow, TKey>(ILiveTable<TRow, TKey> table, TKey key, Func<TRow, TRow> change)
            where TRow : notnull
            where TKey : notnull
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(change);
            GetOrCreatePlan(table).Operations.Add(new StagedOp<TRow, TKey>(LiveMutationKind.Update, key, default, change));
        }

        public void Delete<TRow, TKey>(ILiveTable<TRow, TKey> table, TKey key)
            where TRow : notnull
            where TKey : notnull
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(key);
            GetOrCreatePlan(table).Operations.Add(new StagedOp<TRow, TKey>(LiveMutationKind.Delete, key, default, null));
        }

        private static TKey targetKey<TRow, TKey>(ILiveTable<TRow, TKey> table, TRow row)
            where TRow : notnull
            where TKey : notnull =>
            ((ILiveTableBatchTarget<TRow, TKey>)table).KeySelector(row);

        private TablePlan<TRow, TKey> GetOrCreatePlan<TRow, TKey>(ILiveTable<TRow, TKey> table)
            where TRow : notnull
            where TKey : notnull
        {
            if (table is not ILiveTableBatchTarget<TRow, TKey> target)
            {
                throw new NotSupportedException($"The table implementation '{table.GetType().Name}' does not support multi-table transactions.");
            }

            if (_byTable.TryGetValue(table, out var existing))
            {
                return (TablePlan<TRow, TKey>)existing;
            }

            var created = new TablePlan<TRow, TKey>(table, target);
            _byTable[table] = created;
            Plans.Add(created);
            return created;
        }
    }
}
