using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using ElectricSql;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Landbridge.Server.Endpoints;
using Landbridge.Server.Mcp;
using Landbridge.Server.Services;
using Landbridge.ServiceDefaults;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore;
using Npgsql;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Validation.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

var rawConnectionString = builder.Configuration.GetConnectionString("landbridge")
    ?? builder.Configuration.GetConnectionString("postgres")
    ?? builder.Configuration["Landbridge:ConnectionString"]
    ?? builder.Configuration["DATABASE_URL"]
    ?? "Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres;Database=landbridge";
var connectionString = PostgresConnectionString.Normalize(rawConnectionString);

builder.Services.AddDbContextFactory<LandbridgeDbContext>(opts =>
    opts.UseNpgsql(connectionString)
        .UseSnakeCaseNamingConvention()
        .UseOpenIddict());
builder.Services.AddScoped(sp =>
    sp.GetRequiredService<IDbContextFactory<LandbridgeDbContext>>().CreateDbContext());

var electricUrl = builder.Configuration["Electric:Url"]
    ?? builder.Configuration["services:electric:http:0"];
if (!string.IsNullOrWhiteSpace(electricUrl))
{
    builder.Services.AddElectricSql(opts =>
    {
        opts.BaseUri = new Uri(electricUrl);
        opts.Secret = builder.Configuration["Electric:Secret"];
    });
}

var dpBuilder = builder.Services.AddDataProtection()
    .SetApplicationName("Landbridge.Server");
if (builder.Configuration["Landbridge:DataProtectionKeysDir"] is { Length: > 0 } serverKeysDir)
{
    dpBuilder.PersistKeysToFileSystem(EnsurePrivateDirectory(serverKeysDir));
}

builder.Services.AddAntiforgery(opts =>
{
    opts.Cookie.Name = "landbridge_oauth_csrf";
    opts.Cookie.SameSite = SameSiteMode.Strict;
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddRazorComponents();
builder.Services.AddHttpClient("ClassifierWebhook");
builder.Services.AddHttpClient("LoopbackOAuth")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    });

var oauthPermitLimit = builder.Configuration.GetValue("Landbridge:OAuthRateLimitPerMinute", 120);
builder.Services.AddRateLimiter(opts =>
{
    opts.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    opts.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
    {
        var isPublicAuthEndpoint =
            http.Request.Path.StartsWithSegments("/oauth", StringComparison.OrdinalIgnoreCase) ||
            http.Request.Path.StartsWithSegments("/mcp/connect", StringComparison.OrdinalIgnoreCase);

        if (!isPublicAuthEndpoint)
        {
            return RateLimitPartition.GetNoLimiter("non_oauth");
        }

        var partitionKey = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = oauthPermitLimit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        });
    });
});

builder.Services.AddSingleton<CredentialService>();
builder.Services.AddScoped<OnboardingService>();
builder.Services.AddHostedService<OpenIddictPruningService>();
builder.Services.AddSingleton<RunnerBusService>();
builder.Services.AddSingleton<IRemoteAcpDispatcher, RemoteAcpDispatcher>();
builder.Services.AddSingleton<SessionOrchestratorService>();
builder.Services.AddSingleton<TelemetrySpanIngestor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TelemetrySpanIngestor>());

builder.Services.AddOpenIddict()
    .AddCore(opts =>
    {
        opts.UseEntityFrameworkCore()
            .UseDbContext<LandbridgeDbContext>();
    })
    .AddServer(opts =>
    {
        if (builder.Configuration["Landbridge:PublicServerUrl"] is { Length: > 0 } configuredPublicUrl &&
            Uri.TryCreate(configuredPublicUrl.TrimEnd('/'), UriKind.Absolute, out var configuredIssuer))
        {
            opts.SetIssuer(configuredIssuer);
        }

        opts.SetConfigurationEndpointUris(
                ".well-known/oauth-authorization-server",
                ".well-known/openid-configuration")
            .SetAuthorizationEndpointUris("oauth/authorize")
            .SetDeviceAuthorizationEndpointUris("oauth/device")
            .SetEndUserVerificationEndpointUris("oauth/verify")
            .SetTokenEndpointUris("oauth/token");

        opts.AllowAuthorizationCodeFlow()
            .RequireProofKeyForCodeExchange()
            .AllowDeviceAuthorizationFlow();

        opts.AcceptAnonymousClients();
        opts.RegisterScopes("lead", "runner");

        opts.SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(5))
            .SetDeviceCodeLifetime(TimeSpan.FromMinutes(15))
            .SetUserCodeLifetime(TimeSpan.FromMinutes(15))
            .SetAccessTokenLifetime(TimeSpan.FromDays(90));

        opts.UseReferenceAccessTokens();
        if (builder.Configuration["Landbridge:DataProtectionKeysDir"] is { Length: > 0 } oidcKeysDir)
        {
            EnsurePrivateDirectory(oidcKeysDir);
            opts.AddEncryptionCertificate(LoadOrCreateCertificate(Path.Combine(oidcKeysDir, "openiddict-encryption.pfx"), "CN=Landbridge OpenIddict Encryption", X509KeyUsageFlags.KeyEncipherment))
                .AddSigningCertificate(LoadOrCreateCertificate(Path.Combine(oidcKeysDir, "openiddict-signing.pfx"), "CN=Landbridge OpenIddict Signing", X509KeyUsageFlags.DigitalSignature));
        }
        else
        {
            opts.AddEphemeralEncryptionKey()
                .AddEphemeralSigningKey();
        }

        opts.UseAspNetCore()
            .DisableTransportSecurityRequirement()
            .EnableAuthorizationEndpointPassthrough()
            .EnableEndUserVerificationEndpointPassthrough();

        opts.AddEventHandler<OpenIddictServerEvents.ApplyConfigurationResponseContext>(b =>
            b.UseInlineHandler(ctx =>
            {
                var issuer = ctx.Response[OpenIddictConstants.Metadata.Issuer]?.ToString()?.TrimEnd('/');
                if (!string.IsNullOrEmpty(issuer))
                {
                    ctx.Response["registration_endpoint"] = $"{issuer}/oauth/register";
                }

                return default;
            }));

        opts.AddEventHandler<OpenIddictServerEvents.HandleDeviceAuthorizationRequestContext>(b =>
            b.SetOrder(OpenIddictServerHandlers.Device.HandleDeviceAuthorizationRequest.Descriptor.Order - 50)
             .UseInlineHandler(ctx =>
             {
                 var kind = string.Equals(ctx.Request["kind"]?.ToString(), "lead", StringComparison.OrdinalIgnoreCase) ||
                            ctx.Request.HasScope("lead")
                     ? "lead"
                     : "runner";

                 var rawLabel = ctx.Request["label"]?.ToString() ?? ctx.Request.ClientId;
                 var label = OnboardingService.SanitizeDisplayLabel(rawLabel, $"{kind}-client");

                 // OpenIddict requires an unauthenticated ClaimsIdentity without a Subject claim on /oauth/device
                 // (the end-user authenticates later on /oauth/verify).
                 var identity = new ClaimsIdentity();
                 identity.SetClaim("lb_kind", kind);
                 identity.SetClaim("lb_label", label);

                 if (ctx.Request["os"]?.ToString() is { Length: > 0 } os)
                 {
                     identity.SetClaim("lb_os", OnboardingService.SanitizeDisplayLabel(os, ""));
                 }

                 if (ctx.Request["arch"]?.ToString() is { Length: > 0 } arch)
                 {
                     identity.SetClaim("lb_arch", OnboardingService.SanitizeDisplayLabel(arch, ""));
                 }

                 if (ctx.Request["capabilities"]?.ToString() is { Length: > 0 } capsJson)
                 {
                     identity.SetClaim("lb_caps", capsJson);
                 }

                 var principal = new ClaimsPrincipal(identity);
                 principal.SetScopes(kind);
                 ctx.SignIn(principal);
                 return default;
             }));

        // Provision ScopeEntity / RunnerEntity strictly AFTER RedeemTokenEntry succeeds on the Token endpoint.
        opts.AddEventHandler<OpenIddictServerEvents.ProcessSignInContext>(b =>
            b.SetOrder(OpenIddictServerHandlers.RedeemTokenEntry.Descriptor.Order + 50)
             .UseInlineHandler(async ctx =>
             {
                 if (ctx.EndpointType != OpenIddictServerEndpointType.Token || ctx.Principal is null)
                 {
                     return;
                 }

                 var http = ctx.Transaction.GetHttpRequest()?.HttpContext;
                 var sp = http?.RequestServices ?? throw new InvalidOperationException("HttpContext missing.");
                 var dbFactory = sp.GetRequiredService<IDbContextFactory<LandbridgeDbContext>>();
                 var orchestrator = sp.GetRequiredService<SessionOrchestratorService>();

                 var subjectId = await OnboardingService.ProvisionSubjectAsync(
                     dbFactory,
                     ctx.Principal,
                     http.RequestAborted);

                 var kind = ctx.Principal.GetClaim("lb_kind") ?? "lead";
                 var label = OnboardingService.SanitizeDisplayLabel(ctx.Principal.GetClaim("lb_label"), $"{kind}-client", maxLength: 120);
                 var pubServer = orchestrator.GetPublicServerUrl(http);

                 ctx.Principal.SetClaim(OpenIddictConstants.Claims.Subject, subjectId.ToString());
                 ctx.Principal.SetClaim("subject_id", subjectId.ToString());
                 ctx.Principal.SetClaim(OpenIddictConstants.Claims.Role, kind);
                 ctx.Principal.SetClaim(ClaimTypes.Role, kind);
                 ctx.Principal.SetClaim("kind", kind);
                 ctx.Principal.SetClaim(OpenIddictConstants.Claims.Name, label);

                 foreach (var claim in ctx.Principal.Claims)
                 {
                     claim.SetDestinations(OpenIddictConstants.Destinations.AccessToken);
                 }

                 ctx.Transaction.SetProperty("lb_subject_id", subjectId.ToString());
                 ctx.Transaction.SetProperty("lb_server_url", pubServer);
             }));

        opts.AddEventHandler<OpenIddictServerEvents.ApplyTokenResponseContext>(b =>
            b.UseInlineHandler(ctx =>
            {
                if (string.IsNullOrEmpty(ctx.Error))
                {
                    if (ctx.Transaction.GetProperty<string>("lb_subject_id") is { Length: > 0 } sub)
                    {
                        ctx.Response["subject_id"] = sub;
                    }

                    if (ctx.Transaction.GetProperty<string>("lb_server_url") is { Length: > 0 } srv)
                    {
                        ctx.Response["server_url"] = srv;
                    }
                }

                return default;
            }));
    })
    .AddValidation(opts =>
    {
        opts.UseLocalServer();
        opts.UseAspNetCore();
    });

const string SmartBearerScheme = "LandbridgeSmartBearer";
builder.Services.AddAuthentication(opts =>
    {
        opts.DefaultAuthenticateScheme = SmartBearerScheme;
        opts.DefaultChallengeScheme = LandbridgeBearerAuthHandler.SchemeName;
    })
    .AddPolicyScheme(SmartBearerScheme, "Landbridge Smart Bearer", opts =>
    {
        opts.ForwardDefaultSelector = ctx =>
        {
            var auth = ctx.Request.Headers.Authorization.ToString();
            if (auth.StartsWith("Bearer lbr_", StringComparison.OrdinalIgnoreCase))
            {
                return LandbridgeBearerAuthHandler.SchemeName;
            }

            return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme
                : LandbridgeBearerAuthHandler.SchemeName;
        };
    })
    .AddScheme<AuthenticationSchemeOptions, LandbridgeBearerAuthHandler>(
        LandbridgeBearerAuthHandler.SchemeName, _ => { })
    .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, opts =>
    {
        opts.Cookie.Name = "landbridge_server_operator";
        opts.Cookie.SameSite = SameSiteMode.Lax;
        opts.LoginPath = "/oauth/login";
        opts.ExpireTimeSpan = TimeSpan.FromHours(12);
    });

builder.Services.AddAuthorization();

builder.Services.AddSingleton<LeadMcpTools>();
builder.Services.AddSingleton<WorkerMcpTools>();
builder.Services.AddSingleton<BootstrapMcpTools>();

builder.Services.AddMcpServer()
    .WithHttpTransport(opts =>
    {
        opts.SessionMode = HttpServerSessionMode.StatefulForInitializeClients;
        opts.ConfigureSessionOptions = (http, options, _) =>
        {
            if (http.Request.Path.StartsWithSegments("/mcp/worker"))
            {
                options.ToolCollection = McpToolsets.Build(http.RequestServices.GetRequiredService<WorkerMcpTools>());
            }
            else if (http.Request.Path.StartsWithSegments("/mcp/connect"))
            {
                options.ToolCollection = McpToolsets.Build(http.RequestServices.GetRequiredService<BootstrapMcpTools>());
            }
            else
            {
                options.ToolCollection = McpToolsets.Build(http.RequestServices.GetRequiredService<LeadMcpTools>());
            }

            return Task.CompletedTask;
        };
    });

var app = builder.Build();

if (app.Configuration.GetValue("Landbridge:InitializeSchemaOnStartup", true))
{
    await using var scope = app.Services.CreateAsyncScope();
    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<LandbridgeDbContext>>();
    await using var db = await dbFactory.CreateDbContextAsync();
    await LandbridgeDbContext.InitializeSchemaAsync(db);
    await OnboardingService.EnsureBuiltInApplicationsAsync(app.Services);

    if (app.Configuration["Landbridge:ClassifierWebhookUrl"] is { Length: > 0 } defaultWebhookUrl &&
        !string.IsNullOrWhiteSpace(defaultWebhookUrl) &&
        !await db.SystemSettings.AnyAsync(s => s.Key == "classifier_webhook_url"))
    {
        db.SystemSettings.Add(new SystemSettingEntity
        {
            Key = "classifier_webhook_url",
            Value = defaultWebhookUrl.Trim(),
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }
}

app.UseHardenedForwardedHeaders();

// Capability URL support (/mcp/lead/k/<token>) for remote MCP clients that cannot set custom headers or OAuth.
app.Use(async (ctx, next) =>
{
    const string prefix = "/mcp/lead/k/";
    var path = ctx.Request.Path.Value;
    if (path is not null && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
    {
        var remainder = path[prefix.Length..];
        var slashIdx = remainder.IndexOf('/');
        var token = slashIdx >= 0 ? remainder[..slashIdx] : remainder;
        var suffix = slashIdx >= 0 ? remainder[slashIdx..] : "";
        if (!string.IsNullOrEmpty(token))
        {
            ctx.Request.Headers.Authorization = $"Bearer {token}";
            ctx.Request.Path = "/mcp/lead" + suffix;
        }
    }

    await next();
});

app.UseRouting();
app.UseRateLimiter();
app.UseOAuthRequestNormalization();
app.MapDefaultEndpoints();
app.UseAuthentication();
app.UseAuthorization();

app.MapOAuthEndpoints();
app.MapRunnerTransportEndpoints();
app.MapOperatorEndpoints();
app.MapOtlpTraceEndpoints();

app.MapMcp("/mcp/connect");
app.MapMcp("/mcp/lead").RequireAuthorization(p => p.RequireRole("lead"));
app.MapMcp("/mcp/worker").RequireAuthorization(p => p.RequireRole("worker"));

app.Run();

static DirectoryInfo EnsurePrivateDirectory(string path)
{
    var dir = Directory.CreateDirectory(path);
    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    return dir;
}

static X509Certificate2 LoadOrCreateCertificate(string pfxPath, string subjectName, X509KeyUsageFlags usage)
{
    var keyFlags = OperatingSystem.IsLinux()
        ? X509KeyStorageFlags.EphemeralKeySet
        : OperatingSystem.IsMacOS()
            ? X509KeyStorageFlags.Exportable
            : X509KeyStorageFlags.DefaultKeySet;

    if (File.Exists(pfxPath))
    {
        return X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password: null, keyFlags);
    }

    using var rsa = RSA.Create(2048);
    var req = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    req.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
    using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(10));
    var pfxBytes = cert.Export(X509ContentType.Pfx);
    var tmpPath = $"{pfxPath}.{Guid.NewGuid():N}.tmp";
    File.WriteAllBytes(tmpPath, pfxBytes);
    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(tmpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    File.Move(tmpPath, pfxPath, overwrite: true);
    return X509CertificateLoader.LoadPkcs12(pfxBytes, password: null, keyFlags);
}

public static class PostgresConnectionString
{
    public static string Normalize(string raw)
    {
        if (!raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        var uri = new Uri(raw);
        var csb = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
        };

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var colon = uri.UserInfo.IndexOf(':');
            if (colon >= 0)
            {
                csb.Username = Uri.UnescapeDataString(uri.UserInfo[..colon]);
                csb.Password = Uri.UnescapeDataString(uri.UserInfo[(colon + 1)..]);
            }
            else
            {
                csb.Username = Uri.UnescapeDataString(uri.UserInfo);
            }
        }

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var sslValues = query.GetValues("sslmode");
        if (sslValues is { Length: > 0 })
        {
            var sslRaw = sslValues[^1];
            csb.SslMode = sslRaw.Trim().ToLowerInvariant() switch
            {
                "disable" => SslMode.Disable,
                "allow" => SslMode.Allow,
                "prefer" => SslMode.Prefer,
                "require" => SslMode.Require,
                "verify-ca" or "verifyca" => SslMode.VerifyCA,
                "verify-full" or "verifyfull" => SslMode.VerifyFull,
                _ => throw new InvalidOperationException(
                    $"Unsupported PostgreSQL sslmode '{sslRaw}' in DATABASE_URL. Expected disable, allow, prefer, require, verify-ca, or verify-full."),
            };
        }

        return csb.ConnectionString;
    }
}

public sealed class ServerHost;
