using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace Landbridge.Server.Services;

public sealed class OnboardingService(
    IDbContextFactory<LandbridgeDbContext> dbFactory,
    IOpenIddictApplicationManager applicationManager,
    CredentialService credentials,
    IConfiguration configuration)
{
    public const string DeviceCodeGrantType = OpenIddictConstants.GrantTypes.DeviceCode;
    public const string BuiltInDeviceClientId = "landbridge-device";

    public static async Task EnsureBuiltInApplicationsAsync(IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        if (await manager.FindByClientIdAsync(BuiltInDeviceClientId, ct) is not null)
        {
            return;
        }

        await manager.CreateAsync(new OpenIddictApplicationDescriptor
        {
            ClientId = BuiltInDeviceClientId,
            ClientType = OpenIddictConstants.ClientTypes.Public,
            DisplayName = "Landbridge Device Pairing",
            Permissions =
            {
                OpenIddictConstants.Permissions.Endpoints.DeviceAuthorization,
                OpenIddictConstants.Permissions.Endpoints.Token,
                OpenIddictConstants.Permissions.GrantTypes.DeviceCode,
                OpenIddictConstants.Permissions.Prefixes.Scope + "runner",
                OpenIddictConstants.Permissions.Prefixes.Scope + "lead",
            },
        }, ct);
    }

    // Exact pinned native callbacks (scheme + host + path, empty query) per RFC 8252 §7.1.
    // Never allow broad custom schemes (e.g. cursor://anysphere.cursor-deeplink/mcp/install).
    public static readonly IReadOnlySet<string> DefaultPinnedNativeRedirectUris =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "cursor://anysphere.cursor-mcp/oauth/callback",
        };

    public IReadOnlySet<string> GetPinnedNativeRedirectUris()
    {
        var extra = configuration["Landbridge:AllowedNativeRedirectUris"];
        if (string.IsNullOrWhiteSpace(extra))
        {
            return DefaultPinnedNativeRedirectUris;
        }

        var merged = new HashSet<string>(DefaultPinnedNativeRedirectUris, StringComparer.Ordinal);
        foreach (var raw in extra.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.All(ch => char.IsAscii(ch) && !char.IsControl(ch)) &&
                !raw.Contains('#', StringComparison.Ordinal) &&
                Uri.TryCreate(raw, UriKind.Absolute, out var u) &&
                string.IsNullOrEmpty(u.Query) &&
                string.IsNullOrEmpty(u.Fragment) &&
                string.IsNullOrEmpty(u.UserInfo))
            {
                merged.Add(raw);
            }
        }

        return merged;
    }

    public static bool IsValidRedirectUri(string? raw, IReadOnlySet<string>? pinnedNativeUris = null)
    {
        if (string.IsNullOrWhiteSpace(raw) ||
            raw.Length > 2048 ||
            raw.Contains('#', StringComparison.Ordinal) ||
            !raw.All(ch => char.IsAscii(ch) && !char.IsControl(ch)) ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !string.IsNullOrEmpty(uri.UserInfo))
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

        var allowlist = pinnedNativeUris ?? DefaultPinnedNativeRedirectUris;
        return allowlist.Contains(raw);
    }

    public static string DescribeRedirectTarget(string redirectUri)
    {
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri))
        {
            return redirectUri;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is "https" or "http")
        {
            var asciiHost = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost}]" : uri.IdnHost.ToLowerInvariant();
            var portPart = !uri.IsDefaultPort && uri.Port > 0 ? $":{uri.Port}" : "";
            return $"{scheme}://{asciiHost}{portPart}";
        }

        // For pinned native callbacks, always display the full scheme://host/path.
        var hostPart = uri.IdnHost.ToLowerInvariant();
        return !string.IsNullOrEmpty(hostPart)
            ? $"{scheme}://{hostPart}{uri.AbsolutePath}"
            : $"{scheme}:{uri.AbsolutePath}";
    }

    public static string SanitizeDisplayLabel(string? raw, string fallback, int maxLength = 80)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        var prevSpace = true;
        foreach (var ch in raw)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (char.IsWhiteSpace(ch) || cat is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                if (!prevSpace && sb.Length < maxLength)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }

                continue;
            }

            if (char.IsControl(ch) || cat is UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }

            if (sb.Length >= maxLength)
            {
                break;
            }

            sb.Append(ch);
            prevSpace = false;
        }

        var cleaned = sb.ToString().Trim();
        return cleaned.Length > 0 ? cleaned : fallback;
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

        var pinnedNative = GetPinnedNativeRedirectUris();
        var normalizedUris = new List<string>(redirectUris.Count);
        foreach (var uri in redirectUris)
        {
            if (!IsValidRedirectUri(uri, pinnedNative))
            {
                return (StatusCodes.Status400BadRequest, null, null, null, "invalid_redirect_uri");
            }

            if (!normalizedUris.Contains(uri, StringComparer.Ordinal))
            {
                normalizedUris.Add(uri);
            }
        }

        var clientName = SanitizeDisplayLabel(rawClientName, "mcp-client");
        var slug = Slugify(clientName);
        if (slug.Length > 20)
        {
            slug = slug[..20];
        }

        var clientId = $"{slug}-{Guid.CreateVersion7():N}";
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = clientId,
            ClientType = OpenIddictConstants.ClientTypes.Public,
            DisplayName = clientName,
            Permissions =
            {
                OpenIddictConstants.Permissions.Endpoints.Authorization,
                OpenIddictConstants.Permissions.Endpoints.Token,
                OpenIddictConstants.Permissions.GrantTypes.AuthorizationCode,
                OpenIddictConstants.Permissions.ResponseTypes.Code,
                OpenIddictConstants.Permissions.Prefixes.Scope + "lead",
            },
        };
        descriptor.Properties["lb_created_unix"] = JsonSerializer.SerializeToElement(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        foreach (var uri in normalizedUris)
        {
            descriptor.RedirectUris.Add(new Uri(uri, UriKind.Absolute));
        }

        await applicationManager.CreateAsync(descriptor, ct);
        return (StatusCodes.Status201Created, clientId, clientName, normalizedUris, null);
    }

    /// <summary>
    /// Invoked inside OpenIddict's token SignIn pipeline strictly AFTER <c>RedeemTokenEntry</c> succeeds,
    /// so concurrent or invalid token exchanges never create duplicate or orphan Runner/Scope rows.
    /// </summary>
    public static async Task<Guid> ProvisionSubjectAsync(
        IDbContextFactory<LandbridgeDbContext> dbFactory,
        ClaimsPrincipal principal,
        CancellationToken ct)
    {
        var kind = principal.GetClaim("lb_kind") ?? "lead";
        var label = SanitizeDisplayLabel(principal.GetClaim("lb_label"), $"{kind}-client", maxLength: 120);
        var subjectId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (kind == "runner")
        {
            var os = principal.GetClaim("lb_os");
            var arch = principal.GetClaim("lb_arch");
            var capsJson = principal.GetClaim("lb_caps");

            db.Runners.Add(new RunnerEntity
            {
                Id = subjectId,
                Kind = "daemon",
                Label = label,
                Os = string.IsNullOrWhiteSpace(os) ? null : os,
                Arch = string.IsNullOrWhiteSpace(arch) ? null : arch,
                Capabilities = string.IsNullOrWhiteSpace(capsJson) ? null : capsJson,
                Connected = false,
                CreatedAt = now,
            });
        }
        else
        {
            db.Scopes.Add(new ScopeEntity
            {
                Id = subjectId,
                Label = label,
                CreatedAt = now,
            });
        }

        await db.SaveChangesAsync(ct);
        return subjectId;
    }

    public async Task<MintLeadScopeResponse> MintDirectLeadScopeAsync(string label, string publicServerUrl, CancellationToken ct)
    {
        var cleanLabel = SanitizeDisplayLabel(label, "lead-scope");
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

    private static string Slugify(string input)
    {
        var chars = input.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        return chars.Length > 0 ? new string(chars) : "client";
    }

    public static async Task PruneStaleOAuthArtifactsAsync(
        IServiceProvider scopedServices,
        DateTimeOffset tokenThreshold,
        DateTimeOffset unusedClientThreshold,
        CancellationToken ct = default)
    {
        var tokens = scopedServices.GetRequiredService<IOpenIddictTokenManager>();
        var auths = scopedServices.GetRequiredService<IOpenIddictAuthorizationManager>();
        var apps = scopedServices.GetRequiredService<IOpenIddictApplicationManager>();
        var dbFactory = scopedServices.GetRequiredService<IDbContextFactory<LandbridgeDbContext>>();

        await tokens.PruneAsync(tokenThreshold, ct);
        await auths.PruneAsync(tokenThreshold, ct);

        var cutoffUnix = unusedClientThreshold.ToUnixTimeSeconds();
        List<(string Id, string? Properties)> orphanApps;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            orphanApps = await db.Set<OpenIddictEntityFrameworkCoreApplication>()
                .AsNoTracking()
                .Where(a => a.ClientId != BuiltInDeviceClientId && !a.Authorizations.Any() && !a.Tokens.Any() && a.Id != null)
                .Select(a => new ValueTuple<string, string?>(a.Id!, a.Properties))
                .ToListAsync(ct);
        }

        foreach (var (appId, properties) in orphanApps)
        {
            var shouldPrune = true;
            if (!string.IsNullOrWhiteSpace(properties))
            {
                try
                {
                    using var doc = JsonDocument.Parse(properties);
                    if (doc.RootElement.TryGetProperty("lb_created_unix", out var createdProp) &&
                        createdProp.TryGetInt64(out var createdUnix) &&
                        createdUnix > cutoffUnix)
                    {
                        shouldPrune = false;
                    }
                }
                catch (JsonException)
                {
                    // Malformed properties: eligible for cleanup when orphaned.
                }
            }

            if (shouldPrune && await apps.FindByIdAsync(appId, ct) is { } trackedApp)
            {
                await apps.DeleteAsync(trackedApp, ct);
            }
        }
    }
}

public sealed class OpenIddictPruningService(IServiceProvider serviceProvider) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = serviceProvider.CreateAsyncScope();
                var now = DateTimeOffset.UtcNow;
                await OnboardingService.PruneStaleOAuthArtifactsAsync(
                    scope.ServiceProvider,
                    tokenThreshold: now.AddMinutes(-5),
                    unusedClientThreshold: now.AddMinutes(-30),
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Best-effort periodic OpenIddict pruning.
            }
        }
    }
}
