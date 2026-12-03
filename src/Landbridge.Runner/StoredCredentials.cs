using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Landbridge.Contracts;

namespace Landbridge.Runner;

public sealed record StoredRunnerCredentials(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("server_url")] string ServerUrl);

public sealed record RunnerUpOptions(
    string? ServerUrl,
    string? ExplicitNameArg,
    string? EnvNameDefault,
    string? StateDirArg)
{
    public string ResolveEnrollmentLabel(string fallbackMachineName)
    {
        if (!string.IsNullOrWhiteSpace(ExplicitNameArg))
        {
            return ExplicitNameArg.Trim();
        }

        if (!string.IsNullOrWhiteSpace(EnvNameDefault))
        {
            return EnvNameDefault.Trim();
        }

        return fallbackMachineName;
    }

    public string? ResolvePostEnrollmentLabelOverride() =>
        string.IsNullOrWhiteSpace(ExplicitNameArg) ? null : ExplicitNameArg.Trim();
}

public sealed record RunnerLocalConfig(
    [property: JsonPropertyName("harnesses")] Dictionary<string, List<string>>? Harnesses = null);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(StoredRunnerCredentials))]
[JsonSerializable(typeof(RunnerLocalConfig))]
internal partial class RunnerLocalJsonContext : JsonSerializerContext;

public sealed class RunnerHarnessReloader
{
    private readonly string _stateDir;
    private readonly Action<string>? _onWarning;
    private readonly string? _pathEnvOverride;
    private Dictionary<string, IReadOnlyList<string>> _current;
    private string _lastWarningSignature;

    private RunnerHarnessReloader(
        string stateDir,
        Dictionary<string, IReadOnlyList<string>> initial,
        string initialWarningSignature,
        Action<string>? onWarning,
        string? pathEnvOverride)
    {
        _stateDir = stateDir;
        _current = initial;
        _lastWarningSignature = initialWarningSignature;
        _onWarning = onWarning;
        _pathEnvOverride = pathEnvOverride;
    }

    public static RunnerHarnessReloader LoadInitial(
        string stateDir,
        Action<string>? onWarning = null,
        string? pathEnvOverride = null)
    {
        var configPath = Path.Combine(stateDir, "runner.json");
        var collected = new List<string>();
        var initial = RunnerStateStore.LoadConfiguredHarnesses(
            stateDir,
            out bool hasExplicitHarnesses,
            collected.Add,
            pathEnvOverride);

        if (!File.Exists(configPath))
        {
            collected.Add(
                $"No runner.json found at {configPath}; landbridged does not auto-detect PATH, so zero ACP harnesses will be advertised until runner.json is created.");
        }
        else if (!hasExplicitHarnesses)
        {
            collected.Add(
                $"runner.json at {configPath} has no 'harnesses' object; zero ACP harnesses are configured.");
        }
        else if (initial.Count == 0)
        {
            collected.Add(
                $"runner.json at {configPath} declared zero valid ACP harnesses.");
        }

        foreach (var msg in collected)
        {
            onWarning?.Invoke(msg);
        }

        return new RunnerHarnessReloader(
            stateDir,
            initial,
            string.Join("\n", collected),
            onWarning,
            pathEnvOverride);
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Current => Volatile.Read(ref _current);

    public IReadOnlyDictionary<string, IReadOnlyList<string>> ReloadSafe()
    {
        try
        {
            var collected = new List<string>();
            var fresh = RunnerStateStore.LoadConfiguredHarnesses(
                _stateDir,
                out bool hasExplicitHarnesses,
                collected.Add,
                _pathEnvOverride);

            if (!hasExplicitHarnesses)
            {
                var kept = Volatile.Read(ref _current);
                if (kept.Count > 0)
                {
                    collected.Add(
                        "runner.json is missing or omits 'harnesses' during reload; keeping last valid harness configuration.");
                }

                EmitIfChanged(collected);
                return kept;
            }

            var previous = Interlocked.Exchange(ref _current, fresh);
            if (previous.Count > 0 && fresh.Count == 0)
            {
                collected.Add(
                    "runner.json reload resulted in zero valid harnesses; runner now advertises harnesses=[].");
            }

            EmitIfChanged(collected);
            return fresh;
        }
        catch (Exception ex)
        {
            var err = $"Failed to reload runner.json ({ex.Message}); keeping last valid harness configuration.";
            EmitIfChanged([err]);
            return Volatile.Read(ref _current);
        }
    }

    private void EmitIfChanged(List<string> warnings)
    {
        var signature = string.Join("\n", warnings);
        var prev = Interlocked.Exchange(ref _lastWarningSignature, signature);
        if (!string.Equals(prev, signature, StringComparison.Ordinal) && _onWarning is not null)
        {
            foreach (var w in warnings)
            {
                _onWarning(w);
            }
        }
    }
}

public static class RunnerStateStore
{
    public static RunnerUpOptions ParseUpArgs(string[] args, Func<string, string?>? getEnv = null)
    {
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        string? serverUrl = env("LANDBRIDGE_SERVER_URL");
        string? envNameDefault = env("LANDBRIDGE_RUNNER_NAME");
        string? explicitNameArg = null;
        string? stateDirArg = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--name" when i + 1 < args.Length:
                    explicitNameArg = args[++i];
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

        return new RunnerUpOptions(serverUrl, explicitNameArg, envNameDefault, stateDirArg);
    }

    public static string ResolveStateDir(string? explicitDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            return explicitDir;
        }

        var env = Environment.GetEnvironmentVariable("LANDBRIDGE_STATE_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Path.GetTempPath();
        }

        return Path.Combine(home, ".landbridge");
    }

    public static StoredRunnerCredentials? TryLoadCredentials(string stateDir)
    {
        var path = Path.Combine(stateDir, "credentials.json");
        if (!File.Exists(path))
        {
            return null;
        }

        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize(json, RunnerLocalJsonContext.Default.StoredRunnerCredentials);
    }

    public static void SaveCredentials(string stateDir, StoredRunnerCredentials creds)
    {
        Directory.CreateDirectory(stateDir);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(stateDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var path = Path.Combine(stateDir, "credentials.json");
        var json = JsonSerializer.Serialize(creds, RunnerLocalJsonContext.Default.StoredRunnerCredentials);
        File.WriteAllText(path, json);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public static Dictionary<string, IReadOnlyList<string>> LoadConfiguredHarnesses(
        string stateDir,
        Action<string>? onWarning = null,
        string? pathEnvOverride = null) =>
        LoadConfiguredHarnesses(stateDir, out _, onWarning, pathEnvOverride);

    public static Dictionary<string, IReadOnlyList<string>> LoadConfiguredHarnesses(
        string stateDir,
        out bool hasExplicitHarnessesObject,
        Action<string>? onWarning = null,
        string? pathEnvOverride = null)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(stateDir, "runner.json");
        if (!File.Exists(path))
        {
            hasExplicitHarnessesObject = false;
            return result;
        }

        var raw = File.ReadAllText(path);
        var cfg = JsonSerializer.Deserialize(raw, RunnerLocalJsonContext.Default.RunnerLocalConfig)
            ?? throw new JsonException("runner.json root cannot be null.");
        if (cfg.Harnesses is null)
        {
            hasExplicitHarnessesObject = false;
            return result;
        }

        hasExplicitHarnessesObject = true;
        foreach (var (name, argv) in cfg.Harnesses)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                onWarning?.Invoke("Skipping harness entry with blank name in runner.json.");
                continue;
            }

            var trimmedName = name.Trim();
            if (argv is not { Count: > 0 } || string.IsNullOrWhiteSpace(argv[0]))
            {
                onWarning?.Invoke($"Skipping harness '{trimmedName}' in runner.json because its command argv is empty.");
                continue;
            }

            if (!TryNormalizeLaunchableArgv(argv, out var normalizedArgv, pathEnvOverride))
            {
                onWarning?.Invoke($"Skipping harness '{trimmedName}' in runner.json because executable '{argv[0]}' was not found.");
                continue;
            }

            result[trimmedName] = normalizedArgv;
        }

        return result;
    }

    public static bool TryNormalizeLaunchableArgv(
        IReadOnlyList<string> argv,
        out IReadOnlyList<string> launchableArgv,
        string? pathEnvOverride = null,
        bool? isWindowsOverride = null)
    {
        launchableArgv = [];
        if (argv is not { Count: > 0 } || string.IsNullOrWhiteSpace(argv[0]))
        {
            return false;
        }

        bool isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var executable = argv[0];
        var resolvedFile = ResolveExecutableFile(executable, pathEnvOverride, isWindows);
        if (resolvedFile is null)
        {
            return false;
        }

        if (isWindows &&
            (resolvedFile.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             resolvedFile.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            var cmdExe = isWindowsOverride == true && !OperatingSystem.IsWindows()
                ? "cmd.exe"
                : (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe");
            var wrapped = new List<string>(argv.Count + 3) { cmdExe, "/d", "/c", resolvedFile };
            for (int i = 1; i < argv.Count; i++)
            {
                wrapped.Add(argv[i]);
            }

            launchableArgv = wrapped;
            return true;
        }

        var normalized = new List<string>(argv.Count) { resolvedFile };
        for (int i = 1; i < argv.Count; i++)
        {
            normalized.Add(argv[i]);
        }

        launchableArgv = normalized;
        return true;
    }

    private static string? ResolveExecutableFile(string executable, string? pathEnvOverride, bool isWindows)
    {
        if (Path.IsPathRooted(executable) ||
            executable.Contains(Path.DirectorySeparatorChar) ||
            executable.Contains(Path.AltDirectorySeparatorChar) ||
            (isWindows && executable.Contains('\\', StringComparison.Ordinal)))
        {
            return MatchExecutableOnDisk(executable, isWindows);
        }

        var pathEnv = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var hit = MatchExecutableOnDisk(Path.Combine(dir, executable), isWindows);
                if (hit is not null)
                {
                    return hit;
                }
            }
            catch
            {
                // Ignore malformed PATH segments
            }
        }

        return null;
    }

    private static string? MatchExecutableOnDisk(string candidate, bool isWindows)
    {
        if (!isWindows)
        {
            return File.Exists(candidate) ? candidate : null;
        }

        if (!Path.HasExtension(candidate))
        {
            if (File.Exists(candidate + ".exe"))
            {
                return candidate + ".exe";
            }

            if (File.Exists(candidate + ".cmd"))
            {
                return candidate + ".cmd";
            }

            if (File.Exists(candidate + ".bat"))
            {
                return candidate + ".bat";
            }

            return null;
        }

        return File.Exists(candidate) ? candidate : null;
    }

    public static string CurrentOsString()
    {
        if (OperatingSystem.IsMacOS()) return "macos";
        if (OperatingSystem.IsLinux()) return "linux";
        if (OperatingSystem.IsWindows()) return "windows";
        return RuntimeInformation.OSDescription;
    }

    public static string CurrentArchString() =>
        RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
}

public static class DeviceAuthCli
{
    public static async Task<(Guid SubjectId, string AccessToken, string ServerUrl)> AuthorizeInteractiveAsync(
        HttpClient http,
        string serverUrl,
        string kind,
        string label,
        JsonElement? capabilities,
        TextWriter output,
        CancellationToken ct)
    {
        var baseUri = new Uri(serverUrl.TrimEnd('/') + "/");
        var startReq = new DeviceAuthStartRequest(
            kind,
            label,
            kind == "runner" ? RunnerStateStore.CurrentOsString() : null,
            kind == "runner" ? RunnerStateStore.CurrentArchString() : null,
            capabilities);

        using var startResp = await http.PostAsJsonAsync(
            new Uri(baseUri, "oauth/device"),
            startReq,
            LandbridgeJsonContext.Default.DeviceAuthStartRequest,
            ct);
        startResp.EnsureSuccessStatusCode();

        var started = await startResp.Content.ReadFromJsonAsync(
            LandbridgeJsonContext.Default.DeviceAuthStartResponse, ct)
            ?? throw new InvalidOperationException("Empty device authorization response.");

        await output.WriteLineAsync($"Approve {kind} '{label}' [{started.UserCode}] at:");
        await output.WriteLineAsync($"  {started.VerificationUriComplete}");
        await output.FlushAsync(ct);

        var interval = TimeSpan.FromSeconds(Math.Max(1, started.IntervalSeconds));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(5, started.ExpiresInSeconds));
        var pollUri = new Uri(baseUri, "oauth/token");

        while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(interval, ct);

            HttpResponseMessage pollResp;
            try
            {
                pollResp = await http.PostAsJsonAsync(
                    pollUri,
                    new DeviceAuthPollRequest("urn:ietf:params:oauth:grant-type:device_code", started.DeviceCode),
                    LandbridgeJsonContext.Default.DeviceAuthPollRequest,
                    ct);
            }
            catch (HttpRequestException ex)
            {
                await output.WriteLineAsync($"[poll] transient network error ({ex.Message}); retrying…");
                continue;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                await output.WriteLineAsync("[poll] request timed out; retrying…");
                continue;
            }

            using (pollResp)
            {
                if (pollResp.StatusCode == HttpStatusCode.Accepted)
                {
                    continue;
                }

                OAuthTokenResponse? tokenBody = null;
                try
                {
                    var raw = await pollResp.Content.ReadAsStringAsync(ct);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        tokenBody = JsonSerializer.Deserialize(raw, LandbridgeJsonContext.Default.OAuthTokenResponse);
                    }
                }
                catch (JsonException)
                {
                    await output.WriteLineAsync($"[poll] non-JSON response ({(int)pollResp.StatusCode}); retrying…");
                    continue;
                }

                if (pollResp.IsSuccessStatusCode &&
                    tokenBody?.SubjectId is { } subId &&
                    !string.IsNullOrEmpty(tokenBody.AccessToken))
                {
                    return (subId, tokenBody.AccessToken, tokenBody.ServerUrl ?? serverUrl.TrimEnd('/'));
                }

                if (tokenBody?.Error == "authorization_pending")
                {
                    continue;
                }

                if (tokenBody?.Error == "slow_down")
                {
                    interval += TimeSpan.FromSeconds(5);
                    continue;
                }

                if (tokenBody?.Error == "access_denied")
                {
                    throw new InvalidOperationException("Device authorization was denied by operator.");
                }

                if (tokenBody?.Error == "expired_token")
                {
                    throw new TimeoutException("Device authorization code expired.");
                }

                await output.WriteLineAsync($"[poll] transient response ({tokenBody?.Error ?? ((int)pollResp.StatusCode).ToString()}); retrying…");
            }
        }

        ct.ThrowIfCancellationRequested();
        throw new TimeoutException("Device authorization code expired before approval.");
    }
}
