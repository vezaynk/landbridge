using System.ComponentModel;
using System.Text.Json;
using Landbridge.Server.Data;
using Landbridge.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Landbridge.Server.Mcp;

[McpServerToolType]
public sealed class WorkerMcpTools(
    SessionOrchestratorService orchestrator,
    IDbContextFactory<LandbridgeDbContext> dbFactory,
    IHttpContextAccessor httpContextAccessor)
{
    private Guid CurrentSessionId
    {
        get
        {
            var claim = httpContextAccessor.HttpContext?.User.FindFirst("subject_id")?.Value;
            if (Guid.TryParse(claim, out var sessionId))
            {
                return sessionId;
            }

            throw new UnauthorizedAccessException("Worker token is missing session subject_id.");
        }
    }

    [McpServerTool(Name = "landbridge_pull_messages"), Description("Pull unread assignment prompts or answers for this worker session (records read receipt).")]
    public async Task<string> PullMessagesAsync(CancellationToken ct = default)
    {
        var msgs = await orchestrator.PullMessagesAsync("worker", scopeId: null, CurrentSessionId, ct);
        return JsonSerializer.Serialize(msgs);
    }

    [McpServerTool(Name = "landbridge_send_message"), Description("Send a report, plan, or blocking question back to the Lead.")]
    public async Task<string> SendMessageAsync(
        [Description("Message kind: report | plan | question.")] string kind,
        [Description("Message content.")] string body,
        [Description("Optional structured JSON metadata.")] string? structured_json = null,
        CancellationToken ct = default)
    {
        var normalizedKind = kind is "report" or "plan" or "question" ? kind : "report";
        var pubUrl = orchestrator.GetPublicServerUrl(httpContextAccessor.HttpContext);
        var msg = await orchestrator.SendMessageAsync(CurrentSessionId, "worker", normalizedKind, body, structured_json, pubUrl, ct);
        return JsonSerializer.Serialize(new { message_id = msg.Id, seq = msg.Seq });
    }

    [McpServerTool(Name = "landbridge_open_tunnel"), Description("Open a TCP byte-splice tunnel from this worker's runner port.")]
    public async Task<string> OpenTunnelAsync(
        [Description("Local port on this worker's machine.")] int target_port,
        CancellationToken ct = default)
    {
        var sid = CurrentSessionId;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var session = await db.Sessions.AsNoTracking().FirstAsync(s => s.Id == sid, ct);
        var (tunnel, grant, relayUrl) = await orchestrator.OpenTunnelAsync(
            session.ScopeId, session.RunnerId, target_port, sid, previewId: null, ct);
        return JsonSerializer.Serialize(new { tunnel_id = tunnel.Id, grant_token = grant, relay_ws_url = relayUrl });
    }

    [McpServerTool(Name = "landbridge_open_preview"), Description("Publish a local HTTP port on this worker's machine as a shareable HTTP preview.")]
    public async Task<string> OpenPreviewAsync(
        [Description("Local HTTP port on this worker's machine.")] int target_port,
        [Description("Whether preview is public without operator auth.")] bool is_public = true,
        CancellationToken ct = default)
    {
        var sid = CurrentSessionId;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var session = await db.Sessions.AsNoTracking().FirstAsync(s => s.Id == sid, ct);
        var preview = await orchestrator.OpenPreviewAsync(session.ScopeId, session.RunnerId, target_port, is_public, sid, ct);
        return JsonSerializer.Serialize(new { preview_id = preview.Id, slug = preview.Slug, is_public = preview.IsPublic });
    }

    [McpServerTool(Name = "landbridge_close_tunnel"), Description("Close a tunnel owned by this worker's scope.")]
    public async Task<string> CloseTunnelAsync(
        [Description("Target tunnel_id.")] Guid tunnel_id,
        CancellationToken ct = default)
    {
        var sid = CurrentSessionId;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var session = await db.Sessions.AsNoTracking().FirstAsync(s => s.Id == sid, ct);
        await orchestrator.CloseTunnelAsync(tunnel_id, session.ScopeId, ct);
        return """{"closed":true}""";
    }
}
