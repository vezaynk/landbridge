using System.Security.Claims;
using LiveSet;

namespace LiveSet.Fetch;

/// <summary>
/// What a <c>.Fetch</c> pull runs as. A pull is shared by every scope in one partition (the same user in the same
/// <see cref="LiveContext"/>), so it doesn't run in any one circuit's services: use <see cref="User"/> and
/// <see cref="Context"/> to make the request for that partition, for example to forward the user's identity to an API.
/// </summary>
/// <param name="Services">
/// A service scope owned by the pull, which outlives the circuit that started it. It does not carry that circuit's
/// authentication state, cookies or HTTP context. A <c>.Postgrest(...)</c> table that isn't <c>Public()</c> isn't shared, so it gets the circuit's own.
/// </param>
/// <param name="Context">
/// The partition's context. A <see cref="FetchLiveSetExtensions.Public{TRow, TKey}"/> table gets an anonymous context
/// with no values, since its one pull is shared by everyone.
/// </param>
public sealed record FetchRequest(IServiceProvider Services, LiveContext Context)
{
    /// <summary>The partition's user. Anonymous for a public table.</summary>
    public ClaimsPrincipal User => Context.User;

    /// <summary>
    /// The normalized query subset requested for an <see cref="LiveSyncMode.OnDemand"/> pull (or the initial fast-paint
    /// pull of a <see cref="LiveSyncMode.Progressive"/> table), or <see langword="null"/> for a full-table pull.
    /// </summary>
    public LiveSubset? Subset { get; init; }
}
