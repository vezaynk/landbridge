using System.Text.Json;

namespace ElectricSql;

/// <summary>Type information for one column, from the <c>electric-schema</c> response header.</summary>
public sealed record ColumnInfo
{
    /// <summary>The Postgres type name, for example <c>int8</c> or <c>timestamptz</c>.</summary>
    public required string Type { get; init; }

    /// <summary>Array dimensions; 0 for non-array columns.</summary>
    public int Dimensions { get; init; }

    /// <summary>True when the column has a <c>NOT NULL</c> constraint.</summary>
    public bool NotNull { get; init; }

    /// <summary>Length limit for <c>varchar</c>.</summary>
    public int? MaxLength { get; init; }

    /// <summary>Length for <c>bpchar</c> and <c>bit</c>.</summary>
    public int? Length { get; init; }

    /// <summary>Precision for numeric, time and interval types.</summary>
    public int? Precision { get; init; }

    /// <summary>Scale for <c>numeric</c>.</summary>
    public int? Scale { get; init; }

    /// <summary>Interval fields, for example <c>DAY TO SECOND</c>.</summary>
    public string? Fields { get; init; }
}

/// <summary>Parses the <c>electric-schema</c> header.</summary>
internal static class ShapeSchema
{
    public static IReadOnlyDictionary<string, ColumnInfo> Parse(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ElectricParseException("The electric-schema response header is not JSON.", null, ex);
        }

        using var _ = doc;
        var result = new Dictionary<string, ColumnInfo>(StringComparer.Ordinal);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var column in doc.RootElement.EnumerateObject())
        {
            var c = column.Value;
            if (c.ValueKind != JsonValueKind.Object || !c.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            result[column.Name] = new ColumnInfo
            {
                Type = type.GetString()!,
                Dimensions = GetInt(c, "dims") ?? 0,
                NotNull = c.TryGetProperty("not_null", out var nn) && nn.ValueKind == JsonValueKind.True,
                MaxLength = GetInt(c, "max_length"),
                Length = GetInt(c, "length"),
                Precision = GetInt(c, "precision"),
                Scale = GetInt(c, "scale"),
                Fields = c.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null,
            };
        }

        return result;
    }

    private static int? GetInt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : null;
}
