using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace ElectricSql.AspNetCore.Internal;

/// <summary>Copies upstream response headers to the browser response, filtered, with private caching.</summary>
internal static class ResponseHeaders
{
    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
    {
        // Hop-by-hop.
        "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Trailer", "Upgrade",
        // The body is re-framed; the proxy's own server sets these.
        "Content-Length", "Server", "Date", "Alt-Svc",
        // Never let upstream set cookies on the app's origin.
        "Set-Cookie",
    };

    private static readonly HashSet<string> SharedCacheDirectives = new(StringComparer.OrdinalIgnoreCase)
    {
        "public", "private", "s-maxage", "stale-while-revalidate", "stale-if-error", "proxy-revalidate",
    };

    public static void Copy(HttpResponseMessage upstream, HttpResponse response, IEnumerable<string> vary)
    {
        var connectionTokens = upstream.Headers.Connection.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in upstream.Headers.Concat(upstream.Content.Headers))
        {
            if (Dropped.Contains(name) || connectionTokens.Contains(name)
                || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(name, "Cache-Control", StringComparison.OrdinalIgnoreCase))
            {
                response.Headers.CacheControl = RewriteCacheControl(string.Join(", ", values));
                continue;
            }

            if (string.Equals(name, "Vary", StringComparison.OrdinalIgnoreCase))
            {
                continue; // merged below
            }

            response.Headers[name] = new StringValues([.. values]);
        }

        // Without it a shared cache may store the response anyway. A 304 updates what the browser has stored, so there it stays absent.
        if (response.Headers.CacheControl.Count == 0 && upstream.StatusCode != HttpStatusCode.NotModified)
        {
            response.Headers.CacheControl = "private, no-cache";
        }

        response.Headers.Vary = MergeVary(upstream.Headers.Vary, vary);
    }

    /// <summary>
    /// Every response depends on the caller's identity or authorization: <c>public</c> becomes <c>private</c>,
    /// shared-cache directives go, <c>max-age</c> and the rest stay.
    /// </summary>
    public static string RewriteCacheControl(string value)
    {
        var kept = new List<string>();
        var noStore = false;
        foreach (var raw in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = raw.IndexOf('=', StringComparison.Ordinal);
            var name = eq < 0 ? raw : raw[..eq].Trim();
            if (SharedCacheDirectives.Contains(name))
            {
                continue;
            }

            noStore |= string.Equals(name, "no-store", StringComparison.OrdinalIgnoreCase);
            kept.Add(raw);
        }

        if (!noStore)
        {
            kept.Insert(0, "private");
        }

        return string.Join(", ", kept);
    }

    private static string MergeVary(HttpHeaderValueCollection<string> upstream, IEnumerable<string> extra)
    {
        var merged = new List<string>();
        foreach (var name in upstream.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Concat(extra))
        {
            if (!merged.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                merged.Add(name);
            }
        }

        return string.Join(", ", merged);
    }

    /// <summary>Writes an <c>application/problem+json</c> body without reflection. Never includes exception text or definition values.</summary>
    public static async Task WriteProblemAsync(HttpResponse response, int status, string type, string title)
    {
        response.StatusCode = status;
        response.ContentType = "application/problem+json";
        response.Headers.CacheControl = "no-store";
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", type);
            writer.WriteString("title", title);
            writer.WriteNumber("status", status);
            writer.WriteEndObject();
        }

        await response.Body.WriteAsync(buffer.WrittenMemory).ConfigureAwait(false);
    }
}
