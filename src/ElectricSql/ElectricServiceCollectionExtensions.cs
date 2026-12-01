using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ElectricSql;

public static class ElectricServiceCollectionExtensions
{
    public const string HttpClientName = "ElectricSql";

    public static IServiceCollection AddElectricSql(
        this IServiceCollection services,
        Action<ElectricOptions>? configure = null)
    {
        var options = new ElectricOptions();
        configure?.Invoke(options);

        services.AddSingleton(options);
        services.AddHttpClient(HttpClientName, client =>
        {
            client.BaseAddress = options.BaseUri;
            client.Timeout = Timeout.InfiniteTimeSpan;
        });

        services.AddSingleton<IElectricClient>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var http = factory.CreateClient(HttpClientName);
            var logger = sp.GetRequiredService<ILogger<ElectricClient>>();
            return new ElectricClient(http, options, logger);
        });

        return services;
    }
}
