namespace ElectricSql.Internal;

/// <summary>
/// Builds the shape part of an Electric request. <see cref="ShapeStream"/> and the <c>ElectricSql.AspNetCore</c> proxy
/// both use it, so a definition produces the same upstream query on either path (and therefore the same Electric shape
/// and handle).
/// </summary>
internal static class ShapeRequestBuilder
{
    /// <summary>Parameters a definition's custom <c>Params</c> may not use; the stream sets them itself.</summary>
    public static readonly HashSet<string> ReservedParams = new(StringComparer.Ordinal)
    {
        "offset", "handle", "live", "cursor", "cache-buster", "live_sse", "experimental_live_sse", "expired_handle", "log",
    };

    /// <summary>Parameters that are not part of shape identity (positions, cache control, credentials).</summary>
    public static readonly HashSet<string> ProtocolParams = new(StringComparer.Ordinal)
    {
        "offset", "handle", "live", "cursor", "cache-buster", "live_sse", "experimental_live_sse", "expired_handle", "log", "secret",
    };

    /// <summary>Whether <paramref name="name"/> is reserved (including every <c>subset__</c> parameter).</summary>
    public static bool IsReservedParam(string name) =>
        ReservedParams.Contains(name) || name.StartsWith("subset__", StringComparison.Ordinal);

    /// <summary>Throws when the definition's custom <c>Params</c> use reserved names.</summary>
    public static void ValidateCustomParams(ShapeStreamOptions options, string paramName)
    {
        if (options.Params is null)
        {
            return;
        }

        var reserved = options.Params.Keys.Where(IsReservedParam).ToList();
        if (reserved.Count > 0)
        {
            throw new ArgumentException($"Cannot use reserved Electric parameter names in custom params: {string.Join(", ", reserved)}", paramName);
        }
    }

    /// <summary>A query initialized from <paramref name="baseUrl"/>'s own query string.</summary>
    public static SortedDictionary<string, string> CreateQuery(Uri baseUrl)
    {
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in QueryString.Parse(baseUrl.Query))
        {
            query[key] = value;
        }

        return query;
    }

    /// <summary>Adds <c>table</c>, <c>where</c> (column-mapped), <c>params[n]</c>, <c>columns</c> (mapped, quoted) and <c>replica</c>.</summary>
    public static void AddDefinition(SortedDictionary<string, string> query, ShapeStreamOptions options)
    {
        var mapper = options.ColumnMapper;
        if (options.Table is { } table)
        {
            query["table"] = table;
        }

        if (options.Where is { } where)
        {
            query["where"] = ColumnMapper.EncodeWhereClause(where, mapper);
        }

        if (options.WhereParams is { } whereParams)
        {
            for (var i = 0; i < whereParams.Count; i++)
            {
                query[$"params[{i + 1}]"] = whereParams[i];
            }
        }

        if (options.Columns is { Count: > 0 } columns)
        {
            query["columns"] = string.Join(',', columns.Select(c => ColumnMapper.QuoteIdentifier(mapper?.Encode(c) ?? c)));
        }

        if (options.Replica == Replica.Full)
        {
            query["replica"] = "full";
        }
    }

    /// <summary>Adds <c>log</c>, which is part of shape identity.</summary>
    public static void AddLog(SortedDictionary<string, string> query, ShapeStreamOptions options) =>
        query["log"] = options.Log == LogMode.ChangesOnly ? "changes_only" : "full";

    /// <summary>Resolves <paramref name="values"/> into <paramref name="target"/>; a value resolving to <see langword="null"/> is skipped.</summary>
    public static async ValueTask ResolveIntoAsync(
        IEnumerable<KeyValuePair<string, RequestValue>> values,
        IDictionary<string, string> target,
        CancellationToken cancellationToken)
    {
        foreach (var (key, value) in values)
        {
            if (await value.ResolveAsync(cancellationToken).ConfigureAwait(false) is { } resolved)
            {
                target[key] = resolved;
            }
        }
    }

    /// <summary>Adds the client's secret: as <c>SecretHeaderName</c> when set and headers can be sent, else as the <c>secret</c> parameter.</summary>
    public static void AddSecret(
        SortedDictionary<string, string> query,
        IDictionary<string, string> headers,
        ElectricClientOptions? client,
        bool canSendHeaders)
    {
        if (client?.Secret is not { Length: > 0 } secret)
        {
            return;
        }

        if (client.SecretHeaderName is { Length: > 0 } headerName && canSendHeaders)
        {
            headers[headerName] = secret;
        }
        else
        {
            query["secret"] = secret;
        }
    }
}
