using System.Diagnostics;
using System.Globalization;
using System.Reactive.Disposables;
using System.Reflection;
using System.Reactive.Linq;
using System.Security.Claims;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

internal interface ILiveSubsetTable<TRow, TKey> : ILiveTable<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    LiveScope Scope { get; }

    LiveSyncMode SyncMode { get; }

    LiveSubsetOptions SubsetOptions { get; }

    IEqualityComparer<TRow> RowComparer { get; }

    Func<TRow, TKey> KeySelector { get; }

    LiveColumnResolver<TRow> ColumnResolver { get; }

    string? KeyColumn { get; }

    string? EqualityKeyColumn { get; }

    bool HasRegisteredIndexes { get; }

    IReadOnlyList<IRegisteredTableIndex<TRow, TKey>> GetRegisteredIndexes(string columnName);

    bool HasClientVisibilityFilter { get; }

    bool IsEagerSyncedUnderGate { get; }

    int ActiveOverlayKeyCountUnderGate { get; }

    IDisposable SubscribeOverlayKeyCountUnderGate(Action<int> onChanged);

    IReadOnlySet<TKey>? GetSubsetRetainedKeysUnderGate(LiveSubset subset);

    IDisposable HoldTable();

    IDisposable SubscribeEffectiveRowsUnderGate(IObserver<IChangeSet<TRow, TKey>> observer);

    IDisposable AcquireSubsetUnderGate(
        LiveSubset subset,
        Action onLoaded,
        Action<Exception> onError,
        out bool alreadyLoaded);
}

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
/// Switching sources (<see cref="ILiveSourceFactory{TRow, TKey}.Create"/>, subscribing, and publishing the single row
/// diff) runs inside the gate; detached sources are disposed after the gate section exits. Each switch takes a
/// generation, so a create overtaken re-entrantly by a newer switch is disposed after leaving the gate instead of
/// installed.
/// </para>
/// <para>
/// Failure isolation: a source may deliver to many scopes (the Electric client shares one stream per shape), so nothing
/// this table runs (its subscribers, update lambdas, <c>VisibleWhen</c>, the comparer) may throw back into the source's
/// delivery. Subscriber and predicate
/// failures surface as this table's <see cref="Error"/>; a throwing update lambda fails its own transaction. Context
/// failures fail closed: no source, no rows, pending transactions failed.
/// </para>
/// </remarks>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
internal sealed class LiveTable<TRow, TKey> : ILiveTable<TRow, TKey>, ILiveSubsetTable<TRow, TKey>, ILiveTableSeeding<TRow>, ILiveTableBatchTarget<TRow, TKey>, ILiveScopedTable, IDisposable
    where TRow : notnull
    where TKey : notnull
{
    public string? Name => _options.TableName;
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
    private readonly Dictionary<LiveTransaction, HashSet<TKey>> _pendingStagedKeys = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<LiveTransaction> _retiringTransactions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LiveTransaction, List<Func<bool>>> _fenceProbes = new(ReferenceEqualityComparer.Instance);
    private readonly long _participantOrderId = LiveSequence.Next();
    private readonly CancellationTokenSource _cts = new();
    private readonly SingleAssignmentDisposable _contextSubscription = new();
    private readonly List<TableSubsetLease> _subsetLeases = [];
    private readonly List<Action<int>> _overlayCountListeners = [];
    private LiveColumnResolver<TRow>? _columnResolver;
    private string? _keyColumn;
    private bool _keyColumnResolved;
    private string? _equalityKeyColumn;
    private bool _equalityKeyColumnResolved;
    private Dictionary<string, List<IRegisteredTableIndex<TRow, TKey>>>? _registeredIndexesByColumn;
    private bool _registeredIndexesResolved;
    private int _lastNotifiedOverlayCount;
    private bool _notifyingOverlayCount;

    private int _transactionCount;
    private int _holders;
    private bool _initialized;
    private TableLife _life;

    // The newest switch's generation. A create whose generation is overtaken re-entrantly is disposed instead of installed.
    private long _attachGeneration;
    private int _reconcilingDepth;
    private int _attachingDepth;
    private int _switchingContextDepth;
    private enum QueuedAttachmentCheck
    {
        None,
        DetachOnly,
        Full,
    }

    private bool _needsRecompute;
    private QueuedAttachmentCheck _queuedAttachmentCheck;
    private TaskCompletionSource? _deferredAttachDone;
    private readonly TaskCompletionSource _contextReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A disposed table tears down its caches once detached after leaving the gate.</summary>
    private enum TableLife
    {
        Live,
        Disposed,
        TornDown,
    }
    private int _recomputeDepth;
    private bool _recomputeDirty;
    private bool _pendingDirty;
    private List<(LiveTransaction Transaction, Exception Error)>? _failed;
    private List<LiveTransaction>? _completed;
    private List<(LiveTransaction Transaction, Exception Error)>? _multiTableAborts;
    private LiveContext? _context;
    private LiveSourceRef? _resolved;
    private Attachment? _attachment;
    private LiveSeed<TRow>? _pendingSeed;
    private bool _everAttached;
    private Exception? _contextError;

    // The newest context applied, and whether the context stream has faulted (it never recovers).
    private long _contextSequence;
    private long _contextApplyTicket;
    private bool _contextFaulted;
    private Exception? _attachError;
    private Exception? _localError;
    private bool _reconnectTerminated;
    private List<(Attachment Attachment, TaskCompletionSource<Exception?> Done)>? _endedWaits;

    // What the log and messages call this table and its operations (one string each per table type).
    private static readonly string Label = $"ILiveTable<{typeof(TRow).Name}, {typeof(TKey).Name}>";

    private string DebuggerDisplay =>
        $"{Label}{(Name is { } name ? $" '{name}'" : "")}: {(IsSynced ? "synced" : "not synced")}, {PendingCount.ToString(CultureInfo.InvariantCulture)} pending" +
        (Error is { } error ? $", {error.GetType().Name}: {error.Message}" : "");

    private static readonly string InsertOperation = Label + ".Insert(...)";
    private static readonly string UpdateOperation = Label + ".Update(...)";
    private static readonly string DeleteOperation = Label + ".Delete(...)";
    private static readonly string BatchOperation = Label + ".Batch(...)";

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

    /// <summary>The scope's gate (tests &amp; indexes).</summary>
    public LiveScope Scope => _scope;

    public LiveSyncMode SyncMode => _options.SyncMode;

    public LiveSubsetOptions SubsetOptions => _subsetOptions ??= _options.GetReportingSubsetOptions(_scope.Log, Label);

    private LiveSubsetOptions? _subsetOptions;

    public IEqualityComparer<TRow> RowComparer => _options.Comparer;

    Func<TRow, TKey> ILiveSubsetTable<TRow, TKey>.KeySelector => _options.KeySelector;

    public LiveColumnResolver<TRow> ColumnResolver =>
        _columnResolver ??= _options.GetColumnResolver(_registration.Factory.RowTypeInfo);

    string? ILiveSubsetTable<TRow, TKey>.KeyColumn
    {
        get
        {
            if (!_keyColumnResolved)
            {
                _keyColumn = _options.GetKeyColumn(_registration.Factory.RowTypeInfo);
                _keyColumnResolved = true;
            }

            return _keyColumn;
        }
    }

    string? ILiveSubsetTable<TRow, TKey>.EqualityKeyColumn
    {
        get
        {
            if (!_equalityKeyColumnResolved)
            {
                _equalityKeyColumn = _options.GetEqualityKeyColumn(_registration.Factory.RowTypeInfo);
                _equalityKeyColumnResolved = true;
            }

            return _equalityKeyColumn;
        }
    }

    bool ILiveSubsetTable<TRow, TKey>.HasRegisteredIndexes =>
        _options.RegisteredIndexes is { Count: > 0 };

    internal IReadOnlyList<IRegisteredTableIndex<TRow, TKey>> RegisteredIndexes =>
        _options.RegisteredIndexes ?? [];

    IReadOnlyList<IRegisteredTableIndex<TRow, TKey>> ILiveSubsetTable<TRow, TKey>.GetRegisteredIndexes(string columnName)
    {
        if (_options.RegisteredIndexes is not { Count: > 0 } registered)
        {
            return [];
        }

        if (!_registeredIndexesResolved)
        {
            var resolver = ColumnResolver;
            var map = new Dictionary<string, List<IRegisteredTableIndex<TRow, TKey>>>(registered.Count, StringComparer.Ordinal);
            for (var i = 0; i < registered.Count; i++)
            {
                var item = registered[i];
                if (item.SupportsAutomaticRouting)
                {
                    var col = resolver.ResolveProperty(item.Property);
                    if (!map.TryGetValue(col, out var list))
                    {
                        list = [];
                        map.Add(col, list);
                    }

                    list.Add(item);
                }
            }

            _registeredIndexesByColumn = map;
            _registeredIndexesResolved = true;
        }

        return _registeredIndexesByColumn is not null && _registeredIndexesByColumn.TryGetValue(columnName, out var found)
            ? found
            : [];
    }

    bool ILiveSubsetTable<TRow, TKey>.HasClientVisibilityFilter => _options.VisibleWhen is not null;

    bool ILiveSubsetTable<TRow, TKey>.IsEagerSyncedUnderGate =>
        IsCurrent(_attachment) && _attachment!.IsEagerSynced;

    int ILiveSubsetTable<TRow, TKey>.ActiveOverlayKeyCountUnderGate => _transactions.Count;

    IDisposable ILiveSubsetTable<TRow, TKey>.SubscribeOverlayKeyCountUnderGate(Action<int> onChanged)
    {
        _overlayCountListeners.Add(onChanged);
        return Disposable.Create(() =>
        {
            using (_scope.Enter())
            {
                _overlayCountListeners.Remove(onChanged);
            }
        });
    }

    IReadOnlySet<TKey>? ILiveSubsetTable<TRow, TKey>.GetSubsetRetainedKeysUnderGate(LiveSubset subset) =>
        IsCurrent(_attachment) && _attachment!.ActiveSubsets.TryGetValue(subset, out var entry) && entry.HasLoaded
            ? entry.RetainedKeys
            : null;

    IDisposable ILiveSubsetTable<TRow, TKey>.HoldTable() => Hold();

    IDisposable ILiveSubsetTable<TRow, TKey>.SubscribeEffectiveRowsUnderGate(IObserver<IChangeSet<TRow, TKey>> observer) =>
        _rows.Connect().DistinctRecords(_options.Comparer).Subscribe(new GuardedObserver<IChangeSet<TRow, TKey>>(observer, ReportLocalError));

    /// <summary>The context this table last accepted, or <see langword="null"/> before the first.</summary>
    internal LiveContext? CurrentContext
    {
        get
        {
            using (_scope.Enter())
            {
                return _context;
            }
        }
    }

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

    private void PublishStatus()
    {
        if (_life == TableLife.TornDown)
        {
            return;
        }

        var attachment = IsCurrent(_attachment) ? _attachment : null;
        _isSynced.Set(attachment is not null && attachment.IsSynced);
        var error = _contextError ?? _attachError ?? attachment?.Error ?? _localError;
        if (_error.Set(error) && error is not null)
        {
            LiveSetLog.TableFailed(_scope.Log, Name is null ? Label : $"{Label} '{Name}'", error);
        }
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

            if (IsCurrent(_attachment))
            {
                return _rows.Lookup(key);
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

            if (IsCurrent(_attachment))
            {
                return [.. _rows.Items];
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
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
        }

        var transaction = NewTransaction(BatchOperation);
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
                context = StageCoreUnderGate(transaction, operations, publishNow: true, out _, out _, batchCts.Token);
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

    public IDisposable HoldParticipant() => Hold();

    public IReadOnlyList<TableMutation<TRow, TKey>> StageParticipantUnderGate(
        LiveTransaction transaction,
        IReadOnlyList<StagedOp<TRow, TKey>> operations,
        CancellationToken cancellationToken,
        out LiveContext? context)
    {
        if (operations.Count == 0)
        {
            context = _context;
            return [];
        }

        var batchContext = StageCoreUnderGate(transaction, operations, publishNow: false, out context, out var touchedKeys, cancellationToken);
        if (transaction.State != LiveTransactionState.Failed && !cancellationToken.IsCancellationRequested)
        {
            _stagedBatchContexts[transaction] = batchContext;
            if (touchedKeys.Count > 0)
            {
                _pendingStagedKeys[transaction] = touchedKeys;
            }
        }

        return batchContext.Mutations;
    }

    public void PublishStagedParticipantUnderGate(LiveTransaction transaction)
    {
        if (_pendingStagedKeys.Remove(transaction, out var touchedKeys) && touchedKeys.Count > 0)
        {
            NotifyOverlayKeyCountIfWidenedUnderGate();
            Recompute(touchedKeys);
            PublishPending();
        }
    }

    public void DiscardUnpublishedParticipantUnderGate(LiveTransaction transaction)
    {
        _stagedBatchContexts.Remove(transaction);
        _pendingStagedKeys.Remove(transaction, out var discardedKeys);
        if (RemoveAllForTransaction(transaction, out _, out var earliestRemovedByKey))
        {
            foreach (var (key, earliestOrder) in earliestRemovedByKey)
            {
                RefreshOverlayExpectationsUnderGate(key, earliestOrder);
            }
        }

        if (discardedKeys is { Count: > 0 })
        {
            Recompute(discardedKeys);
            PublishPending();
        }
    }

    public void DrainParticipantAborts() => DrainMultiTableAborts();

    public void UpdateAttachmentParticipant() => UpdateAttachment(detachOnly: true);

    public void CompleteParticipant(LiveTransaction transaction) =>
        CompleteTransaction(transaction, finishTransaction: false);

    public void CompleteParticipantUnderGate(LiveTransaction transaction) =>
        CompleteTransactionUnderGate(transaction, finishTransaction: false);

    public void RollBackParticipant(LiveTransaction transaction, Exception error) =>
        FailTransaction(transaction, error, finishTransaction: false);

    public void RollBackParticipantUnderGate(LiveTransaction transaction, Exception error) =>
        FailTransactionUnderGate(transaction, error, finishTransaction: false);

    public void ClearIntraGroupSupersedingDeletesUnderGate(HashSet<LiveTransaction> mergedTransactions)
    {
        var touchedKeys = new HashSet<TKey>(_keyComparer);
        foreach (var tx in mergedTransactions)
        {
            if (!_byTransaction.TryGetValue(tx, out var entries))
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (entry.Kind != MutationKind.Delete || !entry.SupersedesPendingInsert)
                {
                    continue;
                }

                if (!_transactions.TryGetValue(entry.Key, out var list))
                {
                    continue;
                }

                var hasExternalPendingInsert = false;
                for (var i = 0; i < list.Count; i++)
                {
                    var candidate = list[i];
                    if (ReferenceEquals(candidate, entry))
                    {
                        break;
                    }

                    if (!candidate.IsCompletedOverlay &&
                        candidate.Kind == MutationKind.Insert &&
                        !mergedTransactions.Contains(candidate.Transaction))
                    {
                        hasExternalPendingInsert = true;
                        break;
                    }
                }

                if (!hasExternalPendingInsert)
                {
                    entry.SupersedesPendingInsert = false;
                    touchedKeys.Add(entry.Key);
                }
            }
        }

        foreach (var key in touchedKeys)
        {
            PruneCompletedOverlays(key);
        }
    }

    public Task PersistParticipantDefaultAsync(LiveTransaction transaction, CancellationToken cancellationToken) =>
        PersistParticipantDefaultAsync(transaction, [transaction], cancellationToken);

    public Task PersistParticipantDefaultAsync(
        LiveTransaction umbrellaTransaction,
        IReadOnlyList<LiveTransaction> transactions,
        CancellationToken cancellationToken)
    {
        var context = BuildCombinedStagedBatchContext(umbrellaTransaction, transactions, cancellationToken);
        return context is null ? Task.CompletedTask : RunDefaultBatchPersistenceAsync(context, cancellationToken);
    }

    public Task<ILocalPreparedBatch?> PrepareLocalParticipantAsync(LiveTransaction transaction, CancellationToken cancellationToken) =>
        PrepareLocalParticipantAsync(transaction, [transaction], cancellationToken);

    public Task<ILocalPreparedBatch?> PrepareLocalParticipantAsync(
        LiveTransaction umbrellaTransaction,
        IReadOnlyList<LiveTransaction> transactions,
        CancellationToken cancellationToken)
    {
        var context = BuildCombinedStagedBatchContext(umbrellaTransaction, transactions, cancellationToken);
        if (context is null || context.Mutations.Count == 0 || !_options.IsBuiltInLocalPersistence)
        {
            return Task.FromResult<ILocalPreparedBatch?>(null);
        }

        var localSource = (LocalLiveSource<TRow, TKey>)_registration.Factory;
        return WrapPreparedAsync(
            localSource,
            context.Mutations,
            () =>
            {
                for (var i = 0; i < transactions.Count; i++)
                {
                    BeginLocalHandoff(transactions[i]);
                }
            },
            cancellationToken);

        static async Task<ILocalPreparedBatch?> WrapPreparedAsync(
            LocalLiveSource<TRow, TKey> src,
            IReadOnlyList<TableMutation<TRow, TKey>> mutations,
            Action beforePublish,
            CancellationToken ct) =>
            await src.PrepareBatchAsync(mutations, beforePublish, ct).ConfigureAwait(false);
    }

    private BatchMutationContext<TRow, TKey>? BuildCombinedStagedBatchContext(
        LiveTransaction umbrellaTransaction,
        IReadOnlyList<LiveTransaction> transactions,
        CancellationToken cancellationToken)
    {
        using (_scope.Enter())
        {
            if (transactions.Count == 1)
            {
                return _stagedBatchContexts.TryGetValue(transactions[0], out var single) ? single : null;
            }

            List<TableMutation<TRow, TKey>>? allMutations = null;
            BatchMutationContext<TRow, TKey>? first = null;
            for (var i = 0; i < transactions.Count; i++)
            {
                if (_stagedBatchContexts.TryGetValue(transactions[i], out var step) && step.Mutations.Count > 0)
                {
                    first ??= step;
                    (allMutations ??= []).AddRange(step.Mutations);
                }
            }

            if (first is null || allMutations is null)
            {
                return null;
            }

            var fence = IsCurrent(_attachment) ? _attachment!.Created.Fence : first.Fence;
            return new BatchMutationContext<TRow, TKey>(
                umbrellaTransaction,
                allMutations,
                _services,
                first.User,
                fence,
                _options.FenceTimeout,
                cancellationToken)
            {
                Context = first.Context,
                AllTransactions = transactions,
                BeforeLocalPublish = () =>
                {
                    for (var i = 0; i < transactions.Count; i++)
                    {
                        BeginLocalHandoff(transactions[i]);
                    }
                },
                RegisterFenceProbe = p =>
                {
                    for (var i = 0; i < transactions.Count; i++)
                    {
                        AddFenceProbe(transactions[i], p);
                    }
                },
                Participant = this,
            };
        }
    }

    public Task WaitForFenceAsync<TTxToken>(LiveTransaction transaction, TTxToken token, CancellationToken cancellationToken) =>
        WaitForTokenAsync([transaction], token, cancellationToken);

    public Task WaitForFenceAsync<TTxToken>(IReadOnlyList<LiveTransaction> transactions, TTxToken token, CancellationToken cancellationToken) =>
        WaitForTokenAsync(transactions, token, cancellationToken);

    /// <summary>A fence wait with no transaction (a connector's explicit refresh).</summary>
    internal Task WaitForTokenAsync<TTxToken>(TTxToken token, CancellationToken cancellationToken) =>
        WaitForTokenAsync(transactions: null, token, cancellationToken);

    /// <summary>
    /// Waits for <paramref name="token"/> on the current source. A source that has already terminated is attached again,
    /// once: if that fresh source also fails, the wait fails and is not retried (spec §5).
    /// </summary>
    private async Task WaitForTokenAsync<TTxToken>(IReadOnlyList<LiveTransaction>? transactions, TTxToken token, CancellationToken cancellationToken)
    {
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
            if (IsCurrent(_attachment) && _attachment!.IsTerminated)
            {
                // One reconnect for this wait. The fresh source is created by the hold below.
                _reconnectTerminated = true;
            }
        }

        using var hold = Hold();
        Attachment? attachment;
        object? fence;
        TimeSpan timeout;
        while (true)
        {
            Task? waiting = null;
            using (_scope.Enter())
            {
                ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
                attachment = IsCurrent(_attachment) ? _attachment : null;
                if (!_contextReady.Task.IsCompleted)
                {
                    waiting = _contextReady.Task;
                }
                else if (_queuedAttachmentCheck != QueuedAttachmentCheck.None
                         && (attachment is null || (attachment is { IsTerminated: true } && _reconnectTerminated)))
                {
                    waiting = (_deferredAttachDone ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                else
                {
                    if (attachment is { IsTerminated: true })
                    {
                        // The one reconnect already happened (or the source died as it attached). Do not try again.
                        throw _attachError ?? attachment.Error ?? new InvalidOperationException(
                            $"The LiveSet table for {typeof(TRow).Name} source ended before the fence token was delivered.");
                    }

                    if (attachment is null)
                    {
                        throw _contextError ?? _attachError ?? new InvalidOperationException(
                            $"The LiveSet table for {typeof(TRow).Name} has no source (the context is not known yet, or attaching failed: see Error).");
                    }

                    fence = attachment.Created.Fence;
                    timeout = _options.FenceTimeout;
                    break;
                }
            }

            await waiting.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var typed = TxFence.Resolve(fence, token, Label);
        if (transactions is { Count: > 0 } && typed.IsDeliveringOrSeen is { } check)
        {
            for (var i = 0; i < transactions.Count; i++)
            {
                AddFenceProbe(transactions[i], check);
            }
        }

        var wait = typed.WaitAsync(timeout, cancellationToken);
        var ended = ArmTermination(attachment);
        _ = await Task.WhenAny(wait, ended).ConfigureAwait(false);
        bool sourceEnded;
        bool disposed;
        using (_scope.Enter())
        {
            disposed = _life != TableLife.Live;
            sourceEnded = disposed
                || attachment.IsTerminated
                || attachment.IsDisposed
                || !ReferenceEquals(_attachment, attachment)
                || ended.IsCompleted;
            if (!ended.IsCompleted && (!sourceEnded || (wait.IsCanceled && cancellationToken.IsCancellationRequested)))
            {
                DisarmTerminationUnderGate(attachment, ended);
            }
        }

        if (wait.IsCanceled && cancellationToken.IsCancellationRequested)
        {
            await wait.ConfigureAwait(false);
            return;
        }

        if (!sourceEnded && wait.IsCompleted)
        {
            await wait.ConfigureAwait(false);
            return;
        }

        Observe(wait);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);

        var error = ended.IsCompleted ? await ended.ConfigureAwait(false) : attachment.Error;
        throw error ?? new InvalidOperationException(
            $"The LiveSet table for {typeof(TRow).Name} source ended before the fence token was delivered.");
    }

    /// <summary>
    /// Resolves the current source's fence (attaching or reconnecting once if terminated), runs <paramref name="collectOutsideGate"/>
    /// outside the scope's gate so user staging callbacks hold no internal locks, registers a per-entry delivery probe for
    /// <paramref name="transaction"/>, runs <paramref name="deliver"/> outside the scope's gate while holding the attachment,
    /// and drains the scope's gate before returning so any posted batch is already applied.
    /// </summary>
    internal TResult? ExecuteDirectSourceWrite<TTarget, TBatch, TResult>(
        LiveTransaction? transaction,
        LiveContext? originContext,
        Optional<TKey> contextKey,
        Func<object?, TTarget> resolveTarget,
        Func<TTarget, (TBatch Batch, HashSet<TKey> TouchedKeys, HashSet<TKey> UpsertedKeys)?> collectOutsideGate,
        Func<TTarget, TBatch, Func<bool>> prepareDelivery,
        Func<TTarget, TBatch, TResult?> deliver) =>
        ExecuteDirectSourceWrite(
            transaction is null ? null : [transaction],
            originContext,
            contextKey,
            resolveTarget,
            collectOutsideGate,
            prepareDelivery,
            deliver);

    internal TResult? ExecuteDirectSourceWrite<TTarget, TBatch, TResult>(
        IReadOnlyList<LiveTransaction>? transactions,
        LiveContext? originContext,
        Optional<TKey> contextKey,
        Func<object?, TTarget> resolveTarget,
        Func<TTarget, (TBatch Batch, HashSet<TKey> TouchedKeys, HashSet<TKey> UpsertedKeys)?> collectOutsideGate,
        Func<TTarget, TBatch, Func<bool>> prepareDelivery,
        Func<TTarget, TBatch, TResult?> deliver)
    {
        if (transactions is { Count: > 0 })
        {
            for (var i = 0; i < transactions.Count; i++)
            {
                if (transactions[i].State == LiveTransactionState.Failed)
                {
                    throw transactions[i].AbortError ?? new LiveContextChangedException();
                }
            }
        }

        using (_scope.Enter())
        {
            ValidateDirectWriteStateUnderGate(transactions, originContext);
            if (IsCurrent(_attachment) && _attachment!.IsTerminated)
            {
                _reconnectTerminated = true;
            }
        }

        using var hold = Hold();
        TTarget target;
        Attachment expectedAttachment;
        using (_scope.Enter())
        {
            ValidateDirectWriteStateUnderGate(transactions, originContext);
            expectedAttachment = RequireLiveAttachmentUnderGate();
            target = resolveTarget(expectedAttachment.Created.Fence);
        }

        var collected = collectOutsideGate(target);
        if (collected is not { } c)
        {
            return default;
        }

        List<TKey>? extraRecomputeKeys = null;
        using (_scope.Enter())
        {
            ValidateDirectWriteStateUnderGate(transactions, originContext);
            var currentAttachment = RequireLiveAttachmentUnderGate();
            if (!ReferenceEquals(currentAttachment, expectedAttachment))
            {
                target = resolveTarget(currentAttachment.Created.Fence);
            }

            var probe = prepareDelivery(target, c.Batch);
            if (transactions is { Count: > 0 })
            {
                extraRecomputeKeys = AddDirectWriteProbeUnderGate(transactions, c.TouchedKeys, c.UpsertedKeys, contextKey, probe);
            }
        }

        var result = deliver(target, c.Batch);

        using (_scope.Enter())
        {
            if (transactions is { Count: > 0 } && extraRecomputeKeys is { Count: > 0 })
            {
                Recompute(extraRecomputeKeys);
            }
        }

        return result;
    }

    internal async Task AwaitDirectWriteRefreshAsync(
        Func<TimeSpan, CancellationToken, Task> refresh,
        TimeSpan fallbackTimeout,
        CancellationToken cancellationToken)
    {
        TimeSpan timeout;
        using (_scope.Enter())
        {
            timeout = _life == TableLife.Live ? _options.FenceTimeout : fallbackTimeout;
        }

        await refresh(timeout, cancellationToken).ConfigureAwait(false);
        using (_scope.Enter())
        {
        }
    }

    private void ValidateDirectWriteStateUnderGate(IReadOnlyList<LiveTransaction>? transactions, LiveContext? originContext)
    {
        ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
        if (transactions is { Count: > 0 })
        {
            for (var i = 0; i < transactions.Count; i++)
            {
                if (transactions[i].State == LiveTransactionState.Failed)
                {
                    throw transactions[i].AbortError ?? new LiveContextChangedException();
                }
            }
        }

        if (originContext is not null && _resolved is not null)
        {
            var originResolved = _registration.Factory.Resolve(new LiveSourceRequest(originContext));
            if (!_resolved.Equals(originResolved))
            {
                throw new LiveContextChangedException();
            }
        }
    }

    private Attachment RequireLiveAttachmentUnderGate()
    {
        var attachment = IsCurrent(_attachment) ? _attachment : null;
        if (attachment is null)
        {
            throw new InvalidOperationException(
                $"The LiveSet table for {typeof(TRow).Name} has no source (the context is not known yet, or attaching failed: see Error).",
                _contextError ?? _attachError);
        }

        if (attachment.IsTerminated)
        {
            throw new InvalidOperationException(
                $"The LiveSet table for {typeof(TRow).Name} source has ended.",
                _attachError ?? attachment.Error);
        }

        return attachment;
    }

    private void SignalEndedWaitsUnderGate(Attachment? target, Exception? error)
    {
        if (_endedWaits is null)
        {
            return;
        }

        for (var i = _endedWaits.Count - 1; i >= 0; i--)
        {
            if (target is null || ReferenceEquals(_endedWaits[i].Attachment, target))
            {
                _endedWaits[i].Done.TrySetResult(error);
                _endedWaits.RemoveAt(i);
            }
        }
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

    private void DisarmTerminationUnderGate(Attachment attachment, Task<Exception?> ended)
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
        bool publishNow,
        out LiveContext? stagedContext,
        out HashSet<TKey> publishKeys,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
        stagedContext = _context;
        publishKeys = new HashSet<TKey>(_keyComparer);
        if (transaction.State == LiveTransactionState.Failed || cancellationToken.IsCancellationRequested)
        {
            return new BatchMutationContext<TRow, TKey>(
                transaction,
                [],
                _services,
                stagedContext?.User ?? Anonymous,
                IsCurrent(_attachment) ? _attachment!.Created.Fence : null,
                _options.FenceTimeout,
                cancellationToken);
        }

        var attachment = _attachment;
        if (_attachingDepth == 0 && (_switchingContextDepth > 0 || (attachment is not null && !IsCurrent(attachment)) || (_recomputeDepth > 0 && attachment is null)))
        {
            var rejectError = attachment is null && _switchingContextDepth == 0
                ? (_contextError ?? _attachError ?? new LiveContextChangedException())
                : new LiveContextChangedException();
            transaction.BeginAbort(rejectError);
            return new BatchMutationContext<TRow, TKey>(
                transaction,
                [],
                _services,
                stagedContext?.User ?? Anonymous,
                null,
                _options.FenceTimeout,
                cancellationToken);
        }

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

                if (!supersedesInsertByKey.TryGetValue(op.Key, out var hasEarlierInsert))
                {
                    // Only an uncompleted Insert from an EARLIER transaction can land independently and need a tombstone.
                    hasEarlierInsert = HasUncompletedInsertFromOtherTransactionUnderGate(op.Key, transaction);
                    supersedesInsertByKey[op.Key] = hasEarlierInsert;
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
                        supersedesInsert = hasEarlierInsert;
                        internalKind = MutationKind.Delete;
                        break;
                }

                DiffBaseline baseline = expectedDiffs is not null
                    ? new DiffBaseline.Synced { ExpectedDiffs = expectedDiffs }
                    : (epochDiffs is not null || epochOwnPropDiffs is not null
                        ? new DiffBaseline.InsertEpoch { EpochDiffs = epochDiffs, EpochOwnPropDiffs = epochOwnPropDiffs }
                        : DiffBaseline.None.Instance);
                var entry = new TxEntry(transaction, op.Key, internalKind, op.Row, op.Change)
                {
                    OptimisticBefore = visibleBefore,
                    ExpectedPostImage = expectedPostImage,
                    Baseline = baseline,
                    SupersedesPendingInsert = supersedesInsert,
                };
                if (internalKind == MutationKind.Update && attachment.Rows.TryGetValue(op.Key, out var initOpSynced))
                {
                    entry.ExpectedMatchesInitialSynced = MatchesExpected(entry, initOpSynced);
                    if (entry.Baseline is DiffBaseline.InsertEpoch epInit)
                    {
                        epInit.EpochMatchesInitialSynced = MatchesPropertyDiffs(initOpSynced, epInit.EpochDiffs);
                    }
                }

                AddTransaction(entry);
                touchedKeys.Add(op.Key);

                var rawAfter = ComputeSafe(op.Key, out _, poisonedKeys);
                if (IsQueuedFailure(transaction))
                {
                    RemoveAllForTransaction(transaction, out _);
                    break;
                }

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

            FlushPending();
            FlushFailures();
            throw;
        }

        if (IsQueuedFailure(transaction))
        {
            RemoveAllForTransaction(transaction, out _);
            stagedContext = _context;
            publishKeys = poisonedKeys;
            if (poisonedKeys.Count > 0)
            {
                Recompute(poisonedKeys);
                PublishPending();
            }

            FlushPending();
            FlushFailures();
            return new BatchMutationContext<TRow, TKey>(
                transaction,
                [],
                _services,
                stagedContext?.User ?? Anonymous,
                attachment.Created.Fence,
                _options.FenceTimeout,
                cancellationToken);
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
                            var finalDiffs = ComputeFinalPropertyDiffs(syncedBase.Value, stagedEntries, staged.Key, finalPost.Value, useEpochDiffs: false);
                            if (staged.Baseline is DiffBaseline.Synced sb)
                            {
                                sb.FinalDiffs = finalDiffs;
                            }
                            else if (finalDiffs is not null)
                            {
                                staged.Baseline = new DiffBaseline.Synced { FinalDiffs = finalDiffs };
                            }
                        }
                        else if (insertEpochBaseByKey.TryGetValue(staged.Key, out var epochBase) && epochBase.HasValue)
                        {
                            var epochFinalDiffs = ComputeFinalPropertyDiffs(epochBase.Value, stagedEntries, staged.Key, finalPost.Value, useEpochDiffs: true);
                            if (staged.Baseline is DiffBaseline.InsertEpoch eb)
                            {
                                eb.EpochFinalDiffs = epochFinalDiffs;
                            }
                            else if (epochFinalDiffs is not null)
                            {
                                staged.Baseline = new DiffBaseline.InsertEpoch { EpochFinalDiffs = epochFinalDiffs };
                            }
                        }
                    }

                    if (attachment.Rows.TryGetValue(staged.Key, out var initSynced))
                    {
                        staged.ExpectedMatchesInitialSynced = MatchesExpected(staged, initSynced);
                        staged.FinalMatchesInitialSynced = MatchesFinal(staged, initSynced);
                        if (staged.Baseline is DiffBaseline.InsertEpoch ebSync)
                        {
                            ebSync.EpochMatchesInitialSynced = MatchesPropertyDiffs(initSynced, ebSync.EpochDiffs);
                            ebSync.EpochFinalMatchesInitialSynced = MatchesPropertyDiffs(initSynced, ebSync.EpochFinalDiffs);
                        }
                    }
                }
            }
        }

        stagedContext = _context;
        var stagedPrincipal = stagedContext?.User;
        touchedKeys.UnionWith(poisonedKeys);
        publishKeys = touchedKeys;
        if (publishNow && touchedKeys.Count > 0)
        {
            NotifyOverlayKeyCountIfWidenedUnderGate();
            Recompute(touchedKeys);
            _pendingDirty = false;
            PublishPending();
        }

        FlushPending();
        FlushFailures();

        return new BatchMutationContext<TRow, TKey>(
            transaction,
            mutations,
            _services,
            stagedPrincipal ?? Anonymous,
            attachment.Created.Fence,
            _options.FenceTimeout,
            cancellationToken)
        {
            Context = stagedContext,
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

        if (task.IsCompletedSuccessfully && context.PendingDirectWriteRefresh is null)
        {
            CompleteTransaction(transaction, finishTransaction: true);
            extraHold?.Dispose();
            batchCts.Dispose();
        }
        else
        {
            _ = AwaitBatchAsync(transaction, task, context, extraHold, batchCts);
        }
    }

    private async Task AwaitBatchAsync(
        LiveTransaction transaction,
        Task task,
        BatchMutationContext<TRow, TKey> context,
        IDisposable? extraHold,
        CancellationTokenSource batchCts)
    {
        try
        {
            await task.ConfigureAwait(false);
            if (context.PendingDirectWriteRefresh is not null)
            {
                await context.ConsumeDirectWriteRefreshAsync().ConfigureAwait(false);
            }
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
            return RunOnBatchHandlerAsync(onBatch, context, cancellationToken);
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

        static async Task RunOnBatchHandlerAsync(
            Func<BatchMutationContext<TRow, TKey>, Task> handler,
            BatchMutationContext<TRow, TKey> ctx,
            CancellationToken ct)
        {
            var batchTask = handler(ctx);
            if (batchTask is not null)
            {
                await batchTask.ConfigureAwait(false);
            }

            if (ctx.PendingDirectWriteRefresh is not null)
            {
                await ctx.ConsumeDirectWriteRefreshAsync(ct).ConfigureAwait(false);
            }
        }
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
                Kind = mutation.Kind,
                Change = mutation.Change,
                Context = batch.Context,
                BeforeLocalPublish = () => BeginLocalHandoff(batch.Transaction),
                RegisterFenceProbe = p => AddFenceProbe(batch.Transaction, p),
                Participant = this,
            };
            var task = handler(itemCtx);
            if (task is not null)
            {
                await task.ConfigureAwait(false);
            }

            if (itemCtx.PendingDirectWriteRefresh is not null)
            {
                await itemCtx.ConsumeDirectWriteRefreshAsync(cancellationToken).ConfigureAwait(false);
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

    private LiveTransaction NewTransaction(string operation) => new(LiveSequence.Next(), _time.GetUtcNow())
    {
        Log = _scope.Log,
        Operation = operation,
    };

    private static LiveMissingHandlerException MissingHandler(LiveMutationKind kind, bool viaBatch)
    {
        var table = Label;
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
        var operation = kind switch
        {
            MutationKind.Insert => InsertOperation,
            MutationKind.Update => UpdateOperation,
            _ => DeleteOperation,
        };
        _scope.ThrowIfCollecting(operation);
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
            if (_attachingDepth == 0 && (_switchingContextDepth > 0 || (attachment is not null && !IsCurrent(attachment)) || (_recomputeDepth > 0 && attachment is null)))
            {
                // A context switch (or fail-close) is underway inside a notification callback: reject by returning a
                // transaction already faulted so no synchronous exception escapes into Rx/DynamicData AutoDetachObserver
                // (which would dispose downstream Watch or Filter subscriptions).
                var rejected = NewTransaction(operation);
                rejected.SetState(LiveTransactionState.Persisting);
                rejected.TryFail(attachment is null && _switchingContextDepth == 0
                    ? (_contextError ?? _attachError ?? new LiveContextChangedException())
                    : new LiveContextChangedException());
                return rejected;
            }

            if (attachment is not null && !IsCurrent(attachment))
            {
                // Re-entrant factory Create hook during switch: never apply a mutation against the previous context's
                // rows as the new one (spec §4.4).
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

            var transaction = NewTransaction(operation);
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
            DiffBaseline singleBaseline = hasSyncedBase && expectedDiffs is not null
                ? new DiffBaseline.Synced { ExpectedDiffs = expectedDiffs, FinalDiffs = expectedDiffs }
                : (hasInsertEpochBase && (epochDiffs is not null || epochOwnPropDiffs is not null)
                    ? new DiffBaseline.InsertEpoch { EpochDiffs = epochDiffs, EpochFinalDiffs = epochDiffs, EpochOwnPropDiffs = epochOwnPropDiffs }
                    : DiffBaseline.None.Instance);
            entry = new TxEntry(transaction, key, kind, row, change)
            {
                OptimisticBefore = original.HasValue ? Optional.Some(original.Value.Value) : Optional<TRow>.None,
                ExpectedPostImage = expectedPostImage,
                TransactionFinalPostImage = expectedPostImage,
                Baseline = singleBaseline,
                SupersedesPendingInsert = supersedesInsert,
                IsLastOpForTransactionOnKey = true,
            };
            if (kind == MutationKind.Update && attachment.Rows.TryGetValue(key, out var initSynced))
            {
                var matchesInit = MatchesExpected(entry, initSynced);
                entry.ExpectedMatchesInitialSynced = matchesInit;
                entry.FinalMatchesInitialSynced = matchesInit;
                if (entry.Baseline is DiffBaseline.InsertEpoch epSingle)
                {
                    var matchesEpochInit = MatchesPropertyDiffs(initSynced, epSingle.EpochDiffs);
                    epSingle.EpochMatchesInitialSynced = matchesEpochInit;
                    epSingle.EpochFinalMatchesInitialSynced = matchesEpochInit;
                }
            }
            AddTransaction(entry);
            var postPoisoned = new HashSet<TKey>(_keyComparer);
            var modified = ComputeSafe(key, out _, postPoisoned);
            var mutationContext = _context;
            if (!IsTrackedTransaction(transaction))
            {
                if (postPoisoned.Count > 0)
                {
                    Recompute(postPoisoned);
                }

                FlushPending();
                FlushFailures();
                return transaction;
            }

            NotifyOverlayKeyCountIfWidenedUnderGate();
            if (postPoisoned.Count > 0)
            {
                postPoisoned.Add(key);
                Recompute(postPoisoned);
            }
            else
            {
                Recompute([key]);
            }

            _pendingDirty = false;
            PublishPending();
            FlushPending();
            FlushFailures();
            if (!IsTrackedTransaction(transaction))
            {
                if (_life != TableLife.Live && !IsQueuedFailure(transaction))
                {
                    transaction.TryFail(new ObjectDisposedException(GetType().Name));
                }

                return transaction;
            }

            context = new MutationContext<TRow, TKey>(
                transaction, key,
                original.HasValue ? original.Value.Value : default,
                modified.HasValue ? modified.Value : default,
                _services, mutationContext?.User ?? Anonymous, attachment.Created.Fence, _options.FenceTimeout, _cts.Token)
            {
                Kind = publicKind,
                Change = change,
                Context = mutationContext,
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
        if (entry.Transaction.State != LiveTransactionState.Persisting)
        {
            return entry.Transaction;
        }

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

        if (task.IsCompletedSuccessfully && context.PendingDirectWriteRefresh is null)
        {
            Complete(entry);
        }
        else
        {
            _ = AwaitAsync(entry, task, context);
        }
    }

    private async Task AwaitAsync(TxEntry entry, Task task, MutationContext<TRow, TKey> context)
    {
        try
        {
            await task.ConfigureAwait(false);
            if (context.PendingDirectWriteRefresh is not null)
            {
                await context.ConsumeDirectWriteRefreshAsync().ConfigureAwait(false);
            }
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
            CompleteTransactionUnderGate(transaction, finishTransaction);
        }

        DrainMultiTableAborts();
        UpdateAttachment(detachOnly: true);
    }

    private void CompleteTransactionUnderGate(LiveTransaction transaction, bool finishTransaction)
    {
        _stagedBatchContexts.Remove(transaction);
        _pendingStagedKeys.Remove(transaction);
        if (CompleteEntriesForTransaction(transaction, out var keys))
        {
            _pendingDirty = true;
            if (finishTransaction)
            {
                (_completed ??= []).Add(transaction);
            }

            Recompute(keys);
            if (_life != TableLife.Live)
            {
                FlushPending();
                FlushCompleted();
            }
        }
        else if (finishTransaction && !IsQueuedFailure(transaction))
        {
            // Not tracked any more (the table was disposed): nothing shows it, so it can complete now. One already
            // dropped by a context switch or a rollback stays failed.
            transaction.TryComplete();
        }
    }

    /// <summary>Rollback (spec §6.3).</summary>
    private void Fail(TxEntry entry, Exception error) => FailTransaction(entry.Transaction, error, finishTransaction: true);

    private void FailTransaction(LiveTransaction transaction, Exception error, bool finishTransaction)
    {
        using (_scope.Enter())
        {
            FailTransactionUnderGate(transaction, error, finishTransaction);
        }

        DrainMultiTableAborts();
        UpdateAttachment(detachOnly: true);
    }

    private void FailTransactionUnderGate(LiveTransaction transaction, Exception error, bool finishTransaction)
    {
        _stagedBatchContexts.Remove(transaction);
        _pendingStagedKeys.Remove(transaction);
        if (RollBackTransaction(transaction, error, finishTransaction, out var keys))
        {
            Recompute(keys);
            if (_life != TableLife.Live)
            {
                FlushPending();
                FlushFailures();
            }
        }
        else if (finishTransaction && !IsQueuedFailure(transaction))
        {
            // No longer tracked (the table was disposed, or already failed): nothing is shown for it, but IsPersisted
            // must still resolve. One queued by a rollback or a context switch keeps that error.
            transaction.TryFail(error);
        }
    }

    /// <summary>
    /// Removes a failed transaction and every other <c>Pending</c> one on its keys (one level) and marks the pending
    /// state dirty for publication once the caches show the rollback (<see cref="FlushPending"/>). The task is failed
    /// only after the caches show the rollback (<see cref="FlushFailures"/>), so a continuation never observes the
    /// dropped overlay. Returns whether the transaction was still active.
    /// </summary>
    private bool RollBackTransaction(LiveTransaction transaction, Exception error, bool queueFailure, out List<TKey> affectedKeys, bool capturedInWorklist = false)
    {
        if (!RemoveAllForTransaction(transaction, out affectedKeys, out var earliestRemovedByKey))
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
                    if (RemoveAllForTransaction(other, out var otherKeys, out var otherEarliestRemoved))
                    {
                        _stagedBatchContexts.Remove(other);
                        _pendingStagedKeys.Remove(other);
                        affectedKeys.AddRange(otherKeys);
                        foreach (var (k, order) in otherEarliestRemoved)
                        {
                            if (!earliestRemovedByKey.TryGetValue(k, out var existing) || order.CompareTo(existing) < 0)
                            {
                                earliestRemovedByKey[k] = order;
                            }
                        }

                        (_failed ??= []).Add((other, error));
                    }
                }
            }
        }

        foreach (var (key, earliestOrder) in earliestRemovedByKey)
        {
            if (RefreshOverlayExpectationsUnderGate(key, earliestOrder) && IsCurrent(_attachment))
            {
                ObserveUpstreamEcho(_attachment!, key);
            }
        }

        _pendingDirty = true;
        if (queueFailure)
        {
            (_failed ??= []).Add((transaction, error));
        }

        if (!capturedInWorklist && affectedKeys.Count > 1 && _recomputeDepth > 0)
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

    private bool IsEntryFenceSatisfiedUnderGate(TxEntry entry) =>
        IsFenceSatisfiedUnderGate(entry.Transaction) || entry.DirectWriteProbe?.Invoke() == true;

    private List<TKey>? AddDirectWriteProbeUnderGate(
        IReadOnlyList<LiveTransaction> transactions,
        HashSet<TKey> touchedKeys,
        HashSet<TKey> upsertedKeys,
        Optional<TKey> contextKey,
        Func<bool> probe)
    {
        List<TxEntry>? allEntries = null;
        for (var i = 0; i < transactions.Count; i++)
        {
            if (_byTransaction.TryGetValue(transactions[i], out var txEntries))
            {
                (allEntries ??= []).AddRange(txEntries);
            }
        }

        if (allEntries is not { Count: > 0 })
        {
            return null;
        }

        List<TKey>? extraRecomputeKeys = null;
        var entryKeys = new HashSet<TKey>(_keyComparer);
        var probedReplacedEntries = 0;
        foreach (var entry in allEntries)
        {
            entryKeys.Add(entry.Key);
            var matchedTouched = touchedKeys.Contains(entry.Key);
            var matchedContext = !matchedTouched && contextKey.HasValue && _keyComparer.Equals(entry.Key, contextKey.Value);
            if (matchedTouched || matchedContext)
            {
                entry.DirectWriteProbe = probe;
                if (!upsertedKeys.Contains(entry.Key))
                {
                    (extraRecomputeKeys ??= []).Add(entry.Key);
                    if (entry.Kind == MutationKind.Insert || matchedContext)
                    {
                        probedReplacedEntries++;
                    }
                }
            }
        }

        // Pair server-reassigned upserts (keys not among the transaction's staged keys) one-for-one in order with
        // unsettled optimistic Insert entries on this table so temporary client IDs retire in the same turn even in
        // OnBatch and multi-table Execute, subtracting any inserts/context entries already retired in this batch via
        // Delete(tempKey) or contextKey so untouched sibling inserts stay optimistic.
        var unmatchedUpserts = 0;
        foreach (var upsertedKey in upsertedKeys)
        {
            if (!entryKeys.Contains(upsertedKey))
            {
                unmatchedUpserts++;
            }
        }

        unmatchedUpserts = Math.Max(0, unmatchedUpserts - probedReplacedEntries);

        if (unmatchedUpserts > 0)
        {
            foreach (var entry in allEntries)
            {
                if (unmatchedUpserts == 0)
                {
                    break;
                }

                if (entry.Kind == MutationKind.Insert
                    && !entry.IsCompletedOverlay
                    && entry.DirectWriteProbe is null
                    && !touchedKeys.Contains(entry.Key))
                {
                    entry.DirectWriteProbe = probe;
                    (extraRecomputeKeys ??= []).Add(entry.Key);
                    unmatchedUpserts--;
                }
            }
        }

        return extraRecomputeKeys;
    }

    private bool CompleteEntriesForTransaction(LiveTransaction transaction, out List<TKey> keys)
    {
        var fenceSatisfied = IsFenceSatisfiedUnderGate(transaction);
        _retiringTransactions.Remove(transaction);
        _fenceProbes.Remove(transaction);
        if (!_byTransaction.Remove(transaction, out var entries))
        {
            keys = [];
            return false;
        }

        var attachment = IsCurrent(_attachment) ? _attachment : null;
        var touched = new HashSet<TKey>(_keyComparer);
        keys = new List<TKey>(entries.Count);
        foreach (var entry in entries)
        {
            var entryFenceSatisfied = fenceSatisfied || entry.DirectWriteProbe?.Invoke() == true;
            entry.DirectWriteProbe = null;
            entry.IsCompletedOverlay = true;
            if (entryFenceSatisfied &&
                entry.Kind == MutationKind.Delete &&
                attachment is not null &&
                !attachment.Rows.ContainsKey(entry.Key))
            {
                // The source's fence has already delivered past this delete with the key absent (e.g. Electric
                // compacting INSERT+DELETE within one shape version): the delete's tombstone is satisfied.
                entry.UpstreamRemoveObserved = true;
            }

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

    private bool RemoveAllForTransaction(LiveTransaction transaction, out List<TKey> keys) =>
        RemoveAllForTransaction(transaction, out keys, out _);

    private bool RemoveAllForTransaction(
        LiveTransaction transaction,
        out List<TKey> keys,
        out Dictionary<TKey, (DateTimeOffset CreatedAt, long Sequence)> earliestRemovedOrderByKey)
    {
        _retiringTransactions.Remove(transaction);
        _fenceProbes.Remove(transaction);
        earliestRemovedOrderByKey = new Dictionary<TKey, (DateTimeOffset CreatedAt, long Sequence)>(_keyComparer);
        if (!_byTransaction.Remove(transaction, out var entries))
        {
            keys = [];
            return false;
        }

        var txOrder = (transaction.CreatedAt, transaction.Sequence);
        var touched = new HashSet<TKey>(_keyComparer);
        keys = new List<TKey>(entries.Count);
        foreach (var entry in entries)
        {
            keys.Add(entry.Key);
            if (_transactions.TryGetValue(entry.Key, out var list) && list.Remove(entry))
            {
                if (!earliestRemovedOrderByKey.TryGetValue(entry.Key, out var existing) || txOrder.CompareTo(existing) < 0)
                {
                    earliestRemovedOrderByKey[entry.Key] = txOrder;
                }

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

        var hasPrecedingActiveReplace = false;
        var write = 0;
        for (var i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            if (entry.IsCompletedOverlay)
            {
                if (hasPrecedingActiveReplace || HasActiveTombstoneUnderGate(list, i))
                {
                    list[write++] = entry;
                }
            }
            else
            {
                if (entry.Kind != MutationKind.Update)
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
            if (_attachment is { UsesSubsets: true, IsEagerSynced: false } att && !att.IsRetainedByAnySubset(key))
            {
                att.Rows.Remove(key);
            }
        }
    }

    private bool HasUncompletedInsertFromOtherTransactionUnderGate(TKey key, LiveTransaction transaction)
    {
        if (!_transactions.TryGetValue(key, out var list))
        {
            return false;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (!list[i].IsCompletedOverlay &&
                list[i].Kind == MutationKind.Insert &&
                !ReferenceEquals(list[i].Transaction, transaction))
            {
                return true;
            }
        }

        return false;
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

    private bool IsTrackedTransaction(LiveTransaction transaction) =>
        _byTransaction.ContainsKey(transaction);

    /// <summary>Publishes deferred pending state changes once the rollback or completion is visible in the caches.</summary>
    private void FlushPending()
    {
        if (!_pendingDirty)
        {
            return;
        }

        _pendingDirty = false;
        PublishPending();
    }

    /// <summary>Completes the transactions <see cref="CompleteTransactionUnderGate"/> removed. Call after the handoff is visible in the caches.</summary>
    private void FlushCompleted()
    {
        if (_completed is not { Count: > 0 } completed)
        {
            return;
        }

        _completed = null;
        foreach (var tx in completed)
        {
            tx.TryComplete();
        }
    }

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
                _scope.AfterExit(DrainMultiTableAborts);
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
        for (var pass = 0; pass < 8 && (_transactions.Count > 0 || _byTransaction.Count > 0) && _life == TableLife.Live; pass++)
        {
            var allKeys = _transactions.Keys.ToList();
            var allTxs = _byTransaction.Keys.ToList();
            _transactions.Clear();
            _byTransaction.Clear();
            _transactionCount = 0;
            _stagedBatchContexts.Clear();
            _pendingStagedKeys.Clear();
            _retiringTransactions.Clear();
            _fenceProbes.Clear();
            _pendingDirty = true;
            foreach (var tx in allTxs)
            {
                (_failed ??= []).Add((tx, new LiveContextChangedException()));
            }

            if (_attachment is { UsesSubsets: true, IsEagerSynced: false } subsetAtt)
            {
                foreach (var k in allKeys)
                {
                    if (!subsetAtt.IsRetainedByAnySubset(k))
                    {
                        subsetAtt.Rows.Remove(k);
                    }
                }
            }

            // Fails them once the caches no longer show the overlay (or after the outer pass, if this call is nested). Only
            // the keys that had transactions: everything else is reconciled by the switch.
            Recompute(allKeys);
            if (_life != TableLife.Live)
            {
                FlushPending();
                FlushFailures();
                return;
            }
        }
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
        var sourceAttachment = _resolved is not null ? _attachment : null;
        var row = sourceAttachment is not null && sourceAttachment.Rows.TryGetValue(key, out var synced)
            ? Optional.Some(synced)
            : Optional<TRow>.None;
        if (!_transactions.TryGetValue(key, out var list))
        {
            return row;
        }

        if (sourceAttachment is not null)
        {
            TryRetireSettledEpochEchoesUnderGate(sourceAttachment, key);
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
                        !IsEntryFenceSatisfiedUnderGate(covered))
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
                          IsEntryFenceSatisfiedUnderGate(entry);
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
                        var ownProps = !replacedSyncedRow && entry.Baseline is DiffBaseline.InsertEpoch ep ? ep.EpochOwnPropDiffs : null;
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
                _pendingStagedKeys.Remove(poisoned.Entry.Transaction);
                if (RollBackTransaction(
                        poisoned.Entry.Transaction,
                        poisoned.InnerException!,
                        queueFailure: true,
                        out var keys,
                        capturedInWorklist: poisonedAffectedKeys is not null))
                {
                    poisonedAffectedKeys?.UnionWith(keys);
                }

                if (_byTransaction.Count == 0)
                {
                    QueueAttachmentCheck(detachOnly: true);
                }
            }
        }
    }

    private bool IsVisible(TRow row)
    {
        if (_options.VisibleWhen is not { } predicate)
        {
            return true;
        }

        var context = IsCurrent(_attachment) || _attachment is null ? _context : _attachment.Context;
        return context is not null && predicate(context, row);
    }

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
            FlushPending();
            FlushCompleted();
            FlushFailures();
            return;
        }

        if (_recomputeDepth > 0)
        {
            _recomputeDirty = true;
            return;
        }

        var pending = keys;
        for (var pass = 0; pass < 32 && _life == TableLife.Live; pass++)
        {
            _recomputeDirty = false;
            _recomputeDepth++;
            try
            {
                RecomputeCore(pending);
            }
            finally
            {
                _recomputeDepth--;
            }

            if (_recomputeDirty)
            {
                pending = SnapshotKeys();
                continue;
            }

            NotifyOverlayKeyCountIfChangedUnderGate();
            if (_recomputeDirty)
            {
                pending = SnapshotKeys();
                continue;
            }

            // Pending status and continuations run only once the settled state is in the caches. Either may re-enter.
            FlushPending();
            FlushCompleted();
            FlushFailures();
            if (!_recomputeDirty && !_pendingDirty && _completed is not { Count: > 0 } && _failed is not { Count: > 0 } && _lastNotifiedOverlayCount == _transactions.Count)
            {
                break;
            }

            pending = SnapshotKeys();
        }

        NotifyOverlayKeyCountIfChangedUnderGate();
        FlushPending();
        FlushCompleted();
        FlushFailures();
    }

    private void RecomputeCore(IEnumerable<TKey> keys)
    {
        Dictionary<TKey, TRow>? rowUpserts = null;
        Dictionary<TKey, LiveItem<TRow>>? itemUpserts = null;
        HashSet<TKey>? removes = null;
        var queue = new Queue<TKey>();
        var queued = new HashSet<TKey>(_keyComparer);
        foreach (var key in keys)
        {
            if (queued.Add(key))
            {
                queue.Enqueue(key);
            }
        }

        var poisoned = new HashSet<TKey>(_keyComparer);
        while (queue.Count > 0)
        {
            var key = queue.Dequeue();
            queued.Remove(key);
            try
            {
                poisoned.Clear();
                var row = ComputeSafe(key, out var optimistic, poisoned);
                if (poisoned.Count > 0)
                {
                    foreach (var sibling in poisoned)
                    {
                        if (!_keyComparer.Equals(sibling, key) && queued.Add(sibling))
                        {
                            queue.Enqueue(sibling);
                        }
                    }
                }

                var current = _items.Lookup(key);
                if (!row.HasValue || !IsVisible(row.Value))
                {
                    rowUpserts?.Remove(key);
                    itemUpserts?.Remove(key);
                    if (current.HasValue)
                    {
                        (removes ??= new HashSet<TKey>(_keyComparer)).Add(key);
                    }
                }
                else if (!current.HasValue || !_options.Comparer.Equals(current.Value.Value, row.Value))
                {
                    removes?.Remove(key);
                    (rowUpserts ??= new Dictionary<TKey, TRow>(_keyComparer))[key] = row.Value;
                    (itemUpserts ??= new Dictionary<TKey, LiveItem<TRow>>(_keyComparer))[key] = new LiveItem<TRow>(row.Value, optimistic);
                }
                else if (current.Value.IsOptimistic != optimistic)
                {
                    removes?.Remove(key);
                    rowUpserts?.Remove(key);
                    (itemUpserts ??= new Dictionary<TKey, LiveItem<TRow>>(_keyComparer))[key] = current.Value with { IsOptimistic = optimistic };
                }
                else
                {
                    removes?.Remove(key);
                    rowUpserts?.Remove(key);
                    itemUpserts?.Remove(key);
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
        if (rowUpserts is { Count: > 0 } || removes is { Count: > 0 })
        {
            try
            {
                _rows.Edit(updater =>
                {
                    if (rowUpserts is { Count: > 0 })
                    {
                        updater.AddOrUpdate(rowUpserts.Values);
                    }

                    if (removes is { Count: > 0 })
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

        if (itemUpserts is { Count: > 0 } || removes is { Count: > 0 })
        {
            try
            {
                _items.Edit(updater =>
                {
                    if (itemUpserts is { Count: > 0 })
                    {
                        updater.AddOrUpdate(itemUpserts.Values);
                    }

                    if (removes is { Count: > 0 })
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
    private void QueueAttachmentCheck(bool detachOnly = false)
    {
        var requested = detachOnly ? QueuedAttachmentCheck.DetachOnly : QueuedAttachmentCheck.Full;
        var wasQueued = _queuedAttachmentCheck != QueuedAttachmentCheck.None;
        if (requested > _queuedAttachmentCheck)
        {
            _queuedAttachmentCheck = requested;
        }

        if (wasQueued)
        {
            return;
        }

        _scope.Defer(() =>
        {
            var onlyDetach = _queuedAttachmentCheck == QueuedAttachmentCheck.DetachOnly;
            _queuedAttachmentCheck = QueuedAttachmentCheck.None;
            try
            {
                ReconcileAttachment(detachOnly: onlyDetach);
            }
            catch (Exception ex)
            {
                ReportLocalError(ex);
            }
            finally
            {
                if (_queuedAttachmentCheck == QueuedAttachmentCheck.None)
                {
                    var done = _deferredAttachDone;
                    _deferredAttachDone = null;
                    done?.TrySetResult();
                }
            }
        });
    }

    // ---- identity and attachment --------------------------------------------------------------------------------

    private HeldObservable<T> Held<T>(Func<IObservable<T>> source) => new(this, source);

    private sealed class HeldObservable<T>(LiveTable<TRow, TKey> table, Func<IObservable<T>> source) : IObservable<T>
    {
        public IDisposable Subscribe(IObserver<T> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            var hold = table.Hold();
            try
            {
                // Inside the gate: the gate is taken before the cache's lock, never after. A first snapshot that reads
                // another table (a Transform calling Lookup) then re-enters the gate instead of waiting for a holder
                // that is waiting for this cache. Avoid Observable.Create here so Rx's AutoDetachObserver does not
                // dispose the table subscription before GuardedObserver catches a throwing subscriber callback.
                using (table._scope.Enter())
                {
                    return new CompositeDisposable(source().Subscribe(new GuardedObserver<T>(observer, table.ReportLocalError)), hold);
                }
            }
            catch
            {
                hold.Dispose();
                throw;
            }
        }
    }

    /// <summary>Keeps the table attached to its source until disposed.</summary>
    private IDisposable Hold()
    {
        bool initialize;
        bool needNow;
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_life != TableLife.Live, this);
            _holders++;
            initialize = !_initialized;
            _initialized = true;
            needNow = (_attachment is null || _reconnectTerminated) && _switchingContextDepth == 0;
        }

        var release = Disposable.Create(() =>
        {
            using (_scope.Enter())
            {
                _holders--;
            }

            UpdateAttachment(detachOnly: true);
        });
        try
        {
            if (initialize)
            {
                Initialize();
            }

            // A newly initialized or unattached table needs its source right away (a lookup, a mutation's staging).
            // While switching away from an attached source inside a callback, leave the switch deferred so mutations
            // against the in-progress switch are rejected consistently.
            UpdateAttachment(needNow: needNow);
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
                _contextReady.TrySetResult();
                PublishStatus();
            }
        }

        // OnContext never throws, so a misbehaving context stream can't take this table (or its other observers) down.
        _contextSubscription.Disposable = _liveContext.Context.Subscribe(new ReentrantContextObserver(OnContext, OnContextError));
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

            _contextApplyTicket++;
            _contextFaulted = true;
            _attachGeneration++;
            _contextReady.TrySetResult();
            var previous = _resolved;
            _switchingContextDepth++;
            try
            {
                if (previous is not null)
                {
                    FailAllTransactions();
                    if (_life != TableLife.Live)
                    {
                        return;
                    }
                }

                var detached = _attachment;
                _attachment = null;
                _resolved = null;
                _contextError = error;
                _attachError = null;
                _needsRecompute = false;
                if (detached is not null)
                {
                    SignalEndedWaitsUnderGate(detached, detached.Error);
                }

                if (_items.Count > 0 || _rows.Count > 0)
                {
                    RecomputeAll();
                }

                PublishStatusContained();
                if (detached is not null)
                {
                    _scope.AfterExit(() =>
                    {
                        DisposeQuietly(detached);
                        TryTearDown();
                    });
                }
            }
            finally
            {
                _switchingContextDepth--;
            }
        }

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

        var wasEntered = _scope.IsEntered;
        using (_scope.Enter())
        {
            if (_life != TableLife.Live)
            {
                return;
            }

            if (_contextFaulted || (context.Sequence != 0 && context.Sequence < _contextSequence))
            {
                // Overtaken by a newer context, or after the stream failed closed.
                return;
            }

            _contextSequence = Math.Max(_contextSequence, context.Sequence);
            var ticket = ++_contextApplyTicket;
            var previous = _resolved;
            var switchingSource = previous is not null && (resolved is null || !previous.Equals(resolved));
            if (switchingSource)
            {
                _switchingContextDepth++;
            }

            try
            {
                if (switchingSource)
                {
                    // Different source or fail-closed: no optimistic change survives into another context's view (spec §4.4).
                    // Dropped while the previous context still applies, so its visible rows stay up until the switch below
                    // reconciles them to the new source in one diff. An equal ref (a token refresh, a value only VisibleWhen
                    // reads) keeps pending transactions.
                    FailAllTransactions();
                    if (_life != TableLife.Live || _contextFaulted || ticket != _contextApplyTicket)
                    {
                        return;
                    }
                }

                if (!Equals(previous, resolved))
                {
                    _attachGeneration++;
                    _attachError = null;
                    if (_attachment is not null && resolved is not null && !resolved.Equals(_attachment.Source))
                    {
                        _needsRecompute = true;
                    }
                }

                _context = context;
                _resolved = resolved;
                _contextError = failure;
                _contextReady.TrySetResult();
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
                    // Resolving failed (fail closed): detach and empty the view immediately.
                    var detached = _attachment;
                    _attachment = null;
                    _needsRecompute = false;
                    if (detached is not null)
                    {
                        SignalEndedWaitsUnderGate(detached, detached.Error);
                    }

                    if (_items.Count > 0 || _rows.Count > 0)
                    {
                        RecomputeAll();
                    }

                    if (detached is not null)
                    {
                        _scope.AfterExit(() =>
                        {
                            DisposeQuietly(detached);
                            TryTearDown();
                        });
                    }
                }
                else if (IsCurrent(_attachment))
                {
                    _attachment!.Context = context;
                    if (_needsRecompute || _options.VisibleWhen is not null)
                    {
                        _needsRecompute = false;
                        RecomputeAll();
                    }
                }

                if (_life != TableLife.Live || _contextFaulted || ticket != _contextApplyTicket)
                {
                    return;
                }

                PublishStatusContained();
            }
            finally
            {
                if (switchingSource)
                {
                    _switchingContextDepth--;
                }
            }

            if (_life != TableLife.Live || _contextFaulted || ticket != _contextApplyTicket)
            {
                return;
            }

            if (wasEntered)
            {
                QueueAttachmentCheck();
            }
            else
            {
                ReconcileAttachment();
            }
        }

        DrainMultiTableAborts();
    }

    /// <summary>
    /// Attaches to the source the table should read now, or detaches. Never throws: an attach failure detaches the
    /// previous source (fail closed) and surfaces as <see cref="Error"/>. Inside a gate section (a subscriber releasing
    /// the table from a callback, or a context switch raised from a source's delivery) it runs once the section ends,
    /// unless <paramref name="needNow"/>: a new holder that reads the rows at once.
    /// </summary>
    private void UpdateAttachment(bool needNow = false, bool detachOnly = false)
    {
        if (_scope.IsEntered && !needNow)
        {
            using (_scope.Enter())
            {
                QueueAttachmentCheck(detachOnly);
            }

            return;
        }

        ReconcileAttachment(detachOnly: detachOnly);
    }

    /// <summary>
    /// Creates, subscribes to, and installs the wanted source inside the gate, publishing one diff against the previous
    /// rows. Detached or re-entrantly overtaken sources are disposed after the gate section exits.
    /// </summary>
    private void ReconcileAttachment(bool detachOnly = false)
    {
        using (_scope.Enter())
        {
            if (_reconcilingDepth > 0)
            {
                return;
            }

            if (_recomputeDepth > 0)
            {
                QueueAttachmentCheck(detachOnly);
                return;
            }

            _reconcilingDepth++;
            try
            {
                for (var pass = 0; pass < 8; pass++)
                {
                    LiveSourceRef? wanted = _life == TableLife.Live && WantsAttachment() ? _resolved : null;
                    if (detachOnly && wanted is not null)
                    {
                        return;
                    }

                    var current = _attachment;
                    // A fence wait on a source that has already ended attaches it again, once (spec §5). The ref is unchanged.
                    var reconnect = _reconnectTerminated
                        && wanted is not null
                        && current is { IsTerminated: true }
                        && Equals(wanted, current.Source);
                    _reconnectTerminated = false;
                    if (!reconnect && Equals(wanted, current?.Source))
                    {
                        if (current is not null)
                        {
                            current.Context = _context;
                        }

                        if (_needsRecompute)
                        {
                            _needsRecompute = false;
                            RecomputeAll();
                            PublishStatusContained();
                        }

                        return;
                    }

                    if (wanted is null)
                    {
                        _attachGeneration++;
                        _attachment = null;
                        _attachError = null;
                        _needsRecompute = false;
                        if (current is not null)
                        {
                            SignalEndedWaitsUnderGate(current, current.Error);
                        }

                        RecomputeAll();
                        PublishStatusContained();
                        if (current is not null)
                        {
                            _scope.AfterExit(() =>
                            {
                                DisposeQuietly(current);
                                TryTearDown();
                            });
                        }

                        return;
                    }

                    var generation = ++_attachGeneration;
                    LiveSeed<TRow>? seed = null;
                    if (!_everAttached)
                    {
                        _everAttached = true;
                        seed = _pendingSeed is { } s && string.Equals(s.SourceKey, wanted.Key, StringComparison.Ordinal) ? s : null;
                        _pendingSeed = null;
                    }

                    Dictionary<TKey, TRow>? carried = reconnect
                        ? new Dictionary<TKey, TRow>(current!.Rows, _keyComparer)
                        : null;

                    Attachment? next = null;
                    Exception? attachError = null;
                    _attachingDepth++;
                    try
                    {
                        next = Attach(wanted, seed, carried);
                    }
                    catch (Exception ex)
                    {
                        attachError = ex;
                    }
                    finally
                    {
                        _attachingDepth--;
                    }

                    if (generation != _attachGeneration)
                    {
                        // Overtaken re-entrantly during Attach: dispose the superseded source after leaving the gate
                        // and reconcile toward the latest state.
                        if (next is not null)
                        {
                            SignalEndedWaitsUnderGate(next, next.Error);
                            _scope.AfterExit(() =>
                            {
                                DisposeQuietly(next);
                                TryTearDown();
                            });
                        }

                        continue;
                    }

                    var release = _attachment;
                    // A reconnect is the same ref. If that fresh source dies before a snapshot, keep the previous rows.
                    // A different ref still installs, so the previous context's rows do not stay on screen.
                    var failedBeforeSnapshot = release is not null
                        && Equals(wanted, release.Source)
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
                    if (release is not null && !ReferenceEquals(release, _attachment))
                    {
                        SignalEndedWaitsUnderGate(release, release.Error);
                    }

                    _needsRecompute = false;
                    if (next is not null)
                    {
                        next.Context = _context;
                        if (_attachError is null)
                        {
                            _localError = null;
                        }

                        if (!ReferenceEquals(next, release))
                        {
                            RebindSubsetLeasesUnderGate(next);
                        }
                    }

                    RecomputeAll();
                    PublishStatusContained();
                    if (release is not null)
                    {
                        _scope.AfterExit(() =>
                        {
                            DisposeQuietly(release);
                            TryTearDown();
                        });
                    }

                    return;
                }
            }
            finally
            {
                _reconcilingDepth--;
            }
        }
    }

    /// <summary>
    /// Whether the table should be attached: while observed or while a transaction is pending, and for a local source
    /// for the rest of the scope once first attached. A local table's rows belong to the scope anyway, and detaching an
    /// unobserved one after each mutation would copy every row back in on the next (O(rows) per write).
    /// </summary>
    private bool WantsAttachment() =>
        _holders > 0 || _transactionCount > 0 || (_everAttached && _registration.Factory is LocalLiveSource<TRow, TKey>);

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
            if (created.Sync is IColumnAwareSubsetLoader<TRow> syncColAware)
            {
                syncColAware.SetColumnResolver(ColumnResolver);
            }
            else if (created.SubsetLoader is IColumnAwareSubsetLoader<TRow> loaderColAware)
            {
                loaderColAware.SetColumnResolver(ColumnResolver);
            }

            attachment = new Attachment(this, source, created, usableSeed, carried) { Context = _context };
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
                var observed = new HashSet<TKey>(_keyComparer);
                foreach (var key in changed)
                {
                    observed.Add(key);
                    if (!attachment.Rows.ContainsKey(key))
                    {
                        RecordUpstreamRemoveUnderGate(key);
                    }

                    ObserveUpstreamEcho(attachment, key);
                }

                // Upstream deletes or resets for keys not currently in attachment.Rows still satisfy pending tombstones.
                if (batch.IsReset)
                {
                    foreach (var key in _transactions.Keys.ToList())
                    {
                        if (!attachment.Rows.ContainsKey(key) && observed.Add(key))
                        {
                            RecordUpstreamRemoveUnderGate(key);
                            ObserveUpstreamEcho(attachment, key);
                        }
                    }
                }
                else
                {
                    foreach (var key in batch.Deletes)
                    {
                        if (!attachment.Rows.ContainsKey(key) && observed.Add(key))
                        {
                            RecordUpstreamRemoveUnderGate(key);
                            ObserveUpstreamEcho(attachment, key);
                        }
                    }
                }

                if (!IsCurrent(attachment))
                {
                    _needsRecompute = true;
                    return;
                }

                if (_needsRecompute)
                {
                    _needsRecompute = false;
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
            if (ReferenceEquals(attachment, _attachment) && attachment.IsEagerSynced)
            {
                NotifyAllLeasesLoadedUnderGate(attachment);
            }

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
        SignalEndedWaitsUnderGate(attachment, error);
        _scope.AfterExit(attachment.ReleaseSource);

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

        if (attachment is null
            || !attachment.IsSynced
            || attachment.Error is not null
            || _options.SyncMode == LiveSyncMode.OnDemand
            || (_options.SyncMode == LiveSyncMode.Progressive && !attachment.IsEagerSynced))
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
            _attachGeneration++;
            _contextReady.TrySetResult();
            var deferredDone = _deferredAttachDone;
            _deferredAttachDone = null;
            deferredDone?.TrySetResult();

            // In-flight transactions keep running; their outcome only resolves IsPersisted now.
            _transactions.Clear();
            _byTransaction.Clear();
            _stagedBatchContexts.Clear();
            _pendingStagedKeys.Clear();
            _retiringTransactions.Clear();
            _fenceProbes.Clear();
            _subsetLeases.Clear();
            _overlayCountListeners.Clear();
            _lastNotifiedOverlayCount = 0;
            _transactionCount = 0;
            FlushCompleted();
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

        using (_scope.Enter())
        {
            SignalEndedWaitsUnderGate(null, new ObjectDisposedException(GetType().Name));
        }

        // Detaches now; any create in flight on this stack is overtaken and disposed after leaving the gate.
        UpdateAttachment();
        _scope.AfterExit(TryTearDown);

        // _cts is not disposed: in-flight handlers may still read or register on its (cancelled) token.
    }

    /// <summary>Disposes the caches and status streams once disposed and fully detached.</summary>
    private void TryTearDown()
    {
        using (_scope.Enter())
        {
            if (_life != TableLife.Disposed || _reconcilingDepth > 0 || _attachment is not null)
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

    private abstract record DiffBaseline
    {
        public sealed record None : DiffBaseline
        {
            public static readonly None Instance = new();
        }

        public sealed record Synced : DiffBaseline
        {
            public (PropertyInfo Property, object? ExpectedValue)[]? ExpectedDiffs { get; set; }

            public (PropertyInfo Property, object? ExpectedValue)[]? FinalDiffs { get; set; }
        }

        public sealed record InsertEpoch : DiffBaseline
        {
            public (PropertyInfo Property, object? ExpectedValue)[]? EpochDiffs { get; set; }

            public (PropertyInfo Property, object? ExpectedValue)[]? EpochFinalDiffs { get; set; }

            public OwnPropDiff[]? EpochOwnPropDiffs { get; set; }

            public bool EpochMatchesInitialSynced { get; set; }

            public bool EpochFinalMatchesInitialSynced { get; set; }
        }
    }

    private sealed class TxEntry(LiveTransaction transaction, TKey key, MutationKind kind, TRow? row, Func<TRow, TRow>? change)
    {
        public LiveTransaction Transaction { get; } = transaction;

        public TKey Key { get; } = key;

        public MutationKind Kind { get; } = kind;

        public TRow? Row { get; } = row;

        public Func<TRow, TRow>? Change { get; } = change;

        public Optional<TRow> OptimisticBefore { get; set; }

        public Optional<TRow> ExpectedPostImage { get; set; }

        public Optional<TRow> TransactionFinalPostImage { get; set; }

        public DiffBaseline Baseline { get; set; } = DiffBaseline.None.Instance;

        public bool IsLastOpForTransactionOnKey { get; set; }

        public bool ExpectedMatchesInitialSynced { get; set; }

        public bool FinalMatchesInitialSynced { get; set; }

        public bool SupersedesPendingInsert { get; set; }

        public bool UpstreamRemoveObserved { get; set; }

        public bool EchoObserved { get; set; }

        public bool IsCompletedOverlay { get; set; }

        public Func<bool>? DirectWriteProbe { get; set; }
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
                          IsEntryFenceSatisfiedUnderGate(entry);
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

            if (entry.IsCompletedOverlay || _retiringTransactions.Contains(entry.Transaction) || IsEntryFenceSatisfiedUnderGate(entry))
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
                        var candidateDiffs = useEpochDiffs
                            ? (op.Baseline as DiffBaseline.InsertEpoch)?.EpochDiffs
                            : (op.Baseline as DiffBaseline.Synced)?.ExpectedDiffs;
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
        MatchesPropertyDiffs(row, (entry.Baseline as DiffBaseline.Synced)?.ExpectedDiffs);

    private bool MatchesFinal(TxEntry entry, TRow row) =>
        (entry.TransactionFinalPostImage.HasValue && _options.Comparer.Equals(row, entry.TransactionFinalPostImage.Value)) ||
        MatchesPropertyDiffs(row, (entry.Baseline as DiffBaseline.Synced)?.FinalDiffs);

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

    private bool RefreshOverlayExpectationsUnderGate(TKey key, (DateTimeOffset CreatedAt, long Sequence) earliestRemovedOrder)
    {
        if (!IsCurrent(_attachment) || !_transactions.TryGetValue(key, out var list) || list.Count == 0)
        {
            return false;
        }

        var syncedOpt = _attachment!.Rows.TryGetValue(key, out var syncedRow)
            ? Optional.Some(syncedRow)
            : Optional<TRow>.None;
        var current = syncedOpt;
        var syncedBase = syncedOpt;
        var insertEpochBase = Optional<TRow>.None;
        var replacedSyncedRow = false;
        Dictionary<TxEntry, TRow>? epochBaseByEntry = null;
        HashSet<LiveTransaction>? affectedTxs = null;

        for (var i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            var settled = entry.IsCompletedOverlay ||
                          _retiringTransactions.Contains(entry.Transaction) ||
                          IsEntryFenceSatisfiedUnderGate(entry);
            var retainTombstone = HasActiveTombstoneUnderGate(list, i);
            if (settled && !replacedSyncedRow && !retainTombstone)
            {
                continue;
            }

            switch (entry.Kind)
            {
                case MutationKind.Insert:
                    replacedSyncedRow = true;
                    current = Optional.Some(entry.Row!);
                    syncedBase = Optional<TRow>.None;
                    insertEpochBase = Optional.Some(entry.Row!);
                    break;
                case MutationKind.Delete:
                    replacedSyncedRow = true;
                    current = Optional<TRow>.None;
                    syncedBase = Optional<TRow>.None;
                    insertEpochBase = Optional<TRow>.None;
                    break;
                case MutationKind.Update:
                    if (!current.HasValue)
                    {
                        continue;
                    }

                    var entryOrder = (entry.Transaction.CreatedAt, entry.Transaction.Sequence);
                    if (entryOrder.CompareTo(earliestRemovedOrder) < 0)
                    {
                        if (entry.ExpectedPostImage.HasValue)
                        {
                            current = entry.ExpectedPostImage;
                        }
                        else
                        {
                            try
                            {
                                current = Optional.Some(entry.Change!(current.Value));
                            }
                            catch
                            {
                            }
                        }

                        continue;
                    }

                    TRow after;
                    try
                    {
                        after = entry.Change!(current.Value);
                    }
                    catch
                    {
                        continue;
                    }

                    (affectedTxs ??= new HashSet<LiveTransaction>(ReferenceEqualityComparer.Instance)).Add(entry.Transaction);
                    entry.OptimisticBefore = current;
                    entry.ExpectedPostImage = Optional.Some(after);
                    if (syncedBase.HasValue)
                    {
                        entry.Baseline = new DiffBaseline.Synced
                        {
                            ExpectedDiffs = ComputePropertyDiffs(syncedBase.Value, current.Value, after),
                        };
                    }
                    else if (insertEpochBase.HasValue)
                    {
                        (epochBaseByEntry ??= new Dictionary<TxEntry, TRow>(ReferenceEqualityComparer.Instance))[entry] = insertEpochBase.Value;
                        entry.Baseline = new DiffBaseline.InsertEpoch
                        {
                            EpochDiffs = ComputePropertyDiffs(insertEpochBase.Value, current.Value, after),
                            EpochOwnPropDiffs = ComputeOwnEpochPropDiffs(insertEpochBase.Value, syncedOpt, current.Value, after),
                        };
                    }
                    else
                    {
                        entry.Baseline = DiffBaseline.None.Instance;
                    }

                    current = Optional.Some(after);
                    break;
            }
        }

        if (affectedTxs is null)
        {
            return false;
        }

        // Refresh per-transaction final expectations for transactions whose entries were affected.
        foreach (var tx in affectedTxs)
        {
            if (!_byTransaction.TryGetValue(tx, out var txEntries))
            {
                continue;
            }

            var finalPost = Optional<TRow>.None;
            for (var j = 0; j < txEntries.Count; j++)
            {
                var staged = txEntries[j];
                if (!_keyComparer.Equals(staged.Key, key))
                {
                    continue;
                }

                finalPost = staged.Kind switch
                {
                    MutationKind.Insert => Optional.Some(staged.Row!),
                    MutationKind.Update => staged.ExpectedPostImage,
                    _ => Optional<TRow>.None,
                };
            }

            for (var j = 0; j < txEntries.Count; j++)
            {
                var staged = txEntries[j];
                if (!_keyComparer.Equals(staged.Key, key) || staged.Kind != MutationKind.Update)
                {
                    continue;
                }

                staged.TransactionFinalPostImage = finalPost;
                if (finalPost.HasValue && staged.OptimisticBefore.HasValue)
                {
                    if (syncedOpt.HasValue && staged.Baseline is DiffBaseline.Synced sb && sb.ExpectedDiffs is not null)
                    {
                        sb.FinalDiffs = ComputeFinalPropertyDiffs(syncedOpt.Value, txEntries, key, finalPost.Value, useEpochDiffs: false);
                    }
                    else if (staged.Baseline is DiffBaseline.InsertEpoch eb && eb.EpochDiffs is not null && epochBaseByEntry is not null && epochBaseByEntry.TryGetValue(staged, out var entryEpochBase))
                    {
                        eb.EpochFinalDiffs = ComputeFinalPropertyDiffs(entryEpochBase, txEntries, key, finalPost.Value, useEpochDiffs: true);
                    }
                    else if (staged.Baseline is DiffBaseline.Synced sbClear)
                    {
                        sbClear.FinalDiffs = null;
                    }
                    else if (staged.Baseline is DiffBaseline.InsertEpoch ebClear)
                    {
                        ebClear.EpochFinalDiffs = null;
                    }
                }

                if (syncedOpt.HasValue)
                {
                    staged.ExpectedMatchesInitialSynced = MatchesExpected(staged, syncedOpt.Value);
                    staged.FinalMatchesInitialSynced = MatchesFinal(staged, syncedOpt.Value);
                    if (staged.Baseline is DiffBaseline.InsertEpoch ebRef)
                    {
                        ebRef.EpochMatchesInitialSynced = MatchesPropertyDiffs(syncedOpt.Value, ebRef.EpochDiffs);
                        ebRef.EpochFinalMatchesInitialSynced = MatchesPropertyDiffs(syncedOpt.Value, ebRef.EpochFinalDiffs);
                    }
                }
                else
                {
                    staged.ExpectedMatchesInitialSynced = false;
                    staged.FinalMatchesInitialSynced = false;
                    if (staged.Baseline is DiffBaseline.InsertEpoch ebNoSync)
                    {
                        ebNoSync.EpochMatchesInitialSynced = false;
                        ebNoSync.EpochFinalMatchesInitialSynced = false;
                    }
                }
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

        // Echoes hold only while the current synced row still shows them; clear before re-evaluating.
        for (var i = 0; i < list.Count; i++)
        {
            list[i].EchoObserved = false;
        }

        ClearPropEchoes(list);

        if (!attachment.Rows.TryGetValue(key, out var synced))
        {
            for (var i = 0; i < list.Count; i++)
            {
                list[i].ExpectedMatchesInitialSynced = false;
                list[i].FinalMatchesInitialSynced = false;
                if (list[i].Baseline is DiffBaseline.InsertEpoch ebGone)
                {
                    ebGone.EpochMatchesInitialSynced = false;
                    ebGone.EpochFinalMatchesInitialSynced = false;
                    if (ebGone.EpochOwnPropDiffs is { } ownProps)
                    {
                        for (var p = 0; p < ownProps.Length; p++)
                        {
                            ownProps[p].MatchesBaseline = false;
                        }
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
            var syncedBaseline = candidate.Baseline as DiffBaseline.Synced;
            var diffExpected = MatchesPropertyDiffs(synced, syncedBaseline?.ExpectedDiffs);
            var matchesExpected = exactExpected || diffExpected;

            var exactFinal = candidate.TransactionFinalPostImage.HasValue && _options.Comparer.Equals(synced, candidate.TransactionFinalPostImage.Value);
            var diffFinal = MatchesPropertyDiffs(synced, syncedBaseline?.FinalDiffs);
            var matchesFinal = exactFinal || diffFinal;

            if (candidate.ExpectedMatchesInitialSynced && !matchesExpected)
            {
                candidate.ExpectedMatchesInitialSynced = false;
            }

            if (candidate.FinalMatchesInitialSynced && !matchesFinal)
            {
                candidate.FinalMatchesInitialSynced = false;
            }

            if (candidate.Baseline is DiffBaseline.InsertEpoch candEpoch)
            {
                if (candEpoch.EpochMatchesInitialSynced && !MatchesPropertyDiffs(synced, candEpoch.EpochDiffs))
                {
                    candEpoch.EpochMatchesInitialSynced = false;
                }

                if (candEpoch.EpochFinalMatchesInitialSynced && !MatchesPropertyDiffs(synced, candEpoch.EpochFinalDiffs))
                {
                    candEpoch.EpochFinalMatchesInitialSynced = false;
                }

                if (candEpoch.EpochOwnPropDiffs is { } candOwnProps)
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
                          IsEntryFenceSatisfiedUnderGate(candidate);
            var retainTombstone = HasActiveTombstoneUnderGate(list, i);
            if (candidate.Kind != MutationKind.Update)
            {
                if (!settled || retainTombstone)
                {
                    break;
                }

                continue;
            }

            if (candidate.Baseline is not DiffBaseline.InsertEpoch epochCand)
            {
                continue;
            }

            var matchesEpoch = MatchesPropertyDiffs(synced, epochCand.EpochDiffs);
            var matchesEpochFinal = MatchesPropertyDiffs(synced, epochCand.EpochFinalDiffs);
            var triggeredEpoch = !epochCand.EpochMatchesInitialSynced && matchesEpoch;
            var triggeredEpochFinal = !epochCand.EpochFinalMatchesInitialSynced && matchesEpochFinal;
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
                                              IsEntryFenceSatisfiedUnderGate(next);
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
                              IsEntryFenceSatisfiedUnderGate(candidate);
                if (!settled || HasActiveTombstoneUnderGate(list, i))
                {
                    break;
                }

                continue;
            }

            if (candidate.Baseline is not DiffBaseline.InsertEpoch { EpochOwnPropDiffs: { Length: > 0 } ownProps })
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
                    if (list[k].Baseline is DiffBaseline.InsertEpoch { EpochOwnPropDiffs: { } earlierProps })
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
            if (entry.Baseline is DiffBaseline.InsertEpoch { EpochOwnPropDiffs: { } props })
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
        private int _sourceReleased;
        private bool _streamSynced;

        public LiveSourceRef Source { get; } = source;

        public LiveSource<TRow, TKey> Created { get; } = created;

        public LiveContext? Context { get; set; }

        public bool UsesSubsets =>
            table._options.SyncMode == LiveSyncMode.OnDemand
            || (table._options.SyncMode == LiveSyncMode.Progressive && Created.SubsetLoader is not null);

        /// <summary>True once a full-table sync has landed (always follows <c>batch.IsSynced</c> in Eager; latches true in Progressive once full sync completes).</summary>
        public bool IsEagerSynced { get; private set; }

        public Dictionary<LiveSubset, ActiveSubsetEntry> ActiveSubsets { get; } = [];

        /// <summary>The source's rows (guarded by the scope's gate).</summary>
        public Dictionary<TKey, TRow> Rows { get; } = seed is not null
            ? seed.Rows.Select(r => r.Row).DistinctBy(table._options.KeySelector, table._keyComparer).ToDictionary(table._options.KeySelector, table._keyComparer)
            : carried ?? new(table._keyComparer);

        public bool IsSynced
        {
            get
            {
                if (IsTerminated)
                {
                    return false;
                }

                if (table._options.SyncMode == LiveSyncMode.OnDemand)
                {
                    if (!HasDelivered && ActiveSubsets.Count == 0)
                    {
                        return false;
                    }

                    foreach (var entry in ActiveSubsets.Values)
                    {
                        if (!entry.HasLoaded)
                        {
                            return false;
                        }
                    }

                    return true;
                }

                return _streamSynced;
            }
        }

        /// <summary>A batch was applied. Distinct from <see cref="IsSynced"/>, which a later termination clears.</summary>
        public bool HasDelivered { get; private set; }

        public void MarkSubsetDelivered() => HasDelivered = true;

        public Exception? Error { get; private set; }

        /// <summary>The source errored or completed: the rows are no longer kept current. Observing again starts a fresh source.</summary>
        public bool IsTerminated { get; private set; }

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public bool IsRetainedByAnySubset(TKey key)
        {
            foreach (var entry in ActiveSubsets.Values)
            {
                if (entry.RetainedKeys.Contains(key))
                {
                    return true;
                }
            }

            return false;
        }

        public void ReleaseSubsetHandles()
        {
            if (ActiveSubsets.Count == 0)
            {
                return;
            }

            var handles = new List<IDisposable>(ActiveSubsets.Count);
            foreach (var entry in ActiveSubsets.Values)
            {
                entry.TransitionToReleased();
                if (entry.UpstreamHandle is { } h)
                {
                    entry.UpstreamHandle = null;
                    handles.Add(h);
                }
            }

            ActiveSubsets.Clear();
            if (handles.Count > 0)
            {
                table._scope.AfterExit(() =>
                {
                    foreach (var h in handles)
                    {
                        try
                        {
                            h.Dispose();
                        }
                        catch (Exception)
                        {
                        }
                    }
                });
            }
        }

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
            var mode = table._options.SyncMode;

            // In OnDemand mode (and in Progressive mode before full sync completes, e.g. an initial non-synced batch),
            // full-table reset batches on Batches must not populate unrequested rows or wipe loaded subset snapshots.
            if (mode == LiveSyncMode.OnDemand && Created.SubsetLoader is not null && batch.IsReset)
            {
                // The source starts over, and loads the subsets again. Their rows stay on screen, but don't answer new queries.
                foreach (var entry in ActiveSubsets.Values)
                {
                    entry.IsMissingRows |= entry.HasLoaded;
                }

                _streamSynced = batch.IsSynced;
                HasDelivered = true;
                return changed;
            }

            if (mode == LiveSyncMode.Progressive && Created.SubsetLoader is not null && !IsEagerSynced && batch.IsReset && !batch.IsSynced)
            {
                _streamSynced = false;
                HasDelivered = true;
                return changed;
            }

            if (UsesSubsets && !IsEagerSynced && !batch.IsReset)
            {
                // Incremental live changes while operating on subsets: filter upserts against active subsets (or active
                // optimistic transactions awaiting echo), respecting Limit / Offset windowing and evicting unretained rows.
                var resolver = table._options.GetColumnResolver(table._registration.Factory.RowTypeInfo);
                var upsertsByKey = new Dictionary<TKey, TRow>(table._keyComparer);
                foreach (var row in batch.Upserts)
                {
                    upsertsByKey[keySelector(row)] = row;
                }

                var deleteSet = batch.Deletes.Count > 0
                    ? new HashSet<TKey>(batch.Deletes, table._keyComparer)
                    : null;
                var possiblyEvicted = new HashSet<TKey>(table._keyComparer);

                foreach (var entry in ActiveSubsets.Values)
                {
                    if (deleteSet is not null)
                    {
                        foreach (var delKey in batch.Deletes)
                        {
                            if (entry.RetainedKeys.Remove(delKey))
                            {
                                entry.IsMissingRows |= entry.IsWindowed;
                                possiblyEvicted.Add(delKey);
                            }
                        }
                    }

                    if (entry.Subset.Offset is > 0)
                    {
                        // Offset-paged subsets rely on server-evaluated page membership; update, restore, or evict keys
                        // known to belong to this server page.
                        foreach (var (key, row) in upsertsByKey)
                        {
                            var matched = entry.Subset.Where is null || LiveSubsetEvaluator.EvaluateNode(row, entry.Subset.Where, resolver);
                            if (entry.ServerPageKeys.Contains(key) && matched)
                            {
                                entry.RetainedKeys.Add(key);
                            }
                            else if (entry.RetainedKeys.Remove(key))
                            {
                                entry.IsMissingRows = true;
                                possiblyEvicted.Add(key);
                            }
                        }
                    }
                    else if (entry.Subset.Limit is not null)
                    {
                        var candidates = new Dictionary<TKey, TRow>(table._keyComparer);
                        foreach (var retainedKey in entry.RetainedKeys)
                        {
                            if (deleteSet?.Contains(retainedKey) == true)
                            {
                                continue;
                            }

                            if (upsertsByKey.TryGetValue(retainedKey, out var updatedRow))
                            {
                                entry.IsMissingRows |= entry.Subset.Where is not null
                                    && !LiveSubsetEvaluator.EvaluateNode(updatedRow, entry.Subset.Where, resolver);
                                candidates[retainedKey] = updatedRow;
                            }
                            else if (Rows.TryGetValue(retainedKey, out var existingRow))
                            {
                                candidates[retainedKey] = existingRow;
                            }
                        }

                        foreach (var (key, row) in upsertsByKey)
                        {
                            candidates[key] = row;
                        }

                        var keyTieBreaker = Comparer<TRow>.Create((a, b) =>
                            Comparer<TKey>.Default.Compare(keySelector(a), keySelector(b)));
                        var windowed = LiveSubsetEvaluator.Evaluate(candidates.Values, entry.Subset, resolver, keyTieBreaker);
                        var nextRetained = new HashSet<TKey>(table._keyComparer);
                        foreach (var row in windowed)
                        {
                            nextRetained.Add(keySelector(row));
                        }

                        foreach (var oldKey in entry.RetainedKeys)
                        {
                            if (!nextRetained.Contains(oldKey))
                            {
                                possiblyEvicted.Add(oldKey);
                            }
                        }

                        entry.RetainedKeys = nextRetained;
                    }
                    else
                    {
                        foreach (var (key, row) in upsertsByKey)
                        {
                            var matched = entry.Subset.Where is null || LiveSubsetEvaluator.EvaluateNode(row, entry.Subset.Where, resolver);
                            if (matched)
                            {
                                entry.RetainedKeys.Add(key);
                            }
                            else if (entry.RetainedKeys.Remove(key))
                            {
                                possiblyEvicted.Add(key);
                            }
                        }
                    }
                }

                foreach (var (key, row) in upsertsByKey)
                {
                    var retain = IsRetainedByAnySubset(key) || table._transactions.ContainsKey(key);
                    if (retain)
                    {
                        possiblyEvicted.Remove(key);
                        if (!Rows.TryGetValue(key, out var current) || !comparer.Equals(current, row))
                        {
                            Rows[key] = row;
                            changed.Add(key);
                        }
                    }
                    else if (Rows.Remove(key))
                    {
                        possiblyEvicted.Remove(key);
                        changed.Add(key);
                    }
                }

                if (deleteSet is not null)
                {
                    foreach (var delKey in batch.Deletes)
                    {
                        possiblyEvicted.Remove(delKey);
                        if (Rows.Remove(delKey))
                        {
                            changed.Add(delKey);
                        }
                    }
                }

                foreach (var evictedKey in possiblyEvicted)
                {
                    if (!IsRetainedByAnySubset(evictedKey) && !table._transactions.ContainsKey(evictedKey) && Rows.Remove(evictedKey))
                    {
                        changed.Add(evictedKey);
                    }
                }

                _streamSynced = batch.IsSynced;
                HasDelivered = true;
                return changed;
            }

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

            _streamSynced = batch.IsSynced;
            if (batch.IsSynced && (mode == LiveSyncMode.Eager || (mode == LiveSyncMode.Progressive && batch.IsReset)))
            {
                IsEagerSynced = true;
                if (mode == LiveSyncMode.Progressive)
                {
                    // Full snapshot has landed: release temporary subset handles and stay eager from here on.
                    ReleaseSubsetHandles();
                }
            }

            HasDelivered = true;
            return changed;
        }

        public void Terminate(Exception? error)
        {
            IsTerminated = true;
            _streamSynced = false;
            Error ??= error;
            ReleaseSubsetHandles();
        }

        /// <summary>Unsubscribes and disposes the source. An asynchronous dispose is observed, not awaited.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            ReleaseSource();
        }

        /// <summary>Unsubscribes and disposes the underlying source without discarding cached rows.</summary>
        public void ReleaseSource()
        {
            if (Interlocked.Exchange(ref _sourceReleased, 1) != 0)
            {
                return;
            }

            foreach (var entry in ActiveSubsets.Values)
            {
                entry.TransitionToReleased();
                try
                {
                    entry.UpstreamHandle?.Dispose();
                }
                catch (Exception)
                {
                }

                entry.UpstreamHandle = null;
            }

            ActiveSubsets.Clear();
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

    // ---- query-driven subset registry ---------------------------------------------------------------------------

    IDisposable ILiveSubsetTable<TRow, TKey>.AcquireSubsetUnderGate(
        LiveSubset subset,
        Action onLoaded,
        Action<Exception> onError,
        out bool alreadyLoaded)
    {
        var lease = new TableSubsetLease(subset, onLoaded, onError);
        _subsetLeases.Add(lease);
        if (_life == TableLife.Live && IsCurrent(_attachment))
        {
            BindSubsetLeaseUnderGate(_attachment!, lease);
        }

        alreadyLoaded = lease.NotifiedLoaded;
        return Disposable.Create(() => ReleaseSubsetLease(lease));
    }

    private void RebindSubsetLeasesUnderGate(Attachment attachment)
    {
        if (_subsetLeases.Count == 0 || !IsCurrent(attachment))
        {
            return;
        }

        // Snapshot list in case callbacks modify leases re-entrantly.
        var snapshot = _subsetLeases.ToArray();
        foreach (var lease in snapshot)
        {
            if (lease.IsDisposed)
            {
                continue;
            }

            lease.BoundEntry = null;
            BindSubsetLeaseUnderGate(attachment, lease);
        }
    }

    private void NotifyAllLeasesLoadedUnderGate(Attachment attachment)
    {
        if (_subsetLeases.Count == 0 || !ReferenceEquals(attachment, _attachment))
        {
            return;
        }

        var snapshot = _subsetLeases.ToArray();
        foreach (var lease in snapshot)
        {
            if (!lease.IsDisposed)
            {
                lease.NotifySnapshot();
            }
        }
    }

    private void BindSubsetLeaseUnderGate(Attachment attachment, TableSubsetLease lease)
    {
        if (lease.IsDisposed || attachment.IsDisposed || attachment.IsTerminated)
        {
            return;
        }

        var mode = _options.SyncMode;
        if (mode == LiveSyncMode.Eager || (mode == LiveSyncMode.Progressive && (attachment.IsEagerSynced || attachment.Created.SubsetLoader is null)))
        {
            if (attachment.IsSynced || attachment.IsEagerSynced)
            {
                lease.NotifySnapshot();
            }

            return;
        }

        if (attachment.Created.SubsetLoader is not { } loader)
        {
            var err = new NotSupportedException(
                $"The source '{attachment.Created.Sync.GetType().Name}' for {typeof(TRow).Name} does not implement ILiveSubsetLoader<{typeof(TRow).Name}, {typeof(TKey).Name}> required for OnDemand sync.");
            SetLocalError(err);
            lease.NotifyError(err);
            return;
        }

        if (attachment.ActiveSubsets.TryGetValue(lease.Subset, out var existing))
        {
            existing.Leases.Add(lease);
            lease.BoundEntry = existing;
            if (existing.HasLoaded && existing.IsMissingRows)
            {
                // What is left would pass for the whole result. The source knows whether the rest is on its way.
                SubscribeSubsetUnderGate(attachment, existing, lease, loader);
                return;
            }

            switch (existing.State)
            {
                case SubsetEntryState.Loaded loaded:
                    lease.NotifySnapshot();
                    if (loaded.PostLoadError is { } postErr)
                    {
                        lease.NotifyError(postErr);
                    }

                    break;
                case SubsetEntryState.Faulted faulted:
                    lease.NotifyError(faulted.Error);
                    break;
            }

            return;
        }

        var entry = new ActiveSubsetEntry(lease.Subset, _keyComparer);
        entry.Leases.Add(lease);
        lease.BoundEntry = entry;
        attachment.ActiveSubsets[lease.Subset] = entry;
        PublishStatusContained();
        SubscribeSubsetUnderGate(attachment, entry, lease, loader);
    }

    private void SubscribeSubsetUnderGate(
        Attachment attachment,
        ActiveSubsetEntry entry,
        TableSubsetLease lease,
        ILiveSubsetLoader<TRow, TKey> loader)
    {
        try
        {
            (loader as IColumnAwareSubsetLoader<TRow>)?.SetColumnResolver(ColumnResolver);
            var handle = loader.SubscribeSubset(
                lease.Subset,
                rows => _scope.Post(() => OnSubsetSnapshot(attachment, entry, rows)),
                err => _scope.Post(() => OnSubsetError(attachment, entry, err)));
            var unneeded = handle;
            if (!entry.IsReleased && !attachment.IsDisposed && !attachment.IsEagerSynced)
            {
                unneeded = entry.UpstreamHandle;
                entry.UpstreamHandle = handle;
            }

            if (unneeded is not null)
            {
                _scope.AfterExit(() =>
                {
                    try
                    {
                        unneeded.Dispose();
                    }
                    catch (Exception)
                    {
                    }
                });
            }

            if (ReferenceEquals(entry.UpstreamHandle, handle))
            {
                ApplyPreSyncSubsetRowsUnderGate(attachment, entry, loader);
            }
        }
        catch (Exception ex)
        {
            entry.RecordError(ex);
            SetLocalError(ex);
            lease.NotifyError(ex);
        }
    }

    private void ApplyPreSyncSubsetRowsUnderGate(Attachment attachment, ActiveSubsetEntry entry, ILiveSubsetLoader<TRow, TKey> loader)
    {
        if (entry.HasLoaded
            || entry.IsReleased
            || attachment.IsDisposed
            || attachment.IsTerminated
            || attachment.IsEagerSynced
            || loader is not IPreSyncSubsetLoader<TRow> preSync
            || preSync.TryGetPreSyncRows(entry.Subset) is not { Count: > 0 } preRows)
        {
            return;
        }

        List<TKey>? changed = null;
        foreach (var row in preRows)
        {
            var key = _options.KeySelector(row);
            entry.RetainedKeys.Add(key);
            if (!attachment.Rows.TryGetValue(key, out var current) || !_options.Comparer.Equals(current, row))
            {
                attachment.Rows[key] = row;
                (changed ??= []).Add(key);
            }
        }

        if (changed is { Count: > 0 } && ReferenceEquals(attachment, _attachment) && IsCurrent(attachment))
        {
            Recompute(changed);
        }
    }

    private void ReleaseSubsetLease(TableSubsetLease lease)
    {
        using (_scope.Enter())
        {
            if (lease.IsDisposed)
            {
                return;
            }

            lease.IsDisposed = true;
            _subsetLeases.Remove(lease);
            var entry = lease.BoundEntry;
            lease.BoundEntry = null;
            if (entry is null)
            {
                return;
            }

            entry.Leases.Remove(lease);
            if (entry.Leases.Count > 0 || entry.IsReleased)
            {
                return;
            }

            entry.TransitionToReleased();
            var handle = entry.UpstreamHandle;
            entry.UpstreamHandle = null;
            if (handle is not null)
            {
                _scope.AfterExit(() =>
                {
                    try
                    {
                        handle.Dispose();
                    }
                    catch (Exception)
                    {
                    }
                });
            }

            var attachment = _attachment;
            if (attachment is null || !attachment.ActiveSubsets.TryGetValue(entry.Subset, out var currentEntry) || !ReferenceEquals(currentEntry, entry))
            {
                return;
            }

            attachment.ActiveSubsets.Remove(entry.Subset);
            if (_options.SyncMode == LiveSyncMode.OnDemand && !attachment.IsEagerSynced && _life == TableLife.Live)
            {
                List<TKey>? evicted = null;
                foreach (var key in entry.RetainedKeys)
                {
                    if (!attachment.IsRetainedByAnySubset(key) && !_transactions.ContainsKey(key) && attachment.Rows.Remove(key))
                    {
                        (evicted ??= []).Add(key);
                    }
                }

                entry.RetainedKeys.Clear();
                if (evicted is { Count: > 0 })
                {
                    Recompute(evicted);
                }
            }

            PublishStatusContained();
        }
    }

    private void OnSubsetSnapshot(Attachment attachment, ActiveSubsetEntry entry, IReadOnlyList<TRow> rows)
    {
        using (_scope.Enter())
        {
            if (attachment.IsDisposed || attachment.IsTerminated || entry.IsReleased || _life == TableLife.TornDown)
            {
                return;
            }

            if (_options.SyncMode == LiveSyncMode.Progressive && attachment.IsEagerSynced)
            {
                entry.MarkLoaded();
                foreach (var lease in entry.Leases.ToArray())
                {
                    lease.NotifySnapshot();
                }

                return;
            }

            List<TKey> changed = [];
            try
            {
                var keySelector = _options.KeySelector;
                var comparer = _options.Comparer;
                var nextKeys = new HashSet<TKey>(_keyComparer);
                var staged = new Dictionary<TKey, TRow>(_keyComparer);
                foreach (var row in rows)
                {
                    var key = keySelector(row);
                    nextKeys.Add(key);
                    staged[key] = row;
                }

                var previousKeys = entry.RetainedKeys;
                entry.RetainedKeys = nextKeys;
                entry.ServerPageKeys = new HashSet<TKey>(nextKeys, _keyComparer);

                foreach (var (key, row) in staged)
                {
                    if (!attachment.Rows.TryGetValue(key, out var current) || !comparer.Equals(current, row))
                    {
                        attachment.Rows[key] = row;
                        changed.Add(key);
                    }
                }

                if (_options.SyncMode == LiveSyncMode.OnDemand && !attachment.IsEagerSynced)
                {
                    foreach (var oldKey in previousKeys)
                    {
                        if (!nextKeys.Contains(oldKey)
                            && !attachment.IsRetainedByAnySubset(oldKey)
                            && !_transactions.ContainsKey(oldKey)
                            && attachment.Rows.Remove(oldKey))
                        {
                            changed.Add(oldKey);
                        }
                    }
                }

                entry.MarkLoaded();
                attachment.MarkSubsetDelivered();
            }
            catch (Exception ex)
            {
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
                    _needsRecompute = true;
                }
                else if (_needsRecompute)
                {
                    _needsRecompute = false;
                    RecomputeAll();
                }
                else if (changed.Count > 0)
                {
                    Recompute(changed);
                }
            }
            catch (Exception ex)
            {
                SetLocalError(ex);
            }

            foreach (var lease in entry.Leases.ToArray())
            {
                lease.NotifySnapshot();
            }

            NotifyOverlayKeyCountIfChangedUnderGate();
            PublishStatusContained();
        }

        DrainMultiTableAborts();
    }

    private void NotifyOverlayKeyCountIfWidenedUnderGate()
    {
        if (_recomputeDepth == 0 && _transactions.Count > _lastNotifiedOverlayCount)
        {
            NotifyOverlayKeyCountIfChangedUnderGate();
        }
    }

    private void NotifyOverlayKeyCountIfChangedUnderGate()
    {
        if (_notifyingOverlayCount)
        {
            return;
        }

        if (_life != TableLife.Live || _overlayCountListeners.Count == 0)
        {
            _lastNotifiedOverlayCount = _transactions.Count;
            return;
        }

        _notifyingOverlayCount = true;
        try
        {
            while (_life == TableLife.Live && _lastNotifiedOverlayCount != _transactions.Count)
            {
                var count = _transactions.Count;
                _lastNotifiedOverlayCount = count;
                if (_overlayCountListeners.Count == 0)
                {
                    break;
                }

                var snapshot = _overlayCountListeners.ToArray();
                foreach (var listener in snapshot)
                {
                    try
                    {
                        listener(count);
                    }
                    catch (Exception ex)
                    {
                        SetLocalError(ex);
                    }
                }
            }
        }
        finally
        {
            _notifyingOverlayCount = false;
        }
    }

    private void OnSubsetError(Attachment attachment, ActiveSubsetEntry entry, Exception error)
    {
        using (_scope.Enter())
        {
            if (attachment.IsDisposed || attachment.IsTerminated || entry.IsReleased || _life == TableLife.TornDown)
            {
                return;
            }

            entry.RecordError(error);
            if (ReferenceEquals(attachment, _attachment))
            {
                SetLocalError(error);
            }

            foreach (var lease in entry.Leases.ToArray())
            {
                lease.NotifyError(error);
            }
        }
    }

    private sealed class TableSubsetLease(
        LiveSubset subset,
        Action onLoaded,
        Action<Exception> onError)
    {
        public LiveSubset Subset { get; } = subset;

        public ActiveSubsetEntry? BoundEntry { get; set; }

        public bool IsDisposed { get; set; }

        public bool NotifiedLoaded { get; private set; }

        public void NotifySnapshot()
        {
            if (IsDisposed)
            {
                return;
            }

            NotifiedLoaded = true;
            try
            {
                onLoaded();
            }
            catch (Exception)
            {
            }
        }

        public void NotifyError(Exception error)
        {
            if (IsDisposed)
            {
                return;
            }

            try
            {
                onError(error);
            }
            catch (Exception)
            {
            }
        }
    }

    private abstract record SubsetEntryState
    {
        public sealed record Loading : SubsetEntryState;

        public sealed record Loaded(Exception? PostLoadError = null) : SubsetEntryState;

        public sealed record Faulted(Exception Error) : SubsetEntryState;

        public sealed record Released : SubsetEntryState;
    }

    private sealed class ActiveSubsetEntry(LiveSubset subset, EqualityComparer<TKey> keyComparer)
    {
        public LiveSubset Subset { get; } = subset;

        public List<TableSubsetLease> Leases { get; } = [];

        public HashSet<TKey> RetainedKeys { get; set; } = new(keyComparer);

        public HashSet<TKey> ServerPageKeys { get; set; } = new(keyComparer);

        public IDisposable? UpstreamHandle { get; set; }

        public SubsetEntryState State { get; private set; } = new SubsetEntryState.Loading();

        public bool HasLoaded => State is SubsetEntryState.Loaded;

        public bool IsReleased => State is SubsetEntryState.Released;

        public bool IsWindowed => Subset.Limit is not null || Subset.Offset is > 0;

        /// <summary>What is retained is not the result until the next snapshot: a row of a window is gone, or the source starts over.</summary>
        public bool IsMissingRows { get; set; }

        public void MarkLoaded()
        {
            if (State is not SubsetEntryState.Released)
            {
                State = new SubsetEntryState.Loaded();
                IsMissingRows = false;
            }
        }

        public void RecordError(Exception error)
        {
            State = State switch
            {
                SubsetEntryState.Released => State,
                SubsetEntryState.Loaded => new SubsetEntryState.Loaded(error),
                _ => new SubsetEntryState.Faulted(error),
            };
        }

        public void TransitionToReleased() => State = new SubsetEntryState.Released();
    }

    private sealed class SetComparer : IEqualityComparer<IReadOnlySet<TKey>>
    {
        public static readonly SetComparer Instance = new();

        public bool Equals(IReadOnlySet<TKey>? x, IReadOnlySet<TKey>? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.Count == y.Count && x.SetEquals(y));

        public int GetHashCode(IReadOnlySet<TKey> obj) => obj.Count;
    }
}
