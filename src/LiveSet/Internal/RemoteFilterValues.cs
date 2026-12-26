using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LiveSet;

/// <summary>How the connectors that filter in Postgres write a filter's values.</summary>
internal static class RemoteFilterValues
{
    /// <summary>
    /// Writes an enum the way the row's JSON contract reads that column. A contract that maps the enum to a name (for
    /// example with <c>JsonStringEnumConverter</c>) means the column holds names, so the filter must send the name;
    /// sending the number matches nothing on a text column and is an error on a Postgres enum.
    /// </summary>
    public static bool TryFormatEnum(JsonTypeInfo contract, string jsonName, Enum value, out string text, out bool isName)
    {
        text = string.Empty;
        isName = false;
        try
        {
            var options = contract.Options;
            foreach (var property in contract.Properties)
            {
                if (property.CustomConverter is { } converter && string.Equals(property.Name, jsonName, StringComparison.Ordinal))
                {
                    options = new JsonSerializerOptions(options);
                    options.Converters.Insert(0, converter);
                    break;
                }
            }

            var json = JsonSerializer.SerializeToElement(value, options.GetTypeInfo(value.GetType()));
            isName = json.ValueKind == JsonValueKind.String;
            text = isName ? json.GetString()! : json.GetRawText();
            return isName || json.ValueKind == JsonValueKind.Number;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException)
        {
            // The contract has no metadata for this enum type.
            return false;
        }
    }

    /// <summary>Text for which this is false can fold case or compare by culture differently in Postgres and .NET.</summary>
    public static bool IsPrintableAscii(string value) => !value.AsSpan().ContainsAnyExceptInRange(' ', '~');
}
