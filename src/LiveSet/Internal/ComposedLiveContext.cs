using System.Reactive.Disposables;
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
/// Combines the scope's user stream with every <see cref="LiveContextBinding"/>. Emits nothing until each input has
/// emitted once, then emits a new <see cref="LiveContext"/> on every input change. Delivery does not hold a lock, so a
/// second change can reach a table while the first change's source is still being created.
/// </summary>
internal sealed class ComposedLiveContext : ILiveContext, IObservable<LiveContext>, IDisposable
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private readonly ILiveUser _user;
    private readonly IReadOnlyList<LiveContextBinding> _bindings;
    private readonly IServiceProvider _services;
    private readonly Lock _gate = new();
    private readonly Lock _start = new();
    private readonly List<IObserver<LiveContext>> _observers = [];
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

        LiveContext? current;
        Exception? error;
        var disposed = false;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                disposed = true;
                current = null;
                error = null;
            }
            else if (_faulted)
            {
                current = null;
                error = _error;
            }
            else
            {
                _observers.Add(observer);
                current = _latest;
                error = null;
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

        if (current is not null)
        {
            observer.OnNext(current);
        }

        return Disposable.Create(() =>
        {
            lock (_gate)
            {
                _observers.Remove(observer);
            }
        });
    }

    public void Dispose()
    {
        IDisposable[]? inputs;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            inputs = _inputs;
            _inputs = null;
            _observers.Clear();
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
        if (_inputs is not null || _disposed != 0)
        {
            return;
        }

        lock (_start)
        {
            if (_inputs is not null || _disposed != 0)
            {
                return;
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
            catch (Exception ex)
            {
                foreach (var sub in subs)
                {
                    sub?.Dispose();
                }

                OnInputError(ex);
                _inputs = [];
                return;
            }

            _inputs = subs;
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
        long epoch;
        IObserver<LiveContext>[] observers;
        lock (_gate)
        {
            if (_disposed != 0 || _faulted || !_ready || _epoch <= _claimed)
            {
                return;
            }

            // Claim the newest epoch before leaving the lock. A change that arrives during delivery takes a newer
            // epoch and publishes that one; this delivery then stops instead of handing out the snapshot it passed.
            epoch = _claimed = _epoch;
            snapshot = _latest = Build(epoch);
            observers = [.. _observers];
        }

        foreach (var observer in observers)
        {
            lock (_gate)
            {
                if (_disposed != 0 || _faulted || epoch != _epoch)
                {
                    return;
                }
            }

            observer.OnNext(snapshot);
        }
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
        IObserver<LiveContext>[] observers;
        lock (_gate)
        {
            if (_disposed != 0 || _faulted)
            {
                return;
            }

            _faulted = true;
            _error = error;
            observers = [.. _observers];
            _observers.Clear();
        }

        foreach (var observer in observers)
        {
            observer.OnError(error);
        }
    }
}
