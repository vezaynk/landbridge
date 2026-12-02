using System.Security.Claims;
using ElectricSql;
using Landbridge.Contracts;
using Landbridge.Dashboard.Components;
using Landbridge.Dashboard.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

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

    app.MapGet("/login", () => Results.Content("""
        <!DOCTYPE html>
        <html><head><meta charset="utf-8"><title>Landbridge Login</title><link rel="stylesheet" href="/app.css"></head>
        <body style="display:flex;align-items:center;justify-content:center;min-height:100vh;">
          <form method="post" action="/login" class="card" style="width:340px;">
            <h3>Operator Passphrase</h3>
            <input type="password" name="passphrase" autofocus required style="margin-bottom:0.75rem;" />
            <button type="submit" class="primary" style="width:100%;">Sign In</button>
          </form>
        </body></html>
        """, "text/html"));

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
