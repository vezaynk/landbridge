using LiveSet.Fetch;

namespace LiveSet.Postgrest;

/// <summary>The PostgREST API every <c>.Postgrest(...)</c> table uses, and how requests to it are signed.</summary>
public sealed class PostgrestOptions
{
    /// <summary>The API's root, for example <c>https://api.example.com/</c>. Table names are added to it.</summary>
    public Uri? Url { get; set; }

    /// <summary>
    /// Returns the access token (a JWT) for a request, or <see langword="null"/> for PostgREST's anonymous role. Called
    /// before every request, so return a cached token and refresh it when it is about to expire. Not called for reads of
    /// a <see cref="FetchLiveSetExtensions.Public{TRow, TKey}"/> table.
    /// <para>
    /// Scopes with the same user share their reads, so a read doesn't run in the services of the scope that wants the
    /// rows. Take the token from <see cref="FetchRequest.User"/>, <see cref="FetchRequest.Context"/> or a singleton, not
    /// from a scoped service.
    /// </para>
    /// </summary>
    public Func<FetchRequest, CancellationToken, ValueTask<string?>>? AccessToken { get; set; }

    internal Uri RequireUrl() => Url is not { IsAbsoluteUri: true } url
        ? throw new InvalidOperationException("PostgrestOptions.Url is not set. Set it in AddPostgrest(o => o.Url = new Uri(\"https://api.example.com/\")).")
        : url.AbsoluteUri.EndsWith('/') ? url : new Uri(url.AbsoluteUri + "/");
}
