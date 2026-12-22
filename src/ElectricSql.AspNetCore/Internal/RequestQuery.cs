using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ElectricSql.AspNetCore.Internal;

/// <summary>
/// The browser's query string with ordinal (case-sensitive) keys and every occurrence kept. ASP.NET Core's
/// <c>Request.Query</c> is case-insensitive, which would let <c>Table</c> stand in for <c>table</c>.
/// </summary>
internal sealed class RequestQuery
{
    /// <summary>Electric protocol positions the browser may send. <c>log</c> is part of the definition, <c>secret</c> is never forwarded.</summary>
    public static readonly string[] ProtocolParameters =
    [
        "offset", "handle", "live", "live_sse", "experimental_live_sse", "cursor", "expired_handle", "cache-buster",
    ];

    private static readonly FrozenSet<string> BooleanParameters =
        new[] { "live", "live_sse", "experimental_live_sse" }.ToFrozenSet(StringComparer.Ordinal);

    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);

    private RequestQuery()
    {
    }

    public IEnumerable<string> Keys => _values.Keys;

    /// <summary>
    /// True when a key or value had a malformed percent-escape (<c>%zz</c>, a trailing <c>%</c>) or decoded to invalid
    /// UTF-8. The request is answered 400 before anything else reads the query.
    /// </summary>
    public bool HasMalformedEscape { get; private set; }

    public static RequestQuery Parse(string? queryString)
    {
        var query = new RequestQuery();
        var raw = (queryString ?? string.Empty).AsSpan().TrimStart('?');
        foreach (var range in raw.Split('&'))
        {
            var part = raw[range];
            if (part.IsEmpty)
            {
                continue;
            }

            var eq = part.IndexOf('=');
            if (!TryUnescape(eq < 0 ? part : part[..eq], out var key)
                || !TryUnescape(eq < 0 ? ReadOnlySpan<char>.Empty : part[(eq + 1)..], out var value))
            {
                query.HasMalformedEscape = true;
                continue;
            }

            if (!query._values.TryGetValue(key, out var list))
            {
                query._values[key] = list = [];
            }

            list.Add(value);
        }

        return query;
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Form-style unescape (<c>+</c> is a space) that rejects what <c>Uri.UnescapeDataString</c> would silently
    /// pass through: a <c>%</c> not followed by two hex digits, and escapes that aren't valid UTF-8.
    /// </summary>
    private static bool TryUnescape(ReadOnlySpan<char> text, out string value)
    {
        if (!text.Contains('%'))
        {
            value = text.Contains('+') ? text.ToString().Replace('+', ' ') : text.ToString();
            return true;
        }

        var bytes = new List<byte>(text.Length);
        Span<byte> utf8 = stackalloc byte[4];
        Span<char> single = stackalloc char[1];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '%')
            {
                if (i + 2 >= text.Length
                    || !byte.TryParse(text.Slice(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b))
                {
                    value = "";
                    return false;
                }

                bytes.Add(b);
                i += 2;
            }
            else if (i + 1 < text.Length && char.IsSurrogatePair(c, text[i + 1]))
            {
                var n = System.Text.Encoding.UTF8.GetBytes(text.Slice(i, 2), utf8);
                bytes.AddRange(utf8[..n]);
                i++;
            }
            else
            {
                single[0] = c == '+' ? ' ' : c;
                var n = System.Text.Encoding.UTF8.GetBytes(single, utf8);
                bytes.AddRange(utf8[..n]);
            }
        }

        try
        {
            value = StrictUtf8.GetString(CollectionsMarshal.AsSpan(bytes));
            return true;
        }
        catch (System.Text.DecoderFallbackException)
        {
            value = "";
            return false;
        }
    }

    public bool Contains(string key) => _values.ContainsKey(key);

    /// <summary>The single value of <paramref name="key"/>; <see langword="false"/> when absent or repeated.</summary>
    public bool TryGetSingle(string key, out string value, out bool repeated)
    {
        if (_values.TryGetValue(key, out var list))
        {
            repeated = list.Count > 1;
            value = list[0];
            return !repeated;
        }

        repeated = false;
        value = "";
        return false;
    }

    public string? GetSingleOrNull(string key) => TryGetSingle(key, out var value, out _) ? value : null;

    public bool IsTrue(string key) => GetSingleOrNull(key) == "true";

    /// <summary>Copies valid protocol parameters into <paramref name="target"/>; returns the first problem, or <see langword="null"/>.</summary>
    public string? CopyProtocolParameters(SortedDictionary<string, string> target, int maxLength)
    {
        foreach (var key in ProtocolParameters)
        {
            if (!_values.ContainsKey(key))
            {
                continue;
            }

            if (!TryGetSingle(key, out var value, out _))
            {
                return $"'{key}' is repeated.";
            }

            if (value.Length > maxLength)
            {
                return $"'{key}' is too long.";
            }

            if (key == "offset" && !IsValidOffset(value))
            {
                return "'offset' must be -1, now or <number>_<number|inf>.";
            }

            if (BooleanParameters.Contains(key) && value is not ("true" or "false"))
            {
                return $"'{key}' must be true or false.";
            }

            target[key] = value;
        }

        return null;
    }

    private static bool IsValidOffset(string value)
    {
        if (value is "-1" or "now")
        {
            return true;
        }

        var underscore = value.IndexOf('_', StringComparison.Ordinal);
        return underscore > 0 && underscore < value.Length - 1
            && value.AsSpan(0, underscore).ContainsOnlyDigits()
            && (value.AsSpan(underscore + 1).ContainsOnlyDigits() || value.AsSpan(underscore + 1).SequenceEqual("inf"));
    }

    /// <summary>The <c>subset__*</c> parameters present.</summary>
    public IEnumerable<string> SubsetKeys => _values.Keys.Where(k => k.StartsWith("subset__", StringComparison.Ordinal));
}

internal static class SpanDigits
{
    public static bool ContainsOnlyDigits(this ReadOnlySpan<char> span) =>
        span.Length > 0 && !span.ContainsAnyExceptInRange('0', '9');
}

/// <summary>A validation failure: 400 for a malformed value, 403 for something the policy doesn't allow, 405 for a disallowed method.</summary>
internal readonly record struct ProxyRejection(int Status, string Type, string Title);

/// <summary>Validates browser subset snapshot parameters (GET) and bodies (POST) against an <see cref="ElectricSubsetPolicy"/>.</summary>
internal static class SubsetValidator
{
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 32 };

    private static readonly string[] BodyFields = ["where", "params", "limit", "offset", "order_by", "where_expr", "order_by_expr"];

    public static ProxyRejection NotAllowed => new(403, "subsets-not-allowed", "This shape does not allow subset snapshots.");

    /// <summary>Checks GET <c>subset__*</c> parameters and copies them to <paramref name="target"/>.</summary>
    public static ProxyRejection? ValidateQuery(RequestQuery query, ElectricSubsetPolicy policy, SortedDictionary<string, string> target)
    {
        var keys = query.SubsetKeys.ToList();
        if (keys.Count == 0)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!query.TryGetSingle(key, out var value, out _))
            {
                return BadRequest($"'{key}' is repeated.");
            }

            var field = key["subset__".Length..];
            if (!BodyFields.Contains(field))
            {
                return BadRequest($"'{key}' is not a subset parameter.");
            }

            values[field] = value;
        }

        if (Validate(values.Keys, policy) is { } denied)
        {
            return denied;
        }

        foreach (var (field, value) in values)
        {
            if (value.Length > policy.MaxExpressionLength)
            {
                return BadRequest($"'subset__{field}' is too long.");
            }

            if (field is "limit" or "offset")
            {
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                {
                    return BadRequest($"'subset__{field}' must be an integer.");
                }

                if (CheckRange(field, number, policy) is { } outOfRange)
                {
                    return outOfRange;
                }
            }
            else if (field is "params" or "where_expr" or "order_by_expr")
            {
                if (CheckJson(field, value) is { } invalid)
                {
                    return invalid;
                }
            }
        }

        foreach (var (field, value) in values)
        {
            target["subset__" + field] = value;
        }

        return null;
    }

    /// <summary>Validates a POST body and re-serializes it with only the known fields.</summary>
    public static async ValueTask<(byte[]? Body, ProxyRejection? Rejection)> ValidateBodyAsync(Stream body, string? contentType, ElectricSubsetPolicy policy, CancellationToken ct)
    {
        if (contentType is null || !contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return (null, new ProxyRejection(415, "unsupported-media-type", "Subset bodies must be application/json."));
        }

        var limit = (long)policy.MaxExpressionLength * 4;
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return (null, new ProxyRejection(413, "body-too-large", "The subset body is too large."));
            }

            buffer.Write(chunk, 0, read);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(buffer.ToArray(), JsonOptions);
        }
        catch (JsonException)
        {
            return (null, BadRequest("The subset body is not valid JSON."));
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, BadRequest("The subset body must be a JSON object."));
            }

            var fields = new List<string>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!BodyFields.Contains(property.Name) || fields.Contains(property.Name))
                {
                    return (null, BadRequest($"'{property.Name}' is not a subset field."));
                }

                fields.Add(property.Name);
            }

            if (Validate(fields, policy) is { } denied)
            {
                return (null, denied);
            }

            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (CheckBodyField(property, policy) is { } invalid)
                    {
                        return (null, invalid);
                    }

                    property.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            return (output.ToArray(), null);
        }
    }

    private static ProxyRejection? CheckBodyField(JsonProperty property, ElectricSubsetPolicy policy)
    {
        var value = property.Value;
        switch (property.Name)
        {
            case "limit" or "offset":
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
                    ? CheckRange(property.Name, number, policy)
                    : BadRequest($"'{property.Name}' must be an integer.");
            case "where" or "order_by":
                return value.ValueKind != JsonValueKind.String
                    ? BadRequest($"'{property.Name}' must be a string.")
                    : value.GetString()!.Length > policy.MaxExpressionLength ? BadRequest($"'{property.Name}' is too long.") : null;
            case "params":
                return CheckParams(value);
            default:
                return value.GetRawText().Length > policy.MaxExpressionLength ? BadRequest($"'{property.Name}' is too long.") : null;
        }
    }

    /// <summary>Policy checks on which fields are present (403) and that a limit is given (400).</summary>
    private static ProxyRejection? Validate(IEnumerable<string> fields, ElectricSubsetPolicy policy)
    {
        var present = fields.ToHashSet(StringComparer.Ordinal);
        if (!policy.AllowWhere && (present.Contains("where") || present.Contains("where_expr") || present.Contains("params")))
        {
            return new ProxyRejection(403, "subset-where-not-allowed", "This shape does not allow subset filters.");
        }

        if (!policy.AllowOrderBy && (present.Contains("order_by") || present.Contains("order_by_expr")))
        {
            return new ProxyRejection(403, "subset-order-by-not-allowed", "This shape does not allow subset ordering.");
        }

        return present.Contains("limit")
            ? null
            : BadRequest($"Subset snapshots must set a limit between 1 and {policy.MaxLimit.ToString(CultureInfo.InvariantCulture)}.");
    }

    private static ProxyRejection? CheckRange(string field, int value, ElectricSubsetPolicy policy) => field switch
    {
        "limit" when value < 1 || value > policy.MaxLimit => BadRequest($"The subset limit must be between 1 and {policy.MaxLimit}."),
        "offset" when value < 0 || value > policy.MaxOffset => BadRequest($"The subset offset must be between 0 and {policy.MaxOffset}."),
        _ => null,
    };

    private static ProxyRejection? CheckJson(string field, string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value, JsonOptions);
            return field == "params" ? CheckParams(document.RootElement) : null;
        }
        catch (JsonException)
        {
            return BadRequest($"'subset__{field}' is not valid JSON.");
        }
    }

    private static ProxyRejection? CheckParams(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return BadRequest("Subset params must be an object of strings.");
        }

        foreach (var property in value.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                return BadRequest("Subset params must be an object of strings.");
            }
        }

        return null;
    }

    private static ProxyRejection BadRequest(string title) => new(400, "invalid-subset", title);
}
