using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ElectricSql;

namespace LiveSet.ElectricSql;

/// <summary>
/// Source keys for Electric shapes (spec §4.4, §8.3). A key is a canonical string of everything that makes
/// <see cref="ShapeStreamOptions"/> value-equal, so equal options mean no switch and the key is identical in every
/// process that builds the same shape (prerender and interactive side).
/// </summary>
/// <remarks>
/// <para>Keys never contain secrets: header values and the values of credential query parameters (<c>secret</c>,
/// <c>token</c>, <c>api_key</c>, …, in <see cref="ShapeStreamOptions.Params"/> or the <see cref="ShapeStreamOptions.Url"/>
/// query) are omitted, and other query values appear only as a truncated SHA-256. Header values never appear in a key (they can be credentials); only header names do. Express identity in the
/// shape itself (<see cref="ShapeStreamOptions.Where"/> and <see cref="ShapeStreamOptions.WhereParams"/>), never only in
/// a header.</para>
/// <para>A <see cref="ShapeStreamOptions.Url"/> left unset is not resolved against the client's base URL, so a server
/// talking to Electric directly and a browser going through a proxy produce the same key.</para>
/// <para>Members that <see cref="ShapeStreamOptions"/> compares by reference (column mapper, parsers, transformer, error
/// handler, runtime visibility, backoff callback) appear only as their type or presence; a registration must reuse the
/// same instances for every user.</para>
/// </remarks>
internal static class ElectricSourceKey
{
    private const string Prefix = "electric:v1:";

    /// <summary>
    /// The source reference for <paramref name="shape"/> as read by a table of <typeparamref name="TRow"/> keyed by
    /// <typeparamref name="TKey"/>. <see cref="LiveSourceRef.State"/> is the shape definition.
    /// </summary>
    /// <exception cref="ArgumentException">The options carry a dynamic <see cref="RequestValue"/> (spec §9.3: per-scope
    /// credentials must not come from delegates, and delegates compare by reference, so two builds of the same shape
    /// would not compare equal).</exception>
    public static LiveSourceRef For<TRow, TKey>(ShapeDefinition<TRow> shape)
        where TRow : notnull
        where TKey : notnull =>
        Create<TRow, TKey>(shape, allowDynamicValues: false);

    internal static LiveSourceRef Create<TRow, TKey>(ShapeDefinition<TRow> shape, bool allowDynamicValues)
        where TRow : notnull
        where TKey : notnull
    {
        var options = shape.Options ?? throw new ArgumentException("The shape definition has no options.", nameof(shape));
        if (!allowDynamicValues)
        {
            RejectDynamic(options.Params, "Params");
            RejectDynamic(options.Headers, "Headers");
        }

        var key = new StringBuilder(Prefix)
            .Append(typeof(TRow).FullName)
            .Append(':')
            .Append(typeof(TKey).FullName)
            .Append(':')
            .Append(Canonicalize(options))
            .ToString();
        return new LiveSourceRef(key, shape);
    }

    /// <summary>
    /// Removes <c>user:password@</c> from a relative URL's authority (<c>//user:pw@host/path</c>), as
    /// <see cref="UriComponents.SchemeAndServer"/> does for an absolute one.
    /// </summary>
    private static string StripUserInfo(string path)
    {
        var start = path.StartsWith("//", StringComparison.Ordinal) ? 2 : path.IndexOf("://", StringComparison.Ordinal) is var s and >= 0 ? s + 3 : -1;
        if (start < 0)
        {
            return path;
        }

        var end = path.IndexOf('/', start);
        var authority = end < 0 ? path[start..] : path[start..end];
        var at = authority.LastIndexOf('@');
        return at < 0 ? path : path[..start] + authority[(at + 1)..] + (end < 0 ? string.Empty : path[end..]);
    }

    /// <summary>The canonical, secret-free form of <paramref name="options"/>. Members at their defaults are omitted.</summary>
    internal static string Canonicalize(ShapeStreamOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var parts = new List<string>();

        void Add(string name, string value) => parts.Add(name + "=" + value);

        if (options.Url is { } url)
        {
            // Scheme, host, port and path only; the query string can carry credentials, so it is reduced like Params.
            string path, rawQuery;
            if (url.IsAbsoluteUri)
            {
                path = url.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
                rawQuery = url.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
            }
            else
            {
                var original = url.OriginalString.Split('#')[0];
                var q = original.IndexOf('?', StringComparison.Ordinal);
                path = StripUserInfo(q < 0 ? original : original[..q]);
                rawQuery = q < 0 ? string.Empty : original[(q + 1)..];
            }

            Add("url", Escape(path));
            if (rawQuery.Length > 0)
            {
                Add("urlQuery", List(ParseQuery(rawQuery)
                    .OrderBy(p => p.Name, StringComparer.Ordinal)
                    .ThenBy(p => p.Value, StringComparer.Ordinal)
                    .Select(p => ReducedEntry(p.Name, p.Value))
                    .ToList(), escape: false));
            }
        }

        if (options.Table is { } table)
        {
            Add("table", Escape(table));
        }

        if (options.Where is { } where)
        {
            Add("where", Escape(where));
        }

        if (options.WhereParams is { } whereParams)
        {
            Add("params", List(whereParams));
        }

        if (options.Columns is { } columns)
        {
            Add("columns", List(columns));
        }

        if (options.Replica != Replica.Default)
        {
            Add("replica", options.Replica.ToString());
        }

        if (options.Log != LogMode.Full)
        {
            Add("log", options.Log.ToString());
        }

        if (options.Params is { } query)
        {
            // Values never appear: fixed ones as a hash (a proxy may route on them, so they distinguish shapes),
            // credential names and dynamic values by name only.
            Add("query", List(query
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => p.Value.IsDynamic ? Escape(p.Key) + ":*" : ReducedEntry(p.Key, p.Value.ToString()))
                .ToList(), escape: false));
        }

        if (options.Headers is { } headers)
        {
            // Names only: header values may be credentials and must never end up in a key (or a prerender payload).
            Add("headers", List(headers.Keys
                .Select(k => k.ToLowerInvariant())
                .Order(StringComparer.Ordinal)
                .ToList()));
        }

        if (options.Offset is { } offset)
        {
            Add("offset", Escape(offset.Value));
        }

        if (options.Handle is { } handle)
        {
            Add("handle", Escape(handle));
        }

        if (!options.Live)
        {
            Add("live", "false");
        }

        if (options.LiveSse)
        {
            Add("sse", "true");
        }

        if (options.LiveRequestTimeout != TimeSpan.FromSeconds(45))
        {
            Add("liveTimeout", options.LiveRequestTimeout.Ticks.ToString(CultureInfo.InvariantCulture));
        }

        if (options.Backoff is { } backoff)
        {
            Add("backoff", string.Join(
                ',',
                backoff.InitialDelay.Ticks.ToString(CultureInfo.InvariantCulture),
                backoff.MaxDelay.Ticks.ToString(CultureInfo.InvariantCulture),
                backoff.Multiplier.ToString("R", CultureInfo.InvariantCulture),
                backoff.MaxRetries?.ToString(CultureInfo.InvariantCulture) ?? "-",
                backoff.OnFailedAttempt is null ? "-" : "cb"));
        }

        if (options.OnError is not null)
        {
            Add("onError", "1");
        }

        if (options.ColumnMapper is { } mapper)
        {
            Add("mapper", Escape(mapper.GetType().FullName ?? "?"));
        }

        if (options.Parsers is { } parsers)
        {
            Add("parsers", List(parsers.Keys.Order(StringComparer.Ordinal).ToList()));
        }

        if (options.Transformer is not null)
        {
            Add("transformer", "1");
        }

        if (options.SubsetMethod != SubsetMethod.Get)
        {
            Add("subset", options.SubsetMethod.ToString());
        }

        if (options.RuntimeVisibility is { } visibility)
        {
            Add("visibility", Escape(visibility.GetType().FullName ?? "?"));
        }

        if (!options.WarnOnHttp)
        {
            Add("warnOnHttp", "false");
        }

        return string.Join('&', parts);
    }

    private static void RejectDynamic(IReadOnlyDictionary<string, RequestValue>? values, string member)
    {
        if (values is null)
        {
            return;
        }

        foreach (var (name, value) in values)
        {
            if (value.IsDynamic)
            {
                throw new ArgumentException(
                    $"ShapeStreamOptions.{member}['{name}'] is a dynamic RequestValue. User-dependent LiveSet shapes accept only fixed values: " +
                    "per-scope credentials must not come from delegates (spec §9.3), and delegates compare by reference, so two builds of the same shape would not compare equal. " +
                    "Put the user's identity in Where/WhereParams; authenticate the server to Electric with a fixed value or an HttpClient handler.");
            }
        }
    }

    /// <summary>Query parameter names whose values are credentials (the list ElectricSql redacts in its logs).</summary>
    private static readonly FrozenSet<string> SecretParameters =
        new[] { "secret", "api_secret", "token", "access_token", "api_key", "password" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary><c>name:!</c> for a credential name (value omitted), otherwise <c>name:#</c> plus a truncated SHA-256 of the value.</summary>
    private static string ReducedEntry(string name, string value) =>
        Escape(name) + (SecretParameters.Contains(name) ? ":!" : ":#" + Hash(value));

    private static string Hash(string value)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        byte[]? rented = null;
        var utf8 = maxBytes <= 256
            ? stackalloc byte[256]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var written = Encoding.UTF8.GetBytes(value, utf8);
            SHA256.HashData(utf8[..written], hash);
            return Convert.ToHexStringLower(hash[..12]);
        }
        finally
        {
            if (rented is not null)
            {
                // Query values can be sensitive: don't leave them in the shared pool.
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    private static List<(string Name, string Value)> ParseQuery(string query)
    {
        var results = new List<(string Name, string Value)>();
        var raw = query.AsSpan();
        foreach (var range in raw.Split('&'))
        {
            var part = raw[range];
            if (part.IsEmpty)
            {
                continue;
            }

            var eq = part.IndexOf('=');
            var name = Uri.UnescapeDataString((eq < 0 ? part : part[..eq]).ToString().Replace('+', ' '));
            var value = eq < 0 ? string.Empty : Uri.UnescapeDataString(part[(eq + 1)..].ToString().Replace('+', ' '));
            results.Add((name, value));
        }

        return results;
    }

    // EscapeDataString escapes every reserved character, including '&', '=', ',', '[', ']', ':' and '*'.
    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static string List(IReadOnlyList<string> values, bool escape = true)
    {
        var sb = new StringBuilder("[");
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(escape ? Escape(values[i]) : values[i]);
        }

        return sb.Append(']').ToString();
    }
}
