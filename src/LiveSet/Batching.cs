using DynamicData.Kernel;
using System.Runtime.CompilerServices;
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

    /// <summary>Puts a row in place of the one with its key, or adds it if there is none.</summary>
    Upsert,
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

    /// <summary>The mutation kind (<see cref="LiveMutationKind.Insert"/>, <see cref="LiveMutationKind.Update"/>, <see cref="LiveMutationKind.Delete"/>, <see cref="LiveMutationKind.Upsert"/>).</summary>
    public LiveMutationKind Kind { get; }

    /// <summary>The row key.</summary>
    public TKey Key { get; }

    /// <summary>The effective row immediately before this mutation (<see langword="default"/> for an insert or upsert of a key the table doesn't show).</summary>
    public TRow? Original { get; }

    /// <summary>The effective row immediately after this mutation (<see langword="default"/> for a delete).</summary>
    public TRow? Modified { get; }

    /// <summary>
    /// The row this mutation is about, never <see langword="null"/>: <see cref="Modified"/> for an insert, update or upsert, and
    /// <see cref="Original"/>, the deleted row, for a delete.
    /// </summary>
    public TRow Row => (Kind == LiveMutationKind.Delete ? Original : Modified)
        ?? throw new InvalidOperationException($"The {typeof(TRow).Name} with key '{Key}' is no longer visible.");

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
        AllTransactions = [transaction];
    }

    /// <summary>The atomic transaction being persisted.</summary>
    public LiveTransaction Transaction { get; }

    internal IReadOnlyList<LiveTransaction> AllTransactions { get; init; }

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

    /// <summary>What the source said when the handler started (<see cref="ILiveWriteTarget{TRow, TKey}.BeginHandler"/>).</summary>
    internal object? WriteOrigin { get; private set; }

    /// <summary>Called right before the handler, so the source can tell how old the rows it writes may be.</summary>
    internal void BeginHandler() => WriteOrigin = (_fence as ILiveWriteTarget<TRow, TKey>)?.BeginHandler();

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
            return participant.WaitForFenceAsync(AllTransactions, token, effective);
        }

        var fence = TxFence.Resolve(_fence, token, $"ILiveTable<{typeof(TRow).Name}, {typeof(TKey).Name}>");
        if (fence.IsDeliveringOrSeen is { } probe)
        {
            RegisterFenceProbe?.Invoke(probe);
        }

        return fence.WaitAsync(_fenceTimeout, effective);
    }

    /// <summary>
    /// Reads the table from its source again and completes when those rows have been applied, so the optimistic rows stay
    /// until then. For Fetch, Postgrest and Supabase tables, which do this by themselves after a handler that
    /// returned without <see cref="WriteUpsert"/>, <see cref="WriteDelete"/> or <see cref="WriteBatch"/>.
    /// </summary>
    public Task RefreshAsync(CancellationToken cancellationToken = default) => WaitForTxAsync(new LiveRefresh(), cancellationToken);

    /// <summary>
    /// Shows the row the server returned in place of the optimistic one, in one step and without reading the table again.
    /// </summary>
    /// <remarks>
    /// For Fetch, Postgrest and Supabase tables. Pass only what the server returned: scopes that share the table's rows
    /// see it too.
    /// </remarks>
    public void WriteUpsert(TRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        WriteBatch(b => b.Upsert(row));
    }

    /// <summary>Removes the row with <paramref name="key"/>, which the server has deleted, without reading the table again.</summary>
    /// <remarks><inheritdoc cref="WriteUpsert" path="/remarks"/></remarks>
    public void WriteDelete(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        WriteBatch(b => b.Delete(key));
    }

    /// <summary>Shows several rows the server returned or deleted, together and without reading the table again.</summary>
    /// <remarks><inheritdoc cref="WriteUpsert" path="/remarks"/></remarks>
    /// <param name="write">Names the rows. It runs at once and must not wait for anything.</param>
    public void WriteBatch(Action<ILiveWriteBatch<TRow, TKey>> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var refresh = Participant is LiveTable<TRow, TKey> table
            ? LiveDirectWrites.OnTable(table, AllTransactions, Context, Optional<TKey>.None, WriteOrigin, write)
            : LiveDirectWrites.OnFence(_fence, RegisterFenceProbe, WriteOrigin, write);
        HasDirectSourceWrite = true;
        if (refresh is not null)
        {
            AddDirectWriteRefresh(refresh);
        }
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

    /// <summary>Stages an optimistic upsert: the row replaces the one with its key, or is added.</summary>
    void Upsert(TRow row);

    /// <summary>
    /// Stages an optimistic update. <paramref name="change"/> must be pure and keep the row's key: LiveSet runs it again if
    /// an earlier change it was made on fails to save.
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

    /// <summary>Stages an optimistic upsert on <paramref name="table"/>: the row replaces the one with its key, or is added.</summary>
    void Upsert<TRow, TKey>(ILiveTable<TRow, TKey> table, TRow row)
        where TRow : notnull
        where TKey : notnull;

    /// <summary>
    /// Stages an optimistic update on <paramref name="table"/>. <paramref name="change"/> must be pure and keep the row's
    /// key: LiveSet runs it again if an earlier change it was made on fails to save.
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
    private readonly Dictionary<object, object>? _writeOrigins;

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
        AllTransactions = [transaction];
        foreach (var table in mutationsByTable.Keys)
        {
            if (table is ILiveTransactionParticipant participant && participant.BeginWrites() is { } origin)
            {
                (_writeOrigins ??= new(ReferenceEqualityComparer.Instance))[table] = origin;
            }
        }
    }

    /// <summary>The atomic transaction being persisted.</summary>
    public LiveTransaction Transaction { get; }

    internal IReadOnlyList<LiveTransaction> AllTransactions { get; init; }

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
        return participant.WaitForFenceAsync(AllTransactions, token, effectiveToken);
    }

    /// <summary>
    /// Reads <paramref name="table"/> from its source again and completes when those rows have been applied, so its
    /// optimistic rows stay until then. For Fetch, Postgrest and Supabase tables.
    /// </summary>
    public Task RefreshAsync<TRow, TKey>(ILiveTable<TRow, TKey> table, CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull =>
        WaitForTxAsync(table, new LiveRefresh(), cancellationToken);

    /// <summary>
    /// Shows the row the server returned for <paramref name="table"/> in place of the optimistic one, in one step and
    /// without reading the table again.
    /// </summary>
    /// <remarks>
    /// For Fetch, Postgrest and Supabase tables. Pass only what the server returned: scopes that share the table's rows
    /// see it too.
    /// </remarks>
    public void WriteUpsert<TRow, TKey>(ILiveTable<TRow, TKey> table, TRow row)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(row);
        WriteBatch(table, b => b.Upsert(row));
    }

    /// <summary>Removes the row with <paramref name="key"/>, which the server has deleted, from <paramref name="table"/>.</summary>
    /// <remarks><inheritdoc cref="WriteUpsert" path="/remarks"/></remarks>
    public void WriteDelete<TRow, TKey>(ILiveTable<TRow, TKey> table, TKey key)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(key);
        WriteBatch(table, b => b.Delete(key));
    }

    /// <summary>Shows several rows of <paramref name="table"/> the server returned or deleted, together.</summary>
    /// <remarks><inheritdoc cref="WriteUpsert" path="/remarks"/></remarks>
    /// <param name="table">The table.</param>
    /// <param name="write">Names the rows. It runs at once and must not wait for anything.</param>
    public void WriteBatch<TRow, TKey>(ILiveTable<TRow, TKey> table, Action<ILiveWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(write);
        var live = LiveDirectWrites.Require(table, nameof(WriteBatch));
        if (LiveDirectWrites.OnTable(live, AllTransactions, OriginContext, Optional<TKey>.None, WriteOriginFor(table), write) is { } refresh)
        {
            AddPostPersistRefresh(ct => refresh(LiveDirectWrites.FallbackTimeout, ct));
        }
    }

    /// <summary>What <paramref name="table"/>'s source said when this context was made, if the transaction changed the table.</summary>
    internal object? WriteOriginFor(object table) => _writeOrigins?.GetValueOrDefault(table);
}

/// <summary>
/// A manual, multi-step optimistic draft transaction (TanStack DB's <c>createTransaction({ autoCommit: false })</c>).
/// Each <see cref="Mutate"/> call stages optimistic changes immediately in <see cref="LiveTransactionState.Pending"/>
/// state across live queries, indexes, and joins without persisting; <see cref="Commit"/> persists every staged mutation
/// atomically; <see cref="Rollback"/> (or <see cref="Dispose"/> while still <see cref="LiveTransactionState.Pending"/>)
/// discards all staged changes.
/// </summary>
public sealed class LiveDraftTransaction : IDisposable
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private abstract record DraftPhase
    {
        public sealed record Pending : DraftPhase;

        public sealed record Persisting : DraftPhase;

        public sealed record Completed : DraftPhase;

        public sealed record RolledBack(Exception Error) : DraftPhase;
    }

    private sealed class OperationWaiter
    {
        public ManualResetEventSlim Ready { get; } = new(false);

        public bool GrantedTurn { get; set; }
    }

    private readonly LiveTransactionRunner _runner;
    private readonly LiveScope _scope;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly Func<LiveTransactionContext, Task>? _defaultPersist;
    private readonly CancellationTokenSource _abortCts;
    private readonly List<CancellationTokenSource> _stepCtsList = [];
    private readonly List<LiveTransaction> _steps = [];
    private readonly List<ILiveTransactionParticipant> _participants = [];
    private readonly HashSet<ILiveTransactionParticipant> _participantSet = new(ReferenceEqualityComparer.Instance);
    private readonly List<LiveTransactionRunner.IDraftTableState> _tableStates = [];
    private readonly Dictionary<object, LiveTransactionRunner.IDraftTableState> _tableStateByTable = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<(ILiveTransactionParticipant Participant, LiveTransaction StepTx)> _pendingPublishes = [];
    private readonly Queue<OperationWaiter> _operationWaiters = [];

    private DraftPhase _phase = new DraftPhase.Pending();
    private LiveContext? _originContext;
    private ClaimsPrincipal? _originUser;
    private bool _operationBusy;
    private int? _collectingThreadId;
    private int? _publishingThreadId;

    internal LiveDraftTransaction(
        LiveTransactionRunner runner,
        LiveScope scope,
        IServiceProvider services,
        TimeProvider time,
        Func<LiveTransactionContext, Task>? defaultPersist,
        CancellationToken scopeToken)
    {
        _runner = runner;
        _scope = scope;
        _services = services;
        _time = time;
        _defaultPersist = defaultPersist;
        _abortCts = CancellationTokenSource.CreateLinkedTokenSource(scopeToken);
        Transaction = new LiveTransaction(LiveSequence.Next(), time.GetUtcNow())
        {
            Log = scope.Log,
            Operation = "ILiveTransactions.BeginDraft(...)",
            IsMultiTable = true,
        };
        Transaction.SetState(LiveTransactionState.Pending);
    }

    /// <summary>The umbrella transaction handle representing this draft's lifecycle and persistence completion.</summary>
    public LiveTransaction Transaction { get; }

    /// <summary>The current lifecycle state of this draft (<see cref="LiveTransactionState.Pending"/> until committed or rolled back).</summary>
    public LiveTransactionState State => Transaction.State;

    /// <summary><see langword="true"/> when no mutations are currently staged in this draft.</summary>
    public bool IsEmpty
    {
        get
        {
            using (_scope.Enter())
            {
                return _steps.Count == 0;
            }
        }
    }

    /// <summary>Returns an immutable snapshot of all mutations staged so far on <paramref name="table"/> in this draft.</summary>
    public IReadOnlyList<TableMutation<TRow, TKey>> MutationsFor<TRow, TKey>(ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        using (_scope.Enter())
        {
            return _tableStateByTable.TryGetValue(table, out var state)
                ? (IReadOnlyList<TableMutation<TRow, TKey>>)state.SnapshotMutations()
                : [];
        }
    }

    /// <summary>
    /// Stages another step of optimistic mutations into this draft immediately without persisting. If a validation error
    /// is thrown (such as updating a missing key), only this <see cref="Mutate"/> call unwinds and earlier draft steps stay intact.
    /// </summary>
    public void Mutate(Action<ILiveTransactionBuilder> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        _runner.ThrowIfDisposed();

        var currentThread = Environment.CurrentManagedThreadId;
        var ownsTurn = AcquireOperationTurn(nameof(Mutate));
        try
        {
            using (_scope.Enter())
            {
                FlushPendingPublishesUnderGate();
                EnsurePendingForMutateUnderGate();
                _collectingThreadId = currentThread;
            }

            LiveTransactionRunner.Builder builder;
            try
            {
                builder = new LiveTransactionRunner.Builder(_services);
                using (_scope.BeginCollecting("LiveDraftTransaction.Mutate(...)"))
                {
                    mutate(builder);
                }
            }
            finally
            {
                using (_scope.Enter())
                {
                    _collectingThreadId = null;
                }
            }

            if (builder.Plans.Count == 0)
            {
                using (_scope.Enter())
                {
                    EnsurePendingForMutateUnderGate();
                }

                return;
            }

            var stepTx = new LiveTransaction(LiveSequence.Next(), _time.GetUtcNow())
            {
                IsMultiTable = true,
            };
            stepTx.SetState(LiveTransactionState.Pending);
            CancellationTokenSource? stepCts = null;

            var holds = new List<IDisposable>(builder.Plans.Count);
            var stepParticipants = new List<ILiveTransactionParticipant>(builder.Plans.Count);
            var contextMismatch = false;
            Exception? externalAbortError = null;
            var acceptedStep = false;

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
                        EnsurePendingForMutateUnderGate();
                        if (_abortCts.IsCancellationRequested)
                        {
                            externalAbortError = new LiveContextChangedException();
                            AbortDraftUnderGate(externalAbortError, disposeCts: true);
                        }
                        else
                        {
                            stepCts = CancellationTokenSource.CreateLinkedTokenSource(_abortCts.Token);
                            stepTx.ConfigureCoordinator(stepCts, (error, initiator) => OnStepExternallyAborted(error, initiator));

                            var stepMutations = new List<(LiveTransactionRunner.ITablePlan Plan, object Mutations)>(builder.Plans.Count);
                            LiveContext? stepContext = _originContext;
                            ClaimsPrincipal? stepUser = _originUser;

                            foreach (var plan in builder.Plans)
                            {
                                if (stepTx.State == LiveTransactionState.Failed || _abortCts.IsCancellationRequested)
                                {
                                    break;
                                }

                                stepParticipants.Add(plan.Participant);
                                var mutations = plan.StageUnderGate(stepTx, _abortCts.Token, out var tableContext);
                                if (tableContext is not null)
                                {
                                    if (stepContext is not null &&
                                        !tableContext.IsSamePartitionAs(stepContext))
                                    {
                                        contextMismatch = true;
                                        break;
                                    }

                                    stepContext = tableContext;
                                    stepUser = tableContext.User;
                                }

                                stepMutations.Add((plan, mutations));
                                if (stepTx.State == LiveTransactionState.Failed || _abortCts.IsCancellationRequested)
                                {
                                    break;
                                }
                            }

                            if (contextMismatch || stepTx.State == LiveTransactionState.Failed || _abortCts.IsCancellationRequested)
                            {
                                foreach (var participant in stepParticipants)
                                {
                                    participant.DiscardUnpublishedParticipantUnderGate(stepTx);
                                }

                                externalAbortError = stepTx.AbortError ?? new LiveContextChangedException();
                                stepTx.TryFail(externalAbortError);
                                AbortDraftUnderGate(externalAbortError, disposeCts: true);
                            }
                            else
                            {
                                // Record the step into _participants, _steps, and _tableStates BEFORE publishing to table caches,
                                // so any synchronous Connect() observer reading MutationsFor/IsEmpty or calling Commit/Rollback/Dispose
                                // sees a complete, untorn draft that includes this step.
                                foreach (var participant in stepParticipants)
                                {
                                    if (_participantSet.Add(participant))
                                    {
                                        _participants.Add(participant);
                                    }
                                }

                                _originContext = stepContext;
                                _originUser = stepUser;
                                _steps.Add(stepTx);
                                _stepCtsList.Add(stepCts);
                                acceptedStep = true;

                                foreach (var (plan, mutations) in stepMutations)
                                {
                                    if (!_tableStateByTable.TryGetValue(plan.TableKey, out var state))
                                    {
                                        state = plan.CreateDraftState();
                                        _tableStateByTable[plan.TableKey] = state;
                                        _tableStates.Add(state);
                                    }

                                    state.AppendFrom(plan, mutations);
                                }

                                foreach (var participant in stepParticipants)
                                {
                                    _pendingPublishes.Enqueue((participant, stepTx));
                                }

                                FlushPendingPublishesUnderGate();
                            }
                        }
                    }
                }
                catch (Exception ex) when (!acceptedStep)
                {
                    using (_scope.Enter())
                    {
                        foreach (var participant in stepParticipants)
                        {
                            participant.DiscardUnpublishedParticipantUnderGate(stepTx);
                        }
                    }

                    stepTx.TryFail(ex);
                    throw;
                }
                finally
                {
                    foreach (var participant in stepParticipants)
                    {
                        participant.DrainParticipantAborts();
                    }
                }
            }
            finally
            {
                if (!acceptedStep)
                {
                    stepCts?.Dispose();
                }

                for (var i = holds.Count - 1; i >= 0; i--)
                {
                    holds[i].Dispose();
                }
            }

            if (externalAbortError is not null)
            {
                FinishParticipantsAfterRollback(initiatingParticipant: null);
                throw new InvalidOperationException("The draft transaction was aborted because the context changed.", externalAbortError);
            }
        }
        finally
        {
            if (ownsTurn)
            {
                ReleaseOperationTurn();
            }
        }
    }

    /// <summary>
    /// Atomically persists all mutations staged in this draft using <paramref name="persist"/> (or the draft's default
    /// <c>persist</c> callback, or built-in local / single-table default persistence when neither is supplied).
    /// </summary>
    public LiveTransaction Commit(Func<LiveTransactionContext, Task>? persist = null)
    {
        _runner.ThrowIfDisposed();
        var effectivePersist = persist ?? _defaultPersist;

        var ownsTurn = AcquireOperationTurn(nameof(Commit));
        try
        {
            List<ILiveTransactionParticipant> participantsSnapshot;
            List<LiveTransaction> stepsSnapshot;
            Dictionary<object, object> mutationsByTable;
            LiveContext? originContext;
            ClaimsPrincipal? originUser;
            CancellationToken commitToken = default;

            Exception? commitCancelledError = null;
            using (_scope.Enter())
            {
                FlushPendingPublishesUnderGate();

                switch (_phase)
                {
                    case DraftPhase.Persisting:
                    case DraftPhase.Completed:
                        throw new InvalidOperationException("Commit has already been called on this draft transaction.");
                    case DraftPhase.RolledBack rb:
                        throw new InvalidOperationException("Cannot commit a draft transaction that has already been rolled back or aborted.", rb.Error);
                }

                if (_steps.Count == 0 && effectivePersist is null)
                {
                    _phase = new DraftPhase.Completed();
                    Transaction.TryComplete();
                    DisposeAbortCtsSafe();
                    return Transaction;
                }

                if (effectivePersist is null)
                {
                    foreach (var state in _tableStates)
                    {
                        state.EnsureDefaultPersistence();
                    }

                    foreach (var state in _tableStates)
                    {
                        if (_tableStates.Count > 1 && !state.Participant.SupportsAtomicCrossTableDefaultPersist)
                        {
                            throw new InvalidOperationException(
                                "Committing a multi-table draft transaction touching tables with custom persistence handlers requires an explicit 'persist' callback so earlier tables cannot commit before a later table fails.");
                        }

                        if (state.TotalOperationCount > 1 && !state.Participant.SupportsMultiMutationDefaultPersist)
                        {
                            throw new InvalidOperationException(
                                "Committing multiple mutations on a table with custom item handlers requires an OnBatch handler on the table or an explicit 'persist' callback.");
                        }
                    }
                }

                if (_abortCts.IsCancellationRequested)
                {
                    commitCancelledError = new LiveContextChangedException();
                    AbortDraftUnderGate(commitCancelledError, disposeCts: true);
                    participantsSnapshot = [];
                    stepsSnapshot = [];
                    mutationsByTable = [];
                    originContext = null;
                    originUser = null;
                }
                else
                {
                    commitToken = _abortCts.Token;
                    _phase = new DraftPhase.Persisting();
                    Transaction.SetState(LiveTransactionState.Persisting);
                    for (var i = 0; i < _steps.Count; i++)
                    {
                        _steps[i].SetState(LiveTransactionState.Persisting);
                    }

                    if (_steps.Count > 1)
                    {
                        var mergedSet = new HashSet<LiveTransaction>(_steps, ReferenceEqualityComparer.Instance);
                        for (var i = 0; i < _participants.Count; i++)
                        {
                            _participants[i].ClearIntraGroupSupersedingDeletesUnderGate(mergedSet);
                        }
                    }

                    participantsSnapshot = [.. _participants];
                    stepsSnapshot = [.. _steps];
                    mutationsByTable = new Dictionary<object, object>(_tableStates.Count, ReferenceEqualityComparer.Instance);
                    foreach (var state in _tableStates)
                    {
                        mutationsByTable[state.TableKey] = state.SnapshotMutations();
                    }

                    originContext = _originContext;
                    originUser = _originUser;
                }
            }

            if (commitCancelledError is not null)
            {
                FinishParticipantsAfterRollback(initiatingParticipant: null);
                throw new InvalidOperationException("Cannot commit a draft transaction that was aborted by a context change.", commitCancelledError);
            }

            originContext ??= _runner.ResolveCurrentContext();
            originUser ??= originContext?.User ?? Anonymous;
            var context = new LiveTransactionContext(Transaction, _services, originUser, mutationsByTable, commitToken)
            {
                OriginContext = originContext,
                AllTransactions = stepsSnapshot.Count > 0 ? stepsSnapshot : [Transaction],
            };

            Task persistTask;
            try
            {
                persistTask = (effectivePersist is not null
                    ? effectivePersist(context)
                    : LiveTransactionRunner.PersistAllParticipantsDefaultAsync(participantsSnapshot, Transaction, stepsSnapshot, commitToken))
                    ?? Task.CompletedTask;
            }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                FailCommittedDraft(participantsSnapshot, stepsSnapshot, ex);
                return Transaction;
            }

            if (persistTask.IsCompletedSuccessfully && !context.HasPostPersistRefreshes)
            {
                CompleteCommittedDraft(participantsSnapshot, stepsSnapshot);
            }
            else
            {
                _ = AwaitCommittedDraftAsync(participantsSnapshot, stepsSnapshot, persistTask, context);
            }

            return Transaction;
        }
        finally
        {
            if (ownsTurn)
            {
                ReleaseOperationTurn();
            }
        }
    }

    /// <summary>Commits this draft and waits until the change is saved.</summary>
    public Task CommitAsync(Func<LiveTransactionContext, Task>? persist = null) => Commit(persist).AsTask();

    /// <summary>
    /// Explicitly rolls back all optimistic mutations staged in this draft. Idempotent while pending or already rolled back;
    /// throws <see cref="InvalidOperationException"/> if <see cref="Commit"/> has already started.
    /// </summary>
    public void Rollback()
    {
        var didRollback = false;
        using (_scope.Enter())
        {
            if (_collectingThreadId == Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Cannot call Mutate, Commit, or Rollback re-entrantly from inside a draft Mutate callback.");
            }

            switch (_phase)
            {
                case DraftPhase.RolledBack:
                    return;
                case DraftPhase.Persisting:
                case DraftPhase.Completed:
                    throw new InvalidOperationException("Cannot manually roll back a draft transaction after Commit has started.");
                case DraftPhase.Pending:
                    AbortDraftUnderGate(new LiveDraftRolledBackException(), disposeCts: true);
                    didRollback = true;
                    break;
            }
        }

        if (didRollback)
        {
            FinishParticipantsAfterRollback(initiatingParticipant: null);
        }
    }

    /// <summary>
    /// Disposes the draft handle, automatically rolling back any staged optimistic mutations if the draft is still
    /// <see cref="LiveTransactionState.Pending"/> (leaving an already-committing or committed draft untouched).
    /// </summary>
    public void Dispose()
    {
        var didRollback = false;
        using (_scope.Enter())
        {
            if (_phase is DraftPhase.Pending)
            {
                AbortDraftUnderGate(new LiveDraftRolledBackException(), disposeCts: true);
                didRollback = true;
            }
        }

        if (didRollback)
        {
            FinishParticipantsAfterRollback(initiatingParticipant: null);
        }
    }

    private bool AcquireOperationTurn(string operationName)
    {
        var currentThread = Environment.CurrentManagedThreadId;
        var callerAlreadyHeldScope = _scope.IsEntered;
        OperationWaiter? waiter = null;

        using (_scope.Enter())
        {
            if (_collectingThreadId == currentThread)
            {
                throw new InvalidOperationException("Cannot call Mutate, Commit, or Rollback re-entrantly from inside a draft Mutate callback.");
            }

            if (_publishingThreadId == currentThread)
            {
                return false;
            }

            if (!_operationBusy)
            {
                _operationBusy = true;
                return true;
            }

            if (_phase is DraftPhase.RolledBack rb)
            {
                throw new InvalidOperationException(
                    operationName == nameof(Commit)
                        ? "Cannot commit a draft transaction that has already been rolled back or aborted."
                        : "Cannot stage mutations on a draft transaction that has already been rolled back or aborted.",
                    rb.Error);
            }

            if (callerAlreadyHeldScope)
            {
                throw new InvalidOperationException($"Cannot call {operationName} from inside a scope delivery callback while another thread is mutating the draft.");
            }

            waiter = new OperationWaiter();
            _operationWaiters.Enqueue(waiter);
        }

        try
        {
            waiter.Ready.Wait();
        }
        finally
        {
            waiter.Ready.Dispose();
        }

        if (!waiter.GrantedTurn)
        {
            using (_scope.Enter())
            {
                if (_phase is DraftPhase.RolledBack rb)
                {
                    throw new InvalidOperationException(
                        operationName == nameof(Commit)
                            ? "Cannot commit a draft transaction that has already been rolled back or aborted."
                            : "Cannot stage mutations on a draft transaction that has already been rolled back or aborted.",
                        rb.Error);
                }

                throw new InvalidOperationException($"Cannot {operationName} a draft transaction after Commit has started.");
            }
        }

        return true;
    }

    private void ReleaseOperationTurn()
    {
        OperationWaiter? next = null;
        using (_scope.Enter())
        {
            if (_operationWaiters.TryDequeue(out next))
            {
                next.GrantedTurn = true;
            }
            else
            {
                _operationBusy = false;
            }
        }

        next?.Ready.Set();
    }

    private void WakeAllWaitersWithoutTurnUnderGate()
    {
        while (_operationWaiters.TryDequeue(out var waiter))
        {
            waiter.GrantedTurn = false;
            waiter.Ready.Set();
        }
    }

    private void FlushPendingPublishesUnderGate()
    {
        if (_pendingPublishes.Count == 0)
        {
            return;
        }

        var prevPublishingThread = _publishingThreadId;
        _publishingThreadId = Environment.CurrentManagedThreadId;
        try
        {
            while (_phase is DraftPhase.Pending && _pendingPublishes.TryDequeue(out var pending))
            {
                pending.Participant.PublishStagedParticipantUnderGate(pending.StepTx);
            }
        }
        finally
        {
            // If a Connect() subscriber threw an exception while the draft is still Pending, finish publishing any
            // remaining tables of the already-recorded step so _pendingStagedKeys stays consistent across tables.
            while (_phase is DraftPhase.Pending && _pendingPublishes.TryDequeue(out var remaining))
            {
                try
                {
                    remaining.Participant.PublishStagedParticipantUnderGate(remaining.StepTx);
                }
#pragma warning disable CA1031
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }

            _publishingThreadId = prevPublishingThread;
        }
    }

    private void EnsurePendingForMutateUnderGate()
    {
        switch (_phase)
        {
            case DraftPhase.Pending:
                return;
            case DraftPhase.RolledBack rb:
                throw new InvalidOperationException("Cannot stage mutations on a draft transaction that has already been rolled back or aborted.", rb.Error);
            default:
                throw new InvalidOperationException("Cannot stage mutations on a draft transaction after Commit has started.");
        }
    }

    private void OnStepExternallyAborted(Exception error, object? initiatingParticipant)
    {
        var didAbort = false;
        using (_scope.Enter())
        {
            if (_phase is DraftPhase.Pending or DraftPhase.Persisting)
            {
                AbortDraftUnderGate(error, disposeCts: _phase is DraftPhase.Pending);
                didAbort = true;
            }
        }

        if (didAbort)
        {
            FinishParticipantsAfterRollback(initiatingParticipant);
        }
    }

    private void AbortDraftUnderGate(Exception error, bool disposeCts)
    {
        _phase = new DraftPhase.RolledBack(error);
        _pendingPublishes.Clear();
        WakeAllWaitersWithoutTurnUnderGate();
        for (var i = _steps.Count - 1; i >= 0; i--)
        {
            var stepTx = _steps[i];
            for (var p = 0; p < _participants.Count; p++)
            {
                _participants[p].RollBackParticipantUnderGate(stepTx, error);
            }

            stepTx.TryFail(error);
        }

        _tableStates.Clear();
        _tableStateByTable.Clear();
        Transaction.TryFail(error);
        if (disposeCts)
        {
            DisposeAbortCtsSafe();
        }
        else
        {
            CancelAbortCtsSafe();
        }
    }

    private void FinishParticipantsAfterRollback(object? initiatingParticipant)
    {
        ILiveTransactionParticipant[] snapshot;
        using (_scope.Enter())
        {
            snapshot = [.. _participants];
        }

        foreach (var participant in snapshot)
        {
            participant.DrainParticipantAborts();
            if (!ReferenceEquals(participant, initiatingParticipant))
            {
                participant.UpdateAttachmentParticipant();
            }
        }
    }

    private async Task AwaitCommittedDraftAsync(
        List<ILiveTransactionParticipant> participants,
        List<LiveTransaction> steps,
        Task persistTask,
        LiveTransactionContext context)
    {
        try
        {
            await persistTask.ConfigureAwait(false);
            if (context.HasPostPersistRefreshes)
            {
                await context.AwaitPostPersistRefreshesAsync().ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031
        catch (Exception ex)
#pragma warning restore CA1031
        {
            FailCommittedDraft(participants, steps, ex);
            return;
        }

        CompleteCommittedDraft(participants, steps);
    }

    private void CompleteCommittedDraft(List<ILiveTransactionParticipant> participants, List<LiveTransaction> steps)
    {
        var completed = false;
        using (_scope.Enter())
        {
            if (_phase is not DraftPhase.Persisting || Transaction.State == LiveTransactionState.Failed)
            {
                DisposeAbortCtsSafe();
                return;
            }

            _phase = new DraftPhase.Completed();
            for (var i = 0; i < steps.Count; i++)
            {
                var stepTx = steps[i];
                foreach (var participant in participants)
                {
                    participant.CompleteParticipantUnderGate(stepTx);
                }

                stepTx.TryComplete();
            }

            Transaction.TryComplete();
            DisposeAbortCtsSafe();
            completed = true;
        }

        if (completed)
        {
            foreach (var participant in participants)
            {
                participant.DrainParticipantAborts();
                participant.UpdateAttachmentParticipant();
            }
        }
    }

    private void FailCommittedDraft(List<ILiveTransactionParticipant> participants, List<LiveTransaction> steps, Exception error)
    {
        var failedNow = false;
        using (_scope.Enter())
        {
            if (_phase is DraftPhase.RolledBack or DraftPhase.Completed)
            {
                DisposeAbortCtsSafe();
                return;
            }

            _phase = new DraftPhase.RolledBack(error);
            for (var i = steps.Count - 1; i >= 0; i--)
            {
                var stepTx = steps[i];
                foreach (var participant in participants)
                {
                    participant.RollBackParticipantUnderGate(stepTx, error);
                }

                stepTx.TryFail(error);
            }

            _tableStates.Clear();
            _tableStateByTable.Clear();
            Transaction.TryFail(error);
            DisposeAbortCtsSafe();
            failedNow = true;
        }

        if (failedNow)
        {
            foreach (var participant in participants)
            {
                participant.DrainParticipantAborts();
                participant.UpdateAttachmentParticipant();
            }
        }
    }

    private void CancelAbortCtsSafe()
    {
        try
        {
            _abortCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException)
        {
        }
    }

    private void DisposeAbortCtsSafe()
    {
        CancelAbortCtsSafe();

        for (var i = 0; i < _stepCtsList.Count; i++)
        {
            try
            {
                _stepCtsList[i].Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _stepCtsList.Clear();

        try
        {
            _abortCts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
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
    /// <remarks>
    /// A transaction id that <paramref name="persist"/> returns is ignored, since it doesn't say which table to wait on.
    /// Use <see cref="LiveTransactionContext.WaitForTxAsync{TRow, TKey, TTxToken}"/>.
    /// </remarks>
    LiveTransaction Execute(Action<ILiveTransactionBuilder> mutate, Func<LiveTransactionContext, Task>? persist = null);

    /// <summary>
    /// Creates paced optimistic mutations (TanStack DB's <c>createPacedMutations</c>): each call applies
    /// <paramref name="onMutate"/>'s changes at once, and <paramref name="strategy"/> decides when
    /// <paramref name="persist"/> runs (debounce and throttle merge calls into one persist). Dispose the result when done.
    /// </summary>
    LivePacedMutations<TInput> CreatePacedMutations<TInput>(
        Action<TInput, ILiveTransactionBuilder> onMutate,
        Func<LivePacedContext, Task> persist,
        LivePacingStrategy strategy);

    /// <summary>
    /// Opens a manual draft transaction (TanStack DB's <c>createTransaction({ autoCommit: false })</c>): each
    /// <see cref="LiveDraftTransaction.Mutate"/> call stages optimistic changes immediately in
    /// <see cref="LiveTransactionState.Pending"/> state without persisting, <see cref="LiveDraftTransaction.Commit"/>
    /// persists every staged mutation atomically, and <see cref="LiveDraftTransaction.Rollback"/> (or
    /// <see cref="LiveDraftTransaction.Dispose"/> while still pending) discards all staged mutations.
    /// </summary>
    LiveDraftTransaction BeginDraft(Func<LiveTransactionContext, Task>? persist = null);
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

    /// <summary>Invokes the action and waits until the change is saved.</summary>
    public Task ExecuteAsync(TInput input) => Invoke(input).AsTask();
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
    /// is <see langword="null"/>; single-mutation batches may also use <c>OnInsert</c> / <c>OnUpdate</c> / <c>OnDelete</c> / <c>OnUpsert</c>).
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
        var scope = (table as ILiveScopedTable)?.Scope;
        scope?.ThrowIfCollecting($"ILiveTable<{typeof(TRow).Name}, {typeof(TKey).Name}>.Batch(...)");
        using (scope?.BeginCollecting("Batch(...)"))
        {
            mutate(collector);
        }

        return target.ExecuteBatch(collector.Operations, persist);
    }

    /// <summary>
    /// <inheritdoc cref="Batch{TRow, TKey}(ILiveTable{TRow, TKey}, Action{ILiveTableBatch{TRow, TKey}}, Func{BatchMutationContext{TRow, TKey}, Task})" path="/summary"/>
    /// The transaction id <paramref name="persist"/> returns is waited for, as with
    /// <see cref="BatchMutationContext{TRow, TKey}.WaitForTxAsync{TTxToken}"/>; <see langword="null"/> means there is nothing to wait for.
    /// </summary>
    [OverloadResolutionPriority(1)] // A callback that only throws fits both overloads that return an id.
    public static LiveTransaction Batch<TRow, TKey>(
        this ILiveTable<TRow, TKey> table,
        Action<ILiveTableBatch<TRow, TKey>> mutate,
        Func<BatchMutationContext<TRow, TKey>, Task<ulong?>>? persist)
        where TRow : notnull
        where TKey : notnull
    {
        Func<BatchMutationContext<TRow, TKey>, Task>? wait = persist is null ? null : async Task (ctx) =>
        {
            if (await persist(ctx).ConfigureAwait(false) is { } txid)
            {
                await ctx.WaitForTxAsync(txid).ConfigureAwait(false);
            }
        };
        return table.Batch(mutate, wait);
    }

    /// <inheritdoc cref="Batch{TRow, TKey}(ILiveTable{TRow, TKey}, Action{ILiveTableBatch{TRow, TKey}}, Func{BatchMutationContext{TRow, TKey}, Task{ulong?}})"/>
    public static LiveTransaction Batch<TRow, TKey>(
        this ILiveTable<TRow, TKey> table,
        Action<ILiveTableBatch<TRow, TKey>> mutate,
        Func<BatchMutationContext<TRow, TKey>, Task<ulong>>? persist)
        where TRow : notnull
        where TKey : notnull
    {
        Func<BatchMutationContext<TRow, TKey>, Task>? wait = persist is null
            ? null
            : async Task (ctx) => await ctx.WaitForTxAsync(await persist(ctx).ConfigureAwait(false)).ConfigureAwait(false);
        return table.Batch(mutate, wait);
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
        builder.Services.AddScoped(sp => new LiveAction<TInput>(sp.GetRequiredService<ILiveTransactions>(), mutate, persist));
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

        public void Upsert(TRow row)
        {
            ArgumentNullException.ThrowIfNull(row);
            Operations.Add(new StagedOp<TRow, TKey>(LiveMutationKind.Upsert, keySelector(row), row, null));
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

    /// <summary>Tells the table's source that a <c>persist</c> callback starts, which may write rows to it.</summary>
    object? BeginWrites();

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

    Task PersistParticipantDefaultAsync(LiveTransaction umbrellaTransaction, IReadOnlyList<LiveTransaction> transactions, CancellationToken cancellationToken);

    Task<ILocalPreparedBatch?> PrepareLocalParticipantAsync(LiveTransaction transaction, CancellationToken cancellationToken);

    Task<ILocalPreparedBatch?> PrepareLocalParticipantAsync(LiveTransaction umbrellaTransaction, IReadOnlyList<LiveTransaction> transactions, CancellationToken cancellationToken);

    Task WaitForFenceAsync<TTxToken>(LiveTransaction transaction, TTxToken token, CancellationToken cancellationToken);

    Task WaitForFenceAsync<TTxToken>(IReadOnlyList<LiveTransaction> transactions, TTxToken token, CancellationToken cancellationToken);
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
    private const string ExecuteOperation = "ILiveTransactions.Execute(...)";
    private bool _disposed;

    /// <summary>The scope's gate, the same instance the scope's tables use.</summary>
    internal LiveScope Scope => _scope;

    public IServiceProvider Services => services;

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

    public LiveDraftTransaction BeginDraft(Func<LiveTransactionContext, Task>? persist = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new LiveDraftTransaction(this, _scope, services, time, persist, _scopeCts.Token);
    }

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public LiveTransaction Execute(Action<ILiveTransactionBuilder> mutate, Func<LiveTransactionContext, Task>? persist = null)
    {
        _scope.ThrowIfCollecting(ExecuteOperation);
        return ExecuteAs(ExecuteOperation, mutate, persist);
    }

    /// <summary><see cref="Execute"/> for a caller that may nest: a paced call made inside another's callback joins its run.</summary>
    internal LiveTransaction ExecuteAs(string operation, Action<ILiveTransactionBuilder> mutate, Func<LiveTransactionContext, Task>? persist)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var builder = new Builder(services);
        using (_scope.BeginCollecting(operation))
        {
            mutate(builder);
        }

        var transaction = new LiveTransaction(LiveSequence.Next(), time.GetUtcNow())
        {
            Log = _scope.Log,
            Operation = operation,
        };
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
                                !tableContext.IsSamePartitionAs(capturedContext))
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
#pragma warning disable CA1031 // Handler exceptions roll back all participants and fault the transaction.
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

    internal LiveContext? ResolveCurrentContext()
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
        CancellationToken cancellationToken) =>
        PersistAllParticipantsDefaultAsync(participants, transaction, [transaction], cancellationToken);

    internal static Task PersistAllParticipantsDefaultAsync(
        List<ILiveTransactionParticipant> participants,
        LiveTransaction umbrellaTransaction,
        IReadOnlyList<LiveTransaction> transactions,
        CancellationToken cancellationToken)
    {
        if (participants.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (participants.Count == 1)
        {
            return participants[0].PersistParticipantDefaultAsync(umbrellaTransaction, transactions, cancellationToken);
        }

        return RunTwoPhaseLocalAsync(participants, umbrellaTransaction, transactions, cancellationToken);

        static async Task RunTwoPhaseLocalAsync(
            List<ILiveTransactionParticipant> list,
            LiveTransaction tx,
            IReadOnlyList<LiveTransaction> txs,
            CancellationToken ct)
        {
            var ordered = list.OrderBy(static p => p.ParticipantOrderId).ToArray();
            var prepared = new List<ILocalPreparedBatch>(ordered.Length);
            try
            {
                foreach (var participant in ordered)
                {
                    var item = await participant.PrepareLocalParticipantAsync(tx, txs, ct).ConfigureAwait(false);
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
#pragma warning disable CA1031 // Handler exceptions roll back all participants and fault the transaction.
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

    internal interface IDraftTableState
    {
        object TableKey { get; }

        int TotalOperationCount { get; }

        ILiveTransactionParticipant Participant { get; }

        void AppendFrom(ITablePlan plan, object mutations);

        void EnsureDefaultPersistence();

        object SnapshotMutations();
    }

    private sealed class DraftTableState<TRow, TKey>(ILiveTable<TRow, TKey> table, ILiveTableBatchTarget<TRow, TKey> target) : IDraftTableState
        where TRow : notnull
        where TKey : notnull
    {
        private readonly List<StagedOp<TRow, TKey>> _operations = [];
        private readonly List<TableMutation<TRow, TKey>> _mutations = [];

        public object TableKey => table;

        public int TotalOperationCount => _operations.Count;

        public ILiveTransactionParticipant Participant => target;

        public void AppendFrom(ITablePlan plan, object mutations)
        {
            var typedPlan = (TablePlan<TRow, TKey>)plan;
            _operations.AddRange(typedPlan.Operations);
            _mutations.AddRange((IReadOnlyList<TableMutation<TRow, TKey>>)mutations);
        }

        public void EnsureDefaultPersistence()
        {
            if (target.FindUnpersistable(_operations) is { } kind)
            {
                throw new LiveMissingHandlerException(
                    kind,
                    $"{LiveTable<TRow, TKey>.Describe(kind)} on ILiveTable<{typeof(TRow).Name}, {typeof(TKey).Name}> in BeginDraft(...) / Commit(...) has nothing to persist it: " +
                    $"the table has no OnBatch or On{kind} handler and no persist callback was passed. Pass persist to " +
                    "BeginDraft(...) or Commit(...), or configure the table's handlers.");
            }
        }

        public object SnapshotMutations() => _mutations.ToArray();
    }

    internal interface ITablePlan
    {
        object TableKey { get; }

        int OperationCount { get; }

        ILiveTransactionParticipant Participant { get; }

        /// <summary>Throws <see cref="LiveMissingHandlerException"/> if a staged mutation has nothing to persist it without a persist callback.</summary>
        void EnsureDefaultPersistence();

        object StageUnderGate(LiveTransaction transaction, CancellationToken cancellationToken, out LiveContext? context);

        IDraftTableState CreateDraftState();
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

        public IDraftTableState CreateDraftState() => new DraftTableState<TRow, TKey>(table, target);
    }

    internal sealed class Builder(IServiceProvider services) : ILiveTransactionBuilder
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

        public void Upsert<TRow, TKey>(ILiveTable<TRow, TKey> table, TRow row)
            where TRow : notnull
            where TKey : notnull
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(row);
            GetOrCreatePlan(table).Operations.Add(new StagedOp<TRow, TKey>(LiveMutationKind.Upsert, targetKey(table, row), row, null));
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
