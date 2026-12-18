namespace ElectricSql;

/// <summary>Whether the app is in the foreground.</summary>
public enum RuntimeVisibilityState
{
    /// <summary>The app is visible; streams run.</summary>
    Visible,

    /// <summary>The app is hidden (for example a background browser tab); streams pause.</summary>
    Hidden,
}

/// <summary>
/// Reports foreground/background changes so streams can pause while hidden and catch up when visible again.
/// The TypeScript <c>RuntimeVisibilityAdapter</c>. <c>LiveSet.ElectricSql</c> provides <c>BrowserVisibility</c> for Blazor WebAssembly.
/// </summary>
/// <remarks>Only use this for streams owned by a single user's app instance. Never in Blazor Server, where streams are shared.</remarks>
public interface IRuntimeVisibility
{
    /// <summary>The current state.</summary>
    RuntimeVisibilityState CurrentState { get; }

    /// <summary>Calls <paramref name="onChange"/> on every change. Disposing the result unsubscribes.</summary>
    IDisposable Subscribe(Action<RuntimeVisibilityState> onChange);
}

/// <summary>Electric protocol constants.</summary>
public static class ElectricProtocol
{
    /// <summary>
    /// Query parameters a proxy must forward to Electric unchanged (and include in its cache key).
    /// The TypeScript <c>ELECTRIC_PROTOCOL_QUERY_PARAMS</c>.
    /// </summary>
    public static IReadOnlyList<string> QueryParameters { get; } =
    [
        "live", "live_sse", "experimental_live_sse", "handle", "offset", "cursor", "expired_handle", "log",
        "subset__where", "subset__limit", "subset__offset", "subset__order_by", "subset__params",
        "subset__where_expr", "subset__order_by_expr", "cache-buster",
    ];
}
