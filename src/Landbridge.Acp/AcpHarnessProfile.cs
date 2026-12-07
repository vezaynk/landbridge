using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Landbridge.Acp;

public sealed record AcpHarnessProfile(
    string Name,
    IReadOnlyList<string> Command,
    IReadOnlyDictionary<string, string?>? Env = null,
    string? AuthMethod = null,
    IReadOnlyDictionary<string, string>? ConfigOptions = null,
    string? SessionMode = null,
    string? ScratchRoot = null);

public sealed record AcpSpawnContext(
    Guid SessionId,
    Guid RunnerId,
    string? Traceparent = null);

public static partial class AcpSpawnEnvironment
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "LANDBRIDGE_RUNNER_ID",
        "LANDBRIDGE_SESSION_ID",
        "LANDBRIDGE_TRACEPARENT",
    };

    [GeneratedRegex(@"\{env:([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex HostEnvTokenRegex();

    public static bool IsReservedVariable(string name) =>
        !string.IsNullOrWhiteSpace(name) && ReservedNames.Contains(name.Trim());

    public static string ExpandHostEnvTokens(
        string template,
        Func<string, string?>? getHostEnv = null)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("{env:", StringComparison.Ordinal))
        {
            return template;
        }

        var envReader = getHostEnv ?? Environment.GetEnvironmentVariable;
        return HostEnvTokenRegex().Replace(
            template,
            m => envReader(m.Groups[1].Value) ?? string.Empty);
    }

    public static string ResolveWorkDir(
        string requestedCwd,
        Guid sessionId,
        string? scratchRoot = null,
        Func<string, string?>? getHostEnv = null)
    {
        var trimmedCwd = requestedCwd?.Trim() ?? string.Empty;
        bool isUnspecifiedCwd = trimmedCwd.Length == 0 || trimmedCwd is "." or "/" or "\\";

        if (isUnspecifiedCwd)
        {
            return CreateSessionScratchDir(scratchRoot, sessionId, getHostEnv);
        }

        var expandedCwd = ExpandHostEnvTokens(trimmedCwd, getHostEnv);
        if (Path.IsPathRooted(expandedCwd))
        {
            var fullRooted = Path.GetFullPath(expandedCwd);
            Directory.CreateDirectory(fullRooted);
            return fullRooted;
        }

        var baseDir = CreateSessionScratchDir(scratchRoot, sessionId, getHostEnv);
        var combined = Path.GetFullPath(Path.Combine(baseDir, expandedCwd));
        Directory.CreateDirectory(combined);
        return combined;
    }

    private static string CreateSessionScratchDir(
        string? scratchRoot,
        Guid sessionId,
        Func<string, string?>? getHostEnv)
    {
        var rawRoot = !string.IsNullOrWhiteSpace(scratchRoot)
            ? ExpandHostEnvTokens(scratchRoot.Trim(), getHostEnv)
            : Path.Combine(Path.GetTempPath(), "landbridge-work");
        var fullRoot = Path.GetFullPath(rawRoot);
        CreateOwnerOnlyDirectory(fullRoot);

        var leaf = sessionId != Guid.Empty ? sessionId.ToString("D") : "default";
        var sessionDir = Path.GetFullPath(Path.Combine(fullRoot, leaf));
        CreateOwnerOnlyDirectory(sessionDir);
        return sessionDir;
    }

    private static void CreateOwnerOnlyDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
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

    public static void ApplyToProcessStartInfo(
        ProcessStartInfo psi,
        AcpHarnessProfile? profile,
        AcpSpawnContext? context,
        Func<string, string?>? getHostEnv = null)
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
                    psi.Environment[key] = ExpandHostEnvTokens(rawValue, envReader);
                }
            }
        }

        if (context is not null)
        {
            if (context.SessionId != Guid.Empty)
            {
                psi.Environment["LANDBRIDGE_SESSION_ID"] = context.SessionId.ToString("D");
            }

            if (context.RunnerId != Guid.Empty)
            {
                psi.Environment["LANDBRIDGE_RUNNER_ID"] = context.RunnerId.ToString("D");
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
}
