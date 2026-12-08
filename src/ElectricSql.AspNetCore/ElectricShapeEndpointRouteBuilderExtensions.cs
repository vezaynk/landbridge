using System.Diagnostics.CodeAnalysis;
using ElectricSql.AspNetCore.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ElectricSql.AspNetCore;

/// <summary>Maps the Electric shape proxy.</summary>
public static class ElectricShapeEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps an Electric shape endpoint at <paramref name="pattern"/> (and <c>{pattern}/{name}</c>) that serves only the
    /// shapes registered in <paramref name="configure"/>. Maps GET, and POST when any shape allows POST subset snapshots.
    /// Requires <c>AddElectricSql</c> (upstream base URL, secret, named HttpClient).
    /// </summary>
    /// <returns>A convention builder for both routes: add <c>RequireAuthorization</c>, <c>RequireRateLimiting</c>, <c>RequireCors</c>.</returns>
    /// <exception cref="InvalidOperationException">No shape is registered, a name is duplicated or invalid, a fixed definition is invalid, or <c>AddElectricSql</c> is missing.</exception>
    public static IEndpointConventionBuilder MapElectricShapes(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern,
        Action<ElectricShapeAllowList> configure)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        ArgumentNullException.ThrowIfNull(configure);

        var shapes = new ElectricShapeAllowList();
        configure(shapes);
        if (shapes.Entries.Count == 0)
        {
            throw new InvalidOperationException("MapElectricShapes needs at least one shape.");
        }

        var services = endpoints.ServiceProvider;
        if (services.GetService<IHttpClientFactory>() is null || services.GetService<IOptions<ElectricClientOptions>>() is null)
        {
            throw new InvalidOperationException("MapElectricShapes requires services.AddElectricSql(...).");
        }

        var handler = new ShapeProxyHandler(shapes.Entries, services);
        string[] methods = shapes.Entries.Any(e => e.Options.Subsets is { AllowPost: true })
            ? [HttpMethods.Get, HttpMethods.Post]
            : [HttpMethods.Get];
        RequestDelegate requestDelegate = handler.HandleAsync;
        var byTable = endpoints.MapMethods(pattern, methods, requestDelegate);
        var byName = endpoints.MapMethods($"{pattern.TrimEnd('/')}/{{{ShapeProxyHandler.NameRouteValue}}}", methods, requestDelegate);
        return new CompositeConventionBuilder([byTable, byName]);
    }

    private sealed class CompositeConventionBuilder(IEndpointConventionBuilder[] builders) : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention)
        {
            foreach (var builder in builders)
            {
                builder.Add(convention);
            }
        }

        public void Finally(Action<EndpointBuilder> finallyConvention)
        {
            foreach (var builder in builders)
            {
                builder.Finally(finallyConvention);
            }
        }
    }
}

/// <summary>Registers <see cref="ElectricShapeProxyOptions"/>.</summary>
public static class ElectricShapeProxyServiceCollectionExtensions
{
    /// <summary>Configures <see cref="ElectricShapeProxyOptions"/>. Optional: the defaults apply without it.</summary>
    public static IServiceCollection AddElectricShapeProxy(this IServiceCollection services, Action<ElectricShapeProxyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<ElectricShapeProxyOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        options.Validate(o => o.UpstreamResponseTimeout > TimeSpan.Zero && o.UpstreamIdleTimeout > TimeSpan.Zero,
            "ElectricShapeProxyOptions timeouts must be positive.");
        options.Validate(o => o.MaxProtocolValueLength > 0, "ElectricShapeProxyOptions.MaxProtocolValueLength must be positive.");
        return services;
    }
}
