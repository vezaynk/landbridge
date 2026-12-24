using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LiveSet.Postgrest;

/// <summary>An error PostgREST answered with.</summary>
internal sealed record PostgrestError(string Message, HttpStatusCode StatusCode, string? Code, string? Details)
{
    /// <summary>Whether the same request can succeed later. An expired token is replaced by the next one the app returns.</summary>
    public bool IsTransient => (int)StatusCode >= 500 || StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;
}

/// <summary>Sends requests to PostgREST and turns its errors into exceptions.</summary>
/// <param name="http">Creates the client for a request.</param>
/// <param name="root">The API's root, ending in a slash.</param>
/// <param name="server">What error messages call the server.</param>
/// <param name="sign">Adds the user's token, if there is one, and whatever else a gateway asks for.</param>
/// <param name="createError">The exception for an error.</param>
internal sealed class PostgrestClient(
    Func<HttpClient> http, Uri root, string server, Action<HttpRequestHeaders, string?> sign, Func<PostgrestError, PostgrestException> createError)
{
    /// <param name="Rows">The body, or null when it is empty. Dispose the response to release it.</param>
    /// <param name="Total">The number of rows that match, if the server counted them.</param>
    internal sealed record Response(JsonDocument? Rows, long? Total) : IDisposable
    {
        public void Dispose() => Rows?.Dispose();
    }

    public async Task<Response> SendAsync(
        HttpMethod method, string path, string query, string schema, string? token, string? prefer, byte[]? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(root, path + (query.Length > 0 ? "?" + query : string.Empty)));
        sign(request.Headers, token);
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

    private PostgrestException Error(HttpStatusCode status, byte[] content)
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

        var text = $"{server} answered {(int)status}" + (code is null ? string.Empty : $" ({code})")
            + (message is null ? "." : $": {message}") + (hint is null ? string.Empty : $" Hint: {hint}");
        return createError(new PostgrestError(text, status, code, details));

        static string? Read(JsonElement json, string name) =>
            json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
