using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class FenceReconnectTests
{
    [Fact]
    public async Task FenceWait_OnATerminatedSource_ReconnectsOnce()
    {
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source.Default.Reset([new Todo(1, "a")]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t
            .InMemory(source)
            .OnUpdate(async ctx => await ctx.WaitForTxAsync(99L)));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => ((ILiveStatus)table).IsSynced);
        Assert.Single(source.Creates);

        source.Default.Fail(new InvalidOperationException("down"));
        await WaitUntil(() => ((ILiveStatus)table).Error is not null);

        source.Default.Recover();
        var tx = table.Update(1, row => row with { Title = "b" });
        await WaitUntil(() => source.Creates.Count == 2);
        source.Default.Upsert([new Todo(1, "b")], 99L);
        await tx.IsPersisted;
        Assert.Equal(2, source.Creates.Count);
        Assert.Null(((ILiveStatus)table).Error);
        Assert.Equal("b", cache.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task FenceWait_SecondFailure_FailsTheWaitAndDoesNotRetry()
    {
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source.Default.Reset([new Todo(1, "a")]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t
            .InMemory(source)
            .OnUpdate(async ctx => await ctx.WaitForTxAsync(99L)));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => ((ILiveStatus)table).IsSynced);

        source.Default.Fail(new InvalidOperationException("down"));
        await WaitUntil(() => ((ILiveStatus)table).Error is not null);
        var creates = source.Creates.Count;

        var tx = table.Update(1, row => row with { Title = "b" });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted);
        Assert.Equal("down", error.Message);
        Assert.Equal(creates + 1, source.Creates.Count);
        await Task.Delay(50);
        Assert.Equal(creates + 1, source.Creates.Count);
        Assert.Equal("down", ((ILiveStatus)table).Error!.Message);
        Assert.Equal("a", cache.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task TwoFenceWaits_DuringOneReconnect_ShareThatOneSource()
    {
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source.Default.Reset([new Todo(1, "a")]);
        using var createEntered = new ManualResetEventSlim();
        using var createRelease = new ManualResetEventSlim();
        var block = false;
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t
            .Source(_ => new BlockingFactory(source, () =>
            {
                if (Volatile.Read(ref block))
                {
                    Volatile.Write(ref block, false);
                    createEntered.Set();
                    createRelease.Wait(TimeSpan.FromSeconds(10));
                }
            }))
            .OnUpdate(async ctx => await ctx.WaitForTxAsync(99L)));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();
        await WaitUntil(() => ((ILiveStatus)table).IsSynced);

        source.Default.Fail(new InvalidOperationException("down"));
        await WaitUntil(() => ((ILiveStatus)table).Error is not null);
        source.Default.Recover();

        Volatile.Write(ref block, true);
        var first = Task.Run(() => table.Update(1, row => row with { Title = "b" }).IsPersisted);
        Assert.True(createEntered.Wait(TimeSpan.FromSeconds(10)));
        var second = Task.Run(() => table.Update(1, row => row with { Title = "c" }).IsPersisted);
        await Task.Delay(100);
        Assert.Single(source.Creates); // the second wait joins the reconnect in flight instead of starting another

        createRelease.Set();
        await WaitUntil(() => source.Creates.Count == 2);
        source.Default.Upsert([new Todo(1, "c")], 99L);
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, source.Creates.Count);
        Assert.Null(((ILiveStatus)table).Error);
        Assert.Equal("c", cache.Lookup(1).Value.Title);
    }

    // Cursor PR #430 review: waking a replaced attachment's fence wait causes its Hold dispose / FailTransaction
    // to run asynchronously; those demand-lowering checks must be detach-only and never steal or discard an
    // in-flight identity switch's attachment creation.
    [Fact]
    public void FenceWaitWokenByIdentitySwitch_NeverStealsNextSwitchAttachment()
    {
        using var host = Host.Create(
            t => t.OnUpdate(async ctx => await ctx.WaitForTxAsync(99L)),
            userDependent: true,
            manualIdentity: true);
        string[] users = ["alice", "bob", "charlie"];
        foreach (var user in users)
        {
            host.Todos[user].Reset([new Todo(1, user)]);
        }

        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal(users[0]));
        using var cache = scope.Todos.Connect().AsObservableCache();
        Assert.Equal(users[0], cache.Lookup(1).Value.Title);

        for (var i = 1; i <= 200; i++)
        {
            _ = scope.Todos.Update(1, row => row with { Title = "pending-" + i });
            var next = users[i % users.Length];
            scope.Identity.Set(TestIdentity.Principal(next));
            Assert.Equal(next, cache.Lookup(1).Value.Title);
        }
    }

    private sealed class BlockingFactory(InMemoryLiveSource<Todo, int> inner, Action beforeCreate) : ILiveSourceFactory<Todo, int>
    {
        public bool IsRequestDependent => inner.IsRequestDependent;

        public LiveSourceRef Resolve(LiveSourceRequest request) => inner.Resolve(request);

        public LiveSource<Todo, int> Create(LiveSourceRef source, LiveSeed<Todo>? seed)
        {
            beforeCreate();
            return inner.Create(source, seed);
        }
    }

    [Fact]
    public void CoreAssembly_DoesNotNameAFetchType()
    {
        var names = typeof(ILiveTable<Todo, int>).Assembly.GetTypes().Select(t => t.Name);
        Assert.DoesNotContain(names, name => name.Contains("Fetch", StringComparison.Ordinal));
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
}
