using System.Diagnostics;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.ExceptionServices;

namespace LiveSet;

/// <summary>Non-generic view of a <see cref="ReactiveVar{T}"/> for expression-tree parameter capture.</summary>
internal interface IReactiveVar
{
    object? BoxedValue { get; }

    IObservable<object?> BoxedChanges { get; }
}

/// <summary>
/// A reactive value for query parameters (spec §7.2): settable (works with <c>@bind</c>), replays its current value on
/// subscribe and emits on change, gated by an equality comparer.
/// </summary>
[DebuggerDisplay("{_value}")]
public sealed class ReactiveVar<T> : IObservable<T>, IReactiveVar, IDisposable
{
    private readonly IEqualityComparer<T> _comparer;
    private readonly Lock _gate = new();
    private readonly List<ObserverSlot> _observers = [];
    private T _value;
    private bool _disposed;

    object? IReactiveVar.BoxedValue => Value;

    IObservable<object?> IReactiveVar.BoxedChanges => this.Select(static v => (object?)v);

    /// <summary>Creates the variable with an initial value.</summary>
    public ReactiveVar(T initial, IEqualityComparer<T>? comparer = null)
    {
        _value = initial;
        _comparer = comparer ?? EqualityComparer<T>.Default;
    }

    /// <summary>The current value. Setting an equal value does nothing.</summary>
    public T Value
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _value;
            }
        }
        set
        {
            ObserverSlot[] slots;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_comparer.Equals(_value, value))
                {
                    return;
                }

                _value = value;
                if (_observers.Count == 0)
                {
                    return;
                }

                slots = [.. _observers];
                foreach (var slot in slots)
                {
                    slot.EnqueueNext(value);
                }
            }

            DrainAll(slots);
        }
    }

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<T> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);

        ObserverSlot slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            slot = new ObserverSlot(observer);
            slot.EnqueueNext(_value);
            _observers.Add(slot);
        }

        slot.Drain();
        return Disposable.Create(() =>
        {
            slot.Stop();
            lock (_gate)
            {
                _observers.Remove(slot);
            }
        });
    }

    /// <summary>Completes subscribers.</summary>
    public void Dispose()
    {
        ObserverSlot[] slots;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            slots = [.. _observers];
            _observers.Clear();
            foreach (var slot in slots)
            {
                slot.EnqueueCompleted();
            }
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
#pragma warning disable CA1031 // Deliver to remaining observers before rethrowing.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors is [var single])
        {
            ExceptionDispatchInfo.Capture(single).Throw();
        }
        else if (errors is not null)
        {
            throw new AggregateException(errors);
        }
    }

    private sealed class ObserverSlot(IObserver<T> observer)
    {
        private readonly Lock _lock = new();
        private readonly Queue<(bool IsCompleted, T Value)> _queue = new();
        private bool _delivering;
        private int _deliveringThreadId;
        private bool _stopped;

        public void EnqueueNext(T value)
        {
            lock (_lock)
            {
                if (!_stopped)
                {
                    _queue.Enqueue((false, value));
                }
            }
        }

        public void EnqueueCompleted()
        {
            lock (_lock)
            {
                if (!_stopped)
                {
                    _queue.Enqueue((true, default!));
                }
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                _stopped = true;
                _queue.Clear();
            }
        }

        public void Drain()
        {
            var currentThread = Environment.CurrentManagedThreadId;
            var isRootDrain = false;
            lock (_lock)
            {
                if (_stopped || _queue.Count == 0)
                {
                    return;
                }

                if (_delivering)
                {
                    if (_deliveringThreadId != currentThread)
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
                    (bool IsCompleted, T Value) item;
                    lock (_lock)
                    {
                        if (_stopped || _queue.Count == 0)
                        {
                            if (isRootDrain)
                            {
                                _delivering = false;
                                _deliveringThreadId = 0;
                                isRootDrain = false;
                            }

                            break;
                        }

                        item = _queue.Dequeue();
                        if (item.IsCompleted)
                        {
                            _stopped = true;
                            _queue.Clear();
                        }
                    }

                    try
                    {
                        if (item.IsCompleted)
                        {
                            observer.OnCompleted();
                        }
                        else
                        {
                            observer.OnNext(item.Value);
                        }
                    }
#pragma warning disable CA1031 // Finish draining queued values before rethrowing.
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
                    lock (_lock)
                    {
                        _delivering = false;
                        _deliveringThreadId = 0;
                    }
                }
            }

            if (errors is [var single])
            {
                ExceptionDispatchInfo.Capture(single).Throw();
            }
            else if (errors is not null)
            {
                throw new AggregateException(errors);
            }
        }
    }
}
