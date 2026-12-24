using System.Net.WebSockets;

namespace LiveSet.Supabase;

/// <summary>The Supabase project every <c>.Supabase(...)</c> table uses, and how a scope signs its requests.</summary>
public sealed class SupabaseOptions
{
    /// <summary>The project's URL, for example <c>https://abc.supabase.co</c>.</summary>
    public Uri? Url { get; set; }

    /// <summary>
    /// The publishable (or legacy anon) API key. It ships to browsers, so never use a secret or <c>service_role</c> key in
    /// Blazor WebAssembly: those bypass row level security.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Returns the signed-in user's access token (a JWT), or <see langword="null"/> when signed out. Called with the
    /// table's scope before every request and on every heartbeat, so return a cached token and refresh it when it is
    /// about to expire. When the user changes, return the new user's token before the app announces the change. Tables marked
    /// <see cref="LiveTableBuilder{TRow, TKey}.Public"/> are read without it, but still written with it.
    /// </summary>
    public Func<IServiceProvider, CancellationToken, ValueTask<string?>>? AccessToken { get; set; }

    /// <summary>The PostgREST root. Default: <c>rest/v1</c> under <see cref="Url"/>.</summary>
    public Uri? RestUrl { get; set; }

    /// <summary>The Realtime WebSocket endpoint. Default: <c>realtime/v1/websocket</c> under <see cref="Url"/>.</summary>
    public Uri? RealtimeUrl { get; set; }

    /// <summary>
    /// Opens the Realtime WebSocket. Default: a <see cref="ClientWebSocket"/>, which also works in the browser. The URI
    /// contains the API key, so don't log it.
    /// </summary>
    public Func<Uri, CancellationToken, Task<WebSocket>>? ConnectWebSocket { get; set; }

    /// <summary>
    /// How long a table waits for its live subscription before it reads its rows anyway. It reads them again once the
    /// subscription is confirmed. Default 10 s.
    /// </summary>
    public TimeSpan RealtimeGracePeriod { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>A factor between 0 and 1 for reconnect delays (tests).</summary>
    internal Func<double> Jitter { get; set; } = Random.Shared.NextDouble;

    internal Uri ResolveRest() => RestUrl is { } rest ? WithSlash(rest) : new Uri(WithSlash(RequireUrl()), "rest/v1/");

    internal Uri ResolveRealtime()
    {
        var target = RealtimeUrl ?? new Uri(WithSlash(RequireUrl()), "realtime/v1/websocket");
        var builder = new UriBuilder(target)
        {
            Scheme = target.Scheme is "http" or "ws" ? "ws" : "wss",
            Port = target.IsDefaultPort ? -1 : target.Port,
            Query = "apikey=" + Uri.EscapeDataString(RequireKey()) + "&vsn=1.0.0",
        };
        return builder.Uri;
    }

    internal string RequireKey() => ApiKey is { Length: > 0 } key
        ? key
        : throw new InvalidOperationException("SupabaseOptions.ApiKey is not set. Set it in AddSupabase(o => o.ApiKey = ...).");

    private Uri RequireUrl() => Url is { IsAbsoluteUri: true } url
        ? url
        : throw new InvalidOperationException("SupabaseOptions.Url is not set. Set it in AddSupabase(o => o.Url = new Uri(\"https://<project>.supabase.co\")).");

    private static Uri WithSlash(Uri uri) =>
        uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
}
