using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using ElectricSql;
using Landbridge.Contracts;
using Landbridge.Dashboard.Components;
using Landbridge.Dashboard.Components.Pages;
using Landbridge.Dashboard.Services;
using Landbridge.ServiceDefaults;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

var dpBuilder = builder.Services.AddDataProtection()
    .SetApplicationName("Landbridge.Dashboard");
if (builder.Configuration["Landbridge:DataProtectionKeysDir"] is { Length: > 0 } dashKeysDir)
{
    var dir = Directory.CreateDirectory(dashKeysDir);
    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    dpBuilder.PersistKeysToFileSystem(dir);
}

var electricUrl = builder.Configuration["Electric:Url"]
    ?? builder.Configuration["services:electric:http:0"]
    ?? throw new InvalidOperationException(
        "The Electric URL is not configured. Set Electric:Url, or run the dashboard through the Aspire AppHost.");

builder.Services.AddElectricSql(opts =>
{
    opts.BaseUri = new Uri(electricUrl);
    opts.Secret = builder.Configuration["Electric:Secret"];
    opts.TypeInfoResolver = LandbridgeJsonContext.Default;
});

var serverUrl = builder.Configuration["Landbridge:ServerUrl"]
    ?? builder.Configuration["services:server:http:0"]
    ?? "http://127.0.0.1:5050";

builder.Services.AddHttpClient<ServerApiClient>(client =>
{
    client.BaseAddress = new Uri(serverUrl);
});

builder.Services.AddSingleton<DashboardReactiveQueries>();

var loginPermitLimit = builder.Configuration.GetValue("Landbridge:LoginRateLimitPerMinute", 20);
builder.Services.AddRateLimiter(opts =>
{
    opts.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    opts.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
    {
        if (!http.Request.Path.StartsWithSegments("/login", StringComparison.OrdinalIgnoreCase) ||
            !HttpMethods.IsPost(http.Request.Method))
        {
            return RateLimitPartition.GetNoLimiter("non_login");
        }

        var ip = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = loginPermitLimit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        });
    });
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(opts =>
    {
        opts.Cookie.Name = "landbridge_dashboard";
        opts.Cookie.SameSite = SameSiteMode.Lax;
        opts.LoginPath = "/login";
        opts.ExpireTimeSpan = TimeSpan.FromHours(24);
    });
builder.Services.AddAuthorization();
builder.Services.AddAntiforgery(opts =>
{
    opts.Cookie.Name = "landbridge_dashboard_csrf";
    opts.Cookie.SameSite = SameSiteMode.Strict;
});
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var configuredPassphrase = builder.Configuration["Landbridge:OperatorPassphrase"];
var configuredApiKey = builder.Configuration["Landbridge:OperatorApiKey"];
var effectiveOperatorSecret = !string.IsNullOrEmpty(configuredPassphrase)
    ? configuredPassphrase
    : !builder.Environment.IsDevelopment()
        ? configuredApiKey
        : null;

if (!builder.Environment.IsDevelopment() && string.IsNullOrEmpty(effectiveOperatorSecret))
{
    throw new InvalidOperationException(
        "Landbridge.Dashboard requires Landbridge:OperatorPassphrase or Landbridge:OperatorApiKey when running outside Development.");
}

var app = builder.Build();

app.UseHardenedForwardedHeaders();

app.MapDefaultEndpoints();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

if (!string.IsNullOrEmpty(effectiveOperatorSecret))
{
    var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(effectiveOperatorSecret));

    app.Use(async (ctx, next) =>
    {
        var path = ctx.Request.Path.Value ?? "";
        if (path.StartsWith("/login", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/alive", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/_framework", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/app.css", StringComparison.OrdinalIgnoreCase) ||
            ctx.User.Identity?.IsAuthenticated == true)
        {
            await next();
            return;
        }

        ctx.Response.Redirect("/login");
    });

    app.MapGet("/login", (HttpContext ctx, IAntiforgery antiforgery) =>
    {
        var tokens = antiforgery.GetAndStoreTokens(ctx);
        return new RazorComponentResult<OperatorLoginView>(new
        {
            ShowError = ctx.Request.Query.ContainsKey("error"),
            AntiforgeryFieldName = tokens.FormFieldName,
            AntiforgeryRequestToken = tokens.RequestToken,
        });
    });

    app.MapPost("/login", async (HttpContext ctx, IAntiforgery antiforgery) =>
    {
        try
        {
            await antiforgery.ValidateRequestAsync(ctx);
        }
        catch (AntiforgeryValidationException)
        {
            return Results.Redirect("/login?error=1");
        }

        var form = await ctx.Request.ReadFormAsync();
        var entered = form["passphrase"].ToString();
        var enteredHash = SHA256.HashData(Encoding.UTF8.GetBytes(entered));
        if (!CryptographicOperations.FixedTimeEquals(enteredHash, expectedHash))
        {
            return Results.Redirect("/login?error=1");
        }

        var claims = new[] { new Claim(ClaimTypes.Name, "operator") };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
        return Results.Redirect("/");
    }).DisableAntiforgery();
}

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program;
public sealed class DashboardHost;
