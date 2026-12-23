using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LiveSet.ElectricSql;

/// <summary>
/// Writes an enum filter value the way the row's JSON contract reads that column. A contract that maps the enum to a
/// name (for example with <c>JsonStringEnumConverter</c>) means the column holds names, so the filter must send the name;
/// sending the number matches nothing on a text column and is an error on a Postgres enum.
/// </summary>
internal sealed class ElectricEnumFormatter(JsonTypeInfo rowContract, Func<string, string> toJsonName)
{
    public bool TryFormat(string column, Enum value, out string formatted, out bool isName)
    {
        formatted = string.Empty;
        isName = false;
        try
        {
            var options = rowContract.Options;
            var jsonName = toJsonName(column);
            foreach (var property in rowContract.Properties)
            {
                if (property.CustomConverter is { } converter && string.Equals(property.Name, jsonName, StringComparison.Ordinal))
                {
                    options = new JsonSerializerOptions(options);
                    options.Converters.Insert(0, converter);
                    break;
                }
            }

            var element = JsonSerializer.SerializeToElement(value, options.GetTypeInfo(value.GetType()));
            isName = element.ValueKind == JsonValueKind.String;
            formatted = isName ? element.GetString()! : element.GetRawText();
            return element.ValueKind is JsonValueKind.String or JsonValueKind.Number;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException)
        {
            // The contract has no metadata for this enum type: fall back to its number.
            return false;
        }
    }
}
