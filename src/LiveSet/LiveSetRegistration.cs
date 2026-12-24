using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LiveSet;

internal static class LiveSetRegistration
{
    public static void AddCore(IServiceCollection services)
    {
        services.TryAddSingleton(_ => new LiveSetContainer());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped(sp => new LiveScope { Log = LiveSetLog.Create(sp) });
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
        var tableName = options.TableName;
        if (tableName is null)
        {
            if (services.Any(d => !d.IsKeyedService && d.ServiceType == typeof(LiveTableRegistration<TRow, TKey>)))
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
        else
        {
            if (services.Any(d => d.IsKeyedService
                && string.Equals(d.ServiceKey as string, tableName, StringComparison.Ordinal)
                && d.ServiceType == typeof(LiveTableRegistration<TRow, TKey>)))
            {
                throw new InvalidOperationException($"A keyed LiveSet table '{tableName}' for ({typeof(TRow).Name}, {typeof(TKey).Name}) is already registered.");
            }

            var sourceFactory = options.SourceFactory ?? throw new InvalidOperationException($"The LiveSet table for {typeof(TRow).Name} ('{tableName}') has no source.");
            services.AddKeyedSingleton(tableName, options);
            services.AddKeyedScoped(tableName, (sp, _) => new LiveTableRegistration<TRow, TKey>(options, sourceFactory(sp)));
            services.AddKeyedScoped(tableName, (sp, _) => new LiveTable<TRow, TKey>(
                sp.GetRequiredKeyedService<LiveTableRegistration<TRow, TKey>>(tableName),
                sp.GetRequiredService<ILiveContext>(),
                sp,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<LiveScope>()));
            services.AddKeyedScoped<ILiveTable<TRow, TKey>>(tableName, (sp, _) => sp.GetRequiredKeyedService<LiveTable<TRow, TKey>>(tableName));
            services.AddKeyedScoped<ILiveTableSeeding<TRow>>(tableName, (sp, _) => sp.GetRequiredKeyedService<LiveTable<TRow, TKey>>(tableName));
        }
    }
}

/// <summary>Per-container singleton token used to scope shared connector state to one built <see cref="IServiceProvider"/>.</summary>
internal sealed class LiveSetContainer;
