using System.ComponentModel;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Landbridge.Server.Services;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Landbridge.Server.Mcp;

/// <summary>
/// Anonymous MCP onboarding tools mounted at /mcp/connect so any MCP client or agent
/// can request and receive Lead access directly over MCP without installing landbridged.
/// </summary>
[McpServerToolType]
public sealed class BootstrapMcpTools(
    IDbContextFactory<LandbridgeDbContext> dbFactory,
    SessionOrchestratorService orchestrator,
    IHttpContextAccessor httpContextAccessor,
    IConfiguration configuration)
{
    [McpServerTool(Name = "start_lead_pairing"), Description("Start a Device Flow pairing request to obtain an isolated Landbridge Lead MCP token without needing the landbridged CLI. Present the returned approval_url and user_code to the human operator, then call complete_lead_pairing.")]
    public async Task<string> StartLeadPairingAsync(
        [Description("Display label for this Lead client (e.g. 'chatgpt', 'claude-web', 'cursor').")] string label = "mcp-lead",
        CancellationToken ct = default)
    {
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? "mcp-lead" : label.Trim();
        var rawDeviceCode = CredentialService.GenerateRawToken("lbr_dc");
        var userCode = CredentialService.GenerateUserCode();
        var now = DateTimeOffset.UtcNow;
        var devId = Guid.CreateVersion7();

        var devEntity = new DeviceAuthorizationEntity
        {
            Id = devId,
            DeviceCodeHash = CredentialService.HashToken(rawDeviceCode),
            UserCode = userCode,
            Kind = "lead",
            RequestedLabel = cleanLabel,
            Metadata = "{}",
            Status = "pending",
            ExpiresAt = now.AddMinutes(15),
            CreatedAt = now,
        };

        var attentionPayload = JsonSerializer.Serialize(
            new Dictionary<string, string>
            {
                ["device_auth_id"] = devId.ToString(),
                ["user_code"] = userCode,
                ["kind"] = "lead",
                ["label"] = cleanLabel,
            },
            LandbridgeJsonContext.Default.DictionaryStringString);

        var attention = new AttentionItemEntity
        {
            Id = Guid.CreateVersion7(),
            Kind = "device_approval",
            Status = "open",
            Title = $"Approve lead '{cleanLabel}' ({userCode})",
            Payload = attentionPayload,
            CreatedAt = now,
        };

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.DeviceAuthorizations.Add(devEntity);
            db.AttentionItems.Add(attention);
            await db.SaveChangesAsync(ct);
        }

        var pubServer = orchestrator.GetPublicServerUrl(httpContextAccessor.HttpContext);
        var dashboardUrl = (configuration["Landbridge:PublicDashboardUrl"] ?? pubServer).TrimEnd('/');

        return JsonSerializer.Serialize(new
        {
            device_code = rawDeviceCode,
            user_code = userCode,
            approval_url = $"{dashboardUrl}/attention?code={Uri.EscapeDataString(userCode)}",
            expires_in_seconds = 900,
        });
    }

    [McpServerTool(Name = "complete_lead_pairing"), Description("Check whether the human operator approved a start_lead_pairing request and retrieve the Lead MCP endpoint + credentials.")]
    public async Task<string> CompleteLeadPairingAsync(
        [Description("The device_code returned by start_lead_pairing.")] string device_code,
        CancellationToken ct = default)
    {
        var hash = CredentialService.HashToken(device_code.Trim());
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var dev = await db.DeviceAuthorizations.FirstOrDefaultAsync(d => d.DeviceCodeHash == hash, ct);
        if (dev is null || dev.Status == "consumed" || dev.ExpiresAt <= now)
        {
            return """{"status":"expired"}""";
        }

        if (dev.Status == "pending")
        {
            return """{"status":"authorization_pending"}""";
        }

        if (dev.Status == "denied")
        {
            return """{"status":"denied"}""";
        }

        var secret = dev.IssuedSecret!;
        var scopeId = dev.IssuedSubjectId;
        dev.Status = "consumed";
        dev.IssuedSecret = null;
        await db.SaveChangesAsync(ct);

        var pubServer = orchestrator.GetPublicServerUrl(httpContextAccessor.HttpContext);
        return JsonSerializer.Serialize(new
        {
            status = "approved",
            scope_id = scopeId,
            access_token = secret,
            mcp_url = $"{pubServer}/mcp/lead",
            capability_mcp_url = $"{pubServer}/mcp/lead/k/{secret}",
        });
    }
}
