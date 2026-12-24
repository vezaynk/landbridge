using System.Net.Http.Headers;
using LiveSet.Fetch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace LiveSet.Postgrest;

/// <summary>The app's PostgREST API.</summary>
internal sealed class PostgrestServer(IOptions<PostgrestOptions> options, IHttpClientFactory clients)
{
    public PostgrestClient Rest { get; } = new(
        () => clients.CreateClient(PostgrestLiveSetExtensions.HttpClientName),
        options.Value.RequireUrl(),
        "PostgREST",
        static (headers, token) =>
        {
            if (token is not null)
            {
                headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        },
        static error => new PostgrestException(error));

    public static PostgrestServer Of(IServiceProvider services) =>
        services.GetService<PostgrestServer>()
        ?? throw new InvalidOperationException("Set the PostgREST API first: services.AddLiveSet().AddPostgrest(o => o.Url = ...).");

    public async ValueTask<string?> GetTokenAsync(FetchRequest request, CancellationToken cancellationToken) =>
        options.Value.AccessToken is { } provider && await provider(request, cancellationToken).ConfigureAwait(false) is { Length: > 0 } token
            ? token
            : null;
}
