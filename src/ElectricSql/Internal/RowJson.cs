using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace ElectricSql.Internal;

internal static class RowJson
{
    /// <summary>
    /// The JSON of <paramref name="existing"/> with the columns of a partial update written over it, or
    /// <paramref name="delta"/> itself when the row isn't written as an object.
    /// </summary>
    public static JsonObject Merge<TRow>(TRow existing, JsonObject delta, JsonTypeInfo<TRow> typeInfo)
    {
        if (JsonSerializer.SerializeToNode(existing, typeInfo) is not JsonObject merged)
        {
            return delta;
        }

        foreach (var (column, value) in delta)
        {
            merged[column] = value?.DeepClone();
        }

        return merged;
    }
}
