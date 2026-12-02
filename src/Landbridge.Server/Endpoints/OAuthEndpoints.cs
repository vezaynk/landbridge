using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Landbridge.Server.Auth;
using Landbridge.Server.Services;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;

namespace Landbridge.Server.Endpoints;

public static class OAuthEndpoints
{
    public const string OperatorCookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;

    // Serialize concurrent /oauth/token redemptions per authorization code / device code so duplicate
    // in-flight requests cleanly return 400 invalid_grant after the winner commits instead of racing
    // OpenIddict's parent authorization optimistic concurrency check.
    private static readonly SemaphoreSlim[] TokenRedemptionLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Normalizes JSON POST bodies on /oauth/device and /oauth/token into RFC-standard
    /// application/x-www-form-urlencoded before OpenIddict's endpoint extractor runs,
    /// and ensures /oauth/device always carries an explicit "runner" or "lead" scope.
    /// </summary>
    public static void UseOAuthRequestNormalization(this IApplicationBuilder app)
    {
        app.Use(async (http, next) =>
        {
            string? tokenRedemptionKey = null;

            if (HttpMethods.IsPost(http.Request.Method) &&
                (http.Request.Path.Equals("/oauth/device", StringComparison.OrdinalIgnoreCase) ||
                 http.Request.Path.Equals("/oauth/token", StringComparison.OrdinalIgnoreCase)))
            {
                var isDevice = http.Request.Path.Equals("/oauth/device", StringComparison.OrdinalIgnoreCase);
                var contentType = http.Request.ContentType ?? "";

                if (contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                {
                    JsonDocument doc;
                    try
                    {
                        doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                    }
                    catch (JsonException)
                    {
                        http.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await http.Response.WriteAsJsonAsync(new { error = "invalid_request" }, http.RequestAborted);
                        return;
                    }

                    using (doc)
                    {
                        if (doc.RootElement.ValueKind != JsonValueKind.Object)
                        {
                            http.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await http.Response.WriteAsJsonAsync(new { error = "invalid_request" }, http.RequestAborted);
                            return;
                        }

                        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.NameEquals("capabilities"))
                            {
                                if (prop.Value.ValueKind == JsonValueKind.Null)
                                {
                                    continue;
                                }

                                if (prop.Value.ValueKind != JsonValueKind.Object)
                                {
                                    http.Response.StatusCode = StatusCodes.Status400BadRequest;
                                    await http.Response.WriteAsJsonAsync(new { error = "invalid_request" }, http.RequestAborted);
                                    return;
                                }

                                pairs["capabilities"] = prop.Value.GetRawText();
                            }
                            else if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { } s)
                            {
                                pairs[prop.Name] = s;
                            }
                            else if (prop.Value.ValueKind != JsonValueKind.Null)
                            {
                                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await http.Response.WriteAsJsonAsync(new { error = "invalid_request" }, http.RequestAborted);
                                return;
                            }
                        }

                        if (isDevice)
                        {
                            NormalizeDeviceParameters(pairs);
                        }
                        else
                        {
                            NormalizeTokenParameters(pairs);
                            tokenRedemptionKey = pairs.GetValueOrDefault("code") ?? pairs.GetValueOrDefault("device_code");
                        }

                        await ReplaceFormBodyAsync(http, pairs);
                    }
                }
                else if (http.Request.HasFormContentType)
                {
                    var form = await http.Request.ReadFormAsync(http.RequestAborted);
                    var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var kv in form)
                    {
                        pairs[kv.Key] = kv.Value.ToString();
                    }

                    if (isDevice)
                    {
                        if (pairs.TryGetValue("capabilities", out var capsRaw) && !string.IsNullOrWhiteSpace(capsRaw))
                        {
                            try
                            {
                                using var parsed = JsonDocument.Parse(capsRaw);
                                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                                {
                                    http.Response.StatusCode = StatusCodes.Status400BadRequest;
                                    await http.Response.WriteAsJsonAsync(new { error = "invalid_request" }, http.RequestAborted);
                                    return;
                                }
                            }
                            catch (JsonException)
                            {
                                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await http.Response.WriteAsJsonAsync(new { error = "invalid_request" }, http.RequestAborted);
                                return;
                            }
                        }

                        NormalizeDeviceParameters(pairs);
                    }
                    else
                    {
                        NormalizeTokenParameters(pairs);
                        tokenRedemptionKey = pairs.GetValueOrDefault("code") ?? pairs.GetValueOrDefault("device_code");
                    }

                    await ReplaceFormBodyAsync(http, pairs);
                }
            }

            // Gate consent & device-verification endpoints on operator auth/CSRF BEFORE OpenIddict's
            // UseAuthentication() runs, preventing unauthenticated user_code / client_id DB probing.
            if (http.Request.Path.Equals("/oauth/verify", StringComparison.OrdinalIgnoreCase) ||
                http.Request.Path.Equals("/oauth/authorize", StringComparison.OrdinalIgnoreCase))
            {
                var credentials = http.RequestServices.GetRequiredService<CredentialService>();
                var config = http.RequestServices.GetRequiredService<IConfiguration>();

                if (HttpMethods.IsPost(http.Request.Method))
                {
                    http.Request.EnableBuffering();
                    var antiforgery = http.RequestServices.GetRequiredService<IAntiforgery>();
                    var authorized = await AuthorizeConsentPostAsync(http, credentials, config, antiforgery, http.RequestAborted);
                    if (http.Request.Body.CanSeek)
                    {
                        http.Request.Body.Position = 0;
                    }

                    if (!authorized)
                    {
                        http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return;
                    }
                }
                else if (HttpMethods.IsGet(http.Request.Method) &&
                         http.Request.Path.Equals("/oauth/verify", StringComparison.OrdinalIgnoreCase) &&
                         !await IsAuthorizedOperatorAsync(http, credentials, config, http.RequestAborted))
                {
                    var returnUrl = $"{http.Request.Path}{http.Request.QueryString}";
                    http.Response.Redirect($"/oauth/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
                    return;
                }
            }

            if (!string.IsNullOrEmpty(tokenRedemptionKey))
            {
                var stripe = TokenRedemptionLocks[StringComparer.Ordinal.GetHashCode(tokenRedemptionKey) & (TokenRedemptionLocks.Length - 1)];
                await stripe.WaitAsync(http.RequestAborted);
                try
                {
                    await next();
                }
                finally
                {
                    stripe.Release();
                }

                return;
            }

            await next();
        });
    }

    public static void MapOAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // RFC 9728 Protected Resource Metadata
        app.MapGet("/.well-known/oauth-protected-resource", (HttpContext http, SessionOrchestratorService orch) =>
            BuildProtectedResourceMetadata(orch.GetPublicServerUrl(http)));

        app.MapGet("/.well-known/oauth-protected-resource/{**subpath}", (HttpContext http, SessionOrchestratorService orch) =>
            BuildProtectedResourceMetadata(orch.GetPublicServerUrl(http)));

        // Operator login for non-loopback or passphrase-protected consent/verification
        app.MapGet("/oauth/login", (HttpContext http, IAntiforgery antiforgery) =>
        {
            var returnUrl = SafeLocalReturnUrl(http.Request.Query["returnUrl"]);
            var error = http.Request.Query.ContainsKey("error");
            var tokens = antiforgery.GetAndStoreTokens(http);
            var enc = HtmlEncoder.Default;

            var html = $$$"""
                <!DOCTYPE html>
                <html><head><meta charset="utf-8"><title>Landbridge Operator Sign-In</title>
                <style>{{{ConsentStyles}}}</style></head>
                <body><div class="card">
                  <h2>Landbridge Operator Sign-In</h2>
                  {{{(error ? "<p class=\"err\">Invalid operator passphrase or API key.</p>" : "")}}}
                  <form method="post" action="/oauth/login">
                    <input type="hidden" name="{{{enc.Encode(tokens.FormFieldName)}}}" value="{{{enc.Encode(tokens.RequestToken ?? "")}}}" />
                    <input type="hidden" name="returnUrl" value="{{{enc.Encode(returnUrl)}}}" />
                    <label>Operator Passphrase</label>
                    <input type="password" name="secret" autofocus required />
                    <div class="actions"><button type="submit" class="primary">Sign In</button></div>
                  </form>
                </div></body></html>
                """;
            return Results.Content(html, "text/html; charset=utf-8");
        });

        app.MapPost("/oauth/login", async (
            HttpContext http,
            IAntiforgery antiforgery,
            IConfiguration config) =>
        {
            try
            {
                await antiforgery.ValidateRequestAsync(http);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.BadRequest(new { error = "invalid_csrf_token" });
            }

            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            var entered = form["secret"].ToString();
            var returnUrl = SafeLocalReturnUrl(form["returnUrl"]);
            var expected = config["Landbridge:OperatorPassphrase"];
            if (string.IsNullOrEmpty(expected))
            {
                expected = config["Landbridge:OperatorApiKey"];
            }

            if (string.IsNullOrEmpty(expected) || !FixedTimeEqualsUtf8(entered, expected))
            {
                return Results.Redirect($"/oauth/login?error=1&returnUrl={Uri.EscapeDataString(returnUrl)}");
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator")], OperatorCookieScheme);
            await http.SignInAsync(OperatorCookieScheme, new ClaimsPrincipal(identity));
            return Results.Redirect(returnUrl);
        });

        // RFC 7591 Dynamic Client Registration (rate-limited, strict redirect_uri pinning, backed by OpenIddict Applications)
        app.MapPost("/oauth/register", async (
            HttpContext http,
            OnboardingService onboarding,
            CancellationToken ct) =>
        {
            JsonDocument doc;
            try
            {
                doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            }
            catch (JsonException)
            {
                return Results.Json(new { error = "invalid_client_metadata" }, statusCode: StatusCodes.Status400BadRequest);
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return Results.Json(new { error = "invalid_client_metadata" }, statusCode: StatusCodes.Status400BadRequest);
                }

                var clientName = root.TryGetProperty("client_name", out var cn) && cn.ValueKind == JsonValueKind.String
                    ? cn.GetString()
                    : null;

                if (!root.TryGetProperty("redirect_uris", out var uris) || uris.ValueKind != JsonValueKind.Array)
                {
                    return Results.Json(new { error = "invalid_redirect_uri" }, statusCode: StatusCodes.Status400BadRequest);
                }

                var redirectUris = new List<string>();
                foreach (var u in uris.EnumerateArray())
                {
                    if (u.ValueKind != JsonValueKind.String || u.GetString() is not { Length: > 0 } str)
                    {
                        return Results.Json(new { error = "invalid_redirect_uri" }, statusCode: StatusCodes.Status400BadRequest);
                    }

                    redirectUris.Add(str);
                }

                var (statusCode, clientId, savedName, savedUris, error) =
                    await onboarding.RegisterClientAsync(clientName, redirectUris, ct);
                if (error is not null || clientId is null)
                {
                    return Results.Json(new { error = error ?? "invalid_client_metadata" }, statusCode: statusCode);
                }

                return Results.Json(new
                {
                    client_id = clientId,
                    client_name = savedName,
                    redirect_uris = savedUris,
                    grant_types = new[] { "authorization_code" },
                    response_types = new[] { "code" },
                    token_endpoint_auth_method = "none",
                }, statusCode: StatusCodes.Status201Created);
            }
        });

        // Session-bound OpenIddict OAuth 2.1 Authorization Consent (zero writes to attention_items)
        app.MapGet("/oauth/authorize", async (
            HttpContext http,
            IOpenIddictApplicationManager applicationManager,
            CredentialService credentials,
            IConfiguration config,
            IAntiforgery antiforgery,
            CancellationToken ct) =>
        {
            if (!await IsAuthorizedOperatorAsync(http, credentials, config, ct))
            {
                var returnUrl = $"{http.Request.Path}{http.Request.QueryString}";
                return Results.Redirect($"/oauth/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
            }

            var request = http.GetOpenIddictServerRequest()
                ?? throw new InvalidOperationException("OpenIddict authorization request missing.");
            var appEntity = await applicationManager.FindByClientIdAsync(request.ClientId!, ct);
            if (appEntity is null || string.IsNullOrEmpty(request.RedirectUri))
            {
                return Results.BadRequest(new { error = "invalid_client" });
            }

            var clientName = OnboardingService.SanitizeDisplayLabel(
                await applicationManager.GetDisplayNameAsync(appEntity, ct),
                "mcp-client");
            var redirectUri = request.RedirectUri!;
            var target = OnboardingService.DescribeRedirectTarget(redirectUri);
            var isPunycode = Uri.TryCreate(redirectUri, UriKind.Absolute, out var parsed) &&
                             parsed.IdnHost.Contains("xn--", StringComparison.OrdinalIgnoreCase);

            var tokens = antiforgery.GetAndStoreTokens(http);
            var enc = HtmlEncoder.Default;
            var hiddenInputs = new StringBuilder();
            hiddenInputs.Append($"<input type=\"hidden\" name=\"{enc.Encode(tokens.FormFieldName)}\" value=\"{enc.Encode(tokens.RequestToken ?? "")}\" />");
            foreach (var param in request.GetParameters())
            {
                if (string.Equals(param.Key, "decision", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(param.Key, tokens.FormFieldName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if ((string?)param.Value is { } s)
                {
                    hiddenInputs.Append($"<input type=\"hidden\" name=\"{enc.Encode(param.Key)}\" value=\"{enc.Encode(s)}\" />");
                }
            }

            var html = $$$"""
                <!DOCTYPE html>
                <html><head><meta charset="utf-8"><title>Authorize OAuth Lead</title>
                <style>{{{ConsentStyles}}}</style></head>
                <body><div class="card">
                  <h2>Authorize OAuth Lead</h2>
                  <div class="dest-box">
                    <div><strong>Callback destination (receives authorization code):</strong> <code class="dest">{{{enc.Encode(target)}}}</code>
                    {{{(isPunycode ? "<span class=\"badge\">IDN / Punycode domain</span>" : "")}}}</div>
                    <div class="meta">Full redirect URI: <code>{{{enc.Encode(redirectUri)}}}</code></div>
                    <div class="meta">Unverified self-registered client name: <code>{{{enc.Encode(clientName)}}}</code> (<code>{{{enc.Encode(request.ClientId!)}}}</code>)</div>
                    <div class="note">Client names come from open registration. Only approve if you initiated this sign-in and trust <strong>{{{enc.Encode(target)}}}</strong>.</div>
                  </div>
                  <form method="post" action="/oauth/authorize">
                    {{{hiddenInputs}}}
                    <div class="actions">
                      <button type="submit" name="decision" value="approve" class="primary">Approve → {{{enc.Encode(target)}}}</button>
                      <button type="submit" name="decision" value="deny" class="danger">Deny</button>
                    </div>
                  </form>
                </div></body></html>
                """;
            return Results.Content(html, "text/html; charset=utf-8");
        });

        app.MapPost("/oauth/authorize", async (
            HttpContext http,
            IOpenIddictApplicationManager applicationManager,
            CredentialService credentials,
            IConfiguration config,
            IAntiforgery antiforgery,
            CancellationToken ct) =>
        {
            if (!await AuthorizeConsentPostAsync(http, credentials, config, antiforgery, ct))
            {
                return Results.Unauthorized();
            }

            var request = http.GetOpenIddictServerRequest()
                ?? throw new InvalidOperationException("OpenIddict authorization request missing.");
            var form = await http.Request.ReadFormAsync(ct);
            var decision = form["decision"].Count == 1 ? form["decision"][0] : null;

            if (!string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Forbid(authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
            }

            var appEntity = await applicationManager.FindByClientIdAsync(request.ClientId!, ct);
            if (appEntity is null || string.IsNullOrEmpty(request.RedirectUri))
            {
                return Results.BadRequest(new { error = "invalid_client" });
            }

            var clientName = OnboardingService.SanitizeDisplayLabel(
                await applicationManager.GetDisplayNameAsync(appEntity, ct),
                "mcp-client");
            var target = OnboardingService.DescribeRedirectTarget(request.RedirectUri!);

            var identity = new ClaimsIdentity(
                OpenIddictServerAspNetCoreDefaults.AuthenticationScheme,
                OpenIddictConstants.Claims.Name,
                OpenIddictConstants.Claims.Role);
            identity.SetClaim(OpenIddictConstants.Claims.Subject, $"pending:{Guid.CreateVersion7()}");
            identity.SetClaim("lb_kind", "lead");
            identity.SetClaim("lb_label", $"{clientName} ({target})");

            var principal = new ClaimsPrincipal(identity);
            principal.SetScopes("lead");
            return Results.SignIn(principal, authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        });

        // RFC 8628 End-User Device Verification (/oauth/verify)
        app.MapGet("/oauth/verify", async (
            HttpContext http,
            CredentialService credentials,
            IConfiguration config,
            IAntiforgery antiforgery,
            CancellationToken ct) =>
        {
            if (!await IsAuthorizedOperatorAsync(http, credentials, config, ct))
            {
                var returnUrl = $"{http.Request.Path}{http.Request.QueryString}";
                return Results.Redirect($"/oauth/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
            }

            var enc = HtmlEncoder.Default;
            var done = http.Request.Query["done"].ToString();
            if (done is "approved" or "denied")
            {
                var doneHtml = $$$"""
                    <!DOCTYPE html>
                    <html><head><meta charset="utf-8"><title>Device Verification</title>
                    <style>{{{ConsentStyles}}}</style></head>
                    <body><div class="card">
                      <h2>Device {{{(done == "approved" ? "Approved" : "Denied")}}}</h2>
                      <p class="note">You can return to your terminal or agent session.</p>
                    </div></body></html>
                    """;
                return Results.Content(doneHtml, "text/html; charset=utf-8");
            }

            var tokens = antiforgery.GetAndStoreTokens(http);
            var authResult = await http.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            var suppliedCode = http.Request.Query["user_code"].ToString();

            if (authResult.Succeeded &&
                authResult.Principal is { } userCodePrincipal &&
                !string.IsNullOrEmpty(userCodePrincipal.GetClaim(OpenIddictConstants.Claims.Private.DeviceCodeId)))
            {
                var kind = userCodePrincipal.GetClaim("lb_kind") ?? "runner";
                var label = OnboardingService.SanitizeDisplayLabel(userCodePrincipal.GetClaim("lb_label"), $"{kind}-client");
                var verifyHtml = $$$"""
                    <!DOCTYPE html>
                    <html><head><meta charset="utf-8"><title>Verify Device Code</title>
                    <style>{{{ConsentStyles}}}</style></head>
                    <body><div class="card">
                      <h2>Confirm Device Pairing</h2>
                      <div class="dest-box">
                        <div><strong>Terminal Verification Code:</strong> <code class="dest">{{{enc.Encode(suppliedCode)}}}</code></div>
                        <div class="meta">Requested role: <code>{{{enc.Encode(kind)}}}</code></div>
                        <div class="meta">Unverified caller label: <code>{{{enc.Encode(label)}}}</code></div>
                        <div class="note">Only approve if this exact code is displayed on your own terminal or agent session.</div>
                      </div>
                      <form method="post" action="/oauth/verify">
                        <input type="hidden" name="{{{enc.Encode(tokens.FormFieldName)}}}" value="{{{enc.Encode(tokens.RequestToken ?? "")}}}" />
                        <input type="hidden" name="user_code" value="{{{enc.Encode(suppliedCode)}}}" />
                        <div class="actions">
                          <button type="submit" name="decision" value="approve" class="primary">Approve Code {{{enc.Encode(suppliedCode)}}}</button>
                          <button type="submit" name="decision" value="deny" class="danger">Deny</button>
                        </div>
                      </form>
                    </div></body></html>
                    """;
                return Results.Content(verifyHtml, "text/html; charset=utf-8");
            }

            var invalidMsg = !string.IsNullOrWhiteSpace(suppliedCode) || http.Request.Query.ContainsKey("error")
                ? "<p class=\"err\">Invalid or expired verification code.</p>"
                : "";
            var entryHtml = $$$"""
                <!DOCTYPE html>
                <html><head><meta charset="utf-8"><title>Verify Device Code</title>
                <style>{{{ConsentStyles}}}</style></head>
                <body><div class="card">
                  <h2>Enter Device Verification Code</h2>
                  {{{invalidMsg}}}
                  <form method="get" action="/oauth/verify">
                    <label>User Code from Terminal</label>
                    <input type="text" name="user_code" placeholder="XXXX-XXXX-XXXX" autofocus required />
                    <div class="actions"><button type="submit" class="primary">Continue</button></div>
                  </form>
                </div></body></html>
                """;
            return Results.Content(entryHtml, "text/html; charset=utf-8");
        });

        app.MapPost("/oauth/verify", async (
            HttpContext http,
            CredentialService credentials,
            IConfiguration config,
            IAntiforgery antiforgery,
            CancellationToken ct) =>
        {
            if (!await AuthorizeConsentPostAsync(http, credentials, config, antiforgery, ct))
            {
                return Results.Unauthorized();
            }

            var authResult = await http.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            if (!authResult.Succeeded ||
                authResult.Principal is not { } userCodePrincipal ||
                string.IsNullOrEmpty(userCodePrincipal.GetClaim(OpenIddictConstants.Claims.Private.DeviceCodeId)))
            {
                return Results.Conflict(new { error = "invalid_or_expired_user_code" });
            }

            var form = await http.Request.ReadFormAsync(ct);
            var decision = form["decision"].Count == 1 ? form["decision"][0] : null;
            if (!string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Forbid(
                    properties: new AuthenticationProperties { RedirectUri = "/oauth/verify?done=denied" },
                    authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
            }

            var kind = userCodePrincipal.GetClaim("lb_kind") ?? "runner";
            var label = OnboardingService.SanitizeDisplayLabel(userCodePrincipal.GetClaim("lb_label"), $"{kind}-client");
            var identity = new ClaimsIdentity(
                OpenIddictServerAspNetCoreDefaults.AuthenticationScheme,
                OpenIddictConstants.Claims.Name,
                OpenIddictConstants.Claims.Role);
            identity.SetClaim(OpenIddictConstants.Claims.Subject, $"pending:{Guid.CreateVersion7()}");
            identity.SetClaim("lb_kind", kind);
            identity.SetClaim("lb_label", label);
            if (userCodePrincipal.GetClaim("lb_os") is { Length: > 0 } os) identity.SetClaim("lb_os", os);
            if (userCodePrincipal.GetClaim("lb_arch") is { Length: > 0 } arch) identity.SetClaim("lb_arch", arch);
            if (userCodePrincipal.GetClaim("lb_caps") is { Length: > 0 } caps) identity.SetClaim("lb_caps", caps);

            var principal = new ClaimsPrincipal(identity);
            principal.SetScopes(kind);
            return Results.SignIn(
                principal,
                properties: new AuthenticationProperties { RedirectUri = "/oauth/verify?done=approved" },
                authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        });
    }

    private static async Task<bool> IsAuthorizedOperatorAsync(
        HttpContext http,
        CredentialService credentials,
        IConfiguration config,
        CancellationToken ct)
    {
        if (await credentials.ValidateBearerAsync(http, "operator", ct) is not null)
        {
            return true;
        }

        var cookieAuth = await http.AuthenticateAsync(OperatorCookieScheme);
        if (cookieAuth.Succeeded)
        {
            return true;
        }

        if (!string.IsNullOrEmpty(config["Landbridge:OperatorPassphrase"]) ||
            !string.IsNullOrEmpty(config["Landbridge:OperatorApiKey"]))
        {
            return false;
        }

        if (http.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip))
        {
            return false;
        }

        // Localhost tunnels / reverse proxies (cloudflared, ngrok, caddy) connect from 127.0.0.1
        // with a non-loopback Host or forwarding headers — never treat proxied traffic as local operator!
        var headers = http.Request.Headers;
        if (headers.ContainsKey("Forwarded") ||
            headers.ContainsKey("X-Forwarded-For") ||
            headers.ContainsKey("X-Forwarded-Host") ||
            headers.ContainsKey("X-Forwarded-Proto") ||
            headers.ContainsKey("X-Real-IP") ||
            headers.ContainsKey("CF-Connecting-IP"))
        {
            return false;
        }

        var host = http.Request.Host.Host;
        return string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> AuthorizeConsentPostAsync(
        HttpContext http,
        CredentialService credentials,
        IConfiguration config,
        IAntiforgery antiforgery,
        CancellationToken ct)
    {
        // Programmatic operator API callers pass Bearer <OperatorApiKey> (immune to browser form CSRF).
        if (await credentials.ValidateBearerAsync(http, "operator", ct) is not null)
        {
            return true;
        }

        try
        {
            await antiforgery.ValidateRequestAsync(http);
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }

        return await IsAuthorizedOperatorAsync(http, credentials, config, ct);
    }

    private static void NormalizeDeviceParameters(Dictionary<string, string> pairs)
    {
        var explicitKind = pairs.GetValueOrDefault("kind");
        var rawScope = pairs.GetValueOrDefault("scope") ?? "";
        var scopes = rawScope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var kind = string.Equals(explicitKind, "lead", StringComparison.OrdinalIgnoreCase) ||
                   (string.IsNullOrEmpty(explicitKind) && scopes.Contains("lead", StringComparer.OrdinalIgnoreCase))
            ? "lead"
            : "runner";

        if (!pairs.ContainsKey("label") &&
            pairs.TryGetValue("client_id", out var callerClientId) &&
            !string.IsNullOrWhiteSpace(callerClientId) &&
            !string.Equals(callerClientId, OnboardingService.BuiltInDeviceClientId, StringComparison.Ordinal))
        {
            pairs["label"] = callerClientId;
        }

        pairs["client_id"] = OnboardingService.BuiltInDeviceClientId;
        pairs["kind"] = kind;
        pairs["scope"] = kind;
    }

    private static void NormalizeTokenParameters(Dictionary<string, string> pairs)
    {
        if (pairs.TryGetValue("grant_type", out var gt) &&
            (string.Equals(gt, "device_code", StringComparison.Ordinal) ||
             string.Equals(gt, OnboardingService.DeviceCodeGrantType, StringComparison.Ordinal)))
        {
            pairs["grant_type"] = OnboardingService.DeviceCodeGrantType;
            if (!pairs.ContainsKey("client_id") || string.IsNullOrWhiteSpace(pairs["client_id"]))
            {
                pairs["client_id"] = OnboardingService.BuiltInDeviceClientId;
            }
        }
    }

    private static async Task ReplaceFormBodyAsync(HttpContext http, Dictionary<string, string> pairs)
    {
        using var encoded = new FormUrlEncodedContent(pairs);
        var bytes = await encoded.ReadAsByteArrayAsync(http.RequestAborted);
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.ContentLength = bytes.Length;
        http.Request.Body = new MemoryStream(bytes);
        http.Request.Form = new FormCollection(
            pairs.ToDictionary(
                kv => kv.Key,
                kv => new Microsoft.Extensions.Primitives.StringValues(kv.Value),
                StringComparer.Ordinal));
    }

    private static string SafeLocalReturnUrl(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) &&
        raw.StartsWith('/') &&
        !raw.StartsWith("//", StringComparison.Ordinal) &&
        !raw.StartsWith("/\\", StringComparison.Ordinal)
            ? raw
            : "/oauth/verify";

    private static bool FixedTimeEqualsUtf8(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static IResult BuildProtectedResourceMetadata(string baseUrl) =>
        Results.Json(new
        {
            resource = $"{baseUrl}/mcp/lead",
            authorization_servers = new[] { baseUrl },
            bearer_methods_supported = new[] { "header" },
        });

    private const string ConsentStyles = """
        body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; background: #0d1117; color: #e6edf3; display: flex; align-items: center; justify-content: center; min-height: 100vh; margin: 0; }
        .card { background: #161b22; border: 1px solid #30363d; border-radius: 8px; padding: 1.5rem; max-width: 540px; width: 92%; }
        h2 { margin-top: 0; font-size: 1.2rem; }
        .dest-box { border: 1px solid #d97706; background: rgba(217,119,6,0.1); border-radius: 6px; padding: 0.85rem; margin-bottom: 1rem; }
        .dest { font-size: 1rem; font-weight: 700; color: #fbbf24; }
        .meta { margin-top: 0.35rem; font-size: 0.88rem; color: #8b949e; word-break: break-all; }
        .note { margin-top: 0.5rem; font-size: 0.86rem; color: #8b949e; }
        .err { color: #f85149; font-size: 0.9rem; }
        .badge { display: inline-block; background: #d97706; color: #0d1117; font-size: 0.75rem; font-weight: 700; padding: 2px 6px; border-radius: 4px; margin-left: 6px; }
        input[type=text], input[type=password] { width: 100%; box-sizing: border-box; padding: 0.5rem; margin: 0.4rem 0 0.9rem; background: #0d1117; border: 1px solid #30363d; border-radius: 6px; color: #e6edf3; font-family: monospace; }
        .actions { display: flex; gap: 0.6rem; margin-top: 0.5rem; }
        button { padding: 0.55rem 1rem; border-radius: 6px; border: 1px solid #30363d; cursor: pointer; font-weight: 600; }
        button.primary { background: #238636; border-color: #2ea043; color: #fff; }
        button.danger { background: #da3633; border-color: #f85149; color: #fff; }
        code { font-family: ui-monospace, SFMono-Regular, Menlo, monospace; }
        """;
}
