using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Landbridge.Server.Services;
using Microsoft.EntityFrameworkCore;

namespace Landbridge.Server.Endpoints;

public static class McpOAuthEndpoints
{
    public static void MapMcpOAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // RFC 9728 Protected Resource Metadata (root + subpath mirror for /mcp/lead)
        app.MapGet("/.well-known/oauth-protected-resource", (HttpContext http, SessionOrchestratorService orch) =>
            BuildProtectedResourceMetadata(orch.GetPublicServerUrl(http)));

        app.MapGet("/.well-known/oauth-protected-resource/{**subpath}", (HttpContext http, SessionOrchestratorService orch) =>
            BuildProtectedResourceMetadata(orch.GetPublicServerUrl(http)));

        // RFC 8414 Authorization Server Metadata
        app.MapGet("/.well-known/oauth-authorization-server", (HttpContext http, SessionOrchestratorService orch) =>
        {
            var baseUrl = orch.GetPublicServerUrl(http);
            return Results.Json(new
            {
                issuer = baseUrl,
                authorization_endpoint = $"{baseUrl}/oauth/authorize",
                token_endpoint = $"{baseUrl}/oauth/token",
                registration_endpoint = $"{baseUrl}/oauth/register",
                response_types_supported = new[] { "code" },
                grant_types_supported = new[] { "authorization_code" },
                token_endpoint_auth_methods_supported = new[] { "none", "client_secret_post" },
                code_challenge_methods_supported = new[] { "S256" },
            });
        });

        // RFC 7591 Dynamic Client Registration (used by ChatGPT, Claude.ai, Cursor, etc.)
        app.MapPost("/oauth/register", async (HttpContext http, CancellationToken ct) =>
        {
            using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;
            var clientName = root.TryGetProperty("client_name", out var cn) && cn.ValueKind == JsonValueKind.String
                ? cn.GetString() ?? "mcp-client"
                : "mcp-client";

            var redirectUris = new List<string>();
            if (root.TryGetProperty("redirect_uris", out var uris) && uris.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in uris.EnumerateArray())
                {
                    if (u.ValueKind == JsonValueKind.String && u.GetString() is { Length: > 0 } str)
                    {
                        redirectUris.Add(str);
                    }
                }
            }

            if (redirectUris.Count == 0)
            {
                return Results.BadRequest(new { error = "invalid_redirect_uri" });
            }

            var clientId = $"client_{Guid.CreateVersion7():N}";
            return Results.Json(new
            {
                client_id = clientId,
                client_name = clientName,
                redirect_uris = redirectUris,
                grant_types = new[] { "authorization_code" },
                response_types = new[] { "code" },
                token_endpoint_auth_method = "none",
            }, statusCode: StatusCodes.Status201Created);
        });

        // OAuth 2.1 Authorization Endpoint (Consent UI)
        app.MapGet("/oauth/authorize", (HttpContext http, IConfiguration config) =>
        {
            var clientId = http.Request.Query["client_id"].ToString();
            var redirectUri = http.Request.Query["redirect_uri"].ToString();
            var state = http.Request.Query["state"].ToString();
            var codeChallenge = http.Request.Query["code_challenge"].ToString();
            var method = http.Request.Query["code_challenge_method"].ToString();

            if (string.IsNullOrWhiteSpace(clientId) ||
                string.IsNullOrWhiteSpace(redirectUri) ||
                string.IsNullOrWhiteSpace(codeChallenge) ||
                (!string.IsNullOrEmpty(method) && !string.Equals(method, "S256", StringComparison.OrdinalIgnoreCase)))
            {
                return Results.BadRequest("Missing required OAuth 2.1 PKCE (S256) parameters.");
            }

            bool needsPassphrase = !string.IsNullOrEmpty(config["Landbridge:OperatorPassphrase"]);
            var passphraseField = needsPassphrase
                ? """<div style="margin-bottom:0.75rem;"><label style="color:#8b949e;font-size:12px;">Operator Passphrase</label><input type="password" name="passphrase" required style="width:100%;padding:0.45rem;background:#0b0e14;border:1px solid #252f42;color:#e6edf3;border-radius:6px;" /></div>"""
                : "";

            var html = $$$"""
                <!DOCTYPE html>
                <html lang="en">
                <head>
                  <meta charset="utf-8" />
                  <meta name="viewport" content="width=device-width, initial-scale=1" />
                  <title>Authorize Landbridge Lead</title>
                </head>
                <body style="margin:0;background:#0b0e14;color:#e6edf3;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif;display:flex;align-items:center;justify-content:center;min-height:100vh;">
                  <form method="post" action="/oauth/authorize" style="background:#131822;border:1px solid #252f42;border-radius:10px;padding:1.5rem;width:380px;">
                    <h3 style="margin-top:0;">Authorize MCP Lead</h3>
                    <p style="color:#8b949e;font-size:13px;">Grant <code>{{{WebUtility.HtmlEncode(clientId)}}}</code> its own isolated Landbridge Lead scope.</p>
                    <input type="hidden" name="client_id" value="{{{WebUtility.HtmlEncode(clientId)}}}" />
                    <input type="hidden" name="redirect_uri" value="{{{WebUtility.HtmlEncode(redirectUri)}}}" />
                    <input type="hidden" name="state" value="{{{WebUtility.HtmlEncode(state)}}}" />
                    <input type="hidden" name="code_challenge" value="{{{WebUtility.HtmlEncode(codeChallenge)}}}" />
                    <div style="margin-bottom:0.75rem;">
                      <label style="color:#8b949e;font-size:12px;">Scope Label</label>
                      <input type="text" name="scope_label" value="remote-lead" required style="width:100%;padding:0.45rem;background:#0b0e14;border:1px solid #252f42;color:#e6edf3;border-radius:6px;box-sizing:border-box;" />
                    </div>
                    {{{passphraseField}}}
                    <div style="display:flex;gap:0.5rem;">
                      <button type="submit" name="decision" value="approve" style="flex:1;padding:0.5rem;background:#1f6feb;border:1px solid #388bfd;color:#fff;border-radius:6px;cursor:pointer;font-weight:600;">Approve Lead</button>
                      <button type="submit" name="decision" value="deny" style="padding:0.5rem 0.85rem;background:transparent;border:1px solid #f85149;color:#f85149;border-radius:6px;cursor:pointer;">Deny</button>
                    </div>
                  </form>
                </body>
                </html>
                """;
            return Results.Content(html, "text/html");
        });

        app.MapPost("/oauth/authorize", async (
            HttpContext http,
            IConfiguration config,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            CancellationToken ct) =>
        {
            var form = await http.Request.ReadFormAsync(ct);
            var clientId = form["client_id"].ToString();
            var redirectUri = form["redirect_uri"].ToString();
            var state = form["state"].ToString();
            var codeChallenge = form["code_challenge"].ToString();
            var scopeLabel = form["scope_label"].ToString();
            var decision = form["decision"].ToString();

            if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out _))
            {
                return Results.BadRequest("Invalid redirect_uri.");
            }

            var requiredPassphrase = config["Landbridge:OperatorPassphrase"];
            if (!string.IsNullOrEmpty(requiredPassphrase))
            {
                var entered = form["passphrase"].ToString();
                if (!string.Equals(entered, requiredPassphrase, StringComparison.Ordinal))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
            }

            var sep = redirectUri.Contains('?') ? "&" : "?";
            if (!string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase))
            {
                var denyUrl = $"{redirectUri}{sep}error=access_denied" +
                              (string.IsNullOrEmpty(state) ? "" : $"&state={Uri.EscapeDataString(state)}");
                return Results.Redirect(denyUrl);
            }

            var rawCode = CredentialService.GenerateRawToken("lbr_ac");
            var now = DateTimeOffset.UtcNow;

            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                db.OAuthCodes.Add(new OAuthAuthorizationCodeEntity
                {
                    Id = Guid.CreateVersion7(),
                    CodeHash = CredentialService.HashToken(rawCode),
                    ClientId = clientId,
                    RedirectUri = redirectUri,
                    CodeChallenge = codeChallenge,
                    ScopeLabel = string.IsNullOrWhiteSpace(scopeLabel) ? "oauth-lead" : scopeLabel.Trim(),
                    ExpiresAt = now.AddMinutes(5),
                    CreatedAt = now,
                });
                await db.SaveChangesAsync(ct);
            }

            var target = $"{redirectUri}{sep}code={Uri.EscapeDataString(rawCode)}" +
                         (string.IsNullOrEmpty(state) ? "" : $"&state={Uri.EscapeDataString(state)}");
            return Results.Redirect(target);
        });

        // OAuth 2.1 Token Endpoint (PKCE S256 verification -> mints isolated Scope + Lead Bearer token)
        app.MapPost("/oauth/token", async (
            HttpContext http,
            IDbContextFactory<LandbridgeDbContext> dbFactory,
            CredentialService credentials,
            CancellationToken ct) =>
        {
            string? grantType = null, code = null, codeVerifier = null, redirectUri = null;
            if (http.Request.HasFormContentType)
            {
                var form = await http.Request.ReadFormAsync(ct);
                grantType = form["grant_type"];
                code = form["code"];
                codeVerifier = form["code_verifier"];
                redirectUri = form["redirect_uri"];
            }
            else
            {
                using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
                var r = doc.RootElement;
                grantType = r.TryGetProperty("grant_type", out var gt) ? gt.GetString() : null;
                code = r.TryGetProperty("code", out var c) ? c.GetString() : null;
                codeVerifier = r.TryGetProperty("code_verifier", out var cv) ? cv.GetString() : null;
                redirectUri = r.TryGetProperty("redirect_uri", out var ru) ? ru.GetString() : null;
            }

            if (grantType != "authorization_code" || string.IsNullOrEmpty(code) || string.IsNullOrEmpty(codeVerifier))
            {
                return Results.BadRequest(new { error = "invalid_request" });
            }

            var codeHash = CredentialService.HashToken(code);
            var now = DateTimeOffset.UtcNow;
            string scopeLabel;

            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var authCode = await db.OAuthCodes.FirstOrDefaultAsync(x => x.CodeHash == codeHash, ct);
                if (authCode is null || authCode.ConsumedAt is not null || authCode.ExpiresAt <= now)
                {
                    return Results.BadRequest(new { error = "invalid_grant" });
                }

                if (!string.IsNullOrEmpty(redirectUri) && !string.Equals(authCode.RedirectUri, redirectUri, StringComparison.Ordinal))
                {
                    return Results.BadRequest(new { error = "invalid_grant" });
                }

                var computedChallenge = Base64UrlSha256(codeVerifier);
                if (!CryptographicOperations.FixedTimeEquals(
                        Encoding.ASCII.GetBytes(computedChallenge),
                        Encoding.ASCII.GetBytes(authCode.CodeChallenge)))
                {
                    return Results.BadRequest(new { error = "invalid_grant" });
                }

                authCode.ConsumedAt = now;
                scopeLabel = authCode.ScopeLabel;
                await db.SaveChangesAsync(ct);
            }

            var scopeId = Guid.CreateVersion7();
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                db.Scopes.Add(new ScopeEntity
                {
                    Id = scopeId,
                    Label = scopeLabel,
                    CreatedAt = now,
                });
                await db.SaveChangesAsync(ct);
            }

            var (_, rawToken) = await credentials.MintCredentialAsync("lead", scopeId, scopeLabel, ct: ct);
            return Results.Json(new
            {
                access_token = rawToken,
                token_type = "Bearer",
                scope = "lead",
            });
        });
    }

    private static IResult BuildProtectedResourceMetadata(string baseUrl) =>
        Results.Json(new
        {
            resource = $"{baseUrl}/mcp/lead",
            authorization_servers = new[] { baseUrl },
            bearer_methods_supported = new[] { "header" },
        });

    private static string Base64UrlSha256(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
