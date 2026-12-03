using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Landbridge.Contracts;

namespace Landbridge.Runner;

public sealed record StoredRunnerCredentials(
    [property: JsonPropertyName("runner_id")] Guid RunnerId,
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("server_url")] string ServerUrl);

public sealed record RunnerLocalConfig(
    [property: JsonPropertyName("harnesses")] Dictionary<string, List<string>>? Harnesses = null);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(StoredRunnerCredentials))]
[JsonSerializable(typeof(RunnerLocalConfig))]
internal partial class RunnerLocalJsonContext : JsonSerializerContext;

public static class RunnerStateStore
{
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

    public static Dictionary<string, IReadOnlyList<string>> LoadConfiguredHarnesses(string stateDir)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(stateDir, "runner.json");
        if (!File.Exists(path))
        {
            return result;
        }

        var cfg = JsonSerializer.Deserialize(File.ReadAllText(path), RunnerLocalJsonContext.Default.RunnerLocalConfig);
        if (cfg?.Harnesses is null)
        {
            return result;
        }

        foreach (var (name, argv) in cfg.Harnesses)
        {
            if (!string.IsNullOrWhiteSpace(name) &&
                argv is { Count: > 0 } &&
                !string.IsNullOrWhiteSpace(argv[0]))
            {
                result[name.Trim()] = argv;
            }
        }

        return result;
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
