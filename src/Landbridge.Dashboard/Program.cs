using System.Security.Claims;
using ElectricSql;
using Landbridge.Contracts;
using Landbridge.Dashboard.Components;
using Landbridge.Dashboard.Components.Pages;
using Landbridge.Dashboard.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

var dpBuilder = builder.Services.AddDataProtection()
    .SetApplicationName("Landbridge.Dashboard");
if (builder.Configuration["Landbridge:DataProtectionKeysDir"] is { Length: > 0 } dashKeysDir)
{
    Directory.CreateDirectory(dashKeysDir);
    dpBuilder.PersistKeysToFileSystem(new DirectoryInfo(dashKeysDir));
}

var trustForwardedHeaders = builder.Configuration.GetValue("Landbridge:TrustForwardedHeaders", false);
if (trustForwardedHeaders)
{
    builder.Services.Configure<ForwardedHeadersOptions>(opts =>
    {
        opts.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        opts.KnownIPNetworks.Clear();
        opts.KnownProxies.Clear();
    });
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

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(opts =>
    {
        opts.Cookie.Name = "landbridge_dashboard";
        opts.LoginPath = "/login";
        opts.ExpireTimeSpan = TimeSpan.FromHours(24);
    });
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

if (trustForwardedHeaders)
{
    app.UseForwardedHeaders();
}

app.MapDefaultEndpoints();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

var requiredPassphrase = app.Configuration["Landbridge:OperatorPassphrase"];
if (!string.IsNullOrEmpty(requiredPassphrase))
{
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

    app.MapGet("/login", (HttpContext ctx) =>
        new RazorComponentResult<OperatorLoginView>(new { ShowError = ctx.Request.Query.ContainsKey("error") }));

    app.MapPost("/login", async (HttpContext ctx) =>
    {
        var form = await ctx.Request.ReadFormAsync();
        var entered = form["passphrase"].ToString();
        if (!string.Equals(entered, requiredPassphrase, StringComparison.Ordinal))
        {
            return Results.Redirect("/login?error=1");
        }

        var claims = new[] { new Claim(ClaimTypes.Name, "operator") };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
        return Results.Redirect("/");
    });
}

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program;
