using System.Reactive.Disposables;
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
internal sealed class LiveTable<TRow, TKey> : ILiveTable<TRow, TKey>, ILiveTableSeeding<TRow>, IDisposable
    where TRow : notnull
    where TKey : notnull
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());
    private static readonly LiveContext AnonymousContext = new(Anonymous);
    private static long s_sequence;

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
    private bool _pendingDirty;
    private List<(TxEntry Entry, Exception Error)>? _failed;
    private List<TxEntry>? _completed;
    private Attachment? _rollbackAttachment;
    private LiveContext? _rollbackContext;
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

    private LiveTransaction Mutate(MutationKind kind, TKey key, TRow? row, Func<TRow, TRow>? change)
    {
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

                    break;
                default:
                    if (!original.HasValue)
                    {
                        throw new KeyNotFoundException($"No visible {typeof(TRow).Name} with key '{key}'.");
                    }

                    break;
            }

            var transaction = new LiveTransaction(Interlocked.Increment(ref s_sequence), _time.GetUtcNow());
            transaction.SetState(LiveTransactionState.Persisting);
            entry = new TxEntry(transaction, key, kind, row, change);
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
                Context = _context,
            };
        }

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
    private void Complete(TxEntry entry)
    {
        using (_scope.Enter())
        {
            if (RemoveTransaction(entry))
            {
                _pendingDirty = true;
                (_completed ??= []).Add(entry);
                Recompute([entry.Key]);
                if (_life != TableLife.Live)
                {
                    FlushPending();
                    FlushCompleted();
                }
            }
            else if (!IsQueuedFailure(entry))
            {
                // Not tracked any more (the table was disposed): nothing shows it, so it can complete now. One already
                // dropped by a context switch or a rollback stays failed.
                entry.Transaction.TryComplete();
            }
        }

        UpdateAttachment();
    }

    /// <summary>Rollback (spec §6.3).</summary>
    private void Fail(TxEntry entry, Exception error)
    {
        using (_scope.Enter())
        {
            if (RollBack(entry, error))
            {
                Recompute([entry.Key]);
                if (_life != TableLife.Live)
                {
                    FlushPending();
                    FlushFailures();
                }
            }
            else if (!IsQueuedFailure(entry))
            {
                // No longer tracked (the table was disposed, or already failed): nothing is shown for it, but IsPersisted
                // must still resolve. One queued by a rollback or a context switch keeps that error.
                entry.Transaction.TryFail(error);
            }
        }

        UpdateAttachment();
    }

    /// <summary>
    /// Removes a failed transaction and every other <c>Pending</c> one on its key (one level) and marks the pending
    /// state dirty for publication once the caches show the rollback (<see cref="FlushPending"/>). The task is failed
    /// only after the caches show the rollback (<see cref="FlushFailures"/>), so a continuation never observes the
    /// dropped overlay. Returns whether the transaction was still active.
    /// </summary>
    private bool RollBack(TxEntry entry, Exception error)
    {
        var removed = RemoveTransaction(entry);
        if (removed && _transactions.TryGetValue(entry.Key, out var list))
        {
            foreach (var other in list.Where(e => e.Transaction.State == LiveTransactionState.Pending).ToList())
            {
                RemoveTransaction(other);
                (_failed ??= []).Add((other, error));
            }
        }

        if (removed)
        {
            _pendingDirty = true;
            (_failed ??= []).Add((entry, error));
        }

        return removed;
    }

    private bool IsQueuedFailure(TxEntry entry) => _failed?.Exists(f => ReferenceEquals(f.Entry, entry)) == true;

    /// <summary>Publishes deferred pending state changes once the rollback is visible in the caches.</summary>
    private void FlushPending()
    {
        if (!_pendingDirty)
        {
            return;
        }

        _pendingDirty = false;
        PublishPending();
    }

    /// <summary>Completes the transactions <see cref="Complete"/> removed. Call after the handoff is visible in the caches.</summary>
    private void FlushCompleted()
    {
        if (_completed is not { Count: > 0 } completed)
        {
            return;
        }

        _completed = null;
        foreach (var entry in completed)
        {
            entry.Transaction.TryComplete();
        }
    }

    /// <summary>Fails the transactions <see cref="RollBack"/> removed. Call after the rollback is visible in the caches.</summary>
    private void FlushFailures()
    {
        if (_failed is not { Count: > 0 } failed)
        {
            return;
        }

        _failed = null;
        foreach (var (entry, error) in failed)
        {
            entry.Transaction.TryFail(error);
        }
    }

    /// <summary>
    /// Drops every transaction on a context switch. The overlay is removed against the still-attached source (its
    /// synced rows stay until the switch replaces them) and only then are the tasks failed, before any attach: a handler
    /// that finishes during the switch finds its transaction already failed. Call under the scope's gate.
    /// </summary>
    private void FailAllTransactions()
    {
        if (_recomputeDepth > 0 && IsCurrent(_attachment))
        {
            _rollbackAttachment ??= _attachment;
            _rollbackContext ??= _context;
        }

        if (_transactions.Count == 0)
        {
            return;
        }

        var all = _transactions.Values.SelectMany(l => l).ToList();
        _transactions.Clear();
        _transactionCount = 0;
        _pendingDirty = true;
        foreach (var entry in all)
        {
            (_failed ??= []).Add((entry, new LiveContextChangedException()));
        }

        // Fails them once the caches no longer show the overlay (or after the outer pass, if this call is nested). Only
        // the keys that had transactions: everything else is reconciled by the switch.
        Recompute(all.Select(e => e.Key).Distinct(_keyComparer).ToList());
        if (_life != TableLife.Live)
        {
            FlushPending();
            FlushFailures();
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
        _transactionCount++;

        static int Compare(TxEntry a, TxEntry b)
        {
            var c = a.Transaction.CreatedAt.CompareTo(b.Transaction.CreatedAt);
            return c != 0 ? c : a.Transaction.Sequence.CompareTo(b.Transaction.Sequence);
        }
    }

    private bool RemoveTransaction(TxEntry entry)
    {
        if (!_transactions.TryGetValue(entry.Key, out var list) || !list.Remove(entry))
        {
            return false;
        }

        if (list.Count == 0)
        {
            _transactions.Remove(entry.Key);
        }

        _transactionCount--;
        return true;
    }

    private void PublishPending()
    {
        if (_life == TableLife.TornDown)
        {
            return;
        }

        _pendingCount.Set(_transactionCount);
        _pendingKeys.Set(new HashSet<TKey>(_transactions.Keys, _keyComparer));
    }

    // ---- overlay ------------------------------------------------------------------------------------------------

    /// <summary>The effective row before visibility: synced row with the key's transactions replayed (spec §6.3).</summary>
    private Optional<TRow> ComputeRaw(TKey key, out bool optimistic)
    {
        optimistic = false;
        var sourceAttachment = _rollbackAttachment ?? (IsCurrent(_attachment) ? _attachment : null);
        var row = sourceAttachment is not null && sourceAttachment.Rows.TryGetValue(key, out var synced)
            ? Optional.Some(synced)
            : Optional<TRow>.None;
        if (!_transactions.TryGetValue(key, out var list))
        {
            return row;
        }

        foreach (var entry in list)
        {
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
    private Optional<TRow> ComputeSafe(TKey key, out bool optimistic)
    {
        while (true)
        {
            try
            {
                return ComputeRaw(key, out optimistic);
            }
            catch (PoisonedTransactionException poisoned)
            {
                RollBack(poisoned.Entry, poisoned.InnerException!);
                if (_transactionCount == 0)
                {
                    QueueAttachmentCheck();
                }
            }
        }
    }

    private bool IsVisible(TRow row) =>
        _options.VisibleWhen is not { } predicate || ((_rollbackContext ?? _context) is { } context && predicate(context, row));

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

        var pending = keys;
        for (var pass = 0; pass < 8 && _life == TableLife.Live; pass++)
        {
            if (_attachment is not null && !IsCurrent(_attachment) && _resolved is not null && _rollbackAttachment is null)
            {
                // _resolved moved to a new source whose Create hasn't installed yet: keep the outgoing rows on screen
                // until that install publishes the single diff (spec §4.4).
                _deferredRecompute = true;
                FlushPending();
                FlushCompleted();
                FlushFailures();
                break;
            }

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

            if (_rollbackAttachment is not null)
            {
                _rollbackAttachment = null;
                _rollbackContext = null;
                if (_attachment is not null && !IsCurrent(_attachment) && _resolved is not null)
                {
                    _deferredRecompute = true;
                }
            }

            // Pending status and continuations run only once the settled state is in the caches. Either may re-enter.
            FlushPending();
            FlushCompleted();
            FlushFailures();
            if (!_recomputeDirty && !_pendingDirty && _completed is not { Count: > 0 } && _failed is not { Count: > 0 })
            {
                break;
            }

            pending = SnapshotKeys();
        }

        if (_life == TableLife.Live)
        {
            _rollbackAttachment = null;
            _rollbackContext = null;
            FlushPending();
            FlushCompleted();
            FlushFailures();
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

        if (_rollbackAttachment is { } rollbackAttachment)
        {
            keys.UnionWith(rollbackAttachment.Rows.Keys);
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
        _contextSubscription.Disposable = _liveContext.Context.Subscribe(new ConcurrentContextObserver(OnContext, OnContextError));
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
            var previous = _resolved;
            _resolved = null;
            _contextError = error;
            _attachError = null;
            if (previous is not null)
            {
                FailAllTransactions();
            }

            _rollbackAttachment = null;
            _rollbackContext = null;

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

        var shouldUpdateAttachment = false;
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
            var ticket = ++_contextApplyTicket;
            var previous = _resolved;
            if (previous is not null && (resolved is null || !previous.Equals(resolved)))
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
                _attachError = null;
            }

            _context = context;
            _resolved = resolved;
            _contextError = failure;
            if (resolved is null)
            {
                // Resolving failed (fail closed): empty the view immediately, even if an earlier switch is still inside
                // Create.
                _rollbackAttachment = null;
                _rollbackContext = null;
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
                _rollbackAttachment = null;
                _rollbackContext = null;
                _deferredRecompute = false;
                RecomputeAll();
            }

            if (_life != TableLife.Live || _contextFaulted || ticket != _contextApplyTicket)
            {
                return;
            }

            PublishStatus();
            shouldUpdateAttachment = _life == TableLife.Live && !_contextFaulted && ticket == _contextApplyTicket;
        }

        if (shouldUpdateAttachment)
        {
            UpdateAttachment();
        }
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
        Attachment? detached = null;
        using (_scope.Enter())
        {
            LiveSourceRef? wanted = _life == TableLife.Live && (_holders > 0 || _transactionCount > 0) ? _resolved : null;
            var current = _attachment;
            if (wanted is not null && wanted.Equals(_creating))
            {
                // Already being created; that create installs it.
                return;
            }

            if (Equals(wanted, current?.Source))
            {
                _rollbackAttachment = null;
                _rollbackContext = null;
                if (_creating is not null)
                {
                    // The switch swung back to the attached source before its create finished: overtake it.
                    _attachGeneration++;
                    _creating = null;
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
                _creating = null;
                detached = current;
                _attachment = null;
                _rollbackAttachment = null;
                _rollbackContext = null;
                _attachError = null;
                _deferredRecompute = false;
                RecomputeAll();
                PublishStatusContained();
            }
            else
            {
                desired = wanted;
                generation = ++_attachGeneration;
                _creating = desired;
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
            CreateAndInstall(desired, generation, seed);
        }
        else
        {
            // Inside the gate (a deferred check): create once this thread has left it.
            _scope.AfterExit(() => CreateAndInstall(desired, generation, seed));
        }
    }

    /// <summary>Creates the source outside the gate, then installs it inside, unless a newer switch overtook it.</summary>
    private void CreateAndInstall(LiveSourceRef desired, long generation, LiveSeed<TRow>? seed)
    {
        Attachment? next = null;
        Exception? attachError = null;
        try
        {
            next = Attach(desired, seed);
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
                _creating = null;
                release = _attachment;
                _attachment = next;
                _rollbackAttachment = null;
                _rollbackContext = null;
                _attachError = attachError;
                if (next is not null)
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
    private Attachment Attach(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        var usableSeed = seed is not null && string.Equals(seed.SourceKey, source.Key, StringComparison.Ordinal) ? seed : null;
        var created = _registration.Factory.Create(source, usableSeed);
        Attachment? attachment = null;
        try
        {
            attachment = new Attachment(this, source, created, usableSeed);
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
            _transactionCount = 0;
            FlushFailures();
        }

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
