using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using ElectricSql;
using LiveSet.Sharing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.ElectricSql;

/// <summary>Registers Electric-backed LiveSet tables (spec §9.4).</summary>
public static class ElectricLiveSetExtensions
{
    /// <summary>
    /// Syncs the table from a fixed shape. Per scope by default; with <c>Shared()</c>, one pooled collection for the
    /// process. Resolves <see cref="IElectricClient"/> (and <see cref="TimeProvider"/>, if registered); equal shapes share
    /// one stream through the client's shape cache either way.
    /// </summary>
    /// <example><code>t.Shape(ShapeDefinition.ForTable("projects", typeInfo: AppJson.Default.Project))</code></example>
    public static LiveTableBuilder<TRow, TKey> Shape<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder, ShapeDefinition<TRow> shape)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (shape.Options is null)
        {
            throw new ArgumentException("The shape definition has no options.", nameof(shape));
        }

        var keySelector = builder.Options.KeySelector;
        return builder.Source(sp => new ElectricLiveSourceFactory<TRow, TKey>(
            sp.GetRequiredService<IElectricClient>(), keySelector, shape, sp.GetService<TimeProvider>()));
    }

    /// <summary>
    /// Syncs the table from a shape computed from the user (spec §9.3): each distinct shape is one collection per scope,
    /// or, with <c>Shared()</c>, one pooled collection shared by every scope whose user maps to an equal shape. Put the user's identity in <c>Where</c>/<c>WhereParams</c>
    /// (for lists, <c>= ANY($n)</c> with <see cref="PgArray.Literal(IEnumerable{string?})"/>). Dynamic
    /// <see cref="RequestValue"/>s are rejected when the factory runs.
    /// </summary>
    /// <example><code>t.Shape(user => ShapeDefinition.ForTable("todos", "owner_id = $1", [user.FindFirstValue("sub")!], AppJson.Default.Todo))</code></example>
    public static LiveTableBuilder<TRow, TKey> Shape<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        Func<ClaimsPrincipal, ShapeDefinition<TRow>> shapeFactory)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(shapeFactory);
        var keySelector = builder.Options.KeySelector;
        return builder.Source(sp => new ElectricLiveSourceFactory<TRow, TKey>(
            sp.GetRequiredService<IElectricClient>(), keySelector, shapeFactory, sp.GetService<TimeProvider>()));
    }

    /// <summary>
    /// Registers a table that <paramref name="configure"/> binds to an Electric shape with one of the
    /// <c>Shape(...)</c> overloads. Same as <see cref="LiveSetBuilder.AddTable{TRow, TKey}"/>.
    /// </summary>
    public static LiveSetBuilder AddElectricTable<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TRow, TKey>(
        this LiveSetBuilder builder,
        Func<TRow, TKey> keySelector,
        Action<LiveTableBuilder<TRow, TKey>> configure)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddTable(keySelector, configure);
    }

    /// <summary>Leases the pooled collection for <paramref name="shape"/> of a shared table (spec §4.2). Dispose the lease.</summary>
    public static ILiveCollectionLease<TRow, TKey> Acquire<TRow, TKey>(this ILiveCollectionSource<TRow, TKey> source, ShapeDefinition<TRow> shape)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Acquire(ElectricSourceKey.For<TRow, TKey>(shape));
    }
}
