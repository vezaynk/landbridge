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
