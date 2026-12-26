using System.Collections.Frozen;

namespace ElectricSql.Internal;

/// <summary>
/// Fetches up to two initial-sync chunks ahead of the request loop, like the TypeScript client's chunk buffer.
/// A prefetched response is used only if the loop asks for exactly the URL it was fetched for.
/// </summary>
internal sealed class ChunkPrefetcher(Func<Uri, Dictionary<string, string>, CancellationToken, Task<HttpResponseMessage>> send) : IDisposable
{
    private const int MaxPrefetched = 2;
    private readonly Lock _gate = new();
    private readonly Queue<Entry> _queue = new();
    private int _generation;

    /// <summary>
    /// Returns the prefetched response for <paramref name="url"/> if it is next in line; otherwise drops the queue. Cancelling
    /// <paramref name="cancellationToken"/> also ends the download.
    /// </summary>
    public Task<HttpResponseMessage>? TryTake(Uri url, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_gate)
        {
            if (_queue.Count == 0)
            {
                return null;
            }

            if (!SameUrl(_queue.Peek().Url, url))
            {
                AbortLocked();
                return null;
            }

            entry = _queue.Dequeue();
            TopUpLocked(entry.Headers);
        }

        return TakeAsync(entry, cancellationToken);
    }

    private static async Task<HttpResponseMessage> TakeAsync(Entry entry, CancellationToken cancellationToken)
    {
        try
        {
            var response = await entry.Response.WaitAsync(cancellationToken).ConfigureAwait(false);
            entry.Cts.Dispose();
            return response;
        }
        catch
        {
            Abandon(entry);
            throw;
        }
    }

    /// <summary>Starts fetching the chunk after a non-live response, if there is one.</summary>
    public void PrefetchAfter(Uri url, HttpResponseMessage response, Dictionary<string, string> headers)
    {
        if (NextChunkUrl(url, response) is not { } next)
        {
            return;
        }

        lock (_gate)
        {
            Enqueue(next, headers);
        }
    }

    public void Abort()
    {
        lock (_gate)
        {
            AbortLocked();
        }
    }

    public void Dispose() => Abort();

    /// <summary>The next chunk's URL: same request with the response's handle and offset; none once up to date or live.</summary>
    internal static Uri? NextChunkUrl(Uri url, HttpResponseMessage response)
    {
        var handle = Header(response, "electric-handle");
        var offset = Header(response, "electric-offset");
        if (handle is null || offset is null
            || response.Headers.Contains("electric-up-to-date")
            || Header(response, "electric-snapshot") == "true")
        {
            return null;
        }

        var query = QueryString.Parse(url.Query);
        if (query.ContainsKey("live") || (query.TryGetValue("expired_handle", out var expired) && expired == handle))
        {
            return null;
        }

        query["handle"] = handle;
        query["offset"] = offset;
        return new UriBuilder(url) { Query = QueryString.Build(query) }.Uri;
    }

    private void Enqueue(Uri url, Dictionary<string, string> headers)
    {
        if (_queue.Count >= MaxPrefetched || _queue.Any(e => SameUrl(e.Url, url)))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var generation = _generation;
        var task = send(url, headers, cts.Token);
        _queue.Enqueue(new Entry(url, headers, task, cts));

        // Chain: once this chunk arrives, fetch the one after it (still bounded by MaxPrefetched).
        _ = task.ContinueWith(
            t =>
            {
                if (!t.IsCompletedSuccessfully || !t.Result.IsSuccessStatusCode || NextChunkUrl(url, t.Result) is not { } next)
                {
                    return;
                }

                lock (_gate)
                {
                    if (generation == _generation)
                    {
                        Enqueue(next, headers);
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void TopUpLocked(Dictionary<string, string> headers)
    {
        if (_queue.Count == 0)
        {
            return;
        }

        var tail = _queue.Last();
        if (tail.Response.IsCompletedSuccessfully && tail.Response.Result.IsSuccessStatusCode && NextChunkUrl(tail.Url, tail.Response.Result) is { } next)
        {
            Enqueue(next, headers);
        }
    }

    private void AbortLocked()
    {
        _generation++;
        while (_queue.TryDequeue(out var entry))
        {
            Abandon(entry);
        }
    }

    /// <summary>Stops the request, and disposes its response if it still arrives.</summary>
    private static void Abandon(Entry entry)
    {
        entry.Cts.Cancel();
        _ = entry.Response.ContinueWith(
            t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    t.Result.Dispose();
                }

                entry.Cts.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static bool SameUrl(Uri a, Uri b) => string.Equals(a.AbsoluteUri, b.AbsoluteUri, StringComparison.Ordinal);

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private sealed record Entry(Uri Url, Dictionary<string, string> Headers, Task<HttpResponseMessage> Response, CancellationTokenSource Cts);
}

/// <summary>Query-string helpers shared by request building and prefetching.</summary>
internal static class QueryString
{
    public static SortedDictionary<string, string> Parse(string query)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in Pairs(query))
        {
            result[name] = value;
        }

        return result;
    }

    /// <summary>Every name and value in order, repeated names included. A <c>+</c> is a space in both.</summary>
    public static IEnumerable<(string Name, string Value)> Pairs(string query)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            yield return (Unescape(eq < 0 ? part : part[..eq]), eq < 0 ? "" : Unescape(part[(eq + 1)..]));
        }

        static string Unescape(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
    }

    /// <summary>Query parameters whose values are credentials. Matches what Electric itself redacts in its logs.</summary>
    public static readonly FrozenSet<string> SensitiveParameters =
        new[] { "secret", "api_secret", "token", "access_token", "api_key", "password" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The URL with credential values replaced, for exception messages and logs.</summary>
    public static Uri Redact(Uri url)
    {
        if (string.IsNullOrEmpty(url.Query))
        {
            return url;
        }

        var query = Parse(url.Query);
        var changed = false;
        foreach (var key in query.Keys.ToList())
        {
            if (SensitiveParameters.Contains(key))
            {
                query[key] = "[REDACTED]";
                changed = true;
            }
        }

        return changed ? new UriBuilder(url) { Query = Build(query) }.Uri : url;
    }

    public static string Build(SortedDictionary<string, string> query) =>
        string.Join('&', query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
}
