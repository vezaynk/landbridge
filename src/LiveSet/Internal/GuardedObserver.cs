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
