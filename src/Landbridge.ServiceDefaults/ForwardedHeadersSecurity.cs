using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Landbridge.ServiceDefaults;

public static class ForwardedHeadersSecurity
{
    public static bool IsAspNetEnvForwardedHeadersEnabled() =>
        string.Equals(
            Environment.GetEnvironmentVariable("ASPNETCORE_FORWARDEDHEADERS_ENABLED"),
            "true",
            StringComparison.OrdinalIgnoreCase);

    public static bool IsForwardedHeadersEnabled(IConfiguration config) =>
        config.GetValue("Landbridge:TrustForwardedHeaders", false) ||
        string.Equals(config["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(config["ASPNETCORE_FORWARDEDHEADERS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase) ||
        IsAspNetEnvForwardedHeadersEnabled();

    public static (IReadOnlyList<System.Net.IPNetwork> Networks, IReadOnlyList<IPAddress> Proxies) ParseTrustedProxies(string? configuredCidrs)
    {
        var entries = configuredCidrs is null
            ? ["127.0.0.0/8", "::1/128"]
            : configuredCidrs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (entries.Length == 0)
        {
            throw new InvalidOperationException(
                "Landbridge:TrustedProxyCidrs resolved to zero entries. Provide at least one valid proxy IP or CIDR (for example '127.0.0.0/8,::1/128,172.17.0.1/32').");
        }

        var networks = new List<System.Net.IPNetwork>();
        var proxies = new List<IPAddress>();

        foreach (var entry in entries)
        {
            if (System.Net.IPNetwork.TryParse(entry, out var network))
            {
                networks.Add(network);
            }
            else if (IPAddress.TryParse(entry, out var ip))
            {
                proxies.Add(ip);
            }
            else
            {
                throw new InvalidOperationException(
                    $"Invalid proxy IP or CIDR '{entry}' in Landbridge:TrustedProxyCidrs.");
            }
        }

        if (networks.Count == 0 && proxies.Count == 0)
        {
            throw new InvalidOperationException("No trusted proxy IPs or CIDRs were configured.");
        }

        return (networks, proxies);
    }

    public static void ConfigureHardenedForwardedHeaders(IServiceCollection services, IConfiguration config)
    {
        if (!IsForwardedHeadersEnabled(config))
        {
            return;
        }

        var (networks, proxies) = ParseTrustedProxies(config["Landbridge:TrustedProxyCidrs"]);

        services.PostConfigure<ForwardedHeadersOptions>(opts =>
        {
            opts.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            opts.ForwardLimit = 1;
            opts.KnownIPNetworks.Clear();
            opts.KnownProxies.Clear();

            foreach (var network in networks)
            {
                opts.KnownIPNetworks.Add(network);
            }

            foreach (var proxy in proxies)
            {
                opts.KnownProxies.Add(proxy);
            }

            if (opts.KnownIPNetworks.Count == 0 && opts.KnownProxies.Count == 0)
            {
                throw new InvalidOperationException("ForwardedHeadersOptions must contain at least one trusted proxy IP or network.");
            }
        });
    }

    public static WebApplication UseHardenedForwardedHeaders(this WebApplication app)
    {
        if (IsForwardedHeadersEnabled(app.Configuration) && !IsAspNetEnvForwardedHeadersEnabled())
        {
            app.UseForwardedHeaders();
        }

        return app;
    }
}
