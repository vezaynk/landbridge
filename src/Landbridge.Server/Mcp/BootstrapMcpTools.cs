using System.ComponentModel;
using System.Net.Http.Json;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Services;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;

namespace Landbridge.Server.Mcp;

/// <summary>
/// Thin MCP wrapper mounted at /mcp/connect that calls the OpenIddict RFC 8628 Device Flow
/// endpoints (/oauth/device and /oauth/token) on this process's own Kestrel listener.
/// </summary>
[McpServerToolType]
public sealed class BootstrapMcpTools(
    IHttpClientFactory httpClientFactory,
    IServer server,
    SessionOrchestratorService orchestrator,
    IHttpContextAccessor httpContextAccessor)
{
    [McpServerTool(Name = "start_lead_pairing"), Description("Start an RFC 8628 Device Flow pairing request to obtain an isolated Landbridge Lead MCP token. Show the returned verification_uri_complete and user_code to the human operator, then call complete_lead_pairing.")]
    public async Task<string> StartLeadPairingAsync(
        [Description("Display label for this Lead client (e.g. 'chatgpt', 'claude-web', 'ssh-agent').")] string label = "mcp-lead",
        CancellationToken ct = default)
    {
        var loopbackOrigin = ResolveLoopbackOrigin();
        using var client = httpClientFactory.CreateClient("LoopbackOAuth");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{loopbackOrigin}/oauth/device")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = OnboardingService.BuiltInDeviceClientId,
                ["scope"] = "lead",
                ["kind"] = "lead",
                ["label"] = label,
            }),
        };
        req.Headers.TryAddWithoutValidation("X-Landbridge-Internal-Loopback", "1");

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return JsonSerializer.Serialize(new { error = "device_authorization_failed", status = (int)resp.StatusCode });
        }

        var started = await resp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.DeviceAuthStartResponse, ct);
        if (started is null)
        {
            return JsonSerializer.Serialize(new { error = "invalid_device_response" });
        }

        return JsonSerializer.Serialize(started, LandbridgeJsonContext.Default.DeviceAuthStartResponse);
    }

    [McpServerTool(Name = "complete_lead_pairing"), Description("Exchange an approved device_code from start_lead_pairing for the Lead MCP URL and token.")]
    public async Task<string> CompleteLeadPairingAsync(
        [Description("The device_code returned by start_lead_pairing.")] string device_code,
        CancellationToken ct = default)
    {
        var loopbackOrigin = ResolveLoopbackOrigin();
        var pubServer = ResolveSafePublicOrigin(loopbackOrigin);
        using var client = httpClientFactory.CreateClient("LoopbackOAuth");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{loopbackOrigin}/oauth/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = OnboardingService.BuiltInDeviceClientId,
                ["grant_type"] = OpenIddictConstants.GrantTypes.DeviceCode,
                ["device_code"] = device_code,
            }),
        };
        req.Headers.TryAddWithoutValidation("X-Landbridge-Internal-Loopback", "1");

        using var resp = await client.SendAsync(req, ct);
        var tokenResp = await resp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse, ct);

        if (resp.IsSuccessStatusCode && tokenResp is not null && !string.IsNullOrEmpty(tokenResp.AccessToken))
        {
            return JsonSerializer.Serialize(new
            {
                status = "approved",
                scope_id = tokenResp.SubjectId,
                access_token = tokenResp.AccessToken,
                mcp_url = $"{pubServer}/mcp/lead",
                capability_mcp_url = $"{pubServer}/mcp/lead/k/{tokenResp.AccessToken}",
            });
        }

        return JsonSerializer.Serialize(new { status = tokenResp?.Error ?? "expired_token" });
    }

    private string ResolveLoopbackOrigin()
    {
        // Derive target strictly from Kestrel's bound socket / OS connection port, NEVER from Request.Host.
        if (httpContextAccessor.HttpContext?.Connection.LocalPort is > 0 and var localPort)
        {
            var isHttps = httpContextAccessor.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>() is not null;
            return $"{(isHttps ? "https" : "http")}://127.0.0.1:{localPort}";
        }

        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is not null)
        {
            foreach (var raw in addresses)
            {
                var candidate = raw
                    .Replace("://+:", "://127.0.0.1:", StringComparison.Ordinal)
                    .Replace("://*:", "://127.0.0.1:", StringComparison.Ordinal)
                    .Replace("://0.0.0.0:", "://127.0.0.1:", StringComparison.Ordinal)
                    .Replace("://[::]:", "://127.0.0.1:", StringComparison.Ordinal);
                if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
                {
                    return $"{uri.Scheme}://127.0.0.1:{uri.Port}";
                }
            }
        }

        return "http://127.0.0.1:5050";
    }

    private string ResolveSafePublicOrigin(string fallbackLoopbackOrigin)
    {
        var configured = orchestrator.GetConfiguredPublicServerUrl();
        return !string.IsNullOrEmpty(configured) ? configured : fallbackLoopbackOrigin;
    }
}
