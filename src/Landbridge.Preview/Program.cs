using Landbridge.Preview;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var serverUrl = builder.Configuration["Landbridge:ServerUrl"]
    ?? builder.Configuration["services:server:http:0"]
    ?? "http://127.0.0.1:5050";

builder.Services.AddHttpClient("PreviewServerClient", c => c.BaseAddress = new Uri(serverUrl));
builder.Services.AddSingleton<PreviewTcpGateway>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PreviewTcpGateway>());

var app = builder.Build();
app.MapDefaultEndpoints();
app.Run();

public sealed class PreviewHost;
