using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Npgsql;

namespace ElectricSql.Tests;

public sealed class ElectricLiveDockerTests
{
    [SkippableFact]
    public async Task LiveElectricContainer_StreamsPostgresWalIntoReactiveShape()
    {
        Skip.IfNot(
            Environment.GetEnvironmentVariable("ELECTRIC_DOCKER_TESTS") == "1",
            "Set ELECTRIC_DOCKER_TESTS=1 to run live Docker ElectricSQL WAL integration test.");

        var pgPort = FreePort();
        var electricPort = FreePort();
        var networkName = $"lb-elec-{Guid.NewGuid():N}"[..20];
        var pgContainer = $"{networkName}-pg";
        var elContainer = $"{networkName}-el";

        try
        {
            await RunDockerAsync("network", "create", networkName);
            await RunDockerAsync(
                "run", "-d", "--rm",
                "--name", pgContainer,
                "--network", networkName,
                "-e", "POSTGRES_PASSWORD=postgres",
                "-p", $"127.0.0.1:{pgPort}:5432",
                "postgres:16-alpine",
                "-c", "wal_level=logical");

            var connStr = $"Host=127.0.0.1;Port={pgPort};Username=postgres;Password=postgres;Database=postgres";
            await WaitForPostgresAsync(connStr);

            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand("""
                    CREATE TABLE runners (
                        id uuid PRIMARY KEY,
                        label text NOT NULL,
                        status text NOT NULL,
                        active_count int NOT NULL
                    );
                    ALTER TABLE runners REPLICA IDENTITY FULL;
                    """, conn);
                await cmd.ExecuteNonQueryAsync();
            }

            await RunDockerAsync(
                "run", "-d", "--rm",
                "--name", elContainer,
                "--network", networkName,
                "-e", $"DATABASE_URL=postgresql://postgres:postgres@{pgContainer}:5432/postgres?sslmode=disable",
                "-e", "ELECTRIC_INSECURE=true",
                "-p", $"127.0.0.1:{electricPort}:3000",
                "electricsql/electric:latest");

            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            await WaitForElectricAsync(http, electricPort);

            using var client = new ElectricClient(
                http,
                new ElectricOptions { BaseUri = new Uri($"http://127.0.0.1:{electricPort}"), IdleLinger = TimeSpan.Zero });

            var shape = client.Shape(
                new ShapeDefinition("runners"),
                r => r.Id,
                TestElectricJsonContext.Default.FakeRunnerRow);

            var initial = await shape.FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(initial);

            var id = Guid.CreateVersion7();
            var insertedTask = shape.Where(d => d.ContainsKey(id)).FirstAsync().ToTask();

            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO runners (id, label, status, active_count) VALUES (@id, 'live-box', 'ready', 2)", conn);
                cmd.Parameters.AddWithValue("id", id);
                await cmd.ExecuteNonQueryAsync();
            }

            var updated = await insertedTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("live-box", updated[id].Label);
            Assert.Equal(2, updated[id].ActiveCount);
        }
        finally
        {
            await TryRunDockerAsync("rm", "-f", elContainer);
            await TryRunDockerAsync("rm", "-f", pgContainer);
            await TryRunDockerAsync("network", "rm", networkName);
        }
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static async Task WaitForPostgresAsync(string connStr)
    {
        for (int i = 0; i < 40; i++)
        {
            try
            {
                await using var c = new NpgsqlConnection(connStr);
                await c.OpenAsync();
                return;
            }
            catch
            {
                await Task.Delay(250);
            }
        }

        throw new TimeoutException("Postgres container did not become ready.");
    }

    private static async Task WaitForElectricAsync(HttpClient http, int port)
    {
        for (int i = 0; i < 40; i++)
        {
            try
            {
                using var r = await http.GetAsync($"http://127.0.0.1:{port}/v1/health");
                if (r.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch
            {
                // Wait for container boot
            }

            await Task.Delay(250);
        }

        throw new TimeoutException("Electric container did not become ready.");
    }

    private static async Task RunDockerAsync(params string[] args)
    {
        var psi = new ProcessStartInfo("docker") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
        {
            var err = await p.StandardError.ReadToEndAsync();
            throw new InvalidOperationException($"docker {string.Join(' ', args)} failed: {err}");
        }
    }

    private static async Task TryRunDockerAsync(params string[] args)
    {
        try
        {
            await RunDockerAsync(args);
        }
        catch
        {
            // Ignore cleanup failure
        }
    }
}
