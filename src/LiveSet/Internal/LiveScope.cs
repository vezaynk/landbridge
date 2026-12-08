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
/// Calls from the scope's own code (<see cref="Enter"/>: lookups, mutations, subscriptions) wait for the gate, and
/// re-enter it freely on the same thread.
/// </para>
/// <para>
/// Background work never waits (<see cref="Post"/>, <see cref="Defer"/>): sync batches from a collection, which may be
/// shared with other scopes and is delivering under its own lock, and timers. If the gate is free the work runs at
/// once on the calling thread; if another thread holds it, the work is queued and that thread runs it, in arrival
/// order, before it leaves the gate; anyone entering next runs what is still queued before its own code. A busy scope
/// therefore never holds up a shared collection's delivery to other scopes, and posted work is never overtaken.
/// </para>
/// </remarks>
internal sealed class LiveScope
{
    private readonly Lock _lock = new();
    private readonly ConcurrentQueue<Action> _queue = new();
    private int _depth;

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
            try
            {
                RunQueued();
            }
            catch
            {
                _depth--;
                _lock.Exit();
                throw;
            }
        }

        return new Entered(this);
    }

    /// <summary>
    /// Runs background work now if the gate is free or this thread holds it (after any work queued before it), and
    /// otherwise queues it for the thread holding the gate. Never waits. <paramref name="work"/> must not throw.
    /// </summary>
    public void Post(Action work)
    {
        if (_lock.IsHeldByCurrentThread)
        {
            // Re-entrant delivery (a source pushing a batch while the scope's own code runs): earlier queued work
            // first, so deliveries from one collection stay in order.
            RunQueued();
            work();
            return;
        }

        _queue.Enqueue(work);
        DrainIfFree();
    }

    /// <summary>
    /// Runs work after the current thread leaves the gate (or at once, if no thread holds it). Never inline in the
    /// caller's own gate section: for callbacks that can fire synchronously inside it, such as a zero-delay timer.
    /// </summary>
    public void Defer(Action work)
    {
        _queue.Enqueue(work);
        if (!_lock.IsHeldByCurrentThread)
        {
            DrainIfFree();
        }
    }

    /// <summary>
    /// Queues work without draining, as when it is posted just as the holder leaves (between its last drain and its exit)
    /// (tests).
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
        while (!_queue.IsEmpty && _lock.TryEnter())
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

    private void RunQueued()
    {
        while (_queue.TryDequeue(out var work))
        {
            work();
        }
    }

    /// <summary>A section inside the gate.</summary>
    public readonly struct Entered(LiveScope scope) : IDisposable
    {
        public void Dispose() => scope.Exit();
    }
}
