using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Net.WebSockets;
using Landbridge.Contracts;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var serverUrl = builder.Configuration["Landbridge:ServerUrl"]
    ?? builder.Configuration["services:server:http:0"]
    ?? "http://127.0.0.1:5050";

builder.Services.AddHttpClient("RelayValidator", c => c.BaseAddress = new Uri(serverUrl));
builder.Services.AddSingleton<RelayPairRegistry>();

var app = builder.Build();
app.MapDefaultEndpoints();
app.UseWebSockets();

app.Map("/tunnel", async (
    HttpContext ctx,
    IHttpClientFactory httpFactory,
    RelayPairRegistry registry) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    if (!Guid.TryParse(ctx.Request.Headers[RelayHeaders.TunnelId], out var tunnelId))
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var grant = ctx.Request.Headers[RelayHeaders.Grant].ToString();
    var role = ctx.Request.Headers[RelayHeaders.Role].ToString();
    if (string.IsNullOrEmpty(grant) || (role != RelayHeaders.Producer && role != RelayHeaders.Consumer))
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    // Fail-closed grant validation against Landbridge.Server
    var validator = httpFactory.CreateClient("RelayValidator");
    using var validateResp = await validator.PostAsJsonAsync(
        "/api/relay/validate",
        new RelayValidateRequest(tunnelId, grant),
        LandbridgeJsonContext.Default.RelayValidateRequest,
        ctx.RequestAborted);
    if (!validateResp.IsSuccessStatusCode)
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    var verdict = await validateResp.Content.ReadFromJsonAsync(
        LandbridgeJsonContext.Default.RelayValidateResponse, ctx.RequestAborted);
    if (verdict?.Valid != true)
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await registry.AttachAndSpliceAsync(tunnelId, role, ws, ctx.RequestAborted);
});

app.Run();

public sealed class RelayPairRegistry
{
    private readonly ConcurrentDictionary<Guid, Slot> _slots = new();

    public async Task AttachAndSpliceAsync(Guid tunnelId, string role, WebSocket ws, CancellationToken ct)
    {
        var slot = _slots.GetOrAdd(tunnelId, _ => new Slot());

        if (role == RelayHeaders.Producer)
        {
            slot.Producer = ws;
            slot.ProducerReady.TrySetResult(ws);
            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(TimeSpan.FromSeconds(15));
                await slot.SpliceDone.Task.WaitAsync(ct);
            }
            finally
            {
                _slots.TryRemove(tunnelId, out _);
            }
        }
        else
        {
            try
            {
                using var pairCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pairCts.CancelAfter(TimeSpan.FromSeconds(15));
                var producer = await slot.ProducerReady.Task.WaitAsync(pairCts.Token);

                using var spliceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var p2c = PumpWebSocketsAsync(producer, ws, spliceCts.Token);
                var c2p = PumpWebSocketsAsync(ws, producer, spliceCts.Token);

                await Task.WhenAny(p2c, c2p);
                await spliceCts.CancelAsync();
                try
                {
                    await Task.WhenAll(p2c, c2p);
                }
                catch
                {
                    // Normal close
                }
            }
            finally
            {
                slot.SpliceDone.TrySetResult();
                _slots.TryRemove(tunnelId, out _);
            }
        }
    }

    private static async Task PumpWebSocketsAsync(WebSocket source, WebSocket dest, CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        while (!ct.IsCancellationRequested && source.State == WebSocketState.Open && dest.State == WebSocketState.Open)
        {
            var res = await source.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close)
            {
                if (dest.State == WebSocketState.Open)
                {
                    await dest.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "peer closed", CancellationToken.None);
                }
                break;
            }

            await dest.SendAsync(buf.AsMemory(0, res.Count), res.MessageType, res.EndOfMessage, ct);
        }
    }

    private sealed class Slot
    {
        public WebSocket? Producer { get; set; }
        public TaskCompletionSource<WebSocket> ProducerReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SpliceDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public sealed class RelayHost;
