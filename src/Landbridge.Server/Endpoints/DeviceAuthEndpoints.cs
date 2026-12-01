using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Landbridge.Server.Endpoints;

public static class DeviceAuthEndpoints
{
    public static void MapDeviceAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/auth/device", async (
            DeviceAuthStartRequest req,
            HttpContext http,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var kind = req.Kind is "runner" or "lead" ? req.Kind : "runner";
            var label = string.IsNullOrWhiteSpace(req.Label) ? $"{kind}-client" : req.Label.Trim();

            var rawDeviceCode = CredentialService.GenerateRawToken("lbr_dc");
            var userCode = CredentialService.GenerateUserCode();
            var now = DateTimeOffset.UtcNow;
            var expiresAt = now.AddMinutes(15);
            var devId = Guid.CreateVersion7();

            using var metaStream = new MemoryStream();
            await using (var writer = new Utf8JsonWriter(metaStream))
            {
                writer.WriteStartObject();
                if (!string.IsNullOrEmpty(req.Os))
                {
                    writer.WriteString("os", req.Os);
                }

                if (!string.IsNullOrEmpty(req.Arch))
                {
                    writer.WriteString("arch", req.Arch);
                }

                if (req.Capabilities is { ValueKind: JsonValueKind.Object } caps)
                {
                    writer.WritePropertyName("capabilities");
                    caps.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            var metaJson = System.Text.Encoding.UTF8.GetString(metaStream.ToArray());

            var devEntity = new DeviceAuthorizationEntity
            {
                Id = devId,
                DeviceCodeHash = CredentialService.HashToken(rawDeviceCode),
                UserCode = userCode,
                Kind = kind,
                RequestedLabel = label,
                Metadata = metaJson,
                Status = "pending",
                ExpiresAt = expiresAt,
                CreatedAt = now,
            };

            var attentionPayload = JsonSerializer.Serialize(
                new Dictionary<string, string>
                {
                    ["device_auth_id"] = devId.ToString(),
                    ["user_code"] = userCode,
                    ["kind"] = kind,
                    ["label"] = label,
                    ["os"] = req.Os ?? "",
                    ["arch"] = req.Arch ?? "",
                },
                LandbridgeJsonContext.Default.DictionaryStringString);

            var attention = new AttentionItemEntity
            {
                Id = Guid.CreateVersion7(),
                Kind = "device_approval",
                Status = "open",
                Title = $"Approve {kind} '{label}' ({userCode})",
                Payload = attentionPayload,
                CreatedAt = now,
            };

            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                db.DeviceAuthorizations.Add(devEntity);
                db.AttentionItems.Add(attention);
                await db.SaveChangesAsync(ct);
            }

            var dashboardUrl = (config["Landbridge:PublicDashboardUrl"]
                ?? $"{http.Request.Scheme}://{http.Request.Host}").TrimEnd('/');

            var resp = new DeviceAuthStartResponse(
                DeviceCode: rawDeviceCode,
                UserCode: userCode,
                VerificationUri: $"{dashboardUrl}/attention",
                VerificationUriComplete: $"{dashboardUrl}/attention?code={Uri.EscapeDataString(userCode)}",
                ExpiresInSeconds: 900,
                IntervalSeconds: 2);

            return Results.Json(resp, LandbridgeJsonContext.Default.DeviceAuthStartResponse);
        });

        app.MapPost("/auth/token", async (
            DeviceAuthPollRequest req,
            HttpContext http,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.DeviceCode))
            {
                return Results.BadRequest();
            }

            var hash = CredentialService.HashToken(req.DeviceCode.Trim());
            var now = DateTimeOffset.UtcNow;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var dev = await db.DeviceAuthorizations.FirstOrDefaultAsync(d => d.DeviceCodeHash == hash, ct);
            if (dev is null || dev.Status == "consumed")
            {
                return Results.Json(
                    new DeviceAuthTokenResponse("expired"),
                    LandbridgeJsonContext.Default.DeviceAuthTokenResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (dev.ExpiresAt <= now)
            {
                return Results.Json(
                    new DeviceAuthTokenResponse("expired"),
                    LandbridgeJsonContext.Default.DeviceAuthTokenResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (dev.Status == "pending")
            {
                return Results.Json(
                    new DeviceAuthTokenResponse("authorization_pending"),
                    LandbridgeJsonContext.Default.DeviceAuthTokenResponse,
                    statusCode: StatusCodes.Status202Accepted);
            }

            if (dev.Status == "denied")
            {
                return Results.Json(
                    new DeviceAuthTokenResponse("denied"),
                    LandbridgeJsonContext.Default.DeviceAuthTokenResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var secret = dev.IssuedSecret;
            var subjectId = dev.IssuedSubjectId;
            dev.Status = "consumed";
            dev.IssuedSecret = null;
            await db.SaveChangesAsync(ct);

            var serverUrl = (config["Landbridge:PublicServerUrl"]
                ?? $"{http.Request.Scheme}://{http.Request.Host}").TrimEnd('/');

            return Results.Json(
                new DeviceAuthTokenResponse("approved", subjectId, secret, serverUrl),
                LandbridgeJsonContext.Default.DeviceAuthTokenResponse);
        });
    }
}
