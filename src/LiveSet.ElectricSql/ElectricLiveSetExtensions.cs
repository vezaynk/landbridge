using System.Diagnostics.CodeAnalysis;
using ElectricSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace LiveSet.ElectricSql;

/// <summary>Registers Electric-backed LiveSet tables (spec §9.4) and WebAssembly browser visibility pausing.</summary>
public static class ElectricLiveSetExtensions
{
    /// <summary>
    /// Syncs the table from a fixed shape. Each scope's table holds its own rows; the <see cref="IElectricClient"/> shares
    /// one stream and one materialized shape between every scope that reads it. Resolves <see cref="IElectricClient"/>
    /// (and <see cref="TimeProvider"/>, if registered) from the scope.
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
        if (shape.TypeInfo is not null && builder.Options.RowTypeInfo is null)
        {
            builder.JsonContract(shape.TypeInfo);
        }

        return builder.Source(sp => new ElectricLiveSourceFactory<TRow, TKey>(
            sp.GetRequiredService<IElectricClient>(),
            keySelector,
            shape,
            sp.GetService<TimeProvider>(),
            builder.Options.SyncMode));
    }

    /// <summary>
    /// Syncs the table from a shape computed from the context (spec §9.3). Scopes whose contexts map to equal shapes share
    /// one stream through the client's shape cache. Put the partition in <c>Where</c>/<c>WhereParams</c>
    /// (for lists, <c>= ANY($n)</c> with <see cref="PgArray.Literal(IEnumerable{string?})"/>). Dynamic
    /// <see cref="RequestValue"/>s are rejected when the factory runs.
    /// </summary>
    /// <example><code>t.Shape(context =&gt; ShapeDefinition.ForTable("todos", "owner_id = $1", [context.User.FindFirstValue("sub")!], AppJson.Default.Todo))</code></example>
    public static LiveTableBuilder<TRow, TKey> Shape<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        Func<LiveContext, ShapeDefinition<TRow>> shapeFactory)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(shapeFactory);
        var keySelector = builder.Options.KeySelector;
        return builder.Source(sp => new ElectricLiveSourceFactory<TRow, TKey>(
            sp.GetRequiredService<IElectricClient>(),
            keySelector,
            shapeFactory,
            sp.GetService<TimeProvider>(),
            builder.Options.SyncMode));
    }

    /// <summary>
    /// Registers a table that <paramref name="configure"/> binds to an Electric shape with one of the
    /// <c>Shape(...)</c> overloads. Same as <see cref="LiveSetBuilder.AddTable{TRow, TKey}(Func{TRow, TKey}, Action{LiveTableBuilder{TRow, TKey}})"/>.
    /// </summary>
    public static LiveSetBuilder AddElectricTable<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] TRow, TKey>(
        this LiveSetBuilder builder,
        Func<TRow, TKey> keySelector,
        Action<LiveTableBuilder<TRow, TKey>> configure)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddTable(keySelector, configure);
    }

    /// <summary>
    /// Registers a named (keyed) table under <paramref name="name"/> that <paramref name="configure"/> binds to an
    /// Electric shape with one of the <c>Shape(...)</c> overloads.
    /// </summary>
    public static LiveSetBuilder AddElectricTable<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] TRow, TKey>(
        this LiveSetBuilder builder,
        string name,
        Func<TRow, TKey> keySelector,
        Action<LiveTableBuilder<TRow, TKey>> configure)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddTable(name, keySelector, configure);
    }

    /// <summary>
    /// In Blazor WebAssembly, pauses every Electric shape stream while the browser tab is hidden and catches up when
    /// it is shown, matching the TypeScript client. Does nothing outside the browser, where streams are shared between
    /// users. Call alongside <c>AddElectricSql</c>.
    /// </summary>
    public static IServiceCollection AddElectricBrowserVisibility(this IServiceCollection services) =>
        AddElectricBrowserVisibilityCore(services, OperatingSystem.IsBrowser());

    /// <summary>
    /// In Blazor WebAssembly, pauses every Electric shape stream while the browser tab is hidden and catches up when
    /// it is shown. Does nothing outside the browser, where streams are shared between users.
    /// </summary>
    public static LiveSetBuilder AddElectricBrowserVisibility(this LiveSetBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        AddElectricBrowserVisibility(builder.Services);
        return builder;
    }

    internal static IServiceCollection AddElectricBrowserVisibilityCore(this IServiceCollection services, bool isBrowser)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!isBrowser)
        {
            return services;
        }

        services.TryAddSingleton<BrowserVisibility>();
        services.AddSingleton<IConfigureOptions<ElectricClientOptions>>(sp =>
            new ConfigureNamedOptions<ElectricClientOptions>(
                Options.DefaultName,
                o => o.RuntimeVisibility ??= sp.GetRequiredService<BrowserVisibility>()));
        return services;
    }
}
