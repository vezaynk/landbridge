using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LiveSet.Blazor.Internal;

/// <summary>
/// Reads and writes <see cref="LiveSeed{TRow}"/> as UTF-8 JSON with rows serialized through the app's
/// <see cref="JsonTypeInfo{T}"/> (no reflection; trim and AOT safe). Format:
/// <c>{"v":1,"source":"…","token":"…"|null,"rows":[{"id":"…","row":{…}}, …]}</c>.
/// </summary>
internal static class LiveSeedSerializer
{
    private const int FormatVersion = 1;

    public static byte[] Serialize<TRow>(LiveSeed<TRow> seed, JsonTypeInfo<TRow> typeInfo)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", FormatVersion);
            writer.WriteString("source", seed.SourceKey);
            if (seed.ResumeToken is null)
            {
                writer.WriteNull("token");
            }
            else
            {
                writer.WriteString("token", seed.ResumeToken);
            }

            writer.WriteStartArray("rows");
            foreach (var row in seed.Rows)
            {
                writer.WriteStartObject();
                writer.WriteString("id", row.SourceRowKey);
                writer.WritePropertyName("row");
                JsonSerializer.Serialize(writer, row.Row, typeInfo);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Returns the seed, or <see langword="null"/> for an unknown format version.</summary>
    /// <exception cref="JsonException">The payload is malformed.</exception>
    public static LiveSeed<TRow>? Deserialize<TRow>(ReadOnlySpan<byte> utf8, JsonTypeInfo<TRow> typeInfo)
    {
        var reader = new Utf8JsonReader(utf8);
        if (Read(ref reader) == JsonTokenType.String)
        {
            // Persisted through PersistentComponentState's JSON API as a string; unwrap it.
            return Deserialize(System.Text.Encoding.UTF8.GetBytes(reader.GetString()!), typeInfo);
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected an object in a LiveSet seed.");
        }

        int? version = null;
        string? source = null;
        string? token = null;
        List<LiveSeedRow<TRow>>? rows = null;
        while (Read(ref reader) != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            Read(ref reader);
            switch (name)
            {
                case "v":
                    version = reader.GetInt32();
                    break;
                case "source":
                    source = reader.GetString();
                    break;
                case "token":
                    token = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                    break;
                case "rows":
                    rows = ReadRows(ref reader, typeInfo);
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (version != FormatVersion)
        {
            return null;
        }

        if (source is null || rows is null)
        {
            throw new JsonException("A LiveSet seed needs 'source' and 'rows'.");
        }

        return new LiveSeed<TRow>(source, token, rows);
    }

    private static List<LiveSeedRow<TRow>> ReadRows<TRow>(ref Utf8JsonReader reader, JsonTypeInfo<TRow> typeInfo)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("'rows' must be an array.");
        }

        var rows = new List<LiveSeedRow<TRow>>();
        while (Read(ref reader) != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException("A seed row must be an object.");
            }

            string? id = null;
            TRow? row = default;
            var hasRow = false;
            while (Read(ref reader) != JsonTokenType.EndObject)
            {
                var name = reader.GetString();
                Read(ref reader);
                switch (name)
                {
                    case "id":
                        id = reader.GetString();
                        break;
                    case "row":
                        row = JsonSerializer.Deserialize(ref reader, typeInfo);
                        hasRow = row is not null;
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (id is null || !hasRow)
            {
                throw new JsonException("A seed row needs 'id' and a non-null 'row'.");
            }

            rows.Add(new LiveSeedRow<TRow>(id, row!));
        }

        return rows;
    }

    private static JsonTokenType Read(ref Utf8JsonReader reader) =>
        reader.Read() ? reader.TokenType : throw new JsonException("Unexpected end of a LiveSet seed.");
}
