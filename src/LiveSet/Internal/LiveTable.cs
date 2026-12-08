using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reflection;
using System.Security.Claims;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// The scoped table (spec §4.2, §6): the rows of the source the current user resolves to, restricted by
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
/// The gate is not held while creating or subscribing to a source. Source switches are
/// <c>Idle</c>, <c>Running</c>, or <c>Again</c>: a switch requested while another runs is picked up by the running
/// one, which also finishes disposal.
/// </para>
/// <para>
/// Failure isolation: a source may deliver to many scopes (the Electric client shares one stream per shape), so nothing
/// this table runs (its subscribers, update lambdas, <c>VisibleWhen</c>, the comparer) may throw back into the source's
/// delivery. Subscriber and predicate
/// failures surface as this table's <see cref="Error"/>; a throwing update lambda fails its own transaction. Identity
/// failures fail closed: no source, no rows, pending transactions failed.
/// </para>
/// </remarks>
internal sealed class LiveTable<TRow, TKey> : ILiveTable<TRow, TKey>, ILiveTableSeeding<TRow>, ILiveTableBatchTarget<TRow, TKey>, IDisposable
    where TRow : notnull
    where TKey : notnull
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    [ThreadStatic]
    private static bool t_reportingLocalError;

    private readonly LiveScope _scope;
    private readonly LiveTableRegistration<TRow, TKey> _registration;
    private readonly LiveTableOptions<TRow, TKey> _options;
    private readonly ILiveIdentity _identity;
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
    private readonly CancellationTokenSource _cts = new();
    private readonly SingleAssignmentDisposable _identitySubscription = new();
    private readonly long _participantOrderId = LiveSequence.Next();

    private int _holders;
    private bool _initialized;
    private TableLife _life;
    private AttachmentSwitch _switch;

    // A delta arrived while the attached source wasn't the resolved source's (a switch in progress): its rows were
    // stored but not published, because visibility already follows the new principal. The install publishes them.
    private bool _deferredRecompute;
    private bool _attachmentCheckQueued;
    private bool _reconnectTerminated;

    /// <summary>A disposed table can still be mid-switch, so lifetime and the switch are separate.</summary>
    private enum TableLife
    {
        Live,
        Disposed,
        TornDown,
    }

    /// <summary>Coalesced attachment switch. <see cref="Again"/> means another pass was requested while one was running.</summary>
    private enum AttachmentSwitch
    {
        Idle,
        Running,
        Again,
    }
    private int _recomputeDepth;
    private bool _recomputeDirty;
    private List<(LiveTransaction Transaction, Exception Error)>? _failed;
    private List<(LiveTransaction Transaction, Exception Error)>? _multiTableAborts;
    private ClaimsPrincipal? _principal;
    private LiveSourceRef? _resolved;
    private Attachment? _attachment;
    private LiveSeed<TRow>? _pendingSeed;
    private bool _everAttached;
    private Exception? _identityError;
    private Exception? _attachError;
    private Exception? _localError;

    public LiveTable(LiveTableRegistration<TRow, TKey> registration, ILiveIdentity identity, IServiceProvider services, TimeProvider time, LiveScope? scope = null)
    {
        _scope = scope ?? new LiveScope();
        _registration = registration;
        _options = registration.Options;
        _identity = identity;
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

    public IObservable<int> PendingCountChanged => Held(() => _pendingCount.Changes);

    public IObservable<IReadOnlySet<TKey>> PendingKeys => Held(() => _pendingKeys.Changes);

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
    /// identity resolution, attaching, the source's own, then this table's local failures.
    /// </summary>
    private void PublishStatus()
    {
        if (_life == TableLife.TornDown)
        {
            return;
        }

        var attachment = IsCurrent(_attachment) ? _attachment : null;
        _isSynced.Set(_switch == AttachmentSwitch.Idle && attachment is not null && attachment.IsSynced);
        _error.Set(_identityError ?? _attachError ?? attachment?.Error ?? _localError);
    }

    /// <summary>Whether <paramref name="attachment"/> reads the source the current user resolves to.</summary>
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

        t_reportingLocalError = true;
        try
        {
            using (_scope.Enter())
            {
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

    /// <summary>The scope's gate (tests).</summary>
    internal LiveScope Scope => _scope;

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

            FailTransaction(transaction, transaction.AbortError ?? new LiveIdentityChangedException(), finishTransaction: true);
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
                principal = _principal;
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

    public async Task WaitForFenceAsync<TTxToken>(LiveTransaction transaction, TTxToken token, CancellationToken cancellationToken)
    {
        using var hold = Hold();
        object? fence;
        TimeSpan timeout;
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
            fence = IsCurrent(_attachment) ? _attachment!.Created.Fence : null;
            timeout = _options.FenceTimeout;
        }

        if (fence is not ITxFence<TTxToken> typed)
        {
            throw new InvalidOperationException($"This table's source has no ITxFence<{typeof(TTxToken).Name}>.");
        }

        if (fence is ITxFenceDeliveryProbe<TTxToken> probe)
        {
            AddFenceProbe(transaction, () => probe.IsDeliveringOrSeen(token));
        }

        await typed.WaitForTxAsync(token, timeout, cancellationToken).ConfigureAwait(false);
    }

    public async Task RefreshParticipantAsync(LiveFetchRefresh token, CancellationToken cancellationToken)
    {
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
            if (IsCurrent(_attachment) && _attachment!.IsTerminated)
            {
                _reconnectTerminated = true;
            }
        }

        using var hold = Hold();
        object? fence;
        TimeSpan timeout;
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
            if (_identityError is not null || _attachError is not null)
            {
                throw new InvalidOperationException(
                    $"The LiveSet table for {typeof(TRow).Name} has no source (the user is not known yet, or attaching failed: see Error).",
                    _identityError ?? _attachError);
            }

            fence = IsCurrent(_attachment) ? _attachment!.Created.Fence : null;
            timeout = _options.FenceTimeout;
        }

        if (fence is not ITxFence<LiveFetchRefresh> refreshFence)
        {
            throw new InvalidOperationException($"This table's source has no ITxFence<{nameof(LiveFetchRefresh)}>.");
        }

        await refreshFence.WaitForTxAsync(token, timeout, cancellationToken).ConfigureAwait(false);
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
            throw new InvalidOperationException($"The LiveSet table for {typeof(TRow).Name} is switching to another user's source; retry.");
        }

        if (attachment is null)
        {
            if (operations.Count > 0 && operations[0].Kind != LiveMutationKind.Insert)
            {
                throw new KeyNotFoundException($"No visible {typeof(TRow).Name} with key '{operations[0].Key}'.");
            }

            throw new InvalidOperationException(
                $"The LiveSet table for {typeof(TRow).Name} has no source (the user is not known yet, or attaching failed: see Error).",
                _identityError ?? _attachError);
        }

        var mutations = new List<TableMutation<TRow, TKey>>(operations.Count);
        var touchedKeys = new HashSet<TKey>(_keyComparer);
        var poisonedKeys = new HashSet<TKey>(_keyComparer);
        var syncedBaseByKey = new Dictionary<TKey, Optional<TRow>>(_keyComparer);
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
                    syncedBaseByKey[op.Key] = HasSyncedUpdateBaseUnderGate(attachment, op.Key, out var initBase)
                        ? Optional.Some(initBase)
                        : Optional<TRow>.None;
                }

                MutationKind internalKind;
                Optional<TRow> expectedPostImage = Optional<TRow>.None;
                (PropertyInfo Property, object? ExpectedValue)[]? expectedDiffs = null;
                switch (op.Kind)
                {
                    case LiveMutationKind.Insert:
                        if (!IsVisible(op.Row!))
                        {
                            throw new KeyNotFoundException($"The {typeof(TRow).Name} with key '{op.Key}' would not be visible to the current user.");
                        }

                        syncedBaseByKey[op.Key] = Optional<TRow>.None;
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

                        internalKind = MutationKind.Update;
                        break;

                    default:
                        if (!visibleBefore.HasValue)
                        {
                            throw new KeyNotFoundException($"No visible {typeof(TRow).Name} with key '{op.Key}'.");
                        }

                        syncedBaseByKey[op.Key] = Optional<TRow>.None;
                        internalKind = MutationKind.Delete;
                        break;
                }

                var entry = new TxEntry(transaction, op.Key, internalKind, op.Row, op.Change)
                {
                    OptimisticBefore = visibleBefore,
                    ExpectedPostImage = expectedPostImage,
                    ExpectedDiffs = expectedDiffs,
                };
                if (internalKind == MutationKind.Update && attachment.Rows.TryGetValue(op.Key, out var initOpSynced))
                {
                    entry.ExpectedMatchesInitialSynced = MatchesExpected(entry, initOpSynced);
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
                    if (finalPost.HasValue && syncedBaseByKey.TryGetValue(staged.Key, out var syncedBase) && syncedBase.HasValue && staged.OptimisticBefore.HasValue)
                    {
                        staged.FinalDiffs = ComputeFinalPropertyDiffs(syncedBase.Value, stagedEntries, staged.Key, finalPost.Value);
                    }

                    if (attachment.Rows.TryGetValue(staged.Key, out var initSynced))
                    {
                        staged.ExpectedMatchesInitialSynced = MatchesExpected(staged, initSynced);
                        staged.FinalMatchesInitialSynced = MatchesFinal(staged, initSynced);
                    }
                }
            }
        }

        var stagedPrincipal = _principal;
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
                // previous identity's rows as the new one (spec §4.4).
                throw new InvalidOperationException($"The LiveSet table for {typeof(TRow).Name} is switching to another user's source; retry.");
            }

            if (attachment is null)
            {
                throw kind == MutationKind.Insert
                    ? new InvalidOperationException(
                        $"The LiveSet table for {typeof(TRow).Name} has no source (the user is not known yet, or attaching failed: see Error).",
                        _identityError ?? _attachError)
                    : new KeyNotFoundException($"No visible {typeof(TRow).Name} with key '{key}'.");
            }

            var original = _items.Lookup(key);
            Optional<TRow> expectedPostImage = Optional<TRow>.None;
            switch (kind)
            {
                case MutationKind.Insert:
                    if (!IsVisible(row!))
                    {
                        throw new KeyNotFoundException($"The {typeof(TRow).Name} with key '{key}' would not be visible to the current user.");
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
            var expectedDiffs = kind == MutationKind.Update &&
                                original.HasValue &&
                                expectedPostImage.HasValue &&
                                HasSyncedUpdateBaseUnderGate(attachment, key, out var syncedBase)
                ? ComputePropertyDiffs(syncedBase, original.Value.Value, expectedPostImage.Value)
                : null;
            entry = new TxEntry(transaction, key, kind, row, change)
            {
                OptimisticBefore = original.HasValue ? Optional.Some(original.Value.Value) : Optional<TRow>.None,
                ExpectedPostImage = expectedPostImage,
                TransactionFinalPostImage = expectedPostImage,
                ExpectedDiffs = expectedDiffs,
                FinalDiffs = expectedDiffs,
                IsLastOpForTransactionOnKey = true,
            };
            if (kind == MutationKind.Update && attachment.Rows.TryGetValue(key, out var initSynced))
            {
                var matchesInit = MatchesExpected(entry, initSynced);
                entry.ExpectedMatchesInitialSynced = matchesInit;
                entry.FinalMatchesInitialSynced = matchesInit;
            }
            AddTransaction(entry);
            Recompute([key]);
            PublishPending();

            var modified = ComputeSafe(key, out _);
            context = new MutationContext<TRow, TKey>(
                transaction, key,
                original.HasValue ? original.Value.Value : default,
                modified.HasValue ? modified.Value : default,
                _services, _principal ?? Anonymous, attachment.Created.Fence, _options.FenceTimeout, _cts.Token)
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
            if (RemoveAllForTransaction(transaction, out var keys))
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
                // dropped by an identity switch or a rollback stays failed.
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
                // must still resolve. One queued by a rollback or an identity switch keeps that error.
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
            if (_byTransaction.ContainsKey(transaction))
            {
                _retiringTransactions.Add(transaction);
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

    private bool RemoveAllForTransaction(LiveTransaction transaction, out List<TKey> keys)
    {
        _retiringTransactions.Remove(transaction);
        _fenceProbes.Remove(transaction);
        if (!_byTransaction.Remove(transaction, out var entries))
        {
            keys = [];
            return false;
        }

        keys = new List<TKey>(entries.Count);
        foreach (var entry in entries)
        {
            keys.Add(entry.Key);
            if (_transactions.TryGetValue(entry.Key, out var list) && list.Remove(entry) && list.Count == 0)
            {
                _transactions.Remove(entry.Key);
            }
        }

        return true;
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
    /// Drops every transaction on an identity switch. The overlay is removed against the still-attached source (its
    /// synced rows stay until the switch replaces them) and only then are the tasks failed, before any attach: a handler
    /// that finishes during the switch finds its transaction already failed. Call under the scope's gate.
    /// </summary>
    private void FailAllTransactions()
    {
        var allKeys = _transactions.Keys.ToList();
        var allTxs = _byTransaction.Keys.ToList();
        _transactions.Clear();
        _byTransaction.Clear();
        _stagedBatchContexts.Clear();
        _retiringTransactions.Clear();
        _fenceProbes.Clear();
        PublishPending();
        foreach (var tx in allTxs)
        {
            (_failed ??= []).Add((tx, new LiveIdentityChangedException()));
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

        _pendingCount.Set(_byTransaction.Count);
        _pendingKeys.Set(new HashSet<TKey>(_transactions.Keys, _keyComparer));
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

        var startIndex = 0;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var entry = list[i];
            if (_retiringTransactions.Contains(entry.Transaction) || IsFenceSatisfiedUnderGate(entry.Transaction))
            {
                continue;
            }

            if (entry.EchoObserved)
            {
                // Synced has observed the post-image up through this entry: retire this entry and every earlier
                // entry in the stack so neither an earlier insert nor an earlier update overwrites the server row,
                // while remaining optimistic until the transactions complete (spec §6.4).
                optimistic = true;
                startIndex = i + 1;
                break;
            }
        }

        for (var i = startIndex; i < list.Count; i++)
        {
            var entry = list[i];
            if (_retiringTransactions.Contains(entry.Transaction) || IsFenceSatisfiedUnderGate(entry.Transaction))
            {
                continue;
            }

            switch (entry.Kind)
            {
                case MutationKind.Insert:
                    row = Optional.Some(entry.Row!);
                    optimistic = true;
                    break;
                case MutationKind.Update:
                    if (row.HasValue)
                    {
                        TRow changed;
                        try
                        {
                            changed = entry.Change!(row.Value);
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

                        row = Optional.Some(changed);
                        optimistic = true;
                    }

                    break;
                default:
                    row = Optional<TRow>.None;
                    optimistic = true;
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
        _options.VisibleWhen is not { } predicate || (_principal is { } user && predicate(user, row));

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
        // neither skip the other nor escape into the shared source's delivery.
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

    /// <summary>Re-evaluates the attachment later, off the current (possibly source-delivery) call stack.</summary>
    private void QueueAttachmentCheck()
    {
        if (_attachmentCheckQueued)
        {
            return;
        }

        _attachmentCheckQueued = true;
        ThreadPool.QueueUserWorkItem(static table =>
        {
            using (table._scope.Enter())
            {
                table._attachmentCheckQueued = false;
            }

            table.UpdateAttachment();
        }, this, preferLocal: false);
    }

    // ---- identity and attachment --------------------------------------------------------------------------------

    private IObservable<T> Held<T>(Func<IObservable<T>> source) =>
        Observable.Create<T>(observer =>
        {
            var hold = Hold();
            try
            {
                return new CompositeDisposable(source().Subscribe(new GuardedObserver<T>(observer, ReportLocalError)), hold);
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

            UpdateAttachment();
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
        if (!factory.IsUserDependent && _options.VisibleWhen is null)
        {
            // A fixed source with no visibility rule doesn't need to wait for the user.
            LiveSourceRef? source = null;
            Exception? failure = null;
            try
            {
                source = factory.Resolve(Anonymous);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            using (_scope.Enter())
            {
                _resolved ??= source;
                _identityError ??= failure;
                PublishStatus();
            }
        }

        // OnUser never throws, so a misbehaving identity stream can't take this table (or its other observers) down.
        _identitySubscription.Disposable = _identity.User.Subscribe(OnUser, OnIdentityError);
    }

    /// <summary>
    /// The identity stream faulted: no later sign-out or switch will arrive, so fail closed like a principal that can't be
    /// resolved. The rows are detached, pending transactions fail, and the fault is the table's <see cref="Error"/>. A
    /// fixed source with no visibility rule never depends on the user (see <see cref="Initialize"/>), so it carries on.
    /// </summary>
    private void OnIdentityError(Exception error)
    {
        if (!_registration.Factory.IsUserDependent && _options.VisibleWhen is null)
        {
            return;
        }

        using (_scope.Enter())
        {
            if (_life != TableLife.Live)
            {
                return;
            }

            var previous = _resolved;
            _resolved = null;
            _identityError = error;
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

        DrainMultiTableAborts();
        UpdateAttachment();
    }

    private void OnUser(ClaimsPrincipal user)
    {
        LiveSourceRef? resolved = null;
        Exception? failure = null;
        try
        {
            resolved = _registration.Factory.Resolve(user);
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

            var previous = _resolved;
            var switching = previous is not null && !previous.Equals(resolved);
            if (switching && resolved is not null)
            {
                // Different source: no optimistic change survives into another identity's view (spec §4.4). Dropped while
                // the previous principal still applies, so its visible rows stay up until the switch below reconciles
                // them to the new source in one diff.
                FailAllTransactions();
            }

            if (!Equals(previous, resolved))
            {
                _attachError = null;
            }

            _principal = user;
            _resolved = resolved;
            _identityError = failure;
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
                // Already attached to this user's source (a token refresh, or a switch that swung back before an
                // in-flight Create finished): reconcile visibility and any deferred changes now.
                _deferredRecompute = false;
                RecomputeAll();
            }

            PublishStatus();
        }

        DrainMultiTableAborts();
        UpdateAttachment();
    }

    /// <summary>
    /// Attaches to the source the table should read now, or detaches. Never called under the scope's gate and never
    /// throws: an attach failure detaches the previous source (fail closed) and surfaces as <see cref="Error"/>.
    /// </summary>
    private void UpdateAttachment()
    {
        while (true)
        {
            LiveSourceRef? desired;
            Attachment? previous;
            LiveSeed<TRow>? seed = null;
            using (_scope.Enter())
            {
                if (_switch != AttachmentSwitch.Idle)
                {
                    _switch = AttachmentSwitch.Again;
                    return;
                }

                desired = _life == TableLife.Live && WantsAttachment() ? _resolved : null;
                previous = _attachment;
                var forceReconnect = _reconnectTerminated && previous is { IsTerminated: true };
                _reconnectTerminated = false;
                if (!forceReconnect && Equals(desired, previous?.Source))
                {
                    if (_deferredRecompute)
                    {
                        // The switch ended back on the attached source: publish what arrived meanwhile.
                        _deferredRecompute = false;
                        RecomputeAll();
                    }

                    break;
                }

                _switch = AttachmentSwitch.Running;
                PublishStatus();
                if (desired is not null && !_everAttached)
                {
                    _everAttached = true;
                    seed = _pendingSeed is { } s && string.Equals(s.SourceKey, desired.Key, StringComparison.Ordinal) ? s : null;
                    _pendingSeed = null;
                }
            }

            Attachment? next = null;
            Exception? attachError = null;
            if (desired is not null)
            {
                try
                {
                    next = Attach(desired, seed);
                }
                catch (Exception ex)
                {
                    attachError = ex;
                }
            }

            Attachment? extraDispose = null;
            var stale = false;
            using (_scope.Enter())
            {
                var nowDesired = _life == TableLife.Live && WantsAttachment() ? _resolved : null;
                if (desired is not null && nowDesired is not null && !Equals(desired, nowDesired))
                {
                    // Another user became current while attaching (whether Attach returned a source or threw):
                    // never install or fail-close for an abandoned principal. Keep the previous attachment until the
                    // loop attaches whoever is wanted now (no empty flash).
                    stale = true;
                    _switch = AttachmentSwitch.Again;
                }
                else if (desired is not null && nowDesired is null)
                {
                    // Disposed, released by its last holder, or failed closed (_resolved == null) while attaching:
                    // detach previous and discard next without surfacing the abandoned attach's error.
                    extraDispose = next;
                    _attachment = null;
                    _attachError = null;
                    _deferredRecompute = false;
                    RecomputeAll();
                    PublishStatus();
                }
                else
                {
                    _attachment = next;
                    _attachError = attachError;
                    if (next is not null)
                    {
                        _localError = null;
                    }

                    _deferredRecompute = false;
                    RecomputeAll();
                    PublishStatus();
                }
            }

            try
            {
                extraDispose?.Dispose();
            }
            catch (Exception)
            {
                // Releasing an overtaken candidate must not skip releasing previous.
            }

            try
            {
                (stale ? next : previous)?.Dispose();
            }
            catch (Exception)
            {
                // Releasing the previous source must not leave the table mid-switch.
            }

            using (_scope.Enter())
            {
                var again = _switch == AttachmentSwitch.Again;
                _switch = AttachmentSwitch.Idle;

                // A status change of the new source may have landed while the switch was still running.
                PublishStatus();
                if (!again)
                {
                    break;
                }
            }
        }

        DrainMultiTableAborts();
        TryTearDown();
    }

    /// <summary>
    /// Whether the table should be attached: while observed or while a transaction is pending, and for a local source
    /// for the rest of the scope once first attached. A local table's rows belong to the scope anyway, and detaching an
    /// unobserved one after each mutation would copy every row back in on the next (O(rows) per write).
    /// </summary>
    private bool WantsAttachment() =>
        _holders > 0 || _byTransaction.Count > 0 || (_everAttached && _registration.Factory is LocalLiveSource<TRow, TKey>);

    /// <summary>
    /// Creates the source for <paramref name="source"/> and subscribes to it. The table owns it: detaching disposes it.
    /// Sharing between scopes, if any, is the source's own (the Electric client shares one stream per shape).
    /// </summary>
    private Attachment Attach(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        var usableSeed = seed is not null && string.Equals(seed.SourceKey, source.Key, StringComparison.Ordinal) ? seed : null;
        var created = _registration.Factory.Create(source, usableSeed);
        var attachment = new Attachment(this, source, created, usableSeed);
        try
        {
            attachment.Start();
        }
        catch
        {
            attachment.Dispose();
            throw;
        }

        return attachment;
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
                    ObserveUpstreamEcho(attachment, key);
                }

                if (!IsCurrent(attachment))
                {
                    // Outgoing attachment: the principal (and so VisibleWhen) is already the next user's, while these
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

            if (_multiTableAborts is { Count: > 0 })
            {
                _scope.Defer(DrainMultiTableAborts);
            }
        }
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
        ClaimsPrincipal? user;
        using (_scope.Enter())
        {
            attachment = IsCurrent(_attachment) ? _attachment : null;
            user = _principal;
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
            if (user is null)
            {
                return null;
            }

            // Only visible rows, and no resume token: the seed would otherwise carry hidden rows (spec §8.3).
            return new LiveSeed<TRow>(attachment.Source.Key, null, [.. seed.Rows.Where(r => predicate(user, r.Row))]);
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
                // The user isn't known yet: keep the seed for the first attach (used only if the keys match), but don't
                // claim it was used. The caller may offer it again once the principal resolves.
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
            FlushFailures();
        }

        DrainMultiTableAborts();
        _identitySubscription.Dispose();
        try
        {
            _cts.Cancel();
        }
        catch (AggregateException)
        {
            // A handler's cancellation callback threw; disposal goes on.
        }

        // Detaches, unless another thread is mid-switch: that thread then detaches and finishes the teardown.
        UpdateAttachment();

        // _cts is not disposed: in-flight handlers may still read or register on its (cancelled) token.
    }

    /// <summary>Disposes the caches and status streams once disposed and fully detached.</summary>
    private void TryTearDown()
    {
        using (_scope.Enter())
        {
            if (_life != TableLife.Disposed || _switch != AttachmentSwitch.Idle || _attachment is not null)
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

        public bool IsLastOpForTransactionOnKey { get; set; }

        public bool ExpectedMatchesInitialSynced { get; set; }

        public bool FinalMatchesInitialSynced { get; set; }

        public bool EchoObserved { get; set; }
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
            if (_retiringTransactions.Contains(entry.Transaction) || IsFenceSatisfiedUnderGate(entry.Transaction))
            {
                continue;
            }

            if (entry.EchoObserved)
            {
                break;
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
        TRow finalAfter)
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
                        if (op.Kind == MutationKind.Update &&
                            _keyComparer.Equals(op.Key, key) &&
                            op.ExpectedDiffs is { Length: > 0 } opDiffs &&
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
            }

            return;
        }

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

            var triggeredExpected = !candidate.ExpectedMatchesInitialSynced && matchesExpected;
            var triggeredFinal = !candidate.FinalMatchesInitialSynced && matchesFinal;

            if (triggeredExpected || triggeredFinal)
            {
                candidate.EchoObserved = true;
                if (triggeredFinal)
                {
                    for (var k = i + 1; k < list.Count; k++)
                    {
                        if (ReferenceEquals(list[k].Transaction, candidate.Transaction))
                        {
                            list[k].EchoObserved = true;
                        }
                    }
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
    private sealed class Attachment(LiveTable<TRow, TKey> table, LiveSourceRef source, LiveSource<TRow, TKey> created, LiveSeed<TRow>? seed) : IDisposable
    {
        private IDisposable? _subscription;
        private int _disposed;

        public LiveSourceRef Source { get; } = source;

        public LiveSource<TRow, TKey> Created { get; } = created;

        /// <summary>The source's rows (guarded by the scope's gate).</summary>
        public Dictionary<TKey, TRow> Rows { get; } = seed is null
            ? new(table._keyComparer)
            : seed.Rows.Select(r => r.Row).DistinctBy(table._options.KeySelector, table._keyComparer).ToDictionary(table._options.KeySelector, table._keyComparer);

        public bool IsSynced { get; private set; }

        public Exception? Error { get; private set; }

        /// <summary>The source errored or completed: the rows are no longer kept current. A refresh reconnects.</summary>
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

                foreach (var (key, row) in next)
                {
                    if (!Rows.TryGetValue(key, out var current) || !comparer.Equals(current, row))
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

                Rows.Clear();
                foreach (var (key, row) in next)
                {
                    Rows[key] = row;
                }
            }
            else
            {
                foreach (var row in batch.Upserts)
                {
                    var key = keySelector(row);
                    if (!Rows.TryGetValue(key, out var current) || !comparer.Equals(current, row))
                    {
                        Rows[key] = row;
                        changed.Add(key);
                    }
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
