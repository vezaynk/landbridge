using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Security.Claims;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// The scoped table (spec §4.2, §6): the current pooled collection, restricted by <c>VisibleWhen</c>, with this scope's
/// optimistic overlay on top.
/// </summary>
/// <remarks>
/// <para>
/// The table holds a reference on its collection only while it is in use: while anything is subscribed to one of its
/// observables or a transaction is in flight (spec §4.1, §8.2). <see cref="Lookup"/>, the mutations and
/// <see cref="CreateSeed"/> attach temporarily when nothing else holds it.
/// </para>
/// <para>
/// Threading: the table's state is guarded by its scope's gate (<see cref="LiveScope"/>), shared by every table of the
/// scope, so a scope runs one thing at a time. The collection's deliveries are posted to the gate and never wait for it.
/// The gate is not held while calling into the pool or subscribing to a collection. Collection switches are
/// <c>Idle</c>, <c>Running</c>, or <c>Again</c>: a switch requested while another runs is picked up by the running
/// one, which also finishes disposal.
/// </para>
/// <para>
/// Failure isolation: the collection is shared by every scope, so nothing this table runs (its subscribers, update
/// lambdas, <c>VisibleWhen</c>, the comparer) may throw back into the collection's delivery. Subscriber and predicate
/// failures surface as this table's <see cref="Error"/>; a throwing update lambda fails its own transaction. Identity
/// failures fail closed: no source, no rows, pending transactions failed.
/// </para>
/// </remarks>
internal sealed class LiveTable<TRow, TKey> : ILiveTable<TRow, TKey>, ILiveTableSeeding<TRow>, IDisposable
    where TRow : notnull
    where TKey : notnull
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());
    private static long s_sequence;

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
    private readonly CancellationTokenSource _cts = new();
    private readonly SingleAssignmentDisposable _identitySubscription = new();

    private int _transactionCount;
    private int _holders;
    private bool _initialized;
    private TableLife _life;
    private AttachmentSwitch _switch;

    // A delta arrived while the attached collection wasn't the resolved source's (a switch in progress): its rows were
    // stored but not published, because visibility already follows the new principal. The install publishes them.
    private bool _deferredRecompute;
    private bool _attachmentCheckQueued;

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
    private List<(TxEntry Entry, Exception Error)>? _failed;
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

    /// <summary>
    /// Status follows the attached collection; not synced while switching or without a current source. Errors, in order:
    /// identity resolution, attaching, the collection's own, then this table's local failures.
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
                _services, _principal ?? Anonymous, attachment.Collection.Source.Fence, _options.FenceTimeout, _cts.Token)
            {
                Change = change,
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
                Recompute([entry.Key]);
                PublishPending();
                entry.Transaction.TryComplete();
            }
            else if (!IsQueuedFailure(entry))
            {
                // Not tracked any more (the table was disposed): nothing shows it, so it can complete now. One already
                // dropped by an identity switch or a rollback stays failed.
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
            }
            else if (!IsQueuedFailure(entry))
            {
                // No longer tracked (the table was disposed, or already failed): nothing is shown for it, but IsPersisted
                // must still resolve. One queued by a rollback or an identity switch keeps that error.
                entry.Transaction.TryFail(error);
            }
        }

        UpdateAttachment();
    }

    /// <summary>
    /// Removes a failed transaction and every other <c>Pending</c> one on its key (one level) and publishes the pending
    /// state. The task is failed only after the caches show the rollback (<see cref="FlushFailures"/>), so a continuation
    /// never observes the dropped overlay. Returns whether the transaction was still active.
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
            PublishPending();
            (_failed ??= []).Add((entry, error));
        }

        return removed;
    }

    private bool IsQueuedFailure(TxEntry entry) => _failed?.Exists(f => ReferenceEquals(f.Entry, entry)) == true;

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
    /// Drops every transaction on an identity switch. The overlay is removed against the still-attached collection (its
    /// synced rows stay until the switch replaces them) and only then are the tasks failed, before any attach: a handler
    /// that finishes during the switch finds its transaction already failed. Call under the scope's gate.
    /// </summary>
    private void FailAllTransactions()
    {
        var all = _transactions.Values.SelectMany(l => l).ToList();
        _transactions.Clear();
        _transactionCount = 0;
        PublishPending();
        foreach (var entry in all)
        {
            (_failed ??= []).Add((entry, new LiveIdentityChangedException()));
        }

        // Fails them once the caches no longer show the overlay (or after the outer pass, if this call is nested). Only
        // the keys that had transactions: everything else is reconciled by the switch.
        Recompute(all.Select(e => e.Key).Distinct(_keyComparer).ToList());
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
        var row = IsCurrent(_attachment) && _attachment!.Rows.TryGetValue(key, out var synced)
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
        // neither skip the other nor escape into the shared collection's delivery.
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

    /// <summary>Re-evaluates the attachment later, off the current (possibly collection-delivery) call stack.</summary>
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

    /// <summary>Keeps the table attached to its collection until disposed.</summary>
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

        UpdateAttachment();
    }

    /// <summary>
    /// Attaches to the collection the table should read now, or detaches. Never called under the scope's gate and never
    /// throws: an attach failure detaches the previous collection (fail closed) and surfaces as <see cref="Error"/>.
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

                desired = _life == TableLife.Live && (_holders > 0 || _transactionCount > 0) ? _resolved : null;
                previous = _attachment;
                if (Equals(desired, previous?.Source))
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
                var nowDesired = _life == TableLife.Live && (_holders > 0 || _transactionCount > 0) ? _resolved : null;
                if (desired is not null && nowDesired is not null && !Equals(desired, nowDesired))
                {
                    // Another user became current while attaching (whether Attach returned a collection or threw):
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
                // Releasing the previous collection must not leave the table mid-switch.
            }

            using (_scope.Enter())
            {
                var again = _switch == AttachmentSwitch.Again;
                _switch = AttachmentSwitch.Idle;

                // A status change of the new collection may have landed while the switch was still running.
                PublishStatus();
                if (!again)
                {
                    break;
                }
            }
        }

        TryTearDown();
    }

    private Attachment Attach(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        var lease = _registration.Acquire(source, seed);
        var attachment = new Attachment(this, lease);
        try
        {
            attachment.Subscribe();
        }
        catch
        {
            attachment.Dispose();
            throw;
        }

        return attachment;
    }

    private void OnDelta(Attachment attachment, IChangeSet<TRow, TKey> changes)
    {
        using (_scope.Enter())
        {
            if (attachment.IsDisposed || _life == TableLife.TornDown)
            {
                return;
            }

            try
            {
                foreach (var change in changes)
                {
                    if (change.Reason == ChangeReason.Remove)
                    {
                        attachment.Rows.Remove(change.Key);
                    }
                    else
                    {
                        attachment.Rows[change.Key] = change.Current;
                    }
                }

                if (!ReferenceEquals(attachment, _attachment))
                {
                    return;
                }

                if (!IsCurrent(attachment))
                {
                    // Outgoing attachment: the principal (and so VisibleWhen) is already the next user's, while these
                    // rows are still the previous source's. Publishing them would flash the next user's view of the
                    // wrong rows (or none); the switch publishes one diff when it installs the new collection (spec §4.4).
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
                    Recompute(changes.Select(c => c.Key));
                }
            }
            catch (Exception ex)
            {
                SetLocalError(ex);
            }
        }
    }

    private void OnCollectionStatus(Attachment attachment, bool? isSynced, Exception? error, bool errorChanged)
    {
        using (_scope.Enter())
        {
            // The status the collection had when it posted this, after the rows it posted before it.
            if (isSynced is { } synced)
            {
                attachment.IsSynced = synced;
            }

            if (errorChanged)
            {
                attachment.Error = error;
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

        if (attachment is null || !attachment.Collection.IsSynced || attachment.Collection.Error is not null || !attachment.IsSynced)
        {
            return null;
        }

        var seed = attachment.Collection.Source.CreateSeed();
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

            if (!string.Equals(resolved.Key, seed.SourceKey, StringComparison.Ordinal)
                || _registration.Pool.Find(_registration, resolved) is not null)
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
    }

    /// <summary>An update lambda threw while replaying; carries the transaction to roll back.</summary>
    private sealed class PoisonedTransactionException(TxEntry entry, Exception inner)
        : Exception("An update lambda threw while replaying.", inner)
    {
        public TxEntry Entry { get; } = entry;
    }

    /// <summary>The table's link to one collection: its lease, its row mirror and its subscriptions.</summary>
    private sealed class Attachment(LiveTable<TRow, TKey> table, PoolLease<TRow, TKey> lease) : IDisposable
    {
        private readonly CompositeDisposable _subscriptions = [];
        private int _disposed;

        public LiveCollection<TRow, TKey> Collection => lease.Collection;

        public LiveSourceRef Source => lease.Collection.SourceRef;

        /// <summary>The collection's rows as seen through this attachment (guarded by the scope's gate).</summary>
        public Dictionary<TKey, TRow> Rows { get; } = [];

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>The collection's status as delivered to this scope, in order with its rows (guarded by the gate).</summary>
        public bool IsSynced { get; set; }

        /// <inheritdoc cref="IsSynced"/>
        public Exception? Error { get; set; }

        public void Subscribe()
        {
            // The collection delivers under its own lock, possibly to many scopes: post, never wait for this scope.
            _subscriptions.Add(Collection.Connect().Subscribe(changes => table._scope.Post(() => table.OnDelta(this, changes))));
            // Status is posted after the rows, with its value: the table reads it from here, so it never runs ahead of the
            // rows (a holder publishing status before it drains the queue would otherwise see synced with stale rows).
            _subscriptions.Add(Collection.IsSyncedChanged.Subscribe(synced => table._scope.Post(() => table.OnCollectionStatus(this, synced, null, errorChanged: false))));
            _subscriptions.Add(Collection.ErrorChanged.Subscribe(error => table._scope.Post(() => table.OnCollectionStatus(this, null, error, errorChanged: true))));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _subscriptions.Dispose();
                lease.Dispose();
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
