using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using LiveSet;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Fetch;

internal sealed class FetchLiveSource<TRow, TKey> : ILiveSourceFactory<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>Key prefix for one partition's pull. The rest is <see cref="LiveContext.PartitionKey"/>.</summary>
    internal const string PartitionKeyPrefix = "fetch:";

    /// <summary>Key prefix for a scope that has no partition key: it gets a pull of its own.</summary>
    internal const string PrivateKeyPrefix = "fetch:private:";

    /// <summary>What a <see cref="FetchLiveSetExtensions.Public{TRow, TKey}"/> pull sees: no user, no context values.</summary>
    private static readonly LiveContext PublicContext = new(new ClaimsPrincipal(new ClaimsIdentity()));

    private static readonly ConditionalWeakTable<LiveContext, string> PrivateKeys = new();

    private readonly IServiceProvider _services;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> _fetch;
    private readonly LiveFetchOptions _options;
    private readonly TimeProvider _time;
    private readonly FetchShareMode _mode;
    private readonly FetchPartitions _partitions;

    public FetchLiveSource(
        IServiceProvider services,
        Func<TRow, TKey> keySelector,
        Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        TimeProvider time,
        FetchShareMode mode,
        FetchPartitions partitions)
    {
        _partitions = partitions;
        _services = services;
        _keySelector = keySelector;
        _fetch = fetch;
        _options = options;
        _time = time;
        _mode = mode;
    }

    public bool IsRequestDependent => !_mode.IsPublic;

    public LiveSourceRef Resolve(LiveSourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_mode.IsPublic)
        {
            return new LiveSourceRef(FetchLiveSetExtensions.DefaultKey, PublicContext);
        }

        // Scopes share a pull only when they are the same partition: the same user in the same context. A scope
        // whose partition can't be told (an authenticated user with no stable id) shares with nobody.
        var context = request.Context;
        var key = context.PartitionKey is { } partition
            ? PartitionKeyPrefix + partition
            : PrivateKeys.GetValue(context, _ => PrivateKeyPrefix + Guid.NewGuid().ToString("N"));

        return new LiveSourceRef(key, context);
    }

    // The shared pull polls as the latest principal accepted into its partition: a token refresh or a role change keeps
    // the key (and so the pull), but its next poll must carry the new credentials. Only an accepted resolve counts: one a
    // newer context overtook must not put an older principal (or another user's) back on the pull.
    public void OnAccepted(LiveSourceRef source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_mode.IsPublic && source.State is LiveContext context)
        {
            _partitions.Offer(source.Key, context);
        }
    }

    public void OnLeasing(LiveSourceRef source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_mode.IsPublic && source.State is LiveContext context)
        {
            _partitions.Touch(source.Key, context);
        }
    }

    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        ArgumentNullException.ThrowIfNull(source);
        // The pull outlives the circuit that started it: a sibling scope, disposed with the shared sync.
        AsyncServiceScope? owned = _services.GetService<IServiceScopeFactory>() is { } scopeFactory
            ? scopeFactory.CreateAsyncScope()
            : null;
        try
        {
            var provider = owned?.ServiceProvider ?? _services;
            Func<FetchRequest> request;
            Action? release = null;
            if (_mode.IsPublic)
            {
                var fixedRequest = new FetchRequest(provider, PublicContext);
                request = () => fixedRequest;
            }
            else
            {
                var registration = _partitions.Open(source.Key, source.State as LiveContext ?? PublicContext);
                request = () => new FetchRequest(provider, registration.Context);
                release = () => _partitions.Close(source.Key, registration);
            }

            var sync = new FetchLiveSync<TRow, TKey>(request, owned, release, _keySelector, _fetch, _options, _time, seed);
            owned = null;
            return new LiveSource<TRow, TKey>(sync, fence: sync, createSeed: sync.CreateSeed);
        }
        finally
        {
            if (owned is { } leftover)
            {
                var dispose = leftover.DisposeAsync();
                if (!dispose.IsCompletedSuccessfully)
                {
                    _ = ObserveDisposeAsync(dispose);
                }
            }
        }
    }

    private static async Task ObserveDisposeAsync(ValueTask dispose)
    {
        try
        {
            await dispose.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>
/// The latest context resolved into each partition key of one Fetch table, across scopes. A shared pull reads it for
/// every poll, so it runs as the partition's current principal rather than the one that happened to start it.
/// </summary>
/// <remarks>
/// Each pull holds its own registration on its key's entry, so a create that loses the share (disposed at once) or a
/// previous pull still closing never unregisters the live one. Every resolve is stamped in order, and an entry keeps the
/// newest: a resolve that arrives before the pull opens (a token refresh while the create runs) still reaches it, and
/// opening never replaces a newer context with the one that started the create. An entry with no pull is dropped,
/// unless it holds a resolve no pull has seen yet (a create about to open one); such an entry is forgotten after
/// <see cref="Grace"/>.
/// </remarks>
internal sealed class FetchPartitions(TimeProvider time)
{
    /// <summary>How long a resolve that no pull has picked up is kept for a create about to open one.</summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    // This instance's stamp per context, on this instance's clock (each table's partitions keep their own: a context is
    // shared by every Fetch table in its scope, and another table's clock means nothing here).
    private readonly ConditionalWeakTable<LiveContext, StrongBox<long>> _stamps = new();

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _clock;

    /// <summary>Keys tracked (tests).</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Records a resolve of <paramref name="key"/> as <paramref name="context"/>: the newest resolve wins.</summary>
    public void Offer(string key, LiveContext context)
    {
        lock (_gate)
        {
            var stamp = ++_clock;
            _stamps.AddOrUpdate(context, new StrongBox<long>(stamp));
            Sweep();
            if (!_entries.TryGetValue(key, out var entry))
            {
                _entries[key] = entry = new Entry(context, stamp);
            }
            else
            {
                entry.Take(context, stamp);
            }

            if (entry.Pulls == 0)
            {
                entry.IdleSince = time.GetTimestamp();
            }
        }
    }

    /// <summary>Updates an open partition entry when a previously accepted scope leases its shared pull.</summary>
    public void Touch(string key, LiveContext context)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry) && _stamps.TryGetValue(context, out var box))
            {
                entry.Take(context, box.Value);
                entry.Seen = Math.Max(entry.Seen, entry.Stamp);
            }
        }
    }

    /// <summary>Registers a new pull of <paramref name="key"/>, started for <paramref name="context"/>.</summary>
    public Registration Open(string key, LiveContext context)
    {
        lock (_gate)
        {
            var stamp = _stamps.TryGetValue(context, out var box) ? box.Value : 0;
            if (!_entries.TryGetValue(key, out var entry))
            {
                _entries[key] = entry = new Entry(context, stamp);
            }
            else
            {
                entry.Take(context, stamp);
            }

            entry.Pulls++;
            entry.Seen = Math.Max(entry.Seen, entry.Stamp);
            return new Registration(entry);
        }
    }

    /// <summary>The pull ended. Its registration only: other pulls of the key keep theirs.</summary>
    public void Close(string key, Registration registration)
    {
        lock (_gate)
        {
            if (registration.Closed)
            {
                return;
            }

            registration.Closed = true;
            var entry = registration.Entry;
            if (--entry.Pulls > 0 || !_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
            {
                return;
            }

            entry.IdleSince = time.GetTimestamp();
            if (entry.Stamp <= entry.Seen)
            {
                _entries.Remove(key);
            }
        }
    }

    // Under the gate. Forgets entries with no pull whose last resolve is older than the grace period.
    private void Sweep()
    {
        List<string>? stale = null;
        foreach (var (key, entry) in _entries)
        {
            if (entry.Pulls == 0 && time.GetElapsedTime(entry.IdleSince) > Grace)
            {
                (stale ??= []).Add(key);
            }
        }

        if (stale is not null)
        {
            foreach (var key in stale)
            {
                _entries.Remove(key);
            }
        }
    }

    /// <summary>One pull's hold on its partition. <see cref="Context"/> is what its next poll runs as.</summary>
    public sealed class Registration
    {
        internal Registration(Entry entry) => Entry = entry;

        internal Entry Entry { get; }

        internal bool Closed { get; set; }

        public LiveContext Context => Entry.Context;
    }

    internal sealed class Entry(LiveContext context, long stamp)
    {
        private LiveContext _context = context;

        public LiveContext Context => Volatile.Read(ref _context);

        public long Stamp { get; private set; } = stamp;

        /// <summary>The newest resolve a pull of this key has opened with. A newer one may be waiting for a pull.</summary>
        public long Seen { get; set; }

        public int Pulls { get; set; }

        public long IdleSince { get; set; }

        public void Take(LiveContext context, long stamp)
        {
            if (stamp >= Stamp)
            {
                Stamp = stamp;
                Volatile.Write(ref _context, context);
            }
        }
    }
}

/// <summary>Set by <see cref="FetchLiveSetExtensions.Public{TRow, TKey}"/> before any scope resolves the table.</summary>
internal sealed class FetchShareMode
{
    public bool IsPublic { get; set; }
}

internal sealed class FetchLiveSync<TRow, TKey> : ILiveSync<TRow, TKey>, ITxFence<FetchRefresh>, ITxFenceDeliveryProbe<FetchRefresh>, IObservable<SyncBatch<TRow, TKey>>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly Lock _delivery = new();
    private readonly AsyncServiceScope? _scope;
    private readonly Action? _release;
    private readonly Func<FetchRequest> _request;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> _fetch;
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

    // A pull is running whose result every current subscriber will get (success or failure). Guarded by _gate.
    private bool _fetching;
    private bool _ctsDisposed;
    private Task? _loop;

    public FetchLiveSync(
        Func<FetchRequest> request,
        AsyncServiceScope? scope,
        Action? release,
        Func<TRow, TKey> keySelector,
        Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        TimeProvider time,
        LiveSeed<TRow>? seed)
    {
        _request = request;
        _scope = scope;
        _release = release;
        _keySelector = keySelector;
        _fetch = fetch;
        _options = options;
        _time = time;
        // The seed's rows are the seeding scope's own prerender state, often supplied by the browser: the seeding table
        // starts from them (its lease reports them synced), and this sync, which other scopes may share, publishes only rows
        // it fetched. A seed whose ResumeToken was stripped (e.g. VisibleWhen) must still fetch; otherwise it times the
        // first pull (RevalidateSeed), until a scope without one subscribes.
        // Whether a failed pull keeps a lease is decided per lease, by whether it holds a seed (HandleFailure), so a
        // scope that leased this sync later with its own seed counts too.
        _seeded = seed is { ResumeToken: not null };
    }

    public IObservable<SyncBatch<TRow, TKey>> Batches => this;

    public bool IsTerminated
    {
        get
        {
            lock (_gate)
            {
                return _terminated is not null || _disposed;
            }
        }
    }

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

    public async ValueTask DisposeAsync()
    {
        List<TaskCompletionSource> waiters;
        TaskCompletionSource<bool>? wake;
        bool cancel;
        bool disposeCts;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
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

        try
        {
            if (_scope is { } scope)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _release?.Invoke();
        }
    }

    public IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var startLoop = false;
        TaskCompletionSource<bool>? wakeForJoiner = null;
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
                    else if (!_fetching && observer is not ILeaseSubscriber { HoldsSeed: true })
                    {
                        // Nothing to replay and no pull running that will answer it: a subscriber without its own seed must
                        // not wait out a seed's RevalidateSeed delay, or an unset poll interval, for a first pull. A start
                        // after any earlier pull, so that pull's outcome doesn't clear the request.
                        _pendingMin = Math.Max(_pendingMin, FetchRefresh.NextStart());
                        wakeForJoiner = _wake;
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

        wakeForJoiner?.TrySetResult(true);
        if (startLoop)
        {
            // The pull serves every scope on its key: it must not carry the first subscriber's execution context
            // (AsyncLocal values such as IHttpContextAccessor's) into every later poll.
            var initialSeedDelay = _seeded && !_options.RevalidateSeed ? ArmPollDelay() : null;
            var token = _disposeCts.Token;
            Task running;
            if (ExecutionContext.IsFlowSuppressed())
            {
                running = Task.Run(() => RunLoopAsync(initialSeedDelay, token));
            }
            else
            {
                using (ExecutionContext.SuppressFlow())
                {
                    running = Task.Run(() => RunLoopAsync(initialSeedDelay, token));
                }
            }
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
                    _fetching = true;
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
        var result = await _fetch(_request(), cancellationToken).ConfigureAwait(false);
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
                _fetching = false;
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
        var keep = false;
        lock (_delivery)
        {
            List<IObserver<SyncBatch<TRow, TKey>>>? unserved = null;
            lock (_gate)
            {
                _fetching = false;
                if (_options.KeepStaleOnPollError)
                {
                    if (_hasSyncedOnce)
                    {
                        // Every subscriber has the last snapshot (replayed on subscribe): keep it.
                        keep = true;
                    }
                    else if (_observers.Exists(static o => o is ILeaseSubscriber { HoldsSeed: true }))
                    {
                        // No snapshot yet, but a lease holds its own seed: the pull keeps running for it, and only the
                        // subscribers with nothing to keep fail (their leases, not the shared upstream).
                        keep = true;
                        unserved = _observers.FindAll(static o => o is not ILeaseSubscriber { HoldsSeed: true });
                        _observers.RemoveAll(static o => o is not ILeaseSubscriber { HoldsSeed: true });
                    }
                }
            }

            foreach (var observer in unserved ?? [])
            {
                if (observer is ILeaseSubscriber lease)
                {
                    lease.FailLease(error);
                }
                else
                {
                    observer.OnError(error);
                }
            }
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
