namespace LiveSet.Blazor.Internal;

/// <summary>Something a hook slot holds: a public result object backed by a binding.</summary>
internal interface ILiveBindingHolder : IDisposable
{
    LiveBinding Binding { get; }
}

/// <summary>A minimal observer over delegates (no Rx dependency in the hot path).</summary>
internal sealed class DelegateObserver<T>(Action<T> onNext, Action<Exception> onError, Action? onCompleted = null) : IObserver<T>
{
    public void OnNext(T value) => onNext(value);

    public void OnError(Exception error) => onError(error);

    public void OnCompleted() => onCompleted?.Invoke();
}

/// <summary>Backs <see cref="LiveValue{T}"/>: gated by <see cref="EqualityComparer{T}.Default"/>.</summary>
internal sealed class LiveValueBinding<T> : LiveValue<T>, ILiveBindingHolder
{
    private readonly Binding _binding;

    public LiveValueBinding(Func<IObservable<T>> factory, T initial, object? dependencies, Func<Action, Task> dispatch, Action changed)
        : base(initial) =>
        _binding = new Binding(this, factory, dependencies, dispatch, changed);

    LiveBinding ILiveBindingHolder.Binding => _binding;

    public void Dispose() => _binding.Dispose();

    private sealed class Binding(
        LiveValueBinding<T> owner,
        Func<IObservable<T>> factory,
        object? dependencies,
        Func<Action, Task> dispatch,
        Action changed) : LiveBinding(dependencies, dispatch, changed)
    {
        private bool _hasPending;
        private T _pending = default!;
        private Exception? _error;

        protected override void Subscribe()
        {
            var source = factory() ?? throw new InvalidOperationException("The value factory returned null.");
            Track(source.Subscribe(new DelegateObserver<T>(
                value =>
                {
                    lock (Gate)
                    {
                        _pending = value;
                        _hasPending = true;
                    }

                    Publish();
                },
                error =>
                {
                    lock (Gate)
                    {
                        _error = error;
                    }

                    Publish();
                })));
        }

        protected override bool ApplyPending()
        {
            bool hasPending;
            T pending;
            Exception? error;
            lock (Gate)
            {
                hasPending = _hasPending;
                pending = _pending;
                error = _error;
                _hasPending = false;
                _pending = default!;
            }

            var changed = false;
            if (hasPending)
            {
                if (!owner.HasValue || !EqualityComparer<T>.Default.Equals(owner.Value, pending))
                {
                    changed = true;
                }

                owner.Value = pending;
                owner.HasValue = true;
            }

            if (!ReferenceEquals(owner.Error, error))
            {
                owner.Error = error;
                changed = true;
            }

            return changed;
        }
    }
}

/// <summary>Backs <c>ObserveStatus</c> for one table: re-renders on IsSynced, Error and PendingCount changes.</summary>
internal sealed class StatusBinding(ILiveStatus status, Func<Action, Task> dispatch, Action changed)
    : LiveBinding(null, dispatch, changed)
{
    private (bool Synced, Exception? Error, int Pending) _pending;
    private (bool Synced, Exception? Error, int Pending) _visible;

    protected override void Subscribe()
    {
        lock (Gate)
        {
            _pending = (status.IsSynced, status.Error, status.PendingCount);
            _visible = _pending;
        }

        Track(status.IsSyncedChanged.Subscribe(new DelegateObserver<bool>(v => Stage(s => s with { Synced = v }), Ignore)));
        Track(status.ErrorChanged.Subscribe(new DelegateObserver<Exception?>(v => Stage(s => s with { Error = v }), Ignore)));
        Track(status.PendingCountChanged.Subscribe(new DelegateObserver<int>(v => Stage(s => s with { Pending = v }), Ignore)));
    }

    protected override bool ApplyPending()
    {
        (bool Synced, Exception? Error, int Pending) pending;
        lock (Gate)
        {
            pending = _pending;
        }

        var changed = pending.Synced != _visible.Synced || !ReferenceEquals(pending.Error, _visible.Error) || pending.Pending != _visible.Pending;
        _visible = pending;
        return changed;
    }

    private static void Ignore(Exception error)
    {
        // Status streams don't fail by contract; a table's failure is reported through ErrorChanged.
    }

    private void Stage(Func<(bool Synced, Exception? Error, int Pending), (bool Synced, Exception? Error, int Pending)> update)
    {
        lock (Gate)
        {
            _pending = update(_pending);
        }

        Publish();
    }
}
