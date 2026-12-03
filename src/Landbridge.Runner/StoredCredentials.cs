using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Landbridge.Acp;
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

public sealed record RunnerMachineSectionDto(
    [property: JsonPropertyName("work_root")] string? WorkRoot = null,
    [property: JsonPropertyName("heartbeat_seconds")] double? HeartbeatSeconds = null);

public sealed record RunnerStopSectionDto(
    [property: JsonPropertyName("wind_down_seconds")] double? WindDownSeconds = null);

public sealed record RunnerTelemetrySectionDto(
    [property: JsonPropertyName("otel")] bool? Otel = null,
    [property: JsonPropertyName("endpoint")] string? Endpoint = null,
    [property: JsonPropertyName("env")] Dictionary<string, string>? Env = null);

public sealed record RunnerHarnessProfileDto(
    [property: JsonPropertyName("command")] List<string>? Command = null,
    [property: JsonPropertyName("spawn")] List<string>? Spawn = null,
    [property: JsonPropertyName("env")] Dictionary<string, string?>? Env = null,
    [property: JsonPropertyName("auth_method")] string? AuthMethod = null,
    [property: JsonPropertyName("config_options")] Dictionary<string, string>? ConfigOptions = null,
    [property: JsonPropertyName("session_mode")] string? SessionMode = null,
    [property: JsonPropertyName("wind_down_seconds")] double? WindDownSeconds = null,
    [property: JsonPropertyName("stop")] RunnerStopSectionDto? Stop = null,
    [property: JsonPropertyName("telemetry")] RunnerTelemetrySectionDto? Telemetry = null,
    [property: JsonPropertyName("prompt")] string? Prompt = null,
    [property: JsonPropertyName("follow_up")] string? FollowUp = null);

public sealed record RunnerLocalConfig(
    [property: JsonPropertyName("work_root")] string? WorkRoot = null,
    [property: JsonPropertyName("heartbeat_seconds")] double? HeartbeatSeconds = null,
    [property: JsonPropertyName("env")] Dictionary<string, string?>? Env = null,
    [property: JsonPropertyName("machine")] RunnerMachineSectionDto? Machine = null,
    [property: JsonPropertyName("harnesses")] Dictionary<string, JsonElement>? Harnesses = null);

public sealed record RunnerRuntimeConfig(
    string? WorkRoot,
    TimeSpan HeartbeatInterval,
    IReadOnlyDictionary<string, AcpHarnessProfile> Profiles)
{
    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(25);
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(StoredRunnerCredentials))]
[JsonSerializable(typeof(RunnerLocalConfig))]
[JsonSerializable(typeof(RunnerHarnessProfileDto))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal partial class RunnerLocalJsonContext : JsonSerializerContext;

public sealed class RunnerHarnessReloader
{
    private readonly string _stateDir;
    private readonly Action<string>? _onWarning;
    private readonly string? _pathEnvOverride;
    private readonly Func<string, string?>? _getHostEnv;
    private RunnerRuntimeConfig _current;
    private string _lastWarningSignature;

    private RunnerHarnessReloader(
        string stateDir,
        RunnerRuntimeConfig initial,
        string initialWarningSignature,
        Action<string>? onWarning,
        string? pathEnvOverride,
        Func<string, string?>? getHostEnv)
    {
        _stateDir = stateDir;
        _current = initial;
        _lastWarningSignature = initialWarningSignature;
        _onWarning = onWarning;
        _pathEnvOverride = pathEnvOverride;
        _getHostEnv = getHostEnv;
    }

    public static RunnerHarnessReloader LoadInitial(
        string stateDir,
        Action<string>? onWarning = null,
        string? pathEnvOverride = null,
        Func<string, string?>? getHostEnv = null)
    {
        var configPath = Path.Combine(stateDir, "runner.json");
        var collected = new List<string>();
        var initial = RunnerStateStore.LoadRuntimeConfig(
            stateDir,
            out bool hasExplicitHarnesses,
            collected.Add,
            pathEnvOverride,
            getHostEnv);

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
        else if (initial.Profiles.Count == 0)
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
            pathEnvOverride,
            getHostEnv);
    }

    public RunnerRuntimeConfig CurrentRuntimeConfig => Volatile.Read(ref _current);

    public TimeSpan HeartbeatInterval => Volatile.Read(ref _current).HeartbeatInterval;

    public IReadOnlyDictionary<string, AcpHarnessProfile> CurrentProfiles => Volatile.Read(ref _current).Profiles;

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Current =>
        Volatile.Read(ref _current).Profiles.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Command,
            StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, AcpHarnessProfile> ReloadSafeProfiles()
    {
        try
        {
            var collected = new List<string>();
            var fresh = RunnerStateStore.LoadRuntimeConfig(
                _stateDir,
                out bool hasExplicitHarnesses,
                collected.Add,
                _pathEnvOverride,
                _getHostEnv);

            if (!hasExplicitHarnesses)
            {
                var kept = Volatile.Read(ref _current);
                if (kept.Profiles.Count > 0)
                {
                    collected.Add(
                        "runner.json is missing or omits 'harnesses' during reload; keeping last valid harness configuration.");
                }

                EmitIfChanged(collected);
                return kept.Profiles;
            }

            var previous = Interlocked.Exchange(ref _current, fresh);
            if (previous.Profiles.Count > 0 && fresh.Profiles.Count == 0)
            {
                collected.Add(
                    "runner.json reload resulted in zero valid harnesses; runner now advertises harnesses=[].");
            }

            EmitIfChanged(collected);
            return fresh.Profiles;
        }
        catch (Exception ex)
        {
            var err = $"Failed to reload runner.json ({ex.Message}); keeping last valid harness configuration.";
            EmitIfChanged([err]);
            return Volatile.Read(ref _current).Profiles;
        }
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> ReloadSafe() =>
        ReloadSafeProfiles().ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Command,
            StringComparer.OrdinalIgnoreCase);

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
        var runtime = LoadRuntimeConfig(stateDir, out hasExplicitHarnessesObject, onWarning, pathEnvOverride);
        return runtime.Profiles.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Command,
            StringComparer.OrdinalIgnoreCase);
    }

    public static RunnerRuntimeConfig LoadRuntimeConfig(
        string stateDir,
        out bool hasExplicitHarnessesObject,
        Action<string>? onWarning = null,
        string? pathEnvOverride = null,
        Func<string, string?>? getHostEnv = null)
    {
        var profiles = new Dictionary<string, AcpHarnessProfile>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(stateDir, "runner.json");
        if (!File.Exists(path))
        {
            hasExplicitHarnessesObject = false;
            return new RunnerRuntimeConfig(null, RunnerRuntimeConfig.DefaultHeartbeatInterval, profiles);
        }

        var raw = File.ReadAllText(path);
        var cfg = JsonSerializer.Deserialize(raw, RunnerLocalJsonContext.Default.RunnerLocalConfig)
            ?? throw new JsonException("runner.json root cannot be null.");

        var rawHeartbeat = cfg.HeartbeatSeconds ?? cfg.Machine?.HeartbeatSeconds;
        TimeSpan heartbeat = RunnerRuntimeConfig.DefaultHeartbeatInterval;
        if (rawHeartbeat is { } hb)
        {
            if (hb <= 0 || double.IsNaN(hb) || double.IsInfinity(hb))
            {
                throw new JsonException("heartbeat_seconds in runner.json must be greater than 0.");
            }

            heartbeat = TimeSpan.FromSeconds(hb);
        }

        var rawWorkRoot = !string.IsNullOrWhiteSpace(cfg.WorkRoot)
            ? cfg.WorkRoot.Trim()
            : (!string.IsNullOrWhiteSpace(cfg.Machine?.WorkRoot) ? cfg.Machine!.WorkRoot!.Trim() : null);

        ValidateEnvKeys("runner.json env", cfg.Env?.Keys);

        if (cfg.Harnesses is null)
        {
            hasExplicitHarnessesObject = false;
            return new RunnerRuntimeConfig(rawWorkRoot, heartbeat, profiles);
        }

        var baseEnvReader = getHostEnv ?? Environment.GetEnvironmentVariable;
        Func<string, string?> effectiveHostEnv = varName =>
            string.Equals(varName, "PATH", StringComparison.OrdinalIgnoreCase) && pathEnvOverride is not null
                ? pathEnvOverride
                : baseEnvReader(varName);

        hasExplicitHarnessesObject = true;
        foreach (var (name, rawEntry) in cfg.Harnesses)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                onWarning?.Invoke("Skipping harness entry with blank name in runner.json.");
                continue;
            }

            var trimmedName = name.Trim();
            var dto = ParseHarnessEntry(trimmedName, rawEntry);
            ValidateProfileDto(trimmedName, dto);

            var argv = dto.Command ?? dto.Spawn;
            if (argv is not { Count: > 0 } || string.IsNullOrWhiteSpace(argv[0]))
            {
                onWarning?.Invoke($"Skipping harness '{trimmedName}' in runner.json because its command argv is empty.");
                continue;
            }

            var mergedEnv = MergeEnvironments(cfg.Env, dto.Env);
            var effectivePath = ResolveEffectiveSearchPath(mergedEnv, pathEnvOverride, effectiveHostEnv);
            var envExpandedArgv = new string[argv.Count];
            envExpandedArgv[0] = AcpSpawnEnvironment.ExpandHostEnvTokens(argv[0], effectiveHostEnv);
            for (int i = 1; i < argv.Count; i++)
            {
                envExpandedArgv[i] = argv[i];
            }

            IReadOnlyList<string> profileCommand;
            var hasDeferredTokenInCmd = AcpSpawnEnvironment.ContainsUnresolvedSpawnTokens(envExpandedArgv[0]);
            var isBareName = !Path.IsPathRooted(envExpandedArgv[0]) &&
                             !envExpandedArgv[0].Contains(Path.DirectorySeparatorChar) &&
                             !envExpandedArgv[0].Contains(Path.AltDirectorySeparatorChar);
            var hasDeferredTokenInPath = isBareName && AcpSpawnEnvironment.ContainsUnresolvedSpawnTokens(effectivePath);

            if (hasDeferredTokenInCmd || hasDeferredTokenInPath)
            {
                profileCommand = envExpandedArgv;
            }
            else if (TryNormalizeLaunchableArgv(envExpandedArgv, out var normalizedArgv, effectivePath))
            {
                profileCommand = normalizedArgv;
            }
            else
            {
                onWarning?.Invoke($"Skipping harness '{trimmedName}' in runner.json because executable '{envExpandedArgv[0]}' was not found.");
                continue;
            }

            var rawWindDown = dto.WindDownSeconds ?? dto.Stop?.WindDownSeconds;
            TimeSpan? windDown = rawWindDown is { } w ? TimeSpan.FromSeconds(w) : null;

            AcpHarnessTelemetryConfig? telemetry = dto.Telemetry is null
                ? null
                : new AcpHarnessTelemetryConfig(
                    dto.Telemetry.Otel ?? false,
                    dto.Telemetry.Endpoint,
                    dto.Telemetry.Env);

            var resolvedWorkRoot = rawWorkRoot is null
                ? null
                : AcpSpawnEnvironment.ExpandHostEnvTokens(rawWorkRoot, effectiveHostEnv);

            profiles[trimmedName] = new AcpHarnessProfile(
                Name: trimmedName,
                Command: profileCommand,
                Env: mergedEnv,
                AuthMethod: string.IsNullOrWhiteSpace(dto.AuthMethod) ? null : dto.AuthMethod.Trim(),
                ConfigOptions: dto.ConfigOptions,
                SessionMode: string.IsNullOrWhiteSpace(dto.SessionMode) ? null : dto.SessionMode.Trim(),
                WindDown: windDown,
                Telemetry: telemetry,
                Prompt: dto.Prompt,
                FollowUp: dto.FollowUp,
                WorkRoot: resolvedWorkRoot);
        }

        return new RunnerRuntimeConfig(rawWorkRoot, heartbeat, profiles);
    }

    private static RunnerHarnessProfileDto ParseHarnessEntry(string name, JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => new RunnerHarnessProfileDto(
            Command: element.Deserialize(RunnerLocalJsonContext.Default.ListString)),
        JsonValueKind.Object => element.Deserialize(RunnerLocalJsonContext.Default.RunnerHarnessProfileDto)
            ?? throw new JsonException($"Harness '{name}' in runner.json cannot be null."),
        _ => throw new JsonException(
            $"Harness '{name}' in runner.json must be a command argv array or a profile object."),
    };

    private static void ValidateProfileDto(string name, RunnerHarnessProfileDto dto)
    {
        ValidateEnvKeys($"harness '{name}' env", dto.Env?.Keys);
        ValidateEnvKeys($"harness '{name}' telemetry.env", dto.Telemetry?.Env?.Keys);

        var windDown = dto.WindDownSeconds ?? dto.Stop?.WindDownSeconds;
        if (windDown is { } w && (w <= 0 || double.IsNaN(w) || double.IsInfinity(w)))
        {
            throw new JsonException($"Harness '{name}' wind_down_seconds in runner.json must be greater than 0.");
        }

        if (dto.SessionMode is { Length: 0 })
        {
            throw new JsonException($"Harness '{name}' session_mode in runner.json cannot be empty.");
        }

        if (dto.ConfigOptions is { Count: > 0 })
        {
            foreach (var (key, val) in dto.ConfigOptions)
            {
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(val))
                {
                    throw new JsonException(
                        $"Harness '{name}' config_options in runner.json cannot contain blank keys or values.");
                }
            }
        }
    }

    private static void ValidateEnvKeys(string scope, IEnumerable<string>? keys)
    {
        if (keys is null)
        {
            return;
        }

        foreach (var key in keys)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new JsonException($"{scope} in runner.json contains an empty variable name.");
            }

            if (key.Contains('=', StringComparison.Ordinal) || key.Contains('\0'))
            {
                throw new JsonException($"{scope} key '{key}' in runner.json cannot contain '=' or NUL.");
            }

            if (AcpSpawnEnvironment.IsReservedVariable(key))
            {
                throw new JsonException(
                    $"{scope} cannot set reserved variable '{key}' — landbridged stamps it automatically on every worker spawn.");
            }
        }
    }

    private static Dictionary<string, string?>? MergeEnvironments(
        Dictionary<string, string?>? machineEnv,
        Dictionary<string, string?>? profileEnv)
    {
        if (machineEnv is not { Count: > 0 } && profileEnv is not { Count: > 0 })
        {
            return null;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var merged = new Dictionary<string, string?>(comparer);
        if (machineEnv is not null)
        {
            foreach (var (k, v) in machineEnv)
            {
                merged[k] = v;
            }
        }

        if (profileEnv is not null)
        {
            foreach (var (k, v) in profileEnv)
            {
                merged[k] = v;
            }
        }

        return merged;
    }

    private static string? ResolveEffectiveSearchPath(
        Dictionary<string, string?>? mergedEnv,
        string? pathEnvOverride,
        Func<string, string?> effectiveHostEnv)
    {
        if (mergedEnv is not null)
        {
            foreach (var (key, value) in mergedEnv)
            {
                if (string.Equals(key, "PATH", StringComparison.OrdinalIgnoreCase))
                {
                    return value is null ? string.Empty : AcpSpawnEnvironment.ExpandHostEnvTokens(value, effectiveHostEnv);
                }
            }
        }

        return pathEnvOverride ?? effectiveHostEnv("PATH");
    }

    public static bool TryNormalizeLaunchableArgv(
        IReadOnlyList<string> argv,
        out IReadOnlyList<string> launchableArgv,
        string? pathEnvOverride = null,
        bool? isWindowsOverride = null) =>
        AcpSpawnEnvironment.TryNormalizeLaunchableArgv(argv, out launchableArgv, pathEnvOverride, isWindowsOverride);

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
