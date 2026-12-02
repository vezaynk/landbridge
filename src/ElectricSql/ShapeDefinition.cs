using System.Text.Json.Serialization.Metadata;

namespace ElectricSql;

/// <summary>
/// Pairs a <see cref="ShapeStreamOptions"/> with its row type <typeparamref name="TRow"/> (and an optional
/// <see cref="JsonTypeInfo{T}"/> override) so call sites in C# and Blazor infer <typeparamref name="TRow"/> from a single value.
/// </summary>
/// <typeparam name="TRow">The materialized row type.</typeparam>
public readonly record struct ShapeDefinition<TRow>
{
    /// <summary>
    /// Creates a typed shape definition. When <paramref name="typeInfo"/> is <see langword="null"/>, the client resolves
    /// it from <see cref="ElectricClientOptions.TypeInfoResolver"/>.
    /// </summary>
    public ShapeDefinition(ShapeStreamOptions options, JsonTypeInfo<TRow>? typeInfo = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        TypeInfo = typeInfo;
    }

    /// <summary>Creates a typed shape definition for a root table.</summary>
    public ShapeDefinition(string table, JsonTypeInfo<TRow>? typeInfo = null)
        : this(new ShapeStreamOptions { Table = table }, typeInfo)
    {
        ArgumentException.ThrowIfNullOrEmpty(table);
    }

    /// <summary>The underlying stream options.</summary>
    public ShapeStreamOptions Options { get; }

    /// <summary>
    /// Explicit JSON contract for <typeparamref name="TRow"/>, or <see langword="null"/> to resolve from
    /// <see cref="ElectricClientOptions.TypeInfoResolver"/>.
    /// </summary>
    public JsonTypeInfo<TRow>? TypeInfo { get; }
}

/// <summary>Factory helpers for <see cref="ShapeDefinition{TRow}"/>.</summary>
public static class ShapeDefinition
{
    /// <summary>Creates a typed shape definition from <paramref name="options"/>.</summary>
    public static ShapeDefinition<TRow> Create<TRow>(ShapeStreamOptions options, JsonTypeInfo<TRow>? typeInfo = null) =>
        new(options, typeInfo);

    /// <summary>Creates a typed shape definition for <paramref name="table"/> with optional filter parameters.</summary>
    public static ShapeDefinition<TRow> ForTable<TRow>(
        string table,
        string? where = null,
        IReadOnlyList<string>? whereParams = null,
        JsonTypeInfo<TRow>? typeInfo = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(table);
        return new(new ShapeStreamOptions { Table = table, Where = where, WhereParams = whereParams }, typeInfo);
    }
}
