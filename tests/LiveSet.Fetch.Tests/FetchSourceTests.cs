using System.Net.Http;
using System.Reactive.Linq;
using DynamicData;
using LiveSet.Fetch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LiveSet.Fetch.Tests;

public sealed class FetchSourceTests
{
    private sealed record Todo(int Id, string Title, bool Done = false);

    [Fact]
    public async Task Fetch_InitialLoad_EditDiffSuppression_AndPeriodicPollingWithFakeTimeProvider()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var calls = 0;
        Todo[] serverRows = [new Todo(1, "one"), new Todo(2, "two")];

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(
                async (_, ct) =>
                {
                    Interlocked.Increment(ref calls);
                    await Task.Yield();
                    ct.ThrowIfCancellationRequested();
                    return serverRows.ToArray();
                },
                o => o.PollEvery(TimeSpan.FromSeconds(10))));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var changes = new List<IChangeSet<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        using var recorded = table.Connect().Skip(1).Subscribe(changes.Add);

        await WaitUntil(() => table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal([1, 2], cache.Keys.Order());
        changes.Clear();

        time.Advance(TimeSpan.FromSeconds(10));
        await WaitUntil(() => Volatile.Read(ref calls) == 2);
        await Task.Delay(25);
        Assert.Empty(changes);

        serverRows = [new Todo(1, "ONE"), new Todo(3, "three")];
        time.Advance(TimeSpan.FromSeconds(10));
        await WaitUntil(() => cache.Lookup(3).HasValue);
        Assert.Equal(3, Volatile.Read(ref calls));
        Assert.Equal("ONE", cache.Lookup(1).Value.Title);
        Assert.False(cache.Lookup(2).HasValue);
        Assert.Equal("three", cache.Lookup(3).Value.Title);
    }

    [Fact]
    public async Task Fetch_StopsPollingWhenLastSubscriberUnsubscribes_AndResumesOnReconnect()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var calls = 0;

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(
                (_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult<IEnumerable<Todo>>([new Todo(1, $"v{calls}")]);
                },
                o => o.PollEvery(TimeSpan.FromSeconds(5))));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        using (var first = table.Connect().AsObservableCache())
        {
            await WaitUntil(() => table.IsSynced);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal("v1", first.Lookup(1).Value.Title);
        }

        for (var i = 0; i < 6; i++)
        {
            time.Advance(TimeSpan.FromSeconds(10));
            await Task.Yield();
        }

        Assert.Equal(1, Volatile.Read(ref calls));

        using var second = table.Connect().AsObservableCache();
        await WaitUntil(() => second.Lookup(1).HasValue && second.Lookup(1).Value.Title == "v2");
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Fetch_MutationRefetchAsync_WaitsForFetchStartedAfterTheWrite_NotTheStaleInFlightFetch()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var stalePollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStalePoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTodos = new List<Todo> { new(1, "initial", Done: false) };
        var fetchCall = 0;

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(
                    async (_, _) =>
                    {
                        var currentCall = Interlocked.Increment(ref fetchCall);
                        if (currentCall == 2)
                        {
                            var staleSnapshot = serverTodos.ToArray();
                            stalePollStarted.TrySetResult();
                            await releaseStalePoll.Task;
                            return staleSnapshot;
                        }

                        await Task.Yield();
                        lock (serverTodos)
                        {
                            return serverTodos.ToArray();
                        }
                    },
                    o => o.PollEvery(TimeSpan.FromSeconds(5)),
                    refetchAfterMutations: false)
                .OnUpdate(async ctx =>
                {
                    lock (serverTodos)
                    {
                        serverTodos[0] = ctx.Modified!;
                    }

                    await ctx.RefetchAsync();
                }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var changes = new List<IChangeSet<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        using var recorded = table.Connect().Skip(1).Subscribe(changes.Add);

        await WaitUntil(() => table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref fetchCall));

        time.Advance(TimeSpan.FromSeconds(5));
        await Within(stalePollStarted.Task);

        var tx = table.Update(1, row => row with { Done = true });
        Assert.True(cache.Lookup(1).Value.Done);

        await Task.Delay(25);
        Assert.False(tx.IsPersisted.IsCompleted);
        changes.Clear();

        releaseStalePoll.SetResult();

        await Within(tx.IsPersisted);
        Assert.Equal(3, Volatile.Read(ref fetchCall));
        Assert.True(cache.Lookup(1).Value.Done);
        Assert.Empty(changes);
        Assert.Equal(0, table.PendingCount);
    }

    [Fact]
    public async Task Fetch_ConcurrentRefreshAsyncCalls_CoalesceIntoSingleBackendRequest()
    {
        var fetchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchCalls = 0;

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(async (_, _) =>
            {
                var n = Interlocked.Increment(ref fetchCalls);
                if (n == 2)
                {
                    fetchEntered.TrySetResult();
                    await fetchGate.Task;
                }

                return [new Todo(1, $"call-{n}")];
            }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref fetchCalls));

        var firstRefresh = table.RefreshAsync();
        await Within(fetchEntered.Task);

        var coalesced = Enumerable.Range(0, 10).Select(_ => table.RefreshAsync()).ToArray();
        fetchGate.SetResult();
        await Within(firstRefresh);
        await Within(Task.WhenAll(coalesced));

        Assert.Equal(3, Volatile.Read(ref fetchCalls));
        Assert.Equal("call-3", cache.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task Fetch_InitialFailure_SurfacesError_AndRefreshAsyncReconnectsAndRecovers()
    {
        var shouldFail = true;
        var calls = 0;

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(async (_, _) =>
            {
                Interlocked.Increment(ref calls);
                await Task.Yield();
                if (shouldFail)
                {
                    throw new HttpRequestException("503 Service Unavailable");
                }

                return [new Todo(1, "recovered")];
            }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        await WaitUntil(() => table.Error is not null);
        Assert.IsType<HttpRequestException>(table.Error);
        Assert.False(table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref calls));

        shouldFail = false;
        await Within(table.RefreshAsync());

        Assert.Null(table.Error);
        Assert.True(table.IsSynced);
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.Equal("recovered", Assert.Single(cache.Items).Title);
    }

    [Fact]
    public async Task Fetch_TransientPollError_KeepsStaleRowsAndContinuesPolling_WhileFaultingExplicitRefresh()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var failPoll = false;
        var pollErrors = new List<Exception>();
        var calls = 0;

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(
                async (_, _) =>
                {
                    var c = Interlocked.Increment(ref calls);
                    await Task.Yield();
                    if (failPoll)
                    {
                        throw new HttpRequestException("transient blip");
                    }

                    return [new Todo(1, $"v{c}")];
                },
                o =>
                {
                    o.PollEvery(TimeSpan.FromSeconds(5));
                    o.OnPollError = pollErrors.Add;
                }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        await WaitUntil(() => table.IsSynced);
        Assert.Equal("v1", cache.Lookup(1).Value.Title);

        failPoll = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => table.RefreshAsync());
        Assert.True(table.IsSynced);
        Assert.Null(table.Error);
        Assert.Equal("v1", cache.Lookup(1).Value.Title);
        Assert.Single(pollErrors);

        failPoll = false;
        time.Advance(TimeSpan.FromSeconds(5));
        await WaitUntil(() => cache.Lookup(1).Value.Title == "v3");
        Assert.True(table.IsSynced);
    }

    [Fact]
    public async Task Fetch_InitialFailure_MutationRefetchAsyncReconnects()
    {
        var shouldFail = true;
        var serverRows = new List<Todo>();

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(
                    async (_, _) =>
                    {
                        await Task.Yield();
                        if (shouldFail)
                        {
                            throw new HttpRequestException("503 offline");
                        }

                        lock (serverRows)
                        {
                            return serverRows.ToArray();
                        }
                    },
                    refetchAfterMutations: false)
                .OnInsert(async ctx =>
                {
                    lock (serverRows)
                    {
                        serverRows.Add(ctx.Modified!);
                    }

                    await ctx.RefetchAsync();
                }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        await WaitUntil(() => table.Error is not null);
        Assert.False(table.IsSynced);

        shouldFail = false;
        await Within(table.Insert(new Todo(10, "inserted-after-recovery")).IsPersisted);
        Assert.Null(table.Error);
        Assert.True(table.IsSynced);
        Assert.Equal("inserted-after-recovery", Assert.Single(cache.Items).Title);
    }

    [Fact]
    public async Task Fetch_AutoRefetch_DropsTheOptimisticRowOnlyAfterThePull()
    {
        var calls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new List<Todo> { new(1, "a") };
        var sawOptimistic = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(async (_, _) =>
                {
                    var n = Interlocked.Increment(ref calls);
                    if (n == 2)
                    {
                        await release.Task;
                    }

                    lock (server)
                    {
                        return server.ToArray();
                    }
                })
                .OnUpdate(ctx =>
                {
                    lock (server)
                    {
                        server[0] = ctx.Modified!;
                    }

                    sawOptimistic.TrySetResult();
                    return Task.CompletedTask;
                }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => table.IsSynced);

        var tx = table.Update(1, row => row with { Title = "b" });
        await Within(sawOptimistic.Task);
        Assert.False(tx.IsPersisted.IsCompleted);
        Assert.Equal("b", cache.Lookup(1).Value.Title);

        release.SetResult();
        await Within(tx.IsPersisted);
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.Equal("b", cache.Lookup(1).Value.Title);
        Assert.Equal(0, table.PendingCount);
    }

    [Fact]
    public async Task Fetch_RefetchAfterMutationsFalse_DoesNotPullAgain()
    {
        var calls = 0;
        var server = new List<Todo> { new(1, "a") };

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(
                    (_, _) =>
                    {
                        Interlocked.Increment(ref calls);
                        lock (server)
                        {
                            return Task.FromResult<IEnumerable<Todo>>(server.ToArray());
                        }
                    },
                    refetchAfterMutations: false)
                .OnUpdate(ctx =>
                {
                    lock (server)
                    {
                        server[0] = ctx.Modified!;
                    }

                    return Task.CompletedTask;
                }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => table.IsSynced);

        await Within(table.Update(1, row => row with { Title = "b" }).IsPersisted);
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal("a", cache.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task Fetch_PrerenderSeed_HydratesImmediatelyAndRevalidatesInBackground()
    {
        var revalidateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(async (_, _) =>
            {
                await revalidateGate.Task;
                return [new Todo(1, "fresh-from-server")];
            }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var seeding = (ILiveTableSeeding<Todo>)table;

        // An unauthenticated Fetch table resolves fetch:user:anonymous. The anonymous user emits during TrySeed, so
        // the key is already known and a matching seed is kept for the first attach.
        Assert.True(seeding.TrySeed(new LiveSeed<Todo>(
            "fetch:user:anonymous",
            "fetch",
            [new LiveSeedRow<Todo>("1", new Todo(1, "from-ssr-seed"))])));

        using var cache = table.Connect().AsObservableCache();

        Assert.True(table.IsSynced);
        Assert.Equal("fetch:user:anonymous", table.SourceKey);
        Assert.Equal("from-ssr-seed", cache.Lookup(1).Value.Title);

        revalidateGate.SetResult();
        await WaitUntil(() => cache.Lookup(1).Value.Title == "fresh-from-server");
    }

    [Fact]
    public async Task Fetch_PrerenderSeed_IsNotReplayedToAnotherScopeSharingThePull()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(async (_, _) =>
            {
                await gate.Task;
                return [new Todo(1, "from-server")];
            }));

        using var root = services.BuildServiceProvider();
        using var seededScope = root.CreateScope();
        var seeded = seededScope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        // The seed comes from one circuit's persisted component state, which the browser supplies.
        Assert.True(((ILiveTableSeeding<Todo>)seeded).TrySeed(new LiveSeed<Todo>(
            "fetch:user:anonymous",
            "fetch",
            [new LiveSeedRow<Todo>("1", new Todo(1, "poison"))])));
        using var seededRows = seeded.Connect().AsObservableCache();
        Assert.True(seeded.IsSynced);
        Assert.Equal("poison", seededRows.Lookup(1).Value.Title); // the seeding table starts from its own seed

        using var otherScope = root.CreateScope();
        var other = otherScope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var otherRows = other.Connect().AsObservableCache();
        Assert.Equal(seeded.SourceKey, other.SourceKey); // one shared pull
        Assert.False(other.IsSynced);
        Assert.Equal(0, otherRows.Count);
        Assert.Null(((ILiveTableSeeding<Todo>)other).CreateSeed());

        gate.SetResult();
        await WaitUntil(() => other.IsSynced && seededRows.Lookup(1).Value.Title == "from-server");
        Assert.Equal("from-server", otherRows.Lookup(1).Value.Title);
    }

    [Theory]
    [InlineData(true)] // the seeded scope creates the pull, another joins during its first pull
    [InlineData(false)] // an unseeded scope creates the pull, a seeded one joins during its first pull
    public async Task Fetch_PrerenderSeed_AFailedFirstPull_KeepsTheSeededTable_AndFailsOnlyTheTableWithNothing(bool seededFirst)
    {
        var calls = 0;
        var firstCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(async (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    await firstCall.Task;
                    throw new HttpRequestException("offline");
                }

                return [new Todo(1, "from-server")];
            }));

        using var root = services.BuildServiceProvider();
        using var seededScope = root.CreateScope();
        using var otherScope = root.CreateScope();
        var seeded = seededScope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var other = otherScope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        Assert.True(((ILiveTableSeeding<Todo>)seeded).TrySeed(new LiveSeed<Todo>(
            "fetch:user:anonymous",
            "fetch",
            [new LiveSeedRow<Todo>("1", new Todo(1, "from-ssr-seed"))])));

        IObservableCache<Todo, int> seededRows, otherRows;
        if (seededFirst)
        {
            seededRows = seeded.Connect().AsObservableCache();
            otherRows = other.Connect().AsObservableCache();
        }
        else
        {
            otherRows = other.Connect().AsObservableCache();
            await WaitUntil(() => Volatile.Read(ref calls) == 1); // the unseeded scope's pull is in flight
            seededRows = seeded.Connect().AsObservableCache();
        }

        using (seededRows)
        using (otherRows)
        {
            Assert.True(seeded.IsSynced);
            firstCall.SetResult(); // the first pull fails

            // The table with nothing learns of it (its WaitForLoadAsync ends); the seeded one keeps its seed, synced.
            await WaitUntil(() => other.Error is not null);
            Assert.IsType<HttpRequestException>(other.Error);
            Assert.False(other.IsSynced);
            Assert.True(seeded.IsSynced);
            Assert.Null(seeded.Error);
            Assert.Equal("from-ssr-seed", seededRows.Lookup(1).Value.Title);

            // The shared pull is still running: a refresh reaches the seeded table.
            await seeded.RefreshAsync();
            await WaitUntil(() => seededRows.Lookup(1).Value.Title == "from-server");
            Assert.Null(seeded.Error);
        }

        // The failed table observed again gets the pull's rows (no poll interval: the replay serves it).
        using var again = other.Connect().AsObservableCache();
        await WaitUntil(() => other.IsSynced);
        Assert.Equal("from-server", again.Lookup(1).Value.Title);
        Assert.Null(other.Error);
    }

    [Fact]
    public async Task Fetch_PrerenderSeed_WithoutRevalidation_DoesNotHoldBackAScopeWithoutTheSeed()
    {
        var calls = 0;
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(
                (_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult<IEnumerable<Todo>>([new Todo(1, "from-server")]);
                },
                options => options.RevalidateSeed = false));

        using var root = services.BuildServiceProvider();
        using var seededScope = root.CreateScope();
        var seeded = seededScope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        Assert.True(((ILiveTableSeeding<Todo>)seeded).TrySeed(new LiveSeed<Todo>(
            "fetch:user:anonymous",
            "fetch",
            [new LiveSeedRow<Todo>("1", new Todo(1, "from-ssr-seed"))])));
        using var seededRows = seeded.Connect().AsObservableCache();
        Assert.True(seeded.IsSynced);
        await Task.Delay(50);
        Assert.Equal(0, Volatile.Read(ref calls)); // the seeding scope alone doesn't revalidate

        using var otherScope = root.CreateScope();
        var other = otherScope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var otherRows = other.Connect().AsObservableCache();
        await WaitUntil(() => other.IsSynced);
        Assert.Equal("from-server", otherRows.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task Fetch_Reconnect_KeepsTheRowsWhileTheFreshPullRuns_AndWhenItFails()
    {
        var calls = 0;
        Exception? failWith = null;
        TaskCompletionSource? hold = null;
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(
                async (_, _) =>
                {
                    var c = Interlocked.Increment(ref calls);
                    await Task.Yield();
                    if (Volatile.Read(ref hold) is { } h)
                    {
                        await h.Task;
                    }

                    if (Volatile.Read(ref failWith) is { } e)
                    {
                        throw e;
                    }

                    return [new Todo(1, $"v{c}")];
                },
                o => o.KeepStaleOnPollError = false));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => table.IsSynced);

        // The source ends on a failed pull; its rows stay.
        Volatile.Write(ref failWith, new HttpRequestException("ended"));
        await Assert.ThrowsAsync<HttpRequestException>(() => table.RefreshAsync());
        await WaitUntil(() => table.Error is not null);
        Assert.Equal("v1", cache.Lookup(1).Value.Title);

        // The next refresh reconnects. While the fresh source's first pull runs, and after it fails, the rows stay.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref hold, gate);
        Volatile.Write(ref failWith, new HttpRequestException("still down"));
        var refresh = table.RefreshAsync();
        await WaitUntil(() => Volatile.Read(ref calls) == 3);
        Assert.Equal("v1", cache.Lookup(1).Value.Title);

        gate.SetResult();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Within(refresh));
        Assert.Equal("still down", error.Message);
        Assert.Equal("v1", cache.Lookup(1).Value.Title);
        Assert.Equal("still down", table.Error!.Message);
    }

    [Fact]
    public async Task Fetch_ANullPull_IsAFailedPull_NotAnEmptyTable()
    {
        var returnNull = false;
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch((_, _) =>
                Task.FromResult<IEnumerable<Todo>>(Volatile.Read(ref returnNull) ? null! : [new Todo(1, "a")])));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => table.IsSynced);

        Volatile.Write(ref returnNull, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Within(table.RefreshAsync()));
        Assert.Equal("a", cache.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task Fetch_VisibleWhenStrippedSeed_StillFetchesWhenRevalidateSeedIsFalse()
    {
        var calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(
                async (_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    await gate.Task;
                    return [new Todo(1, "fetched")];
                },
                o => o.RevalidateSeed = false).Public());

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var seeding = (ILiveTableSeeding<Todo>)table;
        // A seed stripped by VisibleWhen has ResumeToken == null.
        Assert.True(seeding.TrySeed(new LiveSeed<Todo>(FetchLiveSetExtensions.DefaultKey, ResumeToken: null, [new LiveSeedRow<Todo>("1", new Todo(1, "seeded"))])));
        using var cache = table.Connect().AsObservableCache();

        await WaitUntil(() => Volatile.Read(ref calls) == 1);
        Assert.Null(seeding.CreateSeed()?.ResumeToken);

        gate.SetResult();
        await WaitUntil(() => cache.Lookup(1).HasValue && cache.Lookup(1).Value.Title == "fetched");
        Assert.Equal("fetch", seeding.CreateSeed()?.ResumeToken);
    }

    [Fact]
    public async Task Fetch_OverriddenByLocal_DoesNotWrapHandlersWithRefetch()
    {
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch((_, _) => Task.FromResult<IEnumerable<Todo>>([]))
                .Local([new Todo(1, "local")]));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        await Within(table.Insert(new Todo(2, "second")).IsPersisted);
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public async Task Fetch_RefreshAsync_WaitsForDelayedContext_AndFailsOnDispose()
    {
        var contextSubject = new System.Reactive.Subjects.Subject<LiveContext>();
        var holdFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var services = new ServiceCollection();
        services.AddSingleton<ILiveContext>(new SubjectLiveContext(contextSubject));
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .VisibleWhen((_, _) => true)
                .Fetch(async (_, ct) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        return [new Todo(1, "first")];
                    }

                    await holdFetch.Task.WaitAsync(ct);
                    return [new Todo(1, "second")];
                }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var refresh1 = table.RefreshAsync();
        await Task.Delay(25);
        Assert.False(refresh1.IsCompleted);

        contextSubject.OnNext(new LiveContext(new System.Security.Claims.ClaimsPrincipal()));
        await Within(refresh1);

        var refresh2 = table.RefreshAsync();
        await WaitUntil(() => Volatile.Read(ref calls) == 2);
        scope.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Within(refresh2));
    }

    [Fact]
    public async Task Fetch_DeliveryProbe_PreservesSiblingOverlayDuringRefetch()
    {
        var rows = new List<Todo> { new(1, "init") };
        var serverGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch((_, _) => Task.FromResult<IEnumerable<Todo>>([.. rows]))
                .OnUpdate(async ctx =>
                {
                    if (ctx.Modified!.Title == "first")
                    {
                        rows[0] = ctx.Modified;
                    }
                    else
                    {
                        await serverGate.Task;
                        rows[0] = ctx.Modified;
                    }
                }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => table.IsSynced);

        var tx1 = table.Update(1, r => r with { Title = "first" });
        var tx2 = table.Update(1, r => r with { Title = "second" });
        await Within(tx1.IsPersisted);
        // tx2's optimistic overlay must still be visible on top of tx1's refetched state.
        Assert.Equal("second", cache.Lookup(1).Value.Title);

        serverGate.SetResult();
        await Within(tx2.IsPersisted);
        Assert.Equal("second", cache.Lookup(1).Value.Title);
    }

    private sealed class SubjectLiveContext(IObservable<LiveContext> stream) : ILiveContext
    {
        public IObservable<LiveContext> Context => stream;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(5);
        }
    }

    private static async Task Within(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(5000));
        Assert.True(finished == task, "Timed out waiting for the task.");
        await task;
    }
}
