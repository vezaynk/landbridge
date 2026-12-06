using ElectricSql;
using LiveSet.Sample;
using LiveSet.Sample.Client;
using LiveSet.Sample.Components;
using Microsoft.AspNetCore.Authentication.Cookies;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var electricUrl = new Uri(builder.Configuration["Electric:Url"]
    ?? throw new InvalidOperationException("Electric:Url is not set."));

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddInteractiveWebAssemblyComponents()
    .AddAuthenticationStateSerialization(); // the WebAssembly side receives the principal (Name claim)

// Fake sign-in: a cookie for "alice" or "bob". API and proxy calls get 401/403 instead of a redirect.
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/";
        o.Events.OnRedirectToLogin = ctx => Reject(ctx, StatusCodes.Status401Unauthorized);
        o.Events.OnRedirectToAccessDenied = ctx => Reject(ctx, StatusCodes.Status403Forbidden);
    });
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

// The server is trusted: it talks to Electric directly (Blazor Server circuits and prerendering).
builder.Services.AddElectricSql(o =>
{
    o.BaseUri = electricUrl;
    o.TypeInfoResolver = AppJson.Default;
});
builder.Services.AddHttpClient(Endpoints.ElectricProxyClient, c =>
{
    c.BaseAddress = electricUrl;
    c.Timeout = Timeout.InfiniteTimeSpan; // Electric long polls
});

builder.Services.AddSingleton(NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not set.")));
builder.Services.AddSingleton<TodoStore>();
builder.Services.AddScoped<ITodoApi, ServerTodoApi>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJson.Default));

builder.Services.AddAppTables(); // the same registration as the WebAssembly client

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseWebAssemblyDebugging();
}
else
{
    app.UseExceptionHandler("/", createScopeForErrors: true);
}

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapFakeAccount();
app.MapTodoApi();
app.MapElectricProxy();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddInteractiveWebAssemblyRenderMode()
    .AddAdditionalAssemblies(typeof(LiveSet.Sample.Client._Imports).Assembly);

app.Run();

static Task Reject(Microsoft.AspNetCore.Authentication.RedirectContext<CookieAuthenticationOptions> ctx, int status)
{
    if (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/electric"))
    {
        ctx.Response.StatusCode = status;
    }
    else
    {
        ctx.Response.Redirect(ctx.RedirectUri);
    }

    return Task.CompletedTask;
}
