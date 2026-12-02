using ElectricSql;
using Landbridge.Server.Auth;
using Landbridge.Server.Data;
using Landbridge.Server.Endpoints;
using Landbridge.Server.Mcp;
using Landbridge.Server.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

var connectionString = builder.Configuration.GetConnectionString("landbridge")
    ?? builder.Configuration.GetConnectionString("postgres")
    ?? builder.Configuration["Landbridge:ConnectionString"]
    ?? "Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres;Database=landbridge";

builder.Services.AddDbContextFactory<LandbridgeDbContext>(opts =>
    opts.UseNpgsql(connectionString).UseSnakeCaseNamingConvention());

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

builder.Services.AddDataProtection();
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient("ClassifierWebhook");

builder.Services.AddSingleton<CredentialService>();
builder.Services.AddSingleton<OnboardingService>();
builder.Services.AddHostedService<OnboardingExpirySweeper>();
builder.Services.AddSingleton<RunnerBusService>();
builder.Services.AddSingleton<IRemoteAcpDispatcher, RemoteAcpDispatcher>();
builder.Services.AddSingleton<SessionOrchestratorService>();
builder.Services.AddSingleton<TelemetrySpanIngestor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TelemetrySpanIngestor>());

builder.Services.AddAuthentication(LandbridgeBearerAuthHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, LandbridgeBearerAuthHandler>(
        LandbridgeBearerAuthHandler.SchemeName, _ => { });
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
}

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

public sealed class ServerHost;
