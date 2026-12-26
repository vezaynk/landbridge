using System.Globalization;
using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using ElectricSql;
using ElectricSql.Internal;

namespace LiveSet.ElectricSql;

/// <summary>
/// Shared per-shape coordinator for <see cref="LiveSyncMode.OnDemand"/> (and Phase-1 <see cref="LiveSyncMode.Progressive"/>)
/// Electric tables. Multiplexes one <see cref="LogMode.ChangesOnly"/> <see cref="ShapeStream"/> across scopes, collapses
/// identical <see cref="LiveSubset"/> requests into one <see cref="ShapeStream.RequestSnapshotAsync"/> call, merges
/// <see cref="Replica.Default"/> partial updates, evicts unreferenced subset rows, re-executes active subsets on 409 shape
/// rotations, and preserves synchronous <see cref="ITxFence{TTxToken}"/> ordering.
/// </summary>
internal sealed class ElectricSubsetCoordinator<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>
    /// Weak, because a shape that depends on the user has a coordinator for each: the scopes that use one and its open stream
    /// keep it, and after that it can go.
    /// </summary>
    private static readonly ConditionalWeakTable<IElectricClient, Dictionary<(ShapeStreamOptions Options, object TypeInfo), WeakReference<ElectricSubsetCoordinator<TRow, TKey>>>> Coordinators = new();
    private static readonly SyncBatch<TRow, TKey> ReadyEmptyBatch = new([], [], IsReset: true, IsSynced: true);

    private readonly IElectricClient _client;
    private readonly ShapeStreamOptions _changesOnlyOptions;
    private readonly JsonTypeInfo<TRow> _typeInfo;
    private ElectricEnumFormatter _enums;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly TimeProvider _time;

    private readonly Lock _gate = new();
    private readonly Lock _deliveryGate = new();
    private readonly List<IObserver<SyncBatch<TRow, TKey>>> _batchObservers = [];
    private readonly Dictionary<LiveSubset, SubsetSlot> _subsets = [];
    private readonly Dictionary<string, TRow> _materializedRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _snapshotKeyRefs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deletedDuringLoads = new(StringComparer.Ordinal);
    private readonly HashSet<SubsetSlot> _dirtySlots = new(ReferenceEqualityComparer.Instance);
    private readonly List<(string Key, ChangeOperation Op, bool HasRow, TRow? Row, bool HasPrevious, TRow? Previous)> _pendingChanges = [];
    private readonly CoordinatorTxIdTracker _txIds = new();

    private abstract record StreamAttachmentState
    {
        public sealed record Detached : StreamAttachmentState;

        public sealed record CatchingUp(
            ShapeStream Stream,
            IDisposable Subscription,
            TaskCompletionSource UpToDateSignal,
            bool ReexecutePending = false) : StreamAttachmentState;

        public sealed record UpToDate(
            ShapeStream Stream,
            IDisposable Subscription,
            TaskCompletionSource UpToDateSignal) : StreamAttachmentState;

        public sealed record Faulted(Exception Error) : StreamAttachmentState;
    }

    private enum SlotLoadPhase
    {
        Idle,
        Loading,
        LoadingRefreshQueued,
        Released,
    }

    /// <summary>How long a transaction wait stays on the shared stream before it also reads the log's history.</summary>
    private static readonly TimeSpan HistoryLookupDelay = TimeSpan.FromSeconds(1);

    private LiveColumnResolver<TRow> _columnResolver = LiveColumnResolver<TRow>.Default;
    private int _inFlightLoads;
    private StreamAttachmentState _streamState = new StreamAttachmentState.Detached();

    /// <summary>
    /// Transactions of changes the stream dropped because a snapshot has them. They count as synced once no load is in
    /// flight, so an edit never settles before the snapshot holding its row has been delivered.
    /// </summary>
    private readonly HashSet<ulong> _coveredTxIds = [];

    /// <summary>The log's history as read for one connection of the shared stream; see <see cref="GetHistoryAsync"/>.</summary>
    private (TaskCompletionSource Connected, Task<HashSet<ulong>?> TxIds, CancellationTokenSource Stop)? _history;

    /// <summary>Where the shared stream was when it became up to date: it delivers what comes after, and nothing before.</summary>
    private Offset _connectedAt;

    private ElectricSubsetCoordinator(
        IElectricClient client,
        ShapeStreamOptions changesOnlyOptions,
        JsonTypeInfo<TRow> typeInfo,
        Func<TRow, TKey> keySelector,
        TimeProvider time)
    {
        _client = client;
        _changesOnlyOptions = changesOnlyOptions;
        _typeInfo = typeInfo;
        _enums = new ElectricEnumFormatter(typeInfo, _columnResolver.ToJsonName);
        _keySelector = keySelector;
        _time = time;
    }

    public static ElectricSubsetCoordinator<TRow, TKey> GetOrCreate(
        IElectricClient client,
        ShapeStreamOptions baseOptions,
        JsonTypeInfo<TRow> typeInfo,
        Func<TRow, TKey> keySelector,
        TimeProvider? timeProvider)
    {
        // Rows come from subset snapshots taken after the stream is live, so the log's history would only be downloaded and
        // thrown away. Start at its end.
        var changesOnly = baseOptions with { Log = LogMode.ChangesOnly, Offset = Offset.Now, Handle = null };
        var map = Coordinators.GetValue(client, static _ => []);
        lock (map)
        {
            if (map.TryGetValue((changesOnly, typeInfo), out var known) && known.TryGetTarget(out var coordinator))
            {
                return coordinator;
            }

            foreach (var (key, reference) in map)
            {
                if (!reference.TryGetTarget(out _))
                {
                    map.Remove(key);
                }
            }

            coordinator = new ElectricSubsetCoordinator<TRow, TKey>(client, changesOnly, typeInfo, keySelector, timeProvider ?? TimeProvider.System);
            map[(changesOnly, typeInfo)] = new(coordinator);
            return coordinator;
        }
    }

    /// <summary>How many coordinators are remembered for <paramref name="client"/>. For tests.</summary>
    internal static int CountFor(IElectricClient client)
    {
        var map = Coordinators.GetValue(client, static _ => []);
        lock (map)
        {
            return map.Count;
        }
    }

    public bool IsDeliveringOrSeen(ulong txid) => _txIds.IsStagedOrCommitted(txid);

    internal int MaterializedRowCount
    {
        get
        {
            lock (_gate)
            {
                return _materializedRows.Count;
            }
        }
    }

    public void SetColumnResolver(LiveColumnResolver<TRow> resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        lock (_gate)
        {
            _columnResolver = resolver;
            _enums = new ElectricEnumFormatter(_typeInfo, resolver.ToJsonName);
        }
    }

    public async Task WaitForTxAsync(ulong token, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout != Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            await WaitForTxCoreAsync(token, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var timeoutCts = new CancellationTokenSource(timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            await WaitForTxCoreAsync(token, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Transaction {token} was not synced into shape '{_changesOnlyOptions.Table}' within {timeout}.");
        }
    }

    /// <summary>
    /// Waits for <paramref name="token"/> on the shared stream. That stream starts at the log's end, so a write that
    /// committed before it connected never arrives on it. When the token is late, also look for it in the log's history.
    /// </summary>
    private async Task WaitForTxCoreAsync(ulong token, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var live = _txIds.WaitAsync(token, RetainStreamHandle, stop.Token);
        try
        {
            // The history is read once per connection, so looking again is cheap and only matters after a reconnect.
            while (await Task.WhenAny(live, Task.Delay(HistoryLookupDelay, _time, stop.Token)).ConfigureAwait(false) != live
                && !cancellationToken.IsCancellationRequested)
            {
                var history = GetHistoryAsync();
                if (await Task.WhenAny(live, history).WaitAsync(stop.Token).ConfigureAwait(false) == history
                    && await history.ConfigureAwait(false) is { } txIds && txIds.Contains(token))
                {
                    // Settles like a change a snapshot already has, which completes this wait and any later one.
                    lock (_gate)
                    {
                        _coveredTxIds.Add(token);
                    }

                    SettleCoveredTxIds();
                    break;
                }
            }

            await live.ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            _ = live.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// The transactions in the log before the shared stream connected, or null if they couldn't be read. Read once per
    /// connection and shared by every wait; a failed read is tried again by the next look.
    /// </summary>
    private Task<HashSet<ulong>?> GetHistoryAsync()
    {
        lock (_gate)
        {
            var connected = _streamState switch
            {
                StreamAttachmentState.CatchingUp c => c.UpToDateSignal,
                StreamAttachmentState.UpToDate u => u.UpToDateSignal,
                _ => null,
            };
            if (connected is null)
            {
                return Task.FromResult<HashSet<ulong>?>(null);
            }

            if (_history is not { } history || history.Connected != connected
                || history.TxIds is { IsCompletedSuccessfully: true, Result: null })
            {
                DropHistoryLocked();
                var stop = new CancellationTokenSource();
                history = (connected, Task.Run(() => ReadHistoryAsync(connected.Task, stop.Token)), stop);
                _history = history;
            }

            return history.TxIds;
        }
    }

    private async Task<HashSet<ulong>?> ReadHistoryAsync(Task connected, CancellationToken cancellationToken)
    {
        var txIds = new HashSet<ulong>();
        try
        {
            // Reading only once connected leaves no gap between the end of the history and the shared stream's start.
            await connected.WaitAsync(cancellationToken).ConfigureAwait(false);
            Offset connectedAt;
            lock (_gate)
            {
                connectedAt = _connectedAt;
            }

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var stream = _client.CreateShapeStream(_changesOnlyOptions with { Offset = null });
            using var subscription = stream.Subscribe(
                (messages, _) =>
                {
                    foreach (var message in messages)
                    {
                        if (message is ChangeMessage change && !done.Task.IsCompleted)
                        {
                            // The log goes on past that point, but those changes count only once the shared stream delivers them.
                            if (change.LogOffset is { } offset && Offset.IsStrictlyAhead(offset, connectedAt))
                            {
                                continue;
                            }

                            CoordinatorTxIdTracker.ReadTxIds(change, txIds);
                        }
                        else if (message is ControlMessage { Control: ControlMessage.UpToDate })
                        {
                            done.TrySetResult();
                        }
                    }

                    return ValueTask.CompletedTask;
                },
                error => done.TrySetException(error),
                () => done.TrySetCanceled(CancellationToken.None));
            await done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return txIds;
        }
#pragma warning disable CA1031 // Only a second place to look: the shared stream decides whether a wait fails.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private void DropHistoryLocked()
    {
        // CancelAsync: the read's cleanup must not run under the lock.
        _ = _history?.Stop.CancelAsync();
        _history = null;
    }

    public IDisposable SubscribeBatches(IObserver<SyncBatch<TRow, TKey>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        Exception? immediateError = null;
        var replayReady = false;

        lock (_deliveryGate)
        {
            lock (_gate)
            {
                EnsureStreamAttachedLocked();
                if (_streamState is StreamAttachmentState.Faulted faulted)
                {
                    immediateError = faulted.Error;
                }
                else
                {
                    _batchObservers.Add(observer);
                    replayReady = _streamState is StreamAttachmentState.UpToDate;
                }
            }

            if (immediateError is not null)
            {
                observer.OnError(immediateError);
                return Disposable.Empty;
            }

            if (replayReady)
            {
                observer.OnNext(ReadyEmptyBatch);
            }
        }

        return Disposable.Create(() =>
        {
            IDisposable? detach = null;
            lock (_gate)
            {
                _batchObservers.Remove(observer);
                detach = DetachStreamIfIdleLocked();
            }

            detach?.Dispose();
        });
    }

    public IDisposable SubscribeSubset(
        LiveSubset subset,
        Action<IReadOnlyList<TRow>> onSnapshot,
        Action<Exception> onError)
    {
        ArgumentNullException.ThrowIfNull(subset);
        ArgumentNullException.ThrowIfNull(onSnapshot);
        ArgumentNullException.ThrowIfNull(onError);

        ElectricEnumFormatter enums;
        lock (_gate)
        {
            enums = _enums;
        }

        var (alwaysEmpty, isWhereExact, subsetParams) = ElectricSubsetTranslator.TranslateCore(subset, enums);
        if (alwaysEmpty)
        {
            onSnapshot([]);
            return Disposable.Empty;
        }

        var listener = new SubsetListener(onSnapshot, onError);
        SubsetSlot? slotToStart = null;
        IReadOnlyList<TRow>? cachedRows = null;
        Exception? immediateError = null;

        lock (_deliveryGate)
        {
            SubsetSlot? slot = null;
            lock (_gate)
            {
                EnsureStreamAttachedLocked();
                if (_streamState is StreamAttachmentState.Faulted faulted)
                {
                    immediateError = faulted.Error;
                }
                else
                {
                    if (!_subsets.TryGetValue(subset, out slot))
                    {
                        slot = new SubsetSlot(subset, subsetParams, isWhereExact);
                        _subsets[subset] = slot;
                        if (TryClaimSlotLoadLocked(slot))
                        {
                            slotToStart = slot;
                        }
                    }

                    slot.Listeners.Add(listener);
                    if (slot.IsOutdated)
                    {
                        // What is held would pass for the result. The load on its way answers this listener too.
                        if (!slot.IsLoading && TryClaimSlotLoadLocked(slot))
                        {
                            slotToStart = slot;
                        }
                    }
                    else if (slot.HasLoaded)
                    {
                        cachedRows = BuildCachedRowsLocked(slot);
                    }
                }
            }

            if (immediateError is not null)
            {
                onError(immediateError);
                return Disposable.Empty;
            }

            if (cachedRows is not null)
            {
                onSnapshot(cachedRows);
            }
        }

        if (slotToStart is not null)
        {
            LaunchDetached(() => LoadSubsetSlotAsync(slotToStart));
        }

        var targetSlot = slotToStart;
        var released = 0;
        return Disposable.Create(() =>
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
            {
                return;
            }

            IDisposable? detach = null;
            CancellationTokenSource? cancelSlot = null;
            lock (_gate)
            {
                if (_subsets.TryGetValue(subset, out var currentSlot))
                {
                    currentSlot.Listeners.Remove(listener);
                    if (currentSlot.Listeners.Count == 0)
                    {
                        _subsets.Remove(subset);
                        _dirtySlots.Remove(currentSlot);
                        if (currentSlot.IsLoading)
                        {
                            DecrementInFlightLoadsLocked();
                        }

                        currentSlot.LoadPhase = SlotLoadPhase.Released;
                        cancelSlot = currentSlot.Cts;
                        ReleaseSlotKeysLocked(currentSlot);
                        if (_subsets.Count == 0)
                        {
                            _materializedRows.Clear();
                            _snapshotKeyRefs.Clear();
                            _deletedDuringLoads.Clear();
                        }
                    }
                }
                else if (targetSlot is not null)
                {
                    targetSlot.Listeners.Remove(listener);
                }

                detach = DetachStreamIfIdleLocked();
            }

            if (cancelSlot is not null)
            {
                try
                {
                    cancelSlot.Cancel();
                }
                catch (Exception)
                {
                }
            }

            detach?.Dispose();
        });
    }

    private IDisposable RetainStreamHandle()
    {
        lock (_gate)
        {
            EnsureStreamAttachedLocked();
        }

        var nop = new NopBatchObserver();
        return SubscribeBatches(nop);
    }

    private void EnsureStreamAttachedLocked()
    {
        IDisposable? oldSub = null;
        switch (_streamState)
        {
            case StreamAttachmentState.CatchingUp { Stream: var s, Subscription: var sub }
                when s.Error is null && !s.Completion.IsCompleted:
                return;
            case StreamAttachmentState.UpToDate { Stream: var s, Subscription: var sub }
                when s.Error is null && !s.Completion.IsCompleted:
                return;
            case StreamAttachmentState.CatchingUp c:
                oldSub = c.Subscription;
                break;
            case StreamAttachmentState.UpToDate u:
                oldSub = u.Subscription;
                break;
        }

        oldSub?.Dispose();
        _txIds.ResetError();

        // Subsets loaded from a stream that ended miss what was logged until the new one starts: load them again.
        var reexecute = _subsets.Values.Any(static slot => slot.HasLoaded);
        var stream = _client.GetShapeStream(_changesOnlyOptions);
        var upToDateTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Assign CatchingUp before Subscribe in case Subscribe replays synchronously:
        _streamState = new StreamAttachmentState.CatchingUp(stream, Disposable.Empty, upToDateTcs, ReexecutePending: reexecute);
        stream.ChangeCoveredBySnapshot += OnChangeCoveredBySnapshot;
        var messages = stream.Subscribe(OnMessagesAsync, OnStreamError, OnStreamCompleted);
        var subscription = Disposable.Create(() =>
        {
            stream.ChangeCoveredBySnapshot -= OnChangeCoveredBySnapshot;
            messages.Dispose();
        });
        _streamState = _streamState switch
        {
            StreamAttachmentState.CatchingUp c => c with { Subscription = subscription },
            StreamAttachmentState.UpToDate u => u with { Subscription = subscription },
            _ => _streamState,
        };

        // A cached stream may already be live. Its next up-to-date message can be a whole long poll away, so don't wait
        // for it: messages it publishes from here on are handled after this, under the gate.
        if (stream.IsUpToDate && _streamState is StreamAttachmentState.CatchingUp ready)
        {
            _streamState = new StreamAttachmentState.UpToDate(ready.Stream, ready.Subscription, ready.UpToDateSignal);
            _connectedAt = ready.Stream.LastOffset;
            ready.UpToDateSignal.TrySetResult();
            if (ready.ReexecutePending)
            {
                LaunchDetached(ReexecuteActiveSubsetsAsync);
            }
        }
    }

    private void OnChangeCoveredBySnapshot(ChangeMessage change)
    {
        lock (_gate)
        {
            CoordinatorTxIdTracker.ReadTxIds(change, _coveredTxIds);
        }
    }

    private void SettleCoveredTxIds()
    {
        lock (_deliveryGate)
        {
            ulong[] settled;
            lock (_gate)
            {
                if (_inFlightLoads > 0 || _coveredTxIds.Count == 0)
                {
                    return;
                }

                settled = [.. _coveredTxIds];
                _coveredTxIds.Clear();
            }

            _txIds.Commit(settled);
        }
    }

    private IDisposable? DetachStreamIfIdleLocked()
    {
        if (_batchObservers.Count > 0 || _subsets.Count > 0)
        {
            return null;
        }

        IDisposable? sub = _streamState switch
        {
            StreamAttachmentState.CatchingUp c => c.Subscription,
            StreamAttachmentState.UpToDate u => u.Subscription,
            _ => null,
        };
        if (sub is not null)
        {
            _streamState = new StreamAttachmentState.Detached();
            DropHistoryLocked();
        }

        return sub;
    }

    private bool TryClaimSlotLoadLocked(SubsetSlot slot)
    {
        switch (slot.LoadPhase)
        {
            case SlotLoadPhase.Released:
                return false;
            case SlotLoadPhase.Loading:
            case SlotLoadPhase.LoadingRefreshQueued:
                slot.LoadPhase = SlotLoadPhase.LoadingRefreshQueued;
                return false;
            default:
                slot.LoadPhase = SlotLoadPhase.Loading;
                _inFlightLoads++;
                return true;
        }
    }

    private void FinishSlotLoadLocked(SubsetSlot slot)
    {
        if (!slot.IsLoading)
        {
            return;
        }

        slot.LoadPhase = SlotLoadPhase.Idle;
        DecrementInFlightLoadsLocked();
    }

    private void DecrementInFlightLoadsLocked()
    {
        if (_inFlightLoads > 0 && --_inFlightLoads == 0)
        {
            _deletedDuringLoads.Clear();
        }
    }

    private async Task LoadSubsetSlotAsync(SubsetSlot slot)
    {
        await LoadSubsetSlotCoreAsync(slot).ConfigureAwait(false);
        SettleCoveredTxIds();
    }

    private async Task LoadSubsetSlotCoreAsync(SubsetSlot slot)
    {
        var ct = slot.Cts.Token;
        try
        {
            while (true)
            {
                var stream = await WaitForStreamUpToDateAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || slot.IsReleased)
                {
                    lock (_gate)
                    {
                        FinishSlotLoadLocked(slot);
                    }

                    return;
                }

                LiveColumnResolver<TRow> resolver;
                lock (_gate)
                {
                    resolver = _columnResolver;
                }

                var pager = ElectricSubsetPager.TryCreate(slot.Params, resolver.EqualityKeyColumn, _client.Options.SubsetPageSize);
                if (pager is not null)
                {
                    if (await LoadSubsetPagesAsync(stream, slot, pager, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    return;
                }

                var snapshot = await stream.RequestSnapshotAsync(slot.Params, ct).ConfigureAwait(false);

                Action<IReadOnlyList<TRow>>[]? callbacks = null;
                IReadOnlyList<TRow>? rowsToDeliver = null;
                var loopAgain = false;

                lock (_deliveryGate)
                {
                    lock (_gate)
                    {
                        if (slot.IsReleased || ct.IsCancellationRequested)
                        {
                            FinishSlotLoadLocked(slot);
                            return;
                        }

                        var rows = new List<TRow>(snapshot.Data.Count);
                        var nextKeys = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var change in snapshot.Data)
                        {
                            if (slot.LoadPhase != SlotLoadPhase.LoadingRefreshQueued && _deletedDuringLoads.Contains(change.Key))
                            {
                                continue;
                            }

                            if (TryDeserialize(change.Value, out var parsed))
                            {
                                if (!slot.IsWhereExact && !MatchesSlotWhereLocked(slot, parsed))
                                {
                                    continue;
                                }

                                // Always prefer the fresh full row from the snapshot, claiming its ref-count below.
                                _materializedRows[change.Key] = parsed;
                                nextKeys.Add(change.Key);
                                rows.Add(parsed);
                            }
                            else if (_materializedRows.TryGetValue(change.Key, out var materialized))
                            {
                                if (!slot.IsWhereExact && !MatchesSlotWhereLocked(slot, materialized))
                                {
                                    continue;
                                }

                                nextKeys.Add(change.Key);
                                rows.Add(materialized);
                            }
                        }

                        ReplaceSlotKeysLocked(slot, nextKeys);
                        slot.HasLoaded = true;
                        slot.IsOutdated = _dirtySlots.Contains(slot) || slot.LoadPhase == SlotLoadPhase.LoadingRefreshQueued;
                        rowsToDeliver = rows;
                        callbacks = [.. slot.Listeners.Select(static l => l.OnSnapshot)];

                        if (slot.LoadPhase == SlotLoadPhase.LoadingRefreshQueued)
                        {
                            slot.LoadPhase = SlotLoadPhase.Loading;
                            loopAgain = true;
                        }
                        else
                        {
                            FinishSlotLoadLocked(slot);
                        }
                    }

                    foreach (var cb in callbacks)
                    {
                        cb(rowsToDeliver);
                    }
                }

                if (!loopAgain)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || slot.IsReleased)
        {
            lock (_gate)
            {
                FinishSlotLoadLocked(slot);
            }
        }
#pragma warning disable CA1031 // Reported to subset listeners on error.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Action<Exception>[]? errorCallbacks = null;
            lock (_deliveryGate)
            {
                lock (_gate)
                {
                    FinishSlotLoadLocked(slot);
                    if (!slot.IsReleased)
                    {
                        errorCallbacks = [.. slot.Listeners.Select(static l => l.OnError)];
                    }
                }

                if (errorCallbacks is not null)
                {
                    foreach (var cb in errorCallbacks)
                    {
                        cb(ex);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Loads <paramref name="slot"/> as several bounded snapshots. Each page is merged into the slot as soon as it
    /// arrives, as a single snapshot would be, so live changes that land between pages apply to rows already loaded.
    /// After the last page, keys the slot held before the load that no page returned and no live change added are
    /// dropped, and listeners get the slot's rows once. Returns <see langword="true"/> when a refresh was queued during
    /// the load and the slot must load again.
    /// </summary>
    private async Task<bool> LoadSubsetPagesAsync(ShapeStream stream, SubsetSlot slot, ElectricSubsetPager pager, CancellationToken ct)
    {
        HashSet<string> keysBefore;
        lock (_gate)
        {
            keysBefore = new HashSet<string>(slot.ElectricKeys, StringComparer.Ordinal);
            slot.LiveAddedDuringLoad.Clear();
        }

        var returned = new HashSet<string>(StringComparer.Ordinal);
        var request = pager.First;
        while (true)
        {
            var page = await stream.RequestSnapshotAsync(request, ct).ConfigureAwait(false);
            lock (_deliveryGate)
            {
                lock (_gate)
                {
                    if (slot.IsReleased || ct.IsCancellationRequested)
                    {
                        FinishSlotLoadLocked(slot);
                        return false;
                    }

                    foreach (var change in page.Data)
                    {
                        if (slot.LoadPhase != SlotLoadPhase.LoadingRefreshQueued && _deletedDuringLoads.Contains(change.Key))
                        {
                            continue;
                        }

                        if (!TryDeserialize(change.Value, out var parsed))
                        {
                            if (!_materializedRows.TryGetValue(change.Key, out parsed!))
                            {
                                continue;
                            }
                        }

                        if (!slot.IsWhereExact && !MatchesSlotWhereLocked(slot, parsed))
                        {
                            continue;
                        }

                        _materializedRows[change.Key] = parsed;
                        AddKeyToSlotLocked(slot, change.Key);
                        returned.Add(change.Key);
                    }
                }
            }

            if (!pager.TryNext(page.Data, out request))
            {
                break;
            }
        }

        Action<IReadOnlyList<TRow>>[] callbacks;
        List<TRow> rows;
        var loopAgain = false;
        lock (_deliveryGate)
        {
            lock (_gate)
            {
                if (slot.IsReleased || ct.IsCancellationRequested)
                {
                    FinishSlotLoadLocked(slot);
                    return false;
                }

                // Drop keys the slot held before this load that no page returned. The stream holds live changes while a
                // snapshot is in flight and applies them in the gaps between pages, so a key a live change (re)added
                // during the load is kept even though its page, read earlier, didn't return it.
                foreach (var key in keysBefore)
                {
                    if (!returned.Contains(key) && !slot.LiveAddedDuringLoad.Contains(key))
                    {
                        RemoveKeyFromSlotLocked(slot, key);
                    }
                }

                slot.LiveAddedDuringLoad.Clear();
                rows = new List<TRow>(slot.ElectricKeys.Count);
                foreach (var key in slot.ElectricKeys)
                {
                    if (_materializedRows.TryGetValue(key, out var row))
                    {
                        rows.Add(row);
                    }
                }

                slot.HasLoaded = true;
                slot.IsOutdated = _dirtySlots.Contains(slot) || slot.LoadPhase == SlotLoadPhase.LoadingRefreshQueued;
                callbacks = [.. slot.Listeners.Select(static l => l.OnSnapshot)];
                if (slot.LoadPhase == SlotLoadPhase.LoadingRefreshQueued)
                {
                    slot.LoadPhase = SlotLoadPhase.Loading;
                    loopAgain = true;
                }
                else
                {
                    FinishSlotLoadLocked(slot);
                }
            }

            foreach (var cb in callbacks)
            {
                cb(rows);
            }
        }

        return loopAgain;
    }

    private async Task<ShapeStream> WaitForStreamUpToDateAsync(CancellationToken ct)
    {
        ShapeStream stream;
        Task wait;
        lock (_gate)
        {
            EnsureStreamAttachedLocked();
            switch (_streamState)
            {
                case StreamAttachmentState.Faulted faulted:
                    ExceptionDispatchInfo.Capture(faulted.Error).Throw();
                    return null!;
                case StreamAttachmentState.UpToDate upToDate:
                    return upToDate.Stream;
                case StreamAttachmentState.CatchingUp catchingUp:
                    stream = catchingUp.Stream;
                    wait = catchingUp.UpToDateSignal.Task;
                    break;
                default:
                    throw new InvalidOperationException("Shape stream is unexpectedly detached.");
            }
        }

        await wait.WaitAsync(ct).ConfigureAwait(false);
        return stream;
    }

    private ValueTask OnMessagesAsync(IReadOnlyList<ShapeMessage> messages, CancellationToken cancellationToken)
    {
        var isInjectedSubset = false;
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is ControlMessage { Control: ControlMessage.SubsetEnd })
            {
                isInjectedSubset = true;
                break;
            }
        }

        if (isInjectedSubset)
        {
            // Do NOT materialize rows here: LoadSubsetSlotAsync materializes and ref-counts rows atomically under
            // ReplaceSlotKeysLocked only if the slot was not released while RequestSnapshotAsync was in flight.
            lock (_deliveryGate)
            {
                lock (_gate)
                {
                    foreach (var message in messages)
                    {
                        if (message is ChangeMessage change)
                        {
                            _txIds.RecordPending(change);
                            _deletedDuringLoads.Remove(change.Key);
                        }
                    }

                    _txIds.Stage();
                }

                _txIds.CommitBatch();
            }

            return ValueTask.CompletedTask;
        }

        SyncBatch<TRow, TKey>? batchToDeliver = null;
        IObserver<SyncBatch<TRow, TKey>>[]? observers = null;
        TaskCompletionSource? signalUpToDate = null;
        SubsetSlot[]? slotsToRefresh = null;
        var commitTxIds = false;
        var reexecute = false;

        lock (_deliveryGate)
        {
            lock (_gate)
            {
                foreach (var message in messages)
                {
                    switch (message)
                    {
                        case ChangeMessage change:
                            _txIds.RecordPending(change);
                            ApplyLiveChangeLocked(change);
                            break;

                        case ControlMessage { Control: ControlMessage.MustRefetch }:
                            foreach (var slot in _subsets.Values)
                            {
                                slot.ElectricKeys.Clear();
                                slot.IsOutdated = true;
                            }

                            _materializedRows.Clear();
                            _snapshotKeyRefs.Clear();
                            _deletedDuringLoads.Clear();
                            _dirtySlots.Clear();
                            _pendingChanges.Clear();
                            _txIds.ResetAll();
                            var newTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            _streamState = _streamState switch
                            {
                                StreamAttachmentState.CatchingUp c => new StreamAttachmentState.CatchingUp(c.Stream, c.Subscription, newTcs, ReexecutePending: _subsets.Count > 0),
                                StreamAttachmentState.UpToDate u => new StreamAttachmentState.CatchingUp(u.Stream, u.Subscription, newTcs, ReexecutePending: _subsets.Count > 0),
                                _ => _streamState,
                            };
                            break;

                        case ControlMessage { Control: ControlMessage.UpToDate }:
                            var firstUpToDate = _streamState is not StreamAttachmentState.UpToDate;
                            var wasReexecutePending = _streamState is StreamAttachmentState.CatchingUp { ReexecutePending: true };
                            if (_streamState is StreamAttachmentState.CatchingUp catching)
                            {
                                signalUpToDate = catching.UpToDateSignal;
                                _streamState = new StreamAttachmentState.UpToDate(catching.Stream, catching.Subscription, catching.UpToDateSignal);
                                _connectedAt = catching.Stream.LastOffset;
                            }
                            else if (_streamState is StreamAttachmentState.UpToDate alreadyUp)
                            {
                                signalUpToDate = alreadyUp.UpToDateSignal;
                            }

                            commitTxIds = true;

                            if (wasReexecutePending)
                            {
                                _dirtySlots.Clear();
                                reexecute = true;
                            }
                            else if (_dirtySlots.Count > 0)
                            {
                                List<SubsetSlot>? claimed = null;
                                foreach (var dirty in _dirtySlots)
                                {
                                    if (!dirty.IsReleased && TryClaimSlotLoadLocked(dirty))
                                    {
                                        (claimed ??= []).Add(dirty);
                                    }
                                }

                                _dirtySlots.Clear();
                                if (claimed is not null)
                                {
                                    slotsToRefresh = [.. claimed];
                                }
                            }

                            if (_pendingChanges.Count > 0)
                            {
                                batchToDeliver = BuildLiveBatchLocked();
                                observers = [.. _batchObservers];
                            }
                            else if (firstUpToDate)
                            {
                                batchToDeliver = ReadyEmptyBatch;
                                observers = [.. _batchObservers];
                            }

                            _txIds.Stage();
                            break;
                    }
                }
            }

            signalUpToDate?.TrySetResult();

            try
            {
                if (batchToDeliver is not null && observers is { Length: > 0 })
                {
                    foreach (var obs in observers)
                    {
                        obs.OnNext(batchToDeliver);
                    }
                }
            }
            finally
            {
                if (commitTxIds)
                {
                    _txIds.CommitBatch();
                    SettleCoveredTxIds();
                }
            }
        }

        if (reexecute)
        {
            LaunchDetached(ReexecuteActiveSubsetsAsync);
        }
        else if (slotsToRefresh is not null)
        {
            foreach (var slot in slotsToRefresh)
            {
                var captured = slot;
                LaunchDetached(() => LoadSubsetSlotAsync(captured));
            }
        }

        return ValueTask.CompletedTask;
    }

    private void ApplyLiveChangeLocked(ChangeMessage change)
    {
        var key = change.Key;
        switch (change.Operation)
        {
            case ChangeOperation.Insert:
            {
                if (!TryDeserialize(change.Value, out var row))
                {
                    return;
                }

                _deletedDuringLoads.Remove(key);
                var hadPrevious = _materializedRows.TryGetValue(key, out var previous);
                var retainedInAny = false;

                foreach (var slot in _subsets.Values)
                {
                    if (slot.IsReleased)
                    {
                        continue;
                    }

                    if (slot.IsWindowed)
                    {
                        MarkOutdatedLocked(slot);
                    }
                    else if (MatchesSlotWhereLocked(slot, row))
                    {
                        AddKeyToSlotLocked(slot, key);
                        if (slot.IsLoading)
                        {
                            slot.LiveAddedDuringLoad.Add(key);
                        }

                        retainedInAny = true;
                    }
                    else
                    {
                        RemoveKeyFromSlotLocked(slot, key);
                    }
                }

                if (retainedInAny || _snapshotKeyRefs.ContainsKey(key))
                {
                    _materializedRows[key] = row;
                }

                _pendingChanges.Add((key, ChangeOperation.Insert, true, row, hadPrevious, previous));
                break;
            }

            case ChangeOperation.Update:
            {
                var existed = _materializedRows.TryGetValue(key, out var previous);
                if (!existed && _changesOnlyOptions.Replica != Replica.Full)
                {
                    // Under Replica.Default, an unknown key may have just been updated to match an active Where or
                    // enter a Limit/Offset window. Re-request snapshots for every active slot that lacks this key, unless
                    // the update changed nothing the slot filters or sorts by.
                    foreach (var slot in _subsets.Values)
                    {
                        if (!slot.IsReleased && !slot.ElectricKeys.Contains(key) && MayEnterSlotLocked(slot, change))
                        {
                            MarkOutdatedLocked(slot);
                        }
                    }

                    return;
                }

                TRow? row;
                if (existed)
                {
                    if (!TryMerge(previous!, change.Value, out row))
                    {
                        return;
                    }
                }
                else if (!TryDeserialize(change.Value, out row))
                {
                    return;
                }

                _deletedDuringLoads.Remove(key);
                var retainedInAny = false;

                foreach (var slot in _subsets.Values)
                {
                    if (slot.IsReleased)
                    {
                        continue;
                    }

                    if (slot.IsWindowed)
                    {
                        MarkOutdatedLocked(slot);
                    }
                    else if (MatchesSlotWhereLocked(slot, row))
                    {
                        AddKeyToSlotLocked(slot, key);
                        if (slot.IsLoading)
                        {
                            slot.LiveAddedDuringLoad.Add(key);
                        }

                        retainedInAny = true;
                    }
                    else
                    {
                        RemoveKeyFromSlotLocked(slot, key);
                    }
                }

                if (retainedInAny || _snapshotKeyRefs.ContainsKey(key))
                {
                    _materializedRows[key] = row;
                }
                else
                {
                    _materializedRows.Remove(key);
                }

                _pendingChanges.Add((key, ChangeOperation.Update, true, row, existed, previous));
                break;
            }

            case ChangeOperation.Delete:
            {
                if (_inFlightLoads > 0)
                {
                    _deletedDuringLoads.Add(key);
                }

                var hadPrevious = _materializedRows.TryGetValue(key, out var previous);
                foreach (var slot in _subsets.Values)
                {
                    if (slot.IsReleased)
                    {
                        continue;
                    }

                    RemoveKeyFromSlotLocked(slot, key);
                    if (slot.IsWindowed)
                    {
                        // Backfill or shift the Limit/Offset window (including when a row before an Offset page is deleted).
                        MarkOutdatedLocked(slot);
                    }
                }

                _materializedRows.Remove(key);
                if (hadPrevious)
                {
                    _pendingChanges.Add((key, ChangeOperation.Delete, false, default, true, previous));
                }
                else if (_changesOnlyOptions.Replica == Replica.Full && TryDeserialize(change.Value, out var fullDeleted))
                {
                    _pendingChanges.Add((key, ChangeOperation.Delete, false, default, true, fullDeleted));
                }

                break;
            }
        }
    }

    /// <summary>Has <paramref name="slot"/> loaded again once the stream is up to date.</summary>
    private void MarkOutdatedLocked(SubsetSlot slot)
    {
        slot.IsOutdated = true;
        _dirtySlots.Add(slot);
    }

    /// <summary>
    /// Whether an update to a row <paramref name="slot"/> doesn't hold could bring it in. A slot that is loading may be
    /// about to receive an older copy of the row, so it must always load again.
    /// </summary>
    private bool MayEnterSlotLocked(SubsetSlot slot, ChangeMessage change)
    {
        if (slot.IsLoading || !slot.HasLoaded)
        {
            return true;
        }

        foreach (var (column, value) in change.Value)
        {
            if (slot.Columns.Contains(column) && !IsRowKey(column, value, change.Key))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Updates always carry the primary key, which they can't change. Electric's key for the row ends with its value, so
    /// check it there: the table's key column needn't be the primary key. Anything unclear counts as changed.
    /// </summary>
    private bool IsRowKey(string column, JsonNode? value, string electricKey) =>
        string.Equals(column, _columnResolver.EqualityKeyColumn, StringComparison.Ordinal)
        && value is JsonValue
        && electricKey.EndsWith($"/\"{value}\"", StringComparison.Ordinal);

    private bool MatchesSlotWhereLocked(SubsetSlot slot, TRow row) =>
        slot.Subset.Where is null || LiveSubsetEvaluator.EvaluateNode(row, slot.Subset.Where, _columnResolver);

    private void AddKeyToSlotLocked(SubsetSlot slot, string electricKey)
    {
        if (slot.ElectricKeys.Add(electricKey))
        {
            _snapshotKeyRefs[electricKey] = _snapshotKeyRefs.GetValueOrDefault(electricKey) + 1;
        }
    }

    private void RemoveKeyFromSlotLocked(SubsetSlot slot, string electricKey)
    {
        if (slot.ElectricKeys.Remove(electricKey))
        {
            DecrementSnapshotKeyLocked(electricKey);
        }
    }

    private SyncBatch<TRow, TKey> BuildLiveBatchLocked()
    {
        var touched = new Dictionary<string, (bool HasBefore, TRow? FirstBefore, bool HasAfter, TRow? LatestAfter, bool Deleted)>(StringComparer.Ordinal);
        foreach (var (eKey, op, hasRow, row, hasPrevious, previous) in _pendingChanges)
        {
            if (!touched.TryGetValue(eKey, out var entry))
            {
                entry = (hasPrevious, previous, false, default, false);
            }

            entry = op == ChangeOperation.Delete
                ? (entry.HasBefore, entry.FirstBefore, false, default, true)
                : (entry.HasBefore, entry.FirstBefore, hasRow, row, false);
            touched[eKey] = entry;
        }

        _pendingChanges.Clear();

        var keyComparer = EqualityComparer<TKey>.Default;
        var upserts = new Dictionary<TKey, TRow>(keyComparer);
        var deletes = new HashSet<TKey>(keyComparer);

        foreach (var (_, state) in touched)
        {
            if (!state.Deleted && state.HasAfter)
            {
                var afterRow = state.LatestAfter!;
                var k = _keySelector(afterRow);
                upserts[k] = afterRow;
                if (state.HasBefore)
                {
                    var oldKey = _keySelector(state.FirstBefore!);
                    if (!keyComparer.Equals(oldKey, k))
                    {
                        deletes.Add(oldKey);
                    }
                }
            }
            else if (state.HasBefore)
            {
                deletes.Add(_keySelector(state.FirstBefore!));
            }
        }

        if (deletes.Count > 0)
        {
            deletes.ExceptWith(upserts.Keys);
        }

        return new SyncBatch<TRow, TKey>([.. upserts.Values], [.. deletes], IsReset: false, IsSynced: _streamState is StreamAttachmentState.UpToDate);
    }

    private async Task ReexecuteActiveSubsetsAsync()
    {
        List<SubsetSlot>? toRun = null;
        lock (_gate)
        {
            foreach (var slot in _subsets.Values)
            {
                if (!slot.IsReleased && TryClaimSlotLoadLocked(slot))
                {
                    (toRun ??= []).Add(slot);
                }
            }
        }

        if (toRun is not null)
        {
            foreach (var slot in toRun)
            {
                await LoadSubsetSlotAsync(slot).ConfigureAwait(false);
            }
        }
    }

    private List<TRow> BuildCachedRowsLocked(SubsetSlot slot)
    {
        var result = new List<TRow>(slot.ElectricKeys.Count);
        foreach (var k in slot.ElectricKeys)
        {
            if (_materializedRows.TryGetValue(k, out var row))
            {
                result.Add(row);
            }
        }

        return result;
    }

    private void ReplaceSlotKeysLocked(SubsetSlot slot, HashSet<string> nextKeys)
    {
        foreach (var added in nextKeys)
        {
            if (!slot.ElectricKeys.Contains(added))
            {
                _snapshotKeyRefs[added] = _snapshotKeyRefs.GetValueOrDefault(added) + 1;
            }
        }

        foreach (var old in slot.ElectricKeys)
        {
            if (!nextKeys.Contains(old))
            {
                DecrementSnapshotKeyLocked(old);
            }
        }

        slot.ElectricKeys = nextKeys;
    }

    private void ReleaseSlotKeysLocked(SubsetSlot slot)
    {
        foreach (var key in slot.ElectricKeys)
        {
            DecrementSnapshotKeyLocked(key);
        }

        slot.ElectricKeys.Clear();
    }

    private void DecrementSnapshotKeyLocked(string electricKey)
    {
        if (!_snapshotKeyRefs.TryGetValue(electricKey, out var count))
        {
            return;
        }

        if (count > 1)
        {
            _snapshotKeyRefs[electricKey] = count - 1;
        }
        else
        {
            _snapshotKeyRefs.Remove(electricKey);
            _materializedRows.Remove(electricKey);
        }
    }

    private bool TryDeserialize(JsonObject value, out TRow row)
    {
        try
        {
            if (value.Deserialize(_typeInfo) is { } parsed)
            {
                row = parsed;
                return true;
            }
        }
#pragma warning disable CA1031 // Skip malformed rows as Shape<TRow> does.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        row = default!;
        return false;
    }

    private bool TryMerge(TRow existing, JsonObject delta, out TRow mergedRow)
    {
        try
        {
            if (JsonSerializer.SerializeToNode(existing, _typeInfo) is JsonObject node)
            {
                foreach (var (column, val) in delta)
                {
                    node[column] = val?.DeepClone();
                }

                return TryDeserialize(node, out mergedRow);
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        return TryDeserialize(delta, out mergedRow);
    }

    private void OnStreamError(Exception error)
    {
        IObserver<SyncBatch<TRow, TKey>>[] batchObs;
        Action<Exception>[] subsetErrors;
        TaskCompletionSource? upToDate;
        CancellationTokenSource[] slotCtsToCancel;

        lock (_deliveryGate)
        {
            lock (_gate)
            {
                upToDate = _streamState switch
                {
                    StreamAttachmentState.CatchingUp c => c.UpToDateSignal,
                    StreamAttachmentState.UpToDate u => u.UpToDateSignal,
                    _ => null,
                };
                _streamState = new StreamAttachmentState.Faulted(error);
                DropHistoryLocked();
                batchObs = [.. _batchObservers];
                _batchObservers.Clear();

                var allSlots = _subsets.Values.ToArray();
                subsetErrors = [.. allSlots.Where(static s => !s.HasLoaded).SelectMany(static s => s.Listeners).Select(static l => l.OnError)];
                slotCtsToCancel = new CancellationTokenSource[allSlots.Length];
                for (var i = 0; i < allSlots.Length; i++)
                {
                    allSlots[i].LoadPhase = SlotLoadPhase.Released;
                    allSlots[i].ElectricKeys.Clear();
                    slotCtsToCancel[i] = allSlots[i].Cts;
                }

                _subsets.Clear();
                _dirtySlots.Clear();
                _materializedRows.Clear();
                _snapshotKeyRefs.Clear();
                _deletedDuringLoads.Clear();
                _pendingChanges.Clear();
                _inFlightLoads = 0;
            }

            foreach (var cts in slotCtsToCancel)
            {
                try
                {
                    cts.Cancel();
                }
#pragma warning disable CA1031
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }

            upToDate?.TrySetException(error);
            _txIds.Fail(error);

            foreach (var cb in subsetErrors)
            {
                cb(error);
            }

            foreach (var obs in batchObs)
            {
                obs.OnError(error);
            }
        }
    }

    private void OnStreamCompleted()
    {
        IObserver<SyncBatch<TRow, TKey>>[] batchObs;
        TaskCompletionSource? upToDate;

        lock (_deliveryGate)
        {
            lock (_gate)
            {
                upToDate = _streamState switch
                {
                    StreamAttachmentState.CatchingUp c => c.UpToDateSignal,
                    StreamAttachmentState.UpToDate u => u.UpToDateSignal,
                    _ => null,
                };
                _streamState = new StreamAttachmentState.Detached();
                DropHistoryLocked();
                batchObs = [.. _batchObservers];
                _batchObservers.Clear();
            }

            upToDate?.TrySetException(new InvalidOperationException("The shape stream completed before it was up to date."));
            _txIds.Complete();

            foreach (var obs in batchObs)
            {
                obs.OnCompleted();
            }
        }
    }

    private static void LaunchDetached(Func<Task> work)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            _ = Task.Run(work);
        }
        else
        {
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(work);
            }
        }
    }

    private sealed record SubsetListener(Action<IReadOnlyList<TRow>> OnSnapshot, Action<Exception> OnError);

    private sealed class SubsetSlot(LiveSubset subset, SubsetParams parameters, bool isWhereExact)
    {
        public LiveSubset Subset { get; } = subset;

        public SubsetParams Params { get; } = parameters;

        public bool IsWhereExact { get; } = isWhereExact;

        /// <summary>The columns the subset filters or sorts by.</summary>
        public HashSet<string> Columns { get; } = CollectColumns(subset);

        public bool IsWindowed => Subset.Limit.HasValue || Subset.Offset is > 0;

        public List<SubsetListener> Listeners { get; } = [];

        public HashSet<string> ElectricKeys { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Keys live changes added to this slot during a paged load, which the load must not drop.</summary>
        public HashSet<string> LiveAddedDuringLoad { get; } = new(StringComparer.Ordinal);

        public bool HasLoaded { get; set; }

        /// <summary>A change may have altered the result in a way only the next load shows, so what is held doesn't answer new listeners.</summary>
        public bool IsOutdated { get; set; }

        public SlotLoadPhase LoadPhase { get; set; }

        public bool IsLoading => LoadPhase is SlotLoadPhase.Loading or SlotLoadPhase.LoadingRefreshQueued;

        public bool IsReleased => LoadPhase == SlotLoadPhase.Released;

        public CancellationTokenSource Cts { get; } = new();

        private static HashSet<string> CollectColumns(LiveSubset subset)
        {
            var columns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var clause in subset.OrderBy)
            {
                columns.Add(clause.Column);
            }

            if (subset.Where is not null)
            {
                Visit(subset.Where);
            }

            return columns;

            void Visit(LiveWhereNode node)
            {
                switch (node)
                {
                    case LiveWhereComparison n: columns.Add(n.Column); break;
                    case LiveWhereIsNull n: columns.Add(n.Column); break;
                    case LiveWhereIn n: columns.Add(n.Column); break;
                    case LiveWhereString n: columns.Add(n.Column); break;
                    case LiveWhereNot n: Visit(n.Operand); break;
                    case LiveWhereAnd n: foreach (var clause in n.Clauses) { Visit(clause); } break;
                    case LiveWhereOr n: foreach (var clause in n.Clauses) { Visit(clause); } break;
                    case LiveWhereConstant: break;
                    default: throw new NotSupportedException($"Unknown subset condition '{node.GetType().Name}'.");
                }
            }
        }
    }

    private sealed class NopBatchObserver : IObserver<SyncBatch<TRow, TKey>>
    {
        public void OnNext(SyncBatch<TRow, TKey> value)
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }

    private sealed class CoordinatorTxIdTracker
    {
        private readonly Lock _gate = new();
        private readonly Queue<ulong> _ring = new();
        private readonly HashSet<ulong> _seen = [];
        private readonly HashSet<ulong> _pending = [];
        private readonly List<ulong> _staged = [];
        private readonly List<(ulong TxId, TaskCompletionSource Tcs)> _waiters = [];
        private Exception? _error;

        public void ResetError()
        {
            lock (_gate)
            {
                _error = null;
            }
        }

        public void ResetAll()
        {
            lock (_gate)
            {
                _pending.Clear();
                _staged.Clear();
                _seen.Clear();
                _ring.Clear();
            }
        }

        public static void ReadTxIds(ChangeMessage change, HashSet<ulong> into)
        {
            if (change.Headers["txids"] is not JsonArray array)
            {
                return;
            }

            foreach (var item in array)
            {
                if (TryReadU64(item, out var txid))
                {
                    into.Add(txid);
                }
            }
        }

        public void RecordPending(ChangeMessage change)
        {
            lock (_gate)
            {
                ReadTxIds(change, _pending);
            }
        }

        /// <summary>Marks <paramref name="txids"/> as synced now, leaving a batch in progress alone.</summary>
        public void Commit(ulong[] txids)
        {
            List<TaskCompletionSource>? ready;
            lock (_gate)
            {
                foreach (var txid in txids)
                {
                    RememberLocked(txid);
                }

                ready = TakeReadyLocked();
            }

            foreach (var tcs in ready ?? [])
            {
                tcs.TrySetResult();
            }
        }

        private List<TaskCompletionSource>? TakeReadyLocked()
        {
            List<TaskCompletionSource>? ready = null;
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_seen.Contains(_waiters[i].TxId))
                {
                    (ready ??= []).Add(_waiters[i].Tcs);
                    _waiters.RemoveAt(i);
                }
            }

            return ready;
        }

        public void Stage()
        {
            lock (_gate)
            {
                _staged.AddRange(_pending);
                _pending.Clear();
            }
        }

        public bool IsStagedOrCommitted(ulong txid)
        {
            lock (_gate)
            {
                return _seen.Contains(txid) || _staged.Contains(txid);
            }
        }

        public void CommitBatch()
        {
            List<TaskCompletionSource>? ready = null;
            lock (_gate)
            {
                foreach (var txid in _staged)
                {
                    RememberLocked(txid);
                }

                foreach (var txid in _pending)
                {
                    RememberLocked(txid);
                }

                _staged.Clear();
                _pending.Clear();

                ready = TakeReadyLocked();
            }

            if (ready is not null)
            {
                foreach (var tcs in ready)
                {
                    tcs.TrySetResult();
                }
            }
        }

        public void Fail(Exception error)
        {
            TaskCompletionSource[] waiters;
            lock (_gate)
            {
                _error = error;
                waiters = [.. _waiters.Select(static w => w.Tcs)];
                _waiters.Clear();
            }

            foreach (var tcs in waiters)
            {
                tcs.TrySetException(error);
            }
        }

        public void Complete() =>
            Fail(new InvalidOperationException("The shape stream stopped before the awaited transaction id arrived."));

        public async Task WaitAsync(ulong txid, Func<IDisposable> retain, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            TaskCompletionSource tcs;
            (ulong TxId, TaskCompletionSource Tcs) entry;

            lock (_gate)
            {
                if (_error is not null)
                {
                    ExceptionDispatchInfo.Capture(_error).Throw();
                }

                if (_seen.Contains(txid))
                {
                    return;
                }

                tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                entry = (txid, tcs);
                _waiters.Add(entry);
            }

            using var hold = retain();
            lock (_gate)
            {
                if (_error is not null)
                {
                    _waiters.Remove(entry);
                    ExceptionDispatchInfo.Capture(_error).Throw();
                }

                if (_seen.Contains(txid))
                {
                    _waiters.Remove(entry);
                    return;
                }
            }

            using var reg = ct.Register(() =>
            {
                bool removed;
                lock (_gate)
                {
                    removed = _waiters.Remove(entry);
                }

                if (removed)
                {
                    tcs.TrySetCanceled(ct);
                }
            });

            await tcs.Task.ConfigureAwait(false);
        }

        private void RememberLocked(ulong txid)
        {
            if (!_seen.Add(txid))
            {
                return;
            }

            if (_ring.Count >= TxIdTracker.MaxRememberedTxIds)
            {
                var oldest = _ring.Dequeue();
                _seen.Remove(oldest);
            }

            _ring.Enqueue(txid);
        }

        private static bool TryReadU64(JsonNode? node, out ulong value)
        {
            if (node is JsonValue v)
            {
                if (v.TryGetValue<ulong>(out value))
                {
                    return true;
                }

                if (v.TryGetValue<long>(out var signed) && signed >= 0)
                {
                    value = (ulong)signed;
                    return true;
                }

                if (v.TryGetValue<string>(out var text) && ulong.TryParse(text, CultureInfo.InvariantCulture, out value))
                {
                    return true;
                }
            }

            value = 0;
            return false;
        }
    }
}

/// <summary>Per-scope <see cref="ILiveSync{TRow, TKey}"/> view over a shared <see cref="ElectricSubsetCoordinator{TRow, TKey}"/>.</summary>
internal sealed class ElectricOnDemandSync<TRow, TKey>(ElectricSubsetCoordinator<TRow, TKey> coordinator)
    : ILiveSync<TRow, TKey>,
      ILiveSubsetLoader<TRow, TKey>,
      IColumnAwareSubsetLoader<TRow>,
      ITxFence<ulong>,
      ITxFenceDeliveryProbe<ulong>,
      IObservable<SyncBatch<TRow, TKey>>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly List<(IDisposable Sub, IObserver<SyncBatch<TRow, TKey>> Observer)> _subscriptions = [];
    private readonly List<IDisposable> _subsetHandles = [];
    private bool _disposed;

    public IObservable<SyncBatch<TRow, TKey>> Batches => this;

    internal ElectricSubsetCoordinator<TRow, TKey> Coordinator => coordinator;

    public void SetColumnResolver(LiveColumnResolver<TRow> resolver) => coordinator.SetColumnResolver(resolver);

    public bool IsTerminated
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    public IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (_gate)
        {
            if (_disposed)
            {
                observer.OnError(new ObjectDisposedException(nameof(ElectricOnDemandSync<TRow, TKey>)));
                return Disposable.Empty;
            }
        }

        var sub = coordinator.SubscribeBatches(observer);
        var entry = (sub, observer);
        var disposedDuring = false;
        lock (_gate)
        {
            if (_disposed)
            {
                disposedDuring = true;
            }
            else
            {
                _subscriptions.Add(entry);
            }
        }

        if (disposedDuring)
        {
            sub.Dispose();
            return Disposable.Empty;
        }

        return Disposable.Create(() =>
        {
            lock (_gate)
            {
                _subscriptions.Remove(entry);
            }

            sub.Dispose();
        });
    }

    public IDisposable SubscribeSubset(
        LiveSubset subset,
        Action<IReadOnlyList<TRow>> onSnapshot,
        Action<Exception> onError)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                onError(new ObjectDisposedException(nameof(ElectricOnDemandSync<TRow, TKey>)));
                return Disposable.Empty;
            }
        }

        var handle = coordinator.SubscribeSubset(subset, onSnapshot, onError);
        var disposedDuring = false;
        lock (_gate)
        {
            if (_disposed)
            {
                disposedDuring = true;
            }
            else
            {
                _subsetHandles.Add(handle);
            }
        }

        if (disposedDuring)
        {
            handle.Dispose();
            return Disposable.Empty;
        }

        return Disposable.Create(() =>
        {
            lock (_gate)
            {
                _subsetHandles.Remove(handle);
            }

            handle.Dispose();
        });
    }

    public Task WaitForTxAsync(ulong token, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        coordinator.WaitForTxAsync(token, timeout, cancellationToken);

    public bool IsDeliveringOrSeen(ulong token) => coordinator.IsDeliveringOrSeen(token);

    public ValueTask DisposeAsync()
    {
        (IDisposable Sub, IObserver<SyncBatch<TRow, TKey>> Observer)[] subs;
        IDisposable[] handles;
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            subs = [.. _subscriptions];
            _subscriptions.Clear();
            handles = [.. _subsetHandles];
            _subsetHandles.Clear();
        }

        foreach (var h in handles)
        {
            h.Dispose();
        }

        foreach (var (sub, obs) in subs)
        {
            sub.Dispose();
            try
            {
                obs.OnCompleted();
            }
            catch (Exception)
            {
            }
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Progressive Electric sync: serves fast initial query subsets from <see cref="ElectricSubsetCoordinator{TRow, TKey}"/>
/// (<see cref="LogMode.ChangesOnly"/>) while syncing the full <see cref="LogMode.Full"/> shape in the background via
/// <see cref="ElectricLiveSync{TRow, TKey}"/>, transitioning permanently to the full shape once it catches up.
/// </summary>
internal sealed class ElectricProgressiveSync<TRow, TKey>(
    ElectricLiveSync<TRow, TKey> fullSync,
    ElectricSubsetCoordinator<TRow, TKey> subsetCoordinator)
    : ILiveSync<TRow, TKey>,
      ILiveSubsetLoader<TRow, TKey>,
      IColumnAwareSubsetLoader<TRow>,
      ITxFence<ulong>,
      ITxFenceDeliveryProbe<ulong>,
      IObservable<SyncBatch<TRow, TKey>>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly List<IDisposable> _subsetHandles = [];
    private volatile bool _fullSynced;
    private bool _disposed;

    public IObservable<SyncBatch<TRow, TKey>> Batches => this;

    public void SetColumnResolver(LiveColumnResolver<TRow> resolver) => subsetCoordinator.SetColumnResolver(resolver);

    public LiveSeed<TRow>? CreateSeed() => fullSync.CreateSeed();

    public IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var gate = new Lock();
        var fullLanded = false;
        IDisposable? changesOnlySub = null;

        // Subscribe full shape first: if warm in IElectricClient cache, it replays IsSynced=true synchronously here,
        // setting fullLanded = true so no ChangesOnly stream is opened at all!
        var fullSub = fullSync.Batches.Subscribe(
            batch =>
            {
                IDisposable? releaseChanges = null;
                lock (gate)
                {
                    if (batch.IsSynced)
                    {
                        fullLanded = true;
                        _fullSynced = true;
                        releaseChanges = changesOnlySub;
                        changesOnlySub = null;
                    }
                }

                releaseChanges?.Dispose();
                observer.OnNext(batch);
            },
            observer.OnError,
            observer.OnCompleted);

        lock (gate)
        {
            if (!fullLanded)
            {
                changesOnlySub = subsetCoordinator.SubscribeBatches(new ChangesOnlyForwarder(gate, () => fullLanded, observer));
            }
        }

        return Disposable.Create(() =>
        {
            IDisposable? cSub;
            lock (gate)
            {
                cSub = changesOnlySub;
                changesOnlySub = null;
            }

            cSub?.Dispose();
            fullSub.Dispose();
        });
    }

    public IDisposable SubscribeSubset(
        LiveSubset subset,
        Action<IReadOnlyList<TRow>> onSnapshot,
        Action<Exception> onError)
    {
        if (_fullSynced)
        {
            return Disposable.Empty;
        }

        lock (_gate)
        {
            if (_disposed || _fullSynced)
            {
                return Disposable.Empty;
            }
        }

        var handle = subsetCoordinator.SubscribeSubset(subset, onSnapshot, onError);
        var disposedDuring = false;
        lock (_gate)
        {
            if (_disposed || _fullSynced)
            {
                disposedDuring = true;
            }
            else
            {
                _subsetHandles.Add(handle);
            }
        }

        if (disposedDuring)
        {
            handle.Dispose();
            return Disposable.Empty;
        }

        return Disposable.Create(() =>
        {
            lock (_gate)
            {
                _subsetHandles.Remove(handle);
            }

            handle.Dispose();
        });
    }

    public Task WaitForTxAsync(ulong token, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        _fullSynced
            ? fullSync.WaitForTxAsync(token, timeout, cancellationToken)
            : Task.WhenAny(
                fullSync.WaitForTxAsync(token, timeout, cancellationToken),
                subsetCoordinator.WaitForTxAsync(token, timeout, cancellationToken)).Unwrap();

    public bool IsDeliveringOrSeen(ulong token) =>
        fullSync.IsDeliveringOrSeen(token) || (!_fullSynced && subsetCoordinator.IsDeliveringOrSeen(token));

    public ValueTask DisposeAsync()
    {
        IDisposable[] handles;
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            handles = [.. _subsetHandles];
            _subsetHandles.Clear();
        }

        foreach (var h in handles)
        {
            h.Dispose();
        }

        return fullSync.DisposeAsync();
    }

    private sealed class ChangesOnlyForwarder(
        Lock gate,
        Func<bool> isFullLanded,
        IObserver<SyncBatch<TRow, TKey>> inner) : IObserver<SyncBatch<TRow, TKey>>
    {
        public void OnNext(SyncBatch<TRow, TKey> value)
        {
            // Forward only incremental live delta batches before full sync lands (skip the initial empty reset).
            if (value.IsReset)
            {
                return;
            }

            lock (gate)
            {
                if (isFullLanded())
                {
                    return;
                }

                inner.OnNext(value with { IsSynced = false });
            }
        }

        public void OnError(Exception error)
        {
            // Full shape stream governs fatal errors in Progressive mode unless full hasn't landed and also fails.
        }

        public void OnCompleted()
        {
        }
    }
}
