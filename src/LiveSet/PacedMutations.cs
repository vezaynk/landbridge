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

    internal bool SameAs(LivePacingStrategy other) =>
        Kind == other.Kind && Wait == other.Wait && Leading == other.Leading && Trailing == other.Trailing
        && Order == other.Order && MaxSize == other.MaxSize;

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
    private readonly LivePacingStrategy _strategy;
    private readonly TimeProvider _time;

    // The scope's gate. Held (reentrantly: onMutate may call Mutate) from admission until the call has staged, so calls
    // stage, sequence and merge in the order they were admitted even when they overlap.
    private readonly LiveScope _scope;

    // Groups handed to the runner whose persist hasn't started. They stay joinable (and recallable) until it starts.
    private readonly LinkedList<Group> _ready = new();

    private Action<TInput, ILiveTransactionBuilder> _onMutate;
    private Func<LivePacedContext, Task> _persist;
    private Group? _pending;
    private Group? _waiting;
    private ITimer? _timer;
    private long _timerGeneration;
    private bool _windowOpen;
    private bool _running;
    private long? _lastStart;
    private bool _disposed;

    // The calls staging now, innermost last: a call made from inside onMutate is nested in the one on top.
    private readonly Stack<Frame> _frames = new();

    // Queue calls admitted and still staging: they count against maxSize before they are enqueued.
    private int _queueStaging;

    // Cancelled by Dispose, so a runner waiting out the gap rechecks it (disposal persists without waiting).
    private readonly CancellationTokenSource _disposeCts = new();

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
    /// (a missing key, for example) throw, as with <see cref="ILiveTransactions.Execute"/>, and a call that fails to
    /// stage changes no pacing state: it neither starts nor extends a burst, window or queue slot. Calls apply one at a
    /// time in the order they're made: a call from another thread waits while an earlier call's <c>onMutate</c> runs.
    /// </summary>
    /// <remarks>
    /// <c>onMutate</c> itself may call <see cref="Mutate"/>. A call's changes apply when its <c>onMutate</c> returns,
    /// so the nested call applies first. With debounce and throttle it joins the run of the call around it (persisted
    /// together, the nested call's mutations first); in a queue it is its own item, persisted before the call around it (with LIFO too). If
    /// that <c>onMutate</c> then throws, the nested calls fail and roll back with it.
    /// </remarks>
    public LiveTransaction Mutate(TInput input)
    {
        LiveTransaction transaction;
        using (_scope.Enter())
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Group group;
            Func<Group, bool>? commit;
            if (_strategy.Kind != LivePacingStrategy.PacingKind.Queue && _frames.TryPeek(out var outer))
            {
                // Made from inside an onMutate: part of that call's run, which it admits (or withdraws) as a whole.
                group = outer.Group;
                commit = null;
            }
            else if (Admit() is { } admission)
            {
                (group, commit) = admission;
            }
            else
            {
                var dropped = new LiveTransaction(LiveSequence.Next(), _time.GetUtcNow());
                dropped.TryFail(new LivePacedCallDroppedException());
                return dropped;
            }

            var queued = _strategy.Kind == LivePacingStrategy.PacingKind.Queue;
            if (queued)
            {
                _queueStaging++;
            }

            var frame = new Frame(group);
            _frames.Push(frame);
            group.Reserve();
            LiveTransactionContext? joined = null;
            Exception? failure = null;
            try
            {
                transaction = _transactions.Execute(builder => _onMutate(input, builder), context =>
                {
                    joined = context;
                    return group.Join(context);
                });
            }
            catch (Exception ex)
            {
                failure = ex;
                throw;
            }
            finally
            {
                _frames.Pop();
                if (queued)
                {
                    _queueStaging--;
                }

                if (joined is null)
                {
                    // Execute threw (a validation error, a throwing onMutate) or aborted staging: the call applied
                    // nothing, so it changes no pacing state, and the calls nested in it fail with it.
                    group.Unreserve();
                    Withdraw(frame.Nested, failure ?? new InvalidOperationException("The paced call these changes were made from did not stage."));
                }
                else
                {
                    // Staged: only now does the call open, extend or queue its run. If its onMutate disposed the
                    // pacer, Dispose already flushed what was pending: hand this run to the runner too (it persists at
                    // once, Gap() is zero) rather than arming a timer or taking a queued run back.
                    if (_disposed)
                    {
                        if (commit is not null && !group.Handed && Enqueue(group, trailing: false))
                        {
                            StartRunnerAfterThisSection();
                        }
                    }
                    else if (commit?.Invoke(group) == true)
                    {
                        StartRunnerAfterThisSection();
                    }

                    if (queued)
                    {
                        KeepNestedItemsFirst(group, frame.Nested);
                    }

                    if (_frames.TryPeek(out var parent))
                    {
                        parent.Nested.AddRange(frame.Nested);
                        parent.Nested.Add((group, joined));
                    }
                }
            }
        }

        return transaction;
    }

    // Inside the gate. Fails calls nested in an onMutate that threw, and takes back a run that has nothing left.
    private void Withdraw(List<(Group Group, LiveTransactionContext Context)> nested, Exception error)
    {
        foreach (var (group, context) in nested)
        {
            group.Withdraw(context, error);
            if (!group.IsEmpty)
            {
                continue;
            }

            _ready.Remove(group);
            if (ReferenceEquals(_waiting, group))
            {
                _waiting = null;
            }

            if (ReferenceEquals(_pending, group))
            {
                _pending = null;
            }
        }
    }

    // Inside the gate. A queue item's nested calls applied before it, so they persist before it in either order. FIFO
    // already has them ahead; LIFO takes the last item, so the call goes just before its earliest nested item that is
    // still waiting. Unrelated newer items are still taken first.
    private void KeepNestedItemsFirst(Group group, List<(Group Group, LiveTransactionContext Context)> nested)
    {
        if (_strategy.Order != LiveQueueOrder.Lifo || nested.Count == 0 || _ready.Last is not { } last || !ReferenceEquals(last.Value, group))
        {
            return;
        }

        for (var node = _ready.First; node is not null && !ReferenceEquals(node, last); node = node.Next)
        {
            foreach (var (inner, _) in nested)
            {
                if (ReferenceEquals(node.Value, inner))
                {
                    _ready.Remove(last);
                    _ready.AddBefore(node, last);
                    return;
                }
            }
        }
    }

    // Mutate runs inside the gate (and possibly inside an outer call's onMutate): start the runner after the outermost
    // section, so a persist never starts in the middle of a caller's onMutate.
    private void StartRunnerAfterThisSection() => _scope.Defer(() => _ = RunAsync());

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

    /// <summary>
    /// Stops pacing: persists the pending transaction now and rejects further calls. Queued items still run, without
    /// waiting out the strategy's gap.
    /// </summary>
    public void Dispose()
    {
        bool start;
        using (_scope.Enter())
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            var pending = _pending;
            _pending = null;
            start = pending is not null && !pending.IsEmpty && Enqueue(pending, trailing: true);
        }

        // Outside the gate: a runner waiting out the gap wakes and persists what is queued at once.
        _disposeCts.Cancel();
        if (start)
        {
            _ = RunAsync();
        }
    }

    /// <summary>Runs handed to the runner whose persist hasn't started (tests).</summary>
    internal int QueuedCount
    {
        get
        {
            using (_scope.Enter())
            {
                return _ready.Count;
            }
        }
    }

    /// <summary>Uses the latest callbacks for later calls and persists (the hook passes each render's lambdas).</summary>
    internal void UpdateCallbacks(Action<TInput, ILiveTransactionBuilder> onMutate, Func<LivePacedContext, Task> persist)
    {
        using (_scope.Enter())
        {
            _onMutate = onMutate;
            _persist = persist;
        }
    }

    internal bool Uses(LivePacingStrategy strategy) => _strategy.SameAs(strategy);

    // Inside the scope's gate. Returns the group the call joins (null: dropped) and what admitting it does once it has
    // staged (open or extend the burst or window, queue the run), returning whether the runner must start. Nothing
    // changes before then, so a call that fails to stage leaves the pacing state as it was.
    private (Group Group, Func<Group, bool>? Commit)? Admit()
    {
        switch (_strategy.Kind)
        {
            case LivePacingStrategy.PacingKind.Queue:
                // Every admitted call whose persist hasn't started is waiting, including one in the gap or still staging.
                if (_strategy.MaxSize is { } max && _ready.Count + _queueStaging >= max)
                {
                    return null;
                }

                return (new Group(_scope), group => Enqueue(group, trailing: false));

            case LivePacingStrategy.PacingKind.Debounce:
            {
                var leadingCall = _strategy.Leading && _timer is null && _waiting is null;
                if (!leadingCall && !_strategy.Trailing)
                {
                    // Dropped, but a call all the same: the burst goes on.
                    RestartTimer(OnDebounceElapsed);
                    return null;
                }

                if (leadingCall)
                {
                    return (new Group(_scope), group =>
                    {
                        RestartTimer(OnDebounceElapsed);
                        return Enqueue(group, trailing: false);
                    });
                }

                if (_pending is { } pending)
                {
                    return (pending, _ =>
                    {
                        RestartTimer(OnDebounceElapsed);
                        return false;
                    });
                }

                if (_waiting is { } waiting)
                {
                    // The trailing run hasn't started (an earlier persist is still running): the burst goes on, so
                    // take the run back and persist it once this call has been quiet for the wait too.
                    return (waiting, group =>
                    {
                        _ready.Remove(group);
                        group.Handed = false;
                        _waiting = null;
                        _pending = group;
                        RestartTimer(OnDebounceElapsed);
                        return false;
                    });
                }

                return (new Group(_scope), group =>
                {
                    _pending = group;
                    RestartTimer(OnDebounceElapsed);
                    return false;
                });
            }

            default: // Throttle
                if (!_windowOpen && _pending is null && _waiting is { } queued)
                {
                    // The window closed, but the trailing run it queued hasn't started: calls keep joining it until it does.
                    return (queued, null);
                }

                if (!_windowOpen)
                {
                    if (_strategy.Leading)
                    {
                        return (new Group(_scope), group =>
                        {
                            OpenWindow();
                            return Enqueue(group, trailing: false);
                        });
                    }

                    return (_pending ?? new Group(_scope), group =>
                    {
                        OpenWindow();
                        _pending = group;
                        return false;
                    });
                }

                if (!_strategy.Trailing)
                {
                    return null;
                }

                // Calls keep joining the queued trailing run until its persist starts.
                if ((_pending ?? _waiting) is { } open)
                {
                    return (open, null);
                }

                return (new Group(_scope), group =>
                {
                    _pending = group;
                    return false;
                });
        }
    }

    private void OpenWindow()
    {
        _windowOpen = true;
        RestartTimer(OnThrottleElapsed);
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
        bool start;
        using (_scope.Enter())
        {
            if (generation != _timerGeneration)
            {
                return;
            }

            _timer?.Dispose();
            _timer = null;
            var pending = _strategy.Trailing ? _pending : null;
            _pending = null;
            start = pending is not null && !pending.IsEmpty && Enqueue(pending, trailing: true);
        }

        if (start)
        {
            _ = RunAsync();
        }
    }

    private void OnThrottleElapsed(long generation)
    {
        bool start;
        using (_scope.Enter())
        {
            if (generation != _timerGeneration)
            {
                return;
            }

            // A group whose only calls failed to stage is not a trailing run: it doesn't open another window.
            var pending = _pending is { IsEmpty: false } p ? p : null;
            _pending = null;
            start = false;
            if (pending is not null && !_disposed)
            {
                // The trailing run starts the next window.
                RestartTimer(OnThrottleElapsed);
                start = Enqueue(pending, trailing: true);
            }
            else
            {
                _timer?.Dispose();
                _timer = null;
                _windowOpen = false;
            }
        }

        if (start)
        {
            _ = RunAsync();
        }
    }

    // Inside the scope's gate. Hands a group to the serial runner; returns whether the caller must start the runner.
    private bool Enqueue(Group group, bool trailing)
    {
        group.Handed = true;
        _ready.AddLast(group);
        if (trailing)
        {
            _waiting = group;
        }

        if (_running)
        {
            return false;
        }

        _running = true;
        return true;
    }

    // Inside the scope's gate. How long the next persist has to wait: throttle and queue start at least Wait apart (start to
    // start); debounce starts as soon as the previous persist settled (TanStack's debounce pacer waits 0). Disposal
    // persists what's left without waiting.
    private TimeSpan Gap()
    {
        if (_disposed || _strategy.Kind == LivePacingStrategy.PacingKind.Debounce || _lastStart is not { } last || _strategy.Wait <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return _strategy.Wait - _time.GetElapsedTime(last);
    }

    private async Task RunAsync()
    {
        while (true)
        {
            Group group;
            Func<LivePacedContext, Task> persist;
            TimeSpan due;
            using (_scope.Enter())
            {
                if (_ready.Count == 0)
                {
                    _running = false;
                    return;
                }

                due = Gap();
                if (due > TimeSpan.Zero)
                {
                    group = null!;
                    persist = null!;
                }
                else
                {
                    // The persist starts now: from here on, no call joins or recalls the group.
                    var node = _strategy.Order == LiveQueueOrder.Lifo ? _ready.Last! : _ready.First!;
                    _ready.Remove(node);
                    group = node.Value;
                    if (ReferenceEquals(_waiting, group))
                    {
                        _waiting = null;
                    }

                    if (group.IsEmpty)
                    {
                        // Every call in it failed to stage: nothing to persist, and no gap to start.
                        continue;
                    }

                    _lastStart = _time.GetTimestamp();
                    persist = _persist;
                    group.Close();
                }
            }

            if (due > TimeSpan.Zero)
            {
                // The waiting groups stay in _ready meanwhile: still joinable, and counted by the queue's maxSize.
                try
                {
                    await Task.Delay(due, _time, _disposeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Disposed: Gap() is zero now.
                }

                continue;
            }

            await group.PersistAsync(persist).ConfigureAwait(false);
        }
    }

    /// <summary>A call staging now, and the calls nested in it that have staged (they fail with it if it throws).</summary>
    private sealed class Frame(Group group)
    {
        public Group Group { get; } = group;

        public List<(Group Group, LiveTransactionContext Context)> Nested { get; } = [];
    }

    /// <summary>The calls persisted together. Each call's transaction awaits the group's outcome as its persist.</summary>
    private sealed class Group(LiveScope scope)
    {
        private readonly LiveScope _scope = scope;
        private readonly List<(LiveTransactionContext Context, TaskCompletionSource Done)> _joined = [];
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reserved;
        private bool _closed;

        /// <summary>Given to the runner (in <c>_ready</c> or already taken from it). Read and written inside the gate.</summary>
        public bool Handed { get; set; }

        /// <summary>No call has joined or is still staging (every admitted call failed to stage).</summary>
        public bool IsEmpty
        {
            get
            {
                using (_scope.Enter())
                {
                    return _reserved == 0 && _joined.Count == 0;
                }
            }
        }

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
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (_scope.Enter())
            {
                _reserved--;
                _joined.Add((context, done));
                CheckReady();
            }

            return done.Task;
        }

        /// <summary>Takes a joined call out of the run and fails it (it rolls back); the run persists without it.</summary>
        public void Withdraw(LiveTransactionContext context, Exception error)
        {
            using (_scope.Enter())
            {
                var index = _joined.FindIndex(m => ReferenceEquals(m.Context, context));
                if (index < 0)
                {
                    return;
                }

                var done = _joined[index].Done;
                _joined.RemoveAt(index);
                done.TrySetException(error);
            }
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
            (LiveTransactionContext Context, TaskCompletionSource Done)[] joined;
            using (_scope.Enter())
            {
                joined = [.. _joined];
            }

            LiveTransactionContext[] members = [.. joined.Select(m => m.Context).Where(c => c.Transaction.State != LiveTransactionState.Failed)];
            if (members.Length == 0)
            {
                Complete(joined, null);
                return;
            }

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource([.. members.Select(m => m.CancellationToken)]);
            try
            {
                await (persist(new LivePacedContext(members, cancel.Token)) ?? Task.CompletedTask).ConfigureAwait(false);
                Complete(joined, null);
            }
#pragma warning disable CA1031 // The failure fails (and rolls back) every merged transaction through its Done.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Complete(joined, ex);
            }
        }

        private static void Complete((LiveTransactionContext Context, TaskCompletionSource Done)[] joined, Exception? error)
        {
            foreach (var (_, done) in joined)
            {
                if (error is null)
                {
                    done.TrySetResult();
                }
                else
                {
                    done.TrySetException(error);
                }
            }
        }

        private void CheckReady()
        {
            if (_closed && _reserved == 0)
            {
                _ready.TrySetResult();
            }
        }
    }
}
