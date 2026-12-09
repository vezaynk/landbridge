using System.Reactive.Linq;
using System.Security.Claims;

namespace LiveSet;

/// <summary>
/// Names one value in a <see cref="LiveContext"/>. The name is the identity; <typeparamref name="T"/> is checked when the
/// value is read. Constructed by hand, so trimming and AOT never reflect over it.
/// </summary>
/// <typeparam name="T">The value type.</typeparam>
public sealed class LiveContextKey<T>
    where T : notnull
{
    /// <summary>Creates a key with <paramref name="name"/>.</summary>
    public LiveContextKey(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
    }

    /// <summary>The name values are stored under. Compared ordinally.</summary>
    public string Name { get; }

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>
/// One scope's context: the current user plus the values registered with <see cref="LiveSetBuilder.WithContext{T}(LiveContextKey{T}, IObservable{T})"/>.
/// Immutable. A missing key reads as <see langword="default"/>; a present value of the wrong type throws.
/// </summary>
public sealed class LiveContext
{
    private readonly Dictionary<string, object> _values;

    /// <summary>Creates a context for <paramref name="user"/> with no extra values.</summary>
    public LiveContext(ClaimsPrincipal user)
        : this(user, null)
    {
    }

    /// <summary>Creates a context for <paramref name="user"/> and a copy of <paramref name="values"/> (keyed by name).</summary>
    public LiveContext(ClaimsPrincipal user, IReadOnlyDictionary<string, object>? values)
    {
        ArgumentNullException.ThrowIfNull(user);
        User = user;
        _values = values is null ? [] : new Dictionary<string, object>(values, StringComparer.Ordinal);
    }

    /// <summary>The user this context was built for.</summary>
    public ClaimsPrincipal User { get; }

    /// <summary>
    /// Position in the scope's context stream (0 for a context built elsewhere). A table drops a notification older
    /// than the context it already applied, since the stream's inputs can notify concurrently.
    /// </summary>
    internal long Sequence { get; init; }

    /// <summary>
    /// The value stored for <paramref name="key"/>, or <see langword="default"/> when the key is absent.
    /// </summary>
    /// <exception cref="InvalidOperationException">A value is present but is not <typeparamref name="T"/>.</exception>
    public T? Get<T>(LiveContextKey<T> key)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!_values.TryGetValue(key.Name, out var value))
        {
            return default;
        }

        if (value is null)
        {
            throw new InvalidOperationException($"LiveContext value '{key.Name}' is null.");
        }

        if (value is T typed)
        {
            return typed;
        }

        throw new InvalidOperationException($"LiveContext value '{key.Name}' is a {value.GetType()} but was read as {typeof(T)}.");
    }
}

/// <summary>
/// What a source factory resolves against (spec §4.4). It is an object rather than a bare <see cref="LiveContext"/> so a
/// later issue can add query conditions beside <see cref="Context"/>.
/// </summary>
public sealed record LiveSourceRequest
{
    /// <summary>Creates a request for <paramref name="context"/>.</summary>
    public LiveSourceRequest(LiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context = context;
    }

    /// <summary>The scope's context.</summary>
    public LiveContext Context { get; }
}

/// <summary>
/// The scope's context as a stream (spec §4.4). Replays the current context once the user and every context value have
/// emitted, then emits when any of them changes. Registered scoped. Until that first full context, it emits nothing.
/// </summary>
public interface ILiveContext
{
    /// <summary>The context stream. Subscribers receive the current context, if one exists, and then each change.</summary>
    IObservable<LiveContext> Context { get; }
}

/// <summary>
/// The scope's user as a stream. The default emits one anonymous principal; <c>LiveSet.Blazor</c> replaces it with
/// <c>AuthenticationStateLiveUser</c>. Context values are separate (<see cref="LiveSetBuilder.WithContext{T}(LiveContextKey{T}, IObservable{T})"/>).
/// </summary>
public interface ILiveUser
{
    /// <summary>Replays the current user once known (it may not emit until resolved) and emits each new principal.</summary>
    IObservable<ClaimsPrincipal> User { get; }
}

/// <summary>A context that is always the same value.</summary>
public sealed class FixedLiveContext : ILiveContext
{
    /// <summary>Creates a context for <paramref name="user"/>, or an anonymous principal, with no extra values.</summary>
    public FixedLiveContext(ClaimsPrincipal? user = null)
        : this(new LiveContext(user ?? new ClaimsPrincipal(new ClaimsIdentity())))
    {
    }

    /// <summary>Creates a context that always emits <paramref name="context"/>.</summary>
    public FixedLiveContext(LiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Current = context;
        Context = Observable.Return(context);
    }

    /// <summary>The context.</summary>
    public LiveContext Current { get; }

    /// <inheritdoc />
    public IObservable<LiveContext> Context { get; }
}
