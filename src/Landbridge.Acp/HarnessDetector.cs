namespace Landbridge.Acp;

public static class HarnessDetector
{
    private static readonly (string Name, string Binary, string[] Args)[] KnownHarnesses =
    [
        ("claude", "claude-agent-acp", []),
        ("codex", "codex-acp", []),
        ("opencode", "opencode", ["acp"]),
        ("goose", "goose", ["acp"]),
        ("grok", "grok", ["agent", "stdio"]),
    ];

    public static Dictionary<string, IReadOnlyList<string>> DetectInstalled(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? configuredOverrides = null)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        if (configuredOverrides is not null)
        {
            foreach (var (k, argv) in configuredOverrides)
            {
                if (argv.Count > 0)
                {
                    result[k] = argv;
                }
            }
        }

        foreach (var (name, binary, args) in KnownHarnesses)
        {
            if (result.ContainsKey(name))
            {
                continue;
            }

            if (FindOnPath(binary) is { } fullPath)
            {
                var argv = new List<string>(1 + args.Length) { fullPath };
                argv.AddRange(args);
                result[name] = argv;
            }
        }

        return result;
    }

    public static string? FindOnPath(string binary)
    {
        if (Path.IsPathRooted(binary))
        {
            return File.Exists(binary) ? binary : null;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }

        var exts = OperatingSystem.IsWindows()
            ? [".exe", ".cmd", ".bat", ""]
            : new[] { "" };

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir, binary + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
