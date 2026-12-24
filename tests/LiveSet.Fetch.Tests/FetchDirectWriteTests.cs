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
        var allowInsertPersist = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
                    o => o.RefreshAfterMutations = false)
                .OnInsert(async ctx =>
                {
                    await allowInsertPersist.Task;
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
        allowInsertPersist.SetResult();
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
                o => o.RefreshAfterMutations = false))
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
                o => o.RefreshAfterMutations = false));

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
                o => o.PollInterval = TimeSpan.FromSeconds(10)));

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
                    o =>
                    {
                        o.PollInterval = TimeSpan.FromSeconds(10);
                        o.RefreshAfterMutations = false;
                    })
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
                    o => o.RefreshAfterMutations = false)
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
            Assert.Contains("doesn't take rows from the app", ex1.Message, StringComparison.Ordinal);

            var ex2 = Assert.Throws<InvalidOperationException>(() => localTable.WriteDelete(1));
            Assert.Contains("doesn't take rows from the app", ex2.Message, StringComparison.Ordinal);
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
                    o => o.RefreshAfterMutations = false)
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
                    o => o.RefreshAfterMutations = false)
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
                .Fetch((_, _) => Task.FromResult<IEnumerable<Todo>>([]), o => o.RefreshAfterMutations = false)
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

    [Fact]
    public async Task TerminatedFetchSource_ReconnectPullDelayedUntilAfterDirectWrite_PreservesDirectWrite()
    {
        var callCount = 0;
        var recoveryPullEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRecoveryPullToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(async (_, _) =>
                {
                    var n = Interlocked.Increment(ref callCount);
                    if (n == 1)
                    {
                        await Task.Yield();
                        throw new HttpRequestException("initial 503");
                    }

                    // Delay on the thread pool so the direct write finishes BEFORE this recovery pull returns!
                    await Task.Delay(25);
                    recoveryPullEntered.TrySetResult();
                    await allowRecoveryPullToFinish.Task;
                    return [new Todo(1, "from-server")];
                })
                .Public());

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        await WaitUntil(() => table.Error is not null);
        Assert.False(table.IsSynced);

        // Reconnects synchronously, reserves pull start < writeSeq BEFORE Task.Run runs, and writes row 2!
        table.WriteUpsert(new Todo(2, "direct-before-pull-runs"));
        Assert.Equal([2], cache.Keys.Order());

        await Within(recoveryPullEntered.Task);
        allowRecoveryPullToFinish.SetResult();

        await WaitUntil(() => table.IsSynced);
        Assert.Null(table.Error);
        Assert.Equal([1, 2], cache.Keys.Order());
        Assert.Equal("direct-before-pull-runs", cache.Lookup(2).Value.Title);
    }

    [Fact]
    public async Task DirectWriteDeliveryProbe_IsNotSatisfiedByUnmergedPullSequence()
    {
        var sync = new FetchLiveSync<Todo, int>(
            () => new FetchRequest(new ServiceCollection().BuildServiceProvider(), new LiveContext(new ClaimsPrincipal(new ClaimsIdentity()))),
            scope: null,
            release: null,
            keySelector: t => t.Id,
            fetch: (_, _) => Task.FromResult<IEnumerable<Todo>>([new Todo(1, "server")]),
            options: new LiveFetchOptions(),
            time: TimeProvider.System,
            seed: null);

        var hypotheticalWriteSeq = LiveRefresh.NextStart();
        using var sub = sync.Subscribe(new NoopBatchObserver());
        await WaitUntil(() => sync.HasSyncedOnce);

        // Refresh so _lastCompleted advances strictly past hypotheticalWriteSeq without any direct write having occurred.
        await sync.WaitForTxAsync(new LiveRefresh(), TimeSpan.FromSeconds(5));
        Assert.False(sync.IsDirectWriteDeliveredOrSeen(hypotheticalWriteSeq));

        var realWriteSeq = LiveRefresh.NextStart();
        sync.ApplyDirectWrite(
            realWriteSeq,
            [new LiveWrite<Todo, int>(2, true, new Todo(2, "direct"))],
            new Dictionary<int, (bool HasRow, Todo? Row)> { [2] = (true, new Todo(2, "direct")) });
        Assert.True(sync.IsDirectWriteDeliveredOrSeen(realWriteSeq));

        await sync.DisposeAsync();
    }

    [Fact]
    public async Task OnDemand_And_Progressive_PreSnapshotDirectWrites_AreVisibleImmediatelyToLateJoiningSubsetSubscribers()
    {
        foreach (var progressive in new[] { false, true })
        {
            var subsetPullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var subsetPullGate = new TaskCompletionSource<IEnumerable<Todo>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fullPullGate = new TaskCompletionSource<IEnumerable<Todo>>(TaskCreationOptions.RunContinuationsAsynchronously);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(t => t.Id, t =>
                {
                    if (progressive)
                    {
                        t.Progressive();
                    }
                    else
                    {
                        t.OnDemand();
                    }

                    t.Fetch((req, _) =>
                    {
                        if (req.Subset is not null)
                        {
                            subsetPullStarted.TrySetResult();
                            return subsetPullGate.Task;
                        }

                        return fullPullGate.Task;
                    }).Public();
                });

            await using var provider = services.BuildServiceProvider();
            using var scopeA = provider.CreateScope();
            var tableA = scopeA.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            var queryA = tableA.Where(r => r.ProjectId == 1);
            var statusA = Assert.Single(queryA.Sources);
            using var cacheA = queryA.AsObservableCache();

            await Within(subsetPullStarted.Task);
            Assert.False(statusA.IsSynced);

            // Direct write in scope A while first subset pull is still blocked in flight!
            tableA.WriteUpsert(new Todo(10, "pre-snapshot-direct", ProjectId: 1));
            tableA.WriteUpsert(new Todo(20, "other-project", ProjectId: 2));
            Assert.Equal([10], cacheA.Keys.Order());

            // Scope B subscribes to the same subset BEFORE releasing the blocked subset pull!
            using var scopeB = provider.CreateScope();
            var tableB = scopeB.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            var queryB = tableB.Where(r => r.ProjectId == 1);
            var statusB = Assert.Single(queryB.Sources);
            using var cacheB = queryB.AsObservableCache();

            // Scope B must see key 10 immediately (and not key 20), while statusB.IsSynced remains false until the pull lands!
            Assert.Equal([10], cacheB.Keys.Order());
            Assert.Equal("pre-snapshot-direct", cacheB.Lookup(10).Value.Title);
            Assert.False(statusB.IsSynced);

            subsetPullGate.SetResult([new Todo(1, "from-subset-pull", ProjectId: 1)]);
            await WaitUntil(() => statusA.IsSynced && statusB.IsSynced);

            Assert.Equal([1, 10], cacheA.Keys.Order());
            Assert.Equal([1, 10], cacheB.Keys.Order());

            if (progressive)
            {
                fullPullGate.SetResult([new Todo(1, "from-subset-pull", ProjectId: 1), new Todo(2, "p2", ProjectId: 2)]);
                await WaitUntil(() => tableA.IsSynced && tableB.IsSynced);
                Assert.Equal([1, 10], cacheA.Keys.Order());
                Assert.Equal([1, 10], cacheB.Keys.Order());
            }
        }
    }

    [Fact]
    public async Task BatchAndMultiTableExecute_TempClientIdInserts_RetireImmediatelyOnServerIdWriteUpsert_WithoutRetiringSiblings()
    {
        var batchStep1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Project, int>(p => p.Id, t => t
                .Fetch((_, _) => Task.FromResult<IEnumerable<Project>>([new Project(1, "Initial")]), o => o.RefreshAfterMutations = false)
                .Public())
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch((_, _) => Task.FromResult<IEnumerable<Todo>>([new Todo(2, "existing")]), o => o.RefreshAfterMutations = false)
                .Public()
                .OnBatch(async ctx =>
                {
                    ctx.WriteUpsert(new Todo(100, "created-from-temp", ServerVersion: 1));
                    batchStep1Done.TrySetResult();
                    await finishBatch.Task;
                    ctx.WriteUpsert(new Todo(2, "saved-2", ServerVersion: 2));
                }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var projectMeta = projects.ConnectWithMetadata().AsObservableCache();
        using var todoMeta = todos.ConnectWithMetadata().AsObservableCache();
        await WaitUntil(() => projects.IsSynced && todos.IsSynced);

        // 1. BatchMutationContext: temp insert -1 retires immediately when 100 is upserted, while sibling update on 2 stays optimistic!
        var batchTx = todos.Batch(b =>
        {
            b.Insert(new Todo(-1, "temp-draft"));
            b.Update(2, r => r with { Title = "opt-2" });
        });

        await Within(batchStep1Done.Task);
        Assert.False(todoMeta.Lookup(-1).HasValue);
        Assert.True(todoMeta.Lookup(100).HasValue);
        Assert.False(todoMeta.Lookup(100).Value.IsOptimistic);
        Assert.Equal("opt-2", todoMeta.Lookup(2).Value.Value.Title);
        Assert.True(todoMeta.Lookup(2).Value.IsOptimistic);

        finishBatch.SetResult();
        await batchTx.IsPersisted;
        Assert.Equal([2, 100], todoMeta.Keys.Order());
        Assert.False(todoMeta.Lookup(2).Value.IsOptimistic);

        // 2. LiveTransactionContext: two temp inserts (-10, -20) retire one-by-one as server IDs (201, 202) arrive!
        var execStep1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExecStep2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var execTx = transactions.Execute(
            tx =>
            {
                tx.Insert(todos, new Todo(-10, "temp-a"));
                tx.Insert(todos, new Todo(-20, "temp-b"));
                tx.Update(projects, 1, p => p with { Name = "OptProject" });
            },
            async ctx =>
            {
                ctx.WriteUpsert(todos, new Todo(201, "saved-a", ServerVersion: 1));
                execStep1.TrySetResult();
                await allowExecStep2.Task;
                ctx.WriteUpsert(todos, new Todo(202, "saved-b", ServerVersion: 1));
                ctx.WriteUpsert(projects, new Project(1, "SavedProject", Revision: 2));
            });

        await Within(execStep1.Task);
        Assert.False(todoMeta.Lookup(-10).HasValue);
        Assert.True(todoMeta.Lookup(201).HasValue);
        Assert.True(todoMeta.Lookup(-20).HasValue);
        Assert.True(todoMeta.Lookup(-20).Value.IsOptimistic);
        Assert.True(projectMeta.Lookup(1).Value.IsOptimistic);

        allowExecStep2.SetResult();
        await execTx.IsPersisted;
        Assert.False(todoMeta.Lookup(-20).HasValue);
        Assert.Equal([2, 100, 201, 202], todoMeta.Keys.Order());
        Assert.Equal("SavedProject", projectMeta.Lookup(1).Value.Value.Name);
        Assert.False(projectMeta.Lookup(1).Value.IsOptimistic);
    }

    [Fact]
    public async Task OnDemand_OrderByWithLimitAndOffset_DirectWritesRespectWindow_AndDoNotCorruptOffsetPageAcrossStalePolls()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var staleOffsetPollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleOffsetPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postWriteRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePostWriteRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offsetPulls = 0;

        var serverRows = new ConcurrentDictionary<int, Todo>
        {
            [1] = new(1, "r1", ProjectId: 1),
            [2] = new(2, "r2", ProjectId: 1),
            [3] = new(3, "r3", ProjectId: 1),
            [4] = new(4, "r4", ProjectId: 1),
            [5] = new(5, "r5", ProjectId: 1),
            [6] = new(6, "r6", ProjectId: 1),
        };

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .OnDemand()
                .Fetch(
                    async (req, _) =>
                    {
                        var subset = req.Subset!;
                        if (subset.Offset == 2)
                        {
                            var call = Interlocked.Increment(ref offsetPulls);
                            if (call == 2)
                            {
                                var stalePage = serverRows.Values.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Skip(2).Take(2).ToArray();
                                staleOffsetPollStarted.TrySetResult();
                                await releaseStaleOffsetPoll.Task;
                                return stalePage;
                            }

                            if (call == 3)
                            {
                                postWriteRefreshStarted.TrySetResult();
                                await releasePostWriteRefresh.Task;
                            }
                        }

                        IEnumerable<Todo> q = serverRows.Values.Where(r => r.ProjectId == 1).OrderBy(r => r.Id);
                        if (subset.Offset is > 0)
                        {
                            q = q.Skip(subset.Offset.Value);
                        }

                        if (subset.Limit is { } lim)
                        {
                            q = q.Take(lim);
                        }

                        return q.ToArray();
                    },
                    o => o.PollInterval = TimeSpan.FromSeconds(10))
                .Public());

        await using var provider = services.BuildServiceProvider();
        using var scopeA = provider.CreateScope();
        var tableA = scopeA.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        // Page 2: OrderBy(Id).Offset(2).Limit(2) -> [3, 4]
        var page2QueryA = tableA.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Offset(2).Limit(2);
        var page2StatusA = Assert.Single(page2QueryA.Sources);
        using var page2CacheA = page2QueryA.AsObservableCache();

        // Top 2 (Offset 0): OrderBy(Id).Limit(2) -> [1, 2]
        var top2QueryA = tableA.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Limit(2);
        var top2StatusA = Assert.Single(top2QueryA.Sources);
        using var top2CacheA = top2QueryA.AsObservableCache();

        await WaitUntil(() => page2StatusA.IsSynced && top2StatusA.IsSynced);
        Assert.Equal([3, 4], page2CacheA.Keys.Order());
        Assert.Equal([1, 2], top2CacheA.Keys.Order());

        // Start stale poll #2 on Page 2.
        time.Advance(TimeSpan.FromSeconds(10));
        await Within(staleOffsetPollStarted.Task);

        // Server receives rows 0, 99, and edited 3; client writes them directly:
        // - Top-2 (Offset 0) promotes key 0 -> [0, 1] and ignores key 99 locally with 0 extra pulls.
        // - Page-2 (Offset 2) updates key 3 in-place -> [3, 4], NEVER appends key 0 or key 99 directly onto the slice,
        //   and schedules a window refresh to compute the shifted Offset(2) slice!
        serverRows[0] = new Todo(0, "promoted-top", ProjectId: 1);
        serverRows[99] = new Todo(99, "far-tail", ProjectId: 1);
        serverRows[3] = new Todo(3, "r3-edited", ProjectId: 1);
        tableA.WriteBatch(b =>
        {
            b.Upsert(serverRows[0]);
            b.Upsert(serverRows[99]);
            b.Upsert(serverRows[3]);
        });

        Assert.Equal([0, 1], top2CacheA.Keys.Order());
        Assert.Equal([3, 4], page2CacheA.Keys.Order());
        Assert.Equal("r3-edited", page2CacheA.Lookup(3).Value.Title);

        // Release stale poll #2 on Page 2: when call #3 begins, call #2 has finished delivering and [3 ("r3-edited"), 4] stayed intact!
        releaseStaleOffsetPoll.SetResult();
        await Within(postWriteRefreshStarted.Task);
        Assert.Equal([3, 4], page2CacheA.Keys.Order());
        Assert.Equal("r3-edited", page2CacheA.Lookup(3).Value.Title);

        // Release post-write refresh #3: Page 2 shifts cleanly to [2, 3 ("r3-edited")].
        releasePostWriteRefresh.SetResult();
        await WaitUntil(() => page2CacheA.Keys.Order().SequenceEqual([2, 3]));
        Assert.Equal("r3-edited", page2CacheA.Lookup(3).Value.Title);

        // Late-joining scope B on Page 2 replays [2, 3 ("r3-edited")] without an extra network pull!
        var pullsBeforeJoin = Volatile.Read(ref offsetPulls);
        using var scopeB = provider.CreateScope();
        var tableB = scopeB.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var page2QueryB = tableB.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Offset(2).Limit(2);
        var page2StatusB = Assert.Single(page2QueryB.Sources);
        using var page2CacheB = page2QueryB.AsObservableCache();

        await WaitUntil(() => page2StatusB.IsSynced && page2CacheB.Count == 2);
        Assert.Equal(pullsBeforeJoin, Volatile.Read(ref offsetPulls));
        Assert.Equal([2, 3], page2CacheB.Keys.Order());
        Assert.Equal("r3-edited", page2CacheB.Lookup(3).Value.Title);
    }

    [Fact]
    public async Task DefaultRefetchAfterMutationsTrue_SkipsAutomaticPostHandlerRefetchWhenDirectWriteIsUsed_AndRunsOutsideScopeGate()
    {
        var fetchCalls = 0;
        var useDirectWriteOnUpdate = true;
        Todo[] serverGetSnapshot = [new(1, "stale-get-replica")];

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                // Note: refetchAfterMutations left at default TRUE!
                .Fetch((_, _) =>
                {
                    Interlocked.Increment(ref fetchCalls);
                    return Task.FromResult<IEnumerable<Todo>>(serverGetSnapshot.ToArray());
                })
                .Public()
                .OnInsert(ctx =>
                {
                    ctx.WriteUpsert(ctx.Modified! with { ServerVersion = 1 });
                    return Task.CompletedTask;
                })
                .OnUpdate(ctx =>
                {
                    if (useDirectWriteOnUpdate)
                    {
                        ctx.WriteUpsert(ctx.Modified! with { ServerVersion = 2 });
                    }
                    else
                    {
                        serverGetSnapshot = [ctx.Modified! with { ServerVersion = 99 }];
                    }

                    return Task.CompletedTask;
                })
                .OnDelete(ctx =>
                {
                    ctx.WriteDelete(ctx.Key);
                    return Task.CompletedTask;
                }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref fetchCalls));

        // Direct writes inside OnInsert / OnUpdate / OnDelete skip automatic post-handler RefreshAsync(),
        // so serverGetSnapshot ("stale-get-replica") does NOT overwrite them and fetchCalls stays 1!
        await table.Insert(new Todo(2, "created")).IsPersisted;
        await table.Update(1, r => r with { Title = "authoritative-post-response" }).IsPersisted;
        await table.Delete(2).IsPersisted;

        Assert.Equal(1, Volatile.Read(ref fetchCalls));
        Assert.Equal([1], cache.Keys.Order());
        Assert.Equal("authoritative-post-response", cache.Lookup(1).Value.Title);
        Assert.Equal(2, cache.Lookup(1).Value.ServerVersion);

        // Verify WriteBatch user callback executes outside the scope gate (a background thread can enter the scope gate immediately without blocking)!
        var backgroundLookupSucceeded = false;
        table.WriteBatch(b =>
        {
            backgroundLookupSucceeded = Task.Run(() => table.Lookup(1).HasValue).Wait(TimeSpan.FromSeconds(2));
            b.Upsert(new Todo(1, "via-write-batch", ServerVersion: 3));
        });
        Assert.True(backgroundLookupSucceeded);
        Assert.Equal("via-write-batch", cache.Lookup(1).Value.Title);

        // And when a handler does NOT call Write*, automatic post-handler RefreshAsync() still fires as normal!
        useDirectWriteOnUpdate = false;
        await table.Update(1, r => r with { Title = "refetched-via-get" }).IsPersisted;
        Assert.Equal(2, Volatile.Read(ref fetchCalls));
        Assert.Equal("refetched-via-get", cache.Lookup(1).Value.Title);
        Assert.Equal(99, cache.Lookup(1).Value.ServerVersion);
    }

    [Fact]
    public async Task OnDemand_OffsetPage_PreFirstSnapshotWriteUpsert_SurvivesInitialPullWithoutAppendingOutOfWindowRows()
    {
        var firstPullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPullGate = new TaskCompletionSource<IEnumerable<Todo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var followUpRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var followUpRefreshGate = new TaskCompletionSource<IEnumerable<Todo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pulls = 0;

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .OnDemand()
                .Fetch((req, _) =>
                {
                    Assert.Equal(2, req.Subset?.Offset);
                    var call = Interlocked.Increment(ref pulls);
                    if (call == 1)
                    {
                        firstPullStarted.TrySetResult();
                        return firstPullGate.Task;
                    }

                    followUpRefreshStarted.TrySetResult();
                    return followUpRefreshGate.Task;
                })
                .Public());

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var page2Query = table.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Offset(2).Limit(2);
        var page2Status = Assert.Single(page2Query.Sources);
        using var page2Cache = page2Query.AsObservableCache();

        await Within(firstPullStarted.Task);
        Assert.False(page2Status.IsSynced);

        // Edit row 3 (which the in-flight first pull will return with stale "r3-stale") and also upsert out-of-window row 99.
        table.WriteBatch(b =>
        {
            b.Upsert(new Todo(3, "r3-edited-pre-sync", ProjectId: 1, ServerVersion: 5));
            b.Upsert(new Todo(99, "out-of-window", ProjectId: 1, ServerVersion: 1));
        });

        firstPullGate.SetResult(
        [
            new Todo(3, "r3-stale", ProjectId: 1, ServerVersion: 1),
            new Todo(4, "r4", ProjectId: 1, ServerVersion: 1),
        ]);

        // Initial pull #1 merges "r3-edited-pre-sync", does NOT append out-of-window key 99, and schedules follow-up refresh #2 for key 99.
        await Within(followUpRefreshStarted.Task);
        await WaitUntil(() => page2Status.IsSynced);
        Assert.Equal([3, 4], page2Cache.Keys.Order());
        Assert.Equal("r3-edited-pre-sync", page2Cache.Lookup(3).Value.Title);
        Assert.Equal(5, page2Cache.Lookup(3).Value.ServerVersion);

        followUpRefreshGate.SetResult(
        [
            new Todo(3, "r3-edited-pre-sync", ProjectId: 1, ServerVersion: 5),
            new Todo(4, "r4", ProjectId: 1, ServerVersion: 1),
        ]);
    }

    [Fact]
    public async Task OnDemand_OffsetPage_WriteDeleteFollowedByWriteUpsert_RestoresRowAndSurvivesStalePoll()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var stalePollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStalePoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postDeleteRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePostDeleteRefresh = new TaskCompletionSource<IEnumerable<Todo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pulls = 0;

        Todo[] stalePage =
        [
            new(3, "r3-pre-delete-server", ProjectId: 1, ServerVersion: 1),
            new(4, "r4", ProjectId: 1, ServerVersion: 1),
        ];

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .OnDemand()
                .Fetch(
                    async (_, _) =>
                    {
                        var call = Interlocked.Increment(ref pulls);
                        if (call == 2)
                        {
                            stalePollStarted.TrySetResult();
                            await releaseStalePoll.Task;
                            return stalePage.ToArray();
                        }

                        if (call >= 3)
                        {
                            postDeleteRefreshStarted.TrySetResult();
                            return await releasePostDeleteRefresh.Task;
                        }

                        return stalePage.ToArray();
                    },
                    o => o.PollInterval = TimeSpan.FromSeconds(10))
                .Public());

        await using var provider = services.BuildServiceProvider();
        using var scopeA = provider.CreateScope();
        var tableA = scopeA.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var page2QueryA = tableA.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Offset(2).Limit(2);
        var page2StatusA = Assert.Single(page2QueryA.Sources);
        using var page2CacheA = page2QueryA.AsObservableCache();

        await WaitUntil(() => page2StatusA.IsSynced && page2CacheA.Count == 2);
        Assert.Equal([3, 4], page2CacheA.Keys.Order());

        // Start stale poll #2 returning the pre-delete page [3 ("r3-pre-delete-server"), 4].
        time.Advance(TimeSpan.FromSeconds(10));
        await Within(stalePollStarted.Task);

        // Delete key 3, then re-upsert key 3 with a fresh version.
        tableA.WriteDelete(3);
        Assert.Equal([4], page2CacheA.Keys.Order());

        var restored = new Todo(3, "r3-restored-after-delete", ProjectId: 1, ServerVersion: 9);
        tableA.WriteUpsert(restored);
        Assert.Equal([3, 4], page2CacheA.Keys.Order());
        Assert.Equal("r3-restored-after-delete", page2CacheA.Lookup(3).Value.Title);

        // Release stale poll #2: once postDeleteRefreshStarted fires, stale poll #2 has finished delivering and
        // key 3 stayed on the page with "r3-restored-after-delete", NOT reverting to "r3-pre-delete-server"!
        releaseStalePoll.SetResult();
        await Within(postDeleteRefreshStarted.Task);
        Assert.Equal([3, 4], page2CacheA.Keys.Order());
        Assert.Equal("r3-restored-after-delete", page2CacheA.Lookup(3).Value.Title);
        Assert.Equal(9, page2CacheA.Lookup(3).Value.ServerVersion);

        // Late-joining scope B also replays the restored row immediately.
        using var scopeB = provider.CreateScope();
        var tableB = scopeB.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var page2QueryB = tableB.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Offset(2).Limit(2);
        var page2StatusB = Assert.Single(page2QueryB.Sources);
        using var page2CacheB = page2QueryB.AsObservableCache();
        await WaitUntil(() => page2StatusB.IsSynced && page2CacheB.Count == 2);
        Assert.Equal([3, 4], page2CacheB.Keys.Order());
        Assert.Equal("r3-restored-after-delete", page2CacheB.Lookup(3).Value.Title);

        releasePostDeleteRefresh.SetResult([restored, stalePage[1]]);
    }

    [Fact]
    public async Task OnDemand_WindowedOffsetAndLimitQueries_WithPollIntervalNull_RefreshSlotOnServerIdInsertAndShrunkLimitDelete()
    {
        foreach (var refetchAfterMutations in new[] { true, false })
        {
            var nextServerId = 3;
            var serverRows = new ConcurrentDictionary<int, Todo>
            {
                [1] = new(1, "r1", ProjectId: 1, ServerVersion: 1),
                [2] = new(2, "r2", ProjectId: 1, ServerVersion: 1),
                [3] = new(3, "r3", ProjectId: 1, ServerVersion: 1),
            };

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(t => t.Id, t => t
                    .OnDemand()
                    .Fetch(
                        (req, _) =>
                        {
                            var subset = req.Subset!;
                            IEnumerable<Todo> q = serverRows.Values.Where(r => r.ProjectId == 1).OrderBy(r => r.Id);
                            if (subset.Offset is > 0)
                            {
                                q = q.Skip(subset.Offset.Value);
                            }

                            if (subset.Limit is { } lim)
                            {
                                q = q.Take(lim);
                            }

                            return Task.FromResult<IEnumerable<Todo>>(q.ToArray());
                        },
                        // PollInterval intentionally left null!
                        o => o.RefreshAfterMutations = refetchAfterMutations)
                    .Public()
                    .OnInsert(ctx =>
                    {
                        var assignedId = Interlocked.Increment(ref nextServerId);
                        var saved = ctx.Modified! with { Id = assignedId, ServerVersion = 1 };
                        serverRows[assignedId] = saved;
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
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

            var offsetPageQuery = table.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Offset(2).Limit(2);
            var offsetPageStatus = Assert.Single(offsetPageQuery.Sources);
            using var offsetPageCache = offsetPageQuery.AsObservableCache();

            var top2Query = table.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Limit(2);
            var top2Status = Assert.Single(top2Query.Sources);
            using var top2Cache = top2Query.AsObservableCache();

            await WaitUntil(() => offsetPageStatus.IsSynced && top2Status.IsSynced);
            Assert.Equal([3], offsetPageCache.Keys.Order());
            Assert.Equal([1, 2], top2Cache.Keys.Order());

            // 1. Optimistic insert with temp client ID -1 reassigned to server ID 4 while viewing Offset(2).Limit(2) with PollInterval = null:
            // Both o => o.RefreshAfterMutations = true and false await the windowed slot refresh before IsPersisted completes!
            await table.Insert(new Todo(-1, "r4-created", ProjectId: 1)).IsPersisted;
            Assert.Equal([3, 4], offsetPageCache.Keys.Order());
            Assert.Equal("r4-created", offsetPageCache.Lookup(4).Value.Title);
            Assert.False(offsetPageCache.Lookup(-1).HasValue);

            // 2. Delete row 1 from full Limit(2) window [1, 2] with PollInterval = null: both Limit(2) and Offset(2) refreshes are awaited before IsPersisted completes!
            await table.Delete(1).IsPersisted;
            Assert.Equal([2, 3], top2Cache.Keys.Order());
            Assert.Equal([4], offsetPageCache.Keys.Order());
        }
    }

    [Fact]
    public async Task TwoTempClientInserts_WriteBatchDeleteTempAndUpsertServerId_RetiresOnlyMatchedTempInsert()
    {
        var batchStep1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowBatchStep2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch((_, _) => Task.FromResult<IEnumerable<Todo>>([]), o => o.RefreshAfterMutations = false)
                .Public()
                .OnBatch(async ctx =>
                {
                    ctx.WriteBatch(b =>
                    {
                        b.Delete(-1);
                        b.Upsert(new Todo(100, "saved-first", ServerVersion: 1));
                    });
                    batchStep1Done.TrySetResult();
                    await allowBatchStep2.Task;
                    ctx.WriteBatch(b =>
                    {
                        b.Delete(-2);
                        b.Upsert(new Todo(200, "saved-second", ServerVersion: 1));
                    });
                }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        using var todoMeta = todos.ConnectWithMetadata().AsObservableCache();
        await WaitUntil(() => todos.IsSynced);

        // 1. BatchMutationContext: WriteBatch(Delete(-1), Upsert(100)) retires -1 and keeps -2 optimistic!
        var batchTx = todos.Batch(b =>
        {
            b.Insert(new Todo(-1, "draft-1"));
            b.Insert(new Todo(-2, "draft-2"));
        });

        await Within(batchStep1Done.Task);
        Assert.False(todoMeta.Lookup(-1).HasValue);
        Assert.True(todoMeta.Lookup(100).HasValue);
        Assert.False(todoMeta.Lookup(100).Value.IsOptimistic);
        Assert.True(todoMeta.Lookup(-2).HasValue);
        Assert.Equal("draft-2", todoMeta.Lookup(-2).Value.Value.Title);
        Assert.True(todoMeta.Lookup(-2).Value.IsOptimistic);

        allowBatchStep2.SetResult();
        await batchTx.IsPersisted;
        Assert.False(todoMeta.Lookup(-2).HasValue);
        Assert.Equal([100, 200], todoMeta.Keys.Order());

        // 2. LiveTransactionContext: same Delete(-10) + Upsert(300) pairing inside multi-table Execute keeps -20 optimistic!
        var execStep1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExecStep2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var execTx = transactions.Execute(
            tx =>
            {
                tx.Insert(todos, new Todo(-10, "exec-draft-1"));
                tx.Insert(todos, new Todo(-20, "exec-draft-2"));
            },
            async ctx =>
            {
                ctx.WriteBatch(todos, b =>
                {
                    b.Delete(-10);
                    b.Upsert(new Todo(300, "exec-saved-1", ServerVersion: 1));
                });
                execStep1Done.TrySetResult();
                await allowExecStep2.Task;
                ctx.WriteBatch(todos, b =>
                {
                    b.Delete(-20);
                    b.Upsert(new Todo(400, "exec-saved-2", ServerVersion: 1));
                });
            });

        await Within(execStep1Done.Task);
        Assert.False(todoMeta.Lookup(-10).HasValue);
        Assert.True(todoMeta.Lookup(300).HasValue);
        Assert.False(todoMeta.Lookup(300).Value.IsOptimistic);
        Assert.True(todoMeta.Lookup(-20).HasValue);
        Assert.Equal("exec-draft-2", todoMeta.Lookup(-20).Value.Value.Title);
        Assert.True(todoMeta.Lookup(-20).Value.IsOptimistic);

        allowExecStep2.SetResult();
        await execTx.IsPersisted;
        Assert.False(todoMeta.Lookup(-20).HasValue);
        Assert.Equal([100, 200, 300, 400], todoMeta.Keys.Order());
    }

    [Fact]
    public async Task OnDemand_MultiTableExecute_AwaitsOffsetPageInsertAndLimitDeleteBackfillBeforeIsPersistedCompletes()
    {
        // Exercise Task.Yield() as well as both deterministic interleavings:
        // - mode 0: Task.Yield() fetches (natural thread-pool race between widened overlay subset and tight slot refresh).
        // - mode 1: widened overlay subset (Offset == null) finishes fast and disposes the tight Offset(2)/Limit(2) slot while its refresh is in flight.
        // - mode 2: tight Offset(2)/Limit(2) slot refresh finishes while widened overlay subset is still in flight, proving IsPersisted awaits the refresh.
        foreach (var mode in new[] { 0, 1, 2 })
        {
            var initialSyncDone = false;
            var serverRows = new ConcurrentDictionary<int, Todo>
            {
                [1] = new(1, "r1", ProjectId: 1, ServerVersion: 1),
                [2] = new(2, "r2", ProjectId: 1, ServerVersion: 1),
                [3] = new(3, "r3", ProjectId: 1, ServerVersion: 1),
            };

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(t => t.Id, t => t
                    .OnDemand()
                    .Fetch(
                        async (req, ct) =>
                        {
                            var subset = req.Subset!;
                            if (mode == 0)
                            {
                                await Task.Yield();
                            }
                            else if (Volatile.Read(ref initialSyncDone))
                            {
                                var isWidenedOverlayPull = subset.Offset is null && subset.Limit is > 2;
                                var delaySlow = mode == 1 ? !isWidenedOverlayPull : isWidenedOverlayPull;
                                await Task.Delay(delaySlow ? 25 : 5, ct);
                            }

                            IEnumerable<Todo> q = serverRows.Values.Where(r => r.ProjectId == 1).OrderBy(r => r.Id);
                            if (subset.Offset is > 0)
                            {
                                q = q.Skip(subset.Offset.Value);
                            }

                            if (subset.Limit is { } lim)
                            {
                                q = q.Take(lim);
                            }

                            return q.ToArray();
                        },
                        // PollInterval intentionally left null!
                        o => o.RefreshAfterMutations = false)
                    .Public());

            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

            var offsetPageQuery = table.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Offset(2).Limit(2);
            var offsetPageStatus = Assert.Single(offsetPageQuery.Sources);
            using var offsetPageCache = offsetPageQuery.AsObservableCache();

            var top2Query = table.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Limit(2);
            var top2Status = Assert.Single(top2Query.Sources);
            using var top2Cache = top2Query.AsObservableCache();

            await WaitUntil(() => offsetPageStatus.IsSynced && top2Status.IsSynced);
            Assert.Equal([3], offsetPageCache.Keys.Order());
            Assert.Equal([1, 2], top2Cache.Keys.Order());
            Volatile.Write(ref initialSyncDone, true);

            // 1. Execute insert with server-assigned ID 4 onto OrderBy(Id).Offset(2).Limit(2):
            // IsPersisted MUST NOT complete until the async offset page refresh has delivered [3, 4], and MUST NOT throw ObjectDisposedException if widened!
            var insertTx = transactions.Execute(
                tx => tx.Insert(table, new Todo(-1, "r4-via-execute", ProjectId: 1)),
                ctx =>
                {
                    var saved = new Todo(4, "r4-via-execute", ProjectId: 1, ServerVersion: 1);
                    serverRows[4] = saved;
                    ctx.WriteUpsert(table, saved);
                    return Task.CompletedTask;
                });

            await insertTx.IsPersisted;
            Assert.Equal([3, 4], offsetPageCache.Keys.Order());
            Assert.Equal("r4-via-execute", offsetPageCache.Lookup(4).Value.Title);
            Assert.False(offsetPageCache.Lookup(-1).HasValue);

            // 2. Execute delete on full Limit(2) window [1, 2]:
            // IsPersisted MUST NOT complete until Limit(2) has refreshed and backfilled [2, 3] (and Offset(2) shifted to [4])!
            var deleteTx = transactions.Execute(
                tx => tx.Delete(table, 1),
                ctx =>
                {
                    serverRows.TryRemove(1, out _);
                    ctx.WriteDelete(table, 1);
                    return Task.CompletedTask;
                });

            await deleteTx.IsPersisted;
            Assert.Equal([2, 3], top2Cache.Keys.Order());
            Assert.Equal([4], offsetPageCache.Keys.Order());
        }
    }

    [Fact]
    public async Task OnDemand_TableLevelDirectWrites_WithPollIntervalNull_ScheduleLimitDeleteBackfillAndOffsetPageInsertRefresh()
    {
        var serverRows = new ConcurrentDictionary<int, Todo>
        {
            [1] = new(1, "r1", ProjectId: 1, ServerVersion: 1),
            [2] = new(2, "r2", ProjectId: 1, ServerVersion: 1),
            [3] = new(3, "r3", ProjectId: 1, ServerVersion: 1),
        };

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .OnDemand()
                .Fetch((req, _) =>
                {
                    var subset = req.Subset!;
                    IEnumerable<Todo> q = serverRows.Values.Where(r => r.ProjectId == 1).OrderBy(r => r.Id);
                    if (subset.Offset is > 0)
                    {
                        q = q.Skip(subset.Offset.Value);
                    }

                    if (subset.Limit is { } lim)
                    {
                        q = q.Take(lim);
                    }

                    return Task.FromResult<IEnumerable<Todo>>(q.ToArray());
                })
                .Public());

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var top2Query = table.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Limit(2);
        var top2Status = Assert.Single(top2Query.Sources);
        using var top2Cache = top2Query.AsObservableCache();

        var offsetPageQuery = table.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Offset(2).Limit(2);
        var offsetPageStatus = Assert.Single(offsetPageQuery.Sources);
        using var offsetPageCache = offsetPageQuery.AsObservableCache();

        await WaitUntil(() => top2Status.IsSynced && offsetPageStatus.IsSynced);
        Assert.Equal([1, 2], top2Cache.Keys.Order());
        Assert.Equal([3], offsetPageCache.Keys.Order());

        // 1. Table-level WriteUpsert of id 4 while OrderBy(Id).Offset(2).Limit(2) shows [3] (PollInterval = null):
        var row4 = new Todo(4, "r4-pushed", ProjectId: 1, ServerVersion: 1);
        serverRows[4] = row4;
        table.WriteUpsert(row4);
        await WaitUntil(() => offsetPageCache.Keys.Order().SequenceEqual([3, 4]));
        Assert.Equal("r4-pushed", offsetPageCache.Lookup(4).Value.Title);

        // 2. Table-level WriteDelete(1) on OrderBy(Id).Limit(2) over [1, 2, 3, 4] (PollInterval = null):
        serverRows.TryRemove(1, out _);
        table.WriteDelete(1);
        await WaitUntil(() => top2Cache.Keys.Order().SequenceEqual([2, 3]) && offsetPageCache.Keys.Order().SequenceEqual([4]));
    }

    [Fact]
    public async Task OnDemand_WindowedLimitAndOffsetQueries_WithPollIntervalNull_RefreshOnPushedSortKeyChange()
    {
        var pulls = 0;
        var serverRows = new ConcurrentDictionary<int, Todo>
        {
            [1] = new(1, "p10", ProjectId: 1, ServerVersion: 10),
            [2] = new(2, "p20", ProjectId: 1, ServerVersion: 20),
            [3] = new(3, "p25", ProjectId: 1, ServerVersion: 25),
            [4] = new(4, "p40", ProjectId: 1, ServerVersion: 40),
        };

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .OnDemand()
                .Fetch(
                    (req, _) =>
                    {
                        Interlocked.Increment(ref pulls);
                        var subset = req.Subset!;
                        IEnumerable<Todo> q = serverRows.Values
                            .Where(r => r.ProjectId == 1)
                            .OrderBy(r => r.ServerVersion)
                            .ThenBy(r => r.Id);
                        if (subset.Offset is > 0)
                        {
                            q = q.Skip(subset.Offset.Value);
                        }

                        if (subset.Limit is { } lim)
                        {
                            q = q.Take(lim);
                        }

                        return Task.FromResult<IEnumerable<Todo>>(q.ToArray());
                    },
                    // PollInterval intentionally left null!
                    o => o.RefreshAfterMutations = false)
                .Public()
                .OnUpdate(ctx =>
                {
                    serverRows[ctx.Key] = ctx.Modified!;
                    ctx.WriteUpsert(ctx.Modified!);
                    return Task.CompletedTask;
                }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        // Top-2 by ServerVersion: [1(10), 2(20)]
        var top2Query = table.Where(r => r.ProjectId == 1).OrderBy(r => r.ServerVersion).ThenBy(r => r.Id).Limit(2);
        var top2Status = Assert.Single(top2Query.Sources);
        using var top2Cache = top2Query.AsObservableCache();

        // Offset(1).Limit(2) by ServerVersion: [2(20), 3(25)]
        var mid2Query = table.Where(r => r.ProjectId == 1).OrderBy(r => r.ServerVersion).ThenBy(r => r.Id).Offset(1).Limit(2);
        var mid2Status = Assert.Single(mid2Query.Sources);
        using var mid2Cache = mid2Query.AsObservableCache();

        await WaitUntil(() => top2Status.IsSynced && mid2Status.IsSynced);
        Assert.Equal([1, 2], top2Cache.Keys.Order());
        Assert.Equal([2, 3], mid2Cache.Keys.Order());

        // 0. Updating a NON-sort-key column (Title) on an existing row causes 0 extra network pulls!
        var pullsBeforeTitleEdit = Volatile.Read(ref pulls);
        serverRows[2] = serverRows[2] with { Title = "p20-renamed" };
        table.WriteUpsert(serverRows[2]);
        Assert.Equal("p20-renamed", top2Cache.Lookup(2).Value.Title);
        Assert.Equal("p20-renamed", mid2Cache.Lookup(2).Value.Title);
        Assert.Equal(pullsBeforeTitleEdit, Volatile.Read(ref pulls));

        // 1. Table-level WriteUpsert demotes key 1's pushed sort key (ServerVersion: 10 -> 99) on full Limit(2):
        // Top-2 refreshes to [2(20), 3(25)], and Offset(1).Limit(2) shifts to [3(25), 4(40)] once server ordering updates!
        // (Note: key 1 wasn't on mid2 [2, 3], so mid2 sees !knownOnPage and refreshes too!)
        serverRows[1] = serverRows[1] with { Title = "p99", ServerVersion = 99 };
        table.WriteUpsert(serverRows[1]);
        await WaitUntil(() => top2Cache.Keys.Order().SequenceEqual([2, 3]) && mid2Cache.Keys.Order().SequenceEqual([3, 4]));

        // 2. Mutation OnUpdate changes key 3's pushed sort key on Offset(1).Limit(2) (ServerVersion: 25 -> 5, moving before Offset 1):
        // Awaited before IsPersisted completes: Top-2 becomes [3(5), 2(20)] and Offset(1).Limit(2) shifts to [2(20), 4(40)]!
        await table.Update(3, r => r with { Title = "p5", ServerVersion = 5 }).IsPersisted;
        Assert.Equal([2, 3], top2Cache.Keys.Order());
        Assert.Equal([2, 4], mid2Cache.Keys.Order());
    }

    [Fact]
    public async Task OnDemand_PreFirstSnapshotTransactionWrites_OnLimitAndOffsetWindows_AwaitPostWriteRefreshBeforeIsPersistedCompletes()
    {
        // 1. Limit(2) insert while first subset fetch is held until after OnInsert's ctx.WriteUpsert:
        {
            var preWriteFetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePreWriteFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var postWriteRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePostWriteRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handlerWriteCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writeIssued = 0;

            var serverRows = new ConcurrentDictionary<int, Todo>
            {
                [10] = new(10, "r10", ProjectId: 1, ServerVersion: 1),
                [20] = new(20, "r20", ProjectId: 1, ServerVersion: 1),
            };

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(t => t.Id, t => t
                    .OnDemand()
                    .Fetch(
                        async (req, ct) =>
                        {
                            var subset = req.Subset!;
                            if (Volatile.Read(ref writeIssued) == 0)
                            {
                                var staleSnapshot = serverRows.Values.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).ToArray();
                                if (subset.Limit == 3)
                                {
                                    preWriteFetchStarted.TrySetResult();
                                }

                                await releasePreWriteFetch.Task.WaitAsync(ct);
                                return staleSnapshot.Take(subset.Limit ?? staleSnapshot.Length).ToArray();
                            }

                            postWriteRefreshStarted.TrySetResult();
                            await releasePostWriteRefresh.Task.WaitAsync(ct);
                            return serverRows.Values
                                .Where(r => r.ProjectId == 1)
                                .OrderBy(r => r.Id)
                                .Take(subset.Limit ?? int.MaxValue)
                                .ToArray();
                        },
                        o => o.RefreshAfterMutations = false)
                    .Public()
                    .OnInsert(async ctx =>
                    {
                        await preWriteFetchStarted.Task;
                        var saved = new Todo(0, "new-first-row", ProjectId: 1, ServerVersion: 1);
                        serverRows[0] = saved;
                        Volatile.Write(ref writeIssued, 1);
                        ctx.WriteUpsert(saved);
                        handlerWriteCompleted.TrySetResult();
                    }));

            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var top2Cache = table.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Limit(2).AsObservableCache();

            var insertTx = table.Insert(new Todo(-1, "new-first-row", ProjectId: 1));
            await Within(handlerWriteCompleted.Task);
            Assert.False(insertTx.IsPersisted.IsCompleted);

            // Release the held pre-write first fetch: the slot must schedule a post-write refresh and keep IsPersisted pending!
            releasePreWriteFetch.SetResult();
            await Within(postWriteRefreshStarted.Task);
            Assert.False(insertTx.IsPersisted.IsCompleted);

            releasePostWriteRefresh.SetResult();
            await Within(insertTx.IsPersisted);
            Assert.Equal([0, 10], top2Cache.Keys.Order());
            Assert.Equal("new-first-row", top2Cache.Lookup(0).Value.Title);
        }

        // 2. Offset(2).Limit(2) insert while first subset fetch is held until after handler write (tested both via OnInsert
        //    and via multi-table Execute writing directly to an unsynced Offset > 0 slot):
        foreach (var useCrossTableExecute in new[] { false, true })
        {
            var preWriteFetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePreWriteFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var postWriteRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePostWriteRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handlerWriteCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writeIssued = 0;

            var serverRows = new ConcurrentDictionary<int, Todo>
            {
                [1] = new(1, "r1", ProjectId: 1, ServerVersion: 1),
                [2] = new(2, "r2", ProjectId: 1, ServerVersion: 1),
                [3] = new(3, "r3", ProjectId: 1, ServerVersion: 1),
            };

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Project, int>(p => p.Id, t => t
                    .Fetch((_, _) => Task.FromResult<IEnumerable<Project>>([new Project(1, "P1")]), o => o.RefreshAfterMutations = false)
                    .Public())
                .AddTable<Todo, int>(t => t.Id, t => t
                    .OnDemand()
                    .Fetch(
                        async (req, ct) =>
                        {
                            var subset = req.Subset!;
                            if (Volatile.Read(ref writeIssued) == 0)
                            {
                                IEnumerable<Todo> stale = serverRows.Values.Where(r => r.ProjectId == 1).OrderBy(r => r.Id);
                                if (subset.Offset is > 0)
                                {
                                    stale = stale.Skip(subset.Offset.Value);
                                }

                                if (subset.Limit is { } staleLim)
                                {
                                    stale = stale.Take(staleLim);
                                }

                                var staleArr = stale.ToArray();
                                if (useCrossTableExecute ? subset.Offset == 2 : subset.Limit == 5)
                                {
                                    preWriteFetchStarted.TrySetResult();
                                }

                                await releasePreWriteFetch.Task.WaitAsync(ct);
                                return staleArr;
                            }

                            postWriteRefreshStarted.TrySetResult();
                            await releasePostWriteRefresh.Task.WaitAsync(ct);
                            IEnumerable<Todo> fresh = serverRows.Values.Where(r => r.ProjectId == 1).OrderBy(r => r.Id);
                            if (subset.Offset is > 0)
                            {
                                fresh = fresh.Skip(subset.Offset.Value);
                            }

                            if (subset.Limit is { } freshLim)
                            {
                                fresh = fresh.Take(freshLim);
                            }

                            return fresh.ToArray();
                        },
                        o => o.RefreshAfterMutations = false)
                    .Public()
                    .OnInsert(async ctx =>
                    {
                        await preWriteFetchStarted.Task;
                        var saved = new Todo(4, "r4-saved", ProjectId: 1, ServerVersion: 1);
                        serverRows[4] = saved;
                        Volatile.Write(ref writeIssued, 1);
                        ctx.WriteUpsert(saved);
                        handlerWriteCompleted.TrySetResult();
                    }));

            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
            var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
            using var projectCache = projects.Connect().AsObservableCache();
            await WaitUntil(() => projects.IsSynced);

            using var offsetCache = todos.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Offset(2).Limit(2).AsObservableCache();

            LiveTransaction tx;
            if (!useCrossTableExecute)
            {
                tx = todos.Insert(new Todo(-1, "r4-saved", ProjectId: 1));
            }
            else
            {
                await Within(preWriteFetchStarted.Task);
                tx = transactions.Execute(
                    b => b.Update(projects, 1, p => p with { Name = "P1-updated" }),
                    ctx =>
                    {
                        var saved = new Todo(4, "r4-saved", ProjectId: 1, ServerVersion: 1);
                        serverRows[4] = saved;
                        Volatile.Write(ref writeIssued, 1);
                        ctx.WriteUpsert(todos, saved);
                        ctx.WriteUpsert(projects, new Project(1, "P1-updated", Revision: 2));
                        handlerWriteCompleted.TrySetResult();
                        return Task.CompletedTask;
                    });
            }

            await Within(handlerWriteCompleted.Task);
            Assert.False(tx.IsPersisted.IsCompleted);

            // Release the held pre-write first fetch: follow-up post-write refresh starts, and IsPersisted remains pending!
            releasePreWriteFetch.SetResult();
            await Within(postWriteRefreshStarted.Task);
            Assert.False(tx.IsPersisted.IsCompleted);

            releasePostWriteRefresh.SetResult();
            await Within(tx.IsPersisted);
            Assert.Equal([3, 4], offsetCache.Keys.Order());
            Assert.Equal("r4-saved", offsetCache.Lookup(4).Value.Title);
        }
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

    [Fact]
    public async Task PacedMutations_DirectWritesAndRefetch_RetireMergedTransactionsWithoutFlicker()
    {
        var serverRows = new List<Todo> { new(1, "initial", ServerVersion: 0), new(2, "remove-me", ServerVersion: 0) };
        var fetchCalls = 0;

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(
                    (_, _) =>
                    {
                        Interlocked.Increment(ref fetchCalls);
                        lock (serverRows)
                        {
                            return Task.FromResult<IEnumerable<Todo>>(serverRows.ToArray());
                        }
                    },
                    o => o.RefreshAfterMutations = false)
                .Public());

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        var observedTitles = new List<(string Title, bool IsOptimistic)>();
        using var metaSub = table.ConnectWithMetadata().Subscribe(cs =>
        {
            foreach (var c in cs)
            {
                if (c.Key == 1 && c.Reason != ChangeReason.Remove)
                {
                    observedTitles.Add((c.Current.Value.Title, c.Current.IsOptimistic));
                }
            }
        });
        await WaitUntil(() => table.IsSynced);
        observedTitles.Clear();

        // 1. Debounced updates: two merged calls on key 1 retired by a single ctx.WriteUpsert with a server-normalized title.
        using var pacer = transactions.CreatePacedMutations<string>(
            onMutate: (title, tx) => tx.Update(table, 1, r => r with { Title = title }),
            persist: ctx =>
            {
                var latest = ctx.MutationsFor(table)[^1];
                var normalized = new Todo(1, latest.Modified!.Title.ToUpperInvariant(), ServerVersion: 1);
                ctx.WriteUpsert(table, normalized);
                return Task.CompletedTask;
            },
            strategy: LivePacingStrategy.Debounce(TimeSpan.FromMilliseconds(25)));

        var tx1 = pacer.Mutate("draft-1");
        var tx2 = pacer.Mutate("draft-2");
        await Task.WhenAll(tx1.IsPersisted, tx2.IsPersisted);

        // Must never bounce back to "draft-1" or "draft-2" after "DRAFT-2" lands:
        Assert.Equal(
            [("draft-1", true), ("draft-2", true), ("DRAFT-2", false)],
            observedTitles);
        Assert.Equal(1, Volatile.Read(ref fetchCalls));

        // 2. Debounced server-reassigned inserts + WriteDelete via ctx.WriteBatch:
        using var batchPacer = transactions.CreatePacedMutations<int>(
            onMutate: (tempId, tx) =>
            {
                if (tempId < 0)
                {
                    tx.Insert(table, new Todo(tempId, $"new-{tempId}"));
                }
                else
                {
                    tx.Delete(table, tempId);
                }
            },
            persist: ctx =>
            {
                ctx.WriteBatch(table, b =>
                {
                    b.Upsert(new Todo(101, "assigned-101", ServerVersion: 2));
                    b.Upsert(new Todo(102, "assigned-102", ServerVersion: 2));
                    b.Delete(2);
                });
                return Task.CompletedTask;
            },
            strategy: LivePacingStrategy.Debounce(TimeSpan.FromMilliseconds(25)));

        var b1 = batchPacer.Mutate(-1);
        var b2 = batchPacer.Mutate(-2);
        var b3 = batchPacer.Mutate(2);
        await Task.WhenAll(b1.IsPersisted, b2.IsPersisted, b3.IsPersisted);

        Assert.False(table.Lookup(-1).HasValue);
        Assert.False(table.Lookup(-2).HasValue);
        Assert.False(table.Lookup(2).HasValue);
        Assert.Equal("assigned-101", table.Lookup(101).Value.Title);
        Assert.Equal("assigned-102", table.Lookup(102).Value.Title);

        // 3. RefreshAsync on LivePacedContext:
        lock (serverRows)
        {
            serverRows.Clear();
            serverRows.Add(new Todo(1, "from-refetch", ServerVersion: 9));
        }

        using var refetchPacer = transactions.CreatePacedMutations<string>(
            onMutate: (title, tx) => tx.Update(table, 1, r => r with { Title = title }),
            persist: async ctx => await ctx.RefreshAsync(table),
            strategy: LivePacingStrategy.Queue());

        await refetchPacer.Mutate("optimistic-before-refetch").IsPersisted;
        Assert.Equal("from-refetch", table.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task FetchLiveSync_DisposedSynchronouslyFromOnError_StillDisposesInternalCancellationTokenSource()
    {
        var services = new ServiceCollection();
        await using var sp = services.BuildServiceProvider();
        var sync = new FetchLiveSync<Todo, int>(
            request: () => new FetchRequest(sp, new LiveContext(new ClaimsPrincipal())),
            scope: null,
            release: null,
            keySelector: static t => t.Id,
            fetch: static (_, _) => Task.FromException<IEnumerable<Todo>>(new HttpRequestException("terminal initial failure")),
            options: new LiveFetchOptions(),
            time: TimeProvider.System,
            seed: null);

        var ctsField = typeof(FetchLiveSync<Todo, int>).GetField("_disposeCts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var internalCts = (CancellationTokenSource)ctsField.GetValue(sync)!;
        var onErrorDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var sub = sync.Subscribe(System.Reactive.Observer.Create<SyncBatch<Todo, int>>(
            _ => { },
            _ =>
            {
                sync.DisposeAsync().AsTask().GetAwaiter().GetResult();
                onErrorDisposed.TrySetResult();
            }));

        await onErrorDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntil(() =>
        {
            try
            {
                _ = internalCts.Token;
                return false;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        });
    }

    [Fact]
    public async Task BeginDraft_AcrossMultipleFetchTables_CommitWithWriteBatch_RetiresAllStepOverlaysInSameTurn_WithZeroExtraRefetches()
    {
        var projectFetches = 0;
        var todoFetches = 0;
        var projectsStore = new Dictionary<int, Project>
        {
            [1] = new(1, "Alpha", Revision: 1),
        };
        var todosStore = new Dictionary<int, Todo>
        {
            [10] = new(10, "Initial", ProjectId: 1, Done: false, ServerVersion: 1),
        };

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Project, int>(p => p.Id, p => p.Fetch(
                async (_, _) =>
                {
                    Interlocked.Increment(ref projectFetches);
                    await Task.Yield();
                    lock (projectsStore)
                    {
                        return projectsStore.Values.OrderBy(x => x.Id).ToArray();
                    }
                },
                o => o.RefreshAfterMutations = false))
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(
                async (_, _) =>
                {
                    Interlocked.Increment(ref todoFetches);
                    await Task.Yield();
                    lock (todosStore)
                    {
                        return todosStore.Values.OrderBy(x => x.Id).ToArray();
                    }
                },
                o => o.RefreshAfterMutations = false));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var txRunner = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var projectsCache = projects.Connect().AsObservableCache();
        using var todosCache = todos.Connect().AsObservableCache();
        await WaitUntil(() => projects.IsSynced && todos.IsSynced);

        Assert.Equal(1, projectFetches);
        Assert.Equal(1, todoFetches);

        using var draft = txRunner.BeginDraft(async ctx =>
        {
            await Task.Yield();
            var savedProject = new Project(1, "Alpha v2", Revision: 2);
            var savedEditedTodo = new Todo(10, "Initial (done)", ProjectId: 1, Done: true, ServerVersion: 2);
            var savedCreatedTodo = new Todo(500, "Server-assigned from draft", ProjectId: 1, Done: false, ServerVersion: 1);

            lock (projectsStore)
            {
                projectsStore[1] = savedProject;
            }

            lock (todosStore)
            {
                todosStore[10] = savedEditedTodo;
                todosStore[500] = savedCreatedTodo;
            }

            ctx.WriteUpsert(projects, savedProject);
            ctx.WriteBatch(todos, b =>
            {
                b.Upsert(savedEditedTodo);
                b.Upsert(savedCreatedTodo);
            });
        });

        // Stage across two separate Mutate steps, including a client-side temporary ID (-1) reassigned to 500 by the server!
        draft.Mutate(tx =>
        {
            tx.Update(projects, 1, p => p with { Name = "Alpha v2" });
            tx.Insert(todos, new Todo(-1, "Client temp draft", ProjectId: 1, Done: false));
        });
        draft.Mutate(tx =>
        {
            tx.Update(todos, 10, t => t with { Done = true });
            tx.Update(todos, -1, t => t with { Title = "Client temp draft edited" });
        });

        Assert.Equal(2, todosCache.Count);
        Assert.True(todosCache.Lookup(-1).HasValue);

        await draft.CommitAsync();

        Assert.Equal(LiveTransactionState.Completed, draft.State);
        Assert.Equal(0, projects.PendingCount);
        Assert.Equal(0, todos.PendingCount);
        Assert.False(todosCache.Lookup(-1).HasValue); // Temp ID -1 retired cleanly in same turn!
        Assert.Equal("Server-assigned from draft", todosCache.Lookup(500).Value.Title);
        Assert.Equal(2, projectsCache.Lookup(1).Value.Revision);
        Assert.Equal(1, projectFetches);
        Assert.Equal(1, todoFetches);
    }

    private sealed class NoopBatchObserver : IObserver<SyncBatch<Todo, int>>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(SyncBatch<Todo, int> value)
        {
        }
    }
}
