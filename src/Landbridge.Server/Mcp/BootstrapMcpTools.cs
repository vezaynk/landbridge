using System.ComponentModel;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Services;
using ModelContextProtocol.Server;

namespace Landbridge.Server.Mcp;

/// <summary>
/// Thin MCP wrapper around the unified <see cref="OnboardingService"/> mounted at /mcp/connect
/// for headless MCP environments that do not run interactive browser OAuth redirects.
/// </summary>
[McpServerToolType]
public sealed class BootstrapMcpTools(
    OnboardingService onboarding,
    SessionOrchestratorService orchestrator,
    IHttpContextAccessor httpContextAccessor)
{
    [McpServerTool(Name = "start_lead_pairing"), Description("Start a RFC 8628 Device Flow pairing request to obtain an isolated Landbridge Lead MCP token. Show the returned verification_uri_complete and user_code to the human operator, then call complete_lead_pairing.")]
    public async Task<string> StartLeadPairingAsync(
        [Description("Display label for this Lead client (e.g. 'chatgpt', 'claude-web', 'ssh-agent').")] string label = "mcp-lead",
        CancellationToken ct = default)
    {
        var (_, resp, error) = await onboarding.StartDeviceFlowAsync(
            new DeviceAuthStartRequest("lead", label),
            onboarding.GetPublicDashboardUrl(),
            ct);
        if (resp is null)
        {
            return JsonSerializer.Serialize(new { error = error ?? "slow_down" });
        }

        return JsonSerializer.Serialize(resp, LandbridgeJsonContext.Default.DeviceAuthStartResponse);
    }

    [McpServerTool(Name = "complete_lead_pairing"), Description("Exchange an approved device_code from start_lead_pairing for the Lead MCP URL and token.")]
    public async Task<string> CompleteLeadPairingAsync(
        [Description("The device_code returned by start_lead_pairing.")] string device_code,
        CancellationToken ct = default)
    {
        var pubServer = orchestrator.GetPublicServerUrl(httpContextAccessor.HttpContext);
        var (_, tokenResp) = await onboarding.ExchangeTokenAsync(
            OnboardingService.DeviceCodeGrantType,
            code: null,
            codeVerifier: null,
            redirectUri: null,
            deviceCode: device_code,
            publicServerUrl: pubServer,
            ct);

        if (!string.IsNullOrEmpty(tokenResp.AccessToken))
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

        return JsonSerializer.Serialize(new { status = tokenResp.Error ?? "expired_token" });
    }
}
