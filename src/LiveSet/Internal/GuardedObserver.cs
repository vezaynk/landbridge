namespace LiveSet;

/// <summary>
/// Shields a shared delivery from one subscriber: exceptions thrown by the wrapped observer are handed to
/// <c>onFault</c> instead of propagating back into the producer (a shared collection or table cache), where they would
/// starve every later subscriber (spec §4.1).
/// </summary>
internal sealed class GuardedObserver<T>(IObserver<T> inner, Action<Exception> onFault) : IObserver<T>
{
    public void OnNext(T value)
    {
        try
        {
            inner.OnNext(value);
        }
        catch (Exception ex)
        {
            onFault(ex);
        }
    }

    public void OnError(Exception error)
    {
        try
        {
            inner.OnError(error);
        }
        catch (Exception ex)
        {
            onFault(ex);
        }
    }

    public void OnCompleted()
    {
        try
        {
            inner.OnCompleted();
        }
        catch (Exception ex)
        {
            onFault(ex);
        }
    }
}

/// <summary>Guards subscribers of shared collections that have nowhere to report their faults.</summary>
internal static class GuardedSubscriber
{
    /// <summary>
    /// Wraps <paramref name="observer"/> so its exceptions stay with it: the fault is dropped and that subscriber's
    /// delivery goes on; the shared producer never sees it.
    /// </summary>
    public static IObserver<T> Wrap<T>(IObserver<T> observer) => new GuardedObserver<T>(observer, static _ => { });
}
