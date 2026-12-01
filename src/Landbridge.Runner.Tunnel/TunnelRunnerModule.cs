using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Landbridge.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Landbridge.Runner.Tunnel;

public sealed class TunnelRunnerModule(ILogger<TunnelRunnerModule>? logger = null) : IRunnerModule
{
    private readonly ILogger<TunnelRunnerModule> _logger = logger ?? NullLogger<TunnelRunnerModule>.Instance;
    private readonly ConcurrentDictionary<Guid, ActiveTunnel> _tunnels = new();

    public string ModuleName => "tunnel";

    public JsonElement GetCapabilities()
    {
        using var doc = JsonDocument.Parse("""{"tcp_splice":true}""");
        return doc.RootElement.Clone();
    }

    public async Task HandleEnvelopeAsync(RunnerEnvelope envelope, IModuleContext context, CancellationToken ct)
    {
        switch (envelope.Type)
        {
            case "tunnel.open":
                {
                    var open = JsonSerializer.Deserialize(envelope.Payload, LandbridgeJsonContext.Default.TunnelOpenPayload);
                    if (open is not null)
                    {
                        StartTunnel(open, context, envelope.Traceparent);
                    }
                    break;
                }

            case "tunnel.close":
                {
                    var close = JsonSerializer.Deserialize(envelope.Payload, LandbridgeJsonContext.Default.TunnelClosePayload);
                    if (close is not null && _tunnels.TryRemove(close.TunnelId, out var active))
                    {
                        await active.DisposeAsync();
                    }
                    break;
                }
        }
    }

    private void StartTunnel(TunnelOpenPayload open, IModuleContext context, string? traceparent)
    {
        var active = new ActiveTunnel(open, context, traceparent, _logger, id => _tunnels.TryRemove(id, out _));
        if (_tunnels.TryAdd(open.TunnelId, active))
        {
            active.Start();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (id, active) in _tunnels)
        {
            if (_tunnels.TryRemove(id, out _))
            {
                await active.DisposeAsync();
            }
        }
    }

    private sealed class ActiveTunnel(
        TunnelOpenPayload open,
        IModuleContext context,
        string? traceparent,
        ILogger logger,
        Action<Guid> onCompleted) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private Task? _task;

        public void Start() => _task = Task.Run(() => RunAsync(_cts.Token));

        private async Task RunAsync(CancellationToken ct)
        {
            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader(RelayHeaders.TunnelId, open.TunnelId.ToString());
            ws.Options.SetRequestHeader(RelayHeaders.Grant, open.GrantToken);
            ws.Options.SetRequestHeader(RelayHeaders.Role, RelayHeaders.Producer);

            using var tcp = new TcpClient();
            try
            {
                await tcp.ConnectAsync("127.0.0.1", open.TargetPort, ct);
                await ws.ConnectAsync(new Uri(open.RelayUrl), ct);

                await EmitStateAsync("open", null);

                await using var netStream = tcp.GetStream();
                await SpliceWebSocketAndStreamAsync(ws, netStream, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Clean close
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Tunnel {TunnelId} to port {Port} ended with error", open.TunnelId, open.TargetPort);
                await EmitStateAsync("closed", ex.Message);
                return;
            }
            finally
            {
                onCompleted(open.TunnelId);
            }

            await EmitStateAsync("closed", null);
        }

        private ValueTask EmitStateAsync(string status, string? error)
        {
            var ev = new TunnelStateEvent(open.TunnelId, status, error);
            return context.EmitAsync(
                "tunnel.state",
                JsonSerializer.SerializeToElement(ev, LandbridgeJsonContext.Default.TunnelStateEvent),
                traceparent);
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            if (_task is not null)
            {
                try
                {
                    await _task;
                }
                catch
                {
                    // Ignore
                }
            }

            _cts.Dispose();
        }
    }

    public static async Task SpliceWebSocketAndStreamAsync(WebSocket ws, Stream stream, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;

        var toWs = PumpStreamToWsAsync(stream, ws, token);
        var fromWs = PumpWsToStreamAsync(ws, stream, token);

        await Task.WhenAny(toWs, fromWs);
        await linked.CancelAsync();

        if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "eof", closeCts.Token);
            }
            catch
            {
                // Ignore
            }
        }

        try
        {
            await Task.WhenAll(toWs, fromWs);
        }
        catch
        {
            // Normal teardown
        }
    }

    private static async Task PumpStreamToWsAsync(Stream stream, WebSocket ws, CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            int read = await stream.ReadAsync(buf, ct);
            if (read <= 0)
            {
                break;
            }

            await ws.SendAsync(buf.AsMemory(0, read), WebSocketMessageType.Binary, endOfMessage: true, ct);
        }
    }

    private static async Task PumpWsToStreamAsync(WebSocket ws, Stream stream, CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var res = await ws.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            if (res.Count > 0)
            {
                await stream.WriteAsync(buf.AsMemory(0, res.Count), ct);
                await stream.FlushAsync(ct);
            }
        }
    }
}
