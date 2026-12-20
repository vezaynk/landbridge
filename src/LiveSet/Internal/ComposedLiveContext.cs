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
/// Internal observer wrapper used by <see cref="LiveTable{TRow, TKey}"/>, which orders notifications by
/// <see cref="LiveContext.Sequence"/> and apply tickets so same-thread context changes take effect before a table
/// subscriber callback's subsequent mutations run. External <see cref="ILiveContext.Context"/> observers remain
/// strictly non-reentrant.
/// </summary>
internal sealed class ReentrantContextObserver(Action<LiveContext> onNext, Action<Exception> onError) : IObserver<LiveContext>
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
/// lock; per-observer slots serialize notifications in monotonic sequence order and isolate observer exceptions.
/// </summary>
internal sealed class ComposedLiveContext : ILiveContext, IObservable<LiveContext>, IDisposable
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private abstract record LifecycleState
    {
        public sealed record Cold : LifecycleState;

        public sealed record WarmingUp(IDisposable[]? Inputs = null) : LifecycleState;

        public sealed record Ready(IDisposable[]? Inputs = null, LiveContext? Latest = null) : LifecycleState;

        public sealed record Faulted(Exception Error) : LifecycleState;

        public sealed record Disposed : LifecycleState;
    }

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
    private long _epoch;
    private long _claimed;
    private LifecycleState _state = new LifecycleState.Cold();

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
        Exception? error = null;
        var disposed = false;
        lock (_gate)
        {
            switch (_state)
            {
                case LifecycleState.Disposed:
                    disposed = true;
                    break;
                case LifecycleState.Faulted faulted:
                    error = faulted.Error;
                    break;
                case LifecycleState.Ready { Latest: { } latest }:
                    slot = new ObserverSlot(observer);
                    slot.EnqueueNext(latest);
                    _observers.Add(slot);
                    break;
                default:
                    slot = new ObserverSlot(observer);
                    _observers.Add(slot);
                    break;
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

        slot!.Drain();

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
        IDisposable[]? inputs = null;
        ObserverSlot[] slots;
        lock (_gate)
        {
            switch (_state)
            {
                case LifecycleState.Disposed:
                    return;
                case LifecycleState.WarmingUp warming:
                    inputs = warming.Inputs;
                    break;
                case LifecycleState.Ready ready:
                    inputs = ready.Inputs;
                    break;
            }

            _state = new LifecycleState.Disposed();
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
            if (_state is not LifecycleState.Cold)
            {
                return;
            }
        }

        lock (_start)
        {
            lock (_gate)
            {
                if (_state is not LifecycleState.Cold)
                {
                    return;
                }

                _state = new LifecycleState.WarmingUp();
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

                OnInputError(ex);
                return;
            }

            var releaseImmediately = false;
            lock (_gate)
            {
                switch (_state)
                {
                    case LifecycleState.WarmingUp warming:
                        _state = warming with { Inputs = subs };
                        break;
                    case LifecycleState.Ready ready:
                        _state = ready with { Inputs = subs };
                        break;
                    default:
                        // Disposed or Faulted while inputs were subscribing synchronously.
                        releaseImmediately = true;
                        break;
                }
            }

            if (releaseImmediately)
            {
                foreach (var sub in subs)
                {
                    sub.Dispose();
                }
            }
        }
    }

    private void OnUser(ClaimsPrincipal? principal)
    {
        lock (_gate)
        {
            if (_state is LifecycleState.Disposed or LifecycleState.Faulted)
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
            if (_state is LifecycleState.Disposed or LifecycleState.Faulted)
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
        if (_state is LifecycleState.WarmingUp warming && _userSeen && _seenCount == _bindings.Count)
        {
            _state = new LifecycleState.Ready(warming.Inputs);
        }

        if (_state is LifecycleState.Ready)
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
            if (_state is not LifecycleState.Ready ready || _epoch <= _claimed)
            {
                return;
            }

            var epoch = _claimed = _epoch;
            snapshot = Build(epoch);
            _state = ready with { Latest = snapshot };
            slots = [.. _observers];
        }

        foreach (var slot in slots)
        {
            slot.EnqueueNext(snapshot);
        }

        DrainAll(slots);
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
        IDisposable[]? inputs = null;
        lock (_gate)
        {
            switch (_state)
            {
                case LifecycleState.Disposed or LifecycleState.Faulted:
                    return;
                case LifecycleState.WarmingUp warming:
                    inputs = warming.Inputs;
                    break;
                case LifecycleState.Ready ready:
                    inputs = ready.Inputs;
                    break;
            }

            _state = new LifecycleState.Faulted(error);
            slots = [.. _observers];
            _observers.Clear();
        }

        if (inputs is not null)
        {
            foreach (var input in inputs)
            {
                input?.Dispose();
            }
        }

        foreach (var slot in slots)
        {
            slot.EnqueueError(error);
        }

        DrainAll(slots);
    }

    private static void DrainAll(ObserverSlot[] slots)
    {
        List<Exception>? errors = null;
        foreach (var slot in slots)
        {
            try
            {
                slot.Drain();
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
    /// Serializes delivery for one observer in monotonic <see cref="LiveContext.Sequence"/> order, coalescing superseded
    /// intermediate snapshots while an earlier callback is draining.
    /// </summary>
    private sealed class ObserverSlot(IObserver<LiveContext> observer)
    {
        private readonly Lock _gate = new();
        private readonly bool _allowSameThreadReentrancy = observer is ReentrantContextObserver;
        private bool _delivering;
        private int _deliveringThreadId;
        private LiveContext? _pendingNext;
        private Exception? _pendingError;
        private long _maxQueuedOrDeliveredSequence;
        private bool _stopped;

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
            var currentThread = Environment.CurrentManagedThreadId;
            var isRootDrain = false;
            lock (_gate)
            {
                if (_stopped || (_pendingError is null && _pendingNext is null))
                {
                    return;
                }

                if (_delivering)
                {
                    if (!_allowSameThreadReentrancy || _deliveringThreadId != currentThread)
                    {
                        return;
                    }
                }
                else
                {
                    _delivering = true;
                    _deliveringThreadId = currentThread;
                    isRootDrain = true;
                }
            }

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
                            if (isRootDrain)
                            {
                                _delivering = false;
                                _deliveringThreadId = 0;
                                isRootDrain = false;
                            }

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
                            if (isRootDrain)
                            {
                                _delivering = false;
                                _deliveringThreadId = 0;
                                isRootDrain = false;
                            }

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
                if (isRootDrain)
                {
                    lock (_gate)
                    {
                        _delivering = false;
                        _deliveringThreadId = 0;
                    }
                }
            }

            Rethrow(errors);
        }
    }
}
