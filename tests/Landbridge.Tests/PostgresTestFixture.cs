using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Landbridge.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Landbridge.Tests;

public sealed class PostgresTestFixture : IAsyncLifetime
{
    private string? _dataDir;
    private string? _socketDir;

    public string ConnectionString { get; private set; } = "";
    public bool Available { get; private set; }
    public string? SkipReason { get; private set; }

    public async Task InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("LANDBRIDGE_TEST_PG");
        if (!string.IsNullOrWhiteSpace(external))
        {
            ConnectionString = external;
            Available = true;
            await EnsureSchemaAsync();
            return;
        }

        var initdb = Which("initdb");
        var pgCtl = Which("pg_ctl");
        if (initdb is null || pgCtl is null)
        {
            SkipReason = "LANDBRIDGE_TEST_PG is unset and initdb/pg_ctl were not found on PATH.";
            return;
        }

        _dataDir = Directory.CreateTempSubdirectory("landbridge-v2-pg-").FullName;
        _socketDir = Directory.CreateTempSubdirectory("landbridge-v2-sock-").FullName;
        var port = FreePort();

        await RunProcessAsync(initdb, ["-D", _dataDir, "-U", "landbridge", "--auth=trust", "-E", "UTF8"]);
        await RunProcessAsync(pgCtl,
        [
            "-D", _dataDir, "-w", "start",
            "-o", $"-p {port} -k {_socketDir} -c listen_addresses=127.0.0.1 -c wal_level=logical -c max_replication_slots=5 -c max_wal_senders=5",
        ]);

        ConnectionString = $"Host=127.0.0.1;Port={port};Username=landbridge;Database=postgres;Include Error Detail=true";
        Available = true;
        await EnsureSchemaAsync();
    }

    public LandbridgeDbContext CreateDbContext()
    {
        var opts = new DbContextOptionsBuilder<LandbridgeDbContext>()
            .UseNpgsql(ConnectionString)
            .UseSnakeCaseNamingConvention()
            .UseOpenIddict()
            .Options;
        return new LandbridgeDbContext(opts);
    }

    public async Task ResetAsync()
    {
        await using var db = CreateDbContext();
        await LandbridgeDbContext.InitializeSchemaAsync(db);
        await db.Database.ExecuteSqlRawAsync("""
            DO $$
            DECLARE
                stmt text;
            BEGIN
                SELECT 'TRUNCATE ' || string_agg(quote_ident(tablename), ', ') || ' RESTART IDENTITY CASCADE'
                INTO stmt
                FROM pg_tables
                WHERE schemaname = 'public';

                IF stmt IS NOT NULL THEN
                    EXECUTE stmt;
                END IF;
            END $$;
            """);
    }

    private async Task EnsureSchemaAsync()
    {
        await using var db = CreateDbContext();
        await LandbridgeDbContext.InitializeSchemaAsync(db);
    }

    public async Task DisposeAsync()
    {
        if (_dataDir is not null && Which("pg_ctl") is { } pgCtl)
        {
            try
            {
                await RunProcessAsync(pgCtl, ["-D", _dataDir, "-w", "-m", "immediate", "stop"]);
            }
            catch
            {
                // Best-effort cleanup
            }

            TryDelete(_dataDir);
        }

        if (_socketDir is not null)
        {
            TryDelete(_socketDir);
        }
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string? Which(string tool)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, tool);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task RunProcessAsync(string file, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi)!;
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"{Path.GetFileName(file)} failed ({proc.ExitCode}): {await stderrTask}");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresTestCollection : ICollectionFixture<PostgresTestFixture>
{
    public const string Name = "postgres-v2";
}
