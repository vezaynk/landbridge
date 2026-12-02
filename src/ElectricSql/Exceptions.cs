using System.Net;
using System.Text.Json.Nodes;

namespace ElectricSql;

/// <summary>Base type for errors raised by the Electric client.</summary>
public class ElectricException : Exception
{
    /// <summary>Creates an exception.</summary>
    public ElectricException()
    {
    }

    /// <summary>Creates an exception with a message.</summary>
    public ElectricException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with a message and inner exception.</summary>
    public ElectricException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>An unsuccessful HTTP response from Electric. The TypeScript client's <c>FetchError</c>.</summary>
public sealed class ElectricFetchException : ElectricException
{
    /// <summary>Creates the exception.</summary>
    public ElectricFetchException(
        HttpStatusCode status,
        Uri url,
        IReadOnlyDictionary<string, string> headers,
        string? text,
        JsonNode? json,
        string? message = null,
        Exception? innerException = null)
        : base(message ?? $"HTTP {(int)status} at {url}: {text ?? json?.ToJsonString()}", innerException)
    {
        Status = status;
        Url = url;
        Headers = headers;
        Text = text;
        Json = json;
    }

    /// <summary>The response status code.</summary>
    public HttpStatusCode Status { get; }

    /// <summary>The request URL.</summary>
    public Uri Url { get; }

    /// <summary>The response headers (lower-case names).</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>The response body when it was not JSON.</summary>
    public string? Text { get; }

    /// <summary>The response body when it was JSON.</summary>
    public JsonNode? Json { get; }

    /// <summary>True for statuses that are retried automatically: 5xx and 429 (unless marked non-retryable, such as a permanent stale-cache misconfiguration).</summary>
    public bool IsTransient => !NonRetryable && ((int)Status >= 500 || Status == HttpStatusCode.TooManyRequests);

    internal bool NonRetryable { get; init; }
}

/// <summary>
/// A response lacked headers Electric always sends. Usually a proxy is stripping them or not exposing them through CORS.
/// Never retried.
/// </summary>
public sealed class ElectricMissingHeadersException : ElectricException
{
    /// <summary>Creates the exception.</summary>
    public ElectricMissingHeadersException(Uri url, IReadOnlyList<string> missingHeaders)
        : base(
            $"The response for the shape request to {url} didn't include the following required headers: {string.Join(", ", missingHeaders)}. " +
            "This is often due to a proxy not forwarding the headers, or not exposing them through CORS.")
    {
        Url = url;
        MissingHeaders = missingHeaders;
    }

    /// <summary>The request URL.</summary>
    public Uri Url { get; }

    /// <summary>The headers that were missing.</summary>
    public IReadOnlyList<string> MissingHeaders { get; }
}

/// <summary>A value could not be parsed, or a <c>NOT NULL</c> column contained NULL.</summary>
public sealed class ElectricParseException : ElectricException
{
    /// <summary>Creates the exception.</summary>
    public ElectricParseException(string message, string? column = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Column = column;
    }

    /// <summary>The column involved, when known.</summary>
    public string? Column { get; }
}
