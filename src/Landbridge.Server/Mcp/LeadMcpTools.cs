using System.ComponentModel;
using System.Text.Json;
using ElectricSql;
using Landbridge.Contracts;
using Landbridge.Server.Data;
using Landbridge.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Landbridge.Server.Mcp;

[McpServerToolType]
public sealed class LeadMcpTools(
    SessionOrchestratorService orchestrator,
    IDbContextFactory<LandbridgeDbContext> dbFactory,
    IHttpContextAccessor httpContextAccessor,
    IElectricClient? electric = null)
{
    private Guid ResolveScopeId(Guid? explicitScopeId)
    {
        if (explicitScopeId is { } id && id != Guid.Empty)
        {
            return id;
        }

        var claim = httpContextAccessor.HttpContext?.User.FindFirst("subject_id")?.Value;
        if (Guid.TryParse(claim, out var tokenScopeId))
        {
            return tokenScopeId;
        }

        throw new InvalidOperationException("No scope_id bound to token; call landbridge_bind_scope first or pass scope_id.");
    }

    [McpServerTool(Name = "landbridge_bind_scope"), Description("Create a new isolated Lead scope or inspect an existing scope_id.")]
    public async Task<string> BindScopeAsync(
        [Description("Optional existing scope_id to attach to; omit to create a new scope.")] Guid? scope_id = null,
        [Description("Optional human-readable label for a new scope.")] string? label = null,
        CancellationToken ct = default)
    {
        var scope = await orchestrator.BindScopeAsync(scope_id, label, ct);
        return JsonSerializer.Serialize(new { scope_id = scope.Id, label = scope.Label });
    }

    [McpServerTool(Name = "landbridge_list_runners"), Description("List all enrolled fleet runners, their online status, kind (daemon or remote_acp), and capabilities.")]
    public async Task<string> ListRunnersAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var runners = await db.Runners.AsNoTracking().OrderBy(r => r.Label).ToListAsync(ct);
        return JsonSerializer.Serialize(runners.Select(r => new
        {
            runner_id = r.Id,
            r.Kind,
            r.Label,
            r.Os,
            r.Arch,
            r.Connected,
            r.LastSeenAt,
            capabilities = r.Capabilities is not null ? JsonDocument.Parse(r.Capabilities).RootElement.Clone() : (JsonElement?)null,
        }));
    }

    [McpServerTool(Name = "landbridge_create_session"), Description("Start a new worker ACP session on a specific runner_id and queue its initial message.")]
    public async Task<string> CreateSessionAsync(
        [Description("Target runner_id from landbridge_list_runners.")] Guid runner_id,
        [Description("Initial assignment message for the worker.")] string initial_message,
        [Description("Harness name (e.g. claude, codex, opencode, or remote).")] string? harness = null,
        [Description("Working directory on the runner (defaults to '/' for remote_acp).")] string? cwd = null,
        [Description("Optional display label for this session.")] string? label = null,
        [Description("Optional scope_id override.")] Guid? scope_id = null,
        CancellationToken ct = default)
    {
        var sid = ResolveScopeId(scope_id);
        var pubUrl = orchestrator.GetPublicServerUrl(httpContextAccessor.HttpContext);
        var session = await orchestrator.CreateSessionAsync(
            sid, runner_id, initial_message, harness, cwd, label, parentSessionId: null, pubUrl, ct);
        return JsonSerializer.Serialize(new
        {
            session_id = session.Id,
            scope_id = session.ScopeId,
            runner_id = session.RunnerId,
            harness = session.Harness,
            desired_state = session.DesiredState,
        });
    }

    [McpServerTool(Name = "landbridge_send_message"), Description("Send a message to an existing worker session and ring its ACP doorbell.")]
    public async Task<string> SendMessageAsync(
        [Description("Target session_id.")] Guid session_id,
        [Description("Message body.")] string body,
        [Description("Message kind: prompt | answer.")] string kind = "prompt",
        CancellationToken ct = default)
    {
        var pubUrl = orchestrator.GetPublicServerUrl(httpContextAccessor.HttpContext);
        var msg = await orchestrator.SendMessageAsync(session_id, "lead", kind, body, structuredJson: null, pubUrl, ct);
        return JsonSerializer.Serialize(new { message_id = msg.Id, seq = msg.Seq });
    }

    [McpServerTool(Name = "landbridge_pull_messages"), Description("Pull unread worker reports, plans, or questions (stamping read receipts).")]
    public async Task<string> PullMessagesAsync(
        [Description("Optional session_id filter.")] Guid? session_id = null,
        [Description("Optional scope_id override.")] Guid? scope_id = null,
        CancellationToken ct = default)
    {
        var sid = ResolveScopeId(scope_id);
        var msgs = await orchestrator.PullMessagesAsync("lead", sid, session_id, ct);
        return JsonSerializer.Serialize(msgs, new JsonSerializerOptions { WriteIndented = false });
    }

    [McpServerTool(Name = "landbridge_list_attention"), Description("List open attention items (permission requests, worker questions, faults) in this scope.")]
    public async Task<string> ListAttentionAsync(
        [Description("Optional scope_id override.")] Guid? scope_id = null,
        CancellationToken ct = default)
    {
        var sid = ResolveScopeId(scope_id);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var items = await db.AttentionItems
            .AsNoTracking()
            .Where(a => a.ScopeId == sid && a.Status == "open")
            .OrderBy(a => a.CreatedAt)
            .ToListAsync(ct);

        return JsonSerializer.Serialize(items.Select(a => new
        {
            attention_id = a.Id,
            a.SessionId,
            a.RunnerId,
            a.Kind,
            a.Title,
            payload = a.Payload is not null ? JsonDocument.Parse(a.Payload).RootElement.Clone() : (JsonElement?)null,
            a.CreatedAt,
        }));
    }

    [McpServerTool(Name = "landbridge_watch_attention"), Description("Wait reactively until an open attention item or unread worker message arrives in this scope.")]
    public async Task<string> WatchAttentionAsync(
        [Description("Maximum seconds to wait (1-60).")] int timeout_sec = 15,
        [Description("Optional scope_id override.")] Guid? scope_id = null,
        CancellationToken ct = default)
    {
        var sid = ResolveScopeId(scope_id);
        var clamped = Math.Clamp(timeout_sec, 1, 60);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(clamped));

        if (electric is not null)
        {
            try
            {
                var shape = electric.GetShape(
                    new ShapeStreamOptions
                    {
                        Table = "attention_items",
                        Where = "scope_id = $1 AND status = 'open'",
                        WhereParams = [sid.ToString()],
                    },
                    LandbridgeJsonContext.Default.AttentionItemShapeRow);

                var found = await WaitForFirstRowsAsync(shape, cts.Token);
                return JsonSerializer.Serialize(found.OrderBy(x => x.CreatedAt).ToList());
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return "[]";
            }
            catch
            {
                // Fall back to direct check if Electric sidecar is not configured in unit test
            }
        }

        return await ListAttentionAsync(sid, ct);
    }

    private static async Task<IReadOnlyList<TRow>> WaitForFirstRowsAsync<TRow>(Shape<TRow> shape, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<TRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = shape.Rows().Subscribe(new NonEmptyObserver<TRow>(tcs));
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        return await tcs.Task.ConfigureAwait(false);
    }

    private sealed class NonEmptyObserver<TRow>(TaskCompletionSource<IReadOnlyList<TRow>> tcs) : IObserver<IReadOnlyList<TRow>>
    {
        public void OnCompleted() => tcs.TrySetResult([]);
        public void OnError(Exception error) => tcs.TrySetException(error);
        public void OnNext(IReadOnlyList<TRow> value)
        {
            if (value.Count > 0)
            {
                tcs.TrySetResult(value);
            }
        }
    }

    [McpServerTool(Name = "landbridge_resolve_attention"), Description("Approve/deny a permission request or answer a worker question.")]
    public async Task<string> ResolveAttentionAsync(
        [Description("Target attention_id.")] Guid attention_id,
        [Description("Decision: approve | deny | answer | dismiss.")] string decision,
        [Description("Optional specific ACP permission option_id.")] string? option_id = null,
        [Description("Answer text when resolving a worker_question.")] string? answer = null,
        [Description("Optional scope_id override.")] Guid? scope_id = null,
        CancellationToken ct = default)
    {
        var sid = ResolveScopeId(scope_id);
        var pubUrl = orchestrator.GetPublicServerUrl(httpContextAccessor.HttpContext);
        var (resolved, _) = await orchestrator.ResolveAttentionAsync(attention_id, decision, option_id, answer, sid, pubUrl, ct);
        return resolved ? """{"resolved":true}""" : """{"resolved":false}""";
    }

    [McpServerTool(Name = "landbridge_stop_session"), Description("Stop a worker session, cancel any in-flight ACP turn, and close its tunnels/previews.")]
    public async Task<string> StopSessionAsync(
        [Description("Target session_id.")] Guid session_id,
        [Description("Optional scope_id override.")] Guid? scope_id = null,
        CancellationToken ct = default)
    {
        var sid = ResolveScopeId(scope_id);
        await orchestrator.StopSessionAsync(session_id, sid, ct);
        return """{"stopped":true}""";
    }

    [McpServerTool(Name = "landbridge_open_tunnel"), Description("Open an authenticated TCP byte-splice tunnel to a runner port via Landbridge.Relay.")]
    public async Task<string> OpenTunnelAsync(
        [Description("Target runner_id.")] Guid runner_id,
        [Description("Target localhost TCP port on that runner.")] int target_port,
        [Description("Optional associated session_id.")] Guid? session_id = null,
        [Description("Optional scope_id override.")] Guid? scope_id = null,
        CancellationToken ct = default)
    {
        var sid = ResolveScopeId(scope_id);
        var (tunnel, grant, relayUrl) = await orchestrator.OpenTunnelAsync(sid, runner_id, target_port, session_id, previewId: null, ct);
        return JsonSerializer.Serialize(new { tunnel_id = tunnel.Id, grant_token = grant, relay_ws_url = relayUrl });
    }

    [McpServerTool(Name = "landbridge_open_preview"), Description("Create a shareable HTTP preview route for a runner's HTTP port.")]
    public async Task<string> OpenPreviewAsync(
        [Description("Target runner_id.")] Guid runner_id,
        [Description("Target HTTP port on that runner.")] int target_port,
        [Description("Whether the preview URL is public without operator auth.")] bool is_public = true,
        [Description("Optional associated session_id.")] Guid? session_id = null,
        [Description("Optional scope_id override.")] Guid? scope_id = null,
        CancellationToken ct = default)
    {
        var sid = ResolveScopeId(scope_id);
        var preview = await orchestrator.OpenPreviewAsync(sid, runner_id, target_port, is_public, session_id, ct);
        return JsonSerializer.Serialize(new { preview_id = preview.Id, slug = preview.Slug, is_public = preview.IsPublic });
    }

    [McpServerTool(Name = "landbridge_close_tunnel"), Description("Close an open tunnel.")]
    public async Task<string> CloseTunnelAsync(
        [Description("Target tunnel_id.")] Guid tunnel_id,
        [Description("Optional scope_id override.")] Guid? scope_id = null,
        CancellationToken ct = default)
    {
        var sid = ResolveScopeId(scope_id);
        await orchestrator.CloseTunnelAsync(tunnel_id, sid, ct);
        return """{"closed":true}""";
    }
}
