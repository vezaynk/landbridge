using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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
                    CREATE TABLE typed_rows (
                        id int8 PRIMARY KEY,
                        enabled bool NOT NULL,
                        seen_at timestamptz NOT NULL,
                        meta jsonb NOT NULL,
                        scores int4[] NOT NULL
                    );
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

            // A write committed before the shape exists: its row arrives in the snapshot without txids, so the wait can
            // only resolve from snapshot-end visibility. Over h2c with prior knowledge, which Electric serves.
            var preId = Guid.NewGuid();
            ulong preTxId;
            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                await using var tx = await conn.BeginTransactionAsync();
                await using (var ins = new NpgsqlCommand($"INSERT INTO runners (id, label, status, active_count) VALUES ('{preId}', 'pre', 'idle', 0)", conn, tx))
                {
                    await ins.ExecuteNonQueryAsync();
                }

                await using (var txid = new NpgsqlCommand("SELECT pg_current_xact_id()::text::bigint", conn, tx))
                {
                    preTxId = (ulong)(long)(await txid.ExecuteScalarAsync())!;
                }

                await tx.CommitAsync();
            }

            using (var h2 = new HttpClient(new SocketsHttpHandler())
            {
                Timeout = Timeout.InfiniteTimeSpan,
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            })
            {
                await using var h2Client = new ElectricClient(h2, new ElectricClientOptions { BaseUri = new Uri($"http://127.0.0.1:{electricPort}") });
                var pre = h2Client.GetShape(
                    new ShapeStreamOptions { Table = "runners", Where = "label = 'pre'" },
                    TestElectricJsonContext.Default.FakeRunnerRow);
                await pre.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Contains(pre.CurrentRows, r => r.Id == preId);
                await pre.WaitForTxIdAsync(preTxId).WaitAsync(TimeSpan.FromSeconds(5));
            }

            await ExecAsync(connStr, $"DELETE FROM runners WHERE id = '{preId}'");

            foreach (var liveSse in new[] { false, true })
            {
                await using var client = new ElectricClient(
                    http,
                    new ElectricClientOptions { BaseUri = new Uri($"http://127.0.0.1:{electricPort}") });

                var shape = client.GetShape(
                    new ShapeStreamOptions { Table = "runners", LiveSse = liveSse },
                    TestElectricJsonContext.Default.FakeRunnerRow);
                var typed = client.GetShape(
                    new ShapeStreamOptions { Table = "typed_rows", LiveSse = liveSse },
                    TestElectricJsonContext.Default.TypedRow);

                var initial = await shape.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await typed.GetValueAsync().WaitAsync(TimeSpan.FromSeconds(15));

                var id = Guid.NewGuid();
                var typedId = Random.Shared.NextInt64(1, long.MaxValue);
                await ExecAsync(connStr, $"INSERT INTO runners (id, label, status, active_count) VALUES ('{id}', 'live-box', 'ready', 2)");
                var inserted = await shape.NextStateAsync(s => s.Rows.Any(r => r.Id == id), 15000);
                Assert.Equal(2, inserted.Rows.Single(r => r.Id == id).ActiveCount);

                await ExecAsync(connStr, $"UPDATE runners SET status = 'busy' WHERE id = '{id}'");
                var updated = await shape.NextStateAsync(s => s.Rows.Any(r => r.Id == id && r.Status == "busy"), 15000);
                var row = updated.Rows.Single(r => r.Id == id);
                Assert.Equal("live-box", row.Label); // merged from a partial update
                Assert.Equal(2, row.ActiveCount);

                await ExecAsync(connStr, $"DELETE FROM runners WHERE id = '{id}'");
                await shape.NextStateAsync(s => s.Rows.All(r => r.Id != id), 15000);

                await ExecAsync(connStr, $$"""
                    INSERT INTO typed_rows (id, enabled, seen_at, meta, scores)
                    VALUES ({{typedId}}, true, '2024-05-01 10:11:12.5+02', '{"a": 1}', '{1,NULL,3}')
                    """);
                var typedState = await typed.NextStateAsync(s => s.Rows.Any(r => r.Id == typedId), 15000);
                var t = typedState.Rows.Single(r => r.Id == typedId);
                Assert.True(t.Enabled);
                Assert.Equal(new DateTimeOffset(2024, 5, 1, 8, 11, 12, 500, TimeSpan.Zero), t.SeenAt.ToUniversalTime());
                Assert.Equal(1, t.Meta["a"]);
                Assert.Equal(new int?[] { 1, null, 3 }, t.Scores);

                if (liveSse)
                {
                    Assert.False(shape.Stream.FellBackToLongPolling);
                    Assert.False(typed.Stream.FellBackToLongPolling);
                    Assert.Null(shape.Error);
                }
            }
        }
        finally
        {
            await TryRunDockerAsync("rm", "-f", elContainer);
            await TryRunDockerAsync("rm", "-f", pgContainer);
            await TryRunDockerAsync("network", "rm", networkName);
        }
    }

    private static async Task ExecAsync(string connStr, string sql)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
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
