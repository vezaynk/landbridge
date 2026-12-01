using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Landbridge.Server.Services;

public sealed class OnboardingService(
    IDbContextFactory<LandbridgeDbContext> dbFactory,
    CredentialService credentials,
    IConfiguration configuration)
{
    public const string DeviceCodeGrantType = "urn:ietf:params:oauth:grant-type:device_code";

    public string GetPublicDashboardUrl(HttpContext? http = null)
    {
        var configured = configuration["Landbridge:PublicDashboardUrl"]
            ?? configuration["Landbridge:PublicServerUrl"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.TrimEnd('/');
        }

        if (http is not null)
        {
            return $"{http.Request.Scheme}://{http.Request.Host}";
        }

        return "http://127.0.0.1:5080";
    }

    public async Task<DeviceAuthStartResponse> StartDeviceFlowAsync(
        DeviceAuthStartRequest req,
        string dashboardBaseUrl,
        CancellationToken ct)
    {
        var kind = req.Kind is "runner" or "lead" ? req.Kind : "runner";
        var label = string.IsNullOrWhiteSpace(req.Label) ? $"{kind}-client" : req.Label.Trim();

        var rawDeviceCode = CredentialService.GenerateRawToken("lbr_dc");
        var userCode = CredentialService.GenerateUserCode();
        var now = DateTimeOffset.UtcNow;
        var devId = Guid.CreateVersion7();

        using var metaStream = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(metaStream))
        {
            writer.WriteStartObject();
            if (!string.IsNullOrEmpty(req.Os)) writer.WriteString("os", req.Os);
            if (!string.IsNullOrEmpty(req.Arch)) writer.WriteString("arch", req.Arch);
            if (req.Capabilities is { ValueKind: JsonValueKind.Object } caps)
            {
                writer.WritePropertyName("capabilities");
                caps.WriteTo(writer);
            }
            writer.WriteEndObject();
        }

        var devEntity = new DeviceAuthorizationEntity
        {
            Id = devId,
            SecretHash = CredentialService.HashToken(rawDeviceCode),
            UserCode = userCode,
            GrantFlow = "device_code",
            Kind = kind,
            RequestedLabel = label,
            Metadata = Encoding.UTF8.GetString(metaStream.ToArray()),
            Status = "pending",
            ExpiresAt = now.AddMinutes(15),
            CreatedAt = now,
        };

        var attentionPayload = JsonSerializer.Serialize(
            new Dictionary<string, string>
            {
                ["device_auth_id"] = devId.ToString(),
                ["user_code"] = userCode,
                ["grant_flow"] = "device_code",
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

        var dash = dashboardBaseUrl.TrimEnd('/');
        return new DeviceAuthStartResponse(
            DeviceCode: rawDeviceCode,
            UserCode: userCode,
            VerificationUri: $"{dash}/attention",
            VerificationUriComplete: $"{dash}/attention?code={Uri.EscapeDataString(userCode)}",
            ExpiresInSeconds: 900,
            IntervalSeconds: 2);
    }

    public async Task<(Guid AttentionId, string UserCode, string DashboardRedirectUrl)> StartAuthorizationCodeFlowAsync(
        string clientId,
        string redirectUri,
        string? state,
        string codeChallenge,
        string dashboardBaseUrl,
        CancellationToken ct)
    {
        var userCode = CredentialService.GenerateUserCode();
        var now = DateTimeOffset.UtcNow;
        var devId = Guid.CreateVersion7();
        var attentionId = Guid.CreateVersion7();

        var devEntity = new DeviceAuthorizationEntity
        {
            Id = devId,
            SecretHash = CredentialService.HashToken(CredentialService.GenerateRawToken("lbr_pending")),
            UserCode = userCode,
            GrantFlow = "authorization_code",
            Kind = "lead",
            RequestedLabel = clientId,
            ClientId = clientId,
            RedirectUri = redirectUri,
            State = state,
            CodeChallenge = codeChallenge,
            Metadata = "{}",
            Status = "pending",
            ExpiresAt = now.AddMinutes(10),
            CreatedAt = now,
        };

        var attentionPayload = JsonSerializer.Serialize(
            new Dictionary<string, string>
            {
                ["device_auth_id"] = devId.ToString(),
                ["user_code"] = userCode,
                ["grant_flow"] = "authorization_code",
                ["kind"] = "lead",
                ["label"] = clientId,
                ["redirect_uri"] = redirectUri,
            },
            LandbridgeJsonContext.Default.DictionaryStringString);

        var attention = new AttentionItemEntity
        {
            Id = attentionId,
            Kind = "device_approval",
            Status = "open",
            Title = $"Authorize OAuth Lead '{clientId}' ({userCode})",
            Payload = attentionPayload,
            CreatedAt = now,
        };

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.DeviceAuthorizations.Add(devEntity);
            db.AttentionItems.Add(attention);
            await db.SaveChangesAsync(ct);
        }

        var dashUrl = $"{dashboardBaseUrl.TrimEnd('/')}/attention?code={Uri.EscapeDataString(userCode)}&oauth=1";
        return (attentionId, userCode, dashUrl);
    }

    public static async Task<string?> ApplyDecisionInTransactionAsync(
        LandbridgeDbContext db,
        AttentionItemEntity item,
        string decision,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (item.Payload is null)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(item.Payload);
        if (!doc.RootElement.TryGetProperty("device_auth_id", out var idProp) ||
            !Guid.TryParse(idProp.GetString(), out var devId))
        {
            return null;
        }

        var dev = await db.DeviceAuthorizations.FirstOrDefaultAsync(d => d.Id == devId, ct);
        if (dev is null || dev.Status != "pending")
        {
            return null;
        }

        var approved = string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(decision, "allow", StringComparison.OrdinalIgnoreCase);

        if (!approved)
        {
            dev.Status = "denied";
            if (dev.GrantFlow == "authorization_code" && !string.IsNullOrEmpty(dev.RedirectUri))
            {
                return BuildOAuthRedirect(dev.RedirectUri, dev.State, code: null, error: "access_denied");
            }

            return null;
        }

        if (dev.GrantFlow == "authorization_code")
        {
            var rawAuthCode = CredentialService.GenerateRawToken("lbr_ac");
            dev.SecretHash = CredentialService.HashToken(rawAuthCode);
            dev.Status = "approved";
            dev.ExpiresAt = now.AddMinutes(5);
            return BuildOAuthRedirect(dev.RedirectUri!, dev.State, code: rawAuthCode, error: null);
        }

        // RFC 8628 device_code approval: mint Runner or Lead Scope immediately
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
        else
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
        return null;
    }

    public async Task<(int StatusCode, OAuthTokenResponse Body)> ExchangeTokenAsync(
        string? grantType,
        string? code,
        string? codeVerifier,
        string? redirectUri,
        string? deviceCode,
        string publicServerUrl,
        CancellationToken ct)
    {
        if (grantType is DeviceCodeGrantType or "device_code")
        {
            if (string.IsNullOrWhiteSpace(deviceCode))
            {
                return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "invalid_request"));
            }

            var hash = CredentialService.HashToken(deviceCode.Trim());
            var now = DateTimeOffset.UtcNow;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var dev = await db.DeviceAuthorizations
                .FirstOrDefaultAsync(d => d.SecretHash == hash && d.GrantFlow == "device_code", ct);

            if (dev is null || dev.Status == "consumed" || dev.ExpiresAt <= now)
            {
                return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "expired_token"));
            }

            if (dev.Status == "pending")
            {
                return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "authorization_pending"));
            }

            if (dev.Status == "denied")
            {
                return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "access_denied"));
            }

            var secret = dev.IssuedSecret;
            var subjectId = dev.IssuedSubjectId;
            var scope = dev.Kind;
            dev.Status = "consumed";
            dev.IssuedSecret = null;
            await db.SaveChangesAsync(ct);

            return (StatusCodes.Status200OK, new OAuthTokenResponse(
                AccessToken: secret,
                TokenType: "Bearer",
                Scope: scope,
                SubjectId: subjectId,
                ServerUrl: publicServerUrl));
        }

        if (grantType == "authorization_code")
        {
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(codeVerifier))
            {
                return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "invalid_request"));
            }

            var hash = CredentialService.HashToken(code.Trim());
            var now = DateTimeOffset.UtcNow;
            string scopeLabel;

            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var dev = await db.DeviceAuthorizations
                    .FirstOrDefaultAsync(d => d.SecretHash == hash && d.GrantFlow == "authorization_code", ct);

                if (dev is null || dev.Status != "approved" || dev.ExpiresAt <= now)
                {
                    return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "invalid_grant"));
                }

                if (!string.IsNullOrEmpty(redirectUri) && !string.Equals(dev.RedirectUri, redirectUri, StringComparison.Ordinal))
                {
                    return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "invalid_grant"));
                }

                var computedChallenge = Base64UrlSha256(codeVerifier);
                if (string.IsNullOrEmpty(dev.CodeChallenge) ||
                    !CryptographicOperations.FixedTimeEquals(
                        Encoding.ASCII.GetBytes(computedChallenge),
                        Encoding.ASCII.GetBytes(dev.CodeChallenge)))
                {
                    return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "invalid_grant"));
                }

                dev.Status = "consumed";
                scopeLabel = dev.RequestedLabel;
                await db.SaveChangesAsync(ct);
            }

            var minted = await MintDirectLeadScopeAsync(scopeLabel, publicServerUrl, ct);
            return (StatusCodes.Status200OK, new OAuthTokenResponse(
                AccessToken: minted.AccessToken,
                TokenType: "Bearer",
                Scope: "lead",
                SubjectId: minted.ScopeId,
                ServerUrl: publicServerUrl));
        }

        return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "unsupported_grant_type"));
    }

    public async Task<MintLeadScopeResponse> MintDirectLeadScopeAsync(string label, string publicServerUrl, CancellationToken ct)
    {
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? "lead-scope" : label.Trim();
        var scopeId = Guid.CreateVersion7();

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.Scopes.Add(new ScopeEntity
            {
                Id = scopeId,
                Label = cleanLabel,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }

        var (_, rawToken) = await credentials.MintCredentialAsync("lead", scopeId, cleanLabel, ct: ct);
        var pub = publicServerUrl.TrimEnd('/');
        return new MintLeadScopeResponse(
            scopeId,
            rawToken,
            $"{pub}/mcp/lead",
            $"{pub}/mcp/lead/k/{rawToken}");
    }

    private static string BuildOAuthRedirect(string redirectUri, string? state, string? code, string? error)
    {
        var sep = redirectUri.Contains('?') ? "&" : "?";
        var param = code is not null
            ? $"code={Uri.EscapeDataString(code)}"
            : $"error={Uri.EscapeDataString(error ?? "access_denied")}";
        return $"{redirectUri}{sep}{param}" +
               (string.IsNullOrEmpty(state) ? "" : $"&state={Uri.EscapeDataString(state)}");
    }

    private static string Base64UrlSha256(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
