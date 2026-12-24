using System.Linq.Expressions;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>Which property is a table's key, and what happens to a <c>Limit</c> when that isn't known.</summary>
public sealed class KeyPropertyTests
{
    [Fact]
    public void AKeyWrittenAsAProperty_IsFound()
    {
        Assert.Equal("Id", KeyOf(b => b.AddTable<Item, int>(r => r.Id, Configure)));
        Assert.Equal("Id", KeyOf(b => b.AddTable<Item, int>(static r => r.Id, Configure)));
        Assert.Equal("Id", KeyOf(b => b.AddTable<Item, int>((Item row) => row.Id, Configure)));
        Assert.Equal("Id", KeyOf(b => b.AddTable<Item, int>(
            static (r) =>
                r.Id,
            Configure)));
        Assert.Equal("Other", KeyOf(b => b.AddTable<Item, int>(@event => @event.@Other, Configure)));
        Assert.Equal("Id", KeyOf(b => b.AddTable<Item, int>(r => r!.Id!, Configure)));
    }

    /// <summary>A constructor that rejects made-up rows doesn't matter: none are made.</summary>
    [Fact]
    public void ARowThatValidatesItself_HasItsKeyFound()
    {
        var services = new ServiceCollection();
        var source = new InMemoryLiveSource<Strict, int>(r => r.Id);
        services.AddLiveSet().AddTable<Strict, int>(r => r.Id, t => t.InMemory(source));
        Assert.Equal("Id", services.BuildServiceProvider().GetRequiredService<LiveTableOptions<Strict, int>>().DiscoveredKeyProperty?.Name);
    }

    [Fact]
    public void AnyOtherForm_IsLeftToKeyColumn()
    {
        Func<Item, int> variable = r => r.Id;
        var captured = new Item(7, 8);
        Assert.Null(KeyOf(b => b.AddTable<Item, int>(variable, Configure)));
        Assert.Null(KeyOf(b => b.AddTable<Item, int>(KeyMethod, Configure)));
        Assert.Null(KeyOf(b => b.AddTable<Item, int>(r => r.Id + 1, Configure)));
        Assert.Null(KeyOf(b => b.AddTable<Item, int>(r => captured.Id, Configure)));
        Assert.Null(KeyOf(b => b.AddTable<Item, int>(r => r.Computed, Configure)));
        Assert.Null(KeyOf(b => b.AddTable<Item, int>(r => { return r.Id; }, Configure)));
        Assert.Null(KeyOf(b => b.AddTable<Item, long>(r => r.Id, t => t.InMemory(new InMemoryLiveSource<Item, long>(r => r.Id)))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALimitTheSourceCantApply_IsReported(bool strict)
    {
        List<LiveUntranslatedFragment> reported = [];
        using var limited = Table(KeyMethod, strict, reported);
        var table = limited.GetRequiredService<ILiveTable<Item, int>>();
        if (strict)
        {
            var error = Assert.Throws<LiveSubsetTranslationException>(() => table.OrderBy(r => r.Other).Limit(1).Subscribe(_ => { }));
            Assert.Contains("KeyColumn", error.Message);
            return;
        }

        using var all = table.OrderBy(r => r.Other).Subscribe(_ => { });
        Assert.Empty(reported);
        using var top = table.OrderBy(r => r.Other).Limit(1).Subscribe(_ => { });
        Assert.Contains("KeyColumn", Assert.Single(reported.DistinctBy(f => f.Reason)).Reason);
    }

    [Fact]
    public void ALimitTheSourceAppliesIsNotReported()
    {
        List<LiveUntranslatedFragment> reported = [];
        using var known = Table(KeyMethod, strict: false, reported, r => r.Id);
        using var top = known.GetRequiredService<ILiveTable<Item, int>>().OrderBy(r => r.Other).Limit(1).Subscribe(_ => { });
        Assert.Empty(reported);
    }

    private static int KeyMethod(Item row) => row.Id;

    private static void Configure(LiveTableBuilder<Item, int> table) => table.InMemory(new InMemoryLiveSource<Item, int>(r => r.Id));

    private static string? KeyOf(Action<LiveSetBuilder> add)
    {
        var services = new ServiceCollection();
        add(services.AddLiveSet());
        using var provider = services.BuildServiceProvider();
        return (provider.GetService<LiveTableOptions<Item, int>>()?.DiscoveredKeyProperty
            ?? provider.GetService<LiveTableOptions<Item, long>>()?.DiscoveredKeyProperty)?.Name;
    }

    private static ServiceProvider Table(
        Func<Item, int> key, bool strict, List<LiveUntranslatedFragment> reported, Expression<Func<Item, int>>? keyColumn = null)
    {
        var source = new InMemoryLiveSource<Item, int>(key);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Item, int>(key, t =>
        {
            t.InMemory(source).OnDemand(o =>
            {
                o.Strict = strict;
                o.OnUntranslated = reported.Add;
            });
            if (keyColumn is not null)
            {
                t.KeyColumn(keyColumn);
            }
        });
        return services.BuildServiceProvider();
    }

    private sealed record Item(int Id, int Other)
    {
        public int Computed => Id * 100;
    }

    private sealed record Strict
    {
        public Strict(int id, string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(id, 10);
            Id = id;
            Name = name;
        }

        public int Id { get; }

        public string Name { get; }
    }
}
