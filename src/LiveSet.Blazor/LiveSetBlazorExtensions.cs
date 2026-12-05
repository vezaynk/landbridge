using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LiveSet.Blazor;

/// <summary>DI registration for <c>LiveSet.Blazor</c>.</summary>
public static class LiveSetBlazorExtensions
{
    /// <summary>
    /// Adds the Blazor integration: replaces the default anonymous <see cref="ILiveIdentity"/> with a scoped
    /// <see cref="AuthenticationStateLiveIdentity"/> (from the app's <see cref="AuthenticationStateProvider"/>, anonymous
    /// when none is registered), and adds the scoped <see cref="LiveSeedState"/> used for prerender seeding. Idempotent.
    /// Register the same way on the server and in the WebAssembly client.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.Services.AddCascadingAuthenticationState();
    /// builder.Services.AddLiveSet()
    ///     .AddBlazor()
    ///     .AddTable&lt;Todo, Guid&gt;(t =&gt; t.Id, t =&gt; t.Source(...).Persist(AppJson.Default.Todo));
    /// </code>
    /// </example>
    public static LiveSetBuilder AddBlazor(this LiveSetBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.RemoveAll<ILiveIdentity>();
        services.TryAddScoped<AuthenticationStateLiveIdentity>(sp => new AuthenticationStateLiveIdentity(sp.GetService<AuthenticationStateProvider>()));
        services.AddScoped<ILiveIdentity>(sp => sp.GetRequiredService<AuthenticationStateLiveIdentity>());
        services.TryAddScoped<LiveSeedState>();
        return builder;
    }
}
