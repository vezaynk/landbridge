using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Landbridge.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;

namespace Landbridge.Server.Auth;

public sealed record ValidatedPrincipal(
    Guid CredentialId,
    string Kind,
    Guid? SubjectId,
    string Label);

public sealed class CredentialService(
    IDbContextFactory<LandbridgeDbContext> dbFactory,
    IDataProtectionProvider dataProtection,
    IConfiguration configuration)
{
    private readonly IDataProtector _secretProtector = dataProtection.CreateProtector("Landbridge.RemoteAcpSecret.v2");

    public static string HashToken(string rawToken)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        return Convert.ToHexStringLower(bytes);
    }

    public static string GenerateRawToken(string prefix)
    {
        Span<byte> random = stackalloc byte[24];
        RandomNumberGenerator.Fill(random);
        return $"{prefix}_{Convert.ToHexStringLower(random)}";
    }

    public async Task<(Guid CredentialId, string RawToken)> MintCredentialAsync(
        string kind,
        Guid? subjectId,
        string label,
        DateTimeOffset? expiresAt = null,
        CancellationToken ct = default)
    {
        var prefix = kind switch
        {
            "runner" => "lbr_r",
            "lead" => "lbr_l",
            "worker" => "lbr_w",
            "operator" => "lbr_o",
            _ => "lbr_k",
        };

        var raw = GenerateRawToken(prefix);
        var entity = new CredentialEntity
        {
            Id = Guid.CreateVersion7(),
            Kind = kind,
            TokenHash = HashToken(raw),
            SubjectId = subjectId,
            Label = label,
            ExpiresAt = expiresAt,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.Credentials.Add(entity);
        await db.SaveChangesAsync(ct);
        return (entity.Id, raw);
    }

    public async Task StoreRemoteAcpSecretAsync(Guid runnerId, string authHeader, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.Credentials
            .FirstOrDefaultAsync(c => c.Kind == "remote_acp_secret" && c.SubjectId == runnerId && c.RevokedAt == null, ct);
        if (existing is not null)
        {
            existing.RevokedAt = DateTimeOffset.UtcNow;
        }

        db.Credentials.Add(new CredentialEntity
        {
            Id = Guid.CreateVersion7(),
            Kind = "remote_acp_secret",
            TokenHash = HashToken(GenerateRawToken("lbr_s")),
            EncryptedSecret = _secretProtector.Protect(authHeader),
            SubjectId = runnerId,
            Label = $"remote-acp:{runnerId}",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<string?> GetRemoteAcpSecretAsync(Guid runnerId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var cred = await db.Credentials
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Kind == "remote_acp_secret" && c.SubjectId == runnerId && c.RevokedAt == null, ct);
        if (cred?.EncryptedSecret is null)
        {
            return null;
        }

        try
        {
            return _secretProtector.Unprotect(cred.EncryptedSecret);
        }
        catch
        {
            return null;
        }
    }

    public async Task<ValidatedPrincipal?> ValidateBearerAsync(HttpContext httpContext, string expectedKind, CancellationToken ct = default)
    {
        var auth = httpContext.Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var raw = auth["Bearer ".Length..].Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        // Support shared internal operator API key configured between Dashboard and Server.
        if (expectedKind == "operator")
        {
            var configuredKey = configuration["Landbridge:OperatorApiKey"];
            if (!string.IsNullOrEmpty(configuredKey))
            {
                var rawBytes = Encoding.UTF8.GetBytes(raw);
                var keyBytes = Encoding.UTF8.GetBytes(configuredKey);
                if (rawBytes.Length == keyBytes.Length &&
                    CryptographicOperations.FixedTimeEquals(rawBytes, keyBytes))
                {
                    return new ValidatedPrincipal(Guid.Empty, "operator", null, "dashboard-operator");
                }
            }
        }

        if (raw.StartsWith("lbr_", StringComparison.Ordinal))
        {
            var hash = HashToken(raw);
            var now = DateTimeOffset.UtcNow;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var cred = await db.Credentials
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.TokenHash == hash && c.Kind == expectedKind, ct);

            if (cred is null || cred.RevokedAt is not null)
            {
                return null;
            }

            if (cred.ExpiresAt is { } exp && exp <= now)
            {
                return null;
            }

            return new ValidatedPrincipal(cred.Id, cred.Kind, cred.SubjectId, cred.Label);
        }

        // Validate OpenIddict-issued reference access tokens (from OAuth 2.1 or RFC 8628 Device Flow).
        var oidc = await httpContext.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        if (!oidc.Succeeded || oidc.Principal is not { } principal)
        {
            return null;
        }

        var tokenKind = principal.FindFirst("kind")?.Value
            ?? principal.FindFirst(OpenIddictConstants.Claims.Role)?.Value
            ?? principal.FindFirst(ClaimTypes.Role)?.Value;
        if (!string.Equals(tokenKind, expectedKind, StringComparison.Ordinal))
        {
            return null;
        }

        var subRaw = principal.FindFirst("subject_id")?.Value
            ?? principal.FindFirst(OpenIddictConstants.Claims.Subject)?.Value;
        Guid? subjectId = Guid.TryParse(subRaw, out var parsedSub) ? parsedSub : null;
        var label = principal.FindFirst(OpenIddictConstants.Claims.Name)?.Value
            ?? principal.Identity?.Name
            ?? expectedKind;

        return new ValidatedPrincipal(Guid.Empty, expectedKind, subjectId, label);
    }

    public async Task RevokeSubjectCredentialsAsync(Guid subjectId, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Credentials
            .Where(c => c.SubjectId == subjectId && c.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAt, now), ct);
    }
}
