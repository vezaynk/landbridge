using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LiveSet.Benchmarks;

public static class Program
{
    private const string JsonPrefix = "@@BENCH_JSON@@:";

    public static async Task<int> Main(string[] args)
    {
        // Child-process worker modes (one clean OS process per benchmark cell so heap/LOH state never bleeds across cells).
        if (args.Length >= 2 && args[0] == "--worker-micro")
        {
            var rows = int.Parse(args[1], CultureInfo.InvariantCulture);
            var res = MicroDecompositionBenchmark.Run(rows);
            Console.WriteLine(JsonPrefix + MicroDecompositionBenchmark.SerializeJson(res));
            return 0;
        }

        if (args.Length >= 3 && args[0] == "--worker-memory")
        {
            var circuits = int.Parse(args[1], CultureInfo.InvariantCulture);
            var rows = int.Parse(args[2], CultureInfo.InvariantCulture);
            var userRows = args.Length >= 4 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 200;
            var measureFullDownstream = args.Length < 5 || bool.Parse(args[4]);
            var res = await CircuitSimulationBenchmark.RunMemoryAndLateJoinAsync(
                circuits,
                rows,
                userRows,
                measureFullDownstream).ConfigureAwait(false);
            Console.WriteLine(JsonPrefix + CircuitSimulationBenchmark.SerializeMemoryJson(res));
            return 0;
        }

        if (args.Length >= 3 && args[0] == "--worker-fanout")
        {
            var circuits = int.Parse(args[1], CultureInfo.InvariantCulture);
            var rows = int.Parse(args[2], CultureInfo.InvariantCulture);
            var includeUnselective = args.Length < 4 || bool.Parse(args[3]);
            var res = await CircuitSimulationBenchmark.RunIncrementalBatchFanOutAsync(circuits, rows, includeUnselective).ConfigureAwait(false);
            Console.WriteLine(JsonPrefix + CircuitSimulationBenchmark.SerializeFanOutJson(res));
            return 0;
        }

        var quick = args.Contains("--quick", StringComparer.Ordinal);
        var inProc = args.Contains("--in-proc", StringComparer.Ordinal);
        var forceUnselective500x100k = args.Contains("--force-unselective-500x100k", StringComparer.Ordinal);
        var totalRamBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        const long minRamFor500x100kUnselective = 36L * 1024 * 1024 * 1024;

        int[] rowCounts = quick ? [2_000] : [10_000, 100_000];
        int[] circuitCounts = quick ? [20] : [100, 500];
        const int userRowsPerCircuit = 200;

        Console.WriteLine("# LiveSet Blazor Server Per-Circuit Memory & Batch Fan-Out Benchmarks (#427)");
        Console.WriteLine();
        Console.WriteLine($"- **Runtime**: {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.RuntimeIdentifier})");
        Console.WriteLine($"- **OS / Arch**: {RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.ProcessArchitecture})");
        Console.WriteLine($"- **Logical CPUs**: {Environment.ProcessorCount}");
        Console.WriteLine($"- **Host Physical RAM**: {BenchmarkHelpers.FormatBytes(totalRamBytes)}");
        Console.WriteLine($"- **Server GC**: `{GCSettings.IsServerGC}`");
        Console.WriteLine($"- **Isolation**: {(inProc ? "In-process" : "Fresh child process per (N, R) matrix cell")} with double forced LOH-compacting Gen2 GC");
        Console.WriteLine();

        // 1. Micro-decomposition of LiveTable's 3 internal structures vs ImmutableDictionary.
        var microResults = new List<MicroDecompositionResult>(rowCounts.Length);
        foreach (var rows in rowCounts)
        {
            Console.Error.WriteLine($"[bench] Running micro-decomposition for R={rows:N0}...");
            var res = inProc
                ? MicroDecompositionBenchmark.Run(rows)
                : await RunWorkerAsync<MicroDecompositionResult>("--worker-micro", rows.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            microResults.Add(res);
        }

        PrintMicroTable(microResults);

        // 2. End-to-end DI circuit memory & late-join matrix.
        var memoryResults = new List<CircuitMemoryAndJoinResult>(circuitCounts.Length * rowCounts.Length);
        foreach (var rows in rowCounts)
        {
            foreach (var circuits in circuitCounts)
            {
                var allowFullTableDownstreamAllCircuits = forceUnselective500x100k
                    || ((long)circuits * rows < 50_000_000L)
                    || (totalRamBytes >= minRamFor500x100kUnselective);
                Console.Error.WriteLine($"[bench] Running circuit memory & late-join cell: N={circuits}, R={rows:N0} (fullDownstream={allowFullTableDownstreamAllCircuits})...");
                var res = inProc
                    ? await CircuitSimulationBenchmark.RunMemoryAndLateJoinAsync(circuits, rows, userRowsPerCircuit, allowFullTableDownstreamAllCircuits).ConfigureAwait(false)
                    : await RunWorkerAsync<CircuitMemoryAndJoinResult>(
                        "--worker-memory",
                        circuits.ToString(CultureInfo.InvariantCulture),
                        rows.ToString(CultureInfo.InvariantCulture),
                        userRowsPerCircuit.ToString(CultureInfo.InvariantCulture),
                        allowFullTableDownstreamAllCircuits.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                memoryResults.Add(res);
            }
        }

        PrintMemoryAndJoinTables(memoryResults);

        // 3. Incremental batch fan-out matrix.
        var fanOutResults = new List<BatchFanOutResult>(circuitCounts.Length * rowCounts.Length);
        foreach (var rows in rowCounts)
        {
            foreach (var circuits in circuitCounts)
            {
                var allowFullTableDownstreamAllCircuits = forceUnselective500x100k
                    || ((long)circuits * rows < 50_000_000L)
                    || (totalRamBytes >= minRamFor500x100kUnselective);
                Console.Error.WriteLine($"[bench] Running incremental batch fan-out cell: N={circuits}, R={rows:N0} (unselectiveAll={allowFullTableDownstreamAllCircuits})...");
                var res = inProc
                    ? await CircuitSimulationBenchmark.RunIncrementalBatchFanOutAsync(circuits, rows, allowFullTableDownstreamAllCircuits).ConfigureAwait(false)
                    : await RunWorkerAsync<BatchFanOutResult>(
                        "--worker-fanout",
                        circuits.ToString(CultureInfo.InvariantCulture),
                        rows.ToString(CultureInfo.InvariantCulture),
                        allowFullTableDownstreamAllCircuits.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                fanOutResults.Add(res);
            }
        }

        PrintFanOutTables(fanOutResults, memoryResults);
        return 0;
    }

    private static async Task<T> RunWorkerAsync<T>(params string[] workerArgs)
    {
        var exePath = Environment.ProcessPath ?? throw new InvalidOperationException("Environment.ProcessPath is unavailable.");
        var psi = new ProcessStartInfo(exePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        // If invoked via `dotnet LiveSet.Benchmarks.dll`, forward the entry assembly path as first argument.
        if (Path.GetFileNameWithoutExtension(exePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entryDll = typeof(Program).Assembly.Location;
            psi.ArgumentList.Add(entryDll);
        }

        foreach (var arg in workerArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start worker benchmark process.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync().ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Worker {string.Join(' ', workerArgs)} exited with code {proc.ExitCode}:\n{stderr}\n{stdout}");
        }

        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith(JsonPrefix, StringComparison.Ordinal))
            {
                var json = line[JsonPrefix.Length..];
                return JsonSerializer.Deserialize<T>(json)
                    ?? throw new InvalidOperationException("Worker returned null JSON payload.");
            }
        }

        throw new InvalidOperationException($"Worker output contained no JSON payload:\n{stdout}\n{stderr}");
    }

    private static void PrintMicroTable(IReadOnlyList<MicroDecompositionResult> results)
    {
        Console.WriteLine("## 1. Internal `LiveTable<TRow, Guid>` Collection Decomposition vs `ImmutableDictionary`");
        Console.WriteLine();
        if (results.Count == 1)
        {
            var r = results[0];
            Console.WriteLine($"| Metric | {r.RowCount:N0} rows |");
            Console.WriteLine("|---|---:|");
            Console.WriteLine($"| Shared row objects payload (1x) | {BenchmarkHelpers.FormatBytes(r.RowPayloadTotalBytes)} ({r.RowPayloadBytesPerRow:F0} B/row) |");
            Console.WriteLine($"| `Attachment.Rows` (`Dictionary<Guid, TRow>`) per circuit | {BenchmarkHelpers.FormatBytes(r.AttachmentDictionaryBytesPerCopy)} |");
            Console.WriteLine($"| `_rows` (`SourceCache<TRow, Guid>`) per circuit | {BenchmarkHelpers.FormatBytes(r.RowsSourceCacheBytesPerCopy)} |");
            Console.WriteLine($"| `_items` (`SourceCache<LiveItem<TRow>, Guid>`) per circuit | {BenchmarkHelpers.FormatBytes(r.ItemsSourceCacheBytesPerCopy)} |");
            Console.WriteLine($"| Sum of 3 `LiveTable` caches per circuit | {BenchmarkHelpers.FormatBytes(r.SumThreeStructuresBytesPerCopy)} |");
            Console.WriteLine($"| `Attachment.Rows` share of `LiveTable` | {(100.0 * r.AttachmentDictionaryBytesPerCopy / r.SumThreeStructuresBytesPerCopy):F1}% |");
            Console.WriteLine($"| `ImmutableDictionary<Guid, TRow>` (1x shared snapshot) | {BenchmarkHelpers.FormatBytes(r.ImmutableDictionarySingleCopyBytes)} |");
            Console.WriteLine();
            return;
        }

        Console.WriteLine("| Metric | 10,000 rows | 100,000 rows |");
        Console.WriteLine("|---|---:|---:|");

        var r10 = results[0];
        var r100 = results[1];
        Console.WriteLine(FormattableString.Invariant($"| Shared row objects payload (1x across all circuits) | {BenchmarkHelpers.FormatBytes(r10.RowPayloadTotalBytes)} ({r10.RowPayloadBytesPerRow:F0} B/row) | {BenchmarkHelpers.FormatBytes(r100.RowPayloadTotalBytes)} ({r100.RowPayloadBytesPerRow:F0} B/row) |"));
        Console.WriteLine(FormattableString.Invariant($"| `Attachment.Rows` (`Dictionary<Guid, TRow>`) per circuit | {BenchmarkHelpers.FormatBytes(r10.AttachmentDictionaryBytesPerCopy)} ({r10.AttachmentDictionaryBytesPerCopy / r10.RowCount:F1} B/row) | {BenchmarkHelpers.FormatBytes(r100.AttachmentDictionaryBytesPerCopy)} ({r100.AttachmentDictionaryBytesPerCopy / r100.RowCount:F1} B/row) |"));
        Console.WriteLine(FormattableString.Invariant($"| `_rows` (`SourceCache<TRow, Guid>`) per circuit | {BenchmarkHelpers.FormatBytes(r10.RowsSourceCacheBytesPerCopy)} ({r10.RowsSourceCacheBytesPerCopy / r10.RowCount:F1} B/row) | {BenchmarkHelpers.FormatBytes(r100.RowsSourceCacheBytesPerCopy)} ({r100.RowsSourceCacheBytesPerCopy / r100.RowCount:F1} B/row) |"));
        Console.WriteLine(FormattableString.Invariant($"| `_items` (`SourceCache<LiveItem<TRow>, Guid>`) per circuit | {BenchmarkHelpers.FormatBytes(r10.ItemsSourceCacheBytesPerCopy)} ({r10.ItemsSourceCacheBytesPerCopy / r10.RowCount:F1} B/row) | {BenchmarkHelpers.FormatBytes(r100.ItemsSourceCacheBytesPerCopy)} ({r100.ItemsSourceCacheBytesPerCopy / r100.RowCount:F1} B/row) |"));
        Console.WriteLine(FormattableString.Invariant($"| **Sum of 3 `LiveTable` structures per circuit** | **{BenchmarkHelpers.FormatBytes(r10.SumThreeStructuresBytesPerCopy)}** | **{BenchmarkHelpers.FormatBytes(r100.SumThreeStructuresBytesPerCopy)}** |"));
        Console.WriteLine(FormattableString.Invariant($"| `Attachment.Rows` share of `LiveTable` | **{(100.0 * r10.AttachmentDictionaryBytesPerCopy / r10.SumThreeStructuresBytesPerCopy):F1}%** | **{(100.0 * r100.AttachmentDictionaryBytesPerCopy / r100.SumThreeStructuresBytesPerCopy):F1}%** |"));
        Console.WriteLine(FormattableString.Invariant($"| `_items` cache share of `LiveTable` | {(100.0 * r10.ItemsSourceCacheBytesPerCopy / r10.SumThreeStructuresBytesPerCopy):F1}% | {(100.0 * r100.ItemsSourceCacheBytesPerCopy / r100.SumThreeStructuresBytesPerCopy):F1}% |"));
        Console.WriteLine(FormattableString.Invariant($"| `ImmutableDictionary<Guid, TRow>` (1x shared snapshot) | {BenchmarkHelpers.FormatBytes(r10.ImmutableDictionarySingleCopyBytes)} ({r10.ImmutableDictionarySingleCopyBytes / r10.RowCount:F1} B/row) | {BenchmarkHelpers.FormatBytes(r100.ImmutableDictionarySingleCopyBytes)} ({r100.ImmutableDictionarySingleCopyBytes / r100.RowCount:F1} B/row) |"));
        Console.WriteLine(FormattableString.Invariant($"| Initial build (`Dictionary` vs `ImmutableDictionary`) | {r10.DictionaryBuildMs:F2} ms ({BenchmarkHelpers.FormatBytes(r10.DictionaryBuildAllocBytes)}) vs {r10.ImmutableBuildMs:F2} ms ({BenchmarkHelpers.FormatBytes(r10.ImmutableBuildAllocBytes)}) | {r100.DictionaryBuildMs:F2} ms ({BenchmarkHelpers.FormatBytes(r100.DictionaryBuildAllocBytes)}) vs {r100.ImmutableBuildMs:F2} ms ({BenchmarkHelpers.FormatBytes(r100.ImmutableBuildAllocBytes)}) |"));
        Console.WriteLine(FormattableString.Invariant($"| 1-row upsert (`Dictionary` vs `ImmutableDictionary.SetItem`) | {r10.DictionarySet1Us:F2} µs ({r10.DictionarySet1AllocBytes:F0} B) vs {r10.ImmutableSet1Us:F2} µs ({BenchmarkHelpers.FormatBytes(r10.ImmutableSet1AllocBytes)}) | {r100.DictionarySet1Us:F2} µs ({r100.DictionarySet1AllocBytes:F0} B) vs {r100.ImmutableSet1Us:F2} µs ({BenchmarkHelpers.FormatBytes(r100.ImmutableSet1AllocBytes)}) |"));
        Console.WriteLine(FormattableString.Invariant($"| 50-row upsert (`Dictionary` vs `ImmutableDictionary.SetItems`) | {r10.DictionarySet50Us:F2} µs ({r10.DictionarySet50AllocBytes:F0} B) vs {r10.ImmutableSet50Us:F2} µs ({BenchmarkHelpers.FormatBytes(r10.ImmutableSet50AllocBytes)}) | {r100.DictionarySet50Us:F2} µs ({r100.DictionarySet50AllocBytes:F0} B) vs {r100.ImmutableSet50Us:F2} µs ({BenchmarkHelpers.FormatBytes(r100.ImmutableSet50AllocBytes)}) |"));
        Console.WriteLine(FormattableString.Invariant($"| 1,000-key `TryGetValue` (`Dictionary` vs `ImmutableDictionary`) | {r10.DictionaryLookup1000Us:F1} µs vs {r10.ImmutableLookup1000Us:F1} µs ({r10.ImmutableLookup1000Us / Math.Max(0.01, r10.DictionaryLookup1000Us):F1}x) | {r100.DictionaryLookup1000Us:F1} µs vs {r100.ImmutableLookup1000Us:F1} µs ({r100.ImmutableLookup1000Us / Math.Max(0.01, r100.DictionaryLookup1000Us):F1}x) |"));
        Console.WriteLine();
    }

    private static void PrintMemoryAndJoinTables(IReadOnlyList<CircuitMemoryAndJoinResult> results)
    {
        Console.WriteLine("## 2. Staged Per-Circuit Managed Memory Breakdown (`.Fetch().Public()` + Per-User `.Fetch()`)");
        Console.WriteLine();
        Console.WriteLine("| Scenario (`N` circuits × `R` public rows) | Shared Upstream (1x) | Per-Circuit `LiveTable` Attached | + Selective Static Query (~50 rows) | + Selective `ReactiveVar` Query (~50 rows) | + Unselective Query (~90% rows) | + Unselective `limit: 50` | + Per-User Table (200 rows) | Total Heap (`N` circuits, Selective + User) | Total Heap (`N` circuits, Unselective + User) |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");

        var footnotes = new List<string>();
        foreach (var r in results)
        {
            var borrowedCols = new List<string>();
            var donor = results.FirstOrDefault(x =>
                x.PublicRowCount == r.PublicRowCount
                && x.CircuitCount != r.CircuitCount
                && x.PerCircuitUnselectiveStaticQueryBytes > 0);

            string reactiveCol;
            if (r.PerCircuitSelectiveReactiveQueryBytes > 0)
            {
                reactiveCol = BenchmarkHelpers.FormatBytes(r.PerCircuitSelectiveReactiveQueryBytes);
            }
            else if (donor is { PerCircuitSelectiveReactiveQueryBytes: > 0 })
            {
                reactiveCol = $"{BenchmarkHelpers.FormatBytes(donor.PerCircuitSelectiveReactiveQueryBytes)}*";
                borrowedCols.Add("Selective `ReactiveVar` Query");
            }
            else
            {
                reactiveCol = "—";
            }

            double unselectivePerCircuit;
            string unselectiveCol;
            var unselectiveBorrowed = false;
            if (r.PerCircuitUnselectiveStaticQueryBytes > 0)
            {
                unselectivePerCircuit = r.PerCircuitUnselectiveStaticQueryBytes;
                unselectiveCol = BenchmarkHelpers.FormatBytes(unselectivePerCircuit);
            }
            else if (donor is { PerCircuitUnselectiveStaticQueryBytes: > 0 })
            {
                unselectivePerCircuit = donor.PerCircuitUnselectiveStaticQueryBytes;
                unselectiveCol = $"{BenchmarkHelpers.FormatBytes(unselectivePerCircuit)}*";
                unselectiveBorrowed = true;
                borrowedCols.Add("Unselective Query");
            }
            else
            {
                unselectivePerCircuit = 0;
                unselectiveCol = "—";
            }

            string limitCol;
            if (r.PerCircuitUnselectiveLimited50QueryBytes > 0)
            {
                limitCol = BenchmarkHelpers.FormatBytes(r.PerCircuitUnselectiveLimited50QueryBytes);
            }
            else if (donor is { PerCircuitUnselectiveLimited50QueryBytes: > 0 })
            {
                limitCol = $"{BenchmarkHelpers.FormatBytes(donor.PerCircuitUnselectiveLimited50QueryBytes)}*";
                borrowedCols.Add("Unselective `limit: 50`");
            }
            else
            {
                limitCol = "—";
            }

            var totalSelectiveHeap = r.SharedUpstreamTotalBytes + (r.CircuitCount * r.FullCircuitSelectivePlusUserBytes);
            string totalUnselCol;
            if (unselectivePerCircuit > 0)
            {
                var totalUnselectiveHeap = r.SharedUpstreamTotalBytes
                    + (r.CircuitCount * (r.PerCircuitLiveTableBytes + unselectivePerCircuit + r.PerCircuitPartitionedUserTableAndQueryBytes));
                totalUnselCol = unselectiveBorrowed
                    ? $"**{BenchmarkHelpers.FormatBytes(totalUnselectiveHeap)}***"
                    : $"**{BenchmarkHelpers.FormatBytes(totalUnselectiveHeap)}**";
                if (unselectiveBorrowed)
                {
                    borrowedCols.Add("Total Heap (Unselective + User)");
                }
            }
            else
            {
                totalUnselCol = "—";
            }

            if (borrowedCols.Count > 0 && donor is not null)
            {
                footnotes.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"For `{r.CircuitCount} × {r.PublicRowCount:N0}`, starred columns ({string.Join(", ", borrowedCols)}) borrow per-circuit downstream deltas measured in `{donor.CircuitCount} × {donor.PublicRowCount:N0}` on top of `{r.CircuitCount} × {r.PublicRowCount:N0}`'s directly measured `LiveTable` + `Selective` + `Per-User` heap (`{BenchmarkHelpers.FormatBytes(totalSelectiveHeap)}` live) because host physical RAM is `< 36 GiB`. Pass `--force-unselective-500x100k` on ≥36 GiB hosts to measure all {r.CircuitCount} full-table downstream caches simultaneously."));
            }

            Console.WriteLine(FormattableString.Invariant(
                $"| **{r.CircuitCount} × {r.PublicRowCount:N0}** | {BenchmarkHelpers.FormatBytes(r.SharedUpstreamTotalBytes)} | {BenchmarkHelpers.FormatBytes(r.PerCircuitLiveTableBytes)} | {BenchmarkHelpers.FormatBytes(r.PerCircuitSelectiveStaticQueryBytes)} | {reactiveCol} | {unselectiveCol} | {limitCol} | {BenchmarkHelpers.FormatBytes(r.PerCircuitPartitionedUserTableAndQueryBytes)} | **{BenchmarkHelpers.FormatBytes(totalSelectiveHeap)}** | {totalUnselCol} |"));
        }

        if (footnotes.Count > 0)
        {
            Console.WriteLine();
            foreach (var note in footnotes)
            {
                Console.WriteLine($"> `*` {note}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("## 3. Late-Circuit (`N + 1`) Join Latency & Allocations");
        Console.WriteLine();
        Console.WriteLine("| Scenario (`N` active → `N + 1` joins) | Selective (~50 rows) Median / P95 | Selective Join Allocations | Unselective (~90% rows) Median / P95 | Unselective Join Allocations |");
        Console.WriteLine("|---|---:|---:|---:|---:|");
        foreach (var r in results)
        {
            Console.WriteLine(FormattableString.Invariant(
                $"| **{r.CircuitCount} → {r.CircuitCount + 1}** ({r.PublicRowCount:N0} rows) | {r.LateJoinSelectiveMedianMs:F2} ms / {r.LateJoinSelectiveP95Ms:F2} ms | {BenchmarkHelpers.FormatBytes(r.LateJoinSelectiveAllocBytes)} | {r.LateJoinUnselectiveMedianMs:F2} ms / {r.LateJoinUnselectiveP95Ms:F2} ms | {BenchmarkHelpers.FormatBytes(r.LateJoinUnselectiveAllocBytes)} |"));
        }

        Console.WriteLine();
    }

    private static void PrintFanOutTables(
        IReadOnlyList<BatchFanOutResult> fanOutResults,
        IReadOnlyList<CircuitMemoryAndJoinResult> memoryResults)
    {
        Console.WriteLine("## 4. Incremental Batch Fan-Out CPU & Managed Allocations (`LiveSourceSharing.ByKey`)");
        Console.WriteLine();
        Console.WriteLine("| Scenario (`N` × `R`) | Pipeline Mode | Batch Size | Median CPU | P95 CPU | Total Batch Allocations | Per-Circuit Allocations |");
        Console.WriteLine("|---|---|---:|---:|---:|---:|---:|");

        foreach (var cell in fanOutResults)
        {
            foreach (var c in cell.Cases)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"| **{cell.CircuitCount} × {cell.PublicRowCount:N0}** | {c.Mode} | {c.BatchSize} upserts | {c.MedianMs:F2} ms | {c.P95Ms:F2} ms | {BenchmarkHelpers.FormatBytes(c.TotalAllocBytes)} | {BenchmarkHelpers.FormatBytes(c.PerCircuitAllocBytes)} |"));
            }

            var matchingMem = memoryResults.FirstOrDefault(m => m.CircuitCount == cell.CircuitCount && m.PublicRowCount == cell.PublicRowCount);
            if (matchingMem is not null)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"| **{cell.CircuitCount} × {cell.PublicRowCount:N0}** | `.Fetch().Public()` full-reset poll (`IsReset: true`, Selective) | 1 changed / {cell.PublicRowCount:N0} | {matchingMem.FetchResetPoll1ChangeMedianMs:F2} ms | — | {BenchmarkHelpers.FormatBytes(matchingMem.FetchResetPoll1ChangeAllocBytes)} | {BenchmarkHelpers.FormatBytes(matchingMem.FetchResetPoll1ChangeAllocBytes / cell.CircuitCount)} |"));
            }
        }

        Console.WriteLine();
    }
}
