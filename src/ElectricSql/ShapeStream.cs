using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ElectricSql.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ElectricSql;

/// <summary>Receives batches of shape-log messages from a <see cref="ShapeStream"/>.</summary>
/// <remarks>The stream waits for every subscriber before it processes the next batch.</remarks>
public delegate ValueTask ShapeMessagesHandler(IReadOnlyList<ShapeMessage> messages, CancellationToken cancellationToken);

/// <summary>
/// Streams a shape's log from Electric: the initial snapshot, then live changes. The .NET counterpart of
/// <c>ShapeStream</c> in <c>@electric-sql/client</c>.
/// </summary>
/// <remarks>
/// <para>The stream starts when the first subscriber subscribes and runs until it is disposed, until a non-retryable error
/// stops it, or (with <see cref="ShapeStreamOptions.Live"/> off) until the initial sync completes.</para>
/// <para>Network failures, 5xx and 429 responses are retried with <see cref="BackoffOptions"/>. Other failures go to
/// <see cref="ShapeStreamOptions.OnError"/>; without a handler they stop the stream and are reported to subscribers.</para>
/// <para>For materialized rows use <see cref="Shape{TRow}"/>.</para>
/// </remarks>
public sealed class ShapeStream : IObservable<IReadOnlyList<ShapeMessage>>, IAsyncDisposable, IDisposable
{
    private const int MaxConsecutiveErrorRetries = 50;
    private const int MaxStaleCacheRetries = 3;
    private const int MaxSnapshotRetries = 5;
    private const int MaxShortSseConnections = 3;
    private static readonly TimeSpan MinSseConnectionDuration = TimeSpan.FromSeconds(1);
    private static readonly HttpRequestOptionsKey<bool> BrowserStreamingKey = new("WebAssemblyEnableStreamingResponse");
    private static readonly IReadOnlyDictionary<string, ColumnInfo> EmptySchema = new Dictionary<string, ColumnInfo>();

    private static readonly HashSet<string> ReservedParams = new(StringComparer.Ordinal)
    {
        "offset", "handle", "live", "cursor", "cache-buster", "live_sse", "experimental_live_sse", "expired_handle", "log",
    };

    private static readonly HashSet<string> ProtocolParams = new(StringComparer.Ordinal)
    {
        "offset", "handle", "live", "cursor", "cache-buster", "live_sse", "experimental_live_sse", "expired_handle", "log", "secret",
    };

    private readonly Func<HttpClient> _httpFactory;
    private readonly ElectricClientOptions? _clientOptions;
    private readonly ILogger _logger;
    private readonly MessageParser _parser;
    private readonly BackoffOptions _backoff;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _processLock = new(1, 1);
    private readonly SnapshotTracker _snapshots = new();
    private TxIdTracker _txIds = new();
    private TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, RequestValue> _headers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RequestValue> _params = new(StringComparer.Ordinal);
    private readonly Queue<(long Timestamp, string Offset)> _recentRequests = new();
    private readonly IRuntimeVisibility? _visibility;
    private readonly TimeProvider _time;
    private readonly ExpiredShapesCache _expired;
    private readonly ChunkPrefetcher _prefetcher;
    private static readonly AsyncLocal<ShapeStream?> CurrentDispatchStream = new();
    private static int s_warnedOnHttp;

    // Lifecycle & subscriber list. Mutated only under _gate.
    private Subscriber[] _subscribers = [];
    private StreamLifecycle _lifecycle = StreamLifecycle.NotStarted;
    private Task? _loop;

    // Sync state. Written by the request loop, or by a snapshot request while the loop is paused, under _processLock.
    private volatile string? _handle;
    private Offset _offset;
    private string? _cursor;
    private IReadOnlyDictionary<string, ColumnInfo>? _schema;
    private volatile SyncPhase _phase = SyncPhase.Initial;
    private volatile bool _connected;
    private long _lastSyncedAtTicks;
    private volatile Exception? _error;
    private int _shortSseConnections;
    private bool _sseFallback;
    private StaleCacheState _staleCache;
    private int _consecutiveErrorRetries;
    private int _fastLoopCount;

    // Request control & pause state. Mutated only under _gate.
    private CancellationTokenSource? _requestCts;
    private int _snapshotPauseCount;
    private int _pendingReplayCount;
    private long _resetGeneration;
    private bool _idleSuspended;
    private bool _visibilityHidden;
    private TaskCompletionSource _resumed = CompletedSource();
    private bool _resumingFromPause;
    private TaskCompletionSource? _refreshTick;

    /// <summary>Creates a stream that sends requests with <paramref name="httpClient"/>.</summary>
    /// <param name="httpClient">The client to use. Its <see cref="HttpClient.Timeout"/> applies to each request's headers only.</param>
    /// <param name="options">The shape to stream. <see cref="ShapeStreamOptions.Url"/> is required.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="timeProvider">Clock for backoff, timeouts and wake detection. Defaults to <see cref="TimeProvider.System"/>.</param>
    public ShapeStream(HttpClient httpClient, ShapeStreamOptions options, ILogger<ShapeStream>? logger = null, TimeProvider? timeProvider = null)
        : this(() => httpClient, options, null, logger, timeProvider, null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
    }

    internal ShapeStream(
        Func<HttpClient> httpFactory,
        ShapeStreamOptions options,
        ElectricClientOptions? clientOptions,
        ILogger? logger,
        TimeProvider? timeProvider,
        ExpiredShapesCache? expiredShapes)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Url is null || !options.Url.IsAbsoluteUri)
        {
            throw new ArgumentException("ShapeStreamOptions.Url must be an absolute URL, for example http://localhost:3000/v1/shape.", nameof(options));
        }

        if (options.Offset is { } offset && !offset.IsInitial && offset != Offset.Now && options.Handle is null)
        {
            throw new ArgumentException("ShapeStreamOptions.Handle is required when resuming from an offset other than -1 or now.", nameof(options));
        }

        if (options.LiveRequestTimeout <= TimeSpan.Zero && options.LiveRequestTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentException("ShapeStreamOptions.LiveRequestTimeout must be positive, or Timeout.InfiniteTimeSpan to disable it.", nameof(options));
        }

        if (options.Params is not null)
        {
            var reserved = options.Params.Keys.Where(IsReservedParam).ToList();
            if (reserved.Count > 0)
            {
                throw new ArgumentException($"Cannot use reserved Electric parameter names in custom params: {string.Join(", ", reserved)}", nameof(options));
            }
        }

        Options = options;
        _httpFactory = httpFactory;
        _clientOptions = clientOptions;
        _logger = logger ?? NullLogger.Instance;
        _parser = new MessageParser(options);
        _backoff = options.Backoff ?? clientOptions?.Backoff ?? BackoffOptions.Default;
        _offset = options.Offset ?? Offset.Initial;
        _handle = options.Handle;
        _visibility = options.RuntimeVisibility ?? clientOptions?.RuntimeVisibility;
        _time = timeProvider ?? TimeProvider.System;
        _expired = expiredShapes ?? new ExpiredShapesCache();
        _prefetcher = new ChunkPrefetcher(SendPrefetchAsync);

        if (OperatingSystem.IsBrowser() && options.WarnOnHttp && options.Url.Scheme == Uri.UriSchemeHttp
            && Interlocked.Exchange(ref s_warnedOnHttp, 1) == 0)
        {
            Log.HttpInBrowser(_logger);
        }

        if (clientOptions is not null)
        {
            Merge(_headers, clientOptions.Headers);
            Merge(_params, clientOptions.Params);
        }

        Merge(_headers, options.Headers);
        Merge(_params, options.Params);
    }

    /// <summary>The options the stream was created with.</summary>
    public ShapeStreamOptions Options { get; }

    /// <summary>The current shape handle, once the server has assigned one.</summary>
    public string? ShapeHandle
    {
        get
        {
            lock (_gate)
            {
                return _handle;
            }
        }
    }

    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _lifecycle == StreamLifecycle.Disposed;
            }
        }
    }

    /// <summary>The offset of the last processed position in the log. Persist it with <see cref="ShapeHandle"/> to resume.</summary>
    public Offset LastOffset
    {
        get
        {
            lock (_gate)
            {
                return _offset;
            }
        }
    }

    /// <summary>True once the stream has caught up with the log, until the shape is rotated or suspended for idle.</summary>
    public bool IsUpToDate => _phase == SyncPhase.Live;

    /// <summary>True until the stream has completed its initial sync.</summary>
    public bool IsLoading => _phase is SyncPhase.Initial or SyncPhase.CatchingUp;

    /// <summary>True while the last request reached the server.</summary>
    public bool IsConnected => _connected;

    /// <summary>True once a subscriber has started the stream.</summary>
    public bool HasStarted => Volatile.Read(ref _loop) is not null;

    /// <summary>True while any pause reason (snapshot injection, idle suspend, or hidden runtime visibility) is active.</summary>
    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return IsPausedLocked;
            }
        }
    }

    /// <summary>The error that stopped the stream, if any.</summary>
    public Exception? Error => _error;

    /// <summary>True after repeated short SSE connections switched the stream to long polling.</summary>
    internal bool FellBackToLongPolling => _sseFallback;

    /// <summary>The log mode.</summary>
    public LogMode Mode => Options.Log;

    /// <summary>When the stream last caught up with the log.</summary>
    public DateTimeOffset? LastSyncedAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastSyncedAtTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>Time since the stream last caught up, or <see cref="TimeSpan.MaxValue"/> if it never has.</summary>
    public TimeSpan LastSynced => LastSyncedAt is { } at ? _time.GetUtcNow() - at : TimeSpan.MaxValue;

    /// <summary>Completes when the stream stops: after disposal, after a stopping error (see <see cref="Error"/>), or after a non-live sync.</summary>
    public Task Completion
    {
        get
        {
            lock (_gate)
            {
                return _completion.Task;
            }
        }
    }

    /// <summary>Subscribes to message batches. The first subscription starts the stream.</summary>
    /// <param name="onMessages">
    /// Receives each batch. The stream waits for it before continuing, so calling <see cref="RequestSnapshotAsync"/>,
    /// <see cref="ForceDisconnectAndRefreshAsync"/>, or <see cref="WaitForTxIdAsync"/> on the same stream inside
    /// <paramref name="onMessages"/> (including unawaited calls or child tasks that inherit its <see cref="AsyncLocal{T}"/>
    /// execution context) throws <see cref="InvalidOperationException"/>. Exceptions are logged and do not stop the stream.
    /// </param>
    /// <param name="onError">Receives the error that stops the stream.</param>
    /// <param name="onCompleted">Called when the stream stops without an error (including disposal).</param>
    /// <returns>Disposing the result unsubscribes.</returns>
    public IDisposable Subscribe(ShapeMessagesHandler onMessages, Action<Exception>? onError = null, Action? onCompleted = null) =>
        Subscribe(onMessages, onError, onCompleted, isInternal: false);

    /// <summary>Subscribes; internal subscriptions (a cached <see cref="Shape{TRow}"/>) don't count as usage for cache eviction.</summary>
    internal IDisposable Subscribe(ShapeMessagesHandler onMessages, Action<Exception>? onError, Action? onCompleted, bool isInternal)
    {
        ArgumentNullException.ThrowIfNull(onMessages);
        var subscriber = new Subscriber(onMessages, onError, onCompleted, isInternal);
        Exception? stoppedWith = null;
        var completed = false;

        lock (_gate)
        {
            switch (_lifecycle)
            {
                case StreamLifecycle.Disposed:
                    throw new ObjectDisposedException(nameof(ShapeStream));
                case StreamLifecycle.Faulted:
                    stoppedWith = _error;
                    break;
                case StreamLifecycle.Completed:
                    completed = true;
                    break;
                case StreamLifecycle.NotStarted:
                    _lifecycle = StreamLifecycle.Running;
                    _subscribers = [.. _subscribers, subscriber];
                    _loop = Task.Run(RunAsync);
                    break;
                case StreamLifecycle.Running:
                    _subscribers = [.. _subscribers, subscriber];
                    break;
            }
        }

        if (stoppedWith is not null)
        {
            Invoke(onError, stoppedWith);
        }
        else if (completed)
        {
            Invoke(onCompleted);
        }
        else if (!isInternal)
        {
            UsageChanged?.Invoke();
        }

        return new Unsubscriber(this, subscriber);
    }

    /// <summary>Raised when an external subscriber subscribes or unsubscribes.</summary>
    internal event Action? UsageChanged;

    /// <summary>Subscribers other than cached shapes.</summary>
    internal int ExternalSubscriberCount => Volatile.Read(ref _subscribers).Count(s => !s.IsInternal);

    /// <summary>True while the client cache has disconnected this stream for being idle.</summary>
    internal bool IsSuspendedForIdle
    {
        get
        {
            lock (_gate)
            {
                return _idleSuspended;
            }
        }
    }

    /// <summary>Closes the live connection but keeps the offset and handle, so <see cref="ResumeFromIdle"/> only catches up.</summary>
    internal void SuspendForIdle()
    {
        lock (_gate)
        {
            if (_idleSuspended || _lifecycle != StreamLifecycle.Running)
            {
                return;
            }

            var wasPaused = IsPausedLocked;
            _idleSuspended = true;
            UpdatePauseTransitionLocked(wasPaused);
        }

        // Deliver the Stale transition strictly under _processLock so it cannot overtake or be overtaken by an
        // in-flight batch. Fast-path synchronously when _processLock is uncontended (avoiding any lock-order cycle
        // with ElectricClient._gate when contended).
        if (_processLock.Wait(0))
        {
            try
            {
                ApplyIdleStaleUnderProcessLock();
            }
            finally
            {
                _processLock.Release();
            }
        }
        else
        {
            _ = PropagateIdleStaleAsync();
        }
    }

    /// <summary>Reconnects a stream suspended by <see cref="SuspendForIdle"/>, starting with a catch-up request.</summary>
    internal void ResumeFromIdle()
    {
        lock (_gate)
        {
            if (!_idleSuspended)
            {
                return;
            }

            var wasPaused = IsPausedLocked;
            _idleSuspended = false;
            UpdatePauseTransitionLocked(wasPaused);
        }
    }

    /// <summary>
    /// Called under <c>ElectricClient._gate</c> before attaching a new <see cref="Shape{TRow}"/> to a cached stream.
    /// Returns <see langword="true"/> when the running stream must replay from <see cref="Offset.Initial"/>; restarts a
    /// completed non-live stream directly from <see cref="Offset.Initial"/>.
    /// </summary>
    internal bool PrepareForNewShapeSubscriber()
    {
        lock (_gate)
        {
            switch (_lifecycle)
            {
                case StreamLifecycle.Running:
                    var wasPaused = IsPausedLocked;
                    _pendingReplayCount++;
                    _resetGeneration++;
                    UpdatePauseTransitionLocked(wasPaused);
                    return true;
                case StreamLifecycle.Completed:
                    _resetGeneration++;
                    _offset = Offset.Initial;
                    _cursor = null;
                    _phase = SyncPhase.Initial;
                    _snapshots.Clear();
                    _txIds = new TxIdTracker();
                    _completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _prefetcher.Abort();
                    _lifecycle = StreamLifecycle.Running;
                    _loop = Task.Run(RunAsync);
                    return false;
                default:
                    return false;
            }
        }
    }

    internal void TriggerReplayFromStart() => _ = ReplayFromStartAsync();

    internal void ReleasePendingReplay()
    {
        lock (_gate)
        {
            var wasPaused = IsPausedLocked;
            _pendingReplayCount--;
            UpdatePauseTransitionLocked(wasPaused);
        }
    }

    private async Task ReplayFromStartAsync()
    {
        try
        {
            await _processLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                string? currentHandle;
                lock (_gate)
                {
                    currentHandle = _handle;
                }

                Reset(currentHandle);
                await PublishAsync([ControlMessage.Create(ControlMessage.MustRefetch)], _lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                _processLock.Release();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            ReleasePendingReplay();
        }
    }

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<IReadOnlyList<ShapeMessage>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        return Subscribe(
            (messages, _) =>
            {
                observer.OnNext(messages);
                return ValueTask.CompletedTask;
            },
            observer.OnError,
            observer.OnCompleted);
    }

    /// <summary>Removes every subscriber. The stream keeps running until it is disposed.</summary>
    public void UnsubscribeAll()
    {
        lock (_gate)
        {
            _subscribers = [];
        }

        UsageChanged?.Invoke();
    }

    /// <summary>
    /// Aborts the current live request and reconnects without long polling, so the stream catches up with the
    /// latest data right away. Completes when that catch-up request finishes.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Called from inside a <see cref="Subscribe(ShapeMessagesHandler, Action{Exception}?, Action?)"/> message handler on the
    /// same stream (including unawaited calls or child tasks that inherit its <see cref="AsyncLocal{T}"/> execution context).
    /// </exception>
    public Task ForceDisconnectAndRefreshAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfInsideMessageCallback(nameof(ForceDisconnectAndRefreshAsync));
        TaskCompletionSource tick;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_lifecycle == StreamLifecycle.Disposed, this);
            if (_lifecycle != StreamLifecycle.Running)
            {
                // Not running: there is no connection to refresh, and the first request is a fresh one anyway.
                return Task.CompletedTask;
            }

            tick = _refreshTick ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_phase == SyncPhase.Live)
            {
                _requestCts?.Cancel();
            }
        }

        return tick.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Loads a subset of the shape and injects it into the stream as insert messages, followed by
    /// <c>snapshot-end</c> and <c>subset-end</c> control messages. Live changes already visible in the snapshot
    /// are then skipped. Only available with <see cref="LogMode.ChangesOnly"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The stream is in <see cref="LogMode.Full"/>, has already completed a non-live sync, or this method was called from
    /// inside a <see cref="Subscribe(ShapeMessagesHandler, Action{Exception}?, Action?)"/> message handler on the same stream
    /// (including unawaited calls or child tasks that inherit its <see cref="AsyncLocal{T}"/> execution context).
    /// </exception>
    public async Task<SnapshotResult> RequestSnapshotAsync(SubsetParams subset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subset);
        ThrowIfInsideMessageCallback(nameof(RequestSnapshotAsync));
        if (Options.Log == LogMode.Full)
        {
            throw new InvalidOperationException("Snapshot requests are not supported in full mode, as the consumer is guaranteed to observe all data.");
        }

        EnsureRunningOrStart();
        AcquireSnapshotPause();
        try
        {
            var (result, responseOffset, responseHandle, rotated, snapshotGeneration) = await FetchSnapshotCoreAsync(subset, cancellationToken).ConfigureAwait(false);

            await _processLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (rotated is not null && rotated != _handle)
                {
                    // The shape was rotated. Treat it like a 409 on the main loop, so subscribers drop the old shape's
                    // rows before this snapshot (from the new shape) lands. Shape<TRow> then repeats its snapshots.
                    Log.MustRefetch(_logger, Options.Table, rotated);
                    Reset(rotated);
                    _staleCache = _staleCache.WithBuster();
                    await PublishAsync([ControlMessage.Create(ControlMessage.MustRefetch)], cancellationToken).ConfigureAwait(false);
                }

                _snapshots.Add(result.Metadata, [.. result.Data.Select(m => m.Key)]);
                var messages = new List<ShapeMessage>(result.Data.Count + 2);
                messages.AddRange(result.Data);
                messages.Add(new ControlMessage(ControlMessage.SnapshotEnd, SnapshotEndHeaders(result.Metadata)) { IsSubsetSnapshot = true });
                messages.Add(new ControlMessage(ControlMessage.SubsetEnd, SubsetEndHeaders(subset)));
                await PublishAsync(messages, cancellationToken).ConfigureAwait(false);

                foreach (var change in result.Data)
                {
                    _txIds.RecordPending(change);
                }

                _txIds.CommitBatch();

                if ((responseHandle is not null || responseOffset is not null) && (rotated is not null || !HasResetSince(snapshotGeneration)))
                {
                    lock (_gate)
                    {
                        if (responseHandle is not null)
                        {
                            _handle = responseHandle;
                        }

                        if (responseOffset is { } offset)
                        {
                            _offset = offset;
                        }
                    }
                }
            }
            finally
            {
                _processLock.Release();
            }

            return result;
        }
        finally
        {
            ReleaseSnapshotPause();
        }
    }

    /// <summary>Adds txid evidence carried by a seed (see <see cref="ShapeSeed{TRow}.Snapshots"/>).</summary>
    internal void ImportTxIdEvidence(IEnumerable<SnapshotMetadata> snapshots, IEnumerable<ulong> txIds) =>
        _txIds.Import(snapshots, txIds);

    /// <summary>Loads a subset of the shape without injecting it into the stream.</summary>
    public async Task<SnapshotResult> FetchSnapshotAsync(SubsetParams subset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subset);
        var (result, _, _, _, _) = await FetchSnapshotCoreAsync(subset, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Waits until Postgres transaction <paramref name="txid"/> (for example from <c>pg_current_xact_id()</c>) is known
    /// to be committed in what has been delivered to subscribers. Evidence is either a delivered
    /// <see cref="ChangeMessage"/> carrying the txid (up to the 256 most recent are remembered) or a full snapshot whose
    /// visibility (<c>xmin</c>/<c>xmax</c>/<c>xip_list</c>) shows the transaction had committed when it was taken. The
    /// second resolves even for a transaction that changed no row of this shape. A transaction committed after the
    /// snapshot resolves only through a change message, so its row must belong to the shape.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Called from inside a <see cref="Subscribe(ShapeMessagesHandler, Action{Exception}?, Action?)"/> message handler on the
    /// same stream (including unawaited calls or child tasks that inherit its <see cref="AsyncLocal{T}"/> execution context).
    /// </exception>
    public Task WaitForTxIdAsync(ulong txid, CancellationToken cancellationToken = default)
    {
        ThrowIfInsideMessageCallback(nameof(WaitForTxIdAsync));
        return _txIds.WaitAsync(txid, () => Subscribe((_, _) => ValueTask.CompletedTask), cancellationToken);
    }

    /// <summary>Stops the stream and waits for its loop to finish, even if <see cref="Dispose"/> already ran.</summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (Volatile.Read(ref _loop) is { } loop)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>Stops the stream without waiting. <see cref="Completion"/> completes once the loop has exited.</summary>
    public void Dispose()
    {
        var notifyIdleDispose = false;
        lock (_gate)
        {
            if (_lifecycle == StreamLifecycle.Disposed)
            {
                return;
            }

            var wasNotStarted = _lifecycle == StreamLifecycle.NotStarted;
            _lifecycle = StreamLifecycle.Disposed;
            _lifetime.Cancel();
            if (wasNotStarted)
            {
                notifyIdleDispose = true;
                _completion.TrySetResult();
            }
        }

        if (notifyIdleDispose)
        {
            _txIds.Fail(new OperationCanceledException(_lifetime.Token));
        }
    }

    private void EnsureRunningOrStart()
    {
        Exception? fault = null;
        lock (_gate)
        {
            switch (_lifecycle)
            {
                case StreamLifecycle.Disposed:
                    throw new ObjectDisposedException(nameof(ShapeStream));
                case StreamLifecycle.Faulted:
                    fault = _error;
                    break;
                case StreamLifecycle.Completed:
                    throw new InvalidOperationException("Cannot request a snapshot after a non-live stream has completed.");
                case StreamLifecycle.NotStarted:
                    _lifecycle = StreamLifecycle.Running;
                    _loop = Task.Run(RunAsync);
                    break;
                case StreamLifecycle.Running:
                    break;
            }
        }

        if (fault is not null)
        {
            ExceptionDispatchInfo.Capture(fault).Throw();
        }
    }

    private void ThrowIfInsideMessageCallback(string methodName)
    {
        if (ReferenceEquals(CurrentDispatchStream.Value, this))
        {
            throw new InvalidOperationException(
                $"{methodName} cannot be called from inside a ShapeStream message handler on the same stream because the stream awaits all subscribers before advancing (note: child tasks inherit this AsyncLocal guard unless ExecutionContext flow is suppressed).");
        }
    }

    private async Task RunAsync()
    {
        var ct = _lifetime.Token;
        var transientAttempt = 0;
        var transientBound = _backoff.InitialDelay;
        Exception? stoppedWith = null;
        var completedNormally = false;
        Subscriber[] subscribers = [];
        TxIdTracker runTxIds;
        TaskCompletionSource runCompletion;
        lock (_gate)
        {
            runTxIds = _txIds;
            runCompletion = _completion;
        }

        using var visibility = _visibility?.Subscribe(state => SetVisibilityPaused(state == RuntimeVisibilityState.Hidden));
        if (_visibility is not null)
        {
            SetVisibilityPaused(_visibility.CurrentState == RuntimeVisibilityState.Hidden);
        }

        // Outside the browser (where visibility covers it), detect sleep/wake via timer drift and reconnect at once
        // instead of waiting for a dead long poll to time out. Mirrors the TypeScript client.
        using var wakeTimer = _visibility is null && !OperatingSystem.IsBrowser() ? StartWakeDetection() : null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await WaitWhilePausedAsync(ct).ConfigureAwait(false);
                if (!Options.Live && _phase == SyncPhase.Live)
                {
                    lock (_gate)
                    {
                        if (IsPausedLocked || _phase != SyncPhase.Live)
                        {
                            continue;
                        }

                        _connected = false;
                        _error = null;
                        if (_lifecycle != StreamLifecycle.Disposed)
                        {
                            _lifecycle = StreamLifecycle.Completed;
                        }

                        _refreshTick?.TrySetCanceled(CancellationToken.None);
                        _refreshTick = null;
                        subscribers = _subscribers;
                        _subscribers = [];
                        completedNormally = true;
                        break;
                    }
                }

                try
                {
                    if (_phase != SyncPhase.Live)
                    {
                        await CheckFastLoopAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        _fastLoopCount = 0;
                        _recentRequests.Clear();
                    }

                    await RequestAsync(ct).ConfigureAwait(false);
                    transientAttempt = 0;
                    transientBound = _backoff.InitialDelay;
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    // Disposed mid-request; the transport may report that as an I/O error rather than a cancellation.
                    break;
                }
                catch (RestartException)
                {
                    // Aborted on purpose (pause, refresh or live-request watchdog); reconnect right away.
                }
                catch (Exception ex) when (IsTransient(ex) && (_backoff.MaxRetries is not { } max || transientAttempt < max))
                {
                    _connected = false;
                    transientAttempt++;
                    try
                    {
                        _backoff.OnFailedAttempt?.Invoke(ex);
                    }
                    catch (Exception callbackEx)
                    {
                        stoppedWith = callbackEx;
                        break;
                    }

                    var jitter = TimeSpan.FromTicks((long)(Random.Shared.NextDouble() * transientBound.Ticks));
                    var wait = Max(RetryAfter(ex, _time.GetUtcNow()), Min(jitter, _backoff.MaxDelay));
                    transientBound = Min(TimeSpan.FromTicks((long)(transientBound.Ticks * _backoff.Multiplier)), _backoff.MaxDelay);
                    Log.TransientFailure(_logger, ex, Options.Table, transientAttempt, (long)wait.TotalMilliseconds);
                    await Task.Delay(wait, _time, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _connected = false;
                    if (!await HandleErrorAsync(ex, ct).ConfigureAwait(false))
                    {
                        stoppedWith = ex;
                        break;
                    }

                    transientAttempt = 0;
                    transientBound = _backoff.InitialDelay;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception unexpected)
        {
            stoppedWith = unexpected;
        }
        finally
        {
            _prefetcher.Abort();
            if (!completedNormally)
            {
                lock (_gate)
                {
                    _connected = false;
                    _error = stoppedWith;
                    if (_lifecycle != StreamLifecycle.Disposed)
                    {
                        _lifecycle = stoppedWith is not null ? StreamLifecycle.Faulted : StreamLifecycle.Completed;
                    }

                    _refreshTick?.TrySetCanceled(CancellationToken.None);
                    _refreshTick = null;
                    subscribers = _subscribers;
                    _subscribers = [];
                }
            }

            if (stoppedWith is not null)
            {
                Log.Stopped(_logger, stoppedWith, Options.Table);
                runTxIds.Fail(stoppedWith);
                foreach (var s in subscribers)
                {
                    Invoke(s.OnError, stoppedWith);
                }
            }
            else
            {
                if (ct.IsCancellationRequested)
                {
                    runTxIds.Fail(new OperationCanceledException(ct));
                }
                else
                {
                    runTxIds.Complete();
                }

                foreach (var s in subscribers)
                {
                    Invoke(s.OnCompleted);
                }
            }

            runCompletion.TrySetResult();
        }
    }

    private void Invoke(Action<Exception>? callback, Exception error)
    {
        try
        {
            callback?.Invoke(error);
        }
        catch (Exception ex)
        {
            Log.SubscriberFailed(_logger, ex, Options.Table);
        }
    }

    private void Invoke(Action? callback)
    {
        try
        {
            callback?.Invoke();
        }
        catch (Exception ex)
        {
            Log.SubscriberFailed(_logger, ex, Options.Table);
        }
    }

    private async Task<bool> HandleErrorAsync(Exception error, CancellationToken ct)
    {
        _error = error;
        if (Options.OnError is not { } handler)
        {
            return false;
        }

        RetryOptions? retry;
        try
        {
            retry = await handler(error, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.ErrorHandlerFailed(_logger, ex, Options.Table);
            return false;
        }

        // Like the TypeScript client, the handler sees missing-header errors but cannot retry them:
        // they come from proxy configuration and would fail the same way again.
        if (retry is null || error is ElectricMissingHeadersException)
        {
            return false;
        }

        Merge(_params, retry.Params);
        Merge(_headers, retry.Headers);

        var attempt = Interlocked.Increment(ref _consecutiveErrorRetries);
        if (attempt > MaxConsecutiveErrorRetries)
        {
            Log.ErrorRetriesExhausted(_logger, Options.Table, MaxConsecutiveErrorRetries);
            return false;
        }

        Log.ErrorHandlerRetry(_logger, error, Options.Table, attempt);
        _error = null;
        _fastLoopCount = 0;
        _recentRequests.Clear();

        var bound = Min(
            TimeSpan.FromTicks((long)(_backoff.InitialDelay.Ticks * Math.Pow(_backoff.Multiplier, attempt - 1))),
            _backoff.MaxDelay);
        var delay = TimeSpan.FromTicks((long)(Random.Shared.NextDouble() * bound.Ticks));
        await Task.Delay(delay, _time, ct).ConfigureAwait(false);
        return true;
    }

    private async Task RequestAsync(CancellationToken ct)
    {
        bool refreshing;
        bool resumingFromPause;
        lock (_gate)
        {
            refreshing = _refreshTick is not null;
            resumingFromPause = _resumingFromPause;
            _resumingFromPause = false;
        }

        var canLongPoll = !refreshing && !resumingFromPause;
        var live = canLongPoll && _phase == SyncPhase.Live;
        var useSse = live && Options.LiveSse && !_sseFallback;
        var request = await BuildRequestAsync(canLongPoll, null, isSnapshot: false, ct).ConfigureAwait(false);
        var url = useSse ? AppendQuery(request.Url, "experimental_live_sse=true&live_sse=true") : request.Url;

        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate)
        {
            _requestCts = requestCts;
            if (IsPausedLocked || (_refreshTick is not null && !refreshing && _phase == SyncPhase.Live))
            {
                requestCts.Cancel();
            }
        }

        try
        {
            Log.Request(_logger, Options.Table, QueryString.Redact(url));
            if (useSse)
            {
                await RequestSseAsync(url, request, requestCts, ct).ConfigureAwait(false);
            }
            else
            {
                using var watchdog = (live || refreshing) && Options.LiveRequestTimeout != Timeout.InfiniteTimeSpan
                    ? _time.CreateTimer(CancelQuietly, requestCts, Options.LiveRequestTimeout, Timeout.InfiniteTimeSpan)
                    : null;
                await RequestLongPollAsync(url, request, live, requestCts.Token, ct).ConfigureAwait(false);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested && requestCts.IsCancellationRequested)
        {
            // We aborted this request on purpose (pause, refresh, idle suspend or watchdog). Depending on timing the
            // transport reports that as cancellation or as an I/O error; either way it's a restart, not a failure.
            throw new RestartException();
        }
        finally
        {
            lock (_gate)
            {
                _requestCts = null;
            }
        }

        if (refreshing)
        {
            lock (_gate)
            {
                _refreshTick?.TrySetResult();
                _refreshTick = null;
            }
        }
    }

    private async Task RequestLongPollAsync(Uri url, BuiltRequest request, bool live, CancellationToken requestToken, CancellationToken ct)
    {
        var prefetched = live ? null : _prefetcher.TryTake(url);
        if (live)
        {
            _prefetcher.Abort();
        }

        using var response = prefetched is not null
            ? await prefetched.WaitAsync(requestToken).ConfigureAwait(false)
            : await SendAsync(url, request.Headers, HttpCompletionOption.ResponseHeadersRead, requestToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            await HandleConflictAsync(response, request, ct).ConfigureAwait(false);
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateFetchExceptionAsync(response, url, requestToken).ConfigureAwait(false);
        }

        if (!live)
        {
            _prefetcher.PrefetchAfter(url, response, request.Headers);
        }

        // Read the whole body before touching sync state, so a dropped connection never advances the offset.
        var body = response.StatusCode == HttpStatusCode.NoContent
            ? []
            : await response.Content.ReadAsByteArrayAsync(requestToken).ConfigureAwait(false);

        if (HasResetSince(request.ResetGeneration))
        {
            return;
        }

        if (await IsStaleResponseAsync(response, url, request.ShapeKey, ct).ConfigureAwait(false))
        {
            return;
        }

        if (response.StatusCode != HttpStatusCode.NoContent)
        {
            CheckRequiredHeaders(response, url, live);
        }

        var responseSchema = ReadSchema(response);
        var parseSchema = _schema ?? responseSchema ?? EmptySchema;
        var messages = _parser.ParseBatch(body, parseSchema, QueryString.Redact(url));
        if (response.StatusCode == HttpStatusCode.NoContent && messages.Count == 0)
        {
            // Older Electric versions (and some proxies) answer "nothing new" with 204: the client is caught up.
            messages.Add(ControlMessage.Create(ControlMessage.UpToDate));
        }

        await _processLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (HasResetSince(request.ResetGeneration))
            {
                return;
            }

            ApplyResponseMetadata(response, request.ShapeKey, responseSchema, advanceOffset: true);
            await OnMessagesAsync(messages, isSse: false, sseHeaderOffset: null, ct).ConfigureAwait(false);
        }
        finally
        {
            _processLock.Release();
        }
    }

    private async Task RequestSseAsync(Uri url, BuiltRequest request, CancellationTokenSource requestCts, CancellationToken ct)
    {
        using var message = CreateRequestMessage(HttpMethod.Get, url, request.Headers, sse: true);
        using var response = await SendMessageAsync(message, HttpCompletionOption.ResponseHeadersRead, requestCts.Token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            await HandleConflictAsync(response, request, ct).ConfigureAwait(false);
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateFetchExceptionAsync(response, url, requestCts.Token).ConfigureAwait(false);
        }

        if (await IsStaleResponseAsync(response, url, request.ShapeKey, ct).ConfigureAwait(false))
        {
            return;
        }

        CheckRequiredHeaders(response, url, live: true);
        var responseSchema = ReadSchema(response);
        var parseSchema = _schema ?? responseSchema ?? EmptySchema;
        var sseHeaderOffset = GetHeader(response, "electric-offset") is { Length: > 0 } ho ? new Offset(ho) : (Offset?)null;

        await _processLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (HasResetSince(request.ResetGeneration))
            {
                return;
            }

            // Do NOT advance _offset when SSE headers arrive: if the stream drops mid-transaction before up-to-date,
            // the buffered ops are discarded and the next request must resume from the previously committed offset.
            ApplyResponseMetadata(response, request.ShapeKey, responseSchema, advanceOffset: false);
        }
        finally
        {
            _processLock.Release();
        }

        var started = _time.GetTimestamp();
        var shortConnection = false;
        var deliveredBatches = 0;
        try
        {
            var raw = await response.Content.ReadAsStreamAsync(requestCts.Token).ConfigureAwait(false);
            using var idleTimer = Options.LiveRequestTimeout == Timeout.InfiniteTimeSpan
                ? null
                : _time.CreateTimer(CancelQuietly, requestCts, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            await using var stream = idleTimer is null ? raw : new IdleTimeoutStream(raw, idleTimer, Options.LiveRequestTimeout);

            // Buffer until up-to-date: a connection that drops mid-transaction must not apply half of it.
            var buffer = new List<ShapeMessage>();
            await foreach (var item in SseParser.Create(stream).EnumerateAsync(requestCts.Token).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(item.Data) || _parser.ParseMessage(item.Data, parseSchema) is not { } parsed)
                {
                    continue;
                }

                buffer.Add(parsed);
                if (parsed is ControlMessage { Control: ControlMessage.UpToDate or ControlMessage.MustRefetch })
                {
                    bool restart;
                    await _processLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (HasResetSince(request.ResetGeneration))
                        {
                            return;
                        }

                        restart = await OnMessagesAsync(buffer, isSse: true, sseHeaderOffset, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _processLock.Release();
                    }

                    buffer = [];
                    deliveredBatches++;
                    if (restart)
                    {
                        return;
                    }
                }
            }
        }
        finally
        {
            // Electric legitimately closes an SSE response right after a catch-up batch when the request started
            // behind the head of the log, so only connections that close quickly with no data count as short.
            var duration = _time.GetElapsedTime(started);
            if (duration < MinSseConnectionDuration && !requestCts.IsCancellationRequested && deliveredBatches == 0)
            {
                shortConnection = true;
                if (++_shortSseConnections >= MaxShortSseConnections)
                {
                    _sseFallback = true;
                    Log.SseFallback(_logger, Options.Table);
                }
            }
            else if (duration >= MinSseConnectionDuration || deliveredBatches > 0)
            {
                _shortSseConnections = 0;
            }
        }

        if (shortConnection && !_sseFallback)
        {
            var bound = Math.Min(5000, 100 * Math.Pow(2, _shortSseConnections));
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * bound), _time, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleConflictAsync(HttpResponseMessage response, BuiltRequest request, CancellationToken ct)
    {
        await _processLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (request.Handle is { } expired)
            {
                _expired.MarkExpired(request.ShapeKey, expired);
            }

            if (HasResetSince(request.ResetGeneration) && _handle != request.Handle)
            {
                return;
            }

            var newHandle = GetHeader(response, "electric-handle");
            if (newHandle is null)
            {
                Log.ConflictWithoutHandle(_logger, Options.Table);
            }

            Log.MustRefetch(_logger, Options.Table, newHandle);
            Reset(newHandle);
            _staleCache = _staleCache.WithBuster();
            await PublishAsync([ControlMessage.Create(ControlMessage.MustRefetch)], ct).ConfigureAwait(false);
        }
        finally
        {
            _processLock.Release();
        }
    }

    /// <summary>Applies a batch. Returns true when the batch rotated the shape and the current request must stop.</summary>
    private async Task<bool> OnMessagesAsync(List<ShapeMessage> batch, bool isSse, Offset? sseHeaderOffset, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return false;
        }

        Interlocked.Exchange(ref _consecutiveErrorRetries, 0);

        var mustRefetch = batch.FindIndex(m => m is ControlMessage { Control: ControlMessage.MustRefetch });
        if (mustRefetch >= 0)
        {
            await PublishAsync(batch.GetRange(0, mustRefetch + 1), ct).ConfigureAwait(false);
            Log.MustRefetch(_logger, Options.Table, null);
            Reset(null);
            return true;
        }

        var reachedUpToDate = batch[^1] is ControlMessage { Control: ControlMessage.UpToDate };
        if (reachedUpToDate && batch[^1] is ControlMessage upToDate)
        {
            _phase = SyncPhase.Live;
            Interlocked.Exchange(ref _lastSyncedAtTicks, _time.GetUtcNow().UtcTicks);
            if (isSse)
            {
                Offset? batchLastChangeOffset = null;
                foreach (var message in batch)
                {
                    if (message is ChangeMessage { LogOffset: { } changeOffset })
                    {
                        batchLastChangeOffset = batchLastChangeOffset is { } prev
                            ? Offset.MaxPosition(prev, changeOffset)
                            : changeOffset;
                    }
                }

                lock (_gate)
                {
                    _offset = Offset.AdvanceSse(_offset, sseHeaderOffset, batchLastChangeOffset, upToDate.GlobalLastSeenLsn);
                }
            }
        }

        var toPublish = batch;
        if (!_snapshots.IsEmpty)
        {
            toPublish = new List<ShapeMessage>(batch.Count);
            foreach (var message in batch)
            {
                if (message is ChangeMessage change)
                {
                    _snapshots.LastSeenLsn(change.Lsn);
                    if (_snapshots.ShouldReject(change))
                    {
                        continue;
                    }
                }
                else if (message is ControlMessage control)
                {
                    _snapshots.LastSeenLsn(control.GlobalLastSeenLsn);
                }

                toPublish.Add(message);
            }
        }

        await PublishAsync(toPublish, ct).ConfigureAwait(false);
        foreach (var message in toPublish)
        {
            if (message is ChangeMessage change)
            {
                _txIds.RecordPending(change);
            }
            else if (message is ControlMessage { Control: ControlMessage.SnapshotEnd, IsSubsetSnapshot: false } snapshotEnd)
            {
                // A full snapshot's visibility is evidence for every transaction it already contains, even though
                // its rows carry no txids. A subset snapshot covers only its subset, so it doesn't count.
                _txIds.RecordSnapshot(SnapshotMetadata.Parse(snapshotEnd.Headers));
            }
        }

        if (reachedUpToDate)
        {
            _txIds.CommitBatch();
            ApplyIdleStaleUnderProcessLock();
        }

        return false;
    }

    private async Task PropagateIdleStaleAsync()
    {
        try
        {
            await _processLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            ApplyIdleStaleUnderProcessLock();
        }
        finally
        {
            _processLock.Release();
        }
    }

    private void ApplyIdleStaleUnderProcessLock()
    {
        if (!IsSuspendedForIdle || _phase != SyncPhase.Live)
        {
            return;
        }

        _phase = SyncPhase.Stale;
        Subscriber[] subscribers;
        lock (_gate)
        {
            subscribers = _subscribers;
        }

        List<ShapeMessage>? staleBatch = null;
        foreach (var subscriber in subscribers)
        {
            if (!subscriber.IsInternal)
            {
                continue;
            }

            try
            {
                var vt = subscriber.OnMessages(staleBatch ??= [ControlMessage.Create(ControlMessage.IdleStale)], _lifetime.Token);
                if (!vt.IsCompletedSuccessfully)
                {
                    _ = ObserveAsync(vt.AsTask());
                }
            }
            catch (Exception ex)
            {
                Log.SubscriberFailed(_logger, ex, Options.Table);
            }
        }

        async Task ObserveAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.SubscriberFailed(_logger, ex, Options.Table);
            }
        }
    }

    private async Task PublishAsync(List<ShapeMessage> messages, CancellationToken ct)
    {
        if (messages.Count == 0)
        {
            return;
        }

        Subscriber[] subscribers;
        lock (_gate)
        {
            subscribers = _subscribers;
        }

        // Subscribers run concurrently, like the TypeScript client; the stream waits for all of them.
        await Task.WhenAll(subscribers.Select(subscriber => DeliverAsync(subscriber, messages, ct))).ConfigureAwait(false);
    }

    private async Task DeliverAsync(Subscriber subscriber, List<ShapeMessage> messages, CancellationToken ct)
    {
        var previous = CurrentDispatchStream.Value;
        if (!subscriber.IsInternal)
        {
            CurrentDispatchStream.Value = this;
        }

        try
        {
            await subscriber.OnMessages(messages, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.SubscriberFailed(_logger, ex, Options.Table);
        }
        finally
        {
            if (!subscriber.IsInternal)
            {
                CurrentDispatchStream.Value = previous;
            }
        }
    }

    private void Reset(string? handle)
    {
        lock (_gate)
        {
            _resetGeneration++;
            _offset = Offset.Initial;
            _handle = handle;
        }

        _cursor = null;
        _schema = null;
        _phase = SyncPhase.Initial;
        _connected = false;
        _snapshots.Clear();
        _txIds.ResetAll();
        _prefetcher.Abort();
    }

    private bool HasResetSince(long generation)
    {
        lock (_gate)
        {
            return _resetGeneration != generation;
        }
    }

    /// <summary>
    /// Detects a proxy/CDN serving a response for a handle known to be expired. Retries with a cache buster; once the
    /// budget is spent, resets and refetches once without <c>expired_handle</c> (self-heal). If even that refetch still
    /// serves the expired handle, fails with a non-retryable 502 <see cref="ElectricFetchException"/> rather than applying
    /// stale data, matching <c>@electric-sql/client</c>.
    /// </summary>
    private async Task<bool> IsStaleResponseAsync(HttpResponseMessage response, Uri url, string shapeKey, CancellationToken ct)
    {
        var handle = GetHeader(response, "electric-handle");
        if (_staleCache.Mode == StaleCacheMode.SelfHealing && handle is not null && handle == _staleCache.SelfHealHandle)
        {
            Log.StaleAfterSelfHeal(_logger, Options.Table, handle);
            _staleCache = StaleCacheState.None;
            _expired.MarkExpired(shapeKey, handle);
            throw new ElectricFetchException(
                HttpStatusCode.BadGateway,
                QueryString.Redact(url),
                ReadHeaders(response),
                null,
                null,
                $"Received stale cached response with expired shape handle \"{handle}\" after {MaxStaleCacheRetries} cache-busted retries and a full reset. " +
                "Check that your proxy/CDN includes all query parameters (especially 'handle' and 'offset') in its cache key.")
            {
                NonRetryable = true,
            };
        }

        if (handle is null || _expired.GetExpiredHandle(shapeKey) != handle)
        {
            _staleCache = StaleCacheState.None;
            return false;
        }

        var nextRetry = _staleCache.Mode == StaleCacheMode.RetryingStale ? _staleCache.RetryCount + 1 : 1;
        if (nextRetry <= MaxStaleCacheRetries)
        {
            Log.StaleResponse(_logger, Options.Table, handle, nextRetry);
            _staleCache = StaleCacheState.Retrying(nextRetry);
            return true;
        }

        _expired.Delete(shapeKey);
        _staleCache = StaleCacheState.SelfHealing(handle);
        await _processLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Reset(null);
            await PublishAsync([ControlMessage.Create(ControlMessage.MustRefetch)], ct).ConfigureAwait(false);
        }
        finally
        {
            _processLock.Release();
        }

        return true;
    }

    private void ApplyResponseMetadata(
        HttpResponseMessage response,
        string shapeKey,
        IReadOnlyDictionary<string, ColumnInfo>? responseSchema,
        bool advanceOffset)
    {
        _connected = true;
        if (_phase == SyncPhase.Initial)
        {
            _phase = SyncPhase.CatchingUp;
        }

        var handle = GetHeader(response, "electric-handle");
        var validHandle = handle is not null && handle != _expired.GetExpiredHandle(shapeKey) ? handle : null;
        var parsedOffset = advanceOffset && GetHeader(response, "electric-offset") is { Length: > 0 } offset
            ? new Offset(offset)
            : (Offset?)null;

        if (validHandle is not null || parsedOffset is not null)
        {
            lock (_gate)
            {
                if (validHandle is not null)
                {
                    _handle = validHandle;
                }

                if (parsedOffset is { } nextOffset)
                {
                    _offset = nextOffset;
                }
            }
        }

        if (GetHeader(response, "electric-cursor") is { } cursor)
        {
            _cursor = cursor;
        }

        if (responseSchema is not null)
        {
            _schema = responseSchema;
        }

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            Interlocked.Exchange(ref _lastSyncedAtTicks, _time.GetUtcNow().UtcTicks);
            Interlocked.Exchange(ref _consecutiveErrorRetries, 0);
        }
    }

    private static void CheckRequiredHeaders(HttpResponseMessage response, Uri url, bool live)
    {
        List<string>? missing = null;
        void Require(string name)
        {
            if (GetHeader(response, name) is null)
            {
                (missing ??= []).Add(name);
            }
        }

        Require("electric-offset");
        Require("electric-handle");
        Require(live ? "electric-cursor" : "electric-schema");

        if (missing is not null)
        {
            throw new ElectricMissingHeadersException(QueryString.Redact(url), missing);
        }
    }

    private static IReadOnlyDictionary<string, ColumnInfo>? ReadSchema(HttpResponseMessage response) =>
        GetHeader(response, "electric-schema") is { } json ? ShapeSchema.Parse(json) : null;

    private async Task CheckFastLoopAsync(CancellationToken ct)
    {
        const long windowMs = 500;
        const int threshold = 5;
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var offset = _offset.Value;

        while (_recentRequests.Count > 0 && now - _recentRequests.Peek().Timestamp > windowMs)
        {
            _recentRequests.Dequeue();
        }

        _recentRequests.Enqueue((now, offset));
        if (_recentRequests.Count(r => r.Offset == offset) < threshold)
        {
            return;
        }

        _recentRequests.Clear();
        _fastLoopCount++;
        if (_fastLoopCount == 1)
        {
            Log.FastLoop(_logger, Options.Table, offset);
            await _processLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Reset(null);
                _staleCache = _staleCache.WithBuster();
                await PublishAsync([ControlMessage.Create(ControlMessage.MustRefetch)], ct).ConfigureAwait(false);
            }
            finally
            {
                _processLock.Release();
            }

            return;
        }

        if (_fastLoopCount > 5)
        {
            throw new ElectricException(
                $"The shape request loop for {Options.Table} is not making progress at offset {offset}. " +
                "A proxy or CDN may be caching responses without including all query parameters in its cache key.");
        }

        var bound = Math.Min(5000, 100 * Math.Pow(2, _fastLoopCount));
        await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * bound), _time, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches a subset. A 409 is retried against the new handle without touching the stream's state: the stream
    /// learns about the rotation from its own next request, or from <see cref="RequestSnapshotAsync"/> when it injects
    /// the result. <c>RotatedHandle</c> is that new handle, if any.
    /// </summary>
    private async Task<(SnapshotResult Result, Offset? Offset, string? Handle, string? RotatedHandle, long ResetGeneration)> FetchSnapshotCoreAsync(SubsetParams subset, CancellationToken ct)
    {
        string? snapshotBaseHandle;
        Offset snapshotBaseOffset;
        long snapshotGeneration;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_lifecycle == StreamLifecycle.Disposed, this);
            snapshotBaseHandle = _handle;
            snapshotBaseOffset = _offset;
            snapshotGeneration = _resetGeneration;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var token = linked.Token;
        var method = subset.Method ?? Options.SubsetMethod;
        string? rotated = null;

        for (var attempt = 0; ; attempt++)
        {
            var request = await BuildRequestAsync(
                canLongPoll: false,
                method == SubsetMethod.Get ? subset : null,
                isSnapshot: true,
                token,
                rotated,
                explicitPosition: (snapshotBaseHandle, snapshotBaseOffset)).ConfigureAwait(false);
            var url = request.Url;
            if (attempt > 0)
            {
                url = AppendQuery(url, "cache-buster=" + Uri.EscapeDataString(CreateCacheBuster()));
            }

            using var message = method == SubsetMethod.Post
                ? CreateRequestMessage(HttpMethod.Post, url, request.Headers, sse: false, new StringContent(BuildSubsetBody(subset).ToJsonString(), Encoding.UTF8, "application/json"))
                : CreateRequestMessage(HttpMethod.Get, url, request.Headers, sse: false);

            using var response = await SendMessageAsync(message, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                if (attempt + 1 > MaxSnapshotRetries)
                {
                    throw new ElectricFetchException(
                        HttpStatusCode.BadGateway, QueryString.Redact(url), ReadHeaders(response), null, null,
                        $"Snapshot request stuck in a 409 retry loop after {MaxSnapshotRetries} attempts. Check the proxy/CDN cache key.");
                }

                if ((rotated ?? snapshotBaseHandle) is { } expired)
                {
                    _expired.MarkExpired(request.ShapeKey, expired);
                }

                rotated = GetHeader(response, "electric-handle") ?? rotated;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await CreateFetchExceptionAsync(response, url, token).ConfigureAwait(false);
            }

            var schema = _schema ?? ReadSchema(response) ?? throw new ElectricMissingHeadersException(QueryString.Redact(url), ["electric-schema"]);
            var body = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(body);
            }
            catch (JsonException ex)
            {
                throw new ElectricParseException($"The snapshot response from {QueryString.Redact(url)} is not JSON.", null, ex);
            }

            if (parsed is not JsonObject root || root["metadata"] is not JsonObject metadataNode)
            {
                throw new ElectricParseException($"Unexpected snapshot response from {QueryString.Redact(url)}.");
            }

            var data = root["data"] is JsonArray array ? _parser.ParseArray(array, schema).OfType<ChangeMessage>().ToList() : [];
            var responseOffset = GetHeader(response, "electric-offset") is { Length: > 0 } o ? new Offset(o) : (Offset?)null;
            return (new SnapshotResult(ParseSnapshotMetadata(metadataNode), data), responseOffset, GetHeader(response, "electric-handle"), rotated, snapshotGeneration);
        }
    }

    private async Task<BuiltRequest> BuildRequestAsync(
        bool canLongPoll,
        SubsetParams? subset,
        bool isSnapshot,
        CancellationToken ct,
        string? handleOverride = null,
        (string? Handle, Offset Offset)? explicitPosition = null)
    {
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var baseUrl = Options.Url!;
        foreach (var (key, value) in QueryString.Parse(baseUrl.Query))
        {
            query[key] = value;
        }

        var mapper = Options.ColumnMapper;
        if (Options.Table is { } table)
        {
            query["table"] = table;
        }

        if (Options.Where is { } where)
        {
            query["where"] = ColumnMapper.EncodeWhereClause(where, mapper);
        }

        if (Options.WhereParams is { } whereParams)
        {
            for (var i = 0; i < whereParams.Count; i++)
            {
                query[$"params[{i + 1}]"] = whereParams[i];
            }
        }

        if (Options.Columns is { Count: > 0 } columns)
        {
            query["columns"] = string.Join(',', columns.Select(c => ColumnMapper.QuoteIdentifier(mapper?.Encode(c) ?? c)));
        }

        if (Options.Replica == Replica.Full)
        {
            query["replica"] = "full";
        }

        KeyValuePair<string, RequestValue>[] parameters;
        KeyValuePair<string, RequestValue>[] headers;
        string? positionHandle;
        Offset positionOffset;
        long resetGeneration;
        lock (_gate)
        {
            parameters = [.. _params];
            headers = [.. _headers];
            (positionHandle, positionOffset) = explicitPosition ?? (_handle, _offset);
            resetGeneration = _resetGeneration;
        }

        foreach (var (key, value) in parameters)
        {
            if (await value.ResolveAsync(ct).ConfigureAwait(false) is { } resolved)
            {
                query[key] = resolved;
            }
        }

        var resolvedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in headers)
        {
            if (await value.ResolveAsync(ct).ConfigureAwait(false) is { } resolved)
            {
                resolvedHeaders[key] = resolved;
            }
        }

        if (_clientOptions?.Secret is { Length: > 0 } secret)
        {
            if (_clientOptions.SecretHeaderName is { Length: > 0 } headerName && CanSendHeaders)
            {
                resolvedHeaders[headerName] = secret;
            }
            else
            {
                query["secret"] = secret;
            }
        }

        if (subset is not null)
        {
            if (subset.WhereExpr is { } whereExpr)
            {
                query["subset__where"] = whereExpr.ToSql(mapper);
                query["subset__where_expr"] = whereExpr.ToJson().ToJsonString();
            }
            else if (subset.Where is { } subsetWhere)
            {
                query["subset__where"] = ColumnMapper.EncodeWhereClause(subsetWhere, mapper);
            }

            if (subset.Params is { Count: > 0 } subsetParams)
            {
                query["subset__params"] = SubsetParamsJson(subsetParams).ToJsonString();
            }

            if (subset.Limit is { } limit)
            {
                query["subset__limit"] = limit.ToString(CultureInfo.InvariantCulture);
            }

            if (subset.Offset is { } offset)
            {
                query["subset__offset"] = offset.ToString(CultureInfo.InvariantCulture);
            }

            if (subset.OrderByExpr is { Count: > 0 } orderByExpr)
            {
                query["subset__order_by"] = SubsetOrderBy.ToSql(orderByExpr, mapper);
                query["subset__order_by_expr"] = SubsetOrderBy.ToJson(orderByExpr).ToJsonString();
            }
            else if (subset.OrderBy is { } orderBy)
            {
                query["subset__order_by"] = ColumnMapper.EncodeWhereClause(orderBy, mapper);
            }
        }

        var shapeKey = CanonicalShapeKey(baseUrl, query);

        var usedHandle = handleOverride ?? positionHandle;
        query["offset"] = handleOverride is not null ? Offset.Initial.Value : positionOffset.Value;
        if (usedHandle is { } handle)
        {
            query["handle"] = handle;
        }

        if (_phase is SyncPhase.Live or SyncPhase.Stale && !isSnapshot)
        {
            query["cursor"] = _cursor ?? "";
            if (canLongPoll)
            {
                query["live"] = "true";
            }
        }

        query["log"] = Options.Log == LogMode.ChangesOnly ? "changes_only" : "full";

        if (_expired.GetExpiredHandle(shapeKey) is { } expiredHandle)
        {
            query["expired_handle"] = expiredHandle;
        }

        if (!isSnapshot && _staleCache.NeedsCacheBuster)
        {
            query["cache-buster"] = CreateCacheBuster();
        }

        var builder = new UriBuilder(baseUrl) { Query = QueryString.Build(query) };
        return new BuiltRequest(builder.Uri, resolvedHeaders, shapeKey, usedHandle, resetGeneration);
    }

    /// <summary>Browsers send custom headers only through CORS preflights that proxies often reject, so secrets go in the query string there.</summary>
    private static bool CanSendHeaders => !OperatingSystem.IsBrowser();

    private static HttpRequestMessage CreateRequestMessage(HttpMethod method, Uri url, Dictionary<string, string> headers, bool sse, HttpContent? content = null)
    {
        var message = new HttpRequestMessage(method, url) { Content = content };
        foreach (var (name, value) in headers)
        {
            // Content headers (Content-Type and the like) only apply when there is a body; GET never gets one,
            // since browsers' fetch rejects GET requests with a body.
            if (!message.Headers.TryAddWithoutValidation(name, value))
            {
                message.Content?.Headers.TryAddWithoutValidation(name, value);
            }
        }

        if (sse)
        {
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        if (OperatingSystem.IsBrowser())
        {
            // Without this, Blazor WebAssembly buffers the whole response and SSE never delivers.
            message.Options.Set(BrowserStreamingKey, true);
        }

        return message;
    }

    private static async Task<ElectricFetchException> CreateFetchExceptionAsync(HttpResponseMessage response, Uri url, CancellationToken ct)
    {
        string? text = null;
        JsonNode? json = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                try
                {
                    json = JsonNode.Parse(body);
                }
                catch (JsonException)
                {
                    text = body;
                }
            }
            else
            {
                text = body;
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            // The status code is what matters.
        }

        return new ElectricFetchException(response.StatusCode, QueryString.Redact(url), ReadHeaders(response), text, json);
    }

    private static Dictionary<string, string> ReadHeaders(HttpResponseMessage response)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers)
        {
            result[name.ToLowerInvariant()] = string.Join(", ", values);
        }

        foreach (var (name, values) in response.Content.Headers)
        {
            result[name.ToLowerInvariant()] = string.Join(", ", values);
        }

        return result;
    }

    private static string? GetHeader(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static bool IsTransient(Exception ex) => ex switch
    {
        ElectricFetchException fetch => fetch.IsTransient,
        HttpRequestException http => http.StatusCode is null || (int)http.StatusCode >= 500 || http.StatusCode == HttpStatusCode.TooManyRequests,
        IOException => true,
        TimeoutException => true,
        TaskCanceledException { InnerException: TimeoutException } => true,
        _ => false,
    };

    private static TimeSpan RetryAfter(Exception ex, DateTimeOffset now)
    {
        if (ex is not ElectricFetchException fetch || !fetch.Headers.TryGetValue("retry-after", out var value))
        {
            return TimeSpan.Zero;
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
        {
            return Min(Max(date - now, TimeSpan.Zero), TimeSpan.FromHours(1));
        }

        return TimeSpan.Zero;
    }

    /// <summary>
    /// Sends through the configured client, applying its <see cref="HttpClient.DefaultRequestVersion"/> and
    /// <see cref="HttpClient.DefaultVersionPolicy"/>. Those defaults only apply to HttpClient's convenience methods,
    /// not to <see cref="HttpClient.SendAsync(HttpRequestMessage, HttpCompletionOption, CancellationToken)"/>, so without
    /// this a client configured for HTTP/2 would still send HTTP/1.1.
    /// </summary>
    private Task<HttpResponseMessage> SendMessageAsync(HttpRequestMessage message, HttpCompletionOption completion, CancellationToken ct)
    {
        var http = _httpFactory();
        message.Version = http.DefaultRequestVersion;
        message.VersionPolicy = http.DefaultVersionPolicy;
        return http.SendAsync(message, completion, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, Dictionary<string, string> headers, HttpCompletionOption completion, CancellationToken ct)
    {
        using var message = CreateRequestMessage(HttpMethod.Get, url, headers, sse: false);
        return await SendMessageAsync(message, completion, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendPrefetchAsync(Uri url, Dictionary<string, string> headers, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        Log.Prefetch(_logger, Options.Table, QueryString.Redact(url));

        // Buffer the whole body so a prefetched chunk is complete when the loop takes it.
        return await SendAsync(url, headers, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
    }

    private void SetVisibilityPaused(bool hidden)
    {
        lock (_gate)
        {
            if (hidden == _visibilityHidden)
            {
                return;
            }

            var wasPaused = IsPausedLocked;
            _visibilityHidden = hidden;
            UpdatePauseTransitionLocked(wasPaused);
        }
    }

    private ITimer StartWakeDetection()
    {
        var interval = TimeSpan.FromSeconds(2);
        var threshold = TimeSpan.FromSeconds(4);
        var lastTick = _time.GetUtcNow();
        return _time.CreateTimer(
            _ =>
            {
                var now = _time.GetUtcNow();
                var elapsed = now - lastTick;
                lastTick = now;
                if (elapsed <= interval + threshold || _phase != SyncPhase.Live || IsPaused)
                {
                    return;
                }

                try
                {
                    Log.WakeDetected(_logger, Options.Table);
                    _ = ForceDisconnectAndRefreshAsync().ContinueWith(
                        t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                catch (ObjectDisposedException)
                {
                    // Disposed between ticks; an exception here would crash the process from the timer thread.
                }
            },
            null,
            interval,
            interval);
    }

    private static void CancelQuietly(object? state)
    {
        try
        {
            ((CancellationTokenSource)state!).Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The request already finished.
        }
    }

    private bool IsPausedLocked => _snapshotPauseCount > 0 || _pendingReplayCount > 0 || _idleSuspended || _visibilityHidden;

    private void UpdatePauseTransitionLocked(bool wasPaused)
    {
        var nowPaused = IsPausedLocked;
        if (!wasPaused && nowPaused)
        {
            _connected = false;
            _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _requestCts?.Cancel();
            _prefetcher.Abort();
        }
        else if (wasPaused && !nowPaused)
        {
            _resumingFromPause = true;
            _resumed.TrySetResult();
        }
    }

    private void AcquireSnapshotPause()
    {
        lock (_gate)
        {
            var wasPaused = IsPausedLocked;
            _snapshotPauseCount++;
            UpdatePauseTransitionLocked(wasPaused);
        }
    }

    private void ReleaseSnapshotPause()
    {
        lock (_gate)
        {
            var wasPaused = IsPausedLocked;
            _snapshotPauseCount--;
            UpdatePauseTransitionLocked(wasPaused);
        }
    }

    private Task WaitWhilePausedAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return IsPausedLocked ? _resumed.Task.WaitAsync(ct) : Task.CompletedTask;
        }
    }

    private void Remove(Subscriber subscriber)
    {
        lock (_gate)
        {
            _subscribers = [.. _subscribers.Where(s => !ReferenceEquals(s, subscriber))];
        }

        if (!subscriber.IsInternal)
        {
            UsageChanged?.Invoke();
        }
    }

    private void Merge(Dictionary<string, RequestValue> target, IEnumerable<KeyValuePair<string, RequestValue>>? source)
    {
        if (source is null)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var (key, value) in source)
            {
                target[key] = value;
            }
        }
    }

    private static bool IsReservedParam(string name) =>
        ReservedParams.Contains(name) || name.StartsWith("subset__", StringComparison.Ordinal);

    private static string CanonicalShapeKey(Uri baseUrl, SortedDictionary<string, string> query)
    {
        var sb = new StringBuilder(baseUrl.GetLeftPart(UriPartial.Path));
        sb.Append('?');
        foreach (var (key, value) in query)
        {
            if (!ProtocolParams.Contains(key) && !key.StartsWith("subset__", StringComparison.Ordinal))
            {
                sb.Append(key).Append('=').Append(value).Append('&');
            }
        }

        return sb.ToString();
    }

    private static Uri AppendQuery(Uri url, string extra)
    {
        var builder = new UriBuilder(url);
        builder.Query = string.IsNullOrEmpty(builder.Query) || builder.Query == "?" ? extra : builder.Query.TrimStart('?') + "&" + extra;
        return builder.Uri;
    }

    private static JsonObject SubsetParamsJson(IReadOnlyList<string> values)
    {
        var obj = new JsonObject();
        for (var i = 0; i < values.Count; i++)
        {
            obj[(i + 1).ToString(CultureInfo.InvariantCulture)] = values[i];
        }

        return obj;
    }

    private JsonObject BuildSubsetBody(SubsetParams subset)
    {
        var body = new JsonObject();
        if (subset.WhereExpr is { } whereExpr)
        {
            body["where"] = whereExpr.ToSql(Options.ColumnMapper);
            body["where_expr"] = whereExpr.ToJson();
        }
        else if (subset.Where is { } where)
        {
            body["where"] = ColumnMapper.EncodeWhereClause(where, Options.ColumnMapper);
        }

        if (subset.Params is { Count: > 0 } values)
        {
            body["params"] = SubsetParamsJson(values);
        }

        if (subset.Limit is { } limit)
        {
            body["limit"] = limit;
        }

        if (subset.Offset is { } offset)
        {
            body["offset"] = offset;
        }

        if (subset.OrderByExpr is { Count: > 0 } orderByExpr)
        {
            body["order_by"] = SubsetOrderBy.ToSql(orderByExpr, Options.ColumnMapper);
            body["order_by_expr"] = SubsetOrderBy.ToJson(orderByExpr);
        }
        else if (subset.OrderBy is { } orderBy)
        {
            body["order_by"] = ColumnMapper.EncodeWhereClause(orderBy, Options.ColumnMapper);
        }

        return body;
    }

    private static SnapshotMetadata ParseSnapshotMetadata(JsonObject node) => SnapshotMetadata.Parse(node);

    private static JsonObject SnapshotEndHeaders(SnapshotMetadata metadata) => new()
    {
        ["control"] = ControlMessage.SnapshotEnd,
        ["snapshot_mark"] = metadata.SnapshotMark,
        ["database_lsn"] = metadata.DatabaseLsn,
        ["xmin"] = metadata.Xmin.ToString(CultureInfo.InvariantCulture),
        ["xmax"] = metadata.Xmax.ToString(CultureInfo.InvariantCulture),
        ["xip_list"] = new JsonArray([.. metadata.XipList.Select(x => (JsonNode?)JsonValue.Create(x.ToString(CultureInfo.InvariantCulture)))]),
    };

    private static JsonObject SubsetEndHeaders(SubsetParams subset)
    {
        var headers = new JsonObject { ["control"] = ControlMessage.SubsetEnd };
        if (subset.Where is not null)
        {
            headers["where"] = subset.Where;
        }

        if (subset.Params is { Count: > 0 } values)
        {
            headers["params"] = SubsetParamsJson(values);
        }

        if (subset.Limit is { } limit)
        {
            headers["limit"] = limit;
        }

        if (subset.Offset is { } offset)
        {
            headers["offset"] = offset;
        }

        if (subset.OrderBy is not null)
        {
            headers["orderBy"] = subset.OrderBy;
        }

        if (subset.WhereExpr is { } whereExpr)
        {
            headers["whereExpr"] = whereExpr.ToJson();
        }

        if (subset.OrderByExpr is { Count: > 0 } orderByExpr)
        {
            headers["orderByExpr"] = SubsetOrderBy.ToJson(orderByExpr);
        }

        return headers;
    }

    private static string CreateCacheBuster() =>
        $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Random.Shared.Next():x}";

    private static TaskCompletionSource CompletedSource()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private enum StreamLifecycle
    {
        NotStarted,
        Running,
        Completed,
        Faulted,
        Disposed,
    }

    private enum SyncPhase
    {
        Initial,
        CatchingUp,
        Live,
        Stale,
    }

    private enum StaleCacheMode
    {
        None,
        BustNextRequest,
        RetryingStale,
        SelfHealing,
    }

    private readonly record struct StaleCacheState(StaleCacheMode Mode, int RetryCount, string? SelfHealHandle)
    {
        public static StaleCacheState None => default;

        public static StaleCacheState Retrying(int retryCount) => new(StaleCacheMode.RetryingStale, retryCount, null);

        public static StaleCacheState SelfHealing(string expiredHandle) => new(StaleCacheMode.SelfHealing, 0, expiredHandle);

        public bool NeedsCacheBuster => Mode != StaleCacheMode.None;

        public StaleCacheState WithBuster() =>
            Mode == StaleCacheMode.None ? new(StaleCacheMode.BustNextRequest, 0, null) : this;
    }

    private sealed record BuiltRequest(Uri Url, Dictionary<string, string> Headers, string ShapeKey, string? Handle, long ResetGeneration);

    private sealed record Subscriber(ShapeMessagesHandler OnMessages, Action<Exception>? OnError, Action? OnCompleted, bool IsInternal);

    private sealed class RestartException : Exception;

    private sealed class Unsubscriber(ShapeStream stream, Subscriber subscriber) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                stream.Remove(subscriber);
            }
        }
    }
}
