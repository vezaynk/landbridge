using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Landbridge.Server.Services;

public sealed class SessionOrchestratorService(
    IDbContextFactory<LandbridgeDbContext> dbFactory,
    CredentialService credentials,
    RunnerBusService bus,
    IConfiguration configuration)
{
    public static readonly ActivitySource ActivitySource = new("Landbridge");

    public string GetPublicServerUrl(HttpContext? httpContext = null)
    {
        var configured = configuration["Landbridge:PublicServerUrl"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.TrimEnd('/');
        }

        if (httpContext is not null)
        {
            return $"{httpContext.Request.Scheme}://{httpContext.Request.Host}";
        }

        return "http://127.0.0.1:5050";
    }

    public string GetPublicRelayWsUrl()
    {
        var configured = configuration["Landbridge:RelayWsUrl"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.TrimEnd('/');
        }

        return "ws://127.0.0.1:5100/tunnel";
    }

    public async Task<ScopeEntity> BindScopeAsync(Guid? scopeId, string? label, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (scopeId is { } id)
        {
            var existing = await db.Scopes.FirstOrDefaultAsync(s => s.Id == id && s.ArchivedAt == null, ct)
                ?? throw new InvalidOperationException($"Scope {id} not found.");
            return existing;
        }

        var scope = new ScopeEntity
        {
            Id = Guid.CreateVersion7(),
            Label = string.IsNullOrWhiteSpace(label) ? $"scope-{DateTimeOffset.UtcNow:HHmmss}" : label,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Scopes.Add(scope);
        await db.SaveChangesAsync(ct);
        return scope;
    }

    public async Task<SessionEntity> CreateSessionAsync(
        Guid scopeId,
        Guid runnerId,
        string initialMessage,
        string? harness,
        string? cwd,
        string? label,
        Guid? parentSessionId,
        string publicServerUrl,
        CancellationToken ct)
    {
        using var activity = ActivitySource.StartActivity("session.create", ActivityKind.Server);

        RunnerEntity runner;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            runner = await db.Runners.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runnerId, ct)
                ?? throw new InvalidOperationException($"Runner {runnerId} does not exist.");
        }

        var sessionId = Guid.CreateVersion7();
        activity?.SetTag("landbridge.scope_id", scopeId.ToString());
        activity?.SetTag("landbridge.runner_id", runnerId.ToString());
        activity?.SetTag("landbridge.session_id", sessionId.ToString());
        activity?.SetTag("landbridge.source_node", $"lead:{scopeId}");
        activity?.SetTag("landbridge.target_node", $"runner:{runnerId}");

        var resolvedHarness = !string.IsNullOrWhiteSpace(harness)
            ? harness
            : runner.Kind == "remote_acp" ? "remote" : "default";
        var resolvedCwd = !string.IsNullOrWhiteSpace(cwd) ? cwd : "/";
        var now = DateTimeOffset.UtcNow;

        var (_, workerToken) = await credentials.MintCredentialAsync("worker", sessionId, $"worker:{sessionId}", ct: ct);

        var session = new SessionEntity
        {
            Id = sessionId,
            ScopeId = scopeId,
            RunnerId = runnerId,
            ParentSessionId = parentSessionId,
            Harness = resolvedHarness,
            Cwd = resolvedCwd,
            Label = label ?? resolvedHarness,
            DesiredState = "running",
            ObservedState = "starting",
            CreatedAt = now,
            UpdatedAt = now,
        };

        var msg = new SessionMessageEntity
        {
            Id = Guid.CreateVersion7(),
            SessionId = sessionId,
            Sender = "lead",
            Kind = "prompt",
            Body = initialMessage,
            Traceparent = activity?.Id,
            CreatedAt = now,
        };

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.Sessions.Add(session);
            db.SessionMessages.Add(msg);
            await db.SaveChangesAsync(ct);
        }

        string? remoteAuth = runner.Kind == "remote_acp"
            ? await credentials.GetRemoteAcpSecretAsync(runnerId, ct)
            : null;

        var workerMcpUrl = $"{publicServerUrl.TrimEnd('/')}/mcp/worker";
        var startPayload = new AcpStartPayload(
            sessionId,
            resolvedHarness,
            resolvedCwd,
            ResumeRef: null,
            workerMcpUrl,
            workerToken,
            runner.EndpointUrl,
            remoteAuth);

        await bus.EnqueueToRunnerAsync(
            runnerId,
            "acp",
            "acp.start",
            JsonSerializer.SerializeToElement(startPayload, LandbridgeJsonContext.Default.AcpStartPayload),
            activity?.Id,
            ct);

        var wakePayload = new AcpWakePayload(
            sessionId,
            resolvedHarness,
            resolvedCwd,
            ResumeRef: null,
            workerMcpUrl,
            workerToken,
            runner.EndpointUrl,
            remoteAuth);

        await bus.EnqueueToRunnerAsync(
            runnerId,
            "acp",
            "acp.wake",
            JsonSerializer.SerializeToElement(wakePayload, LandbridgeJsonContext.Default.AcpWakePayload),
            activity?.Id,
            ct);

        return session;
    }

    public async Task<SessionMessageEntity> SendMessageAsync(
        Guid sessionId,
        string sender,
        string kind,
        string body,
        string? structuredJson,
        string publicServerUrl,
        CancellationToken ct)
    {
        using var activity = ActivitySource.StartActivity($"message.{sender}.{kind}", ActivityKind.Server);
        var now = DateTimeOffset.UtcNow;

        SessionEntity session;
        RunnerEntity runner;
        SessionMessageEntity msg;

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct)
                ?? throw new InvalidOperationException($"Session {sessionId} not found.");
            runner = await db.Runners.AsNoTracking().FirstAsync(r => r.Id == session.RunnerId, ct);

            activity?.SetTag("landbridge.scope_id", session.ScopeId.ToString());
            activity?.SetTag("landbridge.runner_id", session.RunnerId.ToString());
            activity?.SetTag("landbridge.session_id", session.Id.ToString());
            activity?.SetTag("landbridge.source_node", sender == "worker" ? $"session:{session.Id}" : $"lead:{session.ScopeId}");
            activity?.SetTag("landbridge.target_node", sender == "worker" ? $"lead:{session.ScopeId}" : $"session:{session.Id}");

            msg = new SessionMessageEntity
            {
                Id = Guid.CreateVersion7(),
                SessionId = sessionId,
                Sender = sender,
                Kind = kind,
                Body = body,
                Structured = structuredJson,
                Traceparent = activity?.Id,
                CreatedAt = now,
            };
            db.SessionMessages.Add(msg);

            if (sender is "lead" or "human")
            {
                session.DesiredState = "running";
                session.UpdatedAt = now;
            }
            else if (sender == "worker" && kind is "question" or "plan")
            {
                var attKind = kind == "plan" ? "plan_approval" : "worker_question";
                var attTitle = kind == "plan"
                    ? $"Plan proposed by {session.Label ?? session.Harness}"
                    : $"Question from {session.Label ?? session.Harness}";

                db.AttentionItems.Add(new AttentionItemEntity
                {
                    Id = Guid.CreateVersion7(),
                    ScopeId = session.ScopeId,
                    RunnerId = session.RunnerId,
                    SessionId = session.Id,
                    Kind = attKind,
                    Status = "open",
                    Title = attTitle,
                    Payload = JsonSerializer.Serialize(
                        new Dictionary<string, string> { ["message_id"] = msg.Id.ToString(), ["body"] = body },
                        LandbridgeJsonContext.Default.DictionaryStringString),
                    Traceparent = activity?.Id,
                    CreatedAt = now,
                });
            }

            await db.SaveChangesAsync(ct);
        }

        if (sender is "lead" or "human")
        {
            var (_, workerToken) = await credentials.MintCredentialAsync("worker", sessionId, $"worker:{sessionId}", ct: ct);
            string? remoteAuth = runner.Kind == "remote_acp"
                ? await credentials.GetRemoteAcpSecretAsync(runner.Id, ct)
                : null;

            var wakePayload = new AcpWakePayload(
                sessionId,
                session.Harness,
                session.Cwd,
                session.HarnessSessionRef,
                $"{publicServerUrl.TrimEnd('/')}/mcp/worker",
                workerToken,
                runner.EndpointUrl,
                remoteAuth);

            await bus.EnqueueToRunnerAsync(
                session.RunnerId,
                "acp",
                "acp.wake",
                JsonSerializer.SerializeToElement(wakePayload, LandbridgeJsonContext.Default.AcpWakePayload),
                activity?.Id,
                ct);
        }

        return msg;
    }

    public async Task<IReadOnlyList<SessionMessageShapeRow>> PullMessagesAsync(
        string readerRole,
        Guid? scopeId,
        Guid? sessionId,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        IQueryable<SessionMessageEntity> query = db.SessionMessages.Where(m => m.ReadAt == null);

        if (readerRole == "worker")
        {
            var sid = sessionId ?? throw new InvalidOperationException("Worker pull requires sessionId.");
            query = query.Where(m => m.SessionId == sid && (m.Sender == "lead" || m.Sender == "human"));
        }
        else
        {
            var scId = scopeId ?? throw new InvalidOperationException("Lead pull requires scopeId.");
            var scopeSessionIds = db.Sessions.Where(s => s.ScopeId == scId).Select(s => s.Id);
            query = query.Where(m => scopeSessionIds.Contains(m.SessionId) && m.Sender == "worker");
            if (sessionId is { } filterSid)
            {
                query = query.Where(m => m.SessionId == filterSid);
            }
        }

        var rows = await query.OrderBy(m => m.Seq).ToListAsync(ct);
        foreach (var r in rows)
        {
            r.ReadAt = now;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return rows.Select(r => new SessionMessageShapeRow(
            r.Seq,
            r.Id,
            r.SessionId,
            r.Sender,
            r.Kind,
            r.Body,
            r.Structured is not null ? JsonDocument.Parse(r.Structured).RootElement.Clone() : null,
            r.Traceparent,
            r.CreatedAt,
            r.ReadAt)).ToList();
    }

    public async Task ResolveAttentionAsync(
        Guid attentionId,
        string decision,
        string? optionId,
        string? answer,
        Guid? callerScopeId,
        string publicServerUrl,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        AttentionItemEntity item;

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            item = await db.AttentionItems.FirstOrDefaultAsync(a => a.Id == attentionId, ct)
                ?? throw new InvalidOperationException($"Attention item {attentionId} not found.");

            if (callerScopeId is { } requiredScope && item.ScopeId != requiredScope)
            {
                throw new UnauthorizedAccessException("Attention item does not belong to caller scope.");
            }

            if (item.Status != "open")
            {
                return;
            }

            item.Status = "resolved";
            item.ResolvedAt = now;
            item.Resolution = JsonSerializer.Serialize(
                new Dictionary<string, string>
                {
                    ["decision"] = decision,
                    ["option_id"] = optionId ?? "",
                    ["answer"] = answer ?? "",
                },
                LandbridgeJsonContext.Default.DictionaryStringString);

            if (item.Kind == "device_approval")
            {
                await HandleDeviceApprovalInTransactionAsync(db, item, decision, now, ct);
            }
            else if (item.Kind == "plan_approval" && item.SessionId is { } planSessId &&
                     (string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(decision, "allow", StringComparison.OrdinalIgnoreCase)))
            {
                var planBody = ExtractPayloadField(item.Payload, "body");
                if (!string.IsNullOrEmpty(planBody))
                {
                    var sess = await db.Sessions.FirstOrDefaultAsync(s => s.Id == planSessId, ct);
                    if (sess is not null)
                    {
                        sess.ApprovedPlan = planBody;
                        sess.ApprovedPlanAt = now;
                        sess.UpdatedAt = now;
                    }
                }
            }

            await db.SaveChangesAsync(ct);
        }

        if (item.Kind == "permission_request" && item.RunnerId is { } runnerId && item.SessionId is { } sessionId)
        {
            bool allow = string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(decision, "allow", StringComparison.OrdinalIgnoreCase);

            string? chosenOption = optionId;
            if (string.IsNullOrEmpty(chosenOption) && item.Payload is not null)
            {
                var reqEvent = JsonSerializer.Deserialize(item.Payload, LandbridgeJsonContext.Default.AcpPermissionRequestEvent);
                if (reqEvent is not null)
                {
                    chosenOption = allow
                        ? (reqEvent.Options.FirstOrDefault(o => o.Kind.Contains("allow", StringComparison.OrdinalIgnoreCase)) ?? reqEvent.Options.FirstOrDefault())?.OptionId
                        : (reqEvent.Options.FirstOrDefault(o => o.Kind.Contains("reject", StringComparison.OrdinalIgnoreCase) || o.Kind.Contains("deny", StringComparison.OrdinalIgnoreCase)) ?? reqEvent.Options.LastOrDefault())?.OptionId;
                }
            }

            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                await db.Sessions
                    .Where(s => s.Id == sessionId && s.ObservedState == "waiting_permission")
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.ObservedState, "busy").SetProperty(x => x.UpdatedAt, now), ct);
            }

            var verdict = new AcpPermissionVerdictPayload(sessionId, item.Id, chosenOption, Cancelled: !allow && string.IsNullOrEmpty(chosenOption));
            await bus.EnqueueToRunnerAsync(
                runnerId,
                "acp",
                "acp.permission_verdict",
                JsonSerializer.SerializeToElement(verdict, LandbridgeJsonContext.Default.AcpPermissionVerdictPayload),
                item.Traceparent,
                ct);
        }
        else if (item.Kind == "plan_approval" && item.SessionId is { } pSessionId)
        {
            bool approved = string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(decision, "allow", StringComparison.OrdinalIgnoreCase);
            var replyText = !string.IsNullOrWhiteSpace(answer)
                ? answer
                : (approved ? "Plan approved. Proceed with execution." : "Plan rejected. Please revise your plan.");
            await SendMessageAsync(
                pSessionId,
                callerScopeId.HasValue ? "lead" : "human",
                "answer",
                replyText,
                structuredJson: null,
                publicServerUrl,
                ct);
        }
        else if (item.Kind == "worker_question" && item.SessionId is { } qSessionId && !string.IsNullOrWhiteSpace(answer))
        {
            await SendMessageAsync(
                qSessionId,
                callerScopeId.HasValue ? "lead" : "human",
                "answer",
                answer,
                structuredJson: null,
                publicServerUrl,
                ct);
        }
    }

    private static string? ExtractPayloadField(string? payloadJson, string field)
    {
        if (string.IsNullOrEmpty(payloadJson))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(payloadJson);
        return doc.RootElement.TryGetProperty(field, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static async Task HandleDeviceApprovalInTransactionAsync(
        LandbridgeDbContext db,
        AttentionItemEntity item,
        string decision,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (item.Payload is null)
        {
            return;
        }

        using var doc = JsonDocument.Parse(item.Payload);
        if (!doc.RootElement.TryGetProperty("device_auth_id", out var idProp) || !Guid.TryParse(idProp.GetString(), out var devId))
        {
            return;
        }

        var dev = await db.DeviceAuthorizations.FirstOrDefaultAsync(d => d.Id == devId, ct);
        if (dev is null || dev.Status != "pending")
        {
            return;
        }

        var approved = string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase);
        if (!approved)
        {
            dev.Status = "denied";
            return;
        }

        var subjectId = Guid.CreateVersion7();
        var prefix = dev.Kind == "runner" ? "lbr_r" : "lbr_l";
        var rawToken = CredentialService.GenerateRawToken(prefix);

        db.Credentials.Add(new CredentialEntity
        {
            Id = Guid.CreateVersion7(),
            Kind = dev.Kind,
            TokenHash = CredentialService.HashToken(rawToken),
            SubjectId = subjectId,
            Label = dev.RequestedLabel,
            CreatedAt = now,
        });

        if (dev.Kind == "runner")
        {
            string? os = null, arch = null, capsJson = null;
            if (dev.Metadata is not null)
            {
                using var metaDoc = JsonDocument.Parse(dev.Metadata);
                if (metaDoc.RootElement.TryGetProperty("os", out var osEl) && osEl.ValueKind == JsonValueKind.String)
                {
                    os = osEl.GetString();
                }

                if (metaDoc.RootElement.TryGetProperty("arch", out var archEl) && archEl.ValueKind == JsonValueKind.String)
                {
                    arch = archEl.GetString();
                }

                if (metaDoc.RootElement.TryGetProperty("capabilities", out var capEl) && capEl.ValueKind == JsonValueKind.Object)
                {
                    capsJson = capEl.GetRawText();
                }
            }

            db.Runners.Add(new RunnerEntity
            {
                Id = subjectId,
                Kind = "daemon",
                Label = dev.RequestedLabel,
                Os = os,
                Arch = arch,
                Capabilities = capsJson,
                Connected = false,
                CreatedAt = now,
            });
        }
        else if (dev.Kind == "lead")
        {
            db.Scopes.Add(new ScopeEntity
            {
                Id = subjectId,
                Label = dev.RequestedLabel,
                CreatedAt = now,
            });
        }

        dev.Status = "approved";
        dev.IssuedSubjectId = subjectId;
        dev.IssuedSecret = rawToken;
    }

    public async Task StopSessionAsync(Guid sessionId, Guid? callerScopeId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        SessionEntity session;

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct)
                ?? throw new InvalidOperationException($"Session {sessionId} not found.");

            if (callerScopeId is { } reqScope && session.ScopeId != reqScope)
            {
                throw new UnauthorizedAccessException("Session does not belong to caller scope.");
            }

            session.DesiredState = "stopped";
            session.ObservedState = "stopped";
            session.UpdatedAt = now;

            await db.AttentionItems
                .Where(a => a.SessionId == sessionId && a.Status == "open")
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, "cancelled").SetProperty(a => a.ResolvedAt, now), ct);

            await db.Previews
                .Where(p => p.SessionId == sessionId && p.Status == "open")
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, "closed").SetProperty(p => p.ClosedAt, now), ct);

            await db.Tunnels
                .Where(t => t.SessionId == sessionId && t.Status == "open")
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, "closed").SetProperty(t => t.ClosedAt, now), ct);

            await db.SaveChangesAsync(ct);
        }

        await credentials.RevokeSubjectCredentialsAsync(sessionId, ct);

        var stopPayload = new AcpStopPayload(sessionId);
        await bus.EnqueueToRunnerAsync(
            session.RunnerId,
            "acp",
            "acp.stop",
            JsonSerializer.SerializeToElement(stopPayload, LandbridgeJsonContext.Default.AcpStopPayload),
            ct: ct);
    }

    public async Task<(TunnelEntity Tunnel, string RawGrant, string RelayWsUrl)> OpenTunnelAsync(
        Guid scopeId,
        Guid runnerId,
        int targetPort,
        Guid? sessionId,
        Guid? previewId,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var rawGrant = CredentialService.GenerateRawToken("lbr_g");
        var tunnel = new TunnelEntity
        {
            Id = Guid.CreateVersion7(),
            ScopeId = scopeId,
            RunnerId = runnerId,
            SessionId = sessionId,
            PreviewId = previewId,
            TargetPort = targetPort,
            GrantHash = CredentialService.HashToken(rawGrant),
            Status = "open",
            CreatedAt = now,
        };

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.Tunnels.Add(tunnel);
            await db.SaveChangesAsync(ct);
        }

        var relayWsUrl = GetPublicRelayWsUrl();
        var openPayload = new TunnelOpenPayload(tunnel.Id, relayWsUrl, rawGrant, targetPort);
        await bus.EnqueueToRunnerAsync(
            runnerId,
            "tunnel",
            "tunnel.open",
            JsonSerializer.SerializeToElement(openPayload, LandbridgeJsonContext.Default.TunnelOpenPayload),
            ct: ct);

        return (tunnel, rawGrant, relayWsUrl);
    }

    public async Task<PreviewEntity> OpenPreviewAsync(
        Guid scopeId,
        Guid runnerId,
        int targetPort,
        bool isPublic,
        Guid? sessionId,
        CancellationToken ct)
    {
        Span<byte> slugBytes = stackalloc byte[12];
        RandomNumberGenerator.Fill(slugBytes);
        var slug = Convert.ToHexStringLower(slugBytes);

        var preview = new PreviewEntity
        {
            Id = Guid.CreateVersion7(),
            ScopeId = scopeId,
            RunnerId = runnerId,
            SessionId = sessionId,
            TargetPort = targetPort,
            Slug = slug,
            IsPublic = isPublic,
            Status = "open",
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.Previews.Add(preview);
        await db.SaveChangesAsync(ct);
        return preview;
    }

    public async Task CloseTunnelAsync(Guid tunnelId, Guid? callerScopeId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        TunnelEntity? tunnel;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            tunnel = await db.Tunnels.FirstOrDefaultAsync(t => t.Id == tunnelId, ct);
            if (tunnel is null)
            {
                return;
            }

            if (callerScopeId is { } req && tunnel.ScopeId != req)
            {
                throw new UnauthorizedAccessException("Tunnel does not belong to caller scope.");
            }

            tunnel.Status = "closed";
            tunnel.ClosedAt = now;
            await db.SaveChangesAsync(ct);
        }

        var closePayload = new TunnelClosePayload(tunnelId);
        await bus.EnqueueToRunnerAsync(
            tunnel.RunnerId,
            "tunnel",
            "tunnel.close",
            JsonSerializer.SerializeToElement(closePayload, LandbridgeJsonContext.Default.TunnelClosePayload),
            ct: ct);
    }
}
