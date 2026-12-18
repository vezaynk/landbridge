using System.Globalization;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Landbridge.Server.Services;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Landbridge.Server.Endpoints;

public static class OperatorEndpoints
{
    public static void MapOperatorEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/operator");

        group.MapPost("/attention/{id:guid}/resolve", async (
            Guid id,
            ResolveAttentionHttpRequest req,
            HttpContext http,
            CredentialService credentials,
            SessionOrchestratorService orchestrator,
            CancellationToken ct) =>
        {
            if (await credentials.ValidateBearerAsync(http, "operator", ct) is null)
            {
                return Results.Unauthorized();
            }

            var (resolved, redirectUrl) = await orchestrator.ResolveAttentionAsync(
                id,
                req.Decision,
                req.OptionId,
                req.Answer,
                callerScopeId: null,
                orchestrator.GetPublicServerUrl(http),
                ct);
            return Results.Json(
                new ResolveAttentionHttpResponse(resolved, redirectUrl),
                LandbridgeJsonContext.Default.ResolveAttentionHttpResponse,
                statusCode: resolved ? StatusCodes.Status200OK : StatusCodes.Status409Conflict);
        });

        group.MapPost("/runners/{id:guid}/revoke", async (
            Guid id,
            HttpContext http,
            CredentialService credentials,
            IOpenIddictTokenManager tokenManager,
            IOpenIddictAuthorizationManager authorizationManager,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            CancellationToken ct) =>
        {
            if (await credentials.ValidateBearerAsync(http, "operator", ct) is null)
            {
                return Results.Unauthorized();
            }

            await credentials.RevokeSubjectCredentialsAsync(id, ct);
            await foreach (var token in tokenManager.FindBySubjectAsync(id.ToString(), ct))
            {
                await tokenManager.TryRevokeAsync(token, ct);
            }

            await foreach (var auth in authorizationManager.FindBySubjectAsync(id.ToString(), ct))
            {
                await authorizationManager.TryRevokeAsync(auth, ct);
            }

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var updated = await db.Runners
                .Where(r => r.Id == id && r.Connected)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Connected, false), ct);
            var txid = updated > 0 ? await ReadCurrentTxIdAsync(db, ct) : (ulong?)null;
            await tx.CommitAsync(ct);
            WriteTxIdHeader(http, txid);
            return Results.Ok();
        });

        group.MapPost("/runners/{id:guid}/label", async (
            Guid id,
            UpdateRunnerLabelRequest req,
            HttpContext http,
            CredentialService credentials,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            CancellationToken ct) =>
        {
            if (await credentials.ValidateBearerAsync(http, "operator", ct) is null)
            {
                return Results.Unauthorized();
            }

            var sanitized = OnboardingService.SanitizeDisplayLabel(req.Label, "");
            if (string.IsNullOrEmpty(sanitized))
            {
                return Results.BadRequest("Label cannot be empty.");
            }

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var runner = await db.Runners.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (runner is null)
            {
                return Results.NotFound();
            }

            ulong? txid = null;
            if (!string.Equals(runner.Label, sanitized, StringComparison.Ordinal))
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                runner.Label = sanitized;
                await db.SaveChangesAsync(ct);
                txid = await ReadCurrentTxIdAsync(db, ct);
                await tx.CommitAsync(ct);
            }

            WriteTxIdHeader(http, txid);
            return Results.Json(
                new RunnerOutboxResponse(runner.Label, runner.Id),
                LandbridgeJsonContext.Default.RunnerOutboxResponse);
        });

        group.MapPost("/scopes/{id:guid}/revoke", async (
            Guid id,
            HttpContext http,
            CredentialService credentials,
            IOpenIddictTokenManager tokenManager,
            IOpenIddictAuthorizationManager authorizationManager,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            CancellationToken ct) =>
        {
            if (await credentials.ValidateBearerAsync(http, "operator", ct) is null)
            {
                return Results.Unauthorized();
            }

            await credentials.RevokeSubjectCredentialsAsync(id, ct);
            await foreach (var token in tokenManager.FindBySubjectAsync(id.ToString(), ct))
            {
                await tokenManager.TryRevokeAsync(token, ct);
            }

            await foreach (var auth in authorizationManager.FindBySubjectAsync(id.ToString(), ct))
            {
                await authorizationManager.TryRevokeAsync(auth, ct);
            }

            var now = DateTimeOffset.UtcNow;
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var updated = await db.Scopes
                .Where(s => s.Id == id && s.ArchivedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ArchivedAt, now), ct);
            var txid = updated > 0 ? await ReadCurrentTxIdAsync(db, ct) : (ulong?)null;
            await tx.CommitAsync(ct);
            WriteTxIdHeader(http, txid);
            return Results.Ok();
        });

        group.MapPost("/runners/remote-acp", async (
            RegisterRemoteAcpRequest req,
            HttpContext http,
            CredentialService credentials,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            CancellationToken ct) =>
        {
            if (await credentials.ValidateBearerAsync(http, "operator", ct) is null)
            {
                return Results.Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(req.EndpointUrl) ||
                (!req.EndpointUrl.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
                 !req.EndpointUrl.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)))
            {
                return Results.BadRequest("EndpointUrl must start with ws:// or wss://");
            }

            var runnerId = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;
            var capsJson = """{"acp":{"harnesses":["remote"],"transport":"websocket"}}""";

            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                db.Runners.Add(new RunnerEntity
                {
                    Id = runnerId,
                    Kind = "remote_acp",
                    Label = string.IsNullOrWhiteSpace(req.Label) ? "remote-acp" : req.Label.Trim(),
                    EndpointUrl = req.EndpointUrl.Trim(),
                    Connected = true,
                    LastSeenAt = now,
                    Capabilities = capsJson,
                    CreatedAt = now,
                });
                await db.SaveChangesAsync(ct);
            }

            if (!string.IsNullOrWhiteSpace(req.AuthHeader))
            {
                await credentials.StoreRemoteAcpSecretAsync(runnerId, req.AuthHeader.Trim(), ct);
            }

            return Results.Json(
                new Dictionary<string, string> { ["runner_id"] = runnerId.ToString() },
                LandbridgeJsonContext.Default.DictionaryStringString);
        });

        group.MapPost("/sessions/{id:guid}/message", async (
            Guid id,
            OperatorSessionMessageRequest req,
            HttpContext http,
            CredentialService credentials,
            SessionOrchestratorService orchestrator,
            CancellationToken ct) =>
        {
            if (await credentials.ValidateBearerAsync(http, "operator", ct) is null)
            {
                return Results.Unauthorized();
            }

            await orchestrator.SendMessageAsync(
                id,
                "human",
                string.IsNullOrWhiteSpace(req.Kind) ? "prompt" : req.Kind,
                req.Body,
                structuredJson: null,
                orchestrator.GetPublicServerUrl(http),
                ct);
            return Results.Ok();
        });

        group.MapPost("/sessions/{id:guid}/stop", async (
            Guid id,
            HttpContext http,
            CredentialService credentials,
            SessionOrchestratorService orchestrator,
            CancellationToken ct) =>
        {
            if (await credentials.ValidateBearerAsync(http, "operator", ct) is null)
            {
                return Results.Unauthorized();
            }

            var txid = await orchestrator.StopSessionAsync(id, callerScopeId: null, ct);
            WriteTxIdHeader(http, txid);
            return Results.Ok();
        });

        group.MapPost("/settings/classifier", async (
            UpdateClassifierWebhookRequest req,
            HttpContext http,
            CredentialService credentials,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            CancellationToken ct) =>
        {
            if (await credentials.ValidateBearerAsync(http, "operator", ct) is null)
            {
                return Results.Unauthorized();
            }

            var cleanUrl = string.IsNullOrWhiteSpace(req.WebhookUrl) ? null : req.WebhookUrl.Trim();
            var now = DateTimeOffset.UtcNow;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (req.ScopeId is { } scopeId)
            {
                var scope = await db.Scopes.FirstOrDefaultAsync(s => s.Id == scopeId, ct);
                if (scope is null)
                {
                    return Results.NotFound();
                }

                scope.ClassifierWebhookUrl = cleanUrl;
            }
            else
            {
                var setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == "classifier_webhook_url", ct);
                if (setting is null)
                {
                    db.SystemSettings.Add(new SystemSettingEntity
                    {
                        Key = "classifier_webhook_url",
                        Value = cleanUrl,
                        UpdatedAt = now,
                    });
                }
                else
                {
                    setting.Value = cleanUrl;
                    setting.UpdatedAt = now;
                }
            }

            var saved = await db.SaveChangesAsync(ct);
            var txid = saved > 0 ? await ReadCurrentTxIdAsync(db, ct) : (ulong?)null;
            await tx.CommitAsync(ct);
            WriteTxIdHeader(http, txid);
            return Results.Ok();
        });

        group.MapPost("/scopes/mint-lead", async (
            MintLeadScopeRequest req,
            HttpContext http,
            CredentialService credentials,
            OnboardingService onboarding,
            SessionOrchestratorService orchestrator,
            CancellationToken ct) =>
        {
            if (await credentials.ValidateBearerAsync(http, "operator", ct) is null)
            {
                return Results.Unauthorized();
            }

            var resp = await onboarding.MintDirectLeadScopeAsync(req.Label, orchestrator.GetPublicServerUrl(http), ct);
            return Results.Json(resp, LandbridgeJsonContext.Default.MintLeadScopeResponse);
        });

        // Internal data-plane validation endpoints for Relay & Preview
        app.MapPost("/api/relay/validate", async (
            RelayValidateRequest req,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.GrantToken))
            {
                return Results.Json(new RelayValidateResponse(false), LandbridgeJsonContext.Default.RelayValidateResponse);
            }

            var hash = CredentialService.HashToken(req.GrantToken);
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var valid = await db.Tunnels.AnyAsync(
                t => t.Id == req.TunnelId && t.GrantHash == hash && t.Status == "open", ct);
            return Results.Json(new RelayValidateResponse(valid), LandbridgeJsonContext.Default.RelayValidateResponse);
        });

        app.MapPost("/api/preview/connect", async (
            PreviewConnectRequest req,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            SessionOrchestratorService orchestrator,
            IConfiguration config,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Slug))
            {
                return Results.Json(new PreviewConnectResponse(false, false), LandbridgeJsonContext.Default.PreviewConnectResponse);
            }

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var preview = await db.Previews.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Slug == req.Slug && p.Status == "open", ct);
            if (preview is null)
            {
                return Results.Json(new PreviewConnectResponse(false, false), LandbridgeJsonContext.Default.PreviewConnectResponse);
            }

            if (!preview.IsPublic)
            {
                var expectedKey = config["Landbridge:OperatorApiKey"] ?? "dev";
                if (!string.Equals(req.CookieToken, expectedKey, StringComparison.Ordinal))
                {
                    return Results.Json(new PreviewConnectResponse(true, false), LandbridgeJsonContext.Default.PreviewConnectResponse);
                }
            }

            var (tunnel, rawGrant, relayWsUrl) = await orchestrator.OpenTunnelAsync(
                preview.ScopeId,
                preview.RunnerId,
                preview.TargetPort,
                preview.SessionId,
                preview.Id,
                ct);

            return Results.Json(
                new PreviewConnectResponse(true, true, tunnel.Id, rawGrant, relayWsUrl),
                LandbridgeJsonContext.Default.PreviewConnectResponse);
        });
    }

    private static async Task<ulong> ReadCurrentTxIdAsync(LandbridgeDbContext db, CancellationToken ct)
    {
        var raw = await db.Database
            .SqlQueryRaw<string>("SELECT pg_current_xact_id()::text AS \"Value\"")
            .SingleAsync(ct);
        return ulong.Parse(raw, CultureInfo.InvariantCulture);
    }

    private static void WriteTxIdHeader(HttpContext http, ulong? txid)
    {
        if (txid is { } value)
        {
            http.Response.Headers["X-Postgres-TxId"] = value.ToString(CultureInfo.InvariantCulture);
        }
    }
}
