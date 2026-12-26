# LiveSet.Benchmarks

Reproducible Release-mode memory, late-join, and batch fan-out benchmark suite for Blazor Server multi-circuit workloads ([Issue #427](https://github.com/vezaynk/landbridge/issues/427)).

## Running

Full suite (`N ∈ {100, 500}` concurrent Blazor Server DI circuits × `R ∈ {10,000, 100,000}` public rows + `200` partitioned per-user rows per circuit; each `(N, R)` cell executes in an isolated child process with Server GC and double forced LOH-compacting Gen2 collections):

```bash
dotnet run -c Release --project benchmarks/LiveSet.Benchmarks
```

Fast smoke run (`N = 20`, `R = 2,000`):

```bash
dotnet run -c Release --project benchmarks/LiveSet.Benchmarks -- --quick
```

Single isolated worker cell (or pass `--force-unselective-500x100k` on ≥36 GiB hosts to materialize all 500 simultaneous 90k-row unselective downstream caches in a single process):

```bash
dotnet run -c Release --project benchmarks/LiveSet.Benchmarks -- --worker-micro 100000
dotnet run -c Release --project benchmarks/LiveSet.Benchmarks -- --worker-memory 100 100000 200 true
dotnet run -c Release --project benchmarks/LiveSet.Benchmarks -- --worker-fanout 500 100000 false
```

## What It Measures

1. **Collection Decomposition** (what each structure costs; a table holds `_rows`, and `_items` only if its metadata is read. `Attachment.Rows` holds only the rows that differ from the ones shown):
   - Shared `PublicWorkItem` row payload (8-field record with `Guid` IDs, heap-allocated title/description strings, status enum, timestamp)
   - `Attachment.Rows` (`Dictionary<Guid, PublicWorkItem>`)
   - `LiveTable._rows` (`SourceCache<PublicWorkItem, Guid>`)
   - `LiveTable._items` (`SourceCache<LiveItem<PublicWorkItem>, Guid>`)
   - `ImmutableDictionary<Guid, PublicWorkItem>` (shared snapshot memory + build, 1-row `SetItem`, 50-row `SetItems`, and 1,000-key `TryGetValue` lookup comparison)
2. **Staged Per-Circuit Managed Memory**:
   - Shared upstream (`.Fetch(...).Public()` `FetchLiveSync` + `LiveSourceSharing.ByKey`)
   - Per-circuit `LiveTable` attached (`IsSyncedChanged` observer, 0 query pipelines)
   - Downstream `LiveBinder.LiveQuery` + materialized `.Items`:
     - Selective static `Where` (~50 rows, ordered)
     - Selective reactive `Where(ReactiveVar)` (~50 rows, ordered)
     - Unselective static `Where` (~90% of rows, ordered, unlimited vs `limit: 50`)
   - Per-user partitioned `.Fetch(...)` table (`200` rows/user via per-circuit `AuthenticationStateProvider`)
3. **Late-Circuit (`N + 1`) Join Latency & Allocations**:
   - Time and managed bytes allocated for circuit `N + 1` to create a DI scope, subscribe `LiveQuery`, replay the initial snapshot (`IsSynced == true`), and materialize `query.Items`.
4. **Batch Fan-Out CPU & Managed Allocations**:
   - Incremental `SyncBatch(IsReset: false)` (`1` and `50` upserted rows) fanned out via `LiveSourceSharing.ByKey` across all `100` and `500` circuits (verifying every scope's gate applied the batch), compared against `.Fetch().Public()` full-reset poll (`IsReset: true`).
