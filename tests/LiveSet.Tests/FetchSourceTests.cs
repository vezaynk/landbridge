using System.Security.Claims;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LiveSet.Tests;

public sealed class FetchSourceTests
{
    private sealed class ScopedCounter : IDisposable
    {
        public bool IsDisposed { get; private set; }

        public string ReadActivePrefix()
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return "hello";
        }

        public void Dispose() => IsDisposed = true;
    }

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

        using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var recorder = new Recorder<Todo, int>(table.Connect());

        await WaitUntilAsync(() => table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal([1, 2], recorder.Items.Keys.Order());
        recorder.Clear();

        // Poll #2 returns identical rows -> EditDiff emits 0 change sets!
        time.Advance(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => Volatile.Read(ref calls) == 2);
        await Task.Delay(25);
        Assert.Empty(recorder.ChangeSets);

        // Poll #3 updates 1 row and deletes 1 row -> emits minimal diff (2 changes).
        serverRows = [new Todo(1, "ONE"), new Todo(3, "three")];
        time.Advance(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => recorder.Items.ContainsKey(3));
        Assert.Equal(3, Volatile.Read(ref calls));
        Assert.Equal("ONE", recorder.Items[1].Title);
        Assert.False(recorder.Items.ContainsKey(2));
        Assert.Equal("three", recorder.Items[3].Title);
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

        using (var firstSub = table.Connect().AsObservableCache())
        {
            await WaitUntilAsync(() => table.IsSynced);
            Assert.Equal(1, Volatile.Read(ref calls));
        }

        // Unsubscribed: advancing FakeTimeProvider by 60 seconds must NOT poll!
        for (var i = 0; i < 6; i++)
        {
            time.Advance(TimeSpan.FromSeconds(10));
            await Task.Yield();
        }

        Assert.Equal(1, Volatile.Read(ref calls));

        // Re-subscribing starts a fresh fetch immediately.
        using var secondSub = table.Connect().AsObservableCache();
        await WaitUntilAsync(() => secondSub.Count == 1 && secondSub.Lookup(1).Value.Title == "v2");
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Fetch_MutationRefetchAsync_WaitsForFetchStartedAfterMutationCommit_NotStaleInFlightFetch()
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
                            // Snapshot BEFORE the POST commits, then stall mid-flight!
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
                    o => o.PollEvery(TimeSpan.FromSeconds(5)))
                .OnUpdate(async ctx =>
                {
                    // Commit write to backend while Fetch #2 (stale!) is already in flight.
                    lock (serverTodos)
                    {
                        serverTodos[0] = ctx.Modified!;
                    }

                    await ctx.RefetchAsync();
                }));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var recorder = new Recorder<Todo, int>(table.Connect());

        await WaitUntilAsync(() => table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref fetchCall));

        // Trigger background Poll #2 and wait until it has captured the stale pre-mutation snapshot.
        time.Advance(TimeSpan.FromSeconds(5));
        await AsyncAssert.Within(stalePollStarted.Task);

        // Perform optimistic Update(1 -> Done: true). Its OnUpdate commits to serverTodos and calls ctx.RefetchAsync().
        var tx = table.Update(1, row => row with { Done = true });
        Assert.True(recorder.Items[1].Done);

        // Give OnUpdate a moment to enter ctx.RefetchAsync(), then let the stale Poll #2 finish.
        await Task.Delay(25);
        Assert.False(tx.IsPersisted.IsCompleted);
        recorder.Clear();

        releaseStalePoll.SetResult();

        // RefetchAsync MUST wait for Fetch #3 (started after RefetchAsync), so the optimistic row NEVER flickers back to Done: false!
        await AsyncAssert.Within(tx.IsPersisted);
        Assert.Equal(3, Volatile.Read(ref fetchCall));
        Assert.True(recorder.Items[1].Done);
        Assert.Empty(recorder.ChangeSets);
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
        await WaitUntilAsync(() => table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref fetchCalls));

        // Start Refresh #1 (fetch #2) and pause it mid-flight, then queue 10 concurrent RefreshAsync calls:
        // all 10 must coalesce into a single follow-up backend request (fetch #3) rather than 10 separate requests.
        var firstRefresh = table.RefreshAsync();
        await AsyncAssert.Within(fetchEntered.Task);

        var coalescedRefreshes = Enumerable.Range(0, 10).Select(_ => table.RefreshAsync()).ToArray();
        fetchGate.SetResult();
        await AsyncAssert.Within(firstRefresh);
        await AsyncAssert.Within(Task.WhenAll(coalescedRefreshes));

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

        await WaitUntilAsync(() => table.Error is not null);
        Assert.IsType<HttpRequestException>(table.Error);
        Assert.False(table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref calls));

        // Backend recovers; explicit RefreshAsync reconnects the terminated collection and syncs cleanly!
        shouldFail = false;
        await AsyncAssert.Within(table.RefreshAsync());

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

        await WaitUntilAsync(() => table.IsSynced);
        Assert.Equal("v1", cache.Lookup(1).Value.Title);

        // Explicit RefreshAsync during outage throws immediately to caller, yet keeps stale v1 rows and IsSynced == true!
        failPoll = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => table.RefreshAsync());
        Assert.True(table.IsSynced);
        Assert.Null(table.Error);
        Assert.Equal("v1", cache.Lookup(1).Value.Title);
        Assert.Single(pollErrors);

        // Next scheduled poll succeeds and updates rows seamlessly!
        failPoll = false;
        time.Advance(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => cache.Lookup(1).Value.Title == "v3");
        Assert.True(table.IsSynced);
    }

    [Fact]
    public async Task Fetch_UserDependent_UpdatesPrincipalOnSameKeyTokenRefresh_AndMaterializesDeferredEnumerableBeforeScopeDispose()
    {
        var disposedScopes = new List<ScopedCounter>();
        var services = new ServiceCollection();
        services.AddScoped<TestIdentity>();
        services.AddScoped<ILiveIdentity>(sp => sp.GetRequiredService<TestIdentity>());
        services.AddScoped<ScopedCounter>();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Fetch(
                user => user.Identity?.Name ?? "anon",
                async (sp, user, _) =>
                {
                    var scoped = sp.GetRequiredService<ScopedCounter>();
                    lock (disposedScopes)
                    {
                        disposedScopes.Add(scoped);
                    }

                    await Task.Yield();
                    return YieldDeferred(scoped, user);
                }).Shared());

        static IEnumerable<Todo> YieldDeferred(ScopedCounter scoped, ClaimsPrincipal user)
        {
            var prefix = scoped.ReadActivePrefix();
            var who = user.Identity?.Name ?? "anon";
            var token = user.FindFirst("token")?.Value ?? "none";
            yield return new Todo(1, $"{prefix}-{who}:{token}");
        }

        using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        var sourceStore = root.GetRequiredService<ILiveCollectionSource<Todo, int>>();
        Assert.Throws<InvalidOperationException>(() => sourceStore.Acquire(new LiveSourceRef("fetch:unseeded")));

        using var scope = root.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<TestIdentity>();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        identity.Set(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice"), new Claim("token", "t1")], "test")));
        using var cache = table.Connect().AsObservableCache();

        await WaitUntilAsync(() => table.IsSynced);
        Assert.Equal("hello-alice:t1", cache.Lookup(1).Value.Title);
        Assert.All(disposedScopes, s => Assert.True(s.IsDisposed));

        // Same keyForUser ("alice") with refreshed token ("t2"): next refresh uses the updated ClaimsPrincipal!
        identity.Set(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice"), new Claim("token", "t2")], "test")));
        await AsyncAssert.Within(table.RefreshAsync());
        Assert.Equal("hello-alice:t2", cache.Lookup(1).Value.Title);

        identity.Set(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "bob"), new Claim("token", "b1")], "test")));
        await WaitUntilAsync(() => cache.Lookup(1).HasValue && cache.Lookup(1).Value.Title == "hello-bob:b1");
    }

    [Fact]
    public async Task Fetch_InitialFailure_MutationRefetchAsyncReconnects_AndTerminatedDisposeAsyncDoesNotThrow()
    {
        var shouldFail = true;
        var serverRows = new List<Todo>();

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .Fetch(async (_, _) =>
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
                })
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

        await WaitUntilAsync(() => table.Error is not null);
        Assert.False(table.IsSynced);

        // Backend comes back up; a mutation's ctx.RefetchAsync() reconnects the terminated collection and hands off cleanly!
        shouldFail = false;
        await AsyncAssert.Within(table.Insert(new Todo(10, "inserted-after-recovery")).IsPersisted);
        Assert.Null(table.Error);
        Assert.True(table.IsSynced);
        Assert.Equal("inserted-after-recovery", Assert.Single(cache.Items).Title);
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

        Assert.True(seeding.TrySeed(new LiveSeed<Todo>(
            FetchLiveSource<Todo, int>.DefaultKey,
            "fetch",
            [new LiveSeedRow<Todo>("1", new Todo(1, "from-ssr-seed"))])));

        using var cache = table.Connect().AsObservableCache();

        // Hydrated synchronously at frame 0 before revalidateGate opens!
        Assert.True(table.IsSynced);
        Assert.Equal("from-ssr-seed", cache.Lookup(1).Value.Title);

        // Background revalidation updates seamlessly once server responds.
        revalidateGate.SetResult();
        await WaitUntilAsync(() => cache.Lookup(1).Value.Title == "fresh-from-server");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var iterations = timeoutMs / 10;
        for (var i = 0; i < iterations && !predicate(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(predicate(), "Condition did not become true within timeout.");
    }
}
