namespace ElectricSql.Blazor;

/// <summary>
/// The latest value of an <see cref="IObservable{T}"/>, kept up to date on the component's renderer.
/// Created by <see cref="ElectricComponentBase.UseObservable{T}(IObservable{T}, object?, string?, string, int)"/>.
/// </summary>
public class LiveValue<T> : IDisposable
{
    private readonly Func<Action, Task> _dispatch;
    private readonly Action _changed;
    private readonly TaskCompletionSource _firstSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IDisposable? _subscription;
    private volatile bool _disposed;
    private volatile int _initializingThread = -1;

    private protected LiveValue(IObservable<T> source, Func<Action, Task> dispatch, Action changed)
    {
        Source = source;
        _dispatch = dispatch;
        _changed = changed;

        // Sources that replay synchronously (a warm cached shape) fill in the value right here, so the render that
        // created this binding already shows data, without a second dispatch and render.
        _initializingThread = Environment.CurrentManagedThreadId;
        try
        {
            _subscription = source.Subscribe(new Observer(this));
        }
        finally
        {
            _initializingThread = -1;
        }
    }

    /// <summary>True once a value has arrived.</summary>
    public bool HasValue { get; private set; }

    /// <summary>The latest value, or <see langword="default"/> before the first one.</summary>
    public T? Value { get; private set; }

    /// <summary>The error that ended the source, if any.</summary>
    public Exception? Error { get; private set; }

    /// <summary>True when the source completed.</summary>
    public bool IsCompleted { get; private set; }

    /// <summary>True until the first value or error.</summary>
    public bool IsLoading => !HasValue && Error is null && !IsCompleted;

    internal IObservable<T> Source { get; }

    /// <summary>Unsubscribes from the source.</summary>
    public void Dispose()
    {
        _disposed = true;
        _firstSignal.TrySetResult();
        Interlocked.Exchange(ref _subscription, null)?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Waits until the first value, error, completion, or cancellation arrives without throwing stream errors.</summary>
    internal async Task WaitForFirstSignalAsync(CancellationToken cancellationToken)
    {
        if (!IsLoading || _disposed || _firstSignal.Task.IsCompleted)
        {
            return;
        }

        try
        {
            await _firstSignal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer parameter set or component disposal.
        }
    }

    internal void SetValueSynchronously(T value)
    {
        if (_disposed)
        {
            return;
        }

        Value = value;
        HasValue = true;
        Error = null;
        _firstSignal.TrySetResult();
    }

    internal void SetErrorSynchronously(Exception error)
    {
        if (_disposed)
        {
            return;
        }

        Error = error;
        _firstSignal.TrySetResult();
    }

    private void Update(Action apply)
    {
        if (_disposed)
        {
            return;
        }

        if (_initializingThread == Environment.CurrentManagedThreadId)
        {
            apply();
            _firstSignal.TrySetResult();
            return;
        }

        // State is mutated on the renderer's synchronization context, never on the producer's thread.
        Task dispatched;
        try
        {
            dispatched = _dispatch(() =>
            {
                if (_disposed)
                {
                    _firstSignal.TrySetResult();
                    return;
                }

                apply();
                _firstSignal.TrySetResult();
                _changed();
            });
        }
        catch (ObjectDisposedException)
        {
            _firstSignal.TrySetResult();
            return; // the renderer (for example a Blazor Server circuit) is gone
        }

        // Observe failures such as a circuit disposed mid-emission, so they don't surface as unobserved task exceptions.
        _ = dispatched.ContinueWith(
            t =>
            {
                _ = t.Exception;
                _firstSignal.TrySetResult();
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private sealed class Observer(LiveValue<T> owner) : IObserver<T>
    {
        public void OnNext(T value) => owner.Update(() =>
        {
            owner.Value = value;
            owner.HasValue = true;
            owner.Error = null;
        });

        public void OnError(Exception error) => owner.Update(() => owner.Error = error);

        public void OnCompleted() => owner.Update(() => owner.IsCompleted = true);
    }
}

/// <summary>Typed dependency carrier avoiding boxing of value-tuple, struct, or Guid dependencies across renders.</summary>
internal sealed class LiveValue<T, TDeps> : LiveValue<T>
{
    private readonly TDeps _dependencies;

    internal LiveValue(IObservable<T> source, TDeps dependencies, Func<Action, Task> dispatch, Action changed)
        : base(source, dispatch, changed)
    {
        _dependencies = dependencies;
    }

    internal bool HasDependencies(TDeps other) => EqualityComparer<TDeps>.Default.Equals(_dependencies, other);
}
