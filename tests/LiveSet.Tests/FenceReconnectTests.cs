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
