using System.Reactive.Disposables;
using System.Runtime.ExceptionServices;
using System.Security.Claims;

namespace LiveSet;

/// <summary>One context value registered with <see cref="LiveSetBuilder.WithContext{T}(LiveContextKey{T}, Func{IServiceProvider, IObservable{T}})"/>.</summary>
internal sealed class LiveContextBinding(string name, Func<IServiceProvider, IObservable<object>> observe)
{
    public string Name { get; } = name;

    public Func<IServiceProvider, IObservable<object>> Observe { get; } = observe;
}

/// <summary>The default user stream: one anonymous principal.</summary>
internal sealed class AnonymousLiveUser : ILiveUser
{
    public IObservable<ClaimsPrincipal> User { get; } = System.Reactive.Linq.Observable.Return(new ClaimsPrincipal(new ClaimsIdentity()));
}

/// <summary>
/// Marker for internal observers (<see cref="LiveTable{TRow, TKey}"/>) that order notifications by
/// <see cref="LiveContext.Sequence"/> under their own scope gate and must receive newer contexts or errors concurrently
/// even while an earlier <see cref="IObserver{T}.OnNext"/> is blocked inside a source factory.
/// </summary>
internal interface IConcurrentContextObserver : IObserver<LiveContext>;

internal sealed class ConcurrentContextObserver(Action<LiveContext> onNext, Action<Exception> onError) : IConcurrentContextObserver
{
    public void OnNext(LiveContext value) => onNext(value);

    public void OnError(Exception error) => onError(error);

    public void OnCompleted()
    {
    }
}

/// <summary>
/// Combines the scope's user stream with every <see cref="LiveContextBinding"/>. Emits nothing until each input has
/// emitted once, then emits a new <see cref="LiveContext"/> on every input change. Delivery does not hold the shared
/// lock, so a second change can reach a table while the first change's source is still being created; per-observer
/// slots serialize notifications in monotonic sequence order and isolate observer exceptions.
/// </summary>
internal sealed class ComposedLiveContext : ILiveContext, IObservable<LiveContext>, IDisposable
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private readonly ILiveUser _user;
    private readonly IReadOnlyList<LiveContextBinding> _bindings;
    private readonly IServiceProvider _services;
    private readonly Lock _gate = new();
    private readonly Lock _start = new();
    private readonly List<ObserverSlot> _observers = [];
    private readonly object?[] _values;
    private readonly bool[] _valueSeen;
    private ClaimsPrincipal _principal = Anonymous;
    private bool _userSeen;
    private int _seenCount;
    private bool _ready;
    private bool _faulted;
    private Exception? _error;
    private LiveContext? _latest;
    private long _epoch;
    private long _claimed;
    private int _disposed;
    private IDisposable[]? _inputs;

    public ComposedLiveContext(ILiveUser user, IEnumerable<LiveContextBinding> bindings, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(services);
        _user = user;
        _bindings = bindings as IReadOnlyList<LiveContextBinding> ?? [.. bindings];
        _services = services;
        _values = new object[_bindings.Count];
        _valueSeen = new bool[_bindings.Count];
        Context = this;
    }

    public IObservable<LiveContext> Context { get; }

    public IDisposable Subscribe(IObserver<LiveContext> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        EnsureInputs();

        ObserverSlot? slot = null;
        LiveContext? initial = null;
        Exception? error = null;
        var disposed = false;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                disposed = true;
            }
            else if (_faulted)
            {
                error = _error;
            }
            else
            {
                slot = new ObserverSlot(observer);
                initial = _latest;
                if (!slot.IsConcurrent && initial is not null)
                {
                    slot.EnqueueNext(initial);
                }

                _observers.Add(slot);
            }
        }

        if (disposed)
        {
            observer.OnCompleted();
            return Disposable.Empty;
        }

        if (error is not null)
        {
            observer.OnError(error);
            return Disposable.Empty;
        }

        if (slot!.IsConcurrent)
        {
            if (initial is not null)
            {
                slot.DeliverConcurrentNext(initial);
            }
        }
        else
        {
            slot.Drain();
        }

        return Disposable.Create(() =>
        {
            slot.Unsubscribe();
            lock (_gate)
            {
                _observers.Remove(slot);
            }
        });
    }

    public void Dispose()
    {
        IDisposable[]? inputs;
        ObserverSlot[] slots;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            inputs = _inputs;
            _inputs = null;
            slots = [.. _observers];
            _observers.Clear();
        }

        foreach (var slot in slots)
        {
            slot.Unsubscribe();
        }

        if (inputs is null)
        {
            return;
        }

        foreach (var input in inputs)
        {
            input.Dispose();
        }
    }

    private void EnsureInputs()
    {
        lock (_gate)
        {
            if (_inputs is not null || _disposed != 0)
            {
                return;
            }
        }

        lock (_start)
        {
            lock (_gate)
            {
                if (_inputs is not null || _disposed != 0)
                {
                    return;
                }
            }

            var subs = new IDisposable[_bindings.Count + 1];
            try
            {
                subs[0] = _user.User.Subscribe(OnUser, OnInputError);
                for (var i = 0; i < _bindings.Count; i++)
                {
                    var index = i;
                    var binding = _bindings[index];
                    var observable = binding.Observe(_services) ?? throw new InvalidOperationException($"The LiveSet context value '{binding.Name}' has no observable.");
                    subs[index + 1] = observable.Subscribe(value => OnValue(index, binding.Name, value), OnInputError);
                }
            }
#pragma warning disable CA1031 // Any failure from an input observable faults the composed context closed.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                foreach (var sub in subs)
                {
                    sub?.Dispose();
                }

                lock (_gate)
                {
                    if (_disposed == 0)
                    {
                        _inputs = [];
                    }
                }

                OnInputError(ex);
                return;
            }

            var disposedNow = false;
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    disposedNow = true;
                }
                else
                {
                    _inputs = subs;
                }
            }

            if (disposedNow)
            {
                foreach (var sub in subs)
                {
                    sub?.Dispose();
                }
            }
        }
    }

    private void OnUser(ClaimsPrincipal? principal)
    {
        lock (_gate)
        {
            if (_disposed != 0 || _faulted)
            {
                return;
            }

            _principal = principal ?? Anonymous;
            _userSeen = true;
            NoteChange();
        }

        Publish();
    }

    private void OnValue(int index, string name, object? value)
    {
        if (value is null)
        {
            OnInputError(new InvalidOperationException($"The LiveSet context value '{name}' emitted null."));
            return;
        }

        lock (_gate)
        {
            if (_disposed != 0 || _faulted)
            {
                return;
            }

            _values[index] = value;
            if (!_valueSeen[index])
            {
                _valueSeen[index] = true;
                _seenCount++;
            }

            NoteChange();
        }

        Publish();
    }

    /// <summary>Called under <see cref="_gate"/>.</summary>
    private void NoteChange()
    {
        if (!_ready)
        {
            _ready = _userSeen && _seenCount == _bindings.Count;
        }

        if (_ready)
        {
            _epoch++;
        }
    }

    private void Publish()
    {
        LiveContext snapshot;
        ObserverSlot[] slots;
        lock (_gate)
        {
            if (_disposed != 0 || _faulted || !_ready || _epoch <= _claimed)
            {
                return;
            }

            var epoch = _claimed = _epoch;
            snapshot = _latest = Build(epoch);
            slots = [.. _observers];
        }

        foreach (var slot in slots)
        {
            if (!slot.IsConcurrent)
            {
                slot.EnqueueNext(snapshot);
            }
        }

        DeliverNextAll(slots, snapshot);
    }

    /// <summary>Called under <see cref="_gate"/>.</summary>
    private LiveContext Build(long epoch)
    {
        if (_bindings.Count == 0)
        {
            return new LiveContext(_principal) { Sequence = epoch };
        }

        var values = new Dictionary<string, object>(_bindings.Count, StringComparer.Ordinal);
        for (var i = 0; i < _bindings.Count; i++)
        {
            values[_bindings[i].Name] = _values[i]!;
        }

        return new LiveContext(_principal, values) { Sequence = epoch };
    }

    private void OnInputError(Exception error)
    {
        ObserverSlot[] slots;
        lock (_gate)
        {
            if (_disposed != 0 || _faulted)
            {
                return;
            }

            _faulted = true;
            _error = error;
            slots = [.. _observers];
            _observers.Clear();
        }

        foreach (var slot in slots)
        {
            if (!slot.IsConcurrent)
            {
                slot.EnqueueError(error);
            }
        }

        DeliverErrorAll(slots, error);
    }

    private void DeliverNextAll(ObserverSlot[] slots, LiveContext snapshot)
    {
        List<Exception>? errors = null;
        foreach (var slot in slots)
        {
            try
            {
                if (slot.IsConcurrent)
                {
                    lock (_gate)
                    {
                        if (_disposed != 0 || _faulted || snapshot.Sequence != _epoch)
                        {
                            continue;
                        }
                    }

                    slot.DeliverConcurrentNext(snapshot);
                }
                else
                {
                    slot.Drain();
                }
            }
#pragma warning disable CA1031 // Isolate observer exceptions so every table receives revocation / context updates.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                (errors ??= []).Add(ex);
            }
        }

        Rethrow(errors);
    }

    private static void DeliverErrorAll(ObserverSlot[] slots, Exception error)
    {
        List<Exception>? errors = null;
        foreach (var slot in slots)
        {
            try
            {
                if (slot.IsConcurrent)
                {
                    slot.DeliverConcurrentError(error);
                }
                else
                {
                    slot.Drain();
                }
            }
#pragma warning disable CA1031 // Isolate observer exceptions so every table receives revocation / context updates.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                (errors ??= []).Add(ex);
            }
        }

        Rethrow(errors);
    }

    private static void Rethrow(List<Exception>? errors)
    {
        if (errors is [var single])
        {
            ExceptionDispatchInfo.Capture(single).Throw();
        }
        else if (errors is not null)
        {
            throw new AggregateException(errors);
        }
    }

    /// <summary>
    /// Tracks delivery for one observer. External observers are serialized in monotonic <see cref="LiveContext.Sequence"/>
    /// order; <see cref="IConcurrentContextObserver"/>s (<see cref="LiveTable{TRow, TKey}"/>) receive newer snapshots and
    /// errors concurrently so they can overtake a blocked source factory or fail closed immediately.
    /// </summary>
    private sealed class ObserverSlot(IObserver<LiveContext> observer)
    {
        private readonly Lock _gate = new();
        private bool _delivering;
        private LiveContext? _pendingNext;
        private Exception? _pendingError;
        private long _maxQueuedOrDeliveredSequence;
        private bool _stopped;

        public bool IsConcurrent { get; } = observer is IConcurrentContextObserver;

        public void DeliverConcurrentNext(LiveContext snapshot)
        {
            lock (_gate)
            {
                if (_stopped || _pendingError is not null || snapshot.Sequence <= _maxQueuedOrDeliveredSequence)
                {
                    return;
                }

                _maxQueuedOrDeliveredSequence = snapshot.Sequence;
            }

            observer.OnNext(snapshot);
        }

        public void DeliverConcurrentError(Exception error)
        {
            lock (_gate)
            {
                if (_stopped || _pendingError is not null)
                {
                    return;
                }

                _pendingError = error;
                _stopped = true;
            }

            observer.OnError(error);
        }

        public void EnqueueNext(LiveContext snapshot)
        {
            lock (_gate)
            {
                if (_stopped || _pendingError is not null || snapshot.Sequence <= _maxQueuedOrDeliveredSequence)
                {
                    return;
                }

                _maxQueuedOrDeliveredSequence = snapshot.Sequence;
                _pendingNext = snapshot;
            }
        }

        public void EnqueueError(Exception error)
        {
            lock (_gate)
            {
                if (_stopped || _pendingError is not null)
                {
                    return;
                }

                _pendingError = error;
                _pendingNext = null;
            }
        }

        public void Unsubscribe()
        {
            lock (_gate)
            {
                _stopped = true;
                _pendingNext = null;
                _pendingError = null;
            }
        }

        public void Drain()
        {
            lock (_gate)
            {
                if (_delivering || _stopped)
                {
                    return;
                }

                _delivering = true;
            }

            var ownsDrain = true;
            List<Exception>? errors = null;
            try
            {
                while (true)
                {
                    LiveContext? next = null;
                    Exception? err = null;
                    lock (_gate)
                    {
                        if (_stopped)
                        {
                            _delivering = false;
                            ownsDrain = false;
                            break;
                        }

                        if (_pendingError is not null)
                        {
                            err = _pendingError;
                            _pendingError = null;
                            _stopped = true;
                        }
                        else if (_pendingNext is not null)
                        {
                            next = _pendingNext;
                            _pendingNext = null;
                        }
                        else
                        {
                            _delivering = false;
                            ownsDrain = false;
                            break;
                        }
                    }

                    try
                    {
                        if (err is not null)
                        {
                            observer.OnError(err);
                        }
                        else if (next is not null)
                        {
                            observer.OnNext(next);
                        }
                    }
#pragma warning disable CA1031 // Finish draining pending terminal notifications before rethrowing.
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        (errors ??= []).Add(ex);
                    }
                }
            }
            finally
            {
                if (ownsDrain)
                {
                    lock (_gate)
                    {
                        _delivering = false;
                    }
                }
            }

            Rethrow(errors);
        }
    }
}
