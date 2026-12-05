using System.Reactive.Subjects;

namespace LiveSet;

/// <summary>
/// A reactive value for query parameters (spec §7.2): settable (works with <c>@bind</c>), replays its current value on
/// subscribe and emits on change, gated by an equality comparer.
/// </summary>
public sealed class ReactiveVar<T> : IObservable<T>, IDisposable
{
    private readonly BehaviorSubject<T> _subject;
    private readonly IEqualityComparer<T> _comparer;
    private readonly object _gate = new();

    /// <summary>Creates the variable with an initial value.</summary>
    public ReactiveVar(T initial, IEqualityComparer<T>? comparer = null)
    {
        _subject = new BehaviorSubject<T>(initial);
        _comparer = comparer ?? EqualityComparer<T>.Default;
    }

    /// <summary>The current value. Setting an equal value does nothing.</summary>
    public T Value
    {
        get => _subject.Value;
        set
        {
            lock (_gate)
            {
                if (_comparer.Equals(_subject.Value, value))
                {
                    return;
                }

                _subject.OnNext(value);
            }
        }
    }

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<T> observer) => _subject.Subscribe(observer);

    /// <summary>Completes subscribers.</summary>
    public void Dispose()
    {
        _subject.OnCompleted();
        _subject.Dispose();
    }
}
