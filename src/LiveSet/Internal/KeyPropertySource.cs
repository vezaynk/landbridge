using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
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

    /// <summary>The properties of a key written as <c>r => (r.A, r.B)</c>, in that order. Empty for any other form.</summary>
    public static PropertyInfo[] FindParts(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type rowType,
        PropertyInfo[] properties,
        Type keyType,
        string? keySource)
    {
        // The eighth element of a longer tuple is another tuple.
        if (!IsTuple(keyType) || keyType.GenericTypeArguments is not { Length: > 1 and < 8 } types
            || keySource is null || PropertiesOfParameter().Match(keySource) is not { Success: true } match)
        {
            return [];
        }

        var names = match.Groups["property"].Captures;
        if (names.Count != types.Length)
        {
            return [];
        }

        var parts = new PropertyInfo[types.Length];
        for (var i = 0; i < types.Length; i++)
        {
            if (Array.Find(properties, p => p.PropertyType == types[i] && p.Name == names[i].Value && IsStored(rowType, p)) is not { } property)
            {
                return [];
            }

            parts[i] = property;
        }

        return parts;
    }

    public static bool IsTuple(Type keyType) => keyType.IsValueType && typeof(ITuple).IsAssignableFrom(keyType);

    private static Type[] PartTypes(Type keyType) => IsTuple(keyType) ? keyType.GenericTypeArguments : [keyType];

    private const string NameTheParts = "write AddTable's key as r => (r.A, r.B), with properties that are columns";
    private const string NameTheProperty = "write AddTable's key as r => r.Id, or name it with KeyColumn(r => r.Id)";

    /// <summary>Why the source can't look rows up by key, for a table without <c>EqualityKeyColumns</c>.</summary>
    public static string WhyNoLookup(Type keyType) =>
        Array.Find(PartTypes(keyType), IsFloatingPoint) is { } type
            ? $"the source may compare {type.Name} keys differently than .NET, so every row is loaded"
            : $"the key's {(IsTuple(keyType) ? "properties aren't" : "property isn't")} known, so every row is loaded: {(IsTuple(keyType) ? NameTheParts : NameTheProperty)}";

    /// <summary>Why a join to a table loads all of it.</summary>
    /// <param name="keyType">The type of the table's key.</param>
    /// <param name="isPropertyKnown">Whether the key's columns are known.</param>
    public static string WhyNoList(Type keyType, bool isPropertyKnown) =>
        isPropertyKnown ? "a source can't be asked for a list of keys of several columns, so every row is loaded" : WhyNoLookup(keyType);

    /// <summary>Why the source can't put equal rows in a fixed order, for a table without <c>KeyColumns</c>.</summary>
    /// <param name="keyType">The type of the table's key.</param>
    /// <param name="isPropertyKnown">Whether the table has <c>EqualityKeyColumns</c>.</param>
    public static string WhyNoOrder(Type keyType, bool isPropertyKnown)
    {
        var types = PartTypes(keyType);
        if (Array.Find(types, static t => !LiveSubsetTranslator.IsPushableOrderType(t, trustSourceOrdering: true)) is { } type)
        {
            return $"the source needs the key to put equal rows in a fixed order, and may order {type.Name} keys differently than .NET. Every match is loaded and cut in memory";
        }

        return isPropertyKnown
            ? $"the source may order {(Array.Find(types, static t => !LiveSubsetTranslator.IsPushableOrderType(t)) ?? keyType).Name} keys differently than .NET: set TrustSourceOrdering if its order will do"
            : IsTuple(keyType)
                ? $"the source needs the key's properties to put equal rows in a fixed order: {NameTheParts}"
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

    // r => (r.A, r.B), where each part may be named: (A: r.A, B: r.B).
    [GeneratedRegex(
        """^\s*(static\s+)?(\(\s*([^()=]+\s)?\s*(?<row>@?\w+)\s*\)|(?<row>@?\w+))\s*=>\s*\(\s*(@?\w+\s*:\s*)?\k<row>\s*!?\s*\.\s*@?(?<property>\w+)\s*!?\s*(,\s*(@?\w+\s*:\s*)?\k<row>\s*!?\s*\.\s*@?(?<property>\w+)\s*!?\s*)+\)\s*$""",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex PropertiesOfParameter();
}
