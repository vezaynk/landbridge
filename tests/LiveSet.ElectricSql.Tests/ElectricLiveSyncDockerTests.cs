using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ElectricSql;
using ElectricSql.Tests;
using Npgsql;

namespace LiveSet.ElectricSql.Tests;

/// <summary>The connector against a live Electric (spec §12.5). Set <c>ELECTRIC_DOCKER_TESTS=1</c>.</summary>
public sealed class ElectricLiveSyncDockerTests
{
    [SkippableFact]
    public async Task AFencedWrite_EndsWithTheRowInTheCollection()
    {
        Skip.IfNot(
            Environment.GetEnvironmentVariable("ELECTRIC_DOCKER_TESTS") == "1",
            "Set ELECTRIC_DOCKER_TESTS=1 to run the live Docker Electric test.");

        var pgPort = FreePort();
        var electricPort = FreePort();
        var networkName = $"ls-elec-{Guid.NewGuid():N}"[..20];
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
            await ExecAsync(connStr, """
                CREATE TABLE runners (
                    id uuid PRIMARY KEY,
                    label text NOT NULL,
                    status text NOT NULL,
                    active_count int NOT NULL
                );
                """);

            // Committed before the shape exists: only snapshot visibility can resolve its txid.
            var preId = Guid.NewGuid();
            var preTxId = await InsertAsync(connStr, preId, "pre");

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
            await using var client = new ElectricClient(http, new ElectricClientOptions { BaseUri = new Uri($"http://127.0.0.1:{electricPort}") });

            var factory = new ElectricLiveSourceFactory<FakeRunnerRow, Guid>(
                client, r => r.Id, ShapeDefinition.ForTable("runners", typeInfo: TestElectricJsonContext.Default.FakeRunnerRow));
            var source = factory.Resolve(new LiveSourceRequest(new LiveContext(new System.Security.Claims.ClaimsPrincipal())));
            await using var live = factory.Create(source, null);
            var fence = Assert.IsAssignableFrom<ITxFence<ulong>>(live.Fence);
            var rec = new BatchRecorder<FakeRunnerRow, Guid> { SelectKey = r => r.Id };
            var first = rec.NextAsync(b => b.IsSynced, 30000);
            using var sub = live.Sync.Batches.Subscribe(rec);
            await first;
            Assert.True(rec.Rows.ContainsKey(preId));
            await fence.WaitForTxAsync(preTxId, TimeSpan.FromSeconds(10));

            // A live write: when the fence completes, the collection already has the row.
            var id = Guid.NewGuid();
            var txid = await InsertAsync(connStr, id, "live");
            await fence.WaitForTxAsync(txid, TimeSpan.FromSeconds(15));
            Assert.Equal("live", rec.Rows[id].Label);

            // An update and a delete arrive as deltas.
            var updateTx = await ExecTxAsync(connStr, $"UPDATE runners SET status = 'busy' WHERE id = '{id}'");
            await fence.WaitForTxAsync(updateTx, TimeSpan.FromSeconds(15));
            Assert.Equal(("live", "busy"), (rec.Rows[id].Label, rec.Rows[id].Status));
            var deleteTx = await ExecTxAsync(connStr, $"DELETE FROM runners WHERE id = '{preId}'");
            await fence.WaitForTxAsync(deleteTx, TimeSpan.FromSeconds(15));
            Assert.False(rec.Rows.ContainsKey(preId));
            Assert.All(rec.Batches.Skip(1), b => Assert.False(b.IsReset));
            Assert.Empty(rec.Violations);

            // A txid that never touches the shape times out.
            var unrelated = await ExecTxAsync(connStr, "SELECT 1");
            await Assert.ThrowsAsync<TimeoutException>(() => fence.WaitForTxAsync(unrelated + 1000, TimeSpan.FromMilliseconds(500)));

            // The resume token round-trips against the real server.
            var seed = live.CreateSeed();
            Assert.NotNull(seed);
            Assert.Contains(seed.Rows, r => r.Row.Id == id);
        }
        finally
        {
            await TryRunDockerAsync("rm", "-f", elContainer);
            await TryRunDockerAsync("rm", "-f", pgContainer);
            await TryRunDockerAsync("network", "rm", networkName);
        }
    }

    private static Task<ulong> InsertAsync(string connStr, Guid id, string label) =>
        ExecTxAsync(connStr, $"INSERT INTO runners (id, label, status, active_count) VALUES ('{id}', '{label}', 'idle', 0)");

    /// <summary>Runs <paramref name="sql"/> in a transaction and returns its <c>pg_current_xact_id()</c>.</summary>
    private static async Task<ulong> ExecTxAsync(string connStr, string sql)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand(sql, conn, tx))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        ulong txid;
        await using (var cmd = new NpgsqlCommand("SELECT pg_current_xact_id()::text::bigint", conn, tx))
        {
            txid = (ulong)(long)(await cmd.ExecuteScalarAsync())!;
        }

        await tx.CommitAsync();
        return txid;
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
        for (var i = 0; i < 80; i++)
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
        for (var i = 0; i < 120; i++)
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
                // Booting.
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
            // Ignore cleanup failures.
        }
    }
}
