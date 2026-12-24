using System.Net.Http.Headers;
using System.Net.WebSockets;
using LiveSet;
using LiveSet.Postgrest;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LiveSet.Supabase;

/// <summary>
/// What the Supabase tables of one scope share: the user's token, the REST client and the WebSocket. Tables that anyone
/// may read use one <see cref="PublicSupabaseSession"/> per app instead.
/// </summary>
internal class SupabaseSession : IDisposable
{
    private readonly Func<CancellationToken, ValueTask<string?>>? _provider;
    private readonly SemaphoreSlim _asking = new(1, 1);
    private readonly Lock _gate = new();
    private SupabaseToken? _token;
    private Action<SupabaseToken>? _tokenSeen;

    public SupabaseSession(IServiceProvider services, IOptions<SupabaseOptions> options, TimeProvider time)
        : this(services, options, time, isPublic: false)
    {
    }

    protected SupabaseSession(IServiceProvider services, IOptions<SupabaseOptions> options, TimeProvider time, bool isPublic)
    {
        Options = options.Value;
        Time = time;
        Log = services.GetService<ILoggerFactory>()?.CreateLogger("LiveSet.Supabase")
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        if (!isPublic && Options.AccessToken is { } provider)
        {
            _provider = ct => provider(services, ct);
        }

        var clients = services.GetRequiredService<IHttpClientFactory>();
        var apiKey = Options.RequireKey();

        // The old anon and service_role keys are JWTs that name the role. The new keys are not, and belong in apikey only.
        var legacyKey = apiKey.Count(static c => c == '.') == 2 ? apiKey : null;
        Rest = new PostgrestClient(
            () => clients.CreateClient(SupabaseLiveSetExtensions.HttpClientName),
            Options.ResolveRest(),
            "Supabase",
            (headers, token) =>
            {
                headers.TryAddWithoutValidation("apikey", apiKey);
                if ((token ?? legacyKey) is { } jwt)
                {
                    headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                }
            },
            static error => new SupabaseException(error));
        Realtime = new RealtimeConnection(
            Options.ResolveRealtime, Options.ConnectWebSocket ?? ConnectAsync, GetTokenAsync, Options.Jitter, time, Log);
    }

    public SupabaseOptions Options { get; }

    public TimeProvider Time { get; }

    public ILogger Log { get; }

    public PostgrestClient Rest { get; }

    public RealtimeConnection Realtime { get; }

    /// <summary>
    /// Raised with every token the app returns that differs from the one before, before any request uses it.
    /// </summary>
    public event Action<SupabaseToken> TokenChanged
    {
        add
        {
            lock (_gate)
            {
                _tokenSeen += value;
            }
        }
        remove
        {
            lock (_gate)
            {
                _tokenSeen -= value;
            }
        }
    }

    /// <summary>The token to use now. Answers are taken in the order they were asked for, so an old one can't come last.</summary>
    public async ValueTask<SupabaseToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        if (_provider is null)
        {
            return SupabaseToken.Anonymous;
        }

        await _asking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var value = await _provider(cancellationToken).ConfigureAwait(false);
            var previous = _token;
            if (previous is not null && string.Equals(previous.Value, string.IsNullOrEmpty(value) ? null : value, StringComparison.Ordinal))
            {
                return previous;
            }

            var token = SupabaseToken.Create(value);
            _token = token;
            if (previous is not null)
            {
                Realtime.UseToken(token, string.Equals(previous.Subject, token.Subject, StringComparison.Ordinal));
                Action<SupabaseToken>? seen;
                lock (_gate)
                {
                    seen = _tokenSeen;
                }

                seen?.Invoke(token);
            }

            return token;
        }
        finally
        {
            _asking.Release();
        }
    }

    public void Dispose()
    {
        Realtime.Dispose();
        GC.SuppressFinalize(this);
    }

    private static async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>Reads with the API key alone, for the whole app.</summary>
internal sealed class PublicSupabaseSession(IServiceProvider services, IOptions<SupabaseOptions> options, TimeProvider time)
    : SupabaseSession(services, options, time, isPublic: true);
