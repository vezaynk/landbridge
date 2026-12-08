using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading.Channels;
using DynamicData;
using ElectricSql;
using ElectricSql.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.ElectricSql.Tests;

/// <summary>
/// The connector through LiveSet's pool and tables via DI (spec §12.5): pool sharing, re-acquiring from the cached shape,
/// identity isolation. Needs the core's <c>AddLiveSet</c>.
/// </summary>
[Trait("Phase", "Integration")]
public sealed class ElectricLiveTableIntegrationTests
{
    private static readonly ShapeDefinition<FakeRunnerRow> Runners = ShapeDefinition.ForTable("runners", typeInfo: TestElectricJsonContext.Default.FakeRunnerRow);

    private static ShapeDefinition<FakeRunnerRow> OwnedBy(ClaimsPrincipal user) =>
        ShapeDefinition.ForTable("runners", "owner_id = $1", [user.FindFirstValue("sub") ?? "anonymous"], TestElectricJsonContext.Default.FakeRunnerRow);

    private static ClaimsPrincipal User(string sub) => new(new ClaimsIdentity([new Claim("sub", sub)], "test"));

    [Fact]
    public async Task ScopesWithEqualShapes_ShareOneCollection_AndOneStream()
    {
        await using var electric = await PerUserElectric.StartAsync();
        var a = electric.Add("shared", "alpha");
        await using var client = electric.CreateClient();
        await using var sp = BuildServices(client, t => t.Shape(Runners).Shared());

        await using var scope1 = sp.CreateAsyncScope();
        await using var scope2 = sp.CreateAsyncScope();
        var t1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();
        var t2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();
        using var c1 = t1.Connect().AsObservableCache();
        using var c2 = t2.Connect().AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => c1.Count == 1 && c2.Count == 1 && t1.IsSynced && t2.IsSynced);

        var singleton = sp.GetRequiredService<ILiveCollection<FakeRunnerRow, Guid>>();
        Assert.True(singleton.Lookup(a).HasValue);
        Assert.Same(c1.Lookup(a).Value, c2.Lookup(a).Value); // rows are shared by reference
        Assert.Equal(1, electric.InitialRequests);
        Assert.Equal(1, client.GetShape(Runners).SubscriberCount);
    }

    [Fact]
    public async Task PerScopeTables_KeepTheirOwnRows_ButShareOneElectricStream()
    {
        await using var electric = await PerUserElectric.StartAsync();
        var a = electric.Add("shared", "alpha");
        await using var client = electric.CreateClient();
        await using var sp = BuildServices(client, t => t.Shape(Runners));

        await using var scope1 = sp.CreateAsyncScope();
        await using var scope2 = sp.CreateAsyncScope();
        var t1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();
        var t2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();
        using var c1 = t1.Connect().AsObservableCache();
        using var c2 = t2.Connect().AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => c1.Count == 1 && c2.Count == 1 && t1.IsSynced && t2.IsSynced);

        // Each scope has its own collection, but the Electric client caches the shape: one request, one stream.
        Assert.NotSame(
            scope1.ServiceProvider.GetRequiredService<LiveTableRegistration<FakeRunnerRow, Guid>>().Pool,
            scope2.ServiceProvider.GetRequiredService<LiveTableRegistration<FakeRunnerRow, Guid>>().Pool);
        Assert.Null(sp.GetService<ILiveCollection<FakeRunnerRow, Guid>>());
        Assert.Equal(1, electric.InitialRequests);
        Assert.Equal(2, client.GetShape(Runners).SubscriberCount);
        Assert.Equal(c1.Lookup(a).Value, c2.Lookup(a).Value);
    }

    [Fact]
    public async Task UserDependentShapes_ArePooledPerUser()
    {
        await using var electric = await PerUserElectric.StartAsync();
        electric.Add("u1", "mine");
        electric.Add("u2", "theirs");
        await using var client = electric.CreateClient();
        await using var sp = BuildServices(client, t => t.Shape(OwnedBy).Shared());

        await using var tab1 = Scope(sp, "u1");
        await using var tab2 = Scope(sp, "u1");
        await using var other = Scope(sp, "u2");
        using var c1 = tab1.Table.Connect().AsObservableCache();
        using var c2 = tab2.Table.Connect().AsObservableCache();
        using var c3 = other.Table.Connect().AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => c1.Count == 1 && c2.Count == 1 && c3.Count == 1);

        Assert.Equal(1, electric.InitialRequestsFor("u1"));
        Assert.Equal(1, electric.InitialRequestsFor("u2"));

        var source = sp.GetRequiredService<ILiveCollectionSource<FakeRunnerRow, Guid>>();
        using var lease = source.Acquire(OwnedBy(User("u1")));
        Assert.Equal(tab1.Table.Lookup(c1.Items.Single().Id).Value, lease.Lookup(c1.Items.Single().Id).Value);
        Assert.Equal(1, electric.InitialRequestsFor("u1"));
    }

    [Fact]
    public async Task ReacquiringAReleasedCollection_RebuildsFromTheCachedShape_WithoutRefetching()
    {
        await using var electric = await PerUserElectric.StartAsync();
        var a = electric.Add("shared", "alpha");
        await using var client = electric.CreateClient();
        await using var sp = BuildServices(client, t => t.Shape(Runners));

        await using (var scope = sp.CreateAsyncScope())
        {
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();
            using var cache = table.Connect().AsObservableCache();
            await TestExtensions.WaitUntilAsync(() => cache.Count == 1);
        }

        await TestExtensions.WaitUntilAsync(() => client.GetShape(Runners).SubscriberCount == 0);

        await using var again = sp.CreateAsyncScope();
        var table2 = again.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();
        using var cache2 = table2.Connect().AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => cache2.Count == 1 && table2.IsSynced);
        Assert.Equal("alpha", cache2.Lookup(a).Value.Label);
        Assert.Equal(1, electric.InitialRequests);
    }

    [Fact]
    public async Task RelativeUpdate_OverElectricShape_DoesNotDoubleApply_OnExactOrServerNormalizedEcho()
    {
        await using var electric = await PerUserElectric.StartAsync();
        var id = electric.Add("shared", "v");
        var key = electric.KeyOf(id);
        await using var client = electric.CreateClient();

        var waitingInFence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextTxId = 500UL;
        await using var sp = BuildServices(
            client,
            t => t
                .Shape(Runners)
                .OnUpdate(ctx =>
                {
                    var wait = ctx.WaitForTxAsync(nextTxId);
                    waitingInFence.TrySetResult();
                    return wait;
                }));

        await using var scope = sp.CreateAsyncScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>();
        var observed = new List<(string Label, string Status)>();
        using var sub = table.Connect().Subscribe(cs =>
        {
            foreach (var c in cs)
            {
                if (c.Reason is ChangeReason.Add or ChangeReason.Update)
                {
                    observed.Add((c.Current.Label, c.Current.Status));
                }
            }
        });

        await TestExtensions.WaitUntilAsync(() => observed.Count == 1 && table.IsSynced);
        Assert.Equal([("v", "idle")], observed);

        // 1. Exact post-image echo from Electric shape stream: "v" -> "v!" (never "v!!").
        var tx1 = table.Update(id, r => r with { Label = r.Label + "!" });
        await waitingInFence.Task;
        Assert.Equal([("v", "idle"), ("v!", "idle")], observed);

        electric.Push("shared", Msg.UpdateLabel(key, id, "v!", 500UL));
        await tx1.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([("v", "idle"), ("v!", "idle")], observed);

        // 2. Server-normalized echo carrying txid 501UL (server also updates Status to "busy", so row != ExpectedPostImage):
        // ElectricLiveSync's ITxFenceDeliveryProbe retires the update during batch delivery without replaying '+ "!"'.
        waitingInFence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        nextTxId = 501UL;
        var tx2 = table.Update(id, r => r with { Label = r.Label + "!" });
        await waitingInFence.Task;
        Assert.Equal([("v", "idle"), ("v!", "idle"), ("v!!", "idle")], observed);

        electric.Push(
            "shared",
            $$$"""{"key":"{{{key}}}","headers":{"operation":"update","txids":[501]},"value":{"id":"{{{id}}}","label":"v!!","status":"busy"}}""");
        await tx2.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([("v", "idle"), ("v!", "idle"), ("v!!", "idle"), ("v!!", "busy")], observed);
    }

    [Fact]
    public async Task TwoUsers_NeverObserveEachOthersRows_ThroughConnectLookupMutationsOrSeeds()
    {
        await using var electric = await PerUserElectric.StartAsync();
        var mine = electric.Add("u1", "mine");
        var theirs = electric.Add("u2", "theirs");
        await using var client = electric.CreateClient();
        ulong nextTxId = 1000;
        var insertHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sp = BuildServices(client, t => t
            .Shape(OwnedBy)
            .OnInsert(_ => insertHandler.Task) // keeps the insert pending (optimistic) until the test ends
            .OnDelete(_ => Task.CompletedTask)
            .OnUpdate(async ctx =>
            {
                var txid = Interlocked.Increment(ref nextTxId);
                electric.Push(ctx.User.FindFirstValue("sub")!, Msg.UpdateLabel(electric.KeyOf(ctx.Key), ctx.Key, ctx.Modified!.Label, txid));
                await ctx.WaitForTxAsync(txid);
            }));

        await using var s1 = Scope(sp, "u1");
        await using var s2 = Scope(sp, "u2");
        var seen1 = new ConcurrentBag<Guid>();
        var seen2 = new ConcurrentBag<Guid>();
        using var w1 = s1.Table.ConnectWithMetadata().Subscribe(cs => { foreach (var c in cs) { seen1.Add(c.Key); } });
        using var w2 = s2.Table.ConnectWithMetadata().Subscribe(cs => { foreach (var c in cs) { seen2.Add(c.Key); } });
        using var c1 = s1.Table.Connect().AsObservableCache();
        using var c2 = s2.Table.Connect().AsObservableCache();
        await TestExtensions.WaitUntilAsync(() => c1.Count == 1 && c2.Count == 1 && s1.Table.IsSynced && s2.Table.IsSynced);

        // Lookup and mutations treat the other user's row as missing.
        Assert.False(s1.Table.Lookup(theirs).HasValue);
        Assert.False(s2.Table.Lookup(mine).HasValue);
        Assert.Throws<KeyNotFoundException>(() => s1.Table.Update(theirs, r => r with { Label = "hijack" }));
        Assert.Throws<KeyNotFoundException>(() => s2.Table.Delete(mine));

        // A fenced mutation completes for its own user only.
        var tx = s1.Table.Update(mine, r => r with { Label = "mine-2" });
        await tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("mine-2", c1.Lookup(mine).Value.Label);

        // An optimistic insert stays in its scope.
        var optimistic = new FakeRunnerRow(Guid.NewGuid(), "pending", "idle", 0);
        s1.Table.Insert(optimistic);
        Assert.True(s1.Table.Lookup(optimistic.Id).HasValue);
        Assert.False(s2.Table.Lookup(optimistic.Id).HasValue);

        // Seeds carry only the user's own rows and a key the other user's table rejects.
        var seed1 = ((ILiveTableSeeding<FakeRunnerRow>)s1.Table).CreateSeed();
        Assert.NotNull(seed1);
        Assert.Equal([mine], seed1.Rows.Select(r => r.Row.Id));
        Assert.DoesNotContain("theirs", seed1.SourceKey, StringComparison.Ordinal);
        await using var s3 = Scope(sp, "u2");
        Assert.False(((ILiveTableSeeding<FakeRunnerRow>)s3.Table).TrySeed(seed1));

        Assert.DoesNotContain(theirs, seen1);
        Assert.DoesNotContain(mine, seen2);
        Assert.DoesNotContain(optimistic.Id, seen2);
        Assert.Equal([theirs], c2.Keys);
        insertHandler.SetResult();
    }

    private static ServiceProvider BuildServices(IElectricClient client, Action<LiveTableBuilder<FakeRunnerRow, Guid>> configure)
    {
        var services = new ServiceCollection();
        services.AddSingleton(client);
        services.AddLiveSet().AddElectricTable<FakeRunnerRow, Guid>(r => r.Id, configure);
        services.AddScoped<UserHolder>();
        services.AddScoped<ILiveIdentity>(sp => new FixedLiveIdentity(sp.GetRequiredService<UserHolder>().User));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static UserScope Scope(IServiceProvider sp, string user)
    {
        var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<UserHolder>().User = User(user);
        return new UserScope(scope, scope.ServiceProvider.GetRequiredService<ILiveTable<FakeRunnerRow, Guid>>());
    }

    private sealed class UserHolder
    {
        public ClaimsPrincipal? User { get; set; }
    }

    private sealed record UserScope(AsyncServiceScope Scope, ILiveTable<FakeRunnerRow, Guid> Table) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    /// <summary>A fake Electric that serves each user's shape (<c>params[1]</c>, or "shared" without a where) separately.</summary>
    private sealed class PerUserElectric : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, List<string>> _initial = new();
        private readonly ConcurrentDictionary<string, Channel<string>> _live = new();
        private readonly ConcurrentDictionary<Guid, string> _keys = new();
        private readonly ConcurrentQueue<string> _initialRequests = new();
        private FakeElectric _server = null!;
        private int _offset;

        public int InitialRequests => _initialRequests.Count;

        public static async Task<PerUserElectric> StartAsync()
        {
            var electric = new PerUserElectric();
            electric._server = await FakeElectric.StartAsync(electric.HandleAsync);
            return electric;
        }

        public int InitialRequestsFor(string user) => _initialRequests.Count(u => u == user);

        public ElectricClient CreateClient() => _server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);

        public Guid Add(string user, string label)
        {
            var id = Guid.NewGuid();
            var key = $"runners/{id}";
            _keys[id] = key;
            _initial.GetOrAdd(user, _ => []).Add(Msg.Insert(key, id, label));
            return id;
        }

        public string KeyOf(Guid id) => _keys[id];

        public void Push(string user, string message) => Live(user).Writer.TryWrite(message);

        public ValueTask DisposeAsync() => _server.DisposeAsync();

        private Channel<string> Live(string user) => _live.GetOrAdd(user, _ => Channel.CreateUnbounded<string>());

        private async Task HandleAsync(HttpContext ctx, int index)
        {
            var user = ctx.Request.Query["params[1]"].ToString() is { Length: > 0 } p ? p : "shared";
            var offset = $"0_{Interlocked.Increment(ref _offset)}";
            if (ctx.Request.Query["offset"] == "-1")
            {
                _initialRequests.Enqueue(user);
                var rows = _initial.TryGetValue(user, out var list) ? list : [];
                await FakeElectric.WriteJsonAsync(ctx, "[" + string.Join(',', [.. rows, FakeElectric.UpToDate]) + "]", handle: $"h-{user}", offset: offset, cursor: offset);
                return;
            }

            string message;
            try
            {
                message = await Live(user).Reader.ReadAsync(ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await FakeElectric.WriteJsonAsync(ctx, $"[{message},{FakeElectric.UpToDate}]", handle: $"h-{user}", offset: offset, cursor: offset);
        }
    }
}
