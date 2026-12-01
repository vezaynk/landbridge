using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Landbridge.Acp;
using Landbridge.Contracts;
using Landbridge.Runner;
using Landbridge.Runner.Tunnel;
using Microsoft.Extensions.Logging;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

ActivitySource.AddActivityListener(new ActivityListener
{
    ShouldListenTo = s => s.Name == "Landbridge.Runner",
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
});

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    PrintHelp();
    return args.Length == 0 ? 1 : 0;
}

return args[0] switch
{
    "up" => await RunUpAsync(args[1..], cts.Token),
    "connect" => await RunConnectAsync(args[1..], cts.Token),
    "forward" => await RunForwardAsync(args[1..], cts.Token),
    _ => UnknownCommand(args[0]),
};

static void PrintHelp()
{
    Console.WriteLine("""
        landbridged — Landbridge v2 modular runner & CLI

        Commands:
          landbridged up [server-url] [--name <label>] [--state-dir <dir>]
              Enroll via Device Auth (if needed) and start the modular runner daemon.

          landbridged connect <server-url> [--name <label>]
              Authorize an isolated Lead scope via Device Auth and print MCP config JSON.

          landbridged forward --relay <ws-url> --tunnel <uuid> --grant <token> [--listen <port>]
              Connect a local TCP port to an open Landbridge tunnel via Relay.
        """);
}

static int UnknownCommand(string cmd)
{
    Console.Error.WriteLine($"Unknown command '{cmd}'. Run 'landbridged --help'.");
    return 2;
}

static async Task<int> RunUpAsync(string[] args, CancellationToken ct)
{
    string? serverUrl = Environment.GetEnvironmentVariable("LANDBRIDGE_SERVER_URL");
    string? name = Environment.GetEnvironmentVariable("LANDBRIDGE_RUNNER_NAME");
    string? stateDirArg = null;

    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--name" when i + 1 < args.Length:
                name = args[++i];
                break;
            case "--state-dir" when i + 1 < args.Length:
                stateDirArg = args[++i];
                break;
            default:
                if (!args[i].StartsWith('-'))
                {
                    serverUrl = args[i];
                }
                break;
        }
    }

    var stateDir = RunnerStateStore.ResolveStateDir(stateDirArg);
    var overrides = RunnerStateStore.TryLoadHarnessOverrides(stateDir);
    var detectedHarnesses = HarnessDetector.DetectInstalled(overrides);

    using var loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
    var transport = new CompositeAcpTransport(h => detectedHarnesses.GetValueOrDefault(h));
    await using var acpModule = new AcpRunnerModule(transport, detectedHarnesses.Keys, loggerFactory.CreateLogger<AcpRunnerModule>());
    await using var tunnelModule = new TunnelRunnerModule(loggerFactory.CreateLogger<TunnelRunnerModule>());
    IRunnerModule[] modules = [acpModule, tunnelModule];

    var stored = RunnerStateStore.TryLoadCredentials(stateDir);
    if (stored is null)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            Console.Error.WriteLine("First run requires <server-url>: landbridged up http://127.0.0.1:5050");
            return 2;
        }

        var label = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name;
        var capsDict = modules.ToDictionary(m => m.ModuleName, m => m.GetCapabilities());
        var capsJson = JsonSerializer.SerializeToElement(capsDict, LandbridgeJsonContext.Default.DictionaryStringJsonElement);

        using var enrollHttp = new HttpClient();
        var (runnerId, accessToken, resolvedServerUrl) = await DeviceAuthCli.AuthorizeInteractiveAsync(
            enrollHttp, serverUrl, "runner", label, capsJson, Console.Out, ct);

        stored = new StoredRunnerCredentials(runnerId, accessToken, resolvedServerUrl, label);
        RunnerStateStore.SaveCredentials(stateDir, stored);
        Console.WriteLine($"Enrolled runner '{label}' ({runnerId}). Credentials saved to {stateDir}.");
    }

    var activeServerUrl = (serverUrl ?? stored.ServerUrl).TrimEnd('/') + "/";
    using var busHttp = new HttpClient
    {
        BaseAddress = new Uri(activeServerUrl),
        Timeout = Timeout.InfiniteTimeSpan,
    };

    await using var busClient = new RunnerBusClient(
        busHttp,
        stored.RunnerId,
        stored.AccessToken,
        modules,
        loggerFactory.CreateLogger<RunnerBusClient>());

    Console.WriteLine($"landbridged online: id={stored.RunnerId} server={activeServerUrl} harnesses=[{string.Join(", ", detectedHarnesses.Keys)}]");
    await busClient.RunAsync(ct);
    return 0;
}

static async Task<int> RunConnectAsync(string[] args, CancellationToken ct)
{
    string? serverUrl = null;
    string? name = null;

    for (int i = 0; i < args.Length; i++)
    {
        if (args[i] == "--name" && i + 1 < args.Length)
        {
            name = args[++i];
        }
        else if (!args[i].StartsWith('-'))
        {
            serverUrl = args[i];
        }
    }

    if (string.IsNullOrWhiteSpace(serverUrl))
    {
        Console.Error.WriteLine("Usage: landbridged connect <server-url> [--name <scope-label>]");
        return 2;
    }

    var label = string.IsNullOrWhiteSpace(name) ? $"{Environment.UserName}@{Environment.MachineName}" : name;
    using var http = new HttpClient();
    var (scopeId, token, resolvedUrl) = await DeviceAuthCli.AuthorizeInteractiveAsync(
        http, serverUrl, "lead", label, capabilities: null, Console.Error, ct);

    var mcpUrl = $"{resolvedUrl.TrimEnd('/')}/mcp/lead";
    Console.Error.WriteLine($"\nApproved Lead scope {scopeId}. Add this MCP server configuration:");
    Console.WriteLine($$$"""
        {
          "mcpServers": {
            "landbridge": {
              "type": "http",
              "url": "{{{mcpUrl}}}",
              "headers": {
                "Authorization": "Bearer {{{token}}}"
              }
            }
          }
        }
        """);
    return 0;
}

static async Task<int> RunForwardAsync(string[] args, CancellationToken ct)
{
    string? relayUrl = null;
    Guid tunnelId = Guid.Empty;
    string? grant = null;
    int listenPort = 0;

    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--relay" when i + 1 < args.Length:
                relayUrl = args[++i];
                break;
            case "--tunnel" when i + 1 < args.Length && Guid.TryParse(args[++i], out var tid):
                tunnelId = tid;
                break;
            case "--grant" when i + 1 < args.Length:
                grant = args[++i];
                break;
            case "--listen" when i + 1 < args.Length && int.TryParse(args[++i], out var lp):
                listenPort = lp;
                break;
        }
    }

    if (string.IsNullOrWhiteSpace(relayUrl) || tunnelId == Guid.Empty || string.IsNullOrWhiteSpace(grant))
    {
        Console.Error.WriteLine("Usage: landbridged forward --relay <ws-url> --tunnel <uuid> --grant <token> [--listen <port>]");
        return 2;
    }

    using var listener = new TcpListener(IPAddress.Loopback, listenPort);
    listener.Start();
    var bound = ((IPEndPoint)listener.LocalEndpoint).Port;
    Console.WriteLine($"Forwarding 127.0.0.1:{bound} -> tunnel {tunnelId}");

    using var tcpClient = await listener.AcceptTcpClientAsync(ct);
    using var ws = new ClientWebSocket();
    ws.Options.SetRequestHeader(RelayHeaders.TunnelId, tunnelId.ToString());
    ws.Options.SetRequestHeader(RelayHeaders.Grant, grant);
    ws.Options.SetRequestHeader(RelayHeaders.Role, RelayHeaders.Consumer);

    await ws.ConnectAsync(new Uri(relayUrl), ct);
    await using var netStream = tcpClient.GetStream();
    await TunnelRunnerModule.SpliceWebSocketAndStreamAsync(ws, netStream, ct);
    return 0;
}
