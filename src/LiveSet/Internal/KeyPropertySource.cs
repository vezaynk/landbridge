using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.RegularExpressions;

namespace LiveSet;

/// <summary>
/// Which property a table's key selector reads, from its source text as the compiler passes it on. Unlike an expression
/// tree, this leaves the selector itself compiled: it runs for every row, and WebAssembly and Native AOT interpret trees.
/// </summary>
internal static partial class KeyPropertySource
{
    public static PropertyInfo? Find(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type rowType,
        PropertyInfo[] properties,
        Type keyType,
        string? keySource) =>
        keySource is not null && PropertyOfParameter().Match(keySource) is { Success: true } match
            ? Array.Find(properties, p => p.PropertyType == keyType && p.Name == match.Groups["property"].Value && IsStored(rowType, p))
            : null;

    private const string NameTheProperty = "write AddTable's key as r => r.Id, or name it with KeyColumn(r => r.Id)";

    /// <summary>Why the source can't look rows up by key, for a table without <c>EqualityKeyColumn</c>.</summary>
    public static string WhyNoLookup(Type keyType) =>
        IsFloatingPoint(keyType)
            ? $"the source may compare {keyType.Name} keys differently than .NET, so every row is loaded"
            : $"the key's property isn't known, so every row is loaded: {NameTheProperty}";

    /// <summary>Why the source can't put equal rows in a fixed order, for a table without <c>KeyColumn</c>.</summary>
    /// <param name="keyType">The type of the table's key.</param>
    /// <param name="isPropertyKnown">Whether the table has an <c>EqualityKeyColumn</c>.</param>
    public static string WhyNoOrder(Type keyType, bool isPropertyKnown)
    {
        if (!LiveSubsetTranslator.IsPushableOrderType(keyType, trustSourceOrdering: true))
        {
            return $"the source needs the key to put equal rows in a fixed order, and may order {keyType.Name} keys differently than .NET. Every match is loaded and cut in memory";
        }

        return isPropertyKnown
            ? $"the source may order {keyType.Name} keys differently than .NET: set TrustSourceOrdering if its order will do"
            : $"the source needs the key's property to put equal rows in a fixed order: {NameTheProperty}";
    }

    public static bool IsFloatingPoint(Type keyType) =>
        (Nullable.GetUnderlyingType(keyType) ?? keyType) is var type && (type == typeof(float) || type == typeof(double));

    /// <summary>Whether a row is given the value, rather than computing it from others: then the source has no column for it.</summary>
    private static bool IsStored([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type rowType, PropertyInfo property) =>
        property.CanWrite
        || Array.Exists(rowType.GetConstructors(), c => Array.Exists(
            c.GetParameters(),
            p => p.ParameterType == property.PropertyType && string.Equals(p.Name, property.Name, StringComparison.OrdinalIgnoreCase)));

    // r => r.Id, with or without "static", parentheses, a parameter type and "!".
    [GeneratedRegex(
        """^\s*(static\s+)?(\(\s*([^()=]+\s)?\s*(?<row>@?\w+)\s*\)|(?<row>@?\w+))\s*=>\s*\k<row>\s*!?\s*\.\s*@?(?<property>\w+)\s*!?\s*$""",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex PropertyOfParameter();
}
