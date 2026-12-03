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
    "forward" => await RunForwardAsync(args[1..], cts.Token),
    _ => UnknownCommand(args[0]),
};

static void PrintHelp()
{
    Console.WriteLine("""
        landbridged — Landbridge v2 modular worker runner & TCP forwarder

        Commands:
          landbridged up [server-url] [--name <label>] [--state-dir <dir>]
              Enroll via OAuth Device Flow (if needed) and start the modular runner daemon.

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
    using var loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
    var runnerLogger = loggerFactory.CreateLogger("Landbridge.Runner");

    Dictionary<string, IReadOnlyList<string>> configuredHarnesses;
    try
    {
        configuredHarnesses = RunnerStateStore.LoadConfiguredHarnesses(stateDir);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Failed to parse {Path.Combine(stateDir, "runner.json")}: {ex.Message}");
        return 2;
    }

    Dictionary<string, IReadOnlyList<string>> ReloadHarnessesSafe()
    {
        try
        {
            var fresh = RunnerStateStore.LoadConfiguredHarnesses(stateDir);
            Volatile.Write(ref configuredHarnesses, fresh);
            return fresh;
        }
        catch (Exception ex)
        {
            runnerLogger.LogWarning(ex, "Failed to reload runner.json; keeping last valid harness configuration");
            return Volatile.Read(ref configuredHarnesses);
        }
    }

    var transport = new CompositeAcpTransport(h => ReloadHarnessesSafe().GetValueOrDefault(h));
    await using var acpModule = new AcpRunnerModule(
        transport,
        () => ReloadHarnessesSafe().Keys,
        loggerFactory.CreateLogger<AcpRunnerModule>());
    await using var tunnelModule = new TunnelRunnerModule(loggerFactory.CreateLogger<TunnelRunnerModule>());
    IRunnerModule[] modules = [acpModule, tunnelModule];

    var stored = RunnerStateStore.TryLoadCredentials(stateDir);
    bool enrolledNow = false;
    if (stored is null)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            Console.Error.WriteLine("First run requires <server-url>: landbridged up http://127.0.0.1:5050");
            return 2;
        }

        var initialLabel = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim();
        var capsDict = modules.ToDictionary(m => m.ModuleName, m => m.GetCapabilities());
        var capsJson = JsonSerializer.SerializeToElement(capsDict, LandbridgeJsonContext.Default.DictionaryStringJsonElement);

        using var enrollHttp = new HttpClient();
        var (runnerId, accessToken, resolvedServerUrl) = await DeviceAuthCli.AuthorizeInteractiveAsync(
            enrollHttp, serverUrl, "runner", initialLabel, capsJson, Console.Out, ct);

        stored = new StoredRunnerCredentials(runnerId, accessToken, resolvedServerUrl);
        RunnerStateStore.SaveCredentials(stateDir, stored);
        enrolledNow = true;
        Console.WriteLine($"Enrolled runner '{initialLabel}' ({runnerId}). Credentials saved to {stateDir}.");
    }

    var activeServerUrl = (serverUrl ?? stored.ServerUrl).TrimEnd('/') + "/";
    using var busHttp = new HttpClient
    {
        BaseAddress = new Uri(activeServerUrl),
        Timeout = Timeout.InfiniteTimeSpan,
    };

    var explicitLabelUpdate = !enrolledNow && !string.IsNullOrWhiteSpace(name) ? name.Trim() : null;
    await using var busClient = new RunnerBusClient(
        busHttp,
        stored.RunnerId,
        stored.AccessToken,
        modules,
        loggerFactory.CreateLogger<RunnerBusClient>(),
        initialLabelOverride: explicitLabelUpdate);

    var serverLabel = await busClient.SyncInitialStateAsync(ct);
    var activeHarnesses = ReloadHarnessesSafe().Keys;
    Console.WriteLine($"landbridged online: id={stored.RunnerId} label={serverLabel ?? "unknown"} server={activeServerUrl} harnesses=[{string.Join(", ", activeHarnesses)}]");
    await busClient.RunAsync(ct, skipInitialSync: true);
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
