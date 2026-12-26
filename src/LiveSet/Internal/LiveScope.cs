using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LiveSet;

/// <summary>
/// The serial gate of one DI scope (a Blazor Server circuit, a WebAssembly app, a test scope). Every table in the
/// scope runs its state changes under it, so the scope is single-threaded: one thread at a time, in order. There is
/// no lock per table and so no lock ordering between tables of a scope. Later scope services (the transaction runner,
/// paced mutations) share this same gate.
/// </summary>
/// <remarks>
/// <para>
/// Calls from the scope's own code (<see cref="Enter"/>: lookups, mutations, subscriptions, and the completions of
/// handlers and identity changes) wait for the gate, and re-enter it freely on the same thread. The gate is always the
/// first lock taken: a table subscribes to its caches inside it, so a cache never calls an observer that then waits for
/// the gate while the holder waits for that cache.
/// </para>
/// <para>
/// Deliveries from sources never wait (<see cref="Post"/>): a source may be shared with other scopes and is
/// delivering under its own lock. If the gate is free the delivery runs at once on the source's thread, along with
/// deliveries queued before it; if another thread holds it, the delivery is queued and runs in arrival order when that
/// thread leaves its outermost section, or on a thread-pool turn. Whoever enters next runs what is still queued before
/// its own code, so posted work is never overtaken.
/// </para>
/// <para>
/// Deferred work (<see cref="Defer"/>: timers, drains a section schedules for after itself) is kept apart from
/// deliveries. It runs when the outermost section leaves, or on a thread-pool turn, and never inside a delivery or a
/// re-entrant <see cref="Post"/>: so never on a source's stack, and never in the middle of the section that deferred it.
/// Work a delivery asks to run after the gate (<see cref="AfterExit"/>: a source factory, a detached source's
/// disposal) also runs on a thread-pool turn after <see cref="Post"/> has returned to the source.
/// </para>
/// <para>
/// Work items must not throw. If one does, the scope contains it: the item is logged and dropped, the rest of the queue still runs,
/// and nothing reaches the thread that posted it (a source delivering to other scopes).
/// </para>
/// </remarks>
internal sealed class LiveScope
{
    private readonly Lock _lock = new();
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly ConcurrentQueue<Action> _deferred = new();
    private int _depth;

    // Work for the holder to run on its own thread once it has left the gate (only the holder adds to it).
    private List<Action>? _afterExit;

    // Set while a background turn has been scheduled to pick up work a delivery left behind.
    private int _turnScheduled;

    // The mutate callbacks running on this thread, innermost first (of any scope: a callback may use another scope's).
    [ThreadStatic]
    private static Collecting? t_collecting;

    /// <summary>The scope's log.</summary>
    public ILogger Log { get; init; } = NullLogger.Instance;

    /// <summary>Whether <c>LiveSet.Blazor</c> has looked for a signed-in user this scope ignores.</summary>
    public bool SignInChecked { get; set; }

    /// <summary>
    /// Marks the current thread as running a callback that only collects changes (<paramref name="operation"/>, such as
    /// <c>Execute(...)</c>), until disposed. See <see cref="ThrowIfCollecting"/>.
    /// </summary>
    public Collecting BeginCollecting(string operation) => t_collecting = new Collecting(this, operation, CurrentDepth, t_collecting);

    /// <summary>
    /// Throws if <paramref name="call"/>, which saves on its own, is made directly in a callback that collects changes:
    /// it would not be part of the transaction, and would stay saved if the transaction failed. A call from a
    /// notification that happens to run during the callback (deeper in the gate) isn't the callback's own.
    /// </summary>
    public void ThrowIfCollecting(string call)
    {
        for (var current = t_collecting; current is not null; current = current.Outer)
        {
            if (ReferenceEquals(current.Scope, this) && current.Depth == CurrentDepth)
            {
                throw new InvalidOperationException(
                    $"{call} was called inside the callback of {current.Operation}. It would save on its own, outside that " +
                    "transaction, and stay saved if the transaction failed. Use the callback's argument to make the change " +
                    "(for example tx.Update(table, key, change)).");
            }
        }
    }

    private int CurrentDepth => IsEntered ? _depth : 0;

    /// <summary>Whether the current thread is inside the gate.</summary>
    public bool IsEntered => _lock.IsHeldByCurrentThread;

    /// <summary>
    /// Enters the gate, waiting for it if another thread holds it. Dispose to leave. Entering the outermost section
    /// first runs any work posted before it, so whatever was posted before this call happened (a batch carrying a
    /// transaction's token, say, before the fence that awaited it resolved) is applied before the caller's code.
    /// </summary>
    public Entered Enter()
    {
        _lock.Enter();
        _depth++;
        if (_depth == 1)
        {
            RunQueued();
        }

        return new Entered(this);
    }

    /// <summary>
    /// Runs a delivery now if the gate is free or this thread holds it (after any delivery queued before it), and
    /// otherwise queues it for the thread holding the gate. Never waits, and never runs deferred work (including what
    /// <paramref name="work"/> defers) before returning. <paramref name="work"/> must not throw.
    /// </summary>
    public void Post(Action work)
    {
        if (_lock.IsHeldByCurrentThread)
        {
            // Re-entrant delivery (a source pushing a batch while the scope's own code runs): earlier deliveries first,
            // so deliveries from one source stay in order. Deferred work waits for the section to end.
            RunDeliveries();
            RunContained(work);
            return;
        }

        _queue.Enqueue(work);
        Deliver();
    }

    /// <summary>
    /// Runs work after the current thread leaves the gate (or at once, if no thread holds it). Never inline in the
    /// caller's own gate section: for callbacks that can fire synchronously inside it, such as a zero-delay timer.
    /// </summary>
    public void Defer(Action work)
    {
        _deferred.Enqueue(work);
        if (!_lock.IsHeldByCurrentThread)
        {
            DrainIfFree();
        }
    }

    /// <summary>
    /// Runs work on this thread once it has left the gate (at once if it isn't inside it): for work that must not hold
    /// the gate, such as a source factory that may block, but should still happen before the caller's thread moves on.
    /// Inside a <see cref="Post"/> that found the gate free, it runs on a thread-pool turn after that delivery returns.
    /// <paramref name="work"/> must not throw.
    /// </summary>
    public void AfterExit(Action work)
    {
        if (!_lock.IsHeldByCurrentThread)
        {
            work();
            return;
        }

        (_afterExit ??= []).Add(work);
    }

    /// <summary>
    /// Queues a delivery without draining, as when it is posted just as the holder leaves (between its last drain and its
    /// exit) (tests).
    /// </summary>
    internal void EnqueueOnly(Action work) => _queue.Enqueue(work);

    private void Exit()
    {
        bool outermost;
        List<Action>? afterExit = null;
        try
        {
            if (_depth == 1)
            {
                // Leaving the outermost section: run what was queued meanwhile, still inside the gate.
                RunQueued();
            }
        }
        finally
        {
            _depth--;
            outermost = _depth == 0;
            if (outermost)
            {
                afterExit = TakeAfterExit();
            }

            _lock.Exit();
        }

        if (outermost)
        {
            RunAfterExit(afterExit);

            // Work queued since RunQueued started found the gate taken; pick it up now.
            DrainIfFree();
        }
    }

    private List<Action>? TakeAfterExit()
    {
        var work = _afterExit;
        _afterExit = null;
        return work;
    }

    private void RunAfterExit(List<Action>? work)
    {
        if (work is null)
        {
            return;
        }

        foreach (var item in work)
        {
            RunContained(item);
        }
    }

    /// <summary>
    /// A delivery from a source that found the gate free: runs the deliveries queued up to and including it, and nothing
    /// else (deferred work, another thread's later post). That, and its after-exit work, runs on a later turn, off the
    /// source's stack.
    /// </summary>
    private void Deliver()
    {
        if (!_lock.TryEnter())
        {
            // The holder runs it before it leaves (or the next thread to find the gate free does).
            return;
        }

        List<Action>? afterExit;
        _depth++;
        try
        {
            for (var n = _queue.Count; n > 0 && _queue.TryDequeue(out var work); n--)
            {
                RunContained(work);
            }
        }
        finally
        {
            _depth--;
            afterExit = TakeAfterExit();
            _lock.Exit();
        }

        if (afterExit is not null || HasWork)
        {
            ScheduleTurn(afterExit);
        }
    }

    /// <summary>Continues on the thread pool, off the delivering source's stack (and without its execution context).</summary>
    private void ScheduleTurn(List<Action>? afterExit)
    {
        if (afterExit is null && Interlocked.Exchange(ref _turnScheduled, 1) == 1)
        {
            // A turn is already on its way and will drain the queue.
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                var (scope, afterExit) = state;
                if (afterExit is null)
                {
                    Volatile.Write(ref scope._turnScheduled, 0);
                }

                scope.RunAfterExit(afterExit);
                scope.DrainIfFree();
            },
            (this, afterExit),
            preferLocal: false);
    }

    // A work item must not throw. If one does, log and drop it: never strand the rest of the queue or the after-exit list, and
    // never let it reach a source that is delivering to other scopes.
    private void RunContained(Action work)
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            LiveSetLog.WorkFailed(Log, ex);
        }
    }

    // Either the enqueuer finds the gate free after the holder left, or the holder sees the work in its last check.
    private void DrainIfFree()
    {
        if (!HasWork || !_lock.TryEnter())
        {
            return;
        }

        _depth++;
        List<Action>? afterExit;
        try
        {
            RunQueued();
        }
        finally
        {
            _depth--;
            afterExit = TakeAfterExit();
            _lock.Exit();
        }

        RunAfterExit(afterExit);

        // One pass only: under a feed that never pauses there is always more, and this thread has its own work to get
        // back to. The rest goes to the thread pool, and threads waiting for the gate get their turn in between.
        if (HasWork)
        {
            ScheduleTurn(null);
        }
    }

    private bool HasWork => !_queue.IsEmpty || !_deferred.IsEmpty;

    /// <summary>
    /// Runs the deliveries queued so far, then deferred work until there is none. Deliveries that arrive meanwhile are
    /// left for the next pass: other threads can post faster than this one runs them, and it would never finish.
    /// </summary>
    private void RunQueued()
    {
        RunDeliveries();
        while (_deferred.TryDequeue(out var work))
        {
            RunContained(work);
        }
    }

    private void RunDeliveries()
    {
        for (var n = _queue.Count; n > 0 && _queue.TryDequeue(out var work); n--)
        {
            RunContained(work);
        }
    }

    /// <summary>A section inside the gate.</summary>
    public readonly struct Entered(LiveScope scope) : IDisposable
    {
        public void Dispose() => scope.Exit();
    }

    /// <summary>One running callback; dispose on the thread that began it.</summary>
    internal sealed class Collecting(LiveScope scope, string operation, int depth, Collecting? outer) : IDisposable
    {
        public LiveScope Scope => scope;

        public string Operation => operation;

        public int Depth => depth;

        public Collecting? Outer => outer;

        public void Dispose() => t_collecting = outer;
    }
}
