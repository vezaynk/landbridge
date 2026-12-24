using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LiveSet.Supabase;

/// <summary>Sends requests to PostgREST and turns its errors into <see cref="SupabaseException"/>.</summary>
internal sealed class PostgrestClient(Func<HttpClient> http, Uri root, string apiKey)
{
    /// <summary>The old anon and service_role keys are JWTs that name the role. The new keys are not, and belong in <c>apikey</c> only.</summary>
    private readonly string? _legacyKey = apiKey.Count(static c => c == '.') == 2 ? apiKey : null;

    /// <param name="Rows">The body, or null when it is empty. Dispose the response to release it.</param>
    /// <param name="Total">The number of rows that match, if the server counted them.</param>
    internal sealed record Response(JsonDocument? Rows, long? Total) : IDisposable
    {
        public void Dispose() => Rows?.Dispose();
    }

    public async Task<Response> SendAsync(
        HttpMethod method, string path, string query, string schema, SupabaseToken token, string? prefer, byte[]? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(root, path + (query.Length > 0 ? "?" + query : string.Empty)));
        request.Headers.TryAddWithoutValidation("apikey", apiKey);
        if ((token.Value ?? _legacyKey) is { } jwt)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (prefer is not null)
        {
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        }

        if (method == HttpMethod.Get)
        {
            request.Headers.TryAddWithoutValidation("Accept-Profile", schema);
        }
        else
        {
            request.Headers.TryAddWithoutValidation("Content-Profile", schema);
        }

        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        using var response = await http().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        // A page that starts after the last row.
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && method == HttpMethod.Get)
        {
            return new Response(null, null);
        }

        var content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw Error(response.StatusCode, content);
        }

        long? total = null;
        if (response.Content.Headers.TryGetValues("Content-Range", out var ranges)
            && ranges.FirstOrDefault() is { } range
            && long.TryParse(range.AsSpan(range.LastIndexOf('/') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            total = count;
        }

        return new Response(content.Length == 0 ? null : JsonDocument.Parse(content), total);
    }

    private static SupabaseException Error(HttpStatusCode status, byte[] content)
    {
        string? message = null, code = null, details = null, hint = null;
        try
        {
            using var json = JsonDocument.Parse(content);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
            {
                message = Read(json.RootElement, "message");
                code = Read(json.RootElement, "code");
                details = Read(json.RootElement, "details");
                hint = Read(json.RootElement, "hint");
            }
        }
        catch (JsonException)
        {
            // A proxy's error page.
        }

        var text = $"Supabase answered {(int)status}" + (code is null ? string.Empty : $" ({code})")
            + (message is null ? "." : $": {message}") + (hint is null ? string.Empty : $" Hint: {hint}");
        return new SupabaseException(text)
        {
            StatusCode = status,
            Code = code,
            Details = details,
            // An expired token is replaced by the next one the app returns.
            IsTransient = (int)status >= 500 || status is HttpStatusCode.Unauthorized or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests,
        };

        static string? Read(JsonElement json, string name) =>
            json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
