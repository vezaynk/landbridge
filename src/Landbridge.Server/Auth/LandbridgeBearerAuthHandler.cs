using System.Security.Claims;
using System.Text.Encodings.Web;
using Landbridge.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Landbridge.Server.Auth;

public sealed class LandbridgeBearerAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDbContextFactory<LandbridgeDbContext> dbFactory)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "LandbridgeBearer";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var auth = Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var raw = auth["Bearer ".Length..].Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return AuthenticateResult.Fail("Empty bearer token.");
        }

        var hash = CredentialService.HashToken(raw);
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(Context.RequestAborted);
        var cred = await db.Credentials
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.TokenHash == hash, Context.RequestAborted);

        if (cred is null || cred.RevokedAt is not null)
        {
            return AuthenticateResult.Fail("Invalid or revoked token.");
        }

        if (cred.ExpiresAt is { } exp && exp <= now)
        {
            return AuthenticateResult.Fail("Expired token.");
        }

        var claims = new List<Claim>
        {
            new("credential_id", cred.Id.ToString()),
            new(ClaimTypes.Role, cred.Kind),
            new("kind", cred.Kind),
            new(ClaimTypes.Name, cred.Label),
        };

        if (cred.SubjectId is { } sub)
        {
            claims.Add(new Claim("subject_id", sub.ToString()));
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return AuthenticateResult.Success(ticket);
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var config = Context.RequestServices.GetRequiredService<IConfiguration>();
        var baseUrl = (config["Landbridge:PublicServerUrl"] ?? $"{Request.Scheme}://{Request.Host}").TrimEnd('/');
        Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{baseUrl}/.well-known/oauth-protected-resource/mcp/lead\"";
        return base.HandleChallengeAsync(properties);
    }
}
