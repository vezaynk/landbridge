using ElectricSql;
using LiveSet.ElectricSql;
using LiveSet.Sample.Client;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
var origin = new Uri(builder.HostEnvironment.BaseAddress);

// The principal comes from the server's auth state serialization (AddAuthenticationStateSerialization).
builder.Services.AddAuthorizationCore();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthenticationStateDeserialization();

// The browser never talks to Electric: shapes go through the server's authorizing proxy.
builder.Services.AddElectricSql(o =>
{
    o.BaseUri = origin;
    o.ShapePath = "electric/v1/shape";
    o.TypeInfoResolver = AppJson.Default;
});
builder.Services.AddElectricBrowserVisibility();

builder.Services.AddScoped(_ => new HttpClient { BaseAddress = origin });
builder.Services.AddScoped<ITodoApi, HttpTodoApi>();
builder.Services.AddAppTables();

await builder.Build().RunAsync();
