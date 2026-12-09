using System.Collections.Concurrent;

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
/// Deliveries from collections never wait (<see cref="Post"/>): a collection may be shared with other scopes and is
/// delivering under its own lock. If the gate is free the delivery runs at once on the source's thread, along with
/// deliveries queued before it; if another thread holds it, the delivery is queued and runs in arrival order when that
/// thread leaves its outermost section, or on a thread-pool turn. Whoever enters next runs what is still queued before
/// its own code, so posted work is never overtaken.
/// </para>
/// <para>
/// Deferred work (<see cref="Defer"/>: timers, drains a section schedules for after itself) is kept apart from
/// deliveries. It runs when the outermost section leaves, or on a thread-pool turn, and never inside a delivery or a
/// re-entrant <see cref="Post"/>: so never on a source's stack, and never in the middle of the section that deferred it.
/// </para>
/// <para>
/// Work items must not throw. If one does, the scope contains it: the item is dropped, the rest of the queue still runs,
/// and nothing reaches the thread that posted it (a source delivering to other scopes).
/// </para>
/// </remarks>
internal sealed class LiveScope
{
    private readonly Lock _lock = new();
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly ConcurrentQueue<Action> _deferred = new();
    private int _depth;

    // Set while a background turn has been scheduled to pick up work a delivery left behind.
    private int _turnScheduled;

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
            // so deliveries from one collection stay in order. Deferred work waits for the section to end.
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
    /// Queues a delivery without draining, as when it is posted just as the holder leaves (between its last drain and its
    /// exit) (tests).
    /// </summary>
    internal void EnqueueOnly(Action work) => _queue.Enqueue(work);

    private void Exit()
    {
        bool outermost;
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
            _lock.Exit();
        }

        if (outermost)
        {
            // Work queued between RunQueued and Exit found the gate taken; pick it up now.
            DrainIfFree();
        }
    }

    // Either the enqueuer finds the gate free after the holder left, or the holder sees the work in its last check.
    private void DrainIfFree()
    {
        while (HasWork && _lock.TryEnter())
        {
            _depth++;
            try
            {
                RunQueued();
            }
            finally
            {
                _depth--;
                _lock.Exit();
            }
        }
    }

    /// <summary>
    /// A delivery from a source that found the gate free: runs the deliveries queued up to and including it, and nothing
    /// else (deferred work, another thread's later post). That runs on a later turn, off the source's stack.
    /// </summary>
    private void Deliver()
    {
        if (!_lock.TryEnter())
        {
            // The holder runs it before it leaves (or the next thread to find the gate free does).
            return;
        }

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
            _lock.Exit();
        }

        if (HasWork)
        {
            ScheduleTurn();
        }
    }

    /// <summary>Continues on the thread pool, off the delivering source's stack (and without its execution context).</summary>
    private void ScheduleTurn()
    {
        if (Interlocked.Exchange(ref _turnScheduled, 1) == 1)
        {
            // A turn is already on its way and will drain the queue.
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(
            static scope =>
            {
                Volatile.Write(ref scope._turnScheduled, 0);
                scope.DrainIfFree();
            },
            this,
            preferLocal: false);
    }

    // A work item must not throw. If one does, drop it: never strand the rest of the queue, and never let it reach a
    // source that is delivering to other scopes.
    private static void RunContained(Action work)
    {
        try
        {
            work();
        }
        catch (Exception)
        {
        }
    }

    private bool HasWork => !_queue.IsEmpty || !_deferred.IsEmpty;

    /// <summary>Runs every queued delivery, then deferred work, until both are empty (deferred work may post).</summary>
    private void RunQueued()
    {
        do
        {
            RunDeliveries();
            while (_queue.IsEmpty && _deferred.TryDequeue(out var work))
            {
                RunContained(work);
            }
        }
        while (HasWork);
    }

    private void RunDeliveries()
    {
        while (_queue.TryDequeue(out var work))
        {
            RunContained(work);
        }
    }

    /// <summary>A section inside the gate.</summary>
    public readonly struct Entered(LiveScope scope) : IDisposable
    {
        public void Dispose() => scope.Exit();
    }
}
