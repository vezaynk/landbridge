using System.Reactive.Disposables;
using System.Reflection;
using System.Reactive.Linq;
using System.Security.Claims;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// The scoped table (spec §4.2, §6): the rows of the source the current context resolves to, restricted by
/// <c>VisibleWhen</c>, with this scope's optimistic overlay on top.
/// </summary>
/// <remarks>
/// <para>
/// The table creates and owns its source, and keeps it only while it is in use: while anything is subscribed to one of
/// its observables or a transaction is in flight (spec §4.1, §8.2). <see cref="Lookup"/>, the mutations and
/// <see cref="CreateSeed"/> attach temporarily when nothing else holds it. Sharing between scopes, if any, is the
/// source's own.
/// </para>
/// <para>
/// Threading: the table's state is guarded by its scope's gate (<see cref="LiveScope"/>), shared by every table of the
/// scope, so a scope runs one thing at a time. The source's batches are posted to the gate and never wait for it.
/// Switching sources is decided and installed inside the gate, but the source is created outside it (a factory may
/// block): each switch takes a generation, and a create that a newer switch overtook is disposed instead of installed,
/// leaving the previous source in place until the newest create lands.
/// </para>
/// <para>
/// Failure isolation: a source may deliver to many scopes (the Electric client shares one stream per shape), so nothing
/// this table runs (its subscribers, update lambdas, <c>VisibleWhen</c>, the comparer) may throw back into the source's
/// delivery. Subscriber and predicate
/// failures surface as this table's <see cref="Error"/>; a throwing update lambda fails its own transaction. Context
/// failures fail closed: no source, no rows, pending transactions failed.
/// </para>
/// </remarks>
internal sealed class LiveTable<TRow, TKey> : ILiveTable<TRow, TKey>, ILiveTableSeeding<TRow>, ILiveTableBatchTarget<TRow, TKey>, IDisposable
    where TRow : notnull
    where TKey : notnull
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());
    private static readonly LiveContext AnonymousContext = new(Anonymous);
    private static readonly Func<object, object> ShallowCloneObject = (Func<object, object>)Delegate.CreateDelegate(
        typeof(Func<object, object>),
        typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!);

    [ThreadStatic]
    private static bool t_reportingLocalError;

    private readonly LiveScope _scope;
    private readonly LiveTableRegistration<TRow, TKey> _registration;
    private readonly LiveTableOptions<TRow, TKey> _options;
    private readonly ILiveContext _liveContext;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly EqualityComparer<TKey> _keyComparer = EqualityComparer<TKey>.Default;
    private readonly SourceCache<TRow, TKey> _rows;
    private readonly SourceCache<LiveItem<TRow>, TKey> _items;
    private readonly StatusValue<bool> _isSynced = new(false);
    private readonly StatusValue<Exception?> _error = new(null, ReferenceEqualityComparer.Instance);
    private readonly StatusValue<int> _pendingCount = new(0);
    private readonly StatusValue<IReadOnlySet<TKey>> _pendingKeys = new(new HashSet<TKey>(), SetComparer.Instance);
    private readonly Dictionary<TKey, List<TxEntry>> _transactions = [];
    private readonly Dictionary<LiveTransaction, List<TxEntry>> _byTransaction = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LiveTransaction, BatchMutationContext<TRow, TKey>> _stagedBatchContexts = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<LiveTransaction> _retiringTransactions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LiveTransaction, List<Func<bool>>> _fenceProbes = new(ReferenceEqualityComparer.Instance);
    private readonly long _participantOrderId = LiveSequence.Next();
    private readonly CancellationTokenSource _cts = new();
    private readonly SingleAssignmentDisposable _contextSubscription = new();

    private int _transactionCount;
    private int _holders;
    private bool _initialized;
    private TableLife _life;

    // The newest switch's generation, and the source its create is for (null: no create in flight). A create whose
    // generation is no longer the newest is disposed when it finishes.
    private long _attachGeneration;
    private LiveSourceRef? _creating;

    // Completes when the create for _creating has been installed, overtaken or abandoned (a fence wait joins it).
    private TaskCompletionSource? _createDone;

    // A delta arrived while the attached source wasn't the resolved source's (a switch in progress): its rows were
    // stored but not published, because visibility already follows the new context. The install publishes them.
    private bool _deferredRecompute;
    private bool _attachmentCheckQueued;

    /// <summary>A disposed table can still have a create in flight, so lifetime and the switch are separate.</summary>
    private enum TableLife
    {
        Live,
        Disposed,
        TornDown,
    }
    private int _recomputeDepth;
    private bool _recomputeDirty;
    private List<(LiveTransaction Transaction, Exception Error)>? _failed;
    private List<(LiveTransaction Transaction, Exception Error)>? _multiTableAborts;
    private LiveContext? _context;
    private LiveSourceRef? _resolved;
    private Attachment? _attachment;
    private LiveSeed<TRow>? _pendingSeed;
    private bool _everAttached;
    private Exception? _contextError;

    // The newest context applied, and whether the context stream has faulted (it never recovers).
    private long _contextSequence;
    private bool _contextFaulted;
    private Exception? _attachError;
    private Exception? _localError;
    private bool _reconnectTerminated;
    private List<(Attachment Attachment, TaskCompletionSource<Exception?> Done)>? _endedWaits;

    public LiveTable(LiveTableRegistration<TRow, TKey> registration, ILiveContext context, IServiceProvider services, TimeProvider time, LiveScope? scope = null)
    {
        _scope = scope ?? new LiveScope();
        _registration = registration;
        _options = registration.Options;
        _liveContext = context;
        _services = services;
        _time = time;
        var keySelector = _options.KeySelector;
        _rows = new SourceCache<TRow, TKey>(keySelector);
        _items = new SourceCache<LiveItem<TRow>, TKey>(item => keySelector(item.Value));
    }

    private enum MutationKind
    {
        Insert,
        Update,
        Delete,
    }

    // ---- status -------------------------------------------------------------------------------------------------

    public bool IsSynced => _isSynced.Value;

    public IObservable<bool> IsSyncedChanged => Held(() => _isSynced.Changes);

    public Exception? Error => _error.Value;

    public IObservable<Exception?> ErrorChanged => Held(() => _error.Changes);

    public int PendingCount => _pendingCount.Value;

    /// <inheritdoc />
    public string? SourceKey
    {
        get
        {
            using (_scope.Enter())
            {
                return _resolved?.Key;
            }
        }
    }

    public IObservable<int> PendingCountChanged => Held(() => _pendingCount.Changes);

    public IObservable<IReadOnlySet<TKey>> PendingKeys => Held(() => _pendingKeys.Changes);

    /// <summary>The scope's gate (tests).</summary>
    internal LiveScope Scope => _scope;

    /// <summary>The source currently attached (tests).</summary>
    internal LiveSourceRef? AttachedSource
    {
        get
        {
            using (_scope.Enter())
            {
                return _attachment?.Source;
            }
        }
    }

    /// <summary>The current attachment, compared by identity (tests).</summary>
    internal object? CurrentAttachment
    {
        get
        {
            using (_scope.Enter())
            {
                return _attachment;
            }
        }
    }

    /// <summary>
    /// Status follows the attached source; not synced while switching or without a current source. Errors, in order:
    /// context resolution, attaching, the source's own, then this table's local failures.
    /// </summary>
    /// <summary>Publishes status where a throwing status subscriber must not abort the caller's state change.</summary>
    private void PublishStatusContained()
    {
        try
        {
            PublishStatus();
        }
        catch (Exception ex)
        {
            _localError = ex;
        }
    }

    /// <summary>No create is in flight any more: release fence waits that joined it.</summary>
    private void ClearCreating()
    {
        _creating = null;
        var done = _createDone;
        _createDone = null;
        done?.TrySetResult();
    }

    private void PublishStatus()
    {
        if (_life == TableLife.TornDown)
        {
            return;
        }

        var attachment = IsCurrent(_attachment) ? _attachment : null;
        _isSynced.Set(_creating is null && attachment is not null && attachment.IsSynced);
        _error.Set(_contextError ?? _attachError ?? attachment?.Error ?? _localError);
    }

    /// <summary>Whether <paramref name="attachment"/> reads the source the current context resolves to.</summary>
    private bool IsCurrent(Attachment? attachment) => attachment is not null && _resolved is not null && _resolved.Equals(attachment.Source);

    private void SetLocalError(Exception error)
    {
        _localError = error;
        PublishStatus();
    }

    /// <summary>A subscriber of this table threw: record it on this table only (never rethrow into shared delivery).</summary>
    private void ReportLocalError(Exception error)
    {
        if (t_reportingLocalError)
        {
            return;
        }

        try
        {
            using (_scope.Enter())
            {
                // Set inside: entering may first run queued deliveries, and a subscriber fault they raise must be
                // reported, not mistaken for a fault of this report.
                t_reportingLocalError = true;
                SetLocalError(error);
            }
        }
        catch (Exception)
        {
            // An error subscriber threw as well; nothing more to report to.
        }
        finally
        {
            t_reportingLocalError = false;
        }
    }

    // ---- reads --------------------------------------------------------------------------------------------------

    public IObservable<IChangeSet<TRow, TKey>> Connect() => Held(() => _rows.Connect().DistinctRecords(_options.Comparer));

    public IObservable<IChangeSet<LiveItem<TRow>, TKey>> ConnectWithMetadata() => Held(() => _items.Connect());

    public Optional<TRow> Lookup(TKey key)
    {
        using (_scope.Enter())
        {
            if (_life != TableLife.Live)
            {
                return Optional<TRow>.None;
            }

            if (_attachment is not null)
            {
                return IsCurrent(_attachment) ? _rows.Lookup(key) : Optional<TRow>.None;
            }
        }

        using var hold = Hold();
        using (_scope.Enter())
        {
            return _life == TableLife.Live && IsCurrent(_attachment) ? _rows.Lookup(key) : Optional<TRow>.None;
        }
    }

    // ---- mutations ----------------------------------------------------------------------------------------------

    public LiveTransaction Insert(TRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return Mutate(MutationKind.Insert, _options.KeySelector(row), row, null);
    }

    public LiveTransaction Update(TKey key, Func<TRow, TRow> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return Mutate(MutationKind.Update, key, default, change);
    }

    public LiveTransaction Delete(TKey key) => Mutate(MutationKind.Delete, key, default, null);

    Func<TRow, TKey> ILiveTableBatchTarget<TRow, TKey>.KeySelector => _options.KeySelector;

    public long ParticipantOrderId => _participantOrderId;

    // A table with no handlers can't persist anything (LiveMissingHandlerException), so it supports neither.
    public bool SupportsAtomicCrossTableDefaultPersist => _options.IsBuiltInLocalPersistence;

    public bool SupportsMultiMutationDefaultPersist => _options.OnBatch is not null;

    public IReadOnlyList<TRow> ReadSnapshot()
    {
        using (_scope.Enter())
        {
            if (_life != TableLife.Live)
            {
                return [];
            }

            if (_attachment is not null)
            {
                return IsCurrent(_attachment) ? [.. _rows.Items] : [];
            }
        }

        using var hold = Hold();
        using (_scope.Enter())
        {
            return _life == TableLife.Live && IsCurrent(_attachment) ? [.. _rows.Items] : [];
        }
    }

    public LiveTransaction ExecuteBatch(
        IReadOnlyList<StagedOp<TRow, TKey>> operations,
        Func<BatchMutationContext<TRow, TKey>, Task>? persist)
    {
        var transaction = new LiveTransaction(LiveSequence.Next(), _time.GetUtcNow());
        if (operations.Count == 0 && persist is null)
        {
            transaction.TryComplete();
            return transaction;
        }

        if (persist is null && FindUnpersistable(operations) is { } missing)
        {
            throw MissingHandler(missing, viaBatch: true);
        }

        if (persist is null
            && operations.Count > 1
            && _options.OnBatch is null
            && (_options.OnInsert is not null || _options.OnUpdate is not null || _options.OnDelete is not null))
        {
            throw new InvalidOperationException(
                $"Batching multiple mutations on {typeof(TRow).Name} requires an OnBatch handler on the table or a persist callback on Batch(...), because individual OnInsert/OnUpdate/OnDelete handlers cannot roll back earlier writes.");
        }

        transaction.SetState(LiveTransactionState.Persisting);
        var batchCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        transaction.ConfigureCoordinator(batchCts, null);
        BatchMutationContext<TRow, TKey> context;
        var hold = Hold();
        var keepHoldForEmptyBatch = operations.Count == 0;
        try
        {
            using (_scope.Enter())
            {
                context = StageCoreUnderGate(transaction, operations, batchCts.Token, out _);
                if (persist is null && operations.Count > 0 && transaction.State != LiveTransactionState.Failed)
                {
                    _stagedBatchContexts[transaction] = context;
                }
            }
        }
        catch
        {
            DrainMultiTableAborts();
            hold.Dispose();
            batchCts.Dispose();
            throw;
        }

        DrainMultiTableAborts();
        if (transaction.State == LiveTransactionState.Failed || batchCts.IsCancellationRequested)
        {
            using (_scope.Enter())
            {
                _stagedBatchContexts.Remove(transaction);
            }

            FailTransaction(transaction, transaction.AbortError ?? new LiveContextChangedException(), finishTransaction: true);
            hold.Dispose();
            batchCts.Dispose();
            return transaction;
        }
        if (!keepHoldForEmptyBatch)
        {
            hold.Dispose();
            RunBatch(transaction, persist, context, extraHold: null, batchCts);
        }
        else
        {
            RunBatch(transaction, persist, context, extraHold: hold, batchCts);
        }

        return transaction;
    }

    public IReadOnlyList<TableMutation<TRow, TKey>> StageParticipant(
        LiveTransaction transaction,
        IReadOnlyList<StagedOp<TRow, TKey>> operations,
        CancellationToken cancellationToken,
        out ClaimsPrincipal? principal)
    {
        if (operations.Count == 0)
        {
            using (_scope.Enter())
            {
                principal = _context?.User;
            }

            return [];
        }

        using (Hold())
        {
            try
            {
                using (_scope.Enter())
                {
                    var context = StageCoreUnderGate(transaction, operations, cancellationToken, out principal);
                    _stagedBatchContexts[transaction] = context;
                    return context.Mutations;
                }
            }
            finally
            {
                DrainMultiTableAborts();
            }
        }
    }

    public void CompleteParticipant(LiveTransaction transaction) =>
        CompleteTransaction(transaction, finishTransaction: false);

    public void RollBackParticipant(LiveTransaction transaction, Exception error) =>
        FailTransaction(transaction, error, finishTransaction: false);

    public Task PersistParticipantDefaultAsync(LiveTransaction transaction, CancellationToken cancellationToken)
    {
        BatchMutationContext<TRow, TKey>? context;
        using (_scope.Enter())
        {
            _stagedBatchContexts.TryGetValue(transaction, out context);
        }

        return context is null ? Task.CompletedTask : RunDefaultBatchPersistenceAsync(context, cancellationToken);
    }

    public Task<ILocalPreparedBatch?> PrepareLocalParticipantAsync(LiveTransaction transaction, CancellationToken cancellationToken)
    {
        BatchMutationContext<TRow, TKey>? context;
        using (_scope.Enter())
        {
            _stagedBatchContexts.TryGetValue(transaction, out context);
        }

        if (context is null || context.Mutations.Count == 0 || !_options.IsBuiltInLocalPersistence)
        {
            return Task.FromResult<ILocalPreparedBatch?>(null);
        }

        var localSource = (LocalLiveSource<TRow, TKey>)_registration.Factory;
        return WrapPreparedAsync(localSource, context.Mutations, () => BeginLocalHandoff(transaction), cancellationToken);

        static async Task<ILocalPreparedBatch?> WrapPreparedAsync(
            LocalLiveSource<TRow, TKey> src,
            IReadOnlyList<TableMutation<TRow, TKey>> mutations,
            Action beforePublish,
            CancellationToken ct) =>
            await src.PrepareBatchAsync(mutations, beforePublish, ct).ConfigureAwait(false);
    }

    public Task WaitForFenceAsync<TTxToken>(LiveTransaction transaction, TTxToken token, CancellationToken cancellationToken) =>
        WaitForTokenAsync(transaction, token, cancellationToken);

    /// <summary>A fence wait with no transaction (a connector's explicit refresh).</summary>
    internal Task WaitForTokenAsync<TTxToken>(TTxToken token, CancellationToken cancellationToken) =>
        WaitForTokenAsync(transaction: null, token, cancellationToken);

    /// <summary>
    /// Waits for <paramref name="token"/> on the current source. A source that has already terminated is attached again,
    /// once: if that fresh source also fails, the wait fails and is not retried (spec §5).
    /// </summary>
    private async Task WaitForTokenAsync<TTxToken>(LiveTransaction? transaction, TTxToken token, CancellationToken cancellationToken)
    {
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
            if (IsCurrent(_attachment) && _attachment!.IsTerminated && !_attachment.Source.Equals(_creating))
            {
                // One reconnect for this wait. The fresh source is created by the hold below. If a reconnect of this
                // source is already being created (another wait's), this wait joins that one instead.
                _reconnectTerminated = true;
            }
        }

        using var hold = Hold();
        Attachment? attachment;
        object? fence;
        TimeSpan timeout;
        while (true)
        {
            Task? creating = null;
            using (_scope.Enter())
            {
                ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
                attachment = IsCurrent(_attachment) ? _attachment : null;
                if (attachment is { IsTerminated: true } && attachment.Source.Equals(_creating) && _createDone is { } done)
                {
                    // Another wait's reconnect is still being created: wait for that one source.
                    creating = done.Task;
                }
                else
                {
                    if (attachment is { IsTerminated: true })
                    {
                        // The one reconnect already happened (or the source died as it attached). Do not try again.
                        throw _attachError ?? attachment.Error ?? new InvalidOperationException(
                            $"The LiveSet table for {typeof(TRow).Name} source ended before the fence token was delivered.");
                    }

                    fence = attachment?.Created.Fence;
                    timeout = _options.FenceTimeout;
                    break;
                }
            }

            await creating.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (fence is not ITxFence<TTxToken> typed)
        {
            throw new InvalidOperationException($"This table's source has no ITxFence<{typeof(TTxToken).Name}>.");
        }

        if (transaction is not null && fence is ITxFenceDeliveryProbe<TTxToken> probe)
        {
            AddFenceProbe(transaction, () => probe.IsDeliveringOrSeen(token));
        }

        var wait = typed.WaitForTxAsync(token, timeout, cancellationToken);
        var ended = attachment is null ? Task.FromResult<Exception?>(null) : ArmTermination(attachment);
        var finished = await Task.WhenAny(wait, ended).ConfigureAwait(false);
        if (wait.IsCompleted || ReferenceEquals(finished, wait))
        {
            if (attachment is not null)
            {
                DisarmTermination(attachment, ended);
            }

            await wait.ConfigureAwait(false);
            return;
        }

        Observe(wait);
        var error = await ended.ConfigureAwait(false);
        throw error ?? new InvalidOperationException(
            $"The LiveSet table for {typeof(TRow).Name} source ended before the fence token was delivered.");
    }

    private Task<Exception?> ArmTermination(Attachment attachment)
    {
        var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (_scope.Enter())
        {
            if (attachment.IsTerminated || attachment.IsDisposed)
            {
                done.TrySetResult(attachment.Error);
                return done.Task;
            }

            (_endedWaits ??= []).Add((attachment, done));
        }

        return done.Task;
    }

    private void DisarmTermination(Attachment attachment, Task<Exception?> ended)
    {
        using (_scope.Enter())
        {
            if (_endedWaits is null)
            {
                return;
            }

            for (var i = _endedWaits.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_endedWaits[i].Attachment, attachment) && ReferenceEquals(_endedWaits[i].Done.Task, ended))
                {
                    _endedWaits.RemoveAt(i);
                }
            }
        }
    }

    private static void Observe(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private BatchMutationContext<TRow, TKey> StageCoreUnderGate(
        LiveTransaction transaction,
        IReadOnlyList<StagedOp<TRow, TKey>> operations,
        CancellationToken cancellationToken,
        out ClaimsPrincipal? principal)
    {
        ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
        var attachment = _attachment;
        if (attachment is not null && !IsCurrent(attachment))
        {
            throw new InvalidOperationException($"The LiveSet table for {typeof(TRow).Name} is switching to another context's source; retry.");
        }

        if (attachment is null)
        {
            if (operations.Count > 0 && operations[0].Kind != LiveMutationKind.Insert)
            {
                throw new KeyNotFoundException($"No visible {typeof(TRow).Name} with key '{operations[0].Key}'.");
            }

            throw new InvalidOperationException(
                $"The LiveSet table for {typeof(TRow).Name} has no source (the context is not known yet, or attaching failed: see Error).",
                _contextError ?? _attachError);
        }

        var mutations = new List<TableMutation<TRow, TKey>>(operations.Count);
        var touchedKeys = new HashSet<TKey>(_keyComparer);
        var poisonedKeys = new HashSet<TKey>(_keyComparer);
        var syncedBaseByKey = new Dictionary<TKey, Optional<TRow>>(_keyComparer);
        var insertEpochBaseByKey = new Dictionary<TKey, Optional<TRow>>(_keyComparer);
        var supersedesInsertByKey = new Dictionary<TKey, bool>(_keyComparer);
        try
        {
            foreach (var op in operations)
            {
                var rawBefore = ComputeSafe(op.Key, out _, poisonedKeys);
                var visibleBefore = rawBefore.HasValue && IsVisible(rawBefore.Value)
                    ? Optional.Some(rawBefore.Value)
                    : Optional<TRow>.None;
                if (!syncedBaseByKey.ContainsKey(op.Key))
                {
                    if (HasSyncedUpdateBaseUnderGate(attachment, op.Key, out var initBase))
                    {
                        syncedBaseByKey[op.Key] = Optional.Some(initBase);
                        insertEpochBaseByKey[op.Key] = Optional<TRow>.None;
                    }
                    else
                    {
                        syncedBaseByKey[op.Key] = Optional<TRow>.None;
                        insertEpochBaseByKey[op.Key] = TryGetInsertEpochBaseUnderGate(op.Key, out var initEpochBase)
                            ? Optional.Some(initEpochBase)
                            : Optional<TRow>.None;
                    }
                }

                if (!supersedesInsertByKey.ContainsKey(op.Key))
                {
                    supersedesInsertByKey[op.Key] = HasUncompletedInsertUnderGate(op.Key);
                }

                MutationKind internalKind;
                Optional<TRow> expectedPostImage = Optional<TRow>.None;
                (PropertyInfo Property, object? ExpectedValue)[]? expectedDiffs = null;
                (PropertyInfo Property, object? ExpectedValue)[]? epochDiffs = null;
                OwnPropDiff[]? epochOwnPropDiffs = null;
                var supersedesInsert = false;
                switch (op.Kind)
                {
                    case LiveMutationKind.Insert:
                        if (!IsVisible(op.Row!))
                        {
                            throw new KeyNotFoundException($"The {typeof(TRow).Name} with key '{op.Key}' would not be visible to the current context.");
                        }

                        syncedBaseByKey[op.Key] = Optional<TRow>.None;
                        insertEpochBaseByKey[op.Key] = Optional.Some(op.Row!);
                        supersedesInsertByKey[op.Key] = true;
                        internalKind = MutationKind.Insert;
                        break;

                    case LiveMutationKind.Update:
                        if (!visibleBefore.HasValue)
                        {
                            throw new KeyNotFoundException($"No visible {typeof(TRow).Name} with key '{op.Key}'.");
                        }

                        var probe = op.Change!(visibleBefore.Value);
                        if (!_keyComparer.Equals(_options.KeySelector(probe), op.Key))
                        {
                            throw new ArgumentException("An update must not change the row's key.", nameof(operations));
                        }

                        expectedPostImage = Optional.Some(probe);
                        if (syncedBaseByKey[op.Key].HasValue)
                        {
                            expectedDiffs = ComputePropertyDiffs(syncedBaseByKey[op.Key].Value, visibleBefore.Value, probe);
                        }
                        else if (insertEpochBaseByKey[op.Key].HasValue)
                        {
                            var initSyncOpt = attachment.Rows.TryGetValue(op.Key, out var curSync) ? Optional.Some(curSync) : Optional<TRow>.None;
                            epochDiffs = ComputePropertyDiffs(insertEpochBaseByKey[op.Key].Value, visibleBefore.Value, probe);
                            epochOwnPropDiffs = ComputeOwnEpochPropDiffs(insertEpochBaseByKey[op.Key].Value, initSyncOpt, visibleBefore.Value, probe);
                        }

                        internalKind = MutationKind.Update;
                        break;

                    default:
                        if (!visibleBefore.HasValue)
                        {
                            throw new KeyNotFoundException($"No visible {typeof(TRow).Name} with key '{op.Key}'.");
                        }

                        syncedBaseByKey[op.Key] = Optional<TRow>.None;
                        insertEpochBaseByKey[op.Key] = Optional<TRow>.None;
                        supersedesInsert = supersedesInsertByKey[op.Key];
                        internalKind = MutationKind.Delete;
                        break;
                }

                var entry = new TxEntry(transaction, op.Key, internalKind, op.Row, op.Change)
                {
                    OptimisticBefore = visibleBefore,
                    ExpectedPostImage = expectedPostImage,
                    ExpectedDiffs = expectedDiffs,
                    EpochDiffs = epochDiffs,
                    EpochOwnPropDiffs = epochOwnPropDiffs,
                    SupersedesPendingInsert = supersedesInsert,
                };
                if (internalKind == MutationKind.Update && attachment.Rows.TryGetValue(op.Key, out var initOpSynced))
                {
                    entry.ExpectedMatchesInitialSynced = MatchesExpected(entry, initOpSynced);
                    entry.EpochMatchesInitialSynced = MatchesPropertyDiffs(initOpSynced, entry.EpochDiffs);
                }

                AddTransaction(entry);
                touchedKeys.Add(op.Key);

                var rawAfter = ComputeSafe(op.Key, out _, poisonedKeys);
                var modified = op.Kind == LiveMutationKind.Insert
                    ? op.Row
                    : (rawAfter.HasValue && IsVisible(rawAfter.Value) ? rawAfter.Value : default);
                mutations.Add(new TableMutation<TRow, TKey>(
                    op.Kind,
                    op.Key,
                    visibleBefore.HasValue ? visibleBefore.Value : default,
                    modified,
                    op.Change));
            }
        }
        catch
        {
            RemoveAllForTransaction(transaction, out _);
            if (poisonedKeys.Count > 0)
            {
                Recompute(poisonedKeys);
                PublishPending();
            }

            throw;
        }

        if (_byTransaction.TryGetValue(transaction, out var stagedEntries))
        {
            var finalByKey = new Dictionary<TKey, Optional<TRow>>(_keyComparer);
            var lastByKey = new Dictionary<TKey, TxEntry>(_keyComparer);
            foreach (var staged in stagedEntries)
            {
                lastByKey[staged.Key] = staged;
                finalByKey[staged.Key] = staged.Kind switch
                {
                    MutationKind.Insert => Optional.Some(staged.Row!),
                    MutationKind.Update => staged.ExpectedPostImage,
                    _ => Optional<TRow>.None,
                };
            }

            foreach (var last in lastByKey.Values)
            {
                last.IsLastOpForTransactionOnKey = true;
            }

            foreach (var staged in stagedEntries)
            {
                if (staged.Kind == MutationKind.Update && finalByKey.TryGetValue(staged.Key, out var finalPost))
                {
                    staged.TransactionFinalPostImage = finalPost;
                    if (finalPost.HasValue && staged.OptimisticBefore.HasValue)
                    {
                        if (syncedBaseByKey.TryGetValue(staged.Key, out var syncedBase) && syncedBase.HasValue)
                        {
                            staged.FinalDiffs = ComputeFinalPropertyDiffs(syncedBase.Value, stagedEntries, staged.Key, finalPost.Value, useEpochDiffs: false);
                        }
                        else if (insertEpochBaseByKey.TryGetValue(staged.Key, out var epochBase) && epochBase.HasValue)
                        {
                            staged.EpochFinalDiffs = ComputeFinalPropertyDiffs(epochBase.Value, stagedEntries, staged.Key, finalPost.Value, useEpochDiffs: true);
                        }
                    }

                    if (attachment.Rows.TryGetValue(staged.Key, out var initSynced))
                    {
                        staged.ExpectedMatchesInitialSynced = MatchesExpected(staged, initSynced);
                        staged.FinalMatchesInitialSynced = MatchesFinal(staged, initSynced);
                        staged.EpochMatchesInitialSynced = MatchesPropertyDiffs(initSynced, staged.EpochDiffs);
                        staged.EpochFinalMatchesInitialSynced = MatchesPropertyDiffs(initSynced, staged.EpochFinalDiffs);
                    }
                }
            }
        }

        var stagedPrincipal = _context?.User;
        touchedKeys.UnionWith(poisonedKeys);
        if (touchedKeys.Count > 0)
        {
            Recompute(touchedKeys);
            PublishPending();
        }

        principal = stagedPrincipal;
        return new BatchMutationContext<TRow, TKey>(
            transaction,
            mutations,
            _services,
            stagedPrincipal ?? Anonymous,
            attachment.Created.Fence,
            _options.FenceTimeout,
            cancellationToken)
        {
            BeforeLocalPublish = () => BeginLocalHandoff(transaction),
            RegisterFenceProbe = p => AddFenceProbe(transaction, p),
            Participant = this,
        };
    }

    private void RunBatch(
        LiveTransaction transaction,
        Func<BatchMutationContext<TRow, TKey>, Task>? persist,
        BatchMutationContext<TRow, TKey> context,
        IDisposable? extraHold,
        CancellationTokenSource batchCts)
    {
        Task task;
        try
        {
            task = (persist is not null
                ? persist(context)
                : RunDefaultBatchPersistenceAsync(context, context.CancellationToken)) ?? Task.CompletedTask;
        }
        catch (Exception ex)
        {
            FailTransaction(transaction, ex, finishTransaction: true);
            extraHold?.Dispose();
            batchCts.Dispose();
            return;
        }

        if (task.IsCompletedSuccessfully)
        {
            CompleteTransaction(transaction, finishTransaction: true);
            extraHold?.Dispose();
            batchCts.Dispose();
        }
        else
        {
            _ = AwaitBatchAsync(transaction, task, extraHold, batchCts);
        }
    }

    private async Task AwaitBatchAsync(LiveTransaction transaction, Task task, IDisposable? extraHold, CancellationTokenSource batchCts)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FailTransaction(transaction, ex, finishTransaction: true);
            extraHold?.Dispose();
            batchCts.Dispose();
            return;
        }

        CompleteTransaction(transaction, finishTransaction: true);
        extraHold?.Dispose();
        batchCts.Dispose();
    }

    private Task RunDefaultBatchPersistenceAsync(BatchMutationContext<TRow, TKey> context, CancellationToken cancellationToken)
    {
        if (context.Mutations.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (_options.OnBatch is { } onBatch)
        {
            return onBatch(context) ?? Task.CompletedTask;
        }

        var hasAnyItemHandler = false;
        foreach (var m in context.Mutations)
        {
            var handler = m.Kind switch
            {
                LiveMutationKind.Insert => _options.OnInsert,
                LiveMutationKind.Update => _options.OnUpdate,
                _ => _options.OnDelete,
            };
            if (handler is not null)
            {
                hasAnyItemHandler = true;
                break;
            }
        }

        return !hasAnyItemHandler ? Task.CompletedTask : RunSequentialItemHandlersAsync(context, cancellationToken);
    }

    private async Task RunSequentialItemHandlersAsync(BatchMutationContext<TRow, TKey> batch, CancellationToken cancellationToken)
    {
        object? fence;
        using (_scope.Enter())
        {
            fence = IsCurrent(_attachment) ? _attachment!.Created.Fence : null;
        }

        foreach (var mutation in batch.Mutations)
        {
            var handler = mutation.Kind switch
            {
                LiveMutationKind.Insert => _options.OnInsert,
                LiveMutationKind.Update => _options.OnUpdate,
                _ => _options.OnDelete,
            };
            if (handler is null)
            {
                continue;
            }

            var itemCtx = new MutationContext<TRow, TKey>(
                batch.Transaction,
                mutation.Key,
                mutation.Original,
                mutation.Modified,
                batch.Services,
                batch.User,
                fence,
                _options.FenceTimeout,
                cancellationToken)
            {
                Change = mutation.Change,
                BeforeLocalPublish = () => BeginLocalHandoff(batch.Transaction),
                RegisterFenceProbe = p => AddFenceProbe(batch.Transaction, p),
                Participant = this,
            };
            var task = handler(itemCtx);
            if (task is not null)
            {
                await task.ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The first staged mutation kind nothing would persist without a <c>persist</c> callback: no <c>OnBatch</c>, not a
    /// built-in local table, and no item handler for that kind. <see langword="null"/> when every mutation is covered.
    /// </summary>
    public LiveMutationKind? FindUnpersistable(IReadOnlyList<StagedOp<TRow, TKey>> operations)
    {
        if (_options.OnBatch is not null || _options.IsBuiltInLocalPersistence)
        {
            return null;
        }

        foreach (var op in operations)
        {
            if (HandlerFor(op.Kind) is null)
            {
                return op.Kind;
            }
        }

        return null;
    }

    private Func<MutationContext<TRow, TKey>, Task>? HandlerFor(LiveMutationKind kind) => kind switch
    {
        LiveMutationKind.Insert => _options.OnInsert,
        LiveMutationKind.Update => _options.OnUpdate,
        _ => _options.OnDelete,
    };

    private static LiveMissingHandlerException MissingHandler(LiveMutationKind kind, bool viaBatch)
    {
        var table = $"ILiveTable<{typeof(TRow).Name}, {typeof(TKey).Name}>";
        return new LiveMissingHandlerException(kind, viaBatch
            ? $"A batched {kind.ToString().ToLowerInvariant()} on {table} has nothing to persist it: the table has no OnBatch or On{kind} handler and no " +
              "persist callback was passed. Pass persist to Batch(...) / Execute(...), or configure the table's handlers."
            : $"{table}.{kind} was called directly but the table has no On{kind} handler, so the change can't be persisted. " +
              $"Configure On{kind} (or a source that provides it, such as .Local(...)), or use Batch(...) / " +
              "ILiveTransactions.Execute(...) with a persist callback.");
    }

    /// <summary>"An insert", "An update" or "A delete", for messages.</summary>
    internal static string Describe(LiveMutationKind kind) => kind switch
    {
        LiveMutationKind.Insert => "An insert",
        LiveMutationKind.Update => "An update",
        _ => "A delete",
    };

    private LiveTransaction Mutate(MutationKind kind, TKey key, TRow? row, Func<TRow, TRow>? change)
    {
        var publicKind = kind switch
        {
            MutationKind.Insert => LiveMutationKind.Insert,
            MutationKind.Update => LiveMutationKind.Update,
            _ => LiveMutationKind.Delete,
        };
        if (HandlerFor(publicKind) is null)
        {
            // As in TanStack DB: checked before any optimistic change, so nothing shows and then silently reverts.
            using (_scope.Enter())
            {
                ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
            }

            throw MissingHandler(publicKind, viaBatch: false);
        }

        using var hold = Hold();
        TxEntry entry;
        MutationContext<TRow, TKey> context;
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
            var attachment = _attachment;
            if (attachment is not null && !IsCurrent(attachment))
            {
                // The user changed and the switch hasn't finished (another thread): never apply a mutation against the
                // previous context's rows as the new one (spec §4.4).
                throw new InvalidOperationException($"The LiveSet table for {typeof(TRow).Name} is switching to another context's source; retry.");
            }

            if (attachment is null)
            {
                throw kind == MutationKind.Insert
                    ? new InvalidOperationException(
                        $"The LiveSet table for {typeof(TRow).Name} has no source (the context is not known yet, or attaching failed: see Error).",
                        _contextError ?? _attachError)
                    : new KeyNotFoundException($"No visible {typeof(TRow).Name} with key '{key}'.");
            }

            var original = _items.Lookup(key);
            Optional<TRow> expectedPostImage = Optional<TRow>.None;
            switch (kind)
            {
                case MutationKind.Insert:
                    if (!IsVisible(row!))
                    {
                        throw new KeyNotFoundException($"The {typeof(TRow).Name} with key '{key}' would not be visible to the current context.");
                    }

                    break;
                case MutationKind.Update:
                    if (!original.HasValue)
                    {
                        throw new KeyNotFoundException($"No visible {typeof(TRow).Name} with key '{key}'.");
                    }

                    // Validate the lambda once up front; it must keep the key.
                    var probe = change!(original.Value.Value);
                    if (!_keyComparer.Equals(_options.KeySelector(probe), key))
                    {
                        throw new ArgumentException("An update must not change the row's key.", nameof(change));
                    }

                    expectedPostImage = Optional.Some(probe);
                    break;
                default:
                    if (!original.HasValue)
                    {
                        throw new KeyNotFoundException($"No visible {typeof(TRow).Name} with key '{key}'.");
                    }

                    break;
            }

            var transaction = new LiveTransaction(LiveSequence.Next(), _time.GetUtcNow());
            transaction.SetState(LiveTransactionState.Persisting);
            TRow syncedBase = default!;
            var hasSyncedBase = kind == MutationKind.Update &&
                                original.HasValue &&
                                expectedPostImage.HasValue &&
                                HasSyncedUpdateBaseUnderGate(attachment, key, out syncedBase);
            var expectedDiffs = hasSyncedBase
                ? ComputePropertyDiffs(syncedBase!, original.Value.Value, expectedPostImage.Value)
                : null;
            TRow insertEpochBase = default!;
            var hasInsertEpochBase = !hasSyncedBase &&
                                     kind == MutationKind.Update &&
                                     original.HasValue &&
                                     expectedPostImage.HasValue &&
                                     TryGetInsertEpochBaseUnderGate(key, out insertEpochBase);
            var epochDiffs = hasInsertEpochBase
                ? ComputePropertyDiffs(insertEpochBase, original.Value.Value, expectedPostImage.Value)
                : null;
            var initSyncedOpt = attachment.Rows.TryGetValue(key, out var initSyncedForEpoch)
                ? Optional.Some(initSyncedForEpoch)
                : Optional<TRow>.None;
            var epochOwnPropDiffs = hasInsertEpochBase
                ? ComputeOwnEpochPropDiffs(insertEpochBase, initSyncedOpt, original.Value.Value, expectedPostImage.Value)
                : null;
            var supersedesInsert = kind == MutationKind.Delete && HasUncompletedInsertUnderGate(key);
            entry = new TxEntry(transaction, key, kind, row, change)
            {
                OptimisticBefore = original.HasValue ? Optional.Some(original.Value.Value) : Optional<TRow>.None,
                ExpectedPostImage = expectedPostImage,
                TransactionFinalPostImage = expectedPostImage,
                ExpectedDiffs = expectedDiffs,
                FinalDiffs = expectedDiffs,
                EpochDiffs = epochDiffs,
                EpochFinalDiffs = epochDiffs,
                EpochOwnPropDiffs = epochOwnPropDiffs,
                SupersedesPendingInsert = supersedesInsert,
                IsLastOpForTransactionOnKey = true,
            };
            if (kind == MutationKind.Update && attachment.Rows.TryGetValue(key, out var initSynced))
            {
                var matchesInit = MatchesExpected(entry, initSynced);
                entry.ExpectedMatchesInitialSynced = matchesInit;
                entry.FinalMatchesInitialSynced = matchesInit;
                var matchesEpochInit = MatchesPropertyDiffs(initSynced, epochDiffs);
                entry.EpochMatchesInitialSynced = matchesEpochInit;
                entry.EpochFinalMatchesInitialSynced = matchesEpochInit;
            }
            AddTransaction(entry);
            Recompute([key]);
            PublishPending();

            var modified = ComputeSafe(key, out _);
            context = new MutationContext<TRow, TKey>(
                transaction, key,
                original.HasValue ? original.Value.Value : default,
                modified.HasValue ? modified.Value : default,
                _services, _context?.User ?? Anonymous, attachment.Created.Fence, _options.FenceTimeout, _cts.Token)
            {
                Change = change,
                BeforeLocalPublish = () => BeginLocalHandoff(transaction),
                RegisterFenceProbe = p => AddFenceProbe(transaction, p),
                Participant = this,
            };
        }

        DrainMultiTableAborts();
        var handler = kind switch
        {
            MutationKind.Insert => _options.OnInsert,
            MutationKind.Update => _options.OnUpdate,
            _ => _options.OnDelete,
        };
        Run(entry, handler, context);
        return entry.Transaction;
    }

    private void Run(TxEntry entry, Func<MutationContext<TRow, TKey>, Task>? handler, MutationContext<TRow, TKey> context)
    {
        if (handler is null)
        {
            Complete(entry);
            return;
        }

        Task task;
        try
        {
            task = handler(context) ?? Task.CompletedTask;
        }
        catch (Exception ex)
        {
            Fail(entry, ex);
            return;
        }

        if (task.IsCompletedSuccessfully)
        {
            Complete(entry);
        }
        else
        {
            _ = AwaitAsync(entry, task);
        }
    }

    private async Task AwaitAsync(TxEntry entry, Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Fail(entry, ex);
            return;
        }

        Complete(entry);
    }

    /// <summary>Handoff (spec §6.4): remove the transaction and recompute its key in one edit.</summary>
    private void Complete(TxEntry entry) => CompleteTransaction(entry.Transaction, finishTransaction: true);

    private void CompleteTransaction(LiveTransaction transaction, bool finishTransaction)
    {
        using (_scope.Enter())
        {
            _stagedBatchContexts.Remove(transaction);
            if (CompleteEntriesForTransaction(transaction, out var keys))
            {
                Recompute(keys);
                PublishPending();
                if (finishTransaction)
                {
                    transaction.TryComplete();
                }
            }
            else if (finishTransaction && !IsQueuedFailure(transaction))
            {
                // Not tracked any more (the table was disposed): nothing shows it, so it can complete now. One already
                // dropped by a context switch or a rollback stays failed.
                transaction.TryComplete();
            }
        }

        DrainMultiTableAborts();
        UpdateAttachment();
    }

    /// <summary>Rollback (spec §6.3).</summary>
    private void Fail(TxEntry entry, Exception error) => FailTransaction(entry.Transaction, error, finishTransaction: true);

    private void FailTransaction(LiveTransaction transaction, Exception error, bool finishTransaction)
    {
        using (_scope.Enter())
        {
            _stagedBatchContexts.Remove(transaction);
            if (RollBackTransaction(transaction, error, finishTransaction, out var keys))
            {
                Recompute(keys);
            }
            else if (finishTransaction && !IsQueuedFailure(transaction))
            {
                // No longer tracked (the table was disposed, or already failed): nothing is shown for it, but IsPersisted
                // must still resolve. One queued by a rollback or a context switch keeps that error.
                transaction.TryFail(error);
            }
        }

        DrainMultiTableAborts();
        UpdateAttachment();
    }

    /// <summary>
    /// Removes a failed transaction and every other <c>Pending</c> one on its keys (one level) and publishes the pending
    /// state. The task is failed only after the caches show the rollback (<see cref="FlushFailures"/>), so a continuation
    /// never observes the dropped overlay. Returns whether the transaction was still active.
    /// </summary>
    private bool RollBackTransaction(LiveTransaction transaction, Exception error, bool queueFailure, out List<TKey> affectedKeys)
    {
        if (!RemoveAllForTransaction(transaction, out affectedKeys))
        {
            return false;
        }

        var initialKeys = affectedKeys.ToList();
        foreach (var key in initialKeys)
        {
            if (_transactions.TryGetValue(key, out var list))
            {
                var pending = list
                    .Where(e => !e.IsCompletedOverlay)
                    .Select(e => e.Transaction)
                    .Where(t => t.State == LiveTransactionState.Pending)
                    .Distinct()
                    .ToList();
                foreach (var other in pending)
                {
                    if (RemoveAllForTransaction(other, out var otherKeys))
                    {
                        _stagedBatchContexts.Remove(other);
                        affectedKeys.AddRange(otherKeys);
                        (_failed ??= []).Add((other, error));
                    }
                }
            }
        }

        PublishPending();
        if (queueFailure)
        {
            (_failed ??= []).Add((transaction, error));
        }

        if (affectedKeys.Count > 1 && _recomputeDepth > 0)
        {
            _recomputeDirty = true;
        }

        return true;
    }

    private void BeginLocalHandoff(LiveTransaction transaction)
    {
        using (_scope.Enter())
        {
            if (_byTransaction.TryGetValue(transaction, out var entries))
            {
                _retiringTransactions.Add(transaction);
                if (IsCurrent(_attachment))
                {
                    foreach (var entry in entries)
                    {
                        TryRetireSettledEpochEchoesUnderGate(_attachment, entry.Key);
                    }
                }
            }
        }
    }

    private void AddFenceProbe(LiveTransaction transaction, Func<bool> probe)
    {
        using (_scope.Enter())
        {
            if (!_byTransaction.ContainsKey(transaction))
            {
                return;
            }

            if (!_fenceProbes.TryGetValue(transaction, out var list))
            {
                list = [];
                _fenceProbes.Add(transaction, list);
            }

            list.Add(probe);
        }
    }

    private bool IsFenceSatisfiedUnderGate(LiveTransaction transaction)
    {
        if (!_fenceProbes.TryGetValue(transaction, out var list) || list.Count == 0)
        {
            return false;
        }

        foreach (var probe in list)
        {
            if (!probe())
            {
                return false;
            }
        }

        return true;
    }

    private bool CompleteEntriesForTransaction(LiveTransaction transaction, out List<TKey> keys)
    {
        _retiringTransactions.Remove(transaction);
        _fenceProbes.Remove(transaction);
        if (!_byTransaction.Remove(transaction, out var entries))
        {
            keys = [];
            return false;
        }

        var touched = new HashSet<TKey>(_keyComparer);
        keys = new List<TKey>(entries.Count);
        foreach (var entry in entries)
        {
            entry.IsCompletedOverlay = true;
            keys.Add(entry.Key);
            touched.Add(entry.Key);
        }

        foreach (var key in touched)
        {
            TryRetireSettledEpochEchoesUnderGate(_attachment, key);
            PruneCompletedOverlays(key);
        }

        _transactionCount = _byTransaction.Count;
        return true;
    }

    private bool RemoveAllForTransaction(LiveTransaction transaction, out List<TKey> keys)
    {
        _retiringTransactions.Remove(transaction);
        _fenceProbes.Remove(transaction);
        if (!_byTransaction.Remove(transaction, out var entries))
        {
            keys = [];
            return false;
        }

        var touched = new HashSet<TKey>(_keyComparer);
        keys = new List<TKey>(entries.Count);
        foreach (var entry in entries)
        {
            keys.Add(entry.Key);
            if (_transactions.TryGetValue(entry.Key, out var list) && list.Remove(entry))
            {
                touched.Add(entry.Key);
            }
        }

        foreach (var key in touched)
        {
            TryRetireSettledEpochEchoesUnderGate(_attachment, key);
            PruneCompletedOverlays(key);
        }

        _transactionCount = _byTransaction.Count;
        return true;
    }

    private void PruneCompletedOverlays(TKey key)
    {
        if (!_transactions.TryGetValue(key, out var list))
        {
            return;
        }

        var startIndex = 0;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].EchoObserved)
            {
                startIndex = i + 1;
                break;
            }
        }

        var hasPrecedingActiveReplace = false;
        var write = 0;
        for (var i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            if (entry.IsCompletedOverlay)
            {
                if ((i >= startIndex && hasPrecedingActiveReplace) || HasActiveTombstoneUnderGate(list, i))
                {
                    list[write++] = entry;
                }
            }
            else
            {
                if (i >= startIndex && entry.Kind != MutationKind.Update)
                {
                    hasPrecedingActiveReplace = true;
                }

                list[write++] = entry;
            }
        }

        if (write < list.Count)
        {
            list.RemoveRange(write, list.Count - write);
        }

        if (list.Count == 0)
        {
            _transactions.Remove(key);
        }
    }

    private bool HasUncompletedInsertUnderGate(TKey key)
    {
        if (!_transactions.TryGetValue(key, out var list))
        {
            return false;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (!list[i].IsCompletedOverlay && list[i].Kind == MutationKind.Insert)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasActiveTombstoneUnderGate(List<TxEntry> list, int index)
    {
        var entry = list[index];
        if (entry.Kind != MutationKind.Delete || !entry.SupersedesPendingInsert)
        {
            return false;
        }

        for (var k = index + 1; k < list.Count; k++)
        {
            if (list[k].Kind != MutationKind.Update)
            {
                return false;
            }
        }

        if (!entry.UpstreamRemoveObserved)
        {
            return true;
        }

        // An earlier entry still pending keeps the key hidden. Its echo is not the end of its transaction: the handler
        // can still publish the row (an insert's own landing) after the removal.
        for (var k = 0; k < index; k++)
        {
            if (!list[k].IsCompletedOverlay)
            {
                return true;
            }
        }

        return false;
    }

    // An upstream removal satisfies only the active tombstone: the last insert or delete on the key, if it is a delete.
    // An earlier delete that a later insert superseded no longer hides the key, so stamping it would lose the removal.
    // The removal stays recorded across later upserts (a row synced after it, the pending insert's own landing
    // included, is the server's current row); the tombstone keeps hiding the key only while an earlier entry is pending.
    private void RecordUpstreamRemoveUnderGate(TKey key)
    {
        if (!_transactions.TryGetValue(key, out var list))
        {
            return;
        }

        for (var i = list.Count - 1; i >= 0; i--)
        {
            var entry = list[i];
            if (entry.Kind == MutationKind.Update)
            {
                continue;
            }

            if (entry.Kind == MutationKind.Delete)
            {
                entry.UpstreamRemoveObserved = true;
            }

            return;
        }
    }

    private bool IsQueuedFailure(LiveTransaction transaction) =>
        _failed?.Exists(f => ReferenceEquals(f.Transaction, transaction)) == true;

    /// <summary>Fails the transactions <see cref="RollBackTransaction"/> removed. Call after the rollback is visible in the caches.</summary>
    private void FlushFailures()
    {
        if (_failed is not { Count: > 0 } failed)
        {
            return;
        }

        _failed = null;
        foreach (var (tx, error) in failed)
        {
            if (tx.IsMultiTable)
            {
                tx.BeginAbort(error);
                (_multiTableAborts ??= []).Add((tx, error));
            }
            else
            {
                tx.CancelPersistence();
                tx.TryFail(error);
            }
        }
    }

    private void DrainMultiTableAborts()
    {
        List<(LiveTransaction Transaction, Exception Error)>? aborts;
        using (_scope.Enter())
        {
            if (_multiTableAborts is not { Count: > 0 })
            {
                return;
            }

            aborts = _multiTableAborts;
            _multiTableAborts = null;
        }

        foreach (var (tx, error) in aborts)
        {
            tx.NotifyAborted(error, this);
        }
    }

    /// <summary>
    /// Drops every transaction on a context switch. The overlay is removed against the still-attached collection (its
    /// synced rows stay until the switch replaces them) and only then are the tasks failed, before any attach: a handler
    /// that finishes during the switch finds its transaction already failed. Call under the scope's gate.
    /// </summary>
    private void FailAllTransactions()
    {
        var allKeys = _transactions.Keys.ToList();
        var allTxs = _byTransaction.Keys.ToList();
        _transactions.Clear();
        _byTransaction.Clear();
        _transactionCount = 0;
        _stagedBatchContexts.Clear();
        _retiringTransactions.Clear();
        _fenceProbes.Clear();
        PublishPending();
        foreach (var tx in allTxs)
        {
            (_failed ??= []).Add((tx, new LiveContextChangedException()));
        }

        // Fails them once the caches no longer show the overlay (or after the outer pass, if this call is nested). Only
        // the keys that had transactions: everything else is reconciled by the switch.
        Recompute(allKeys);
    }

    private void AddTransaction(TxEntry entry)
    {
        if (!_transactions.TryGetValue(entry.Key, out var list))
        {
            list = [];
            _transactions.Add(entry.Key, list);
        }

        // Order by (CreatedAt, Sequence) (spec §6.3).
        var index = list.Count;
        while (index > 0 && Compare(list[index - 1], entry) > 0)
        {
            index--;
        }

        list.Insert(index, entry);
        if (!_byTransaction.TryGetValue(entry.Transaction, out var txList))
        {
            txList = [];
            _byTransaction.Add(entry.Transaction, txList);
        }

        txList.Add(entry);
        _transactionCount = _byTransaction.Count;

        static int Compare(TxEntry a, TxEntry b)
        {
            var c = a.Transaction.CreatedAt.CompareTo(b.Transaction.CreatedAt);
            return c != 0 ? c : a.Transaction.Sequence.CompareTo(b.Transaction.Sequence);
        }
    }

    private void PublishPending()
    {
        if (_life == TableLife.TornDown)
        {
            return;
        }

        _transactionCount = _byTransaction.Count;
        _pendingCount.Set(_transactionCount);
        var pendingKeySet = new HashSet<TKey>(_keyComparer);
        foreach (var txEntries in _byTransaction.Values)
        {
            foreach (var e in txEntries)
            {
                pendingKeySet.Add(e.Key);
            }
        }

        _pendingKeys.Set(pendingKeySet);
    }

    // ---- overlay ------------------------------------------------------------------------------------------------

    /// <summary>The effective row before visibility: synced row with the key's transactions replayed (spec §6.3).</summary>
    private Optional<TRow> ComputeRaw(TKey key, out bool optimistic)
    {
        optimistic = false;
        var row = IsCurrent(_attachment) && _attachment!.Rows.TryGetValue(key, out var synced)
            ? Optional.Some(synced)
            : Optional<TRow>.None;
        if (!_transactions.TryGetValue(key, out var list))
        {
            return row;
        }

        if (IsCurrent(_attachment))
        {
            TryRetireSettledEpochEchoesUnderGate(_attachment, key);
        }

        var startIndex = 0;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].EchoObserved)
            {
                // Synced has observed the post-image up through this entry: retire this entry and every earlier
                // entry in the stack (even if this entry is already fence-satisfied or retiring), while keeping
                // IsOptimistic true as long as any covered entry is still pending.
                startIndex = i + 1;
                for (var k = 0; k <= i; k++)
                {
                    var covered = list[k];
                    if (!covered.IsCompletedOverlay &&
                        !_retiringTransactions.Contains(covered.Transaction) &&
                        !IsFenceSatisfiedUnderGate(covered.Transaction))
                    {
                        optimistic = true;
                        break;
                    }
                }

                break;
            }
        }

        var replacedSyncedRow = false;
        for (var i = startIndex; i < list.Count; i++)
        {
            var entry = list[i];
            var settled = entry.IsCompletedOverlay ||
                          _retiringTransactions.Contains(entry.Transaction) ||
                          IsFenceSatisfiedUnderGate(entry.Transaction);
            var retainTombstone = HasActiveTombstoneUnderGate(list, i);
            if (settled && !replacedSyncedRow && !retainTombstone)
            {
                continue;
            }

            switch (entry.Kind)
            {
                case MutationKind.Insert:
                    row = Optional.Some(entry.Row!);
                    replacedSyncedRow = true;
                    if (!settled)
                    {
                        optimistic = true;
                    }

                    break;
                case MutationKind.Update:
                    if (row.HasValue)
                    {
                        var observedOwnCount = 0;
                        var ownProps = !replacedSyncedRow ? entry.EpochOwnPropDiffs : null;
                        if (ownProps is { Length: > 0 })
                        {
                            for (var p = 0; p < ownProps.Length; p++)
                            {
                                if (ownProps[p].PropEchoObserved)
                                {
                                    observedOwnCount++;
                                }
                            }

                            if (observedOwnCount == ownProps.Length)
                            {
                                if (!settled)
                                {
                                    optimistic = true;
                                }

                                break;
                            }
                        }

                        var beforeRow = row.Value;
                        var inputRow = beforeRow;
                        if (observedOwnCount > 0 && ownProps is not null)
                        {
                            object? boxedInput = null;
                            for (var p = 0; p < ownProps.Length; p++)
                            {
                                var d = ownProps[p];
                                if (!d.PropEchoObserved || !d.Property.CanWrite)
                                {
                                    continue;
                                }

                                try
                                {
                                    if (!Equals(d.Property.GetValue(beforeRow), d.PreValue))
                                    {
                                        boxedInput ??= typeof(TRow).IsValueType
                                            ? (object)beforeRow!
                                            : ShallowCloneObject(beforeRow!);
                                        d.Property.SetValue(boxedInput, d.PreValue);
                                    }
                                }
                                catch
                                {
                                    // Leave inputRow as beforeRow if reflection write fails.
                                }
                            }

                            if (boxedInput is not null)
                            {
                                inputRow = (TRow)boxedInput;
                            }
                        }

                        TRow changed;
                        try
                        {
                            changed = entry.Change!(inputRow);
                            if (!_keyComparer.Equals(_options.KeySelector(changed), key))
                            {
                                // Rolled back like a throwing change, rather than silently skipped while still pending.
                                throw new InvalidOperationException("An update must not change the row's key.");
                            }
                        }
                        catch (Exception ex)
                        {
                            throw new PoisonedTransactionException(entry, ex);
                        }

                        if (observedOwnCount > 0 && ownProps is not null)
                        {
                            object? boxed = null;
                            for (var p = 0; p < ownProps.Length; p++)
                            {
                                var d = ownProps[p];
                                if (!d.PropEchoObserved || !d.Property.CanWrite)
                                {
                                    continue;
                                }

                                try
                                {
                                    var keepVal = d.Property.GetValue(beforeRow);
                                    if (!Equals(d.Property.GetValue(changed), keepVal))
                                    {
                                        boxed ??= typeof(TRow).IsValueType || !ReferenceEquals(changed, beforeRow)
                                            ? (object)changed!
                                            : ShallowCloneObject(changed!);
                                        d.Property.SetValue(boxed, keepVal);
                                    }
                                }
                                catch
                                {
                                    // Leave changed as computed if reflection write fails.
                                }
                            }

                            if (boxed is not null)
                            {
                                changed = (TRow)boxed;
                            }
                        }

                        row = Optional.Some(changed);
                        if (!settled)
                        {
                            optimistic = true;
                        }
                    }

                    break;
                default:
                    row = Optional<TRow>.None;
                    replacedSyncedRow = true;
                    if (!settled)
                    {
                        optimistic = true;
                    }

                    break;
            }
        }

        return row;
    }

    /// <summary><see cref="ComputeRaw"/>, failing (and dropping) any transaction whose update lambda throws.</summary>
    private Optional<TRow> ComputeSafe(TKey key, out bool optimistic, HashSet<TKey>? poisonedAffectedKeys = null)
    {
        while (true)
        {
            try
            {
                return ComputeRaw(key, out optimistic);
            }
            catch (PoisonedTransactionException poisoned)
            {
                if (poisoned.Entry.IsCompletedOverlay)
                {
                    if (_transactions.TryGetValue(poisoned.Entry.Key, out var list))
                    {
                        list.Remove(poisoned.Entry);
                        PruneCompletedOverlays(poisoned.Entry.Key);
                    }

                    continue;
                }

                _stagedBatchContexts.Remove(poisoned.Entry.Transaction);
                if (RollBackTransaction(poisoned.Entry.Transaction, poisoned.InnerException!, queueFailure: true, out var keys))
                {
                    poisonedAffectedKeys?.UnionWith(keys);
                }

                if (_byTransaction.Count == 0)
                {
                    QueueAttachmentCheck();
                }
            }
        }
    }

    private bool IsVisible(TRow row) =>
        _options.VisibleWhen is not { } predicate || (_context is { } context && predicate(context, row));

    /// <summary>Recomputes keys and publishes rows that differ (row comparer) in one edit per cache.</summary>
    /// <remarks>
    /// Publishing notifies subscribers while the scope's gate is held, and a subscriber (or a continuation it pumps) can
    /// re-enter and change transactions. A nested call just marks the pass dirty; the outer pass then starts over from
    /// the latest state so its already-built edits cannot overwrite the nested result.
    /// </remarks>
    private void Recompute(IEnumerable<TKey> keys)
    {
        if (_life != TableLife.Live)
        {
            return;
        }

        if (_recomputeDepth > 0)
        {
            _recomputeDirty = true;
            return;
        }

        _recomputeDepth++;
        try
        {
            var pending = keys;
            for (var pass = 0; pass < 4 && _life == TableLife.Live; pass++)
            {
                _recomputeDirty = false;
                RecomputeCore(pending);
                // Continuations run only once this pass is in the caches. An inline continuation may re-enter.
                FlushFailures();
                if (!_recomputeDirty && _failed is not { Count: > 0 })
                {
                    break;
                }

                pending = SnapshotKeys();
            }
        }
        finally
        {
            _recomputeDepth--;
        }
    }

    private void RecomputeCore(IEnumerable<TKey> keys)
    {
        List<TRow>? rowUpserts = null;
        List<LiveItem<TRow>>? itemUpserts = null;
        List<TKey>? removes = null;
        foreach (var key in keys)
        {
            try
            {
                var row = ComputeSafe(key, out var optimistic);
                var current = _items.Lookup(key);
                if (!row.HasValue || !IsVisible(row.Value))
                {
                    if (current.HasValue)
                    {
                        (removes ??= []).Add(key);
                    }
                }
                else if (!current.HasValue || !_options.Comparer.Equals(current.Value.Value, row.Value))
                {
                    (rowUpserts ??= []).Add(row.Value);
                    (itemUpserts ??= []).Add(new LiveItem<TRow>(row.Value, optimistic));
                }
                else if (current.Value.IsOptimistic != optimistic)
                {
                    (itemUpserts ??= []).Add(current.Value with { IsOptimistic = optimistic });
                }
            }
            catch (Exception ex)
            {
                // VisibleWhen or the comparer threw for this key: keep what is shown, report on this table only.
                SetLocalError(ex);
            }
        }

        // Each cache is edited separately so a failure downstream of one (e.g. a throwing comparer in an operator) can
        // neither skip the other nor escape into the source's delivery.
        if (rowUpserts is not null || removes is not null)
        {
            try
            {
                _rows.Edit(updater =>
                {
                    if (rowUpserts is not null)
                    {
                        updater.AddOrUpdate(rowUpserts);
                    }

                    if (removes is not null)
                    {
                        updater.RemoveKeys(removes);
                    }
                });
            }
            catch (Exception ex)
            {
                SetLocalError(ex);
            }
        }

        if (itemUpserts is not null || removes is not null)
        {
            try
            {
                _items.Edit(updater =>
                {
                    if (itemUpserts is not null)
                    {
                        updater.AddOrUpdate(itemUpserts);
                    }

                    if (removes is not null)
                    {
                        updater.RemoveKeys(removes);
                    }
                });
            }
            catch (Exception ex)
            {
                SetLocalError(ex);
            }
        }
    }

    private void RecomputeAll() => Recompute(SnapshotKeys());

    private HashSet<TKey> SnapshotKeys()
    {
        var keys = new HashSet<TKey>(_items.Keys, _keyComparer);
        if (_attachment is { } attachment)
        {
            keys.UnionWith(attachment.Rows.Keys);
        }

        keys.UnionWith(_transactions.Keys);
        return keys;
    }

    /// <summary>
    /// Re-evaluates the attachment once the current gate section ends (the caller is inside it, possibly on a source's
    /// delivery). Coalesced: one check per section.
    /// </summary>
    private void QueueAttachmentCheck()
    {
        if (_attachmentCheckQueued)
        {
            return;
        }

        _attachmentCheckQueued = true;
        _scope.Defer(() =>
        {
            _attachmentCheckQueued = false;
            try
            {
                ReconcileAttachment(createInline: false);
            }
            catch (Exception ex)
            {
                ReportLocalError(ex);
            }
        });
    }

    // ---- identity and attachment --------------------------------------------------------------------------------

    private IObservable<T> Held<T>(Func<IObservable<T>> source) =>
        Observable.Create<T>(observer =>
        {
            var hold = Hold();
            try
            {
                // Inside the gate: the gate is taken before the cache's lock, never after. A first snapshot that reads
                // another table (a Transform calling Lookup) then re-enters the gate instead of waiting for a holder
                // that is waiting for this cache.
                using (_scope.Enter())
                {
                    return new CompositeDisposable(source().Subscribe(new GuardedObserver<T>(observer, ReportLocalError)), hold);
                }
            }
            catch
            {
                hold.Dispose();
                throw;
            }
        });

    /// <summary>Keeps the table attached to its source until disposed.</summary>
    private IDisposable Hold()
    {
        bool initialize;
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
            _holders++;
            initialize = !_initialized;
            _initialized = true;
        }

        var release = Disposable.Create(() =>
        {
            using (_scope.Enter())
            {
                _holders--;
            }

            UpdateAttachment();
        });
        try
        {
            if (initialize)
            {
                Initialize();
            }

            // The holder reads the rows right away (a lookup, a mutation's staging), so attach now even inside a gate
            // section: only then does the create run under the gate.
            UpdateAttachment(needNow: true);
        }
        catch
        {
            release.Dispose();
            throw;
        }

        return release;
    }

    private void Initialize()
    {
        var factory = _registration.Factory;
        if (!factory.IsRequestDependent && _options.VisibleWhen is null)
        {
            // A fixed source with no visibility rule doesn't need to wait for the context.
            LiveSourceRef? source = null;
            Exception? failure = null;
            try
            {
                source = factory.Resolve(new LiveSourceRequest(AnonymousContext));
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            using (_scope.Enter())
            {
                _resolved ??= source;
                _contextError ??= failure;
                PublishStatus();
            }
        }

        // OnContext never throws, so a misbehaving context stream can't take this table (or its other observers) down.
        _contextSubscription.Disposable = _liveContext.Context.Subscribe(OnContext, OnContextError);
    }

    /// <summary>
    /// The context stream faulted: no later change will arrive, so fail closed like a context that can't be resolved.
    /// The rows are detached, pending transactions fail, and the fault is the table's <see cref="Error"/>. A fixed source
    /// with no visibility rule never depends on the context (see <see cref="Initialize"/>), so it carries on.
    /// </summary>
    private void OnContextError(Exception error)
    {
        if (!_registration.Factory.IsRequestDependent && _options.VisibleWhen is null)
        {
            return;
        }

        using (_scope.Enter())
        {
            if (_life != TableLife.Live)
            {
                return;
            }

            _contextFaulted = true;
            var previous = _resolved;
            _resolved = null;
            _contextError = error;
            _attachError = null;
            if (previous is not null)
            {
                FailAllTransactions();
            }

            if (_attachment is not null)
            {
                _deferredRecompute = true;
            }

            if (_items.Count > 0 || _rows.Count > 0)
            {
                RecomputeAll();
            }

            PublishStatus();
        }

        UpdateAttachment();
        DrainMultiTableAborts();
    }

    private void OnContext(LiveContext context)
    {
        LiveSourceRef? resolved = null;
        Exception? failure = null;
        try
        {
            resolved = _registration.Factory.Resolve(new LiveSourceRequest(context));
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        using (_scope.Enter())
        {
            if (_life != TableLife.Live)
            {
                return;
            }

            if (_contextFaulted || (context.Sequence != 0 && context.Sequence < _contextSequence))
            {
                // Overtaken by a newer context (its inputs notify concurrently), or after the stream failed closed.
                return;
            }

            _contextSequence = Math.Max(_contextSequence, context.Sequence);
            var previous = _resolved;
            var switching = previous is not null && !previous.Equals(resolved);
            if (switching && resolved is not null)
            {
                // Different source: no optimistic change survives into another context's view (spec §4.4). Dropped while
                // the previous context still applies, so its visible rows stay up until the switch below reconciles
                // them to the new source in one diff. An equal ref (a token refresh, a value only VisibleWhen reads)
                // keeps pending transactions.
                FailAllTransactions();
            }

            if (!Equals(previous, resolved))
            {
                _attachError = null;
            }

            _context = context;
            _resolved = resolved;
            _contextError = failure;
            if (resolved is not null)
            {
                try
                {
                    _registration.Factory.OnAccepted(resolved);
                }
                catch (Exception)
                {
                    // A factory's bookkeeping must not take the table down (see ILiveSourceFactory.OnAccepted).
                }
            }
            if (resolved is null)
            {
                // Resolving failed (fail closed): drop pending transactions and empty the view immediately, even if an
                // earlier switch is still inside Create.
                if (previous is not null)
                {
                    FailAllTransactions();
                }

                if (_attachment is not null)
                {
                    _deferredRecompute = true;
                }

                if (_items.Count > 0 || _rows.Count > 0)
                {
                    RecomputeAll();
                }
            }
            else if (IsCurrent(_attachment) && (_deferredRecompute || _options.VisibleWhen is not null))
            {
                // Already attached to this context's source (a token refresh, a VisibleWhen-only value, or a switch
                // that swung back before an in-flight Create finished): reconcile visibility and any deferred changes.
                _deferredRecompute = false;
                RecomputeAll();
            }

            PublishStatus();
        }

        UpdateAttachment();
        DrainMultiTableAborts();
    }

    /// <summary>
    /// Attaches to the source the table should read now, or detaches. Never throws: an attach failure detaches the
    /// previous source (fail closed) and surfaces as <see cref="Error"/>. Inside a gate section (a subscriber releasing
    /// the table from a callback, say) it runs once the section ends, unless <paramref name="needNow"/>: a new holder
    /// that reads the rows at once.
    /// </summary>
    private void UpdateAttachment(bool needNow = false)
    {
        if (_scope.IsEntered && !needNow)
        {
            using (_scope.Enter())
            {
                QueueAttachmentCheck();
            }

            return;
        }

        ReconcileAttachment(createInline: true);
    }

    /// <summary>
    /// Decides inside the gate what the table should read, and installs it there: nothing to do, a detach, or a switch
    /// that creates the new source outside the gate (a factory may block): now, or, when called inside the gate, on
    /// this thread right after it leaves. A newer switch overtakes an older one; the older create is then disposed.
    /// </summary>
    private void ReconcileAttachment(bool createInline)
    {
        LiveSourceRef? desired = null;
        long generation = 0;
        LiveSeed<TRow>? seed = null;
        Dictionary<TKey, TRow>? carried = null;
        Attachment? detached = null;
        using (_scope.Enter())
        {
            LiveSourceRef? wanted = _life == TableLife.Live && WantsAttachment() ? _resolved : null;
            var current = _attachment;
            // A fence wait on a source that has already ended attaches it again, once (spec §5). The ref is unchanged.
            var reconnect = _reconnectTerminated
                && wanted is not null
                && current is { IsTerminated: true }
                && Equals(wanted, current.Source);
            _reconnectTerminated = false;
            if (!reconnect && wanted is not null && wanted.Equals(_creating))
            {
                // Already being created; that create installs it.
                return;
            }

            if (!reconnect && Equals(wanted, current?.Source))
            {
                if (_creating is not null)
                {
                    // The switch swung back to the attached source before its create finished: overtake it.
                    _attachGeneration++;
                    ClearCreating();
                    PublishStatusContained();
                }

                if (_deferredRecompute)
                {
                    // Back on the attached source: publish what arrived meanwhile.
                    _deferredRecompute = false;
                    RecomputeAll();
                }

                return;
            }

            if (wanted is null)
            {
                // Released, disposed, or failed closed: detach now and overtake any create in flight.
                _attachGeneration++;
                ClearCreating();
                detached = current;
                _attachment = null;
                _attachError = null;
                _deferredRecompute = false;
                RecomputeAll();
                PublishStatusContained();
            }
            else
            {
                desired = wanted;
                generation = ++_attachGeneration;
                ClearCreating();
                _creating = desired;
                _createDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (reconnect)
                {
                    // The fresh source starts from the rows on screen, so they stay until its snapshot replaces them
                    // (and stay if it ends first). In-flight updates still find their base row.
                    carried = new Dictionary<TKey, TRow>(current!.Rows, _keyComparer);
                }

                PublishStatusContained();
                if (!_everAttached)
                {
                    _everAttached = true;
                    seed = _pendingSeed is { } s && string.Equals(s.SourceKey, desired.Key, StringComparison.Ordinal) ? s : null;
                    _pendingSeed = null;
                }
            }
        }

        if (desired is null)
        {
            // Unsubscribing can block too: never while holding the gate (on a deferred check, after this thread leaves).
            _scope.AfterExit(() =>
            {
                DisposeQuietly(detached);
                TryTearDown();
            });
            return;
        }

        if (createInline)
        {
            CreateAndInstall(desired, generation, seed, carried);
        }
        else
        {
            // Inside the gate (a deferred check): create once this thread has left it.
            _scope.AfterExit(() => CreateAndInstall(desired, generation, seed, carried));
        }
    }

    /// <summary>
    /// Whether the table should be attached: while observed or while a transaction is pending, and for a local source
    /// for the rest of the scope once first attached. A local table's rows belong to the scope anyway, and detaching an
    /// unobserved one after each mutation would copy every row back in on the next (O(rows) per write).
    /// </summary>
    private bool WantsAttachment() =>
        _holders > 0 || _transactionCount > 0 || (_everAttached && _registration.Factory is LocalLiveSource<TRow, TKey>);

    /// <summary>Creates the source outside the gate, then installs it inside, unless a newer switch overtook it.</summary>
    private void CreateAndInstall(LiveSourceRef desired, long generation, LiveSeed<TRow>? seed, Dictionary<TKey, TRow>? carried)
    {
        Attachment? next = null;
        Exception? attachError = null;
        try
        {
            next = Attach(desired, seed, carried);
        }
        catch (Exception ex)
        {
            attachError = ex;
        }

        Attachment? release;
        using (_scope.Enter())
        {
            if (generation != _attachGeneration)
            {
                // Overtaken (another user, a release, a disposal): never install or fail closed for it. Whatever is
                // attached stays until the newest switch lands.
                release = next;
            }
            else
            {
                ClearCreating();
                release = _attachment;
                // A reconnect is the same ref. If that fresh source dies before a snapshot, keep the previous rows.
                // A different ref still installs, so the previous context's rows do not stay on screen.
                var failedBeforeSnapshot = release is not null
                    && Equals(desired, release.Source)
                    && (next is null || next is { IsTerminated: true, HasDelivered: false });
                if (failedBeforeSnapshot)
                {
                    _attachError = next?.Error ?? attachError;
                    var failed = next;
                    next = release;
                    release = failed;
                }
                else
                {
                    _attachError = attachError;
                }

                _attachment = next;
                if (next is not null && _attachError is null)
                {
                    _localError = null;
                }

                _deferredRecompute = false;
                RecomputeAll();
                PublishStatusContained();
            }
        }

        DisposeQuietly(release);
        TryTearDown();
    }

    // Releasing a source must not leave the switch half done.
    private static void DisposeQuietly(Attachment? attachment)
    {
        try
        {
            attachment?.Dispose();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Creates the source for <paramref name="source"/> and subscribes to it. The table owns it: detaching disposes it.
    /// Sharing between scopes, if any, is the source's own (the Electric client shares one stream per shape).
    /// </summary>
    private Attachment Attach(LiveSourceRef source, LiveSeed<TRow>? seed, Dictionary<TKey, TRow>? carried = null)
    {
        var usableSeed = seed is not null && string.Equals(seed.SourceKey, source.Key, StringComparison.Ordinal) ? seed : null;
        var created = _registration.Factory.Create(source, usableSeed);
        Attachment? attachment = null;
        try
        {
            attachment = new Attachment(this, source, created, usableSeed, carried);
            attachment.Start();
            return attachment;
        }
        catch
        {
            if (attachment is not null)
            {
                attachment.Dispose();
            }
            else
            {
                try
                {
                    created.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    // The source never started; its dispose fault has no one to report to.
                }
            }

            throw;
        }
    }

    /// <summary>Applies a batch from the attachment's source to its rows, then publishes the keys that changed.</summary>
    private void OnBatch(Attachment attachment, SyncBatch<TRow, TKey> batch)
    {
        using (_scope.Enter())
        {
            if (attachment.IsDisposed || _life == TableLife.TornDown)
            {
                return;
            }

            if (attachment.IsTerminated)
            {
                return;
            }

            List<TKey> changed;
            try
            {
                changed = attachment.Apply(batch);
            }
            catch (Exception ex)
            {
                // The key selector or the comparer threw: the rows can no longer be trusted. Fail like a source error.
                OnSourceEndedCore(attachment, ex);
                return;
            }

            if (!ReferenceEquals(attachment, _attachment))
            {
                return;
            }

            try
            {
                foreach (var key in changed)
                {
                    if (!attachment.Rows.ContainsKey(key))
                    {
                        RecordUpstreamRemoveUnderGate(key);
                    }

                    ObserveUpstreamEcho(attachment, key);
                }

                if (!IsCurrent(attachment))
                {
                    // Outgoing attachment: the context (and so VisibleWhen) is already the next one's, while these
                    // rows are still the previous source's. Publishing them would flash the next user's view of the
                    // wrong rows (or none); the switch publishes one diff when it installs the new source (spec §4.4).
                    _deferredRecompute = true;
                    return;
                }

                if (_deferredRecompute)
                {
                    _deferredRecompute = false;
                    RecomputeAll();
                }
                else
                {
                    Recompute(changed);
                }
            }
            catch (Exception ex)
            {
                SetLocalError(ex);
            }

            // Status after rows, as a source delivers them: whoever sees IsSynced flip already sees the rows.
            try
            {
                PublishStatus();
            }
            catch (Exception ex)
            {
                _localError = ex;
            }
        }

        DrainMultiTableAborts();
    }

    /// <summary>The attachment's source errored or completed: its rows stay, no longer kept current.</summary>
    private void OnSourceEnded(Attachment attachment, Exception? error)
    {
        using (_scope.Enter())
        {
            OnSourceEndedCore(attachment, error);
        }
    }

    private void OnSourceEndedCore(Attachment attachment, Exception? error)
    {
        if (attachment.IsDisposed || attachment.IsTerminated)
        {
            return;
        }

        attachment.Terminate(error);
        if (_endedWaits is not null)
        {
            for (var i = _endedWaits.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_endedWaits[i].Attachment, attachment))
                {
                    _endedWaits[i].Done.TrySetResult(error);
                    _endedWaits.RemoveAt(i);
                }
            }
        }

        if (ReferenceEquals(attachment, _attachment))
        {
            try
            {
                PublishStatus();
            }
            catch (Exception ex)
            {
                _localError = ex;
            }
        }
    }

    // ---- seeding ------------------------------------------------------------------------------------------------

    public LiveSeed<TRow>? CreateSeed()
    {
        using (_scope.Enter())
        {
            if (_life != TableLife.Live)
            {
                return null;
            }
        }

        using var hold = Hold();
        Attachment? attachment;
        LiveContext? context;
        using (_scope.Enter())
        {
            attachment = IsCurrent(_attachment) ? _attachment : null;
            context = _context;
        }

        if (attachment is null || !attachment.IsSynced || attachment.Error is not null)
        {
            return null;
        }

        var seed = attachment.Created.CreateSeed();
        if (seed is null)
        {
            return null;
        }

        if (_options.VisibleWhen is { } predicate)
        {
            if (context is null)
            {
                return null;
            }

            // Only visible rows, and no resume token: the seed would otherwise carry hidden rows (spec §8.3).
            return new LiveSeed<TRow>(attachment.Source.Key, null, [.. seed.Rows.Where(r => predicate(context, r.Row))]);
        }

        return seed with { SourceKey = attachment.Source.Key };
    }

    public bool TrySeed(LiveSeed<TRow> seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        bool initialize;
        using (_scope.Enter())
        {
            if (_life != TableLife.Live || _everAttached)
            {
                return false;
            }

            initialize = !_initialized;
            _initialized = true;
        }

        if (initialize)
        {
            Initialize();
        }

        using (_scope.Enter())
        {
            if (_everAttached)
            {
                return false;
            }

            if (_resolved is not { } resolved)
            {
                // The context isn't known yet: keep the seed for the first attach (used only if the keys match), but don't
                // claim it was used. The caller may offer it again once the context resolves.
                _pendingSeed = seed;
                return false;
            }

            if (!string.Equals(resolved.Key, seed.SourceKey, StringComparison.Ordinal))
            {
                return false;
            }

            _pendingSeed = seed;
            return true;
        }
    }

    // ---- disposal -----------------------------------------------------------------------------------------------

    public void Dispose()
    {
        using (_scope.Enter())
        {
            if (_life != TableLife.Live)
            {
                return;
            }

            _life = TableLife.Disposed;

            // In-flight transactions keep running; their outcome only resolves IsPersisted now.
            _transactions.Clear();
            _byTransaction.Clear();
            _stagedBatchContexts.Clear();
            _retiringTransactions.Clear();
            _fenceProbes.Clear();
            _transactionCount = 0;
            FlushFailures();
        }

        DrainMultiTableAborts();

        _contextSubscription.Dispose();
        try
        {
            _cts.Cancel();
        }
        catch (AggregateException)
        {
            // A handler's cancellation callback threw; disposal goes on.
        }

        // Detaches now; a create still in flight is overtaken and disposes its source when it finishes.
        UpdateAttachment();

        // _cts is not disposed: in-flight handlers may still read or register on its (cancelled) token.
    }

    /// <summary>Disposes the caches and status streams once disposed and fully detached.</summary>
    private void TryTearDown()
    {
        using (_scope.Enter())
        {
            if (_life != TableLife.Disposed || _creating is not null || _attachment is not null)
            {
                return;
            }

            _life = TableLife.TornDown;
            _rows.Dispose();
            _items.Dispose();
            _isSynced.Dispose();
            _error.Dispose();
            _pendingCount.Dispose();
            _pendingKeys.Dispose();
        }
    }

    private sealed class TxEntry(LiveTransaction transaction, TKey key, MutationKind kind, TRow? row, Func<TRow, TRow>? change)
    {
        public LiveTransaction Transaction { get; } = transaction;

        public TKey Key { get; } = key;

        public MutationKind Kind { get; } = kind;

        public TRow? Row { get; } = row;

        public Func<TRow, TRow>? Change { get; } = change;

        public Optional<TRow> OptimisticBefore { get; init; }

        public Optional<TRow> ExpectedPostImage { get; init; }

        public Optional<TRow> TransactionFinalPostImage { get; set; }

        public (PropertyInfo Property, object? ExpectedValue)[]? ExpectedDiffs { get; init; }

        public (PropertyInfo Property, object? ExpectedValue)[]? FinalDiffs { get; set; }

        public (PropertyInfo Property, object? ExpectedValue)[]? EpochDiffs { get; init; }

        public (PropertyInfo Property, object? ExpectedValue)[]? EpochFinalDiffs { get; set; }

        public OwnPropDiff[]? EpochOwnPropDiffs { get; init; }

        public bool IsLastOpForTransactionOnKey { get; set; }

        public bool ExpectedMatchesInitialSynced { get; set; }

        public bool FinalMatchesInitialSynced { get; set; }

        public bool EpochMatchesInitialSynced { get; set; }

        public bool EpochFinalMatchesInitialSynced { get; set; }

        public bool SupersedesPendingInsert { get; set; }

        public bool UpstreamRemoveObserved { get; set; }

        public bool EchoObserved { get; set; }

        public bool IsCompletedOverlay { get; set; }
    }

    private sealed class OwnPropDiff(PropertyInfo property, object? preValue, object? expectedValue)
    {
        public PropertyInfo Property { get; } = property;

        public object? PreValue { get; } = preValue;

        public object? ExpectedValue { get; } = expectedValue;

        public bool MatchesBaseline { get; set; }

        public bool PropEchoObserved { get; set; }
    }

    private OwnPropDiff[]? ComputeOwnEpochPropDiffs(TRow insertEpochBase, Optional<TRow> initialSynced, TRow optimisticBefore, TRow after)
    {
        var props = _options.ReadableProperties;
        if (props.Length == 0)
        {
            return null;
        }

        List<OwnPropDiff>? diffs = null;
        foreach (var prop in props)
        {
            try
            {
                var beforeVal = prop.GetValue(optimisticBefore);
                var afterVal = prop.GetValue(after);
                if (!Equals(beforeVal, afterVal))
                {
                    var matchesBase = Equals(prop.GetValue(insertEpochBase), afterVal) ||
                                      (initialSynced.HasValue && Equals(prop.GetValue(initialSynced.Value), afterVal));
                    (diffs ??= []).Add(new OwnPropDiff(prop, beforeVal, afterVal) { MatchesBaseline = matchesBase });
                }
            }
            catch
            {
                return null;
            }
        }

        return diffs?.ToArray();
    }

    private bool TryGetInsertEpochBaseUnderGate(TKey key, out TRow insertBase)
    {
        insertBase = default!;
        if (!_transactions.TryGetValue(key, out var list))
        {
            return false;
        }

        var startIndex = 0;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].EchoObserved)
            {
                startIndex = i + 1;
                break;
            }
        }

        var replaced = false;
        var currentBase = Optional<TRow>.None;
        for (var i = startIndex; i < list.Count; i++)
        {
            var entry = list[i];
            var settled = entry.IsCompletedOverlay ||
                          _retiringTransactions.Contains(entry.Transaction) ||
                          IsFenceSatisfiedUnderGate(entry.Transaction);
            var retainTombstone = HasActiveTombstoneUnderGate(list, i);
            if (settled && !replaced && !retainTombstone)
            {
                continue;
            }

            if (entry.Kind == MutationKind.Insert)
            {
                replaced = true;
                currentBase = Optional.Some(entry.Row!);
            }
            else if (entry.Kind == MutationKind.Delete)
            {
                replaced = true;
                currentBase = Optional<TRow>.None;
            }
        }

        if (currentBase.HasValue)
        {
            insertBase = currentBase.Value;
            return true;
        }

        return false;
    }

    private bool HasSyncedUpdateBaseUnderGate(Attachment attachment, TKey key, out TRow syncedBase)
    {
        if (!attachment.Rows.TryGetValue(key, out syncedBase!))
        {
            return false;
        }

        if (!_transactions.TryGetValue(key, out var list))
        {
            return true;
        }

        for (var i = list.Count - 1; i >= 0; i--)
        {
            var entry = list[i];
            if (entry.EchoObserved)
            {
                break;
            }

            if (HasActiveTombstoneUnderGate(list, i))
            {
                return false;
            }

            if (entry.IsCompletedOverlay || _retiringTransactions.Contains(entry.Transaction) || IsFenceSatisfiedUnderGate(entry.Transaction))
            {
                continue;
            }

            if (entry.Kind != MutationKind.Update)
            {
                return false;
            }
        }

        return true;
    }

    private (PropertyInfo Property, object? ExpectedValue)[]? ComputePropertyDiffs(TRow syncedBase, TRow optimisticBefore, TRow after)
    {
        var props = _options.ReadableProperties;
        if (props.Length == 0)
        {
            return null;
        }

        List<(PropertyInfo Property, object? ExpectedValue)>? diffs = null;
        foreach (var prop in props)
        {
            try
            {
                var baseVal = prop.GetValue(syncedBase);
                var beforeVal = prop.GetValue(optimisticBefore);
                var afterVal = prop.GetValue(after);
                if (!Equals(baseVal, afterVal) || !Equals(beforeVal, afterVal))
                {
                    (diffs ??= []).Add((prop, afterVal));
                }
            }
            catch
            {
                return null;
            }
        }

        return diffs?.ToArray();
    }

    private (PropertyInfo Property, object? ExpectedValue)[]? ComputeFinalPropertyDiffs(
        TRow syncedBase,
        List<TxEntry> stagedEntries,
        TKey key,
        TRow finalAfter,
        bool useEpochDiffs)
    {
        var props = _options.ReadableProperties;
        if (props.Length == 0)
        {
            return null;
        }

        List<(PropertyInfo Property, object? ExpectedValue)>? diffs = null;
        foreach (var prop in props)
        {
            try
            {
                var finalVal = prop.GetValue(finalAfter);
                var changed = !Equals(prop.GetValue(syncedBase), finalVal);
                if (!changed)
                {
                    foreach (var op in stagedEntries)
                    {
                        var candidateDiffs = useEpochDiffs ? op.EpochDiffs : op.ExpectedDiffs;
                        if (op.Kind == MutationKind.Update &&
                            _keyComparer.Equals(op.Key, key) &&
                            candidateDiffs is { Length: > 0 } opDiffs &&
                            Array.Exists(opDiffs, d => ReferenceEquals(d.Property, prop) || d.Property == prop))
                        {
                            changed = true;
                            break;
                        }
                    }
                }

                if (changed)
                {
                    (diffs ??= []).Add((prop, finalVal));
                }
            }
            catch
            {
                return null;
            }
        }

        return diffs?.ToArray();
    }

    private bool MatchesExpected(TxEntry entry, TRow row) =>
        (entry.ExpectedPostImage.HasValue && _options.Comparer.Equals(row, entry.ExpectedPostImage.Value)) ||
        MatchesPropertyDiffs(row, entry.ExpectedDiffs);

    private bool MatchesFinal(TxEntry entry, TRow row) =>
        (entry.TransactionFinalPostImage.HasValue && _options.Comparer.Equals(row, entry.TransactionFinalPostImage.Value)) ||
        MatchesPropertyDiffs(row, entry.FinalDiffs);

    private static bool MatchesPropertyDiffs(TRow row, (PropertyInfo Property, object? ExpectedValue)[]? diffs)
    {
        if (diffs is not { Length: > 0 })
        {
            return false;
        }

        foreach (var (prop, expected) in diffs)
        {
            try
            {
                if (!Equals(prop.GetValue(row), expected))
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    private void ObserveUpstreamEcho(Attachment attachment, TKey key)
    {
        if (!_transactions.TryGetValue(key, out var list))
        {
            return;
        }

        if (!attachment.Rows.TryGetValue(key, out var synced))
        {
            for (var i = 0; i < list.Count; i++)
            {
                list[i].ExpectedMatchesInitialSynced = false;
                list[i].FinalMatchesInitialSynced = false;
                list[i].EpochMatchesInitialSynced = false;
                list[i].EpochFinalMatchesInitialSynced = false;
                if (list[i].EpochOwnPropDiffs is { } ownProps)
                {
                    for (var p = 0; p < ownProps.Length; p++)
                    {
                        ownProps[p].MatchesBaseline = false;
                    }
                }
            }

            PruneCompletedOverlays(key);
            return;
        }

        var retireUpTo = -1;
        for (var i = 0; i < list.Count; i++)
        {
            var candidate = list[i];
            if (candidate.Kind != MutationKind.Update)
            {
                continue;
            }

            var exactExpected = candidate.ExpectedPostImage.HasValue && _options.Comparer.Equals(synced, candidate.ExpectedPostImage.Value);
            var diffExpected = MatchesPropertyDiffs(synced, candidate.ExpectedDiffs);
            var matchesExpected = exactExpected || diffExpected;

            var exactFinal = candidate.TransactionFinalPostImage.HasValue && _options.Comparer.Equals(synced, candidate.TransactionFinalPostImage.Value);
            var diffFinal = MatchesPropertyDiffs(synced, candidate.FinalDiffs);
            var matchesFinal = exactFinal || diffFinal;

            if (candidate.ExpectedMatchesInitialSynced && !matchesExpected)
            {
                candidate.ExpectedMatchesInitialSynced = false;
            }

            if (candidate.FinalMatchesInitialSynced && !matchesFinal)
            {
                candidate.FinalMatchesInitialSynced = false;
            }

            if (candidate.EpochMatchesInitialSynced && !MatchesPropertyDiffs(synced, candidate.EpochDiffs))
            {
                candidate.EpochMatchesInitialSynced = false;
            }

            if (candidate.EpochFinalMatchesInitialSynced && !MatchesPropertyDiffs(synced, candidate.EpochFinalDiffs))
            {
                candidate.EpochFinalMatchesInitialSynced = false;
            }

            if (candidate.EpochOwnPropDiffs is { } candOwnProps)
            {
                for (var p = 0; p < candOwnProps.Length; p++)
                {
                    var d = candOwnProps[p];
                    if (d.MatchesBaseline)
                    {
                        try
                        {
                            if (!Equals(d.Property.GetValue(synced), d.ExpectedValue))
                            {
                                d.MatchesBaseline = false;
                            }
                        }
                        catch
                        {
                            d.MatchesBaseline = false;
                        }
                    }
                }
            }

            var triggeredExpected = !candidate.ExpectedMatchesInitialSynced && matchesExpected;
            var triggeredFinal = !candidate.FinalMatchesInitialSynced && matchesFinal;

            if (triggeredExpected || triggeredFinal)
            {
                retireUpTo = i;
                if (triggeredFinal)
                {
                    for (var k = i + 1; k < list.Count; k++)
                    {
                        if (ReferenceEquals(list[k].Transaction, candidate.Transaction))
                        {
                            retireUpTo = k;
                        }
                    }
                }
            }
        }

        for (var i = 0; i <= retireUpTo; i++)
        {
            list[i].EchoObserved = true;
        }

        TryRetireSettledEpochEchoesUnderGate(attachment, key);
        PruneCompletedOverlays(key);
    }

    private void TryRetireSettledEpochEchoesUnderGate(Attachment? attachment, TKey key)
    {
        if (!_transactions.TryGetValue(key, out var list))
        {
            return;
        }

        // A property's echo holds only while synced still shows it: recomputed from the current synced row each time,
        // and gone when the key is. Otherwise a later server value, or a row that came back after a removal, would be
        // replayed from the update's pre-image.
        ClearPropEchoes(list);
        if (attachment is null || !attachment.Rows.TryGetValue(key, out var synced))
        {
            return;
        }

        var startIndex = 0;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].EchoObserved)
            {
                startIndex = i + 1;
                break;
            }
        }

        var retireUpTo = -1;
        for (var i = startIndex; i < list.Count; i++)
        {
            var candidate = list[i];
            var settled = candidate.IsCompletedOverlay ||
                          _retiringTransactions.Contains(candidate.Transaction) ||
                          IsFenceSatisfiedUnderGate(candidate.Transaction);
            var retainTombstone = HasActiveTombstoneUnderGate(list, i);
            if (candidate.Kind != MutationKind.Update)
            {
                if (!settled || retainTombstone)
                {
                    break;
                }

                continue;
            }

            var matchesEpoch = MatchesPropertyDiffs(synced, candidate.EpochDiffs);
            var matchesEpochFinal = MatchesPropertyDiffs(synced, candidate.EpochFinalDiffs);
            var triggeredEpoch = !candidate.EpochMatchesInitialSynced && matchesEpoch;
            var triggeredEpochFinal = !candidate.EpochFinalMatchesInitialSynced && matchesEpochFinal;
            if (triggeredEpoch || triggeredEpochFinal)
            {
                retireUpTo = i;
                if (triggeredEpochFinal)
                {
                    for (var k = i + 1; k < list.Count; k++)
                    {
                        var next = list[k];
                        if (next.Kind != MutationKind.Update)
                        {
                            var nextSettled = next.IsCompletedOverlay ||
                                              _retiringTransactions.Contains(next.Transaction) ||
                                              IsFenceSatisfiedUnderGate(next.Transaction);
                            if (!nextSettled || HasActiveTombstoneUnderGate(list, k))
                            {
                                break;
                            }
                        }

                        if (ReferenceEquals(next.Transaction, candidate.Transaction))
                        {
                            retireUpTo = k;
                        }
                    }
                }
            }
        }

        if (retireUpTo >= 0)
        {
            for (var i = 0; i <= retireUpTo; i++)
            {
                list[i].EchoObserved = true;
            }

            startIndex = retireUpTo + 1;
        }

        for (var i = startIndex; i < list.Count; i++)
        {
            var candidate = list[i];
            if (candidate.Kind != MutationKind.Update)
            {
                var settled = candidate.IsCompletedOverlay ||
                              _retiringTransactions.Contains(candidate.Transaction) ||
                              IsFenceSatisfiedUnderGate(candidate.Transaction);
                if (!settled || HasActiveTombstoneUnderGate(list, i))
                {
                    break;
                }

                continue;
            }

            if (candidate.EpochOwnPropDiffs is not { Length: > 0 } ownProps)
            {
                continue;
            }

            for (var p = 0; p < ownProps.Length; p++)
            {
                var d = ownProps[p];
                if (d.MatchesBaseline)
                {
                    continue;
                }

                bool matchesProp;
                try
                {
                    matchesProp = Equals(d.Property.GetValue(synced), d.ExpectedValue);
                }
                catch
                {
                    matchesProp = false;
                }

                if (!matchesProp)
                {
                    continue;
                }

                for (var k = 0; k <= i; k++)
                {
                    if (list[k].EpochOwnPropDiffs is { } earlierProps)
                    {
                        for (var ep = 0; ep < earlierProps.Length; ep++)
                        {
                            if (ReferenceEquals(earlierProps[ep].Property, d.Property) || earlierProps[ep].Property == d.Property)
                            {
                                earlierProps[ep].PropEchoObserved = true;
                            }
                        }
                    }
                }
            }
        }
    }

    private static void ClearPropEchoes(List<TxEntry> list)
    {
        foreach (var entry in list)
        {
            if (entry.EpochOwnPropDiffs is { } props)
            {
                foreach (var d in props)
                {
                    d.PropEchoObserved = false;
                }
            }
        }
    }

    /// <summary>An update lambda threw while replaying; carries the transaction to roll back.</summary>
    private sealed class PoisonedTransactionException(TxEntry entry, Exception inner)
        : Exception("An update lambda threw while replaying.", inner)
    {
        public TxEntry Entry { get; } = entry;
    }

    /// <summary>
    /// The table's link to one source: the source itself (owned, disposed on detach), its rows and its status. Batches
    /// are posted to the scope's gate and folded into <see cref="Rows"/> there.
    /// </summary>
    private sealed class Attachment(
        LiveTable<TRow, TKey> table,
        LiveSourceRef source,
        LiveSource<TRow, TKey> created,
        LiveSeed<TRow>? seed,
        Dictionary<TKey, TRow>? carried = null) : IDisposable
    {
        private IDisposable? _subscription;
        private int _disposed;

        public LiveSourceRef Source { get; } = source;

        public LiveSource<TRow, TKey> Created { get; } = created;

        /// <summary>The source's rows (guarded by the scope's gate).</summary>
        public Dictionary<TKey, TRow> Rows { get; } = seed is not null
            ? seed.Rows.Select(r => r.Row).DistinctBy(table._options.KeySelector, table._keyComparer).ToDictionary(table._options.KeySelector, table._keyComparer)
            : carried ?? new(table._keyComparer);

        /// <summary>
        /// Caught up. A seeded attachment starts synced: the seed is this scope's own hand-off, and the source need not
        /// replay it (a shared source must not, since other scopes would take it as theirs).
        /// </summary>
        public bool IsSynced { get; private set; } = seed is not null;

        /// <summary>A batch was applied. Distinct from <see cref="IsSynced"/>, which a later termination clears.</summary>
        public bool HasDelivered { get; private set; }

        public Exception? Error { get; private set; }

        /// <summary>The source errored or completed: the rows are no longer kept current. Observing again starts a fresh source.</summary>
        public bool IsTerminated { get; private set; }

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>Subscribes to the source. Its batches may arrive synchronously, and on any thread.</summary>
        public void Start()
        {
            var subscription = Created.Sync.Batches.Subscribe(
                batch => table._scope.Post(() => table.OnBatch(this, batch)),
                error => table._scope.Post(() => table.OnSourceEnded(this, error)),
                () => table._scope.Post(() => table.OnSourceEnded(this, null)));
            if (Interlocked.CompareExchange(ref _subscription, subscription, null) is not null || IsDisposed)
            {
                subscription.Dispose();
            }
        }

        /// <summary>Folds <paramref name="batch"/> into <see cref="Rows"/> and returns the keys whose row changed (by the table's comparer).</summary>
        public List<TKey> Apply(SyncBatch<TRow, TKey> batch)
        {
            var keySelector = table._options.KeySelector;
            var comparer = table._options.Comparer;
            var changed = new List<TKey>();
            if (batch.IsReset)
            {
                // Atomic reset: only rows that actually changed reach the table (spec §5).
                var next = new Dictionary<TKey, TRow>(table._keyComparer);
                foreach (var row in batch.Upserts)
                {
                    next[keySelector(row)] = row;
                }

                foreach (var key in batch.Deletes)
                {
                    next.Remove(key);
                }

                List<KeyValuePair<TKey, TRow>>? kept = null;
                foreach (var (key, row) in next)
                {
                    if (!Rows.TryGetValue(key, out var current))
                    {
                        changed.Add(key);
                    }
                    else if (comparer.Equals(current, row))
                    {
                        // Unchanged: keep the instance subscribers already have, as an incremental batch does.
                        (kept ??= []).Add(new(key, current));
                    }
                    else
                    {
                        changed.Add(key);
                    }
                }

                foreach (var key in Rows.Keys)
                {
                    if (!next.ContainsKey(key))
                    {
                        changed.Add(key);
                    }
                }

                if (kept is not null)
                {
                    foreach (var (key, current) in kept)
                    {
                        next[key] = current;
                    }
                }

                Rows.Clear();
                foreach (var (key, row) in next)
                {
                    Rows[key] = row;
                }
            }
            else
            {
                // Stage first: a key selector or comparer that throws part-way leaves Rows as it was.
                var staged = new Dictionary<TKey, TRow>(table._keyComparer);
                foreach (var row in batch.Upserts)
                {
                    var key = keySelector(row);
                    var has = staged.TryGetValue(key, out var current) || Rows.TryGetValue(key, out current);
                    if (!has || !comparer.Equals(current!, row))
                    {
                        staged[key] = row;
                    }
                }

                foreach (var (key, row) in staged)
                {
                    Rows[key] = row;
                    changed.Add(key);
                }

                foreach (var key in batch.Deletes)
                {
                    if (Rows.Remove(key))
                    {
                        changed.Add(key);
                    }
                }
            }

            IsSynced = batch.IsSynced;
            HasDelivered = true;
            return changed;
        }

        public void Terminate(Exception? error)
        {
            IsTerminated = true;
            IsSynced = false;
            Error ??= error;
        }

        /// <summary>Unsubscribes and disposes the source. An asynchronous dispose is observed, not awaited.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Interlocked.Exchange(ref _subscription, Disposable.Empty)?.Dispose();
            ValueTask dispose;
            try
            {
                dispose = Created.DisposeAsync();
            }
            catch (Exception)
            {
                return;
            }

            if (!dispose.IsCompletedSuccessfully)
            {
                _ = ObserveAsync(dispose);
            }

            static async Task ObserveAsync(ValueTask task)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Disposal faults of a released source have no one to report to.
                }
            }
        }
    }

    private sealed class SetComparer : IEqualityComparer<IReadOnlySet<TKey>>
    {
        public static readonly SetComparer Instance = new();

        public bool Equals(IReadOnlySet<TKey>? x, IReadOnlySet<TKey>? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.Count == y.Count && x.SetEquals(y));

        public int GetHashCode(IReadOnlySet<TKey> obj) => obj.Count;
    }
}
