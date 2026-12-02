using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace ElectricSql.Blazor;

/// <summary>Registers Blazor-specific Electric services.</summary>
public static class ElectricBlazorServiceCollectionExtensions
{
    /// <summary>
    /// In Blazor WebAssembly, pauses every stream while the browser tab is hidden and catches up when it is shown,
    /// like the TypeScript client. Does nothing outside the browser, where streams are shared between users.
    /// Call after <c>AddElectricSql</c>.
    /// </summary>
    public static IServiceCollection AddElectricBrowserVisibility(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!OperatingSystem.IsBrowser())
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
