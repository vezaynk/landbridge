using System.Collections.Concurrent;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet;

internal sealed class FetchLiveSource<TRow, TKey> : ILiveSourceFactory<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    public const string DefaultKey = "fetch:default";

    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());
    private static readonly LiveSourceRef DefaultRef = new(DefaultKey);

    private readonly IServiceProvider _services;
    private readonly bool _createScopePerFetch;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<ClaimsPrincipal, string>? _keyForUser;
    private readonly Func<IServiceProvider, ClaimsPrincipal, CancellationToken, Task<IEnumerable<TRow>>> _fetch;
    private readonly LiveFetchOptions _options;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, PrincipalSlot> _principals = new(StringComparer.Ordinal);

    public FetchLiveSource(
        IServiceProvider services,
        bool createScopePerFetch,
        Func<TRow, TKey> keySelector,
        Func<ClaimsPrincipal, string>? keyForUser,
        Func<IServiceProvider, ClaimsPrincipal, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        TimeProvider time)
    {
        _services = services;
        _createScopePerFetch = createScopePerFetch;
        _keySelector = keySelector;
        _keyForUser = keyForUser;
        _fetch = fetch;
        _options = options;
        _time = time;
    }

    public bool IsUserDependent => _keyForUser is not null;

    public LiveSourceRef Resolve(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (_keyForUser is null)
        {
            return DefaultRef;
        }

        var key = _keyForUser(user);
        if (string.IsNullOrEmpty(key))
        {
            throw new InvalidOperationException("The Fetch source key for the current user must not be null or empty.");
        }

        var fullKey = $"fetch:{key}";
        var slot = _principals.GetOrAdd(fullKey, static (_, u) => new PrincipalSlot(u), user);
        slot.Current = user;
        return new LiveSourceRef(fullKey, slot);
    }

    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        ArgumentNullException.ThrowIfNull(source);
        Func<ClaimsPrincipal> getPrincipal;
        if (_keyForUser is null)
        {
            getPrincipal = static () => Anonymous;
        }
        else if (source.State is PrincipalSlot slot)
        {
            getPrincipal = () => slot.Current;
        }
        else
        {
            throw new InvalidOperationException(
                $"The user-dependent Fetch source '{source.Key}' requires a LiveSourceRef produced by Resolve(user).");
        }

        var sync = new FetchLiveSync<TRow, TKey>(
            _services,
            _createScopePerFetch,
            _keySelector,
            getPrincipal,
            _fetch,
            _options,
            _time,
            seed);
        return new LiveSource<TRow, TKey>(sync, fence: sync, createSeed: sync.CreateSeed);
    }

    private sealed class PrincipalSlot(ClaimsPrincipal initial)
    {
        private ClaimsPrincipal _current = initial;

        public ClaimsPrincipal Current
        {
            get => Volatile.Read(ref _current);
            set => Volatile.Write(ref _current, value);
        }
    }
}

internal sealed class FetchLiveSync<TRow, TKey> : ILiveSync<TRow, TKey>, ITxFence<LiveFetchRefresh>
    where TRow : notnull
    where TKey : notnull
{
    private readonly object _gate = new();
    private readonly object _deliveryGate = new();
    private readonly IServiceProvider _services;
    private readonly bool _createScopePerFetch;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<ClaimsPrincipal> _getPrincipal;
    private readonly Func<IServiceProvider, ClaimsPrincipal, CancellationToken, Task<IEnumerable<TRow>>> _fetch;
    private readonly LiveFetchOptions _options;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly List<IObserver<SyncBatch<TRow, TKey>>> _observers = [];
    private readonly List<(long MinStartSeq, TaskCompletionSource Tcs)> _waiters = [];

    private IReadOnlyList<TRow>? _currentRows;
    private bool _hasSyncedOnce;
    private readonly bool _seeded;
    private long _lastCompletedStartSeq;
    private long _pendingMinStartSeq;
    private TaskCompletionSource<bool>? _wakeSignal;
    private Exception? _terminatedError;
    private bool _disposed;
    private bool _loopFinished;
    private bool _ctsDisposed;
    private Task? _loopTask;

    public FetchLiveSync(
        IServiceProvider services,
        bool createScopePerFetch,
        Func<TRow, TKey> keySelector,
        Func<ClaimsPrincipal> getPrincipal,
        Func<IServiceProvider, ClaimsPrincipal, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        TimeProvider time,
        LiveSeed<TRow>? seed)
    {
        _services = services;
        _createScopePerFetch = createScopePerFetch;
        _keySelector = keySelector;
        _getPrincipal = getPrincipal;
        _fetch = fetch;
        _options = options;
        _time = time;

        if (seed is not null)
        {
            _currentRows = [.. seed.Rows.Select(r => r.Row)];
            _hasSyncedOnce = true;
            _seeded = true;
        }

        Batches = Observable.Create<SyncBatch<TRow, TKey>>(Subscribe);
    }

    public IObservable<SyncBatch<TRow, TKey>> Batches { get; }

    public LiveSeed<TRow>? CreateSeed()
    {
        lock (_gate)
        {
            if (!_hasSyncedOnce || _terminatedError is not null || _currentRows is null)
            {
                return null;
            }

            var seeded = new List<LiveSeedRow<TRow>>(_currentRows.Count);
            foreach (var row in _currentRows)
            {
                var keyText = _keySelector(row)?.ToString() ?? string.Empty;
                seeded.Add(new LiveSeedRow<TRow>(keyText, row));
            }

            return new LiveSeed<TRow>(string.Empty, "fetch", seeded);
        }
    }

    public Task WaitForTxAsync(LiveFetchRefresh token, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var minSeq = token.MinStartSequence > 0 ? token.MinStartSequence : LiveSequence.Next();
        TaskCompletionSource tcs;
        TaskCompletionSource<bool>? wake;
        lock (_gate)
        {
            if (_terminatedError is { } error)
            {
                return Task.FromException(error);
            }

            if (_disposed)
            {
                return Task.FromException(new ObjectDisposedException(nameof(FetchLiveSync<TRow, TKey>)));
            }

            if (_lastCompletedStartSeq >= minSeq)
            {
                return Task.CompletedTask;
            }

            if (_pendingMinStartSeq < minSeq)
            {
                _pendingMinStartSeq = minSeq;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((minSeq, tcs));
            wake = _wakeSignal;
        }

        wake?.TrySetResult(true);
        return AwaitWaiterAsync(tcs, timeout, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        List<TaskCompletionSource> waiters;
        TaskCompletionSource<bool>? wake;
        bool canCancel;
        bool disposeCtsNow;
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            _observers.Clear();
            waiters = _waiters.ConvertAll(w => w.Tcs);
            _waiters.Clear();
            wake = _wakeSignal;
            canCancel = !_ctsDisposed;
            disposeCtsNow = (_loopTask is null || _loopFinished) && !_ctsDisposed;
            if (disposeCtsNow)
            {
                _ctsDisposed = true;
            }
        }

        if (canCancel)
        {
            try
            {
                _disposeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException)
            {
            }
        }

        wake?.TrySetResult(false);
        var disposedError = new ObjectDisposedException(nameof(FetchLiveSync<TRow, TKey>));
        foreach (var waiter in waiters)
        {
            waiter.TrySetException(disposedError);
        }

        if (disposeCtsNow)
        {
            _disposeCts.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var startLoop = false;
        lock (_deliveryGate)
        {
            Exception? immediateError = null;
            IReadOnlyList<TRow>? initialSnapshot = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    return Disposable.Empty;
                }

                if (_terminatedError is { } err)
                {
                    immediateError = err;
                }
                else
                {
                    _observers.Add(observer);
                    if (_hasSyncedOnce && _currentRows is not null)
                    {
                        initialSnapshot = _currentRows;
                    }

                    if (_loopTask is null)
                    {
                        _loopTask = Task.CompletedTask;
                        startLoop = true;
                    }
                }
            }

            if (immediateError is not null)
            {
                observer.OnError(immediateError);
                return Disposable.Empty;
            }

            if (initialSnapshot is not null)
            {
                observer.OnNext(new SyncBatch<TRow, TKey>(initialSnapshot, [], IsReset: true, IsSynced: true));
            }
        }

        if (startLoop)
        {
            var running = RunLoopAsync(_disposeCts.Token);
            lock (_gate)
            {
                _loopTask = running;
            }
        }

        return Disposable.Create(() =>
        {
            lock (_gate)
            {
                _observers.Remove(observer);
            }
        });
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            var skipInitialFetch = _seeded && !_options.RevalidateSeed;
            if (skipInitialFetch && !await WaitForNextCycleAsync(ct).ConfigureAwait(false))
            {
                return;
            }

            while (!ct.IsCancellationRequested)
            {
                long fetchStartSeq;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    fetchStartSeq = LiveSequence.Next();
                }

                IReadOnlyList<TRow>? rows = null;
                Exception? fetchError = null;
                try
                {
                    rows = await InvokeFetchAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    fetchError = ex;
                }

                if (fetchError is null)
                {
                    DeliverSuccess(fetchStartSeq, rows ?? []);
                }
                else if (!HandleFailure(fetchStartSeq, fetchError))
                {
                    return;
                }

                if (!await WaitForNextCycleAsync(ct).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        finally
        {
            bool disposeCtsNow;
            lock (_gate)
            {
                _loopFinished = true;
                disposeCtsNow = _disposed && !_ctsDisposed;
                if (disposeCtsNow)
                {
                    _ctsDisposed = true;
                }
            }

            if (disposeCtsNow)
            {
                _disposeCts.Dispose();
            }
        }
    }

    private async Task<IReadOnlyList<TRow>> InvokeFetchAsync(CancellationToken ct)
    {
        var principal = _getPrincipal();
        if (_createScopePerFetch)
        {
            var scope = _services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var scopedResult = await _fetch(scope.ServiceProvider, principal, ct).ConfigureAwait(false);
                return Materialize(scopedResult);
            }
        }

        var directResult = await _fetch(_services, principal, ct).ConfigureAwait(false);
        return Materialize(directResult);

        static IReadOnlyList<TRow> Materialize(IEnumerable<TRow>? items) => items switch
        {
            null => [],
            TRow[] array => array,
            List<TRow> list => list,
            _ => [.. items],
        };
    }

    private void DeliverSuccess(long fetchStartSeq, IReadOnlyList<TRow> rows)
    {
        List<TaskCompletionSource> ready = [];
        lock (_deliveryGate)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            IReadOnlyList<TRow> snapshot = rows.Count == 0 ? [] : [.. rows];
            lock (_gate)
            {
                if (_disposed || _terminatedError is not null)
                {
                    return;
                }

                _currentRows = snapshot;
                _hasSyncedOnce = true;
                observers = [.. _observers];
            }

            var batch = new SyncBatch<TRow, TKey>(snapshot, [], IsReset: true, IsSynced: true);
            foreach (var observer in observers)
            {
                observer.OnNext(batch);
            }

            lock (_gate)
            {
                _lastCompletedStartSeq = fetchStartSeq;
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].MinStartSeq <= fetchStartSeq)
                    {
                        ready.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }
        }

        foreach (var waiter in ready)
        {
            waiter.TrySetResult();
        }
    }

    private bool HandleFailure(long fetchStartSeq, Exception error)
    {
        bool keepAlive;
        lock (_gate)
        {
            keepAlive = _hasSyncedOnce && _options.KeepStaleOnPollError;
        }

        if (keepAlive)
        {
            List<TaskCompletionSource> failedWaiters = [];
            lock (_gate)
            {
                if (_pendingMinStartSeq <= fetchStartSeq)
                {
                    _pendingMinStartSeq = 0;
                }

                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].MinStartSeq <= fetchStartSeq)
                    {
                        failedWaiters.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            try
            {
                _options.OnPollError?.Invoke(error);
            }
            catch (Exception)
            {
                // A diagnostic callback must not crash the polling loop.
            }

            foreach (var waiter in failedWaiters)
            {
                waiter.TrySetException(error);
            }

            return true;
        }

        List<TaskCompletionSource> allWaiters;
        lock (_deliveryGate)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            lock (_gate)
            {
                _terminatedError = error;
                observers = [.. _observers];
                _observers.Clear();
                allWaiters = _waiters.ConvertAll(w => w.Tcs);
                _waiters.Clear();
            }

            foreach (var observer in observers)
            {
                observer.OnError(error);
            }
        }

        foreach (var waiter in allWaiters)
        {
            waiter.TrySetException(error);
        }

        return false;
    }

    private async Task<bool> WaitForNextCycleAsync(CancellationToken ct)
    {
        TaskCompletionSource<bool> wake;
        lock (_gate)
        {
            if (_disposed || _terminatedError is not null || ct.IsCancellationRequested)
            {
                return false;
            }

            if (_pendingMinStartSeq > _lastCompletedStartSeq)
            {
                return true;
            }

            wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _wakeSignal = wake;
        }

        try
        {
            if (_options.PollInterval is { } interval)
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delayTask = Task.Delay(interval, _time, delayCts.Token);
                var finished = await Task.WhenAny(wake.Task, delayTask).ConfigureAwait(false);
                try
                {
                    await delayCts.CancelAsync().ConfigureAwait(false);
                }
                catch (AggregateException)
                {
                }

                if (finished == wake.Task)
                {
                    return await wake.Task.ConfigureAwait(false) && !ct.IsCancellationRequested;
                }

                return !ct.IsCancellationRequested;
            }

            return await wake.Task.WaitAsync(ct).ConfigureAwait(false) && !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_wakeSignal, wake))
                {
                    _wakeSignal = null;
                }
            }
        }
    }

    private async Task AwaitWaiterAsync(TaskCompletionSource tcs, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await tcs.Task.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _waiters.RemoveAll(w => ReferenceEquals(w.Tcs, tcs));
            }
        }
    }
}
