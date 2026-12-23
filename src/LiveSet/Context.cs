using System.Globalization;
using System.Reactive.Linq;
using System.Security.Claims;
using System.Text;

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
    /// The partition this context names, for sources that share by it: <c>user:</c> followed by every authenticated
    /// identity on <see cref="User"/> in <see cref="ClaimsPrincipal.Identities"/> order, plus every context value, so two
    /// scopes get the same key exactly when they carry the same ordered authenticated identities and context values.
    /// </summary>
    /// <remarks>
    /// Unauthenticated identities in <see cref="ClaimsPrincipal.Identities"/> are skipped; when none are authenticated the
    /// user segment is <c>user:anonymous</c>. Otherwise the user segment is <c>user:</c> followed by
    /// <c>{authType}:{claimIssuer}:{iss}:{tid}:{id|name}:{who}</c> for each authenticated identity in
    /// <see cref="ClaimsPrincipal.Identities"/> order, joined by <c>+</c> (<see cref="ClaimsIdentity.AuthenticationType"/>,
    /// the id claim's non-default <see cref="Claim.Issuer"/> or empty for <c>name</c>, <c>iss</c>, <c>tid</c> else
    /// <c>http://schemas.microsoft.com/identity/claims/tenantid</c>, and <c>id</c> from
    /// <see cref="ClaimTypes.NameIdentifier"/> else <c>sub</c>, or <c>name</c> from <see cref="ClaimsIdentity.Name"/> tagged
    /// separately so a display name never collides with an id), followed by context entries sorted by key with
    /// <see cref="StringComparer.Ordinal"/> as <c>|{name}={value}</c> (<see cref="string"/> as-is, <see cref="bool"/> as
    /// <c>true</c>/<c>false</c>, other <see cref="IFormattable"/> values via
    /// <c>ToString(null, CultureInfo.InvariantCulture)</c>). Each identity field, context key name, and context value text
    /// is escaped with <see cref="Uri.EscapeDataString(string)"/> while delimiters (<c>+</c>, <c>:</c>, <c>|</c>, <c>=</c>)
    /// remain outside escaping. Returns <see langword="null"/>—so the scope fails closed into a private pull—when any
    /// authenticated identity lacks both id and name, or when any context value has no stable text form.
    /// </remarks>
    public string? PartitionKey
    {
        get
        {
            _partitionKey ??= ComputePartitionKey() ?? NoPartition;
            return _partitionKey.Length == 0 ? null : _partitionKey;
        }
    }

    private const string NoPartition = "";

    private string? _partitionKey;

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

    /// <summary>
    /// Whether this is the same user and context values as <paramref name="other"/>, though perhaps a newer instance (a
    /// token refresh). A table whose source does change fails its own pending transactions.
    /// </summary>
    internal bool IsSamePartitionAs(LiveContext other) =>
        ReferenceEquals(this, other) || (PartitionKey is { } key && string.Equals(key, other.PartitionKey, StringComparison.Ordinal));

    private string? ComputePartitionKey()
    {
        List<ClaimsIdentity>? authenticated = null;
        foreach (var identity in User.Identities)
        {
            if (identity is { IsAuthenticated: true })
            {
                (authenticated ??= []).Add(identity);
            }
        }

        var key = new StringBuilder("user:");
        if (authenticated is null)
        {
            key.Append("anonymous");
        }
        else
        {
            for (var i = 0; i < authenticated.Count; i++)
            {
                if (i > 0)
                {
                    key.Append('+');
                }

                var identity = authenticated[i];
                var idClaim = identity.FindFirst(ClaimTypes.NameIdentifier);
                if (idClaim is not { Value.Length: > 0 })
                {
                    // OIDC principals without inbound claim mapping carry the subject as "sub".
                    idClaim = identity.FindFirst("sub");
                }

                string kind;
                string who;
                string? claimIssuer;
                if (idClaim is { Value.Length: > 0 })
                {
                    kind = "id";
                    who = idClaim.Value;
                    claimIssuer = string.Equals(idClaim.Issuer, ClaimsIdentity.DefaultIssuer, StringComparison.Ordinal)
                        ? null
                        : idClaim.Issuer;
                }
                else if (identity.Name is { Length: > 0 } name)
                {
                    // A name is not an id: its own prefix, so a display name never shares with a user whose id it equals.
                    kind = "name";
                    who = name;
                    claimIssuer = null;
                }
                else
                {
                    return null;
                }

                var iss = identity.FindFirst("iss")?.Value;
                var tid = (identity.FindFirst("tid") ?? identity.FindFirst("http://schemas.microsoft.com/identity/claims/tenantid"))?.Value;

                AppendPart(key, identity.AuthenticationType);
                key.Append(':');
                AppendPart(key, claimIssuer);
                key.Append(':');
                AppendPart(key, iss);
                key.Append(':');
                AppendPart(key, tid);
                key.Append(':').Append(kind).Append(':');
                AppendPart(key, who);
            }
        }

        foreach (var (name, value) in _values.OrderBy(v => v.Key, StringComparer.Ordinal))
        {
            var text = value switch
            {
                string s => s,
                bool b => b ? "true" : "false",
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => null,
            };
            if (text is null)
            {
                return null;
            }

            key.Append('|').Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(text));
        }

        return key.ToString();

        static void AppendPart(StringBuilder sb, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                sb.Append(Uri.EscapeDataString(value));
            }
        }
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
