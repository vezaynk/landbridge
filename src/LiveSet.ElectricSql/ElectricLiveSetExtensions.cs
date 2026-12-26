using System.Text.Json.Serialization.Metadata;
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
    /// <example><code>t.Electric(AppShapes.Projects)</code></example>
    public static LiveTableBuilder<TRow, TKey> Electric<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder, ShapeDefinition<TRow> shape)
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

        return Configure(builder, sp => new ElectricLiveSourceFactory<TRow, TKey>(
            RequireClient<TRow>(sp),
            keySelector,
            shape,
            sp.GetService<TimeProvider>(),
            builder.Options.SyncMode));
    }

    /// <summary>
    /// Syncs the table from the Postgres table <paramref name="table"/>, or the part of it that <paramref name="where"/>
    /// keeps. Short for a <see cref="ShapeDefinition.ForTable{TRow}"/>, which is for a shape that is used elsewhere too.
    /// </summary>
    /// <param name="builder">The table being configured.</param>
    /// <param name="table">The Postgres table.</param>
    /// <param name="where">A SQL condition, with <c>$1</c>, <c>$2</c>, ... for <paramref name="whereParams"/>.</param>
    /// <param name="whereParams">The values of the condition's parameters.</param>
    /// <param name="typeInfo">The row's JSON contract. Default: the one in <see cref="ElectricClientOptions.TypeInfoResolver"/>.</param>
    /// <example><code>t.Electric("previews", where: "status = 'open'")</code></example>
    public static LiveTableBuilder<TRow, TKey> Electric<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        string table,
        string? where = null,
        IReadOnlyList<string>? whereParams = null,
        JsonTypeInfo<TRow>? typeInfo = null)
        where TRow : notnull
        where TKey : notnull =>
        builder.Electric(ShapeDefinition.ForTable(table, where, whereParams, typeInfo));

    private static LiveTableBuilder<TRow, TKey> Configure<TRow, TKey>(
        LiveTableBuilder<TRow, TKey> builder, Func<IServiceProvider, ILiveSourceFactory<TRow, TKey>> factory)
        where TRow : notnull
        where TKey : notnull =>
        builder.Source(factory).AfterConfigure(static configured =>
        {
            if (configured.Options.IsPublic)
            {
                throw new InvalidOperationException(
                    $"The LiveSet table for {typeof(TRow).Name} can't be Public(): everyone whose shape is the same shares its rows already. Use a shape that doesn't depend on the user.");
            }
        });

    private static IElectricClient RequireClient<TRow>(IServiceProvider services) =>
        services.GetService<IElectricClient>() ?? throw new InvalidOperationException(
            $"The {typeof(TRow).Name} table uses Electric(...), which needs the Electric client. Register it: services.AddElectricSql(o => o.BaseUri = ...).");

    /// <summary>
    /// Syncs the table from a shape computed from the context (spec §9.3). Scopes whose contexts map to equal shapes share
    /// one stream through the client's shape cache. Put the partition in <c>Where</c>/<c>WhereParams</c>
    /// (for lists, <c>= ANY($n)</c> with <see cref="PgArray.Literal(IEnumerable{string?})"/>). Dynamic
    /// <see cref="RequestValue"/>s are rejected when the factory runs.
    /// </summary>
    /// <example><code>t.Electric(context =&gt; ShapeDefinition.ForTable("todos", "owner_id = $1", [context.User.FindFirstValue("sub")!], AppJson.Default.Todo))</code></example>
    public static LiveTableBuilder<TRow, TKey> Electric<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        Func<LiveContext, ShapeDefinition<TRow>> shapeFactory)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(shapeFactory);
        var keySelector = builder.Options.KeySelector;
        return Configure(builder, sp => new ElectricLiveSourceFactory<TRow, TKey>(
            RequireClient<TRow>(sp),
            keySelector,
            shapeFactory,
            sp.GetService<TimeProvider>(),
            builder.Options.SyncMode));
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
