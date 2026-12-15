using System.Globalization;
using LiveSet;

namespace LiveSet.Fetch;

internal sealed class FetchLiveSource<TRow, TKey> : ILiveSourceFactory<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private static readonly LiveSourceRef Ref = new(FetchLiveSetExtensions.DefaultKey);

    private readonly IServiceProvider _services;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<IServiceProvider, CancellationToken, Task<IEnumerable<TRow>>> _fetch;
    private readonly LiveFetchOptions _options;
    private readonly TimeProvider _time;

    public FetchLiveSource(
        IServiceProvider services,
        Func<TRow, TKey> keySelector,
        Func<IServiceProvider, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        TimeProvider time)
    {
        _services = services;
        _keySelector = keySelector;
        _fetch = fetch;
        _options = options;
        _time = time;
    }

    public bool IsRequestDependent => false;

    public LiveSourceRef Resolve(LiveSourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ref;
    }

    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        ArgumentNullException.ThrowIfNull(source);
        var sync = new FetchLiveSync<TRow, TKey>(_services, _keySelector, _fetch, _options, _time, seed);
        return new LiveSource<TRow, TKey>(sync, fence: sync, createSeed: sync.CreateSeed);
    }
}

internal sealed class FetchLiveSync<TRow, TKey> : ILiveSync<TRow, TKey>, ITxFence<FetchRefresh>, ITxFenceDeliveryProbe<FetchRefresh>, IObservable<SyncBatch<TRow, TKey>>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly Lock _delivery = new();
    private readonly IServiceProvider _services;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<IServiceProvider, CancellationToken, Task<IEnumerable<TRow>>> _fetch;
    private readonly LiveFetchOptions _options;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly List<IObserver<SyncBatch<TRow, TKey>>> _observers = [];
    private readonly List<(long MinStart, TaskCompletionSource Tcs)> _waiters = [];
    private readonly bool _seeded;

    private IReadOnlyList<TRow>? _currentRows;
    private string? _resumeToken;
    private bool _hasSyncedOnce;
    private long _lastCompleted;
    private long _deliveringStart;
    private long _pendingMin;
    private TaskCompletionSource<bool>? _wake;
    private Exception? _terminated;
    private bool _disposed;
    private bool _loopFinished;
    private bool _ctsDisposed;
    private Task? _loop;

    public FetchLiveSync(
        IServiceProvider services,
        Func<TRow, TKey> keySelector,
        Func<IServiceProvider, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        TimeProvider time,
        LiveSeed<TRow>? seed)
    {
        _services = services;
        _keySelector = keySelector;
        _fetch = fetch;
        _options = options;
        _time = time;
        if (seed is not null)
        {
            _currentRows = [.. seed.Rows.Select(r => r.Row)];
            _resumeToken = seed.ResumeToken;
            _hasSyncedOnce = true;
            _seeded = seed.ResumeToken is not null;
        }
    }

    public IObservable<SyncBatch<TRow, TKey>> Batches => this;

    public LiveSeed<TRow>? CreateSeed()
    {
        lock (_gate)
        {
            if (!_hasSyncedOnce || _terminated is not null || _currentRows is null)
            {
                return null;
            }

            var rows = new List<LiveSeedRow<TRow>>(_currentRows.Count);
            foreach (var row in _currentRows)
            {
                var keyText = Convert.ToString(_keySelector(row), CultureInfo.InvariantCulture) ?? string.Empty;
                rows.Add(new LiveSeedRow<TRow>(keyText, row));
            }

            return new LiveSeed<TRow>(string.Empty, _resumeToken, rows);
        }
    }

    public bool IsDeliveringOrSeen(FetchRefresh token)
    {
        lock (_gate)
        {
            return token.MinStart > 0 && (_lastCompleted >= token.MinStart || _deliveringStart >= token.MinStart);
        }
    }

    public Task WaitForTxAsync(FetchRefresh token, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var minStart = token.MinStart > 0 ? token.MinStart : FetchRefresh.Now.MinStart;
        TaskCompletionSource tcs;
        TaskCompletionSource<bool>? wake;
        lock (_gate)
        {
            if (_terminated is { } error)
            {
                return Task.FromException(error);
            }

            if (_disposed)
            {
                return Task.FromException(new ObjectDisposedException(nameof(FetchLiveSync<TRow, TKey>)));
            }

            if (_lastCompleted >= minStart)
            {
                return Task.CompletedTask;
            }

            if (_pendingMin < minStart)
            {
                _pendingMin = minStart;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((minStart, tcs));
            wake = _wake;
        }

        wake?.TrySetResult(true);
        return AwaitWaiterAsync(tcs, timeout, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        List<TaskCompletionSource> waiters;
        TaskCompletionSource<bool>? wake;
        bool cancel;
        bool disposeCts;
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
            wake = _wake;
            cancel = !_ctsDisposed;
            disposeCts = (_loop is null || _loopFinished) && !_ctsDisposed;
            if (disposeCts)
            {
                _ctsDisposed = true;
            }
        }

        if (cancel)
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
        var disposed = new ObjectDisposedException(nameof(FetchLiveSync<TRow, TKey>));
        foreach (var waiter in waiters)
        {
            waiter.TrySetException(disposed);
        }

        if (disposeCts)
        {
            _disposeCts.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    public IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var startLoop = false;
        lock (_delivery)
        {
            Exception? immediate = null;
            IReadOnlyList<TRow>? snapshot = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    return new ActionDisposable(static () => { });
                }

                if (_terminated is { } error)
                {
                    immediate = error;
                }
                else
                {
                    _observers.Add(observer);
                    if (_hasSyncedOnce && _currentRows is not null)
                    {
                        snapshot = _currentRows;
                    }

                    if (_loop is null)
                    {
                        _loop = Task.CompletedTask;
                        startLoop = true;
                    }
                }
            }

            if (immediate is not null)
            {
                observer.OnError(immediate);
                return new ActionDisposable(static () => { });
            }

            if (snapshot is not null)
            {
                observer.OnNext(new SyncBatch<TRow, TKey>(snapshot, [], IsReset: true, IsSynced: true));
            }
        }

        if (startLoop)
        {
            var initialSeedDelay = _seeded && !_options.RevalidateSeed ? ArmPollDelay() : null;
            var running = RunLoopAsync(initialSeedDelay, _disposeCts.Token);
            lock (_gate)
            {
                _loop = running;
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _observers.Remove(observer);
            }
        });
    }

    private (CancellationTokenSource Cts, Task Delay)? ArmPollDelay()
    {
        if (_options.PollInterval is not { } interval)
        {
            return null;
        }

        var delayCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        return (delayCts, Task.Delay(interval, _time, delayCts.Token));
    }

    private static async Task DisposePollDelayAsync((CancellationTokenSource Cts, Task Delay)? armed)
    {
        if (armed is not { } a)
        {
            return;
        }

        try
        {
            await a.Cts.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            a.Cts.Dispose();
        }
    }

    private async Task RunLoopAsync((CancellationTokenSource Cts, Task Delay)? initialSeedDelay, CancellationToken cancellationToken)
    {
        try
        {
            if (_seeded && !_options.RevalidateSeed && !await WaitForNextCycleAsync(initialSeedDelay, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                long start;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    start = FetchRefresh.NextStart();
                }

                IReadOnlyList<TRow>? rows = null;
                Exception? fetchError = null;
                try
                {
                    rows = await InvokeFetchAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    fetchError = ex;
                }

                // Arm the next poll timer on TimeProvider before DeliverSuccess / HandleFailure notifies observers or
                // waiters, so FakeTimeProvider.Advance called immediately after observing IsSynced always fires it.
                var nextDelay = ArmPollDelay();
                if (fetchError is null)
                {
                    DeliverSuccess(start, rows ?? []);
                }
                else if (!HandleFailure(start, fetchError))
                {
                    await DisposePollDelayAsync(nextDelay).ConfigureAwait(false);
                    return;
                }

                if (!await WaitForNextCycleAsync(nextDelay, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        finally
        {
            bool disposeCts;
            lock (_gate)
            {
                _loopFinished = true;
                disposeCts = _disposed && !_ctsDisposed;
                if (disposeCts)
                {
                    _ctsDisposed = true;
                }
            }

            if (disposeCts)
            {
                _disposeCts.Dispose();
            }
        }
    }

    private async Task<IReadOnlyList<TRow>> InvokeFetchAsync(CancellationToken cancellationToken)
    {
        var result = await _fetch(_services, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            // GetFromJsonAsync returns null for an empty body or JSON null. That is a failed pull, not an empty table.
            null => throw new InvalidOperationException(
                $"The Fetch delegate for {typeof(TRow).Name} returned null. Return an empty sequence for an empty table."),
            TRow[] array => array,
            List<TRow> list => list,
            _ => [.. result],
        };
    }

    private void DeliverSuccess(long start, IReadOnlyList<TRow> rows)
    {
        List<TaskCompletionSource> ready = [];
        lock (_delivery)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            IReadOnlyList<TRow> snapshot = rows.Count == 0 ? [] : [.. rows];
            lock (_gate)
            {
                if (_disposed || _terminated is not null)
                {
                    return;
                }

                _currentRows = snapshot;
                _resumeToken = "fetch";
                _hasSyncedOnce = true;
                _deliveringStart = start;
                observers = [.. _observers];
            }

            try
            {
                var batch = new SyncBatch<TRow, TKey>(snapshot, [], IsReset: true, IsSynced: true);
                foreach (var observer in observers)
                {
                    observer.OnNext(batch);
                }

                lock (_gate)
                {
                    _lastCompleted = start;
                    for (var i = _waiters.Count - 1; i >= 0; i--)
                    {
                        if (_waiters[i].MinStart <= start)
                        {
                            ready.Add(_waiters[i].Tcs);
                            _waiters.RemoveAt(i);
                        }
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    if (_deliveringStart == start)
                    {
                        _deliveringStart = 0;
                    }
                }
            }
        }

        foreach (var waiter in ready)
        {
            waiter.TrySetResult();
        }
    }

    private bool HandleFailure(long start, Exception error)
    {
        bool keep;
        lock (_gate)
        {
            keep = _hasSyncedOnce && _options.KeepStaleOnPollError;
        }

        if (keep)
        {
            List<TaskCompletionSource> failed = [];
            lock (_gate)
            {
                if (_pendingMin <= start)
                {
                    _pendingMin = 0;
                }

                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].MinStart <= start)
                    {
                        failed.Add(_waiters[i].Tcs);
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
                // A diagnostic callback must not stop the loop.
            }

            foreach (var waiter in failed)
            {
                waiter.TrySetException(error);
            }

            return true;
        }

        List<TaskCompletionSource> all;
        lock (_delivery)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            lock (_gate)
            {
                _terminated = error;
                observers = [.. _observers];
                _observers.Clear();
                all = _waiters.ConvertAll(w => w.Tcs);
                _waiters.Clear();
            }

            foreach (var observer in observers)
            {
                observer.OnError(error);
            }
        }

        foreach (var waiter in all)
        {
            waiter.TrySetException(error);
        }

        return false;
    }

    private async Task<bool> WaitForNextCycleAsync((CancellationTokenSource Cts, Task Delay)? armedDelay, CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> wake;
        lock (_gate)
        {
            if (_disposed || _terminated is not null || cancellationToken.IsCancellationRequested)
            {
                _ = DisposePollDelayAsync(armedDelay);
                return false;
            }

            if (_pendingMin > _lastCompleted)
            {
                _ = DisposePollDelayAsync(armedDelay);
                return true;
            }

            wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _wake = wake;
        }

        try
        {
            if (armedDelay is { } armed)
            {
                var finished = await Task.WhenAny(wake.Task, armed.Delay).ConfigureAwait(false);
                await DisposePollDelayAsync(armedDelay).ConfigureAwait(false);

                if (ReferenceEquals(finished, wake.Task))
                {
                    return await wake.Task.ConfigureAwait(false) && !cancellationToken.IsCancellationRequested;
                }

                return !cancellationToken.IsCancellationRequested;
            }

            return await wake.Task.WaitAsync(cancellationToken).ConfigureAwait(false) && !cancellationToken.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await DisposePollDelayAsync(armedDelay).ConfigureAwait(false);
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_wake, wake))
                {
                    _wake = null;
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

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
