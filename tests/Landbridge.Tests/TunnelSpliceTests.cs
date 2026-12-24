using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Landbridge.Contracts;
using Landbridge.Runner.Tunnel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Landbridge.Tests;

/// <summary>The last bytes of a response arrive even when the side that sent them is already gone.</summary>
public sealed class TunnelSpliceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(100)]
    [InlineData(400_000)]
    public async Task Relay_DeliversEverything_ToAConsumerThatReadsLate(int length)
    {
        await using var host = await Host.StartAsync();
        var registry = new RelayPairRegistry();
        var tunnel = Guid.NewGuid();
        host.OnSocket = (role, ws, ct) => registry.AttachAndSpliceAsync(tunnel, role, ws, ct);
        using var producer = await host.ConnectAsync(RelayHeaders.Producer);
        using var consumer = await host.ConnectAsync(RelayHeaders.Consumer);

        var sending = Task.Run(async () =>
        {
            await producer.SendAsync(Payload(length), WebSocketMessageType.Binary, true, CancellationToken.None);
            await producer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "eof", CancellationToken.None);
        });
        await Task.Delay(300);
        var received = await ReadToCloseAsync(consumer);
        await sending.WaitAsync(Patience);
        Assert.Equal(length, received.Length);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(400_000)]
    public async Task Tunnel_DeliversEverything_WhenTheOriginClosesAtOnce(int length)
    {
        await using var host = await Host.StartAsync();
        var received = new TaskCompletionSource<byte[]>();
        host.OnSocket = async (_, ws, _) =>
        {
            try
            {
                await ws.SendAsync("GET"u8.ToArray(), WebSocketMessageType.Binary, true, CancellationToken.None);
                await Task.Delay(300);
                received.SetResult(await ReadToCloseAsync(ws));
            }
            catch (Exception e)
            {
                received.SetException(e);
            }
        };
        using var ws = await host.ConnectAsync(RelayHeaders.Producer);
        var (near, origin) = await TcpPairAsync();
        using (near)
        {
            var splice = TunnelRunnerModule.SpliceWebSocketAndStreamAsync(ws, near.GetStream(), CancellationToken.None);
            using (origin)
            {
                // Closing with an unread request would reset the connection.
                await origin.GetStream().ReadExactlyAsync(new byte[3]);
                await origin.GetStream().WriteAsync(Payload(length));
            }

            Assert.Equal(length, (await received.Task.WaitAsync(Patience)).Length);
            await splice.WaitAsync(Patience);
        }
    }

    [Fact]
    public void AnOriginMayTakeMinutesToAnswer() => Assert.True(TunnelSplice.DefaultLinger >= TimeSpan.FromMinutes(5));

    [Theory]
    [InlineData(0)]
    [InlineData(1_000)]
    public async Task AClientThatHasSentItsRequest_StillGetsTheResponse(int thinkingMs)
    {
        // As `nc` does: it closes its sending side at once and waits for the answer.
        var (client, left) = await TcpPairAsync();
        var (right, origin) = await TcpPairAsync();
        using (client) using (left) using (right) using (origin)
        {
            var splice = TunnelSplice.RunAsync(SpliceEnd.Of(left.GetStream()), SpliceEnd.Of(right.GetStream()), CancellationToken.None);
            var clientStream = client.GetStream();
            var originStream = origin.GetStream();
            await clientStream.WriteAsync("request"u8.ToArray());
            client.Client.Shutdown(SocketShutdown.Send);
            Assert.Equal("request", await ReadAllAsync(originStream));

            await Task.Delay(thinkingMs);
            await originStream.WriteAsync("response"u8.ToArray());
            origin.Client.Shutdown(SocketShutdown.Send);
            Assert.Equal("response", await ReadAllAsync(clientStream));
            await splice.WaitAsync(Patience);
        }

        static async Task<string> ReadAllAsync(Stream from)
        {
            using var reader = new StreamReader(from, Encoding.UTF8, leaveOpen: true);
            return await reader.ReadToEndAsync().WaitAsync(Patience);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASideThatGoesAwayOrStaysSilent_EndsTheSplice(bool reset)
    {
        var (client, left) = await TcpPairAsync();
        var (right, origin) = await TcpPairAsync();
        using (client) using (left) using (right) using (origin)
        {
            var splice = TunnelSplice.RunAsync(
                SpliceEnd.Of(left.GetStream()), SpliceEnd.Of(right.GetStream()), CancellationToken.None,
                TimeSpan.FromMilliseconds(200));
            if (reset)
            {
                client.Client.Close(0);
            }
            else
            {
                origin.Client.Shutdown(SocketShutdown.Send);
            }

            await splice.WaitAsync(Patience);
        }
    }

    [Fact]
    public async Task AnOriginThatResetsAfterItsResponse_DoesntLoseIt()
    {
        await using var host = await Host.StartAsync();
        var received = new TaskCompletionSource<byte[]>();
        var read = new TaskCompletionSource();
        host.OnSocket = async (_, ws, _) =>
        {
            await read.Task;
            try
            {
                received.SetResult(await ReadToCloseAsync(ws));
            }
            catch (Exception e)
            {
                received.SetException(e);
            }
        };
        using var ws = await host.ConnectAsync(RelayHeaders.Producer);
        var splice = TunnelSplice.RunAsync(SpliceEnd.Of(ws), new ResettingEnd(Payload(100)), CancellationToken.None);
        await Task.Delay(300);
        read.SetResult();
        Assert.Equal(100, (await received.Task.WaitAsync(Patience)).Length);
        await splice.WaitAsync(Patience);
    }

    private sealed class ResettingEnd(byte[] response) : SpliceEnd
    {
        private bool _sent;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            if (_sent)
            {
                throw new IOException("reset");
            }

            _sent = true;
            response.CopyTo(buffer);
            return ValueTask.FromResult(response.Length);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct) => throw new IOException("reset");

        public override Task CompleteAsync(CancellationToken ct) => throw new IOException("reset");
    }

    private static byte[] Payload(int length)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, (byte)'x');
        return bytes;
    }

    private static async Task<byte[]> ReadToCloseAsync(WebSocket ws)
    {
        using var all = new MemoryStream();
        using var timeout = new CancellationTokenSource(Patience);
        var buffer = new byte[4096];
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return all.ToArray();
            }

            all.Write(buffer, 0, result.Count);
        }
    }

    private static async Task<(TcpClient Near, TcpClient Far)> TcpPairAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var near = new TcpClient();
        var connecting = near.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        var far = await listener.AcceptTcpClientAsync();
        await connecting;
        return (near, far);
    }

    private sealed class Host(WebApplication app, string url) : IAsyncDisposable
    {
        public Func<string, WebSocket, CancellationToken, Task> OnSocket { get; set; } = (_, _, _) => Task.CompletedTask;

        public static async Task<Host> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.UseWebSockets();
            Host? host = null;
            app.Map("/{role}", async (HttpContext ctx, string role) =>
            {
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                await host!.OnSocket(role, ws, ctx.RequestAborted);
            });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return host = new Host(app, address.Replace("http://", "ws://", StringComparison.Ordinal));
        }

        public async Task<ClientWebSocket> ConnectAsync(string role)
        {
            var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"{url}/{role}"), CancellationToken.None);
            return ws;
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }
}
