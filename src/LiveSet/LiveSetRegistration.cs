using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LiveSet;

internal static class LiveSetRegistration
{
    public static void AddCore(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<ILiveIdentity>(_ => new FixedLiveIdentity());
        services.TryAddScoped<ILiveTransactions>(sp => new LiveTransactionRunner(sp, sp.GetRequiredService<ILiveIdentity>(), sp.GetRequiredService<TimeProvider>()));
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
        // is shared between scopes (circuits, or tests' scopes). A shared table's registration (and its process-wide pool)
        // is added by LiveSet.Sharing through options.Registrations.
        if (!options.IsShared)
        {
            services.AddScoped(sp => new LiveTableRegistration<TRow, TKey>(options, sourceFactory(sp), new LiveCollectionPool()));
        }

        services.AddScoped(sp => new LiveTable<TRow, TKey>(
            sp.GetRequiredService<LiveTableRegistration<TRow, TKey>>(),
            sp.GetRequiredService<ILiveIdentity>(),
            sp,
            sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<ILiveTable<TRow, TKey>>(sp => sp.GetRequiredService<LiveTable<TRow, TKey>>());
        services.AddScoped<ILiveTableSeeding<TRow>>(sp => sp.GetRequiredService<LiveTable<TRow, TKey>>());

        foreach (var register in options.Registrations)
        {
            register(services);
        }
    }
}
