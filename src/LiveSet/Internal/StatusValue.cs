using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace LiveSet;

/// <summary>
/// A status value (spec §6.1): replays the current value on subscribe and emits only on change. Setters are serialized,
/// and emissions happen under the same lock so observers see changes in order.
/// </summary>
internal sealed class StatusValue<T> : IDisposable
{
    private readonly Lock _gate = new();
    private readonly BehaviorSubject<T> _subject;
    private readonly IEqualityComparer<T> _comparer;
    private bool _disposed;
    private T _last = default!;

    public StatusValue(T initial, IEqualityComparer<T>? comparer = null)
    {
        _subject = new BehaviorSubject<T>(initial);
        _comparer = comparer ?? EqualityComparer<T>.Default;
        Changes = _subject.AsObservable();
    }

    public T Value
    {
        get
        {
            // No lock: a reader must never wait behind an emission (observers run under _gate).
            if (Volatile.Read(ref _disposed))
            {
                return _last;
            }

            try
            {
                return _subject.Value;
            }
            catch (ObjectDisposedException)
            {
                return _last;
            }
        }
    }

    public IObservable<T> Changes { get; }

    public bool HasObservers => _subject.HasObservers;

    /// <summary>Sets the value; returns whether it changed.</summary>
    public bool Set(T value)
    {
        lock (_gate)
        {
            if (_disposed || _comparer.Equals(_subject.Value, value))
            {
                return false;
            }

            _subject.OnNext(value);
            return true;
        }
    }

    /// <summary>Completes observers.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _last = _subject.Value;
            Volatile.Write(ref _disposed, true);
            _subject.OnCompleted();
            _subject.Dispose();
        }
    }
}
