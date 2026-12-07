using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using ElectricSql.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ElectricSql;

/// <summary>
/// Materializes a <see cref="ShapeStream"/> into typed rows. The .NET counterpart of <c>Shape</c> in
/// <c>@electric-sql/client</c>.
/// </summary>
/// <remarks>
/// <para>A new state is published after each batch once the shape is up to date. Observers receive the current state
/// immediately when they subscribe, if there is one.</para>
/// <para>Partial updates (<see cref="Replica.Default"/>) are merged by serializing the existing row with
/// <typeparamref name="TRow"/>'s contract, overlaying the changed columns and deserializing again, so rows are stored
/// once. Contracts must therefore round-trip.</para>
/// </remarks>
/// <typeparam name="TRow">The row type. Columns map to properties through <see cref="JsonTypeInfo{T}"/>.</typeparam>
public sealed class Shape<TRow> : IObservable<ShapeState<TRow>>, IDisposable
{
    private readonly JsonTypeInfo<TRow> _typeInfo;
    private readonly object _gate = new();
    private readonly ImmutableDictionary<string, TRow>.Builder _rows = ImmutableDictionary.CreateBuilder<string, TRow>(StringComparer.Ordinal);
    private readonly HashSet<string> _insertedKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SubsetParams> _requestedSnapshots = new(StringComparer.Ordinal);
    private readonly List<ShapeChange<TRow>> _pendingChanges = [];
    private readonly TxIdTracker _txIds = new();
    private readonly IDisposable _subscription;
    private readonly ILogger _logger;

    private ObserverBox[] _observers = [];
    private ShapeState<TRow> _current;
    private ShapeLifecycle _lifecycle = ShapeLifecycle.Active;
    private bool _isUpToDate;
    private bool _pendingReset;
    private bool _reexecuteSnapshotsPending;
    private bool _awaitingInitialReplay;
    private Exception? _error;

    /// <summary>Materializes <paramref name="stream"/>. Subscribing starts the stream.</summary>
    /// <param name="stream">The stream to materialize.</param>
    /// <param name="typeInfo">The row contract.</param>
    /// <param name="logger">Receives warnings about rows that could not be deserialized (they are skipped).</param>
    public Shape(ShapeStream stream, JsonTypeInfo<TRow> typeInfo, ILogger? logger = null)
        : this(stream, typeInfo, logger, awaitingInitialReplay: false, seed: null)
    {
    }

    internal Shape(ShapeStream stream, JsonTypeInfo<TRow> typeInfo, ILogger? logger, bool awaitingInitialReplay, ShapeSeed<TRow>? seed = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(typeInfo);
        Stream = stream;
        _typeInfo = typeInfo;
        _logger = logger ?? NullLogger.Instance;
        _awaitingInitialReplay = awaitingInitialReplay;
        if (seed is not null)
        {
            // Rows the resumed stream builds on. Not published: the first published state comes after the catch-up.
            foreach (var (key, row) in seed.Rows)
            {
                _rows[key] = row;
            }

            // The catch-up never replays the seed's snapshot or changes, so carry their txid evidence over. A
            // must-refetch resets it along with the rows.
            _txIds.Import(seed.Snapshots, seed.TxIds);
            stream.ImportTxIdEvidence(seed.Snapshots, seed.TxIds);
        }

        _current = CreateState(0, [], isReset: false);
        _subscription = stream.Subscribe(ProcessAsync, OnStreamError, OnStreamCompleted, isInternal: true);
    }

    /// <summary>The underlying stream.</summary>
    public ShapeStream Stream { get; }

    /// <summary>The latest published state.</summary>
    public ShapeState<TRow> Current => Volatile.Read(ref _current);

    /// <summary>The rows of the latest state, keyed by Electric's row key.</summary>
    public ImmutableDictionary<string, TRow> CurrentValue => Current.Value;

    /// <summary>The rows of the latest state.</summary>
    public IReadOnlyList<TRow> CurrentRows => Current.Rows;

    /// <summary>True when the rows reflect everything in the log so far.</summary>
    public bool IsUpToDate => Current.IsUpToDate;

    /// <summary>
    /// Captures the current rows with the handle and offset they correspond to, so another process (for example the
    /// WebAssembly side after server prerendering) can resume with
    /// <see cref="IElectricClient.GetShape{TRow}(ShapeStreamOptions, JsonTypeInfo{TRow}?, ShapeSeed{TRow}?)"/> instead of
    /// refetching. Returns <see langword="null"/> unless the shape is up to date and uses the full log.
    /// </summary>
    public ShapeSeed<TRow>? CreateSeed()
    {
        // Under _gate, so the state and the txid evidence describe the same published batch (a seed taken from inside a
        // subscriber's notification included).
        lock (_gate)
        {
            var state = Current;
            if (!(state.IsUpToDate && state.Error is null && state.Handle is { } handle && Stream.Mode == LogMode.Full))
            {
                return null;
            }

            var (snapshots, txIds) = _txIds.Export();
            return new ShapeSeed<TRow>(handle, state.LastOffset, state.Value) { Snapshots = snapshots, TxIds = txIds };
        }
    }

    /// <summary>True until the first sync completes.</summary>
    public bool IsLoading => Stream.IsLoading;

    /// <summary>True while the stream is connected.</summary>
    public bool IsConnected => Stream.IsConnected;

    /// <summary>The error that stopped the shape, if any.</summary>
    public Exception? Error => Current.Error;

    /// <summary>When the shape last caught up with the log.</summary>
    public DateTimeOffset? LastSyncedAt => Stream.LastSyncedAt;

    /// <summary>Time since the shape last caught up.</summary>
    public TimeSpan LastSynced => Stream.LastSynced;

    /// <summary>The stream's last offset.</summary>
    public Offset LastOffset => Stream.LastOffset;

    /// <summary>The stream's shape handle.</summary>
    public string? Handle => Stream.ShapeHandle;

    /// <summary>The stream's log mode.</summary>
    public LogMode Mode => Stream.Mode;

    /// <summary>The number of current observers.</summary>
    public int SubscriberCount => Volatile.Read(ref _observers).Length;

    /// <summary>Waits until the shape is up to date and returns its rows. The TypeScript <c>shape.value</c>.</summary>
    /// <exception cref="Exception">The error that stopped the stream.</exception>
    public async Task<ImmutableDictionary<string, TRow>> GetValueAsync(CancellationToken cancellationToken = default)
    {
        var state = await GetUpToDateStateAsync(cancellationToken).ConfigureAwait(false);
        return state.Value;
    }

    /// <summary>Waits until the shape is up to date and returns its rows. The TypeScript <c>shape.rows</c>.</summary>
    public async Task<IReadOnlyList<TRow>> GetRowsAsync(CancellationToken cancellationToken = default)
    {
        var state = await GetUpToDateStateAsync(cancellationToken).ConfigureAwait(false);
        return state.Rows;
    }

    /// <summary>
    /// Loads a subset into the shape (<see cref="LogMode.ChangesOnly"/> only). The request is remembered and repeated
    /// automatically after the shape is rotated.
    /// </summary>
    public async Task RequestSnapshotAsync(SubsetParams subset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subset);
        lock (_gate)
        {
            _requestedSnapshots[SubsetKey(subset)] = subset;
        }

        await GetUpToDateStateAsync(cancellationToken).ConfigureAwait(false);
        await Stream.RequestSnapshotAsync(subset, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until Postgres transaction <paramref name="txid"/> (for example from <c>pg_current_xact_id()</c>) is known
    /// to be committed in what has been published into <see cref="Current"/>. Evidence is either a materialized
    /// <see cref="ChangeMessage"/> carrying the txid (up to the 256 most recent are remembered) or a full snapshot whose
    /// visibility (<c>xmin</c>/<c>xmax</c>/<c>xip_list</c>) shows the transaction had committed when it was taken. The
    /// second resolves even for a transaction that changed no row of this shape: it only proves the rows are at least
    /// that recent. A transaction committed after the snapshot resolves only through a change message, so its row must
    /// belong to the shape.
    /// </summary>
    public Task WaitForTxIdAsync(ulong txid, CancellationToken cancellationToken = default) =>
        _txIds.WaitAsync(txid, () => Subscribe(_ => { }), cancellationToken);

    internal bool IsTxIdStagedOrCommitted(ulong txid) => _txIds.IsStagedOrCommitted(txid);

    /// <summary>Calls <paramref name="onState"/> with each new state, starting with the current one if there is one.</summary>
    /// <returns>Disposing the result unsubscribes.</returns>
    public IDisposable Subscribe(Action<ShapeState<TRow>> onState)
    {
        ArgumentNullException.ThrowIfNull(onState);
        return Subscribe(new ActionObserver(onState));
    }

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<ShapeState<TRow>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var box = new ObserverBox(observer);
        ShapeState<TRow> current;
        ShapeLifecycle lifecycle;
        bool replayCurrent;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_lifecycle == ShapeLifecycle.Disposed, this);
            current = _current;
            lifecycle = _lifecycle;
            replayCurrent = current.IsUpToDate || current.Error is not null || (current.Version > 0 && !_pendingReset);
            if (lifecycle == ShapeLifecycle.Active)
            {
                _observers = [.. _observers, box];
            }
        }

        if (replayCurrent)
        {
            box.OnNext(current);
        }

        switch (lifecycle)
        {
            case ShapeLifecycle.Faulted when current.Error is { } error:
                box.OnError(error);
                break;
            case ShapeLifecycle.Completed:
                box.OnCompleted(); // A finished non-live shape.
                break;
            case ShapeLifecycle.Active:
                UsageChanged?.Invoke();
                break;
        }

        return new Unsubscriber(this, box);
    }

    /// <summary>Removes every observer.</summary>
    public void UnsubscribeAll()
    {
        lock (_gate)
        {
            _observers = [];
        }

        UsageChanged?.Invoke();
    }

    /// <summary>Raised when observers subscribe or unsubscribe; drives the client cache's idle tracking.</summary>
    internal event Action? UsageChanged;

    /// <summary>
    /// Stops listening to the stream and completes observers. Does not dispose the stream.
    /// Shapes from <see cref="IElectricClient.GetShape{TRow}(ShapeStreamOptions, System.Text.Json.Serialization.Metadata.JsonTypeInfo{TRow})"/> are owned by the client and shared, so this does nothing
    /// for them; the client disposes them when it evicts them.
    /// </summary>
    public void Dispose()
    {
        if (!OwnedByCache)
        {
            DisposeCore();
        }
    }

    /// <summary>Set by the client cache for the shapes it owns.</summary>
    internal bool OwnedByCache { get; init; }

    internal void DisposeCore()
    {
        ObserverBox[] observers;
        lock (_gate)
        {
            if (_lifecycle == ShapeLifecycle.Disposed)
            {
                return;
            }

            _lifecycle = ShapeLifecycle.Disposed;
            observers = _observers;
            _observers = [];
        }

        _subscription.Dispose();
        _txIds.Fail(new ObjectDisposedException(GetType().Name));
        foreach (var o in observers)
        {
            o.OnCompleted();
        }
    }

    private async Task<ShapeState<TRow>> GetUpToDateStateAsync(CancellationToken cancellationToken)
    {
        var current = Current;
        if (current.Error is { } existing)
        {
            ExceptionDispatchInfo.Capture(existing).Throw();
        }

        if (current.IsUpToDate)
        {
            return current;
        }

        var tcs = new TaskCompletionSource<ShapeState<TRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = Subscribe(new TaskObserver(tcs));
        using var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        return await tcs.Task.ConfigureAwait(false);
    }

    private ValueTask ProcessAsync(IReadOnlyList<ShapeMessage> messages, CancellationToken cancellationToken)
    {
        ShapeState<TRow>? state = null;
        ObserverBox[] observers;
        var reexecute = false;
        var batchCompleted = false;

        lock (_gate)
        {
            if (_lifecycle != ShapeLifecycle.Active)
            {
                return ValueTask.CompletedTask;
            }

            var fullMode = Stream.Mode == LogMode.Full;
            var publish = false;

            foreach (var message in messages)
            {
                if (_awaitingInitialReplay)
                {
                    if (message is ControlMessage { Control: ControlMessage.MustRefetch })
                    {
                        _awaitingInitialReplay = false;
                    }

                    continue;
                }

                switch (message)
                {
                    case ChangeMessage change:
                        // Changes leave the shape mid-sync until the batch that completes them; a multi-chunk catch-up
                        // is therefore published once, at its end, never half-applied.
                        _txIds.RecordPending(change);
                        if (Apply(change, fullMode))
                        {
                            _isUpToDate = false;
                        }

                        break;

                    case ControlMessage { Control: ControlMessage.UpToDate }:
                        publish |= !_isUpToDate;
                        _isUpToDate = true;
                        batchCompleted = true;
                        if (_reexecuteSnapshotsPending)
                        {
                            _reexecuteSnapshotsPending = false;
                            reexecute = true;
                        }

                        break;

                    case ControlMessage { Control: ControlMessage.SubsetEnd } when Stream.IsUpToDate:
                        // An injected subset snapshot carries no up-to-date message; its end completes it.
                        publish |= !_isUpToDate;
                        _isUpToDate = true;
                        batchCompleted = true;
                        break;

                    case ControlMessage { Control: ControlMessage.MustRefetch }:
                        // Existing subscribers are NOT notified while syncing (Electric's N1 rule: avoid an empty
                        // intermediate flash), while Current transitions to syncing so IsUpToDate, GetRowsAsync,
                        // WaitForTxIdAsync, and new subscribers wait for the fresh post-rotation snapshot.
                        _rows.Clear();
                        _insertedKeys.Clear();
                        _pendingChanges.Clear();
                        _txIds.ResetAll();
                        _pendingReset = true;
                        _error = null;
                        _isUpToDate = false;
                        _reexecuteSnapshotsPending = true;
                        Volatile.Write(ref _current, CreateState(_current.Version, [], isReset: true));
                        break;

                    case ControlMessage { Control: ControlMessage.SnapshotEnd, IsSubsetSnapshot: false } snapshotEnd:
                        // Rows in the shape's snapshot carry no txids; its visibility is the evidence that earlier writes
                        // are in. A subset snapshot covers only its subset, so it doesn't count.
                        _txIds.RecordSnapshot(SnapshotMetadata.Parse(snapshotEnd.Headers));
                        break;

                    case ControlMessage { Control: ControlMessage.IdleStale }:
                        // Ordered under the stream's _processLock: keep materialized rows for stale-while-revalidate UI
                        // observers while marking IsUpToDate = false until the resume catch-up batch completes.
                        if (_isUpToDate)
                        {
                            _isUpToDate = false;
                            Volatile.Write(ref _current, CreateState(_current.Version, [], isReset: false));
                        }

                        break;
                }
            }

            observers = _observers;
            if (publish)
            {
                state = CommitState();
            }

            if (batchCompleted)
            {
                // The batch is in Current now: a seed taken from here on carries its evidence. Waiters still resolve
                // only after observers have it (CommitBatch below).
                _txIds.Stage();
            }
        }

        if (reexecute)
        {
            _ = ReexecuteSnapshotsAsync();
        }

        try
        {
            if (state is not null)
            {
                Notify(observers, state);
            }
        }
        finally
        {
            if (batchCompleted)
            {
                _txIds.CommitBatch();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Applies one change. Returns false when it was ignored or skipped.</summary>
    private bool Apply(ChangeMessage change, bool fullMode)
    {
        var key = change.Key;
        try
        {
            switch (change.Operation)
            {
                case ChangeOperation.Insert:
                {
                    var row = Deserialize(change.Value);
                    if (!fullMode)
                    {
                        _insertedKeys.Add(key);
                    }

                    _rows.TryGetValue(key, out var previous);
                    _rows[key] = row;
                    _pendingChanges.Add(new(ChangeOperation.Insert, key, row, previous));
                    return true;
                }

                case ChangeOperation.Update:
                {
                    if (!fullMode && !_insertedKeys.Contains(key))
                    {
                        return false;
                    }

                    var existed = _rows.TryGetValue(key, out var previous);
                    if (!existed && Stream.Options.Replica != Replica.Full)
                    {
                        // A partial update for a row we never had (its insert was skipped as unreadable): building
                        // a row from it would fill the missing columns with defaults.
                        return false;
                    }

                    var row = existed ? Merge(previous!, change.Value) : Deserialize(change.Value);
                    _rows[key] = row;
                    _pendingChanges.Add(new(ChangeOperation.Update, key, row, previous));
                    return true;
                }

                case ChangeOperation.Delete:
                {
                    if (!fullMode && !_insertedKeys.Remove(key))
                    {
                        return false;
                    }

                    if (!_rows.Remove(key, out var previous))
                    {
                        return false;
                    }

                    _pendingChanges.Add(new(ChangeOperation.Delete, key, default, previous));
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            // One bad row (say an `infinity` timestamp in a DateTimeOffset column) must not hide the whole shape:
            // skip it, keeping any previous version, and leave ShapeState.Error for a stream that actually stopped.
            Log.RowSkipped(_logger, ex, typeof(TRow).Name, key);
        }

        return false;
    }

    private TRow Deserialize(JsonObject value) =>
        value.Deserialize(_typeInfo) ?? throw new JsonException($"Row deserialized to null.");

    private TRow Merge(TRow existing, JsonObject delta)
    {
        if (JsonSerializer.SerializeToNode(existing, _typeInfo) is not JsonObject merged)
        {
            return Deserialize(delta);
        }

        foreach (var (column, value) in delta)
        {
            merged[column] = value?.DeepClone();
        }

        return Deserialize(merged);
    }

    /// <summary>Builds and stores the next state from pending changes. Call under <c>_gate</c>.</summary>
    private ShapeState<TRow> CommitState()
    {
        var state = CreateState(_current.Version + 1, [.. _pendingChanges], _pendingReset);
        _pendingChanges.Clear();
        _pendingReset = false;
        Volatile.Write(ref _current, state);
        return state;
    }

    /// <summary>Delivers to every observer; failures are collected and rethrown so the stream logs them.</summary>
    private static void Notify(ObserverBox[] observers, ShapeState<TRow> state)
    {
        List<Exception>? errors = null;
        foreach (var o in observers)
        {
            try
            {
                o.OnNext(state);
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors is not null)
        {
            throw new AggregateException("One or more shape observers threw.", errors);
        }
    }

    private ShapeState<TRow> CreateState(long version, IReadOnlyList<ShapeChange<TRow>> changes, bool isReset) =>
        new(version, _rows.ToImmutable(), _isUpToDate, Stream.LastSyncedAt, _error, Stream.LastOffset, Stream.ShapeHandle, changes, isReset);

    private void OnStreamError(Exception error)
    {
        ObserverBox[] observers;
        ShapeState<TRow> state;
        lock (_gate)
        {
            if (_lifecycle != ShapeLifecycle.Active)
            {
                return;
            }

            _error = error;
            _lifecycle = ShapeLifecycle.Faulted;
            observers = _observers;
            _observers = [];
            state = CommitState();
        }

        try
        {
            Notify(observers, state);
        }
        catch (AggregateException)
        {
            // Observers are being terminated with the stream's error anyway.
        }

        foreach (var o in observers)
        {
            o.OnError(error);
        }

        _txIds.Fail(error);
    }

    private void OnStreamCompleted()
    {
        ObserverBox[] observers;
        lock (_gate)
        {
            if (_lifecycle != ShapeLifecycle.Active)
            {
                return;
            }

            _lifecycle = ShapeLifecycle.Completed;
            observers = _observers;
            _observers = [];
        }

        foreach (var o in observers)
        {
            o.OnCompleted();
        }

        _txIds.Complete();
    }

    private async Task ReexecuteSnapshotsAsync()
    {
        SubsetParams[] requests;
        lock (_gate)
        {
            requests = [.. _requestedSnapshots.Values];
        }

        foreach (var subset in requests)
        {
            try
            {
                await Stream.RequestSnapshotAsync(subset).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return; // The stream stopped; nothing left to reload.
            }
            catch (Exception ex)
            {
                // The stream itself is fine; a failed subset reload is reported, not latched as the shape's error.
                Log.SnapshotReexecuteFailed(_logger, ex, typeof(TRow).Name);
            }
        }
    }

    private static string SubsetKey(SubsetParams subset) =>
        string.Join(
            '\u001f',
            subset.Where,
            subset.WhereExpr?.ToJson().ToJsonString(),
            string.Join('\u001e', subset.Params ?? []),
            subset.Limit,
            subset.Offset,
            subset.OrderBy,
            subset.OrderByExpr is { } orderBy ? SubsetOrderBy.ToJson(orderBy).ToJsonString() : null,
            subset.Method);

    /// <summary>True once disposed; the client cache replaces disposed shapes.</summary>
    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _lifecycle == ShapeLifecycle.Disposed;
            }
        }
    }

    private enum ShapeLifecycle
    {
        Active,
        Completed,
        Faulted,
        Disposed,
    }

    private void Remove(ObserverBox box)
    {
        lock (_gate)
        {
            _observers = [.. _observers.Where(o => !ReferenceEquals(o, box))];
        }

        UsageChanged?.Invoke();
    }

    /// <summary>Delivers states in version order, at most once each, and isolates observer exceptions from the stream.</summary>
    private sealed class ObserverBox(IObserver<ShapeState<TRow>> observer)
    {
        private readonly object _gate = new();
        private long _lastVersion = -1;
        private bool _stopped;

        public void OnNext(ShapeState<TRow> state)
        {
            lock (_gate)
            {
                if (_stopped || state.Version <= _lastVersion)
                {
                    return;
                }

                _lastVersion = state.Version;
                observer.OnNext(state);
            }
        }

        public void OnError(Exception error)
        {
            lock (_gate)
            {
                if (_stopped)
                {
                    return;
                }

                _stopped = true;
                observer.OnError(error);
            }
        }

        public void OnCompleted()
        {
            lock (_gate)
            {
                if (_stopped)
                {
                    return;
                }

                _stopped = true;
                observer.OnCompleted();
            }
        }
    }

    private sealed class ActionObserver(Action<ShapeState<TRow>> onNext) : IObserver<ShapeState<TRow>>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(ShapeState<TRow> value) => onNext(value);
    }

    private sealed class TaskObserver(TaskCompletionSource<ShapeState<TRow>> tcs) : IObserver<ShapeState<TRow>>
    {
        public void OnCompleted() => tcs.TrySetException(new InvalidOperationException("The shape stopped before it was up to date."));

        public void OnError(Exception error) => tcs.TrySetException(error);

        public void OnNext(ShapeState<TRow> value)
        {
            if (value.Error is { } error)
            {
                tcs.TrySetException(error);
            }
            else if (value.IsUpToDate)
            {
                tcs.TrySetResult(value);
            }
        }
    }

    private sealed class Unsubscriber(Shape<TRow> shape, ObserverBox box) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                shape.Remove(box);
            }
        }
    }
}
