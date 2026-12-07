using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ElectricSql;

/// <summary>Registers the Electric client with dependency injection.</summary>
public static class ElectricServiceCollectionExtensions
{
    /// <summary>The name of the <see cref="HttpClient"/> the client uses. Configure it with <c>AddHttpClient(HttpClientName)</c>.</summary>
    public const string HttpClientName = "ElectricSql";

    /// <summary>
    /// Registers <see cref="IElectricClient"/> as a singleton, an <see cref="IHttpClientFactory"/> client named
    /// <see cref="HttpClientName"/>, and <see cref="ElectricClientOptions"/> through the options pattern.
    /// </summary>
    /// <returns>The HTTP client builder, to add handlers.</returns>
    /// <remarks>
    /// Don't attach request timeouts shorter than a long poll to this client. Electric holds live requests open for
    /// about 20 seconds (SSE responses much longer), and <c>AddStandardResilienceHandler()</c>'s defaults (10 s per
    /// attempt, 30 s total) would abort every one of them. The stream already retries transient failures with backoff
    /// and detects hung requests (<see cref="ShapeStreamOptions.LiveRequestTimeout"/>); if you add resilience, disable
    /// its timeouts and retries.
    /// On .NET 8 the client's default request logging is removed, because it would log the secret in the query
    /// string; ShapeStream logs its own requests with the URI redacted.
    /// </remarks>
    public static IHttpClientBuilder AddElectricSql(this IServiceCollection services, Action<ElectricClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<ElectricClientOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ElectricClientOptions>, ElectricClientOptionsValidator>());
        options.ValidateOnStart();

        services.TryAddSingleton(sp => new ElectricClient(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IOptions<ElectricClientOptions>>(),
            sp.GetService<ILoggerFactory>(),
            sp.GetService<TimeProvider>()));
        services.TryAddSingleton<IElectricClient>(sp => sp.GetRequiredService<ElectricClient>());

        // Timeouts are handled per request by the stream (live requests are long-lived by design).
        var builder = services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);
#if NET8_0
        // .NET 8's default HttpClient logging writes the full request URI at Information, and the shape URI carries
        // ElectricClientOptions.Secret in its query string. .NET 9+ redacts query strings by default.
        builder.RemoveAllLoggers();
#endif
        return builder;
    }
}

internal sealed class ElectricClientOptionsValidator : IValidateOptions<ElectricClientOptions>
{
    public ValidateOptionsResult Validate(string? name, ElectricClientOptions options) =>
        ElectricClientOptions.GetValidationError(options) is { } error
            ? ValidateOptionsResult.Fail(error)
            : ValidateOptionsResult.Success;
}
