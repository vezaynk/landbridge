using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LiveSet;

internal static class LiveSetRegistration
{
    public static void AddCore(IServiceCollection services)
    {
        services.TryAddSingleton<LiveCollectionPool>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<ILiveIdentity>(_ => new FixedLiveIdentity());
    }

    public static void AddTable<TRow, TKey>(IServiceCollection services, LiveTableOptions<TRow, TKey> options)
        where TRow : notnull
        where TKey : notnull
    {
        if (services.Any(d => d.ServiceType == typeof(LiveTableRegistration<TRow, TKey>)))
        {
            throw new InvalidOperationException($"A LiveSet table for ({typeof(TRow).Name}, {typeof(TKey).Name}) is already registered.");
        }

        var sourceFactory = options.SourceFactory ?? throw new InvalidOperationException($"The LiveSet table for {typeof(TRow).Name} has no source.");
        services.AddSingleton(options);
        services.AddSingleton(sp => new LiveTableRegistration<TRow, TKey>(options, sourceFactory(sp), sp.GetRequiredService<LiveCollectionPool>()));
        services.AddScoped(sp => new LiveTable<TRow, TKey>(
            sp.GetRequiredService<LiveTableRegistration<TRow, TKey>>(),
            sp.GetRequiredService<ILiveIdentity>(),
            sp,
            sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<ILiveTable<TRow, TKey>>(sp => sp.GetRequiredService<LiveTable<TRow, TKey>>());
        services.AddScoped<ILiveTableSeeding<TRow>>(sp => sp.GetRequiredService<LiveTable<TRow, TKey>>());

        // Whether the source is user-dependent is known only once the factory is built (it may need services), so both
        // singletons are registered; resolving the one that doesn't match the source throws with a pointer to the other.
        services.AddSingleton<ILiveCollection<TRow, TKey>>(sp => new PooledLiveCollection<TRow, TKey>(sp.GetRequiredService<LiveTableRegistration<TRow, TKey>>()));
        services.AddSingleton<ILiveCollectionSource<TRow, TKey>>(sp => new LiveCollectionSource<TRow, TKey>(sp.GetRequiredService<LiveTableRegistration<TRow, TKey>>()));
    }
}
