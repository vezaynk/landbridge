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

public sealed record RunnerHarnessProfileDto(
    [property: JsonPropertyName("command")] List<string>? Command = null,
    [property: JsonPropertyName("env")] Dictionary<string, string?>? Env = null,
    [property: JsonPropertyName("auth_method")] string? AuthMethod = null,
    [property: JsonPropertyName("config_options")] Dictionary<string, string>? ConfigOptions = null,
    [property: JsonPropertyName("session_mode")] string? SessionMode = null);

public sealed record RunnerLocalConfig(
    [property: JsonPropertyName("env")] Dictionary<string, string?>? Env = null,
    [property: JsonPropertyName("harnesses")] Dictionary<string, RunnerHarnessProfileDto?>? Harnesses = null);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(StoredRunnerCredentials))]
[JsonSerializable(typeof(RunnerLocalConfig))]
[JsonSerializable(typeof(RunnerHarnessProfileDto))]
internal partial class RunnerLocalJsonContext : JsonSerializerContext;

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

    public static IReadOnlyDictionary<string, AcpHarnessProfile> LoadProfiles(
        string stateDir,
        Action<string>? onWarning = null,
        string? pathEnvOverride = null,
        Func<string, string?>? getHostEnv = null)
    {
        var profiles = new Dictionary<string, AcpHarnessProfile>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(stateDir, "runner.json");
        if (!File.Exists(path))
        {
            onWarning?.Invoke(
                $"No runner.json found at {path}; landbridged does not auto-detect PATH, so zero ACP harnesses will be advertised until runner.json is created and landbridged is restarted.");
            return profiles;
        }

        var raw = File.ReadAllText(path);
        var cfg = JsonSerializer.Deserialize(raw, RunnerLocalJsonContext.Default.RunnerLocalConfig)
            ?? throw new JsonException("runner.json root cannot be null.");

        ValidateEnvKeys("runner.json env", cfg.Env?.Keys);

        if (cfg.Harnesses is null)
        {
            onWarning?.Invoke($"runner.json at {path} has no 'harnesses' object; zero ACP harnesses are configured.");
            return profiles;
        }

        var baseEnvReader = getHostEnv ?? Environment.GetEnvironmentVariable;
        Func<string, string?> effectiveHostEnv = varName =>
            string.Equals(varName, "PATH", StringComparison.OrdinalIgnoreCase) && pathEnvOverride is not null
                ? pathEnvOverride
                : baseEnvReader(varName);

        var scratchRoot = Path.GetFullPath(Path.Combine(stateDir, "work"));

        foreach (var (name, dto) in cfg.Harnesses)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                onWarning?.Invoke("Skipping harness entry with blank name in runner.json.");
                continue;
            }

            var trimmedName = name.Trim();
            if (dto is null)
            {
                throw new JsonException($"Harness '{trimmedName}' in runner.json cannot be null.");
            }

            ValidateProfileDto(trimmedName, dto);

            var argv = dto.Command;
            if (argv is not { Count: > 0 } || string.IsNullOrWhiteSpace(argv[0]))
            {
                onWarning?.Invoke($"Skipping harness '{trimmedName}' in runner.json because its command argv is empty.");
                continue;
            }

            var mergedEnv = MergeEnvironments(cfg.Env, dto.Env);
            var effectivePath = ResolveEffectiveSearchPath(mergedEnv, pathEnvOverride, effectiveHostEnv);
            var expandedArgv = new string[argv.Count];
            for (int i = 0; i < argv.Count; i++)
            {
                expandedArgv[i] = AcpSpawnEnvironment.ExpandHostEnvTokens(argv[i], effectiveHostEnv);
            }

            if (!TryNormalizeLaunchableArgv(expandedArgv, out var normalizedArgv, effectivePath))
            {
                onWarning?.Invoke($"Skipping harness '{trimmedName}' in runner.json because executable '{expandedArgv[0]}' was not found.");
                continue;
            }

            profiles[trimmedName] = new AcpHarnessProfile(
                Name: trimmedName,
                Command: normalizedArgv,
                Env: mergedEnv,
                AuthMethod: string.IsNullOrWhiteSpace(dto.AuthMethod) ? null : dto.AuthMethod.Trim(),
                ConfigOptions: dto.ConfigOptions,
                SessionMode: string.IsNullOrWhiteSpace(dto.SessionMode) ? null : dto.SessionMode.Trim(),
                ScratchRoot: scratchRoot);
        }

        if (profiles.Count == 0)
        {
            onWarning?.Invoke($"runner.json at {path} declared zero valid ACP harnesses.");
        }

        return profiles;
    }

    private static void ValidateProfileDto(string name, RunnerHarnessProfileDto dto)
    {
        ValidateEnvKeys($"harness '{name}' env", dto.Env?.Keys);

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
