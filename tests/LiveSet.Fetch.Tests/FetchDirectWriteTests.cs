using System.Collections.Concurrent;
using System.Net.Http;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Claims;
using DynamicData;
using LiveSet;
using LiveSet.Fetch;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LiveSet.Fetch.Tests;

public sealed class FetchDirectWriteTests
{
    private sealed record Project(int Id, string Name, int Revision = 0);

    private sealed record Todo(int Id, string Title, int ProjectId = 1, bool Done = false, int ServerVersion = 0);

    [Fact]
    public async Task MutationHandlers_WithRefetchDisabled_ApplyDirectWritesWithSingleInitialFetch_ZeroFlicker_AndServerComputedFields()
    {
        var fetchCalls = 0;
        var serverVersion = 1;
        var serverStore = new Dictionary<int, Todo>
        {
            [1] = new(1, "existing", ProjectId: 1, Done: false, ServerVersion: 1),
            [2] = new(2, "to-delete", ProjectId: 1, Done: false, ServerVersion: 1),
        };

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(
                    async (_, _) =>
                    {
                        Interlocked.Increment(ref fetchCalls);
                        await Task.Yield();
                        lock (serverStore)
                        {
                            return serverStore.Values.OrderBy(r => r.Id).ToArray();
                        }
                    },
                    refetchAfterMutations: false)
                .OnInsert(async ctx =>
                {
                    await Task.Yield();
                    var input = ctx.Modified!;
                    var saved = input with
                    {
                        Title = input.Title.Trim(),
                        ServerVersion = Interlocked.Increment(ref serverVersion),
                    };
                    lock (serverStore)
                    {
                        serverStore[saved.Id] = saved;
                    }

                    ctx.WriteUpsert(saved);
                })
                .OnUpdate(async ctx =>
                {
                    await Task.Yield();
                    var input = ctx.Modified!;
                    var saved = input with
                    {
                        Title = input.Title.Trim(),
                        ServerVersion = Interlocked.Increment(ref serverVersion),
                    };
                    lock (serverStore)
                    {
                        serverStore[saved.Id] = saved;
                    }

                    ctx.WriteUpsert(saved);
                })
                .OnDelete(async ctx =>
                {
                    await Task.Yield();
                    lock (serverStore)
                    {
                        serverStore.Remove(ctx.Key);
                    }

                    ctx.WriteDelete(ctx.Key);
                })
                .OnBatch(async ctx =>
                {
                    await Task.Yield();
                    var savedRows = new List<Todo>();
                    var deletedIds = new List<int>();
                    lock (serverStore)
                    {
                        foreach (var m in ctx.Mutations)
                        {
                            if (m.Kind == LiveMutationKind.Delete)
                            {
                                serverStore.Remove(m.Key);
                                deletedIds.Add(m.Key);
                            }
                            else
                            {
                                var row = m.Modified!;
                                var saved = row with
                                {
                                    Title = row.Title.Trim(),
                                    ServerVersion = Interlocked.Increment(ref serverVersion),
                                };
                                serverStore[saved.Id] = saved;
                                savedRows.Add(saved);
                            }
                        }
                    }

                    ctx.WriteBatch(b =>
                    {
                        b.UpsertRange(savedRows);
                        b.DeleteRange(deletedIds);
                    });
                }));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        using var metaCache = table.ConnectWithMetadata().AsObservableCache();

        await WaitUntil(() => table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref fetchCalls));

        var rowEvents = new List<(ChangeReason Reason, int Key, Todo Current)>();
        var metaEvents = new List<(ChangeReason Reason, int Key, LiveItem<Todo> Current)>();
        using var recordRows = table.Connect().Skip(1).Subscribe(cs =>
        {
            foreach (var c in cs)
            {
                rowEvents.Add((c.Reason, c.Key, c.Current));
            }
        });
        using var recordMeta = table.ConnectWithMetadata().Skip(1).Subscribe(cs =>
        {
            foreach (var c in cs)
            {
                metaEvents.Add((c.Reason, c.Key, c.Current));
            }
        });

        // 1. Insert with server-normalized title and server-assigned version:
        //    Optimistic Add -> single Update to server row (never Remove + Add!).
        var insertTx = table.Insert(new Todo(3, "  created todo  "));
        Assert.True(metaCache.Lookup(3).Value.IsOptimistic);
        await insertTx.IsPersisted;

        Assert.Equal(1, Volatile.Read(ref fetchCalls));
        Assert.Equal(0, table.PendingCount);
        Assert.Equal("created todo", cache.Lookup(3).Value.Title);
        Assert.Equal(2, cache.Lookup(3).Value.ServerVersion);
        Assert.False(metaCache.Lookup(3).Value.IsOptimistic);
        Assert.Equal([ChangeReason.Add, ChangeReason.Update], rowEvents.Where(e => e.Key == 3).Select(e => e.Reason));

        rowEvents.Clear();
        metaEvents.Clear();

        // 2. Update where server returns exact same values as optimistic row (pre-assigned version matches):
        //    Optimistic Update -> 0 further Connect() events on handoff, and metadata flips IsOptimistic true -> false!
        var nextExpectedVersion = Volatile.Read(ref serverVersion) + 1;
        var exactUpdateTx = table.Update(1, r => r with { Done = true, ServerVersion = nextExpectedVersion });
        await exactUpdateTx.IsPersisted;

        Assert.Equal(1, Volatile.Read(ref fetchCalls));
        var onlyOptimisticRowUpdate = Assert.Single(rowEvents);
        Assert.Equal(ChangeReason.Update, onlyOptimisticRowUpdate.Reason);
        Assert.Equal(2, metaEvents.Count);
        Assert.True(metaEvents[0].Current.IsOptimistic);
        Assert.False(metaEvents[1].Current.IsOptimistic);

        // 3. Update where server trims whitespace and bumps ServerVersion:
        //    1 optimistic Update + 1 direct handoff Update to trimmed server row (zero revert to old title!).
        rowEvents.Clear();
        metaEvents.Clear();
        var serverNormalizedTx = table.Update(1, r => r with { Title = "  renamed  " });
        await serverNormalizedTx.IsPersisted;
        Assert.Equal(1, Volatile.Read(ref fetchCalls));
        Assert.Equal("renamed", cache.Lookup(1).Value.Title);
        Assert.Equal(4, cache.Lookup(1).Value.ServerVersion);
        Assert.All(rowEvents, e => Assert.NotEqual("existing", e.Current.Title));
        Assert.Equal(2, rowEvents.Count);

        // 4. Delete: optimistic Remove -> 0 further Connect() events on handoff!
        rowEvents.Clear();
        metaEvents.Clear();
        var deleteTx = table.Delete(2);
        await deleteTx.IsPersisted;

        Assert.Equal(1, Volatile.Read(ref fetchCalls));
        Assert.False(cache.Lookup(2).HasValue);
        var onlyDeleteEvent = Assert.Single(rowEvents);
        Assert.Equal(ChangeReason.Remove, onlyDeleteEvent.Reason);

        // 5. Batch (insert + update + delete): atomic handoff via OnBatch + ctx.WriteBatch with 0 extra fetches!
        var batchTx = table.Batch(b =>
        {
            b.Insert(new Todo(4, "  batched-new  "));
            b.Update(1, r => r with { Done = false });
            b.Delete(3);
        });
        await batchTx.IsPersisted;

        Assert.Equal(1, Volatile.Read(ref fetchCalls));
        Assert.Equal([1, 4], cache.Keys.Order());
        Assert.False(cache.Lookup(1).Value.Done);
        Assert.Equal("batched-new", cache.Lookup(4).Value.Title);
        Assert.True(cache.Lookup(4).Value.ServerVersion >= 5);
    }

    [Fact]
    public async Task MultiTableTransaction_FansOutNestedGraphQlResponseAcrossTables_WithZeroExtraFetches()
    {
        var projectFetches = 0;
        var todoFetches = 0;

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Project, int>(p => p.Id, t => t.Fetch(
                (_, _) =>
                {
                    Interlocked.Increment(ref projectFetches);
                    return Task.FromResult<IEnumerable<Project>>([new Project(1, "Alpha", Revision: 1)]);
                },
                refetchAfterMutations: false))
            .AddTable<Todo, int>(r => r.Id, t => t.Fetch(
                (_, _) =>
                {
                    Interlocked.Increment(ref todoFetches);
                    return Task.FromResult<IEnumerable<Todo>>(
                    [
                        new Todo(10, "ship v1", ProjectId: 1, Done: false, ServerVersion: 1),
                        new Todo(11, "obsolete", ProjectId: 1, Done: false, ServerVersion: 1),
                    ]);
                },
                refetchAfterMutations: false));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var joined = todos
            .LeftJoin(projects, t => t.ProjectId, (todo, project) => (todo.Id, todo.Title, todo.Done, todo.ServerVersion, ProjectName: project?.Name, ProjectRev: project?.Revision ?? 0))
            .AsObservableCache();

        await WaitUntil(() => projects.IsSynced && todos.IsSynced && joined.Count == 2);
        Assert.Equal(1, Volatile.Read(ref projectFetches));
        Assert.Equal(1, Volatile.Read(ref todoFetches));

        var tx = transactions.Execute(
            mutate =>
            {
                mutate.Update(projects, 1, p => p with { Name = "Alpha 2.0" });
                mutate.Update(todos, 10, t => t with { Done = true });
                mutate.Delete(todos, 11);
                mutate.Insert(todos, new Todo(12, "write release notes", ProjectId: 1));
            },
            async ctx =>
            {
                await Task.Yield();

                // Simulate a nested GraphQL mutation payload returning the updated Project,
                // the saved Todos (with server versions), deleted Todo IDs, and an audit Todo created server-side.
                var gqlProject = new Project(1, "Alpha 2.0", Revision: 2);
                Todo[] gqlTodos =
                [
                    new(10, "ship v1", ProjectId: 1, Done: true, ServerVersion: 2),
                    new(12, "write release notes", ProjectId: 1, Done: false, ServerVersion: 1),
                    new(13, "server-created audit item", ProjectId: 1, Done: true, ServerVersion: 1),
                ];

                ctx.WriteUpsert(projects, gqlProject);
                ctx.WriteBatch(todos, b =>
                {
                    b.UpsertRange(gqlTodos);
                    b.Delete(11);
                });
            });

        await tx.IsPersisted;

        Assert.Equal(LiveTransactionState.Completed, tx.State);
        Assert.Equal(0, projects.PendingCount);
        Assert.Equal(0, todos.PendingCount);
        Assert.Equal(1, Volatile.Read(ref projectFetches));
        Assert.Equal(1, Volatile.Read(ref todoFetches));

        Assert.Equal([10, 12, 13], joined.Keys.Order());
        Assert.All(joined.Items, item =>
        {
            Assert.Equal("Alpha 2.0", item.ProjectName);
            Assert.Equal(2, item.ProjectRev);
        });
        Assert.Equal(2, joined.Lookup(10).Value.ServerVersion);
        Assert.True(joined.Lookup(10).Value.Done);
        Assert.Equal("server-created audit item", joined.Lookup(13).Value.Title);
    }

    [Fact]
    public async Task StaleInFlightPoll_StartedBeforeWriteUpsertAndWriteDelete_DoesNotRevertDirectWrites_WhileSubsequentPollSupersedesThem()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var stalePollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStalePoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchCall = 0;
        Todo[] serverSnapshot =
        [
            new(1, "v1-one"),
            new(2, "v1-two"),
        ];

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(
                async (_, _) =>
                {
                    var call = Interlocked.Increment(ref fetchCall);
                    if (call == 2)
                    {
                        var capturedStale = serverSnapshot.ToArray();
                        stalePollStarted.TrySetResult();
                        await releaseStalePoll.Task;
                        return capturedStale;
                    }

                    await Task.Yield();
                    return serverSnapshot.ToArray();
                },
                o => o.PollEvery(TimeSpan.FromSeconds(10))));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        await WaitUntil(() => table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref fetchCall));

        // Start poll #2 so it captures the stale snapshot [v1-one, v1-two] and pauses in flight.
        time.Advance(TimeSpan.FromSeconds(10));
        await Within(stalePollStarted.Task);

        // Apply direct writes while poll #2 (pollStart < writeSeq) is in flight:
        // - Upsert existing key 1 -> "v2-direct"
        // - Delete existing key 2
        // - Upsert brand-new key 3 -> "v2-inserted"
        table.WriteUpsert(new Todo(1, "v2-direct"));
        table.WriteDelete(2);
        table.WriteUpsert(new Todo(3, "v2-inserted"));

        Assert.Equal([1, 3], cache.Keys.Order());
        Assert.Equal("v2-direct", cache.Lookup(1).Value.Title);
        Assert.Equal("v2-inserted", cache.Lookup(3).Value.Title);

        var changesDuringStaleLanding = new List<IChangeSet<Todo, int>>();
        using var watchStale = table.Connect().Skip(1).Subscribe(changesDuringStaleLanding.Add);

        // Release stale poll #2: none of the direct writes may regress!
        releaseStalePoll.SetResult();
        await Task.Delay(40);

        Assert.Equal(2, Volatile.Read(ref fetchCall));
        Assert.Empty(changesDuringStaleLanding);
        Assert.Equal([1, 3], cache.Keys.Order());
        Assert.Equal("v2-direct", cache.Lookup(1).Value.Title);
        Assert.False(cache.Lookup(2).HasValue);
        Assert.Equal("v2-inserted", cache.Lookup(3).Value.Title);

        // Now update server state and advance to poll #3 (pollStart > writeSeq):
        // Poll #3 supersedes and prunes all per-key direct-write stamps.
        serverSnapshot =
        [
            new(1, "v3-from-poll"),
            new(2, "v3-restored-on-server"),
        ];
        time.Advance(TimeSpan.FromSeconds(10));

        await WaitUntil(() =>
            Volatile.Read(ref fetchCall) == 3
            && cache.Lookup(1).HasValue
            && cache.Lookup(1).Value.Title == "v3-from-poll"
            && cache.Lookup(2).HasValue
            && !cache.Lookup(3).HasValue);

        Assert.Equal([1, 2], cache.Keys.Order());
        Assert.Equal("v3-restored-on-server", cache.Lookup(2).Value.Title);
    }

    [Fact]
    public async Task DirectWrites_DuringInitialInFlightPull_AreVisibleImmediately_AndPreservedWhenInitialSnapshotLands()
    {
        var initialFetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialFetchGate = new TaskCompletionSource<IEnumerable<Todo>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch((_, _) =>
                {
                    initialFetchStarted.TrySetResult();
                    return initialFetchGate.Task;
                })
                .Public());

        await using var root = services.BuildServiceProvider();
        using var scopeA = root.CreateScope();
        var tableA = scopeA.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cacheA = tableA.Connect().AsObservableCache();

        await Within(initialFetchStarted.Task);
        Assert.False(tableA.IsSynced);

        // Direct writes arrive while the initial pull is still in flight!
        tableA.WriteBatch(b =>
        {
            b.Upsert(new Todo(1, "direct-v2"));
            b.Upsert(new Todo(99, "direct-only"));
            b.Delete(2);
        });

        // Visible immediately in scope A while IsSynced is still false.
        Assert.False(tableA.IsSynced);
        Assert.Equal([1, 99], cacheA.Keys.Order());
        Assert.Equal("direct-v2", cacheA.Lookup(1).Value.Title);

        // A second scope joining while initial pull is still in flight also sees the pre-sync direct upserts.
        using var scopeB = root.CreateScope();
        var tableB = scopeB.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cacheB = tableB.Connect().AsObservableCache();
        await WaitUntil(() => cacheB.Count == 2);
        Assert.Equal([1, 99], cacheB.Keys.Order());

        // Complete the initial pull with stale key 1, deleted key 2, and untouched key 3.
        initialFetchGate.SetResult(
        [
            new Todo(1, "stale-initial-v1"),
            new Todo(2, "deleted-before-landing"),
            new Todo(3, "initial-untouched"),
        ]);

        await WaitUntil(() => tableA.IsSynced && tableB.IsSynced);

        Assert.Equal([1, 3, 99], cacheA.Keys.Order());
        Assert.Equal("direct-v2", cacheA.Lookup(1).Value.Title);
        Assert.False(cacheA.Lookup(2).HasValue);
        Assert.Equal("initial-untouched", cacheA.Lookup(3).Value.Title);
        Assert.Equal("direct-only", cacheA.Lookup(99).Value.Title);

        Assert.Equal([1, 3, 99], cacheB.Keys.Order());
        Assert.Equal("direct-v2", cacheB.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task SharedPartition_PropagatesDirectWritesToSiblingAndLateJoiningCircuits_WithoutTouchingOtherPartitions()
    {
        var fetchCalls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var services = new ServiceCollection();
        services.AddScoped<CircuitUser>();
        services.AddScoped<ILiveUser>(sp => sp.GetRequiredService<CircuitUser>());
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(
                (request, _) =>
                {
                    var uid = request.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anon";
                    fetchCalls.AddOrUpdate(uid, 1, static (_, c) => c + 1);
                    return Task.FromResult<IEnumerable<Todo>>([new Todo(1, $"initial-{uid}"), new Todo(2, $"remove-{uid}")]);
                }));

        await using var provider = services.BuildServiceProvider();
        using var ada1 = Open(provider, "ada");
        using var ada2 = Open(provider, "ada");
        using var grace = Open(provider, "grace");

        using var ada1Cache = ada1.Table.Connect().AsObservableCache();
        using var ada2Cache = ada2.Table.Connect().AsObservableCache();
        using var graceCache = grace.Table.Connect().AsObservableCache();

        await WaitUntil(() => ada1.Table.IsSynced && ada2.Table.IsSynced && grace.Table.IsSynced);
        Assert.Equal(1, fetchCalls["ada"]);
        Assert.Equal(1, fetchCalls["grace"]);

        // Direct write on ada1 updates ada2 immediately with 0 network pulls, and leaves grace untouched.
        ada1.Table.WriteBatch(b =>
        {
            b.Upsert(new Todo(1, "patched-for-ada"));
            b.Upsert(new Todo(3, "added-for-ada"));
            b.Delete(2);
        });

        await WaitUntil(() =>
            ada2Cache.Lookup(1).HasValue
            && ada2Cache.Lookup(1).Value.Title == "patched-for-ada"
            && ada2Cache.Lookup(3).HasValue
            && !ada2Cache.Lookup(2).HasValue);

        Assert.Equal([1, 3], ada1Cache.Keys.Order());
        Assert.Equal([1, 3], ada2Cache.Keys.Order());

        // Grace's partition is completely unaffected.
        Assert.Equal([1, 2], graceCache.Keys.Order());
        Assert.Equal("initial-grace", graceCache.Lookup(1).Value.Title);
        Assert.Equal("remove-grace", graceCache.Lookup(2).Value.Title);

        // Late-joining circuit ada3 replays the patched snapshot with 0 extra network pulls!
        using var ada3 = Open(provider, "ada");
        using var ada3Cache = ada3.Table.Connect().AsObservableCache();
        await WaitUntil(() => ada3.Table.IsSynced);

        Assert.Equal(1, fetchCalls["ada"]);
        Assert.Equal([1, 3], ada3Cache.Keys.Order());
        Assert.Equal("patched-for-ada", ada3Cache.Lookup(1).Value.Title);
        Assert.Equal("added-for-ada", ada3Cache.Lookup(3).Value.Title);

        // CreateSeed() also reflects the patched snapshot.
        var seed = ((ILiveTableSeeding<Todo>)ada3.Table).CreateSeed();
        Assert.NotNull(seed);
        Assert.Equal([1, 3], seed!.Rows.Select(r => r.Row.Id).Order());
    }

    [Fact]
    public async Task OnDemand_DirectWrites_UpdateActiveSubsets_EvictRowsMovedOutOfSubset_SurviveStaleSubsetPolls_AndReplayToLateJoiners()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var staleSubsetPollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleSubsetPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subsetCalls = 0;
        var serverRows = new ConcurrentDictionary<int, Todo>
        {
            [1] = new(1, "p1-first", ProjectId: 1, ServerVersion: 1),
            [2] = new(2, "p1-second", ProjectId: 1, ServerVersion: 1),
            [3] = new(3, "p2-only", ProjectId: 2, ServerVersion: 1),
        };

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .OnDemand()
                .Fetch(
                    async (request, _) =>
                    {
                        var call = Interlocked.Increment(ref subsetCalls);
                        var snapshot = serverRows.Values.ToArray();
                        if (call == 2)
                        {
                            staleSubsetPollStarted.TrySetResult();
                            await releaseStaleSubsetPoll.Task;
                        }

                        IEnumerable<Todo> filtered = snapshot;
                        if (request.Subset?.Where is LiveWhereComparison { Column: "ProjectId", Value: int pid })
                        {
                            filtered = filtered.Where(r => r.ProjectId == pid);
                        }

                        return filtered.OrderBy(r => r.Id).ToArray();
                    },
                    o => o.PollEvery(TimeSpan.FromSeconds(10)),
                    refetchAfterMutations: false)
                .Public()
                .OnInsert(ctx =>
                {
                    var saved = ctx.Modified! with { ServerVersion = 10 };
                    serverRows[saved.Id] = saved;
                    ctx.WriteUpsert(saved);
                    return Task.CompletedTask;
                })
                .OnUpdate(ctx =>
                {
                    var saved = ctx.Modified! with { ServerVersion = ctx.Modified.ServerVersion + 1 };
                    serverRows[saved.Id] = saved;
                    ctx.WriteUpsert(saved);
                    return Task.CompletedTask;
                })
                .OnDelete(ctx =>
                {
                    serverRows.TryRemove(ctx.Key, out _);
                    ctx.WriteDelete(ctx.Key);
                    return Task.CompletedTask;
                }));

        await using var provider = services.BuildServiceProvider();
        using var scopeA = provider.CreateScope();
        var tableA = scopeA.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var queryA = tableA.Where(r => r.ProjectId == 1);
        var statusA = Assert.Single(queryA.Sources);
        using var cacheA = queryA.AsObservableCache();
        await WaitUntil(() => statusA.IsSynced && cacheA.Count == 2);
        Assert.Equal(1, Volatile.Read(ref subsetCalls));

        // Start subset poll #2 so it captures stale snapshot [1, 2] in flight.
        time.Advance(TimeSpan.FromSeconds(10));
        await Within(staleSubsetPollStarted.Task);

        // Insert row 4 into ProjectId 1, move row 2 out to ProjectId 2, and delete row 1 — all via direct writes!
        await tableA.Insert(new Todo(4, "p1-created", ProjectId: 1)).IsPersisted;
        await tableA.Update(2, r => r with { ProjectId = 2 }).IsPersisted;
        await tableA.Delete(1).IsPersisted;

        Assert.Equal([4], cacheA.Keys.Order());
        Assert.Equal(10, cacheA.Lookup(4).Value.ServerVersion);

        // Release stale subset poll #2: none of [1, 2] may come back, and [4] must stay!
        releaseStaleSubsetPoll.SetResult();
        await Task.Delay(40);
        Assert.Equal([4], cacheA.Keys.Order());

        // Late-joining scope B subscribing to the same subset reuses the warm patched subset cache with 0 extra pulls!
        var callsBeforeLateJoin = Volatile.Read(ref subsetCalls);
        using var scopeB = provider.CreateScope();
        var tableB = scopeB.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var queryB = tableB.Where(r => r.ProjectId == 1);
        var statusB = Assert.Single(queryB.Sources);
        using var cacheB = queryB.AsObservableCache();
        await WaitUntil(() => statusB.IsSynced && cacheB.Count == 1);

        Assert.Equal(callsBeforeLateJoin, Volatile.Read(ref subsetCalls));
        Assert.Equal([4], cacheB.Keys.Order());
        Assert.Equal("p1-created", cacheB.Lookup(4).Value.Title);
    }

    [Fact]
    public async Task Progressive_DirectWritesDuringFastSubsetPhase_SurviveBackgroundFullPullHandoff_AndWorkInEagerPhase()
    {
        var fullPullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullPullGate = new TaskCompletionSource<IEnumerable<Todo>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Progressive()
                .Fetch(
                    (request, _) =>
                    {
                        if (request.Subset is not null)
                        {
                            return Task.FromResult<IEnumerable<Todo>>([new Todo(1, "subset-v1", ProjectId: 1)]);
                        }

                        fullPullStarted.TrySetResult();
                        return fullPullGate.Task;
                    },
                    refetchAfterMutations: false)
                .Public());

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var query = table.Where(r => r.ProjectId == 1);
        var queryStatus = Assert.Single(query.Sources);
        using var cache = query.AsObservableCache();

        await WaitUntil(() => queryStatus.IsSynced && cache.Count == 1);
        await Within(fullPullStarted.Task);
        Assert.False(table.IsSynced);

        // Direct write while full pull (started earlier!) is still in flight:
        table.WriteBatch(b =>
        {
            b.Upsert(new Todo(1, "direct-during-progressive", ProjectId: 1));
            b.Upsert(new Todo(5, "added-during-progressive", ProjectId: 1));
        });

        Assert.Equal([1, 5], cache.Keys.Order());
        Assert.Equal("direct-during-progressive", cache.Lookup(1).Value.Title);

        // Complete the stale background full pull: direct writes (writeSeq > fullPullStart) must survive!
        fullPullGate.SetResult(
        [
            new Todo(1, "stale-full-v1", ProjectId: 1),
            new Todo(2, "full-p2", ProjectId: 2),
        ]);

        await WaitUntil(() => table.IsSynced);
        Assert.Equal([1, 5], cache.Keys.Order());
        Assert.Equal("direct-during-progressive", cache.Lookup(1).Value.Title);
        Assert.Equal("added-during-progressive", cache.Lookup(5).Value.Title);

        // Direct write in Phase 2 (after eager transition) updates immediately too.
        table.WriteDelete(1);
        Assert.Equal([5], cache.Keys.Order());
    }

    [Fact]
    public async Task WriteBatch_CollapsesSameKeyOperations_AndIsAtomicWhenCallbackThrows()
    {
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch((_, _) => Task.FromResult<IEnumerable<Todo>>([new Todo(1, "one"), new Todo(2, "two")]))
                .Public());

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => table.IsSynced);

        // Throwing inside WriteBatch mutates nothing.
        Assert.Throws<InvalidOperationException>(() => table.WriteBatch(b =>
        {
            b.Upsert(new Todo(1, "should-not-apply"));
            b.Delete(2);
            throw new InvalidOperationException("boom");
        }));

        Assert.Equal("one", cache.Lookup(1).Value.Title);
        Assert.True(cache.Lookup(2).HasValue);

        // Overlapping operations on the same keys collapse with last-write-wins semantics.
        table.WriteBatch(b =>
        {
            b.Upsert(new Todo(1, "v2"));
            b.Upsert(new Todo(1, "v3"));
            b.Upsert(new Todo(3, "temp"));
            b.Delete(3);
            b.Delete(2);
            b.Upsert(new Todo(2, "resurrected"));
        });

        Assert.Equal([1, 2], cache.Keys.Order());
        Assert.Equal("v3", cache.Lookup(1).Value.Title);
        Assert.Equal("resurrected", cache.Lookup(2).Value.Title);
        Assert.False(cache.Lookup(3).HasValue);
    }

    [Fact]
    public async Task DirectWrites_ThrowClearInvalidOperationException_OnNonFetchTable_OrFailedContext_AndIsolateContextSwitches()
    {
        // 1. Non-Fetch tables (.InMemory and .Local) reject Fetch direct writes with InvalidOperationException.
        var inMemorySource = new InMemoryLiveSource<Todo, int>(t => t.Id);
        var nonFetchServices = new ServiceCollection();
        nonFetchServices.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.InMemory(inMemorySource))
            .AddTable<Project, int>(p => p.Id, t => t.Local([new Project(1, "local")]));

        await using (var nonFetchRoot = nonFetchServices.BuildServiceProvider())
        {
            using var s = nonFetchRoot.CreateScope();
            var inMemTable = s.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            var localTable = s.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();

            var ex1 = Assert.Throws<InvalidOperationException>(() => inMemTable.WriteUpsert(new Todo(1, "x")));
            Assert.Contains("LiveSet.Fetch", ex1.Message, StringComparison.Ordinal);

            var ex2 = Assert.Throws<InvalidOperationException>(() => localTable.WriteDelete(1));
            Assert.Contains("LiveSet.Fetch", ex2.Message, StringComparison.Ordinal);
        }

        // 2. Unresolved or faulted context on a request-dependent .Fetch table throws InvalidOperationException.
        var quietContextServices = new ServiceCollection();
        quietContextServices.AddSingleton<ILiveUser>(new UnresolvedLiveUser());
        quietContextServices.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch((_, _) => Task.FromResult<IEnumerable<Todo>>([])));

        await using (var quietRoot = quietContextServices.BuildServiceProvider())
        {
            using var s = quietRoot.CreateScope();
            var table = s.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            Assert.Throws<InvalidOperationException>(() => table.WriteUpsert(new Todo(1, "no-context")));
        }

        // 3. Cross-user context switch while an async mutation is in flight never writes into the new user's partition!
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switchServices = new ServiceCollection();
        switchServices.AddScoped<CircuitUser>();
        switchServices.AddScoped<ILiveUser>(sp => sp.GetRequiredService<CircuitUser>());
        switchServices.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(
                    (req, _) =>
                    {
                        var uid = req.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anon";
                        return Task.FromResult<IEnumerable<Todo>>([new Todo(1, $"owned-by-{uid}")]);
                    },
                    refetchAfterMutations: false)
                .OnUpdate(async ctx =>
                {
                    handlerEntered.TrySetResult();
                    await releaseHandler.Task;
                    ctx.WriteUpsert(new Todo(1, "ada-late-response"));
                }));

        await using var switchRoot = switchServices.BuildServiceProvider();
        using var circuit = Open(switchRoot, "ada");
        using var cache = circuit.Table.Connect().AsObservableCache();
        await WaitUntil(() => circuit.Table.IsSynced);

        var tx = circuit.Table.Update(1, r => r with { Title = "ada-optimistic" });
        await Within(handlerEntered.Task);

        // Switch the circuit from Ada to Grace while Ada's handler is still awaiting the network!
        circuit.Scope.ServiceProvider.GetRequiredService<CircuitUser>().Principal =
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "grace")], "test"));

        await Assert.ThrowsAsync<LiveContextChangedException>(() => tx.IsPersisted);
        await WaitUntil(() => circuit.Table.IsSynced && cache.Lookup(1).HasValue && cache.Lookup(1).Value.Title == "owned-by-grace");

        // Now let Ada's late HTTP continuation run ctx.WriteUpsert(...) — Grace's partition must remain untouched!
        releaseHandler.SetResult();
        await Task.Delay(40);
        Assert.Equal("owned-by-grace", cache.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task TerminatedFetchSource_ReconnectsOnDirectWrite_AndAppliesWrite()
    {
        var shouldFail = true;
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(async (_, _) =>
                {
                    await Task.Yield();
                    if (shouldFail)
                    {
                        throw new HttpRequestException("initial 503");
                    }

                    return [new Todo(1, "from-server")];
                })
                .Public());

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        await WaitUntil(() => table.Error is not null);
        Assert.False(table.IsSynced);

        shouldFail = false;
        table.WriteUpsert(new Todo(2, "direct-after-recovery"));

        await WaitUntil(() => table.IsSynced);
        Assert.Null(table.Error);
        Assert.Equal([1, 2], cache.Keys.Order());
        Assert.Equal("direct-after-recovery", cache.Lookup(2).Value.Title);
    }

    [Fact]
    public async Task SequentialPerKeyDirectWrites_InBatchAndMultiTableExecute_RetireOnlyWrittenKeysWhileSiblingsStayOptimistic()
    {
        var firstWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(
                    (_, _) => Task.FromResult<IEnumerable<Todo>>([new Todo(1, "init-1"), new Todo(2, "init-2"), new Todo(3, "init-3")]),
                    refetchAfterMutations: false)
                .Public()
                .OnBatch(async ctx =>
                {
                    ctx.WriteUpsert(new Todo(1, "saved-1", ServerVersion: 1));
                    firstWritten.TrySetResult();
                    await allowSecond.Task;
                    ctx.WriteUpsert(new Todo(2, "saved-2", ServerVersion: 2));
                    ctx.WriteDelete(3);
                }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        using var meta = table.ConnectWithMetadata().AsObservableCache();
        await WaitUntil(() => table.IsSynced);

        var batchTx = table.Batch(b =>
        {
            b.Update(1, r => r with { Title = "opt-1" });
            b.Update(2, r => r with { Title = "opt-2" });
            b.Delete(3);
        });

        await Within(firstWritten.Task);

        // Key 1 has already handed off to "saved-1" (IsOptimistic == false), while key 2 is STILL optimistic ("opt-2")!
        Assert.Equal("saved-1", meta.Lookup(1).Value.Value.Title);
        Assert.False(meta.Lookup(1).Value.IsOptimistic);
        Assert.Equal("opt-2", meta.Lookup(2).Value.Value.Title);
        Assert.True(meta.Lookup(2).Value.IsOptimistic);
        Assert.False(meta.Lookup(3).HasValue);

        allowSecond.SetResult();
        await batchTx.IsPersisted;

        Assert.Equal("saved-2", meta.Lookup(2).Value.Value.Title);
        Assert.False(meta.Lookup(2).Value.IsOptimistic);
        Assert.False(meta.Lookup(3).HasValue);

        // Also exercise LiveTransactionContext.WriteDelete directly.
        await transactions.Execute(
            tx => tx.Delete(table, 1),
            ctx =>
            {
                ctx.WriteDelete(table, 1);
                return Task.CompletedTask;
            }).IsPersisted;

        Assert.Equal([2], meta.Keys.Order());
    }

    [Fact]
    public async Task TempClientIdInsert_ReassignedByServerViaWriteUpsert_RetiresTempKeyWithoutGhostRow()
    {
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch((_, _) => Task.FromResult<IEnumerable<Todo>>([]), refetchAfterMutations: false)
                .Public()
                .OnInsert(async ctx =>
                {
                    ctx.WriteUpsert(new Todo(100, ctx.Modified!.Title, ServerVersion: 1));
                    written.TrySetResult();
                    await finishHandler.Task;
                }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => table.IsSynced);

        var tx = table.Insert(new Todo(-1, "draft"));
        await Within(written.Task);

        // Even before OnInsert returns, temp key -1 is retired and server key 100 is live.
        Assert.False(cache.Lookup(-1).HasValue);
        Assert.True(cache.Lookup(100).HasValue);

        finishHandler.SetResult();
        await tx.IsPersisted;
        Assert.Equal([100], cache.Keys.Order());
    }

    [Fact]
    public async Task VisibleWhen_AppliesToDirectWrites()
    {
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch((_, _) => Task.FromResult<IEnumerable<Todo>>([new Todo(1, "visible", ProjectId: 1)]))
                .Public()
                .VisibleWhen((_, row) => row.ProjectId == 1));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => table.IsSynced);

        // Direct write of invisible row stays hidden.
        table.WriteUpsert(new Todo(2, "hidden", ProjectId: 99));
        Assert.Equal([1], cache.Keys.Order());
        Assert.False(table.Lookup(2).HasValue);

        // Direct write moving visible row out of visibility removes it from effective rows.
        table.WriteUpsert(new Todo(1, "moved-out", ProjectId: 99));
        Assert.Empty(cache.Items);
    }

    private static Circuit Open(ServiceProvider provider, string userId)
    {
        var scope = provider.CreateScope();
        var user = scope.ServiceProvider.GetRequiredService<CircuitUser>();
        user.Principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "test"));
        return new Circuit(scope, scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>());
    }

    private static Task Within(Task task) => task.WaitAsync(TimeSpan.FromSeconds(5));

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(5);
        }
    }

    private sealed class Circuit(IServiceScope scope, ILiveTable<Todo, int> table) : IDisposable
    {
        public IServiceScope Scope { get; } = scope;

        public ILiveTable<Todo, int> Table { get; } = table;

        public void Dispose() => Scope.Dispose();
    }

    private sealed class CircuitUser : ILiveUser, IDisposable
    {
        private readonly BehaviorSubject<ClaimsPrincipal> _user = new(new ClaimsPrincipal(new ClaimsIdentity()));

        public ClaimsPrincipal Principal
        {
            get => _user.Value;
            set => _user.OnNext(value);
        }

        public IObservable<ClaimsPrincipal> User => _user;

        public void Dispose() => _user.Dispose();
    }

    private sealed class UnresolvedLiveUser : ILiveUser
    {
        public IObservable<ClaimsPrincipal> User => Observable.Never<ClaimsPrincipal>();
    }
}
