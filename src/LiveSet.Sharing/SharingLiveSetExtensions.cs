using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LiveSet.Sharing;

/// <summary>Shares a table's synced rows between scopes (spec §4.1).</summary>
public static class SharingLiveSetExtensions
{
    /// <summary>
    /// Shares the table's synced rows between scopes: the source factory is resolved once from the root provider and each
    /// source key's collection is pooled process-wide, so every Blazor Server circuit reading it shares one copy of the
    /// rows and one sync. Pending changes and queries stay per scope. A performance option for large tables read by many
    /// circuits. Also registers singleton read access for trusted server code: <see cref="ILiveCollection{TRow, TKey}"/>
    /// (fixed source) or <see cref="ILiveCollectionSource{TRow, TKey}"/> (user-dependent source). Not available for local
    /// sources, whose rows belong to one scope.
    /// </summary>
    public static LiveTableBuilder<TRow, TKey> Shared<TRow, TKey>(this LiveTableBuilder<TRow, TKey> builder)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Options;
        if (!options.IsShared)
        {
            options.IsShared = true;
            options.Registrations.Add(services => Register(services, options));
        }

        return builder;
    }

    private static void Register<TRow, TKey>(IServiceCollection services, LiveTableOptions<TRow, TKey> options)
        where TRow : notnull
        where TKey : notnull
    {
        var sourceFactory = options.SourceFactory!;
        services.TryAddSingleton<LiveCollectionPool>();
        services.AddSingleton(sp => new LiveTableRegistration<TRow, TKey>(options, sourceFactory(sp), sp.GetRequiredService<LiveCollectionPool>()));

        // Whether the source is user-dependent is known only once the factory is built (it may need services), so both
        // are registered; resolving the one that doesn't match the source throws with a pointer to the other.
        services.AddSingleton<ILiveCollection<TRow, TKey>>(sp => new PooledLiveCollection<TRow, TKey>(sp.GetRequiredService<LiveTableRegistration<TRow, TKey>>()));
        services.AddSingleton<ILiveCollectionSource<TRow, TKey>>(sp => new LiveCollectionSource<TRow, TKey>(sp.GetRequiredService<LiveTableRegistration<TRow, TKey>>()));
    }
}
