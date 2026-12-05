namespace LiveSet.Blazor.Internal;

/// <summary>
/// Moves state produced on any thread onto the component's renderer (spec §8.2). Producers stage a pending value under
/// <see cref="Gate"/> and call <see cref="Publish"/>; the binding swaps it into the visible state on the dispatcher and
/// asks for one render.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A change raised while the binding subscribes (a replaying source during render) is applied inline without a
/// render request: the render that created the binding already shows it.</item>
/// <item>Any other change dispatches through the component's <c>InvokeAsync</c>, which runs inline when already on the
/// dispatcher (event handlers), so an optimistic mutation shows in the handler's own render.</item>
/// <item>Background changes coalesce: one dispatch is queued at a time and later changes only replace the pending
/// state. No timers.</item>
/// <item>A disposed renderer (<see cref="ObjectDisposedException"/>) is swallowed and dispatch faults are observed.</item>
/// </list>
/// </remarks>
internal abstract class LiveBinding : IDisposable
{
    private readonly Func<Action, Task> _dispatch;
    private readonly Action _changed;
    private readonly Action _run;
    private readonly List<IDisposable> _subscriptions = [];
    private int _initializingThread = -1;
    private bool _queued;
    private volatile bool _disposed;

    protected LiveBinding(object? dependencies, Func<Action, Task> dispatch, Action changed)
    {
        Dependencies = dependencies;
        _dispatch = dispatch;
        _changed = changed;
        _run = Run;
    }

    /// <summary>Guards pending state shared with producer threads.</summary>
    protected object Gate { get; } = new();

    /// <summary>The dependencies the binding was built with.</summary>
    public object? Dependencies { get; }

    /// <summary>True once disposed.</summary>
    public bool IsDisposed => _disposed;

    /// <summary>Subscribes everything the binding needs; replayed values land without a render request.</summary>
    public void Start()
    {
        Volatile.Write(ref _initializingThread, Environment.CurrentManagedThreadId);
        try
        {
            Subscribe();
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Volatile.Write(ref _initializingThread, -1);
        }

        // Anything staged during subscription is now visible.
        ApplyPending();
    }

    /// <summary>Unsubscribes synchronously.</summary>
    public void Dispose()
    {
        IDisposable[] subscriptions;
        lock (Gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            subscriptions = [.. _subscriptions];
            _subscriptions.Clear();
        }

        foreach (var subscription in subscriptions)
        {
            subscription.Dispose();
        }

        OnDisposed();
    }

    /// <summary>Creates the subscriptions (call <see cref="Track"/> for each).</summary>
    protected abstract void Subscribe();

    /// <summary>Moves pending state into the visible state. Runs on the dispatcher. Returns whether anything visible changed.</summary>
    protected abstract bool ApplyPending();

    /// <summary>Called once after disposal.</summary>
    protected virtual void OnDisposed()
    {
    }

    /// <summary>Keeps <paramref name="subscription"/> until disposal (disposes it at once if already disposed).</summary>
    protected void Track(IDisposable subscription)
    {
        lock (Gate)
        {
            if (!_disposed)
            {
                _subscriptions.Add(subscription);
                return;
            }
        }

        subscription.Dispose();
    }

    /// <summary>Signals that pending state changed. Call after staging it, outside <see cref="Gate"/>.</summary>
    protected void Publish()
    {
        if (_disposed || Volatile.Read(ref _initializingThread) == Environment.CurrentManagedThreadId)
        {
            // While subscribing, Start applies the staged state once the subscription returns.
            return;
        }

        lock (Gate)
        {
            if (_queued || _disposed)
            {
                return;
            }

            _queued = true;
        }

        Task dispatched;
        try
        {
            dispatched = _dispatch(_run);
        }
        catch (ObjectDisposedException)
        {
            return; // the renderer (a Blazor Server circuit) is gone; leave _queued set so nothing dispatches again
        }

        if (!dispatched.IsCompletedSuccessfully)
        {
            _ = dispatched.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private void Run()
    {
        lock (Gate)
        {
            _queued = false;
            if (_disposed)
            {
                return;
            }
        }

        if (!ApplyPending())
        {
            return;
        }

        try
        {
            _changed();
        }
        catch (ObjectDisposedException)
        {
            // Renderer disposed between dispatch and render.
        }
    }
}
