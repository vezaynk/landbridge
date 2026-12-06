using System.Text;
using ElectricSql.Internal;
using Microsoft.AspNetCore.Http;

namespace ElectricSql.AspNetCore.Internal;

/// <summary>One allow-listed shape on a declared table: a fixed definition or a per-request factory.</summary>
internal sealed class ShapeEntry(
    string name,
    string table,
    ElectricShapeOptions options,
    ShapeStreamOptions? fixedDefinition,
    Func<HttpContext, CancellationToken, ValueTask<ShapeStreamOptions?>>? factory)
{
    public string Name { get; } = name;

    /// <summary>The table the entry serves (a fixed definition's, or the one a factory was added with).</summary>
    public string Table { get; } = table;

    public ElectricShapeOptions Options { get; } = options;

    public ShapeStreamOptions? Fixed { get; } = fixedDefinition;

    public static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= 128 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    /// <summary>Why a definition can't be served, or <see langword="null"/>. Never includes definition values.</summary>
    public static string? GetDefinitionError(ShapeStreamOptions definition, ElectricShapeOptions options)
    {
        if (string.IsNullOrEmpty(definition.Table))
        {
            return "the definition has no Table.";
        }

        if (definition.Url is not null)
        {
            return "the definition sets Url; the proxy always sends to ElectricShapeProxyOptions.Upstream.";
        }

        if (definition.Params is { } custom && custom.Keys.Any(ShapeRequestBuilder.IsReservedParam))
        {
            return "the definition's Params use reserved Electric parameter names.";
        }

        if (options.Subsets is not null && definition.Columns is { Count: > 0 })
        {
            return "a shape that allows subsets must not restrict Columns (subset filters could read hidden columns).";
        }

        return null;
    }

    /// <summary>A key for duplicate detection at mapping time (dynamic custom params count by name only).</summary>
    public static string StaticDefinitionKey(ShapeStreamOptions definition)
    {
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal);
        ShapeRequestBuilder.AddDefinition(query, definition);
        if (definition.Params is { } custom)
        {
            foreach (var (key, value) in custom)
            {
                query[key] = value.ToString();
            }
        }

        ShapeRequestBuilder.AddLog(query, definition);
        var sb = new StringBuilder();
        foreach (var (key, value) in query)
        {
            sb.Append(key).Append('=').Append(value).Append('&');
        }

        return sb.ToString();
    }

    /// <summary>The definition for this request.</summary>
    public async ValueTask<ShapeStreamOptions?> ResolveAsync(HttpContext context)
    {
        if (Fixed is { } definition)
        {
            return definition;
        }

        return await factory!(context, context.RequestAborted).ConfigureAwait(false);
    }
}
