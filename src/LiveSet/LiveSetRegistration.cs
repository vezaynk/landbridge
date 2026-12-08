using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LiveSet;

internal static class LiveSetRegistration
{
    public static void AddCore(IServiceCollection services)
    {
        services.TryAddSingleton<LiveCollectionPool>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped(_ => new LiveScope());
        services.TryAddScoped<ILiveIdentity>(_ => new FixedLiveIdentity());
        services.TryAddScoped<ILiveTransactions>(sp => new LiveTransactionRunner(sp, sp.GetRequiredService<ILiveIdentity>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<LiveScope>()));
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
        if (options.IsShared && !options.CanShare)
        {
            throw new InvalidOperationException($"The LiveSet table for {typeof(TRow).Name} has a local source, whose rows belong to one scope; it can't be Shared().");
        }

        // Default: one registration per scope, with the factory resolved from the scope and a pool of its own, so nothing
        // is shared between scopes (circuits, or tests' scopes). Shared: one registration over the process-wide pool.
        var lifetime = options.IsShared ? ServiceLifetime.Singleton : ServiceLifetime.Scoped;
        services.Add(new ServiceDescriptor(
            typeof(LiveTableRegistration<TRow, TKey>),
            sp => options.IsShared
                ? new LiveTableRegistration<TRow, TKey>(options, sourceFactory(sp), sp.GetRequiredService<LiveCollectionPool>())
                : new LiveTableRegistration<TRow, TKey>(options, sourceFactory(sp), new LiveCollectionPool()),
            lifetime));
        services.AddScoped(sp => new LiveTable<TRow, TKey>(
            sp.GetRequiredService<LiveTableRegistration<TRow, TKey>>(),
            sp.GetRequiredService<ILiveIdentity>(),
            sp,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<LiveScope>()));
        services.AddScoped<ILiveTable<TRow, TKey>>(sp => sp.GetRequiredService<LiveTable<TRow, TKey>>());
        services.AddScoped<ILiveTableSeeding<TRow>>(sp => sp.GetRequiredService<LiveTable<TRow, TKey>>());

        if (!options.IsShared)
        {
            return;
        }

        // Whether the source is user-dependent is known only once the factory is built (it may need services), so both
        // are registered; resolving the one that doesn't match the source throws with a pointer to the other.
        services.Add(new ServiceDescriptor(
            typeof(ILiveCollection<TRow, TKey>),
            sp => new PooledLiveCollection<TRow, TKey>(sp.GetRequiredService<LiveTableRegistration<TRow, TKey>>()),
            lifetime));
        services.Add(new ServiceDescriptor(
            typeof(ILiveCollectionSource<TRow, TKey>),
            sp => new LiveCollectionSource<TRow, TKey>(sp.GetRequiredService<LiveTableRegistration<TRow, TKey>>()),
            lifetime));
    }
}
