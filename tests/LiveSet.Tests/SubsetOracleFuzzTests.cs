using System.Diagnostics;
using DynamicData;
using DynamicData.Binding;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit.Abstractions;

namespace LiveSet.Tests;

/// <summary>
/// Randomized differential oracle suite verifying that <see cref="LiveSyncMode.OnDemand"/> and
/// <see cref="LiveSyncMode.Progressive"/> produce the exact same materialized query results as an
/// <see cref="LiveSyncMode.Eager"/> reference table across random interleavings of subset loads,
/// deferred stale-while-revalidate reactive parameter switches, query mount/unmount ref-counting,
/// incremental upserts/deletes, resets, and optimistic mutations (fenced and rolled back).
/// </summary>
public sealed class SubsetOracleFuzzTests(ITestOutputHelper output)
{
    private const int SeedCount = 200;
    private const int StepsPerSeed = 120;
    private const int MaxKey = 10;
    private static readonly string[] Prefixes = ["", "al", "be", "ga", "de"];
    private static readonly string[] Words = ["alpha", "alpine", "beta", "berry", "gamma", "delta"];

    [Fact]
    public async Task Fuzz_OnDemandAndProgressive_MatchEagerOracle()
    {
        var sw = Stopwatch.StartNew();
        var stats = new Dictionary<string, int>();
        for (var seed = 1; seed <= SeedCount; seed++)
        {
            await RunSeedAsync(seed, stats);
        }

        output.WriteLine($"{SeedCount} seeds x {StepsPerSeed} steps in {sw.Elapsed.TotalSeconds:F2}s");
        output.WriteLine(string.Join(", ", stats.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}")));
        Assert.All(
            ["upsert", "delete", "reset", "reactive-switch", "defer-window", "mount", "unmount", "opt-complete", "opt-rollback", "progressive-handoff"],
            k => Assert.True(stats.GetValueOrDefault(k) > 0, $"Missing coverage for {k}"));
    }

    [Theory]
    [InlineData(52)]
    [InlineData(70)]
    [InlineData(1337)]
    public Task Fuzz_Replay(int seed) => RunSeedAsync(seed, []);

    private static async Task RunSeedAsync(int seed, Dictionary<string, int> stats)
    {
        var rng = new Random(seed);
        var log = new List<string>();
        var step = 0;

        void Count(string key) => stats[key] = stats.GetValueOrDefault(key) + 1;

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var eagerSrc = new InMemoryLiveSource<Todo, int>(t => t.Id, timeProvider: time);
        var onDemandSrc = new InMemoryLiveSource<Todo, int>(t => t.Id, timeProvider: time);
        var progSrc = new InMemoryLiveSource<Todo, int>(t => t.Id, timeProvider: time);

        // Shared mutation coordination across the 3 parallel worlds so every optimistic tx either succeeds via fence token or fails identically.
        var pendingTxs = new List<PendingMutation>();
        long nextToken = 1;

        // Half of seeds run without VisibleWhen so Offset+Limit push down to the server; half run with VisibleWhen.
        var useVisibleWhen = (seed % 2) == 1;

        ServiceProvider BuildWorld(InMemoryLiveSource<Todo, int> source, LiveSyncMode mode, int worldIndex)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(time);
            services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t =>
            {
                t.InMemory(source)
                    .OnInsert(ctx => EnqueueOrAwait(worldIndex, ctx.WaitForTxAsync))
                    .OnUpdate(ctx => EnqueueOrAwait(worldIndex, ctx.WaitForTxAsync))
                    .OnDelete(ctx => EnqueueOrAwait(worldIndex, ctx.WaitForTxAsync));

                if (useVisibleWhen)
                {
                    t.VisibleWhen((_, row) => !row.Secret);
                }

                if (mode == LiveSyncMode.OnDemand)
                {
                    t.OnDemand();
                }
                else if (mode == LiveSyncMode.Progressive)
                {
                    t.Progressive();
                }
            });
            return services.BuildServiceProvider();
        }

        PendingMutation? currentStaging = null;
        Task EnqueueOrAwait(int worldIndex, Func<long, CancellationToken, Task> waitForTx)
        {
            var mut = currentStaging!;
            return mut.AwaitWorldAsync(worldIndex, waitForTx);
        }

        Todo RandomRow(int id) => new(
            id,
            Words[rng.Next(Words.Length)],
            Done: rng.Next(2) == 0,
            ProjectId: rng.Next(4),
            Secret: rng.Next(6) == 0,
            Value: rng.Next(-5, 20));

        // Seed initial server dataset: Eager gets full synced Reset; OnDemand gets Reset; Progressive starts unsynced in store!
        var serverStore = new Dictionary<int, Todo>();
        for (var id = 1; id <= 6; id++)
        {
            serverStore[id] = RandomRow(id);
        }

        eagerSrc.Default.Reset(serverStore.Values, isSynced: true);
        onDemandSrc.Default.Reset(serverStore.Values, isSynced: true);
        // Progressive starts in Phase 1 (unsynced full stream, but subset store already has serverStore rows!)
        progSrc.Default.Reset(serverStore.Values, isSynced: false);
        var progressiveSynced = false;

        using var eagerSp = BuildWorld(eagerSrc, LiveSyncMode.Eager, 0);
        using var onDemandSp = BuildWorld(onDemandSrc, LiveSyncMode.OnDemand, 1);
        using var progSp = BuildWorld(progSrc, LiveSyncMode.Progressive, 2);

        using var eagerScope = eagerSp.CreateScope();
        using var onDemandScopeA = onDemandSp.CreateScope();
        using var onDemandScopeB = onDemandSp.CreateScope();
        using var progScope = progSp.CreateScope();

        var eagerTable = eagerScope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var onDemandTableA = onDemandScopeA.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var onDemandTableB = onDemandScopeB.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var progTable = progScope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        void SyncAllScopes()
        {
            using (((ILiveScopedTable)eagerTable).Scope.Enter())
            {
            }

            using (((ILiveScopedTable)onDemandTableA).Scope.Enter())
            {
            }

            using (((ILiveScopedTable)onDemandTableB).Scope.Enter())
            {
            }

            using (((ILiveScopedTable)progTable).Scope.Enter())
            {
            }
        }

        using var projectVar = new ReactiveVar<int>(1);
        using var prefixVar = new ReactiveVar<string>("a");
        using var minVar = new ReactiveVar<int>(0);
        using var parityVar = new ReactiveVar<int>(0);
        int[] allowedProjects = [0, 2];

        var activeSlots = new QuerySlot?[6];

        LiveStream<Todo, int> BuildQuery(ILiveTable<Todo, int> table, int kind) => kind switch
        {
            // 0: Exact equality + boolean shorthand + reactive var capture
            0 => table.Where(r => r.ProjectId == projectVar.Value && !r.Done),
            // 1: Explicit reactive overload + array Contains + parameter-only guard folding + OrdinalIgnoreCase StartsWith
            1 => table.Where(prefixVar, (r, p) => allowedProjects.Contains(r.ProjectId) && (string.IsNullOrEmpty(p) || r.Title.StartsWith(p, StringComparison.OrdinalIgnoreCase))),
            // 2: Untranslatable conjunct (&&) -> conservative broadening with client-side modulo filter
            2 => table.Where(r => r.Value >= minVar.Value && (r.Id % 2 == parityVar.Value)),
            // 3: De Morgan negation + untranslatable disjunct (||)
            3 => table.Where(r => !(r.Done && r.Title.Length > 5) || r.ProjectId == projectVar.Value),
            // 4: Ordered fluent query with pushed-down Offset + Limit windowing (relies on automatic primary-key tie-break for equal Value)!
            4 => table.Where(r => r.ProjectId == projectVar.Value).OrderByDescending(r => r.Value).Offset(1).Limit(2),
            // 5: Duplicate structurally-equal query on Scope B to stress cross-scope subset collapsing & late-joining snapshots!
            _ => table.Where(r => projectVar.Value == r.ProjectId && !r.Done),
        };

        void MountSlot(int slotIdx)
        {
            if (activeSlots[slotIdx] is not null)
            {
                return;
            }

            var odTable = slotIdx == 5 ? onDemandTableB : onDemandTableA;
            activeSlots[slotIdx] = new QuerySlot(
                slotIdx,
                BuildQuery(eagerTable, slotIdx),
                BuildQuery(odTable, slotIdx),
                BuildQuery(progTable, slotIdx));
            Count("mount");
        }

        void UnmountSlot(int slotIdx)
        {
            if (activeSlots[slotIdx] is { } existing)
            {
                existing.Dispose();
                activeSlots[slotIdx] = null;
                Count("unmount");
            }
        }

        // Start with 2 mounted queries.
        MountSlot(0);
        MountSlot(1);

        try
        {
            var deferred = false;
            for (step = 1; step <= StepsPerSeed; step++)
            {
                var roll = rng.Next(100);
                if (deferred && (roll < 35 || step == StepsPerSeed))
                {
                    onDemandSrc.Default.DeferSubsetLoads = false;
                    progSrc.Default.DeferSubsetLoads = false;
                    onDemandSrc.Default.CompleteDeferredSubsets();
                    progSrc.Default.CompleteDeferredSubsets();
                    deferred = false;
                    log.Add($"[{step}] CompleteDeferredSubsets");
                }
                else if (!deferred && roll < 10 && step < StepsPerSeed - 1)
                {
                    onDemandSrc.Default.DeferSubsetLoads = true;
                    progSrc.Default.DeferSubsetLoads = true;
                    deferred = true;
                    Count("defer-window");
                    log.Add($"[{step}] DeferSubsetLoads=true");
                }
                else if (roll < 32)
                {
                    // Upstream Upsert (1-2 rows)
                    var count = rng.Next(1, 3);
                    var batch = new List<Todo>(count);
                    for (var i = 0; i < count; i++)
                    {
                        var id = rng.Next(1, MaxKey + 1);
                        var row = RandomRow(id);
                        serverStore[id] = row;
                        batch.Add(row);
                    }

                    eagerSrc.Default.Upsert(batch);
                    onDemandSrc.Default.Upsert(batch);
                    progSrc.Default.Upsert(batch);
                    Count("upsert");
                    log.Add($"[{step}] Upsert [{string.Join(",", batch.Select(r => $"{r.Id}:p{r.ProjectId}:v{r.Value}:s{r.Secret}"))}]");
                }
                else if (roll < 44)
                {
                    // Upstream Delete
                    var id = rng.Next(1, MaxKey + 1);
                    serverStore.Remove(id);
                    eagerSrc.Default.Delete([id]);
                    onDemandSrc.Default.Delete([id]);
                    progSrc.Default.Delete([id]);
                    Count("delete");
                    log.Add($"[{step}] Delete {id}");
                }
                else if (roll < 52)
                {
                    // Progressive background full-sync handoff or full upstream Reset
                    if (!progressiveSynced)
                    {
                        progressiveSynced = true;
                        progSrc.Default.Reset(serverStore.Values, isSynced: true);
                        Count("progressive-handoff");
                        log.Add($"[{step}] Progressive full sync landed");
                    }
                    else
                    {
                        eagerSrc.Default.Reset(serverStore.Values, isSynced: true);
                        onDemandSrc.Default.Reset(serverStore.Values, isSynced: true);
                        progSrc.Default.Reset(serverStore.Values, isSynced: true);
                        Count("reset");
                        log.Add($"[{step}] Reset ({serverStore.Count} rows)");
                    }
                }
                else if (roll < 70)
                {
                    // Reactive parameter switch
                    switch (rng.Next(4))
                    {
                        case 0:
                            projectVar.Value = rng.Next(4);
                            log.Add($"[{step}] projectVar={projectVar.Value}");
                            break;
                        case 1:
                            prefixVar.Value = Prefixes[rng.Next(Prefixes.Length)];
                            log.Add($"[{step}] prefixVar='{prefixVar.Value}'");
                            break;
                        case 2:
                            minVar.Value = rng.Next(-5, 15);
                            log.Add($"[{step}] minVar={minVar.Value}");
                            break;
                        default:
                            parityVar.Value = rng.Next(2);
                            log.Add($"[{step}] parityVar={parityVar.Value}");
                            break;
                    }

                    Count("reactive-switch");
                }
                else if (roll < 82)
                {
                    // Mount or unmount a query slot
                    var idx = rng.Next(activeSlots.Length);
                    if (activeSlots[idx] is null)
                    {
                        MountSlot(idx);
                        log.Add($"[{step}] Mount slot {idx}");
                    }
                    else
                    {
                        UnmountSlot(idx);
                        log.Add($"[{step}] Unmount slot {idx}");
                    }
                }
                else if (roll < 92 && pendingTxs.Count < 4)
                {
                    SyncAllScopes();
                    // Start an optimistic mutation on a row currently visible in Scope A across all 3 tables (slots 0..4 are on Scope A; slot 5 is on Scope B).
                    var visibleInAll = activeSlots
                        .Take(5)
                        .Where(static s => s is not null)
                        .SelectMany(static s => s!.EagerItems.Select(static r => r.Id)
                            .Intersect(s.OnDemandItems.Select(static r => r.Id))
                            .Intersect(s.ProgressiveItems.Select(static r => r.Id)))
                        .Distinct()
                        .ToList();

                    if (visibleInAll.Count > 0 && rng.Next(3) != 0)
                    {
                        var key = visibleInAll[rng.Next(visibleInAll.Count)];
                        // Confirm OnDemand Scope A and Progressive also currently have this visible row (true whenever !deferred).
                        if (!deferred)
                        {
                            var token = nextToken++;
                            if (rng.Next(2) == 0)
                            {
                                var newVal = rng.Next(-5, 25);
                                var mut = new PendingMutation(token, key, isDelete: false, updatedValue: newVal);
                                currentStaging = mut;
                                mut.RecordTx(eagerTable.Update(key, r => r with { Value = newVal }));
                                mut.RecordTx(onDemandTableA.Update(key, r => r with { Value = newVal }));
                                mut.RecordTx(progTable.Update(key, r => r with { Value = newVal }));
                                currentStaging = null;
                                pendingTxs.Add(mut);
                                log.Add($"[{step}] OptUpdate key={key} val={newVal} tok={token}");
                            }
                            else
                            {
                                var mut = new PendingMutation(token, key, isDelete: true, updatedValue: 0);
                                currentStaging = mut;
                                mut.RecordTx(eagerTable.Delete(key));
                                mut.RecordTx(onDemandTableA.Delete(key));
                                mut.RecordTx(progTable.Delete(key));
                                currentStaging = null;
                                pendingTxs.Add(mut);
                                log.Add($"[{step}] OptDelete key={key} tok={token}");
                            }
                        }
                    }
                    else if (!deferred)
                    {
                        // Find an unused key across serverStore and pendingTxs
                        var usedKeys = serverStore.Keys.Concat(pendingTxs.Select(static p => p.Key)).ToHashSet();
                        var freeKey = Enumerable.Range(1, MaxKey + 6).FirstOrDefault(k => !usedKeys.Contains(k));
                        if (freeKey > 0)
                        {
                            var row = RandomRow(freeKey) with { Secret = false };
                            var token = nextToken++;
                            var mut = new PendingMutation(token, freeKey, isDelete: false, updatedValue: row.Value, insertedRow: row);
                            currentStaging = mut;
                            mut.RecordTx(eagerTable.Insert(row));
                            mut.RecordTx(onDemandTableA.Insert(row));
                            mut.RecordTx(progTable.Insert(row));
                            currentStaging = null;
                            pendingTxs.Add(mut);
                            log.Add($"[{step}] OptInsert key={freeKey} p={row.ProjectId} tok={token}");
                        }
                    }
                }
                else if (pendingTxs.Count > 0)
                {
                    // Settle one pending optimistic mutation (70% succeed with server echo + token, 30% fail & roll back)
                    var pickIdx = rng.Next(pendingTxs.Count);
                    var mut = pendingTxs[pickIdx];
                    pendingTxs.RemoveAt(pickIdx);

                    if (rng.Next(10) < 7)
                    {
                        if (mut.IsDelete)
                        {
                            serverStore.Remove(mut.Key);
                            eagerSrc.Default.Push(new SyncBatch<Todo, int>([], [mut.Key], IsReset: false, IsSynced: true), mut.Token);
                            onDemandSrc.Default.Push(new SyncBatch<Todo, int>([], [mut.Key], IsReset: false, IsSynced: true), mut.Token);
                            progSrc.Default.Push(new SyncBatch<Todo, int>([], [mut.Key], IsReset: false, IsSynced: progressiveSynced), mut.Token);
                        }
                        else if (mut.InsertedRow is { } ins)
                        {
                            serverStore[mut.Key] = ins;
                            eagerSrc.Default.Upsert([ins], mut.Token);
                            onDemandSrc.Default.Upsert([ins], mut.Token);
                            progSrc.Default.Push(new SyncBatch<Todo, int>([ins], [], IsReset: false, IsSynced: progressiveSynced), mut.Token);
                        }
                        else if (serverStore.TryGetValue(mut.Key, out var cur))
                        {
                            var next = cur with { Value = mut.UpdatedValue };
                            serverStore[mut.Key] = next;
                            eagerSrc.Default.Upsert([next], mut.Token);
                            onDemandSrc.Default.Upsert([next], mut.Token);
                            progSrc.Default.Push(new SyncBatch<Todo, int>([next], [], IsReset: false, IsSynced: progressiveSynced), mut.Token);
                        }
                        else
                        {
                            eagerSrc.Default.CompleteTx(mut.Token);
                            onDemandSrc.Default.CompleteTx(mut.Token);
                            progSrc.Default.CompleteTx(mut.Token);
                        }

                        mut.ReleaseGateToFence();
                        await mut.WaitAllSettledAsync();
                        SyncAllScopes();
                        Count("opt-complete");
                        log.Add($"[{step}] SettleTx COMPLETE tok={mut.Token}");
                    }
                    else
                    {
                        mut.FailAll(new InvalidOperationException("Simulated server rejection"));
                        await mut.WaitAllSettledAsync();
                        SyncAllScopes();
                        Count("opt-rollback");
                        log.Add($"[{step}] SettleTx ROLLBACK tok={mut.Token}");
                    }
                }

                // Whenever subset loads are not artificially deferred, EVERY active query on OnDemand and Progressive
                // must match the Eager oracle identically! (Exclude slot 5 on Scope B only when Scope A has pending local optimistic txs,
                // because optimistic mutations were applied to Scope A, not Scope B!)
                if (!deferred)
                {
                    SyncAllScopes();
                    var hasLocalPending = pendingTxs.Count > 0;
                    for (var i = 0; i < activeSlots.Length; i++)
                    {
                        if (activeSlots[i] is not { } slot)
                        {
                            continue;
                        }

                        var expected = slot.EagerItems;
                        if (i != 5 || !hasLocalPending)
                        {
                            var actualOnDemand = slot.OnDemandItems;
                            Assert.Equal(expected, actualOnDemand);
                        }

                        var actualProg = slot.ProgressiveItems;
                        Assert.Equal(expected, actualProg);
                    }
                }
            }

            // Drain any remaining deferred loads and pending optimistic mutations, then unmount all queries and verify zero leaked rows/handles!
            if (deferred)
            {
                onDemandSrc.Default.DeferSubsetLoads = false;
                progSrc.Default.DeferSubsetLoads = false;
                onDemandSrc.Default.CompleteDeferredSubsets();
                progSrc.Default.CompleteDeferredSubsets();
            }

            foreach (var mut in pendingTxs)
            {
                mut.FailAll(new InvalidOperationException("End-of-run cleanup"));
                await mut.WaitAllSettledAsync();
            }

            pendingTxs.Clear();
            SyncAllScopes();

            for (var i = 0; i < activeSlots.Length; i++)
            {
                if (activeSlots[i] is { } slot)
                {
                    Assert.Equal(slot.EagerItems, slot.OnDemandItems);
                    Assert.Equal(slot.EagerItems, slot.ProgressiveItems);
                    UnmountSlot(i);
                }
            }

            using var rawOnDemandA = onDemandTableA.Connect().AsObservableCache();
            using var rawOnDemandB = onDemandTableB.Connect().AsObservableCache();
            Assert.Empty(rawOnDemandA.Items);
            Assert.Empty(rawOnDemandB.Items);
            Assert.True(SpinWait.SpinUntil(() => onDemandSrc.Default.ActiveSubsets.Count == 0, TimeSpan.FromSeconds(30)));
            Assert.Empty(onDemandSrc.Default.ActiveSubsets);
        }
        catch (Exception ex)
        {
            throw new Xunit.Sdk.XunitException(
                $"SubsetOracleFuzz seed {seed} failed at step {step} (replay with Fuzz_Replay({seed})).\nRecent ops:\n  {string.Join("\n  ", log.TakeLast(25))}\n{ex}");
        }
        finally
        {
            for (var i = 0; i < activeSlots.Length; i++)
            {
                activeSlots[i]?.Dispose();
            }
        }
    }

    private sealed class QuerySlot : IDisposable
    {
        private readonly bool _preserveStreamOrder;
        private readonly List<Todo>? _eagerBound;
        private readonly List<Todo>? _onDemandBound;
        private readonly List<Todo>? _progBound;
        private readonly IObservableCache<Todo, int>? _eagerCache;
        private readonly IObservableCache<Todo, int>? _onDemandCache;
        private readonly IObservableCache<Todo, int>? _progCache;
        private readonly IDisposable _d1;
        private readonly IDisposable _d2;
        private readonly IDisposable _d3;

        public QuerySlot(int slotIndex, LiveStream<Todo, int> eager, LiveStream<Todo, int> onDemand, LiveStream<Todo, int> progressive)
        {
            _preserveStreamOrder = slotIndex == 4 && eager.Order is not null;
            if (_preserveStreamOrder)
            {
                _eagerBound = [];
                _onDemandBound = [];
                _progBound = [];
                _d1 = eager.SortAndBind(_eagerBound, eager.Order!).Subscribe();
                _d2 = onDemand.SortAndBind(_onDemandBound, onDemand.Order!).Subscribe();
                _d3 = progressive.SortAndBind(_progBound, progressive.Order!).Subscribe();
            }
            else
            {
                _eagerCache = eager.AsObservableCache();
                _onDemandCache = onDemand.AsObservableCache();
                _progCache = progressive.AsObservableCache();
                _d1 = _eagerCache;
                _d2 = _onDemandCache;
                _d3 = _progCache;
            }
        }

        public IReadOnlyList<Todo> EagerItems =>
            _preserveStreamOrder ? [.. _eagerBound!] : [.. _eagerCache!.Items.OrderBy(static r => r.Id)];

        public IReadOnlyList<Todo> OnDemandItems =>
            _preserveStreamOrder ? [.. _onDemandBound!] : [.. _onDemandCache!.Items.OrderBy(static r => r.Id)];

        public IReadOnlyList<Todo> ProgressiveItems =>
            _preserveStreamOrder ? [.. _progBound!] : [.. _progCache!.Items.OrderBy(static r => r.Id)];

        public void Dispose()
        {
            _d1.Dispose();
            _d2.Dispose();
            _d3.Dispose();
        }
    }

    private sealed class PendingMutation(long token, int key, bool isDelete, int updatedValue, Todo? insertedRow = null)
    {
        private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<LiveTransaction> _txs = [];

        public long Token => token;

        public int Key => key;

        public bool IsDelete => isDelete;

        public int UpdatedValue => updatedValue;

        public Todo? InsertedRow => insertedRow;

        public void RecordTx(LiveTransaction tx) => _txs.Add(tx);

        public async Task AwaitWorldAsync(int _, Func<long, CancellationToken, Task> waitForTx)
        {
            var proceedToFence = await _gate.Task.ConfigureAwait(false);
            if (proceedToFence)
            {
                await waitForTx(token, CancellationToken.None).ConfigureAwait(false);
            }
        }

        public void ReleaseGateToFence() => _gate.TrySetResult(true);

        public void FailAll(Exception ex) => _gate.TrySetException(ex);

        public async Task WaitAllSettledAsync()
        {
            foreach (var tx in _txs)
            {
                try
                {
                    await tx.IsPersisted.ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
