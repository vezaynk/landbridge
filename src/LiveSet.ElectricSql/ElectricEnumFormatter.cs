using System.Text.Json.Serialization.Metadata;

namespace LiveSet.ElectricSql;

/// <summary><see cref="RemoteFilterValues.TryFormatEnum"/> for the columns of one row type.</summary>
internal sealed class ElectricEnumFormatter(JsonTypeInfo rowContract, Func<string, string> toJsonName)
{
    public bool TryFormat(string column, Enum value, out string formatted, out bool isName) =>
        RemoteFilterValues.TryFormatEnum(rowContract, toJsonName(column), value, out formatted, out isName);
}
