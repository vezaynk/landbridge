using System.Reactive.Linq;
using System.Security.Claims;

namespace LiveSet;

/// <summary>
/// The current user of a scope as a stream (spec §4.4). Registered scoped. <c>LiveSet.Blazor</c> supplies one backed by
/// <c>AuthenticationStateProvider</c>; the default is an anonymous user that never changes.
/// </summary>
public interface ILiveIdentity
{
    /// <summary>Replays the current user once known (it may not emit until resolved) and emits each new principal.</summary>
    IObservable<ClaimsPrincipal> User { get; }
}

/// <summary>An identity that is always the same principal (default: anonymous).</summary>
public sealed class FixedLiveIdentity : ILiveIdentity
{
    /// <summary>Creates the identity for <paramref name="user"/>, or an anonymous principal.</summary>
    public FixedLiveIdentity(ClaimsPrincipal? user = null)
    {
        Principal = user ?? new ClaimsPrincipal(new ClaimsIdentity());
        User = Observable.Return(Principal);
    }

    /// <summary>The principal.</summary>
    public ClaimsPrincipal Principal { get; }

    /// <inheritdoc />
    public IObservable<ClaimsPrincipal> User { get; }
}
