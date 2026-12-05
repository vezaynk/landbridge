namespace ElectricSql.AspNetCore;

/// <summary>Settings for <c>MapElectricShapes</c> endpoints, configured with <c>AddElectricShapeProxy</c>.</summary>
public sealed class ElectricShapeProxyOptions
{
    /// <summary>
    /// Named <see cref="HttpClient"/> for upstream calls. Default: <see cref="ElectricServiceCollectionExtensions.HttpClientName"/>,
    /// so the proxy shares the server client's handler (HTTP version, connection settings).
    /// </summary>
    public string HttpClientName { get; set; } = ElectricServiceCollectionExtensions.HttpClientName;

    /// <summary>
    /// Upstream base URL, shape path, secret and client-level <c>Params</c>/<c>Headers</c>. Default (<see langword="null"/>):
    /// the app's <c>IOptions&lt;ElectricClientOptions&gt;</c>, exactly what the server-side <see cref="IElectricClient"/> uses.
    /// </summary>
    public ElectricClientOptions? Upstream { get; set; }

    /// <summary>What to do when the browser's own shape parameters differ from the server's. Default <see cref="ShapeDefinitionMismatch.Reject"/>.</summary>
    public ShapeDefinitionMismatch DefinitionMismatch { get; set; } = ShapeDefinitionMismatch.Reject;

    /// <summary>Request headers the response varies by, added to upstream's <c>Vary</c>. Default <c>Cookie</c>, <c>Authorization</c>.</summary>
    public IList<string> Vary { get; } = ["Cookie", "Authorization"];

    /// <summary>Time to receive upstream response headers. Must exceed Electric's long poll (about 20 s). Default 60 s.</summary>
    public TimeSpan UpstreamResponseTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Longest gap between upstream body reads before the response is aborted. Default 90 s.</summary>
    public TimeSpan UpstreamIdleTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>Longest accepted value of a forwarded protocol parameter (<c>handle</c>, <c>cursor</c>, ...). Default 512.</summary>
    public int MaxProtocolValueLength { get; set; } = 512;
}

/// <summary>How the proxy treats definition parameters (<c>table</c>, <c>where</c>, <c>params</c>, ...) sent by the browser.</summary>
public enum ShapeDefinitionMismatch
{
    /// <summary>
    /// 403 unless the browser's definition parameters equal the server's. The .NET client always sends them; a
    /// difference means the browser's user or definition has drifted from the server's. The safe default.
    /// </summary>
    Reject,

    /// <summary>
    /// Drop the browser's definition parameters and use the server's, Electric's own proxy pattern. For clients that
    /// don't send a definition; they select a shape by table (if only one entry has it) or by name in the path.
    /// </summary>
    Ignore,
}
