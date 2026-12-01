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
    [property: JsonPropertyName("server_url")] string ServerUrl,
    [property: JsonPropertyName("label")] string Label);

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

    public static Dictionary<string, IReadOnlyList<string>>? TryLoadHarnessOverrides(string stateDir)
    {
        var path = Path.Combine(stateDir, "runner.json");
        if (!File.Exists(path))
        {
            return null;
        }

        var cfg = JsonSerializer.Deserialize(File.ReadAllText(path), RunnerLocalJsonContext.Default.RunnerLocalConfig);
        if (cfg?.Harnesses is null)
        {
            return null;
        }

        return cfg.Harnesses.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<string>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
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
            new Uri(baseUri, "auth/device"),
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
        var pollUri = new Uri(baseUri, "auth/token");

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(interval, ct);

            using var pollResp = await http.PostAsJsonAsync(
                pollUri,
                new DeviceAuthPollRequest(started.DeviceCode),
                LandbridgeJsonContext.Default.DeviceAuthPollRequest,
                ct);

            if (pollResp.StatusCode == HttpStatusCode.Accepted)
            {
                continue;
            }

            var tokenBody = await pollResp.Content.ReadFromJsonAsync(
                LandbridgeJsonContext.Default.DeviceAuthTokenResponse, ct);

            if (pollResp.IsSuccessStatusCode && tokenBody?.Status == "approved" &&
                tokenBody.SubjectId is { } subId && !string.IsNullOrEmpty(tokenBody.AccessToken))
            {
                return (subId, tokenBody.AccessToken, tokenBody.ServerUrl ?? serverUrl.TrimEnd('/'));
            }

            if (tokenBody?.Status == "denied")
            {
                throw new InvalidOperationException("Device authorization was denied by operator.");
            }

            if (tokenBody?.Status == "expired" || pollResp.StatusCode == HttpStatusCode.BadRequest)
            {
                throw new TimeoutException("Device authorization code expired.");
            }
        }

        throw new OperationCanceledException(ct);
    }
}
