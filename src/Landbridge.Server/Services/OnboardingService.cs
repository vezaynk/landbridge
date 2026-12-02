using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Landbridge.Server.Services;

public sealed record AuthorizationStartResult(
    int StatusCode,
    string? DashboardRedirectUrl = null,
    string? UserCode = null,
    Guid? AttentionId = null,
    string? Error = null);

public sealed class OnboardingService(
    IDbContextFactory<LandbridgeDbContext> dbFactory,
    CredentialService credentials,
    IConfiguration configuration)
{
    public const string DeviceCodeGrantType = "urn:ietf:params:oauth:grant-type:device_code";
    public const int MaxPendingPerClient = 5;
    public const int MaxPendingDeviceGlobal = 25;
    public const int MaxPendingAuthorizeGlobal = 25;
    public const int MaxRegisteredClients = 500;
    private const long OnboardingQueueAdvisoryLockKey = 7_826_319_001L;

    public static readonly IReadOnlySet<string> DefaultAllowedNativeRedirectSchemes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cursor",
            "claude",
        };

    /// <summary>
    /// Locked strictly to configured origin (never reads untrusted Request.Host headers).
    /// </summary>
    public string GetPublicDashboardUrl()
    {
        var configured = configuration["Landbridge:PublicDashboardUrl"];
        if (!string.IsNullOrWhiteSpace(configured) &&
            Uri.TryCreate(configured.TrimEnd('/'), UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https")
        {
            return uri.ToString().TrimEnd('/');
        }

        return "http://127.0.0.1:5080";
    }

    public IReadOnlySet<string> GetAllowedNativeRedirectSchemes()
    {
        var extra = configuration["Landbridge:AllowedNativeRedirectSchemes"];
        if (string.IsNullOrWhiteSpace(extra))
        {
            return DefaultAllowedNativeRedirectSchemes;
        }

        var merged = new HashSet<string>(DefaultAllowedNativeRedirectSchemes, StringComparer.OrdinalIgnoreCase);
        foreach (var part in extra.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length >= 2 && char.IsAsciiLetter(part[0]) &&
                part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '+' or '-' or '.'))
            {
                merged.Add(part);
            }
        }

        return merged;
    }

    /// <summary>
    /// Validates OAuth 2.1 / RFC 8252 redirect URIs using an explicit scheme allowlist:
    /// - <c>https://&lt;host&gt;...</c> (with valid ASCII/IDN Punycode host)
    /// - Loopback <c>http://localhost|127.0.0.1|[::1]...</c>
    /// - Explicitly allowlisted native MCP app schemes (<see cref="DefaultAllowedNativeRedirectSchemes"/> or
    ///   <c>Landbridge:AllowedNativeRedirectSchemes</c>), rejecting arbitrary OS/protocol handlers (<c>ms-msdt:</c>,
    ///   <c>search-ms:</c>, <c>slack:</c>, <c>vscode:</c>, <c>javascript:</c>, etc.), fragments, and userinfo.
    /// </summary>
    public static bool IsValidRedirectUri(string? raw, IReadOnlySet<string>? allowedNativeSchemes = null)
    {
        if (string.IsNullOrWhiteSpace(raw) ||
            raw.Length > 2048 ||
            raw.Contains('#', StringComparison.Ordinal) ||
            !raw.All(ch => char.IsAscii(ch) && !char.IsControl(ch)) ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        string idnHost;
        try
        {
            idnHost = uri.IdnHost;
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (!idnHost.All(char.IsAscii))
        {
            return false;
        }

        if (string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(idnHost);
        }

        if (string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(idnHost) &&
                   (uri.IsLoopback || string.Equals(idnHost, "localhost", StringComparison.OrdinalIgnoreCase));
        }

        var allowlist = allowedNativeSchemes ?? DefaultAllowedNativeRedirectSchemes;
        if (!allowlist.Contains(uri.Scheme))
        {
            return false;
        }

        var hasAuthority = !string.IsNullOrWhiteSpace(idnHost);
        var hasNonRootPath = !string.IsNullOrWhiteSpace(uri.AbsolutePath) && uri.AbsolutePath != "/";
        return hasAuthority || hasNonRootPath;
    }

    /// <summary>
    /// Formats the callback target using ASCII Punycode (<see cref="Uri.IdnHost"/>) so IDN homograph hosts
    /// (e.g. Cyrillic <c>сursor.com</c>) always appear as <c>xn--...</c> on consent titles and cards.
    /// </summary>
    public static string DescribeRedirectTarget(string redirectUri)
    {
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri))
        {
            return redirectUri;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (!string.IsNullOrEmpty(uri.Host))
        {
            var asciiHost = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost}]" : uri.IdnHost.ToLowerInvariant();
            var portPart = !uri.IsDefaultPort && uri.Port > 0 ? $":{uri.Port}" : "";
            return $"{scheme}://{asciiHost}{portPart}";
        }

        return $"{scheme}:{uri.AbsolutePath}";
    }

    public async Task<(int StatusCode, string? ClientId, string? ClientName, List<string>? RedirectUris, string? Error)> RegisterClientAsync(
        string? rawClientName,
        IReadOnlyList<string> redirectUris,
        CancellationToken ct)
    {
        if (redirectUris.Count == 0 || redirectUris.Count > 16)
        {
            return (StatusCodes.Status400BadRequest, null, null, null, "invalid_redirect_uri");
        }

        var allowedSchemes = GetAllowedNativeRedirectSchemes();
        var normalizedUris = new List<string>(redirectUris.Count);
        foreach (var uri in redirectUris)
        {
            if (!IsValidRedirectUri(uri, allowedSchemes))
            {
                return (StatusCodes.Status400BadRequest, null, null, null, "invalid_redirect_uri");
            }

            if (!normalizedUris.Contains(uri, StringComparer.Ordinal))
            {
                normalizedUris.Add(uri);
            }
        }

        var clientName = string.IsNullOrWhiteSpace(rawClientName) ? "mcp-client" : rawClientName.Trim();
        if (clientName.Length > 80)
        {
            clientName = clientName[..80];
        }

        var slug = Slugify(clientName);
        if (slug.Length > 20)
        {
            slug = slug[..20];
        }

        // Always keep the full 128-bit UUID suffix so long client names never lose entropy or collide.
        var clientId = $"{slug}-{Guid.CreateVersion7():N}";
        var now = DateTimeOffset.UtcNow;
        var entity = new OAuthClientEntity
        {
            ClientId = clientId,
            ClientName = clientName,
            RedirectUris = JsonSerializer.Serialize(normalizedUris, LandbridgeJsonContext.Default.ListString),
            CreatedAt = now,
        };

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({OnboardingQueueAdvisoryLockKey});", ct);

        var totalClients = await db.OAuthClients.CountAsync(ct);
        if (totalClients >= MaxRegisteredClients)
        {
            var activeClientIds = db.DeviceAuthorizations
                .Where(d => d.ClientId != null && (d.Status == "pending" || d.Status == "approved") && d.ExpiresAt > now)
                .Select(d => d.ClientId!);

            var excess = totalClients - MaxRegisteredClients + 1;
            var evictableIds = await db.OAuthClients
                .Where(c => !activeClientIds.Contains(c.ClientId))
                .OrderBy(c => c.CreatedAt)
                .Select(c => c.ClientId)
                .Take(excess)
                .ToListAsync(ct);

            if (evictableIds.Count < excess)
            {
                await tx.CommitAsync(ct);
                return (StatusCodes.Status429TooManyRequests, null, null, null, "temporarily_unavailable");
            }

            await db.OAuthClients.Where(c => evictableIds.Contains(c.ClientId)).ExecuteDeleteAsync(ct);
        }

        db.OAuthClients.Add(entity);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return (StatusCodes.Status201Created, clientId, clientName, normalizedUris, null);
    }

    public async Task<(int StatusCode, DeviceAuthStartResponse? Body, string? Error)> StartDeviceFlowAsync(
        DeviceAuthStartRequest req,
        string dashboardBaseUrl,
        CancellationToken ct)
    {
        var kind = req.Kind is "runner" or "lead" ? req.Kind : "runner";
        var label = string.IsNullOrWhiteSpace(req.Label) ? $"{kind}-client" : req.Label.Trim();
        if (label.Length > 80)
        {
            label = label[..80];
        }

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

        var metadataJson = Encoding.UTF8.GetString(metaStream.ToArray());

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({OnboardingQueueAdvisoryLockKey});", ct);

        var now = DateTimeOffset.UtcNow;
        await SweepExpiredAsync(db, now, ct);

        var devicePending = await db.DeviceAuthorizations
            .CountAsync(d => d.GrantFlow == "device_code" && d.Status == "pending" && d.ExpiresAt > now, ct);
        if (devicePending >= MaxPendingDeviceGlobal)
        {
            await tx.CommitAsync(ct);
            return (StatusCodes.Status429TooManyRequests, null, "slow_down");
        }

        var rawDeviceCode = CredentialService.GenerateRawToken("lbr_dc");
        var userCode = CredentialService.GenerateUserCode();
        var devId = Guid.CreateVersion7();
        var expiresAt = now.AddMinutes(15);

        var devEntity = new DeviceAuthorizationEntity
        {
            Id = devId,
            SecretHash = CredentialService.HashToken(rawDeviceCode),
            UserCode = userCode,
            GrantFlow = "device_code",
            Kind = kind,
            RequestedLabel = label,
            Metadata = metadataJson,
            Status = "pending",
            ExpiresAt = expiresAt,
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
                ["expires_at"] = expiresAt.ToString("O"),
            },
            LandbridgeJsonContext.Default.DictionaryStringString);

        var attention = new AttentionItemEntity
        {
            Id = Guid.CreateVersion7(),
            Kind = "device_approval",
            Status = "open",
            Title = $"Approve {kind} ({userCode}, unverified label: '{label}')",
            Payload = attentionPayload,
            CreatedAt = now,
        };

        db.DeviceAuthorizations.Add(devEntity);
        db.AttentionItems.Add(attention);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var dash = dashboardBaseUrl.TrimEnd('/');
        var resp = new DeviceAuthStartResponse(
            DeviceCode: rawDeviceCode,
            UserCode: userCode,
            VerificationUri: $"{dash}/attention",
            VerificationUriComplete: $"{dash}/attention?code={Uri.EscapeDataString(userCode)}",
            ExpiresInSeconds: 900,
            IntervalSeconds: 2);

        return (StatusCodes.Status200OK, resp, null);
    }

    public async Task<AuthorizationStartResult> StartAuthorizationCodeFlowAsync(
        string clientId,
        string redirectUri,
        string? state,
        string codeChallenge,
        string dashboardBaseUrl,
        CancellationToken ct)
    {
        if (!IsValidRedirectUri(redirectUri, GetAllowedNativeRedirectSchemes()))
        {
            return new AuthorizationStartResult(StatusCodes.Status400BadRequest, Error: "invalid_redirect_uri");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var client = await db.OAuthClients.AsNoTracking().FirstOrDefaultAsync(c => c.ClientId == clientId, ct);
        if (client is null)
        {
            return new AuthorizationStartResult(StatusCodes.Status400BadRequest, Error: "invalid_client");
        }

        var registeredUris = JsonSerializer.Deserialize(client.RedirectUris, LandbridgeJsonContext.Default.ListString) ?? [];
        if (!registeredUris.Contains(redirectUri, StringComparer.Ordinal))
        {
            return new AuthorizationStartResult(StatusCodes.Status400BadRequest, Error: "invalid_redirect_uri");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({OnboardingQueueAdvisoryLockKey});", ct);

        var now = DateTimeOffset.UtcNow;
        await SweepExpiredAsync(db, now, ct);

        var clientPending = await db.DeviceAuthorizations
            .CountAsync(d => d.ClientId == clientId && d.Status == "pending" && d.ExpiresAt > now, ct);
        var authPending = await db.DeviceAuthorizations
            .CountAsync(d => d.GrantFlow == "authorization_code" && d.Status == "pending" && d.ExpiresAt > now, ct);
        if (clientPending >= MaxPendingPerClient || authPending >= MaxPendingAuthorizeGlobal)
        {
            await tx.CommitAsync(ct);
            return new AuthorizationStartResult(StatusCodes.Status429TooManyRequests, Error: "temporarily_unavailable");
        }

        var userCode = CredentialService.GenerateUserCode();
        var devId = Guid.CreateVersion7();
        var attentionId = Guid.CreateVersion7();
        var expiresAt = now.AddMinutes(10);
        var redirectTarget = DescribeRedirectTarget(redirectUri);

        var devEntity = new DeviceAuthorizationEntity
        {
            Id = devId,
            SecretHash = CredentialService.HashToken(CredentialService.GenerateRawToken("lbr_pending")),
            UserCode = userCode,
            GrantFlow = "authorization_code",
            Kind = "lead",
            RequestedLabel = $"{client.ClientName} ({redirectTarget})",
            ClientId = clientId,
            RedirectUri = redirectUri,
            State = state,
            CodeChallenge = codeChallenge,
            Metadata = "{}",
            Status = "pending",
            ExpiresAt = expiresAt,
            CreatedAt = now,
        };

        var attentionPayload = JsonSerializer.Serialize(
            new Dictionary<string, string>
            {
                ["device_auth_id"] = devId.ToString(),
                ["user_code"] = userCode,
                ["grant_flow"] = "authorization_code",
                ["kind"] = "lead",
                ["label"] = client.ClientName,
                ["client_id"] = clientId,
                ["redirect_uri"] = redirectUri,
                ["redirect_target"] = redirectTarget,
                ["expires_at"] = expiresAt.ToString("O"),
            },
            LandbridgeJsonContext.Default.DictionaryStringString);

        var attention = new AttentionItemEntity
        {
            Id = attentionId,
            Kind = "device_approval",
            Status = "open",
            Title = $"Authorize OAuth Lead → {redirectTarget} (unverified client_name: '{client.ClientName}', {userCode})",
            Payload = attentionPayload,
            CreatedAt = now,
        };

        db.DeviceAuthorizations.Add(devEntity);
        db.AttentionItems.Add(attention);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var dashUrl = $"{dashboardBaseUrl.TrimEnd('/')}/attention?code={Uri.EscapeDataString(userCode)}";
        return new AuthorizationStartResult(StatusCodes.Status302Found, dashUrl, userCode, attentionId);
    }

    public static async Task SweepExpiredAsync(LandbridgeDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var expiredDevs = await db.DeviceAuthorizations
            .Where(d => d.Status == "pending" && d.ExpiresAt <= now)
            .ToListAsync(ct);

        if (expiredDevs.Count == 0)
        {
            return;
        }

        var expiredIds = expiredDevs.Select(d => d.Id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var dev in expiredDevs)
        {
            dev.Status = "expired";
        }

        var openDeviceItems = await db.AttentionItems
            .Where(a => a.Kind == "device_approval" && a.Status == "open")
            .ToListAsync(ct);

        foreach (var item in openDeviceItems)
        {
            if (item.Payload is null)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(item.Payload);
            if (doc.RootElement.TryGetProperty("device_auth_id", out var idEl) &&
                idEl.ValueKind == JsonValueKind.String &&
                idEl.GetString() is { } devIdStr &&
                expiredIds.Contains(devIdStr))
            {
                item.Status = "cancelled";
                item.ResolvedAt = now;
            }
        }

        await db.SaveChangesAsync(ct);
    }

    public static async Task<(bool Applied, string? RedirectUrl)> ApplyDecisionInTransactionAsync(
        LandbridgeDbContext db,
        AttentionItemEntity item,
        string decision,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (item.Payload is null)
        {
            return (false, null);
        }

        using var doc = JsonDocument.Parse(item.Payload);
        if (!doc.RootElement.TryGetProperty("device_auth_id", out var idProp) ||
            !Guid.TryParse(idProp.GetString(), out var devId))
        {
            return (false, null);
        }

        var dev = await db.DeviceAuthorizations.FirstOrDefaultAsync(d => d.Id == devId, ct);
        if (dev is null || dev.Status != "pending")
        {
            return (false, null);
        }

        if (dev.ExpiresAt <= now)
        {
            dev.Status = "expired";
            item.Status = "cancelled";
            item.ResolvedAt = now;
            return (false, null);
        }

        var approved = string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(decision, "allow", StringComparison.OrdinalIgnoreCase);

        if (!approved)
        {
            dev.Status = "denied";
            if (dev.GrantFlow == "authorization_code" && !string.IsNullOrEmpty(dev.RedirectUri))
            {
                return (true, BuildOAuthRedirect(dev.RedirectUri, dev.State, code: null, error: "access_denied"));
            }

            return (true, null);
        }

        if (dev.GrantFlow == "authorization_code")
        {
            var rawAuthCode = CredentialService.GenerateRawToken("lbr_ac");
            dev.SecretHash = CredentialService.HashToken(rawAuthCode);
            dev.Status = "approved";
            var fiveMin = now.AddMinutes(5);
            dev.ExpiresAt = dev.ExpiresAt < fiveMin ? dev.ExpiresAt : fiveMin;
            return (true, BuildOAuthRedirect(dev.RedirectUri!, dev.State, code: rawAuthCode, error: null));
        }

        // RFC 8628 device_code: mark approved without storing plaintext tokens or minting prematurely.
        // Credentials + Runner/Scope are minted atomically when /oauth/token wins the single-use CAS.
        dev.Status = "approved";
        return (true, null);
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
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.SecretHash == hash && d.GrantFlow == "device_code", ct);

            if (dev is null || dev.Status is "consumed" or "expired" || dev.ExpiresAt <= now)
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

            return await ConsumeAndMintAtomicallyAsync(db, dev, now, publicServerUrl, failError: "expired_token", ct);
        }

        if (grantType == "authorization_code")
        {
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(codeVerifier))
            {
                return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "invalid_request"));
            }

            var hash = CredentialService.HashToken(code.Trim());
            var now = DateTimeOffset.UtcNow;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var dev = await db.DeviceAuthorizations
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.SecretHash == hash && d.GrantFlow == "authorization_code", ct);

            if (dev is null || dev.Status != "approved" || dev.ExpiresAt <= now)
            {
                return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "invalid_grant"));
            }

            // OAuth 2.1 §4.1.3: redirect_uri is REQUIRED when it was included in the authorization request.
            if (!string.IsNullOrEmpty(dev.RedirectUri) &&
                !string.Equals(dev.RedirectUri, redirectUri, StringComparison.Ordinal))
            {
                return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "invalid_grant"));
            }

            var computedBytes = Encoding.ASCII.GetBytes(Base64UrlSha256(codeVerifier));
            var storedBytes = string.IsNullOrEmpty(dev.CodeChallenge) ? [] : Encoding.ASCII.GetBytes(dev.CodeChallenge);
            if (computedBytes.Length != storedBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(computedBytes, storedBytes))
            {
                return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "invalid_grant"));
            }

            return await ConsumeAndMintAtomicallyAsync(db, dev, now, publicServerUrl, failError: "invalid_grant", ct);
        }

        return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: "unsupported_grant_type"));
    }

    private static async Task<(int StatusCode, OAuthTokenResponse Body)> ConsumeAndMintAtomicallyAsync(
        LandbridgeDbContext db,
        DeviceAuthorizationEntity dev,
        DateTimeOffset now,
        string publicServerUrl,
        string failError,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var subjectId = Guid.CreateVersion7();
        var won = await db.DeviceAuthorizations
            .Where(d => d.Id == dev.Id && d.Status == "approved" && d.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, "consumed")
                .SetProperty(d => d.IssuedSecret, (string?)null)
                .SetProperty(d => d.IssuedSubjectId, subjectId), ct);

        if (won == 0)
        {
            await tx.RollbackAsync(ct);
            return (StatusCodes.Status400BadRequest, new OAuthTokenResponse(Error: failError));
        }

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

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return (StatusCodes.Status200OK, new OAuthTokenResponse(
            AccessToken: rawToken,
            TokenType: "Bearer",
            Scope: dev.Kind,
            SubjectId: subjectId,
            ServerUrl: publicServerUrl));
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

    internal static string BuildOAuthRedirect(string redirectUri, string? state, string? code, string? error)
    {
        var cleanBase = redirectUri.Split('#')[0];
        var sep = cleanBase.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var param = code is not null
            ? $"code={Uri.EscapeDataString(code)}"
            : $"error={Uri.EscapeDataString(error ?? "access_denied")}";
        return $"{cleanBase}{sep}{param}" +
               (string.IsNullOrEmpty(state) ? "" : $"&state={Uri.EscapeDataString(state)}");
    }

    private static string Base64UrlSha256(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string Slugify(string input)
    {
        var chars = input.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        return chars.Length > 0 ? new string(chars) : "client";
    }
}

public sealed class OnboardingExpirySweeper(IDbContextFactory<LandbridgeDbContext> dbFactory) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);
                await OnboardingService.SweepExpiredAsync(db, DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Best-effort periodic sweep; synchronous sweeps also run on onboarding endpoints.
            }
        }
    }
}
