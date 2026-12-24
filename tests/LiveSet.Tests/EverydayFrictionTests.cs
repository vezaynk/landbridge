using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>Things that look as if they should work, and now do.</summary>
public sealed class EverydayFrictionTests
{
    private sealed record Item(int Id, string Title, int? OwnerId = null);

    private sealed record Owner(int Id, string Name);

    [Fact]
    public async Task ATransactionIsAwaited()
    {
        await using var provider = Build(t => t.OnInsert(_ => Task.CompletedTask));
        var items = provider.CreateScope().ServiceProvider.GetRequiredService<ILiveTable<Item, int>>();
        using var rows = items.Connect().Subscribe(_ => { });

        var tx = items.Insert(new Item(9, "new"));
        await tx;

        Assert.Equal(LiveTransactionState.Completed, tx.State);
        Assert.Null(tx.Error);
    }

    [Fact]
    public async Task AFailedTransactionThrowsItsError_AndKeepsIt()
    {
        var failure = new InvalidOperationException("no");
        await using var provider = Build(t => t.OnInsert(_ => Task.FromException(failure)));
        var items = provider.CreateScope().ServiceProvider.GetRequiredService<ILiveTable<Item, int>>();
        using var rows = items.Connect().Subscribe(_ => { });

        var tx = items.Insert(new Item(9, "new"));

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(async () => await tx));
        Assert.Same(failure, tx.Error);
        Assert.Equal(LiveTransactionState.Failed, tx.State);
    }

    [Fact]
    public async Task TryGetShowsWhatIsOnScreen()
    {
        var saved = new TaskCompletionSource();
        await using var provider = Build(t => t.OnUpdate(_ => saved.Task).OnDelete(_ => saved.Task));
        var items = provider.CreateScope().ServiceProvider.GetRequiredService<ILiveTable<Item, int>>();
        using var rows = items.Connect().Subscribe(_ => { });

        _ = items.Update(1, i => i with { Title = "changed" });
        _ = items.Delete(2);

        Assert.True(items.TryGet(1, out var item));
        Assert.Equal("changed", item.Title);
        Assert.False(items.TryGet(2, out item));
        Assert.Null(item);
        Assert.False(items.TryGet(99, out _));
        saved.SetResult();
    }

    [Fact]
    public async Task ATableJoinsAQuery()
    {
        await using var provider = Build(_ => { });
        var services = provider.CreateScope().ServiceProvider;
        var items = services.GetRequiredService<ILiveTable<Item, int>>();
        var owners = services.GetRequiredService<ILiveTable<Owner, int>>();
        var bob = owners.Where(o => o.Name == "bob");

        // OwnerId is an int?, Id is an int.
        AssertRows(["a:", "b:bob"], items.LeftJoin(bob, i => i.OwnerId, (i, o) => new Item(i.Id, $"{i.Title}:{o?.Name}")));
        AssertRows(["a:False", "b:True"], items.LeftJoinOptional(bob, i => i.OwnerId, (i, o) => new Item(i.Id, $"{i.Title}:{o.HasValue}")));
        AssertRows(["b:bob"], items.InnerJoin(bob, i => i.OwnerId, (i, o) => new Item(i.Id, $"{i.Title}:{o.Name}")));
        AssertRows(["a:", "b:bob"], items.LeftJoin(bob, i => i.Id, (i, o) => new Item(i.Id, $"{i.Title}:{o?.Name}")));
        AssertRows(["a:False", "b:True"], items.LeftJoinOptional(bob, i => i.Id, (i, o) => new Item(i.Id, $"{i.Title}:{o.HasValue}")));
        AssertRows(["b:bob"], items.InnerJoin(bob, i => i.Id, (i, o) => new Item(i.Id, $"{i.Title}:{o.Name}")));

        // On plain change sets, too.
        AssertRows(["a:False", "b:True"], items.Connect()
            .LeftJoinOptional(bob.Changes, i => i.OwnerId, (i, o) => new Item(i.Id, $"{i.Title}:{o.HasValue}")));

        static void AssertRows(string[] expected, IObservable<IChangeSet<Item, int>> query)
        {
            using var cache = query.AsObservableCache();
            Assert.Equal(expected, cache.Items.OrderBy(i => i.Id).Select(i => i.Title));
        }
    }

    [Fact]
    public void PrerenderSeedUsesTheTablesContract()
    {
        var options = Options(t => t.PrerenderSeed().InMemory(Items()).JsonContract(Contract));
        Assert.Same(Contract, options.PersistTypeInfo);

        var error = Assert.Throws<InvalidOperationException>(() => Options(t => t.InMemory(Items()).PrerenderSeed()));
        Assert.Contains("PrerenderSeed(AppJson.Default.Item)", error.Message, StringComparison.Ordinal);

        static LiveTableOptions<Item, int> Options(Action<LiveTableBuilder<Item, int>> table)
        {
            var services = new ServiceCollection();
            services.AddLiveSet().AddTable<Item, int>(i => i.Id, table);
            return services.BuildServiceProvider().GetRequiredService<LiveTableOptions<Item, int>>();
        }
    }

    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<Item> Contract { get; } =
        (System.Text.Json.Serialization.Metadata.JsonTypeInfo<Item>)System.Text.Json.JsonSerializerOptions.Default.GetTypeInfo(typeof(Item));

    private static InMemoryLiveSource<Item, int> Items()
    {
        var source = new InMemoryLiveSource<Item, int>(i => i.Id);
        source.Default.Reset([new Item(1, "a", OwnerId: 1), new Item(2, "b", OwnerId: 2)]);
        return source;
    }

    private static ServiceProvider Build(Action<LiveTableBuilder<Item, int>> configure)
    {
        var owners = new InMemoryLiveSource<Owner, int>(o => o.Id);
        owners.Default.Reset([new Owner(1, "ada"), new Owner(2, "bob")]);
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Item, int>(i => i.Id, t => configure(t.InMemory(Items())))
            .AddTable<Owner, int>(o => o.Id, t => t.InMemory(owners));
        return services.BuildServiceProvider();
    }
}
