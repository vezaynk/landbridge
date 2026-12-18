using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LiveSet;

internal static class LiveSetRegistration
{
    public static void AddCore(IServiceCollection services)
    {
        services.TryAddSingleton(_ => new LiveSetContainer());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped(_ => new LiveScope());
        services.TryAddScoped<ILiveUser>(_ => new AnonymousLiveUser());
        services.TryAddScoped<ILiveContext>(sp => new ComposedLiveContext(
            sp.GetRequiredService<ILiveUser>(),
            sp.GetServices<LiveContextBinding>(),
            sp));
        services.TryAddScoped<ILiveTransactions>(sp => new LiveTransactionRunner(
            sp,
            sp.GetRequiredService<LiveScope>(),
            sp.GetRequiredService<ILiveContext>(),
            sp.GetRequiredService<TimeProvider>()));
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

        // One registration per scope, with the factory resolved from the scope: a table and its source belong to one
        // scope (a circuit, a WebAssembly app, a test's scope). Sharing between scopes is up to the source.
        services.AddScoped(sp => new LiveTableRegistration<TRow, TKey>(options, sourceFactory(sp)));
        services.AddScoped(sp => new LiveTable<TRow, TKey>(
            sp.GetRequiredService<LiveTableRegistration<TRow, TKey>>(),
            sp.GetRequiredService<ILiveContext>(),
            sp,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<LiveScope>()));
        services.AddScoped<ILiveTable<TRow, TKey>>(sp => sp.GetRequiredService<LiveTable<TRow, TKey>>());
        services.AddScoped<ILiveTableSeeding<TRow>>(sp => sp.GetRequiredService<LiveTable<TRow, TKey>>());
    }
}

/// <summary>Per-container singleton token used to scope shared connector state to one built <see cref="IServiceProvider"/>.</summary>
internal sealed class LiveSetContainer;
