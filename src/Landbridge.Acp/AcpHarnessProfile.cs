using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Landbridge.Acp;

public sealed record AcpHarnessTelemetryConfig(
    bool Otel = false,
    string? Endpoint = null,
    IReadOnlyDictionary<string, string>? Env = null);

public sealed record AcpHarnessProfile(
    string Name,
    IReadOnlyList<string> Command,
    IReadOnlyDictionary<string, string?>? Env = null,
    string? AuthMethod = null,
    IReadOnlyDictionary<string, string>? ConfigOptions = null,
    string? SessionMode = null,
    TimeSpan? WindDown = null,
    AcpHarnessTelemetryConfig? Telemetry = null,
    string? Prompt = null,
    string? FollowUp = null,
    string? WorkRoot = null);

public sealed record AcpSpawnContext(
    Guid SessionId,
    Guid RunnerId,
    string ResolvedWorkDir,
    string? WorkerMcpUrl = null,
    string? WorkerToken = null,
    string? ResumeRef = null,
    string? Traceparent = null);

public static partial class AcpSpawnEnvironment
{
    public const string OtlpEndpointVar = "OTEL_EXPORTER_OTLP_ENDPOINT";
    public const string OtlpProtocolVar = "OTEL_EXPORTER_OTLP_PROTOCOL";
    public const string OtlpMetricsExporterVar = "OTEL_METRICS_EXPORTER";
    public const string OtlpLogsExporterVar = "OTEL_LOGS_EXPORTER";
    public const string OtlpResourceAttributesVar = "OTEL_RESOURCE_ATTRIBUTES";

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "LANDBRIDGE_RUNNER_ID",
        "LANDBRIDGE_MACHINE_ID",
        "LANDBRIDGE_SESSION_ID",
        "LANDBRIDGE_WORKER_TOKEN",
        "LANDBRIDGE_MCP_URL",
        "LANDBRIDGE_TRACEPARENT",
    };

    [GeneratedRegex(@"\{env:([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex HostEnvTokenRegex();

    public static bool IsReservedVariable(string name) =>
        !string.IsNullOrWhiteSpace(name) && ReservedNames.Contains(name.Trim());

    public static string ResolveWorkDir(string requestedCwd, string? workRoot, Guid sessionId)
    {
        if (!string.IsNullOrWhiteSpace(requestedCwd) &&
            requestedCwd != "." &&
            Path.IsPathRooted(requestedCwd) &&
            Directory.Exists(requestedCwd))
        {
            return requestedCwd;
        }

        if (!string.IsNullOrWhiteSpace(workRoot))
        {
            var leaf = sessionId != Guid.Empty ? sessionId.ToString("D") : "default";
            var sessionDir = Path.Combine(workRoot, leaf);
            Directory.CreateDirectory(sessionDir);
            return sessionDir;
        }

        if (!string.IsNullOrWhiteSpace(requestedCwd) && Directory.Exists(requestedCwd))
        {
            return Path.GetFullPath(requestedCwd);
        }

        return Environment.CurrentDirectory;
    }

    public static string Substitute(
        string template,
        AcpSpawnContext? context,
        Func<string, string?>? getHostEnv = null)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains('{', StringComparison.Ordinal))
        {
            return template;
        }

        var envReader = getHostEnv ?? Environment.GetEnvironmentVariable;
        var expanded = HostEnvTokenRegex().Replace(
            template,
            m => envReader(m.Groups[1].Value) ?? string.Empty);

        if (!expanded.Contains('{', StringComparison.Ordinal))
        {
            return expanded;
        }

        var sessionStr = context is { SessionId: var sid } && sid != Guid.Empty ? sid.ToString("D") : string.Empty;
        var runnerStr = context is { RunnerId: var rid } && rid != Guid.Empty ? rid.ToString("D") : string.Empty;

        return expanded
            .Replace("{session_id}", sessionStr, StringComparison.Ordinal)
            .Replace("{isolation_key}", sessionStr, StringComparison.Ordinal)
            .Replace("{runner_id}", runnerStr, StringComparison.Ordinal)
            .Replace("{machine_id}", runnerStr, StringComparison.Ordinal)
            .Replace("{work_dir}", context?.ResolvedWorkDir ?? string.Empty, StringComparison.Ordinal)
            .Replace("{mcp_url}", context?.WorkerMcpUrl ?? string.Empty, StringComparison.Ordinal)
            .Replace("{worker_token}", context?.WorkerToken ?? string.Empty, StringComparison.Ordinal)
            .Replace("{harness_session_ref}", context?.ResumeRef ?? string.Empty, StringComparison.Ordinal);
    }

    public static void ApplyToProcessStartInfo(
        ProcessStartInfo psi,
        AcpHarnessProfile? profile,
        AcpSpawnContext? context,
        Func<string, string?>? getHostEnv = null,
        Action<string>? onWarning = null)
    {
        var envReader = getHostEnv ?? Environment.GetEnvironmentVariable;

        if (profile?.Env is { Count: > 0 })
        {
            foreach (var (key, rawValue) in profile.Env)
            {
                if (string.IsNullOrWhiteSpace(key) || IsReservedVariable(key))
                {
                    continue;
                }

                if (rawValue is null)
                {
                    psi.Environment.Remove(key);
                }
                else
                {
                    psi.Environment[key] = Substitute(rawValue, context, envReader);
                }
            }
        }

        if (profile?.Telemetry is { Otel: true } telemetry && context is not null)
        {
            ApplyTelemetryEnvironment(psi, profile.Name, telemetry, context, envReader, onWarning);
        }

        if (context is not null)
        {
            if (context.SessionId != Guid.Empty)
            {
                psi.Environment["LANDBRIDGE_SESSION_ID"] = context.SessionId.ToString("D");
            }

            if (context.RunnerId != Guid.Empty)
            {
                var runnerStr = context.RunnerId.ToString("D");
                psi.Environment["LANDBRIDGE_RUNNER_ID"] = runnerStr;
                psi.Environment["LANDBRIDGE_MACHINE_ID"] = runnerStr;
            }

            if (!string.IsNullOrEmpty(context.WorkerToken))
            {
                psi.Environment["LANDBRIDGE_WORKER_TOKEN"] = context.WorkerToken;
            }

            if (!string.IsNullOrEmpty(context.WorkerMcpUrl))
            {
                psi.Environment["LANDBRIDGE_MCP_URL"] = context.WorkerMcpUrl;
            }

            if (!string.IsNullOrEmpty(context.Traceparent))
            {
                psi.Environment["LANDBRIDGE_TRACEPARENT"] = context.Traceparent;
            }
            else
            {
                psi.Environment.Remove("LANDBRIDGE_TRACEPARENT");
            }
        }
    }

    private static void ApplyTelemetryEnvironment(
        ProcessStartInfo psi,
        string profileName,
        AcpHarnessTelemetryConfig telemetry,
        AcpSpawnContext context,
        Func<string, string?> envReader,
        Action<string>? onWarning)
    {
        var configuredEndpoint = Trimmed(telemetry.Endpoint is { } ep ? Substitute(ep, context, envReader) : null);
        var endpoint = configuredEndpoint ?? Trimmed(ReadEffectiveVar(psi, envReader, OtlpEndpointVar));
        if (endpoint is null)
        {
            onWarning?.Invoke(
                $"Harness '{profileName}' requests telemetry.otel, but neither telemetry.endpoint nor {OtlpEndpointVar} resolved; skipping OTel environment injection.");
            return;
        }

        psi.Environment[OtlpEndpointVar] = endpoint;
        psi.Environment[OtlpMetricsExporterVar] = "otlp";
        psi.Environment[OtlpLogsExporterVar] = "otlp";

        if (Trimmed(ReadEffectiveVar(psi, envReader, OtlpProtocolVar)) is null)
        {
            psi.Environment[OtlpProtocolVar] =
                Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Port == 4317
                    ? "grpc"
                    : "http/protobuf";
        }

        if (telemetry.Env is { Count: > 0 })
        {
            foreach (var (key, value) in telemetry.Env)
            {
                if (!string.IsNullOrWhiteSpace(key) && !IsReservedVariable(key))
                {
                    psi.Environment[key] = Substitute(value, context, envReader);
                }
            }
        }

        var existingAttrs = Trimmed(ReadEffectiveVar(psi, envReader, OtlpResourceAttributesVar));
        var sessionAttr = SanitizeOtelValue(context.SessionId.ToString("D"));
        var runnerAttr = context.RunnerId != Guid.Empty ? SanitizeOtelValue(context.RunnerId.ToString("D")) : "unknown";
        var attribution = string.Create(
            CultureInfo.InvariantCulture,
            $"landbridge.session_id={sessionAttr},landbridge.runner_id={runnerAttr}");
        psi.Environment[OtlpResourceAttributesVar] = existingAttrs is null
            ? attribution
            : $"{existingAttrs.TrimEnd(',')},{attribution}";
    }

    private static string? ReadEffectiveVar(ProcessStartInfo psi, Func<string, string?> envReader, string key) =>
        psi.Environment.TryGetValue(key, out var val) ? val : envReader(key);

    private static string SanitizeOtelValue(string value)
    {
        if (value.Length == 0)
        {
            return value;
        }

        var chars = value.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            var safe = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '-' or '_';
            if (!safe)
            {
                chars[i] = '_';
            }
        }

        return new string(chars);
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
