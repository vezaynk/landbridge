using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace Landbridge.Contracts;

/// <summary>
/// Copies bytes both ways between two connections. Each direction ends on its own: when one side has sent everything, the
/// other side is told so and can still finish. Cancelling a pending <see cref="WebSocket"/> read instead would reset the
/// connection and lose bytes the peer hasn't read yet, such as the response of a server that closes right after it.
/// </summary>
public static class TunnelSplice
{
    /// <summary>
    /// How long the remaining direction may be silent once the other has sent everything. Long, because a server may take
    /// its time over a request; not endless, because a client that has only finished sending looks the same as one that
    /// has left.
    /// </summary>
    public static readonly TimeSpan DefaultLinger = TimeSpan.FromMinutes(5);

    /// <summary>How long it may be silent once the other's connection was lost: only bytes already under way matter.</summary>
    private static readonly TimeSpan LostLinger = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Completes when both directions have ended, when the remaining one was silent for <paramref name="linger"/>, or when
    /// <paramref name="ct"/> is cancelled. Doesn't throw for a lost connection.
    /// </summary>
    public static async Task RunAsync(SpliceEnd a, SpliceEnd b, CancellationToken ct, TimeSpan? linger = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var wait = linger ?? DefaultLinger;
        var lostWait = wait < LostLinger ? wait : LostLinger;
        var oneEnded = false;
        await Task.WhenAll(PumpAsync(a, b), PumpAsync(b, a));

        async Task PumpAsync(SpliceEnd from, SpliceEnd to)
        {
            var silence = wait;
            try
            {
                var buffer = new byte[32 * 1024];
                int read;
                while ((read = await from.ReadAsync(buffer, stop.Token)) > 0)
                {
                    if (Volatile.Read(ref oneEnded))
                    {
                        stop.CancelAfter(wait);
                    }

                    await to.WriteAsync(buffer.AsMemory(0, read), stop.Token);
                }
            }
            catch (Exception)
            {
                // A lost connection ends this direction only: what the other one still carries may be a whole response.
                silence = lostWait;
            }

            Volatile.Write(ref oneEnded, true);
            stop.CancelAfter(silence);
            try
            {
                await to.CompleteAsync(stop.Token);
            }
            catch (Exception)
            {
                // The peer is gone, so there is nobody to tell.
            }
        }
    }
}

/// <summary>One side of a <see cref="TunnelSplice"/>.</summary>
public abstract class SpliceEnd
{
    /// <summary>Reads some bytes; 0 when the peer has sent everything.</summary>
    public abstract ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);

    /// <summary>Sends bytes to the peer.</summary>
    public abstract ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct);

    /// <summary>Tells the peer that nothing more follows. It can still send.</summary>
    public abstract Task CompleteAsync(CancellationToken ct);

    /// <summary>A WebSocket, carrying the bytes as binary messages.</summary>
    public static SpliceEnd Of(WebSocket socket) => new WebSocketEnd(socket);

    /// <summary>A TCP or TLS stream.</summary>
    public static SpliceEnd Of(Stream stream) => new StreamEnd(stream);

    private sealed class WebSocketEnd(WebSocket socket) : SpliceEnd
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return 0;
                }

                // An empty message isn't the end.
                if (result.Count > 0)
                {
                    return result.Count;
                }
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct) =>
            socket.SendAsync(bytes, WebSocketMessageType.Binary, endOfMessage: true, ct);

        public override Task CompleteAsync(CancellationToken ct) =>
            socket.State is WebSocketState.Open or WebSocketState.CloseReceived
                ? socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "eof", ct)
                : Task.CompletedTask;
    }

    private sealed class StreamEnd(Stream stream) : SpliceEnd
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => stream.ReadAsync(buffer, ct);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            await stream.WriteAsync(bytes, ct);
            await stream.FlushAsync(ct);
        }

        public override Task CompleteAsync(CancellationToken ct)
        {
            switch (stream)
            {
                case SslStream tls:
                    return tls.ShutdownAsync();
                case NetworkStream tcp:
                    tcp.Socket.Shutdown(SocketShutdown.Send);
                    break;
            }

            return Task.CompletedTask;
        }
    }
}
