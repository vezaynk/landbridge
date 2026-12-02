using System.ComponentModel;
using System.Net.Http.Json;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Services;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;

namespace Landbridge.Server.Mcp;

/// <summary>
/// Thin MCP wrapper mounted at /mcp/connect that calls the OpenIddict RFC 8628 Device Flow
/// endpoints (/oauth/device and /oauth/token) for headless MCP environments.
/// </summary>
[McpServerToolType]
public sealed class BootstrapMcpTools(
    IHttpClientFactory httpClientFactory,
    SessionOrchestratorService orchestrator,
    IHttpContextAccessor httpContextAccessor)
{
    [McpServerTool(Name = "start_lead_pairing"), Description("Start an RFC 8628 Device Flow pairing request to obtain an isolated Landbridge Lead MCP token. Show the returned verification_uri_complete and user_code to the human operator, then call complete_lead_pairing.")]
    public async Task<string> StartLeadPairingAsync(
        [Description("Display label for this Lead client (e.g. 'chatgpt', 'claude-web', 'ssh-agent').")] string label = "mcp-lead",
        CancellationToken ct = default)
    {
        var localOrigin = httpContextAccessor.HttpContext is { } ctx
            ? $"{ctx.Request.Scheme}://{ctx.Request.Host}"
            : orchestrator.GetPublicServerUrl(null);
        using var client = httpClientFactory.CreateClient("LoopbackOAuth");
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = OnboardingService.BuiltInDeviceClientId,
            ["scope"] = "lead",
            ["kind"] = "lead",
            ["label"] = label,
        });

        using var resp = await client.PostAsync($"{localOrigin}/oauth/device", form, ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    [McpServerTool(Name = "complete_lead_pairing"), Description("Exchange an approved device_code from start_lead_pairing for the Lead MCP URL and token.")]
    public async Task<string> CompleteLeadPairingAsync(
        [Description("The device_code returned by start_lead_pairing.")] string device_code,
        CancellationToken ct = default)
    {
        var pubServer = orchestrator.GetPublicServerUrl(httpContextAccessor.HttpContext);
        var localOrigin = httpContextAccessor.HttpContext is { } ctx
            ? $"{ctx.Request.Scheme}://{ctx.Request.Host}"
            : pubServer;
        using var client = httpClientFactory.CreateClient("LoopbackOAuth");
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = OnboardingService.BuiltInDeviceClientId,
            ["grant_type"] = OpenIddictConstants.GrantTypes.DeviceCode,
            ["device_code"] = device_code,
        });

        using var resp = await client.PostAsync($"{localOrigin}/oauth/token", form, ct);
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
}
