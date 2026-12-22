using System.Text.Json.Serialization.Metadata;

namespace ElectricSql;

/// <summary>Settings shared by every stream an <see cref="IElectricClient"/> creates.</summary>
public sealed class ElectricClientOptions
{
    internal const string MissingBaseUriMessage =
        "ElectricClientOptions.BaseUri is required and must be absolute, for example http://localhost:3000.";

    /// <summary>The Electric service (or proxy) base address, for example <c>http://localhost:3000</c>. Required.</summary>
    public Uri? BaseUri { get; set; }

    /// <summary>Path of the shape endpoint, relative to <see cref="BaseUri"/>. Default <c>v1/shape</c>.</summary>
    public string ShapePath { get; set; } = "v1/shape";

    /// <summary>
    /// The <c>ELECTRIC_SECRET</c> of the Electric service. Electric reads it from the <c>secret</c> query parameter.
    /// </summary>
    /// <remarks>
    /// Never ship this secret to browsers: in Blazor WebAssembly, put a proxy that adds it in front of Electric instead.
    /// </remarks>
    public string? Secret { get; set; }

    /// <summary>
    /// Send <see cref="Secret"/> in this header instead of the query string, for a proxy that reads it from a header.
    /// Electric itself only reads the query parameter. Ignored in the browser, where the query parameter is always used.
    /// </summary>
    public string? SecretHeaderName { get; set; }

    /// <summary>Headers added to every request. Per-stream headers win.</summary>
    public IDictionary<string, RequestValue> Headers { get; } = new Dictionary<string, RequestValue>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Query parameters added to every request. Per-stream parameters win.</summary>
    public IDictionary<string, RequestValue> Params { get; } = new Dictionary<string, RequestValue>(StringComparer.Ordinal);

    /// <summary>
    /// Pauses streams while the app is hidden. Set this only where each app instance has its own streams
    /// (Blazor WebAssembly, MAUI), never in Blazor Server. <c>LiveSet.ElectricSql</c>'s <c>AddElectricBrowserVisibility</c> sets it.
    /// </summary>
    public IRuntimeVisibility? RuntimeVisibility { get; set; }

    /// <summary>
    /// When idle cached streams are disconnected and evicted. <see langword="null"/> keeps them forever, like the
    /// TypeScript React hooks.
    /// </summary>
    public ShapeCacheOptions? Cache { get; set; } = new();

    /// <summary>Retry timing used by streams that do not set <see cref="ShapeStreamOptions.Backoff"/>.</summary>
    public BackoffOptions Backoff { get; set; } = BackoffOptions.Default;

    /// <summary>
    /// The most rows LiveSet.ElectricSql asks for in one subset snapshot. A query with no limit, or with a larger one,
    /// is fetched in pages of this size, each continuing after the last row of the previous page. Keep it at or below
    /// the <c>MaxLimit</c> of the endpoint's subset policy (the ASP.NET Core shape proxy requires a limit on every
    /// subset and allows 1,000 by default). <see langword="null"/> sends each subset as one request, unbounded.
    /// </summary>
    public int? SubsetPageSize
    {
        get;
        set
        {
            if (value is < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The subset page size must be at least 1.");
            }

            field = value;
        }
    } = 1_000;

    /// <summary>
    /// Resolves <see cref="JsonTypeInfo{T}"/> contracts for <see cref="IElectricClient.GetShape{TRow}(ShapeStreamOptions, JsonTypeInfo{TRow}?)"/>
    /// when a call site does not pass one explicitly. Set this to a source-generated
    /// <see cref="System.Text.Json.Serialization.JsonSerializerContext"/> (for example <c>AppJson.Default</c>) for AOT-compatible resolution.
    /// </summary>
    public IJsonTypeInfoResolver? TypeInfoResolver { get; set; }

    /// <summary>The absolute shape endpoint built from <see cref="BaseUri"/> and <see cref="ShapePath"/>.</summary>
    /// <exception cref="InvalidOperationException"><see cref="BaseUri"/> is not set.</exception>
    public Uri ShapeUrl
    {
        get
        {
            if (GetValidationError(this) is { } error)
            {
                throw new InvalidOperationException(error);
            }

            var baseUri = BaseUri!.AbsoluteUri.EndsWith('/') ? BaseUri : new Uri(BaseUri.AbsoluteUri + "/");
            return new Uri(baseUri, ShapePath.TrimStart('/'));
        }
    }

    internal static string? GetValidationError(ElectricClientOptions options)
    {
        if (options.BaseUri is not { IsAbsoluteUri: true } baseUri)
        {
            return MissingBaseUriMessage;
        }

        // An absolute ShapePath would replace BaseUri, sending the secret to another host.
        var shapeUrl = new Uri(new Uri(baseUri.AbsoluteUri.EndsWith('/') ? baseUri.AbsoluteUri : baseUri.AbsoluteUri + "/"), options.ShapePath.TrimStart('/'));
        return Uri.Compare(shapeUrl, baseUri, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0
            ? null
            : "ElectricClientOptions.ShapePath must be a relative path, for example v1/shape.";
    }
}
