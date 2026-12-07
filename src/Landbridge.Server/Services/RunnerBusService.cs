using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Landbridge.Server.Services;

public interface IRemoteAcpDispatcher
{
    Task DispatchToRemoteRunnerAsync(RunnerEnvelope envelope, CancellationToken ct);
}

public sealed class RunnerBusService(
    IDbContextFactory<LandbridgeDbContext> dbFactory,
    CredentialService credentials,
    IHttpClientFactory httpClientFactory,
    IServiceProvider services,
    IConfiguration configuration,
    ILogger<RunnerBusService> logger)
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, TaskCompletionSource>> _waiters = new();
    private readonly ConcurrentDictionary<Guid, int> _activeConnections = new();

    public async Task<RunnerEnvelope> EnqueueToRunnerAsync(
        Guid runnerId,
        string module,
        string type,
        JsonElement payload,
        string? traceparent = null,
        CancellationToken ct = default)
    {
        var tp = traceparent ?? Activity.Current?.Id;
        var entity = new RunnerEnvelopeEntity
        {
            Id = Guid.CreateVersion7(),
            RunnerId = runnerId,
            Direction = "to_runner",
            Module = module,
            Type = type,
            Payload = payload.GetRawText(),
            Traceparent = tp,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        string runnerKind;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            runnerKind = await db.Runners
                .Where(r => r.Id == runnerId)
                .Select(r => r.Kind)
                .FirstOrDefaultAsync(ct) ?? "daemon";

            if (runnerKind == "remote_acp")
            {
                entity.AckedAt = entity.CreatedAt;
            }

            db.RunnerEnvelopes.Add(entity);
            await db.SaveChangesAsync(ct);
        }

        var dto = new RunnerEnvelope(
            entity.Seq,
            entity.Id,
            entity.RunnerId,
            entity.Direction,
            entity.Module,
            entity.Type,
            payload.Clone(),
            entity.Traceparent,
            entity.CreatedAt);

        if (runnerKind == "remote_acp")
        {
            var remoteDispatcher = services.GetService<IRemoteAcpDispatcher>();
            if (remoteDispatcher is not null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await remoteDispatcher.DispatchToRemoteRunnerAsync(dto, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Remote ACP dispatch failed for runner {RunnerId} ({Type})", runnerId, type);
                    }
                });
            }
        }
        else
        {
            NotifyRunner(runnerId);
        }

        return dto;
    }

    public async Task<IReadOnlyList<RunnerEnvelope>> ReadPendingForRunnerAsync(Guid runnerId, long afterSeq, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.RunnerEnvelopes
            .AsNoTracking()
            .Where(e => e.RunnerId == runnerId && e.Direction == "to_runner" && e.Seq > afterSeq && e.AckedAt == null)
            .OrderBy(e => e.Seq)
            .Take(100)
            .ToListAsync(ct);

        var list = new List<RunnerEnvelope>(rows.Count);
        foreach (var r in rows)
        {
            using var doc = JsonDocument.Parse(r.Payload);
            list.Add(new RunnerEnvelope(
                r.Seq,
                r.Id,
                r.RunnerId,
                r.Direction,
                r.Module,
                r.Type,
                doc.RootElement.Clone(),
                r.Traceparent,
                r.CreatedAt));
        }

        return list;
    }

    public async Task WaitForWakeOrTimeoutAsync(Guid runnerId, TimeSpan timeout, CancellationToken ct)
    {
        var waiterId = Guid.NewGuid();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dict = _waiters.GetOrAdd(runnerId, _ => new ConcurrentDictionary<Guid, TaskCompletionSource>());
        dict[waiterId] = tcs;

        try
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeout, delayCts.Token));
            if (completed == tcs.Task)
            {
                await delayCts.CancelAsync();
            }
        }
        finally
        {
            dict.TryRemove(waiterId, out _);
        }
    }

    public async Task OnRunnerStreamOpenedAsync(Guid runnerId, CancellationToken ct)
    {
        _activeConnections.AddOrUpdate(runnerId, 1, (_, count) => count + 1);
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Runners
            .Where(r => r.Id == runnerId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Connected, true)
                .SetProperty(r => r.LastSeenAt, now), ct);
    }

    public async Task OnRunnerStreamClosedAsync(Guid runnerId)
    {
        var remaining = _activeConnections.AddOrUpdate(runnerId, 0, (_, count) => Math.Max(0, count - 1));
        if (remaining > 0)
        {
            return;
        }

        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        await db.Runners
            .Where(r => r.Id == runnerId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Connected, false), CancellationToken.None);
    }

    public async Task<string?> ProcessOutboxBatchAsync(Guid runnerId, RunnerOutboxBatch batch, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        string? authoritativeLabel = null;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            if (batch.AckUpToSeq > 0)
            {
                await db.RunnerEnvelopes
                    .Where(e => e.RunnerId == runnerId && e.Direction == "to_runner" && e.Seq <= batch.AckUpToSeq && e.AckedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.AckedAt, now), ct);
            }

            var runner = await db.Runners.FirstOrDefaultAsync(r => r.Id == runnerId, ct);
            if (runner is not null)
            {
                runner.LastSeenAt = now;
                runner.Connected = true;
                if (!string.IsNullOrWhiteSpace(batch.Label))
                {
                    runner.Label = OnboardingService.SanitizeDisplayLabel(batch.Label, runner.Label);
                }

                if (!string.IsNullOrEmpty(batch.Os))
                {
                    runner.Os = batch.Os;
                }

                if (!string.IsNullOrEmpty(batch.Arch))
                {
                    runner.Arch = batch.Arch;
                }

                if (batch.Capabilities is not null)
                {
                    runner.Capabilities = JsonSerializer.Serialize(
                        batch.Capabilities,
                        LandbridgeJsonContext.Default.DictionaryStringJsonElement);
                }

                await db.SaveChangesAsync(ct);
                authoritativeLabel = runner.Label;
            }
        }

        foreach (var ev in batch.Events)
        {
            await ProcessOutboundEventAsync(runnerId, ev, ct);
        }

        return authoritativeLabel;
    }

    public async Task ProcessOutboundEventAsync(Guid runnerId, RunnerOutboundEvent ev, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            // Idempotency guard on event ID
            var exists = await db.RunnerEnvelopes.AnyAsync(x => x.Id == ev.Id, ct);
            if (exists)
            {
                return;
            }

            db.RunnerEnvelopes.Add(new RunnerEnvelopeEntity
            {
                Id = ev.Id,
                RunnerId = runnerId,
                Direction = "from_runner",
                Module = ev.Module,
                Type = ev.Type,
                Payload = ev.Payload.GetRawText(),
                Traceparent = ev.Traceparent,
                CreatedAt = now,
                AckedAt = now,
            });
            await db.SaveChangesAsync(ct);
        }

        switch (ev.Type)
        {
            case "acp.state":
                {
                    var state = JsonSerializer.Deserialize(ev.Payload, LandbridgeJsonContext.Default.AcpStateEvent);
                    if (state is not null)
                    {
                        await ApplyAcpStateAsync(runnerId, state, ev.Traceparent, ct);
                    }
                    break;
                }

            case "acp.permission_request":
                {
                    var perm = JsonSerializer.Deserialize(ev.Payload, LandbridgeJsonContext.Default.AcpPermissionRequestEvent);
                    if (perm is not null)
                    {
                        await HandlePermissionRequestAsync(runnerId, perm, ev.Traceparent, ct);
                    }
                    break;
                }

            case "acp.usage":
                {
                    var usage = JsonSerializer.Deserialize(ev.Payload, LandbridgeJsonContext.Default.AcpUsageEvent);
                    if (usage is not null)
                    {
                        await using var db = await dbFactory.CreateDbContextAsync(ct);
                        var session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == usage.SessionId, ct);
                        if (session is not null)
                        {
                            session.InputTokens = Math.Max(session.InputTokens, usage.InputTokens);
                            session.OutputTokens = Math.Max(session.OutputTokens, usage.OutputTokens);
                            if (usage.CostUsd is not null)
                            {
                                session.CostUsd = usage.CostUsd;
                            }

                            session.UpdatedAt = now;
                            await db.SaveChangesAsync(ct);
                        }
                    }
                    break;
                }

            case "acp.tool_span":
                {
                    var tool = JsonSerializer.Deserialize(ev.Payload, LandbridgeJsonContext.Default.AcpToolSpanEvent);
                    if (tool is not null)
                    {
                        await RecordToolSpanAsync(runnerId, tool, ev.Traceparent, ct);
                    }
                    break;
                }

            case "tunnel.state":
                {
                    var tun = JsonSerializer.Deserialize(ev.Payload, LandbridgeJsonContext.Default.TunnelStateEvent);
                    if (tun is not null && tun.Status == "closed")
                    {
                        await using var db = await dbFactory.CreateDbContextAsync(ct);
                        await db.Tunnels
                            .Where(t => t.Id == tun.TunnelId && t.Status != "closed")
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(t => t.Status, "closed")
                                .SetProperty(t => t.ClosedAt, now), ct);
                    }
                    break;
                }
        }
    }

    private async Task ApplyAcpStateAsync(Guid runnerId, AcpStateEvent state, string? traceparent, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == state.SessionId, ct);
        if (session is null)
        {
            return;
        }

        session.ObservedState = state.ObservedState;
        if (!string.IsNullOrEmpty(state.HarnessSessionRef))
        {
            session.HarnessSessionRef = state.HarnessSessionRef;
        }

        if (state.Error is not null)
        {
            session.ErrorDetail = state.Error;
        }

        session.UpdatedAt = now;

        if (state.ObservedState == "faulted")
        {
            db.AttentionItems.Add(new AttentionItemEntity
            {
                Id = Guid.CreateVersion7(),
                ScopeId = session.ScopeId,
                RunnerId = runnerId,
                SessionId = session.Id,
                Kind = "session_fault",
                Status = "open",
                Title = $"Session faulted: {session.Label ?? session.Harness}",
                Payload = JsonSerializer.Serialize(state, LandbridgeJsonContext.Default.AcpStateEvent),
                Traceparent = traceparent,
                CreatedAt = now,
            });
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task HandlePermissionRequestAsync(
        Guid runnerId,
        AcpPermissionRequestEvent perm,
        string? traceparent,
        CancellationToken ct)
    {
        Guid scopeId;
        string harness;
        string cwd;
        string? approvedPlan;
        string? latestPrompt;
        string? webhookUrl;

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == perm.SessionId, ct);
            if (session is null)
            {
                return;
            }

            scopeId = session.ScopeId;
            harness = session.Harness;
            cwd = session.Cwd;
            approvedPlan = session.ApprovedPlan;

            latestPrompt = await db.SessionMessages
                .AsNoTracking()
                .Where(m => m.SessionId == session.Id && (m.Sender == "lead" || m.Sender == "human"))
                .OrderByDescending(m => m.Seq)
                .Select(m => m.Body)
                .FirstOrDefaultAsync(ct);

            var scope = await db.Scopes.AsNoTracking().FirstOrDefaultAsync(s => s.Id == scopeId, ct);
            webhookUrl = scope?.ClassifierWebhookUrl;
            if (string.IsNullOrWhiteSpace(webhookUrl))
            {
                var setting = await db.SystemSettings
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Key == "classifier_webhook_url", ct);
                webhookUrl = setting is not null
                    ? setting.Value
                    : configuration["Landbridge:ClassifierWebhookUrl"];
            }
        }

        if (!string.IsNullOrWhiteSpace(webhookUrl))
        {
            var classifyReq = new ClassifyRequest(
                perm.SessionId,
                scopeId,
                runnerId,
                harness,
                cwd,
                perm.Tool,
                perm.ToolKind,
                perm.Input,
                perm.Options,
                latestPrompt,
                approvedPlan);

            bool approvedByClassifier = await TryClassifyAsync(webhookUrl, classifyReq, ct);
            if (approvedByClassifier)
            {
                var allowOption = perm.Options.FirstOrDefault(o =>
                        o.Kind.Contains("allow_once", StringComparison.OrdinalIgnoreCase) ||
                        o.OptionId.Contains("allow_once", StringComparison.OrdinalIgnoreCase))
                    ?? perm.Options.FirstOrDefault(o =>
                        o.Kind.Contains("allow", StringComparison.OrdinalIgnoreCase) ||
                        o.OptionId.Contains("allow", StringComparison.OrdinalIgnoreCase))
                    ?? perm.Options.FirstOrDefault();

                if (allowOption is not null)
                {
                    var verdict = new AcpPermissionVerdictPayload(perm.SessionId, perm.RequestId, allowOption.OptionId, Cancelled: false);
                    var json = JsonSerializer.SerializeToElement(verdict, LandbridgeJsonContext.Default.AcpPermissionVerdictPayload);
                    await EnqueueToRunnerAsync(runnerId, "acp", "acp.permission_verdict", json, traceparent, ct);
                    return;
                }
            }
            // Note: Deny (approved == false), error, or timeout deliberately bubbles up as an Ask!
        }

        var now = DateTimeOffset.UtcNow;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == perm.SessionId, ct);
            if (session is not null)
            {
                session.ObservedState = "waiting_permission";
                session.UpdatedAt = now;
            }

            db.AttentionItems.Add(new AttentionItemEntity
            {
                Id = perm.RequestId,
                ScopeId = scopeId,
                RunnerId = runnerId,
                SessionId = perm.SessionId,
                Kind = "permission_request",
                Status = "open",
                Title = $"Permission requested: {perm.Tool}",
                Payload = JsonSerializer.Serialize(perm, LandbridgeJsonContext.Default.AcpPermissionRequestEvent),
                Traceparent = traceparent,
                CreatedAt = now,
            });

            await db.SaveChangesAsync(ct);
        }
    }

    private async Task<bool> TryClassifyAsync(
        string webhookUrl,
        ClassifyRequest req,
        CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            var client = httpClientFactory.CreateClient("ClassifierWebhook");
            using var resp = await client.PostAsJsonAsync(webhookUrl, req, LandbridgeJsonContext.Default.ClassifyRequest, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }

            var result = await resp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.ClassifyResponse, cts.Token);
            return result?.Approved == true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Classifier webhook {Url} failed; bubbling up as Ask", webhookUrl);
            return false;
        }
    }

    private async Task RecordToolSpanAsync(Guid runnerId, AcpToolSpanEvent tool, string? traceparent, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == tool.SessionId, ct);
        if (session is null)
        {
            return;
        }

        string traceId = ActivityTraceId.CreateRandom().ToHexString();
        string? parentSpanId = null;
        if (!string.IsNullOrEmpty(traceparent) && ActivityContext.TryParse(traceparent, null, out var parsed))
        {
            traceId = parsed.TraceId.ToHexString();
            parentSpanId = parsed.SpanId.ToHexString();
        }

        var spanId = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{tool.SessionId}:{tool.ToolCallId}:{tool.Status}")))[..16];

        var existing = await db.TelemetrySpans.FirstOrDefaultAsync(s => s.SpanId == spanId, ct);
        if (existing is null)
        {
            db.TelemetrySpans.Add(new TelemetrySpanEntity
            {
                SpanId = spanId,
                TraceId = traceId,
                ParentSpanId = parentSpanId,
                ScopeId = session.ScopeId,
                RunnerId = runnerId,
                SessionId = session.Id,
                ServiceName = "acp-harness",
                SourceNode = $"runner:{runnerId}",
                TargetNode = $"session:{session.Id}",
                Name = $"tool:{tool.Title}",
                Kind = "Internal",
                StartTime = DateTimeOffset.UtcNow.AddMilliseconds(-tool.DurationMs),
                DurationMs = tool.DurationMs,
                Status = tool.Status,
                Attributes = tool.InputJson,
            });
            await db.SaveChangesAsync(ct);
        }
    }

    public Task<string?> GetRemoteAcpAuthHeaderAsync(Guid runnerId, CancellationToken ct) =>
        credentials.GetRemoteAcpSecretAsync(runnerId, ct);

    private void NotifyRunner(Guid runnerId)
    {
        if (_waiters.TryGetValue(runnerId, out var dict))
        {
            foreach (var (_, tcs) in dict)
            {
                tcs.TrySetResult();
            }
        }
    }
}
