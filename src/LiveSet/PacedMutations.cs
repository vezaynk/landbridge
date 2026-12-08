using System.Security.Claims;

namespace LiveSet;

/// <summary>Which end of the queue <see cref="LivePacingStrategy.Queue"/> takes the next item from.</summary>
public enum LiveQueueOrder
{
    /// <summary>First in, first out.</summary>
    Fifo,

    /// <summary>Last in, first out.</summary>
    Lifo,
}

/// <summary>
/// When <see cref="LivePacedMutations{TInput}"/> persists (TanStack DB's <c>debounceStrategy</c>,
/// <c>throttleStrategy</c> and <c>queueStrategy</c>). Optimistic changes always apply immediately; only persistence
/// is paced.
/// </summary>
public sealed class LivePacingStrategy
{
    private LivePacingStrategy(PacingKind kind, TimeSpan wait, bool leading, bool trailing, LiveQueueOrder order, int? maxSize)
    {
        if (wait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(wait), wait, "The wait must not be negative.");
        }

        if (maxSize is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSize), maxSize, "The queue size must be positive.");
        }

        Kind = kind;
        Wait = wait;
        Leading = leading;
        Trailing = trailing;
        Order = order;
        MaxSize = maxSize;
    }

    internal enum PacingKind
    {
        Debounce,
        Throttle,
        Queue,
    }

    internal PacingKind Kind { get; }

    /// <summary>The quiet period (debounce), the window (throttle) or the gap between items (queue).</summary>
    public TimeSpan Wait { get; }

    /// <summary>Whether the first call of a burst (debounce) or window (throttle) persists at once.</summary>
    public bool Leading { get; }

    /// <summary>Whether calls after the leading one persist at the end of the quiet period or window.</summary>
    public bool Trailing { get; }

    /// <summary>The queue order (queue only).</summary>
    public LiveQueueOrder Order { get; }

    /// <summary>The most calls waiting in the queue (queue only); further calls are dropped.</summary>
    public int? MaxSize { get; }

    /// <summary>
    /// Merges calls into one pending transaction and persists it once no call has arrived for <paramref name="wait"/>
    /// (the trailing edge). With <paramref name="leading"/>, the first call of a burst persists at once. A call that is
    /// neither leading nor trailing (<paramref name="trailing"/> <see langword="false"/> inside a burst) is dropped.
    /// </summary>
    public static LivePacingStrategy Debounce(TimeSpan wait, bool leading = false, bool trailing = true) =>
        new(PacingKind.Debounce, wait, leading, trailing, LiveQueueOrder.Fifo, null);

    /// <summary>
    /// Persists at most once per <paramref name="wait"/>: with <paramref name="leading"/> the first call of a window
    /// persists at once, and with <paramref name="trailing"/> the calls during the window merge into one transaction
    /// persisted when it ends (which starts the next window). Without <paramref name="trailing"/>, calls inside a window
    /// are dropped.
    /// </summary>
    public static LivePacingStrategy Throttle(TimeSpan wait, bool leading = true, bool trailing = true)
    {
        if (!leading && !trailing)
        {
            throw new ArgumentException("A throttle needs a leading or a trailing edge.", nameof(trailing));
        }

        return new(PacingKind.Throttle, wait, leading, trailing, LiveQueueOrder.Fifo, null);
    }

    /// <summary>
    /// Persists every call as its own transaction, one at a time, at least <paramref name="wait"/> apart. A failure
    /// fails only that call's transaction; the queue goes on. With <paramref name="maxSize"/>, calls arriving while
    /// that many are waiting are dropped.
    /// </summary>
    public static LivePacingStrategy Queue(TimeSpan? wait = null, LiveQueueOrder order = LiveQueueOrder.Fifo, int? maxSize = null) =>
        new(PacingKind.Queue, wait ?? TimeSpan.Zero, leading: false, trailing: true, order, maxSize);
}

/// <summary>A call that the pacing strategy did not admit (TanStack DB's <c>DebounceCallDroppedError</c> and friends).</summary>
public sealed class LivePacedCallDroppedException : Exception
{
    /// <summary>Creates the exception.</summary>
    public LivePacedCallDroppedException()
        : base("The paced mutation was dropped by its pacing strategy.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public LivePacedCallDroppedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public LivePacedCallDroppedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>What the persist callback of <see cref="LivePacedMutations{TInput}"/> receives: every merged call.</summary>
public sealed class LivePacedContext
{
    internal LivePacedContext(IReadOnlyList<LiveTransactionContext> transactions, CancellationToken cancellationToken)
    {
        Transactions = transactions;
        CancellationToken = cancellationToken;
    }

    /// <summary>
    /// The merged calls' transactions, in call order. They complete or fail together with this persist call. One for
    /// <see cref="LivePacingStrategy.Queue"/>.
    /// </summary>
    public IReadOnlyList<LiveTransactionContext> Transactions { get; }

    /// <summary>The scope's service provider.</summary>
    public IServiceProvider Services => Transactions[0].Services;

    /// <summary>The principal the first merged call ran as.</summary>
    public ClaimsPrincipal User => Transactions[0].User;

    /// <summary>Cancelled when any merged transaction is aborted (scope disposal, identity change).</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>Every merged call's mutations on <paramref name="table"/>, in call order.</summary>
    /// <remarks>Several calls may change the same key; persist the intent (usually the latest value per key).</remarks>
    public IReadOnlyList<TableMutation<TRow, TKey>> MutationsFor<TRow, TKey>(ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        if (Transactions.Count == 1)
        {
            return Transactions[0].MutationsFor(table);
        }

        var all = new List<TableMutation<TRow, TKey>>();
        foreach (var transaction in Transactions)
        {
            all.AddRange(transaction.MutationsFor(table));
        }

        return all;
    }

    /// <summary>Waits until <paramref name="token"/> has synced into <paramref name="table"/> for every merged call that changed it.</summary>
    public Task WaitForTxAsync<TRow, TKey, TTxToken>(ILiveTable<TRow, TKey> table, TTxToken token, CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        var waits = new List<Task>(Transactions.Count);
        foreach (var transaction in Transactions)
        {
            if (transaction.MutationsFor(table).Count > 0)
            {
                waits.Add(transaction.WaitForTxAsync(table, token, cancellationToken));
            }
        }

        return Task.WhenAll(waits);
    }
}

/// <summary>
/// Optimistic mutations whose persistence is paced (TanStack DB's <c>createPacedMutations</c>): each
/// <see cref="Mutate"/> applies its changes at once, and the <see cref="LivePacingStrategy"/> decides when
/// they are persisted. Debounce and throttle merge calls into one pending transaction persisted with one call;
/// queue persists each call on its own, in order. Persists never overlap. Created with
/// <see cref="ILiveTransactions.CreatePacedMutations"/>; dispose it to stop pacing, which persists anything pending.
/// </summary>
/// <typeparam name="TInput">The argument of each call.</typeparam>
public sealed class LivePacedMutations<TInput> : IDisposable
{
    private readonly ILiveTransactions _transactions;
    private readonly Action<TInput, ILiveTransactionBuilder> _onMutate;
    private readonly Func<LivePacedContext, Task> _persist;
    private readonly LivePacingStrategy _strategy;
    private readonly TimeProvider _time;
    private readonly LiveScope _scope;
    private readonly LinkedList<Group> _ready = new();

    private Group? _pending;
    private ITimer? _timer;
    private long _timerGeneration;
    private bool _windowOpen;
    private bool _running;
    private long? _lastStart;
    private bool _disposed;

    internal LivePacedMutations(
        ILiveTransactions transactions,
        Action<TInput, ILiveTransactionBuilder> onMutate,
        Func<LivePacedContext, Task> persist,
        LivePacingStrategy strategy,
        TimeProvider time,
        LiveScope scope)
    {
        _transactions = transactions;
        _scope = scope;
        _onMutate = onMutate;
        _persist = persist;
        _strategy = strategy;
        _time = time;
    }

    /// <summary>
    /// Applies <paramref name="input"/>'s optimistic changes at once and returns its transaction, which completes or
    /// fails when the strategy persists it (together with any calls merged into it). A call the strategy drops returns
    /// a failed transaction (<see cref="LivePacedCallDroppedException"/>) without applying anything. Validation errors
    /// (a missing key, for example) throw, as with <see cref="ILiveTransactions.Execute"/>.
    /// </summary>
    public LiveTransaction Mutate(TInput input)
    {
        Group? group;
        var flushNow = false;
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            group = Admit(out flushNow);
            group?.Reserve();
        }

        if (group is null)
        {
            var dropped = new LiveTransaction(LiveSequence.Next(), _time.GetUtcNow());
            dropped.TryFail(new LivePacedCallDroppedException());
            return dropped;
        }

        LiveTransaction transaction;
        var joined = false;
        try
        {
            transaction = _transactions.Execute(builder => _onMutate(input, builder), context =>
            {
                joined = true;
                return group.Join(context);
            });
        }
        finally
        {
            // Execute throws on validation errors and returns without persisting if staging was aborted; either way
            // the call never joined, so it mustn't hold the group back.
            if (!joined)
            {
                group.Unreserve();
            }
        }

        if (flushNow)
        {
            Flush(group);
        }

        return transaction;
    }

    /// <summary>No burst or window is open (tests).</summary>
    internal bool IsIdle
    {
        get
        {
            using (_scope.Enter())
            {
                return _timer is null;
            }
        }
    }

    /// <summary>Stops pacing: persists the pending transaction now and rejects further calls. Queued items still run.</summary>
    public void Dispose()
    {
        Group? pending;
        using (_scope.Enter())
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            pending = _pending;
            _pending = null;
        }

        if (pending is not null)
        {
            Flush(pending);
        }
    }

    // Under _gate. Returns the group the call joins (null: dropped) and whether that group persists right after.
    private Group? Admit(out bool flushNow)
    {
        flushNow = false;
        switch (_strategy.Kind)
        {
            case LivePacingStrategy.PacingKind.Queue:
                if (_strategy.MaxSize is { } max && _ready.Count >= max)
                {
                    return null;
                }

                flushNow = true;
                return new Group(_scope);

            case LivePacingStrategy.PacingKind.Debounce:
            {
                var leadingCall = _strategy.Leading && _timer is null;
                if (!leadingCall && !_strategy.Trailing)
                {
                    RestartTimer(OnDebounceElapsed);
                    return null;
                }

                RestartTimer(OnDebounceElapsed);
                if (leadingCall)
                {
                    flushNow = true;
                    return new Group(_scope);
                }

                return _pending ??= new Group(_scope);
            }

            default: // Throttle
                if (!_windowOpen)
                {
                    _windowOpen = true;
                    RestartTimer(OnThrottleElapsed);
                    if (_strategy.Leading)
                    {
                        flushNow = true;
                        return new Group(_scope);
                    }

                    return _pending ??= new Group(_scope);
                }

                return _strategy.Trailing ? _pending ??= new Group(_scope) : null;
        }
    }

    // Inside the scope's gate. The callback is deferred through the gate (never inline in CreateTimer, which a zero wait or
    // a fake clock could do while this call is still inside it), and is ignored if the timer was replaced meanwhile.
    private void RestartTimer(Action<long> elapsed)
    {
        _timer?.Dispose();
        var generation = ++_timerGeneration;
        _timer = _time.CreateTimer(
            state =>
            {
                var (callback, generation) = ((Action<long>, long))state!;
                _scope.Defer(() => callback(generation));
            },
            (elapsed, generation),
            _strategy.Wait,
            Timeout.InfiniteTimeSpan);
    }

    private void OnDebounceElapsed(long generation)
    {
        Group? pending;
        using (_scope.Enter())
        {
            if (generation != _timerGeneration)
            {
                return;
            }

            _timer?.Dispose();
            _timer = null;
            pending = _strategy.Trailing ? _pending : null;
            _pending = null;
        }

        if (pending is not null)
        {
            Flush(pending);
        }
    }

    private void OnThrottleElapsed(long generation)
    {
        Group? pending;
        using (_scope.Enter())
        {
            if (generation != _timerGeneration)
            {
                return;
            }

            pending = _pending;
            _pending = null;
            if (pending is not null && !_disposed)
            {
                // The trailing run starts the next window.
                RestartTimer(OnThrottleElapsed);
            }
            else
            {
                _timer?.Dispose();
                _timer = null;
                _windowOpen = false;
            }
        }

        if (pending is not null)
        {
            Flush(pending);
        }
    }

    // Hands a group to the serial runner: persists never overlap, and start at least Wait apart.
    private void Flush(Group group)
    {
        group.Close();
        using (_scope.Enter())
        {
            _ready.AddLast(group);
            if (_running)
            {
                return;
            }

            _running = true;
        }

        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        while (true)
        {
            Group group;
            long? lastStart;
            using (_scope.Enter())
            {
                if (_ready.Count == 0)
                {
                    _running = false;
                    return;
                }

                var node = _strategy.Order == LiveQueueOrder.Lifo ? _ready.Last! : _ready.First!;
                _ready.Remove(node);
                group = node.Value;
                lastStart = _lastStart;
            }

            if (lastStart is { } last && _strategy.Wait > TimeSpan.Zero)
            {
                var due = _strategy.Wait - _time.GetElapsedTime(last);
                if (due > TimeSpan.Zero)
                {
                    await Task.Delay(due, _time).ConfigureAwait(false);
                }
            }

            using (_scope.Enter())
            {
                _lastStart = _time.GetTimestamp();
            }

            await group.PersistAsync(_persist).ConfigureAwait(false);
        }
    }

    /// <summary>The calls persisted together. Each call's transaction awaits the group's outcome as its persist.</summary>
    private sealed class Group(LiveScope scope)
    {
        private readonly LiveScope _scope = scope;
        private readonly List<LiveTransactionContext> _joined = [];
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reserved;
        private bool _closed;

        public void Reserve()
        {
            using (_scope.Enter())
            {
                _reserved++;
            }
        }

        public void Unreserve()
        {
            using (_scope.Enter())
            {
                _reserved--;
                CheckReady();
            }
        }

        public Task Join(LiveTransactionContext context)
        {
            using (_scope.Enter())
            {
                _joined.Add(context);
                CheckReady();
            }

            return _done.Task;
        }

        public void Close()
        {
            using (_scope.Enter())
            {
                _closed = true;
                CheckReady();
            }
        }

        public async Task PersistAsync(Func<LivePacedContext, Task> persist)
        {
            // Every call admitted to the group has joined (or failed to stage) before it persists.
            await _ready.Task.ConfigureAwait(false);
            LiveTransactionContext[] members;
            using (_scope.Enter())
            {
                members = [.. _joined.Where(c => c.Transaction.State != LiveTransactionState.Failed)];
            }

            if (members.Length == 0)
            {
                _done.TrySetResult();
                return;
            }

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource([.. members.Select(m => m.CancellationToken)]);
            try
            {
                await (persist(new LivePacedContext(members, cancel.Token)) ?? Task.CompletedTask).ConfigureAwait(false);
                _done.TrySetResult();
            }
#pragma warning disable CA1031 // The failure fails (and rolls back) every merged transaction through Done.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _done.TrySetException(ex);
            }
        }

        private void CheckReady()
        {
            if (_closed && _joined.Count >= _reserved)
            {
                _ready.TrySetResult();
            }
        }
    }
}
