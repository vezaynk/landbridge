using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Landbridge.Contracts;

namespace Landbridge.Preview;

public sealed class PreviewTcpGateway : IHostedService, IAsyncDisposable
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<PreviewTcpGateway> _logger;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;
    private X509Certificate2? _certificate;

    public PreviewTcpGateway(IHttpClientFactory httpFactory, IConfiguration config, ILogger<PreviewTcpGateway> logger)
    {
        _httpFactory = httpFactory;
        _config = config;
        _logger = logger;
    }

    public int BoundPort { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var port = _config.GetValue("Preview:ListenPort", 5200);
        var certPem = _config["Preview:CertPemPath"];
        var keyPem = _config["Preview:CertKeyPemPath"];
        if (!string.IsNullOrEmpty(certPem) && !string.IsNullOrEmpty(keyPem) && File.Exists(certPem) && File.Exists(keyPem))
        {
            _certificate = X509Certificate2.CreateFromPemFile(certPem, keyPem);
        }

        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _logger.LogInformation("Landbridge.Preview listening on port {Port} ({Mode})", BoundPort, _certificate is null ? "HTTP" : "HTTPS");

        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _cts.CancelAsync();
        _listener?.Stop();
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop;
            }
            catch
            {
                // Ignore
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptSocketAsync(ct);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleSocketAsync(socket, ct), CancellationToken.None);
        }
    }

    private async Task HandleSocketAsync(Socket socket, CancellationToken ct)
    {
        await using Stream rawNet = new NetworkStream(socket, ownsSocket: true);
        Stream browser = rawNet;

        try
        {
            if (_certificate is not null)
            {
                var ssl = new SslStream(rawNet, leaveInnerStreamOpen: false);
                browser = ssl;
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    ClientCertificateRequired = false,
                    // HTTP/1.1 only so browsers never coalesce two preview subdomains onto one connection.
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                }, ct);
            }

            var (headBytes, host, cookieToken) = await ReadHttpRequestHeadAsync(browser, ct);
            if (headBytes.Length == 0 || string.IsNullOrEmpty(host))
            {
                return;
            }

            var slug = ExtractSlug(host, _config["Preview:Domain"]);
            if (string.IsNullOrEmpty(slug))
            {
                await WriteSimpleHttpResponseAsync(browser, 404, "Preview Not Found", ct);
                return;
            }

            var serverClient = _httpFactory.CreateClient("PreviewServerClient");
            using var connectResp = await serverClient.PostAsJsonAsync(
                "/api/preview/connect",
                new PreviewConnectRequest(slug, cookieToken),
                LandbridgeJsonContext.Default.PreviewConnectRequest,
                ct);

            if (!connectResp.IsSuccessStatusCode)
            {
                await WriteSimpleHttpResponseAsync(browser, 502, "Control Plane Error", ct);
                return;
            }

            var connect = await connectResp.Content.ReadFromJsonAsync(
                LandbridgeJsonContext.Default.PreviewConnectResponse, ct);

            if (connect is null || !connect.Found)
            {
                await WriteSimpleHttpResponseAsync(browser, 404, "Preview Not Found", ct);
                return;
            }

            if (!connect.Authorized || connect.TunnelId is null || string.IsNullOrEmpty(connect.GrantToken) || string.IsNullOrEmpty(connect.RelayWsUrl))
            {
                await WriteSimpleHttpResponseAsync(browser, 401, "Unauthorized Preview", ct);
                return;
            }

            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader(RelayHeaders.TunnelId, connect.TunnelId.Value.ToString());
            ws.Options.SetRequestHeader(RelayHeaders.Grant, connect.GrantToken);
            ws.Options.SetRequestHeader(RelayHeaders.Role, RelayHeaders.Consumer);

            var relayUrl = _config["Landbridge:RelayWsUrl"] ?? connect.RelayWsUrl;
            await ws.ConnectAsync(new Uri(relayUrl), ct);

            // Forward the already-read HTTP request head bytes unchanged, then byte-splice bidirectionally.
            await ws.SendAsync(headBytes, WebSocketMessageType.Binary, endOfMessage: true, ct);
            await SpliceStreamsAsync(browser, ws, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Preview connection closed");
        }
        finally
        {
            if (!ReferenceEquals(browser, rawNet))
            {
                await browser.DisposeAsync();
            }
        }
    }

    private static async Task<(byte[] RawHead, string? Host, string? CookieToken)> ReadHttpRequestHeadAsync(Stream stream, CancellationToken ct)
    {
        var acc = new ArrayBufferWriter<byte>(4096);
        var buf = new byte[2048];
        int headerEnd = -1;

        while (acc.WrittenCount < 64 * 1024)
        {
            int n = await stream.ReadAsync(buf, ct);
            if (n <= 0)
            {
                return ([], null, null);
            }

            acc.Write(buf.AsSpan(0, n));
            headerEnd = IndexOfHeaderEnd(acc.WrittenSpan);
            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd < 0)
        {
            return ([], null, null);
        }

        var headText = Encoding.ASCII.GetString(acc.WrittenSpan[..headerEnd]);
        string? host = null;
        string? cookieToken = null;

        foreach (var line in headText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
            {
                host = line["Host:".Length..].Trim();
                var colon = host.IndexOf(':');
                if (colon >= 0)
                {
                    host = host[..colon];
                }
            }
            else if (line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            {
                var cookies = line["Cookie:".Length..].Split(';');
                foreach (var c in cookies)
                {
                    var kv = c.Trim();
                    if (kv.StartsWith("landbridge_preview=", StringComparison.Ordinal))
                    {
                        cookieToken = kv["landbridge_preview=".Length..];
                    }
                }
            }
        }

        return (acc.WrittenSpan.ToArray(), host, cookieToken);
    }

    private static int IndexOfHeaderEnd(ReadOnlySpan<byte> span) =>
        span.IndexOf("\r\n\r\n"u8);

    private static string? ExtractSlug(string host, string? baseDomain)
    {
        if (!string.IsNullOrWhiteSpace(baseDomain))
        {
            var suffix = "." + baseDomain.TrimStart('.');
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var label = host[..^suffix.Length];
                return !label.Contains('.') && label.Length > 0 ? label.ToLowerInvariant() : null;
            }
        }

        // Local dev convenience: <slug>.localhost
        if (host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            var label = host[..^".localhost".Length];
            return !label.Contains('.') && label.Length > 0 ? label.ToLowerInvariant() : null;
        }

        var dot = host.IndexOf('.');
        return dot > 0 ? host[..dot].ToLowerInvariant() : null;
    }

    private static ValueTask WriteSimpleHttpResponseAsync(Stream stream, int code, string reason, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(reason + "\n");
        var resp = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        return WriteBothAsync(stream, resp, body, ct);

        static async ValueTask WriteBothAsync(Stream s, byte[] h, byte[] b, CancellationToken token)
        {
            await s.WriteAsync(h, token);
            await s.WriteAsync(b, token);
            await s.FlushAsync(token);
        }
    }

    private static async Task SpliceStreamsAsync(Stream browser, WebSocket ws, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;

        var b2w = Task.Run(async () =>
        {
            var buf = new byte[32 * 1024];
            while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                int n = await browser.ReadAsync(buf, token);
                if (n <= 0)
                {
                    break;
                }

                await ws.SendAsync(buf.AsMemory(0, n), WebSocketMessageType.Binary, endOfMessage: true, token);
            }
        }, CancellationToken.None);

        var w2b = Task.Run(async () =>
        {
            var buf = new byte[32 * 1024];
            while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var res = await ws.ReceiveAsync(buf, token);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (res.Count > 0)
                {
                    await browser.WriteAsync(buf.AsMemory(0, res.Count), token);
                    await browser.FlushAsync(token);
                }
            }
        }, CancellationToken.None);

        await Task.WhenAny(b2w, w2b);
        await linked.CancelAsync();
        try
        {
            await Task.WhenAll(b2w, w2b);
        }
        catch
        {
            // Normal close
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        _certificate?.Dispose();
        _cts.Dispose();
    }
}
