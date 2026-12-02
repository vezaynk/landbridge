using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Server.Services;

namespace Landbridge.Server.Endpoints;

public static class OAuthEndpoints
{
    public static void MapOAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // RFC 9728 Protected Resource Metadata
        app.MapGet("/.well-known/oauth-protected-resource", (HttpContext http, SessionOrchestratorService orch) =>
            BuildProtectedResourceMetadata(orch.GetPublicServerUrl(http)));

        app.MapGet("/.well-known/oauth-protected-resource/{**subpath}", (HttpContext http, SessionOrchestratorService orch) =>
            BuildProtectedResourceMetadata(orch.GetPublicServerUrl(http)));

        // RFC 8414 Authorization Server Metadata (advertises both authorization_code + RFC 8628 device_code!)
        app.MapGet("/.well-known/oauth-authorization-server", (HttpContext http, SessionOrchestratorService orch) =>
        {
            var baseUrl = orch.GetPublicServerUrl(http);
            return Results.Json(new
            {
                issuer = baseUrl,
                authorization_endpoint = $"{baseUrl}/oauth/authorize",
                device_authorization_endpoint = $"{baseUrl}/oauth/device",
                token_endpoint = $"{baseUrl}/oauth/token",
                registration_endpoint = $"{baseUrl}/oauth/register",
                response_types_supported = new[] { "code" },
                grant_types_supported = new[]
                {
                    "authorization_code",
                    OnboardingService.DeviceCodeGrantType,
                },
                token_endpoint_auth_methods_supported = new[] { "none", "client_secret_post" },
                code_challenge_methods_supported = new[] { "S256" },
            });
        });

        // RFC 7591 Dynamic Client Registration (ChatGPT, Claude.ai, Claude Code, Cursor)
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

                var clientName = ReadOptionalString(root, "client_name");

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

        // OAuth 2.1 Authorization Endpoint -> validates registered client & redirect_uri, then redirects to Landbridge.Dashboard
        app.MapGet("/oauth/authorize", async (
            HttpContext http,
            OnboardingService onboarding,
            CancellationToken ct) =>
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
                return Results.BadRequest("Missing or invalid OAuth 2.1 PKCE (S256) parameters.");
            }

            var started = await onboarding.StartAuthorizationCodeFlowAsync(
                clientId,
                redirectUri,
                string.IsNullOrEmpty(state) ? null : state,
                codeChallenge,
                onboarding.GetPublicDashboardUrl(),
                ct);

            if (started.DashboardRedirectUrl is null)
            {
                return Results.Json(new { error = started.Error ?? "invalid_request" }, statusCode: started.StatusCode);
            }

            return Results.Redirect(started.DashboardRedirectUrl);
        });

        // RFC 8628 Device Authorization Endpoint (accepts JSON or form-urlencoded; both default to runner unless lead is requested)
        app.MapPost("/oauth/device", async (
            HttpContext http,
            OnboardingService onboarding,
            CancellationToken ct) =>
        {
            DeviceAuthStartRequest req;
            if (http.Request.HasFormContentType)
            {
                var form = await http.Request.ReadFormAsync(ct);
                var explicitKind = form["kind"].FirstOrDefault();
                var scopes = (form["scope"].FirstOrDefault() ?? "")
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                var kind = string.Equals(explicitKind, "lead", StringComparison.OrdinalIgnoreCase) ||
                           (string.IsNullOrEmpty(explicitKind) && scopes.Contains("lead", StringComparer.OrdinalIgnoreCase))
                    ? "lead"
                    : "runner";

                var label = form["label"].FirstOrDefault() ?? form["client_id"].FirstOrDefault() ?? $"{kind}-client";
                var os = form["os"].FirstOrDefault();
                var arch = form["arch"].FirstOrDefault();

                JsonElement? capabilities = null;
                var capsRaw = form["capabilities"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(capsRaw))
                {
                    try
                    {
                        using var parsed = JsonDocument.Parse(capsRaw);
                        if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                        {
                            return Results.BadRequest(new { error = "invalid_request" });
                        }

                        capabilities = parsed.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        return Results.BadRequest(new { error = "invalid_request" });
                    }
                }

                req = new DeviceAuthStartRequest(kind, label, os, arch, capabilities);
            }
            else
            {
                try
                {
                    req = await http.Request.ReadFromJsonAsync(LandbridgeJsonContext.Default.DeviceAuthStartRequest, ct)
                        ?? new DeviceAuthStartRequest("runner", "runner-client");
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "invalid_request" });
                }
            }

            var (statusCode, resp, error) = await onboarding.StartDeviceFlowAsync(req, onboarding.GetPublicDashboardUrl(), ct);
            if (resp is null)
            {
                return Results.Json(new { error = error ?? "slow_down" }, statusCode: statusCode);
            }

            return Results.Json(resp, LandbridgeJsonContext.Default.DeviceAuthStartResponse);
        });

        // Unified OAuth 2.1 Token Endpoint (supports BOTH authorization_code + PKCE AND RFC 8628 device_code!)
        app.MapPost("/oauth/token", async (
            HttpContext http,
            OnboardingService onboarding,
            SessionOrchestratorService orchestrator,
            CancellationToken ct) =>
        {
            string? grantType = null, code = null, codeVerifier = null, redirectUri = null, deviceCode = null;
            if (http.Request.HasFormContentType)
            {
                var form = await http.Request.ReadFormAsync(ct);
                grantType = form["grant_type"];
                code = form["code"];
                codeVerifier = form["code_verifier"];
                redirectUri = form["redirect_uri"];
                deviceCode = form["device_code"];
            }
            else
            {
                JsonDocument doc;
                try
                {
                    doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
                }
                catch (JsonException)
                {
                    return Results.Json(
                        new OAuthTokenResponse(Error: "invalid_request"),
                        LandbridgeJsonContext.Default.OAuthTokenResponse,
                        statusCode: StatusCodes.Status400BadRequest);
                }

                using (doc)
                {
                    var r = doc.RootElement;
                    if (r.ValueKind != JsonValueKind.Object)
                    {
                        return Results.Json(
                            new OAuthTokenResponse(Error: "invalid_request"),
                            LandbridgeJsonContext.Default.OAuthTokenResponse,
                            statusCode: StatusCodes.Status400BadRequest);
                    }

                    grantType = ReadOptionalString(r, "grant_type");
                    code = ReadOptionalString(r, "code");
                    codeVerifier = ReadOptionalString(r, "code_verifier");
                    redirectUri = ReadOptionalString(r, "redirect_uri");
                    deviceCode = ReadOptionalString(r, "device_code");
                }
            }

            var (statusCode, body) = await onboarding.ExchangeTokenAsync(
                grantType,
                code,
                codeVerifier,
                redirectUri,
                deviceCode,
                orchestrator.GetPublicServerUrl(http),
                ct);

            return Results.Json(body, LandbridgeJsonContext.Default.OAuthTokenResponse, statusCode: statusCode);
        });
    }

    private static string? ReadOptionalString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static IResult BuildProtectedResourceMetadata(string baseUrl) =>
        Results.Json(new
        {
            resource = $"{baseUrl}/mcp/lead",
            authorization_servers = new[] { baseUrl },
            bearer_methods_supported = new[] { "header" },
        });
}
