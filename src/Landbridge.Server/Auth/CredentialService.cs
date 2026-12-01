using System.Security.Cryptography;
using System.Text;
using Landbridge.Server.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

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

    public static string GenerateUserCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // unambiguous chars
        Span<byte> random = stackalloc byte[8];
        RandomNumberGenerator.Fill(random);
        Span<char> chars = stackalloc char[9];
        for (int i = 0; i < 4; i++)
        {
            chars[i] = alphabet[random[i] % alphabet.Length];
        }

        chars[4] = '-';
        for (int i = 0; i < 4; i++)
        {
            chars[i + 5] = alphabet[random[i + 4] % alphabet.Length];
        }

        return new string(chars);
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
            if (!string.IsNullOrEmpty(configuredKey) &&
                CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(raw),
                    Encoding.UTF8.GetBytes(configuredKey)))
            {
                return new ValidatedPrincipal(Guid.Empty, "operator", null, "dashboard-operator");
            }
        }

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

    public async Task RevokeSubjectCredentialsAsync(Guid subjectId, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Credentials
            .Where(c => c.SubjectId == subjectId && c.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAt, now), ct);
    }
}
