using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text;

namespace Landbridge.Acp;

public interface IAcpSessionStream : IAsyncDisposable
{
    Stream Incoming { get; }
    Stream Outgoing { get; }
}

public interface IAcpTransport
{
    Task<IAcpSessionStream> ConnectAsync(AcpTransportTarget target, CancellationToken ct);
}

public sealed record AcpTransportTarget(
    string Harness,
    string Cwd,
    string? WebSocketUrl = null,
    string? AuthHeader = null,
    AcpHarnessProfile? Profile = null,
    AcpSpawnContext? SpawnContext = null);

public sealed class CompositeAcpTransport : IAcpTransport
{
    private readonly IReadOnlyDictionary<string, AcpHarnessProfile> _profiles;
    private readonly Func<string, string?>? _getHostEnv;

    public CompositeAcpTransport(
        IReadOnlyDictionary<string, AcpHarnessProfile> profiles,
        Func<string, string?>? getHostEnv = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        _profiles = profiles;
        _getHostEnv = getHostEnv;
    }

    public async Task<IAcpSessionStream> ConnectAsync(AcpTransportTarget target, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(target.WebSocketUrl))
        {
            return await WebSocketAcpSessionStream.ConnectAsync(target.WebSocketUrl, target.AuthHeader, ct);
        }

        if (target.Harness.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
            target.Harness.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            return await WebSocketAcpSessionStream.ConnectAsync(target.Harness, target.AuthHeader, ct);
        }

        var profile = target.Profile ?? _profiles.GetValueOrDefault(target.Harness);
        var argv = profile?.Command
            ?? throw new InvalidOperationException($"No ACP command configured in runner.json for harness '{target.Harness}'.");
        return StdioAcpSessionStream.Start(
            argv,
            target.Cwd,
            profile,
            target.SpawnContext,
            _getHostEnv);
    }
}

public sealed class StdioAcpSessionStream : IAcpSessionStream
{
    private readonly Process _process;

    private StdioAcpSessionStream(Process process)
    {
        _process = process;
        Incoming = process.StandardOutput.BaseStream;
        Outgoing = process.StandardInput.BaseStream;
    }

    public Stream Incoming { get; }
    public Stream Outgoing { get; }

    public static StdioAcpSessionStream Start(
        IReadOnlyList<string> argv,
        string cwd,
        AcpHarnessProfile? profile = null,
        AcpSpawnContext? spawnContext = null,
        Func<string, string?>? getHostEnv = null)
    {
        if (argv.Count == 0)
        {
            throw new ArgumentException("ACP command argv cannot be empty.", nameof(argv));
        }

        var workDir = AcpSpawnEnvironment.ResolveWorkDir(
            cwd,
            spawnContext?.SessionId ?? Guid.Empty,
            profile?.ScratchRoot,
            getHostEnv);

        var resolvedArgv = new string[argv.Count];
        for (int i = 0; i < argv.Count; i++)
        {
            resolvedArgv[i] = AcpSpawnEnvironment.ExpandHostEnvTokens(argv[i], getHostEnv);
        }

        var psi = new ProcessStartInfo(resolvedArgv[0])
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        AcpSpawnEnvironment.ApplyToProcessStartInfo(psi, profile, spawnContext, getHostEnv);

        psi.Environment.TryGetValue("PATH", out var effectivePath);
        IReadOnlyList<string> launchArgv = AcpSpawnEnvironment.TryNormalizeLaunchableArgv(
            resolvedArgv,
            out var normalizedLaunchArgv,
            effectivePath)
            ? normalizedLaunchArgv
            : resolvedArgv;

        psi.FileName = launchArgv[0];
        for (int i = 1; i < launchArgv.Count; i++)
        {
            psi.ArgumentList.Add(launchArgv[i]);
        }

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to spawn ACP process '{psi.FileName}'.");

        // Drain stderr quietly so pipe buffer never blocks child process.
        _ = Task.Run(async () =>
        {
            try
            {
                char[] buf = new char[1024];
                while (await proc.StandardError.ReadAsync(buf, 0, buf.Length) > 0)
                {
                }
            }
            catch
            {
                // Process exited
            }
        });

        return new StdioAcpSessionStream(proc);
    }

    public async ValueTask DisposeAsync()
    {
        // ACP stdio dead-man switch: closing stdin signals clean shutdown.
        try
        {
            Outgoing.Close();
        }
        catch
        {
            // Ignore
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _process.WaitForExitAsync(cts.Token);
        }
        catch
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore
            }
        }
        finally
        {
            _process.Dispose();
        }
    }
}

public sealed class WebSocketAcpSessionStream : IAcpSessionStream
{
    private readonly ClientWebSocket _ws;
    private readonly Pipe _inboundPipe = new();
    private readonly Pipe _outboundPipe = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pumpTask;

    private WebSocketAcpSessionStream(ClientWebSocket ws)
    {
        _ws = ws;
        Incoming = _inboundPipe.Reader.AsStream();
        Outgoing = _outboundPipe.Writer.AsStream();
        _pumpTask = RunPumpsAsync(_cts.Token);
    }

    public Stream Incoming { get; }
    public Stream Outgoing { get; }

    public static async Task<WebSocketAcpSessionStream> ConnectAsync(string wsUrl, string? authHeader, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        if (!string.IsNullOrWhiteSpace(authHeader))
        {
            ws.Options.SetRequestHeader("Authorization", authHeader);
        }

        await ws.ConnectAsync(new Uri(wsUrl), ct);
        return new WebSocketAcpSessionStream(ws);
    }

    private async Task RunPumpsAsync(CancellationToken ct)
    {
        var readWs = PumpWebSocketToPipeAsync(ct);
        var writeWs = PumpPipeToWebSocketAsync(ct);
        await Task.WhenAny(readWs, writeWs);
        await _cts.CancelAsync();
        try
        {
            await Task.WhenAll(readWs, writeWs);
        }
        catch
        {
            // Normal teardown
        }
    }

    private async Task PumpWebSocketToPipeAsync(CancellationToken ct)
    {
        var scratch = new byte[16 * 1024];
        var frameBuf = new ArrayBufferWriter<byte>(16 * 1024);
        var nl = "\n"u8.ToArray();

        try
        {
            while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                frameBuf.Clear();
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(scratch, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        frameBuf.Write(scratch.AsSpan(0, result.Count));
                    }
                } while (!result.EndOfMessage);

                if (frameBuf.WrittenCount > 0)
                {
                    await _inboundPipe.Writer.WriteAsync(frameBuf.WrittenMemory, ct);
                    if (frameBuf.WrittenSpan[^1] != (byte)'\n')
                    {
                        await _inboundPipe.Writer.WriteAsync(nl, ct);
                    }

                    await _inboundPipe.Writer.FlushAsync(ct);
                }
            }
        }
        catch
        {
            // Socket closed
        }
        finally
        {
            await _inboundPipe.Writer.CompleteAsync();
        }
    }

    private async Task PumpPipeToWebSocketAsync(CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(_outboundPipe.Reader.AsStream(), Encoding.UTF8, leaveOpen: true);
            while (!ct.IsCancellationRequested && await reader.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line) || _ws.State != WebSocketState.Open)
                {
                    continue;
                }

                var bytes = Encoding.UTF8.GetBytes(line);
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
        }
        catch
        {
            // Pipe/socket closed
        }
        finally
        {
            await _outboundPipe.Reader.CompleteAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try
        {
            await _outboundPipe.Writer.CompleteAsync();
        }
        catch
        {
            // Ignore
        }

        if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "session closed", closeCts.Token);
            }
            catch
            {
                // Ignore
            }
        }

        try
        {
            await _pumpTask;
        }
        catch
        {
            // Ignore
        }

        _ws.Dispose();
        _cts.Dispose();
    }
}
