using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LiveSet.Tests;

/// <summary>What a query or a registration means doesn't depend on the order of its calls.</summary>
public sealed class QueryOrderAndRegistrationTests
{
    private sealed record Item(int Id, string Title, int Size);

    private static (InMemoryLiveSource<Item, int> Source, ILiveTable<Item, int> Table) OnDemand(bool eager = false)
    {
        var source = new InMemoryLiveSource<Item, int>(i => i.Id);
        source.Default.Reset([new(1, "a", 1), new(2, "b", 1), new(3, "b", 2), new(4, "b", 3)]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Item, int>(i => i.Id, t =>
        {
            t.InMemory(source).AddIndex(i => i.Title);
            if (!eager)
            {
                t.OnDemand();
            }
        });
        return (source, services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<ILiveTable<Item, int>>());
    }

    private static int[] Ids(IObservableCache<Item, int> cache) => [.. cache.Keys.Order()];

    private static List<LiveWhereNode> Clauses(LiveSubset subset) => subset.Where is LiveWhereAnd and ? [.. and.Clauses] : subset.Where is { } one ? [one] : [];

    [Fact]
    public void AReactiveWhereAfterAnotherIsStillSentToTheServer()
    {
        var (source, table) = OnDemand();
        using var title = new ReactiveVar<string>("b");
        LiveTableQuery<Item, int> query = table.Where(i => i.Id > 2).Where(title, (i, t) => i.Title == t);

        using var rows = query.AsObservableCache();

        Assert.Equal([3, 4], Ids(rows));
        Assert.Equal(2, Clauses(Assert.Single(source.Default.ActiveSubsets)).Count);
        title.Value = "a";
        Assert.Empty(rows.Keys);
        Assert.Contains(Clauses(Assert.Single(source.Default.ActiveSubsets)).OfType<LiveWhereComparison>(), c => Equals(c.Value, "a"));
    }

    [Fact]
    public void SeveralReactiveVariablesAreAllSentToTheServer()
    {
        var (source, table) = OnDemand();
        using var title = new ReactiveVar<string>("b");
        using var size = new ReactiveVar<int>(2);
        using var id = new ReactiveVar<int>(1);

        using var two = table.OrderBy(i => i.Id).Where((title, size), (i, t, s) => i.Title == t && i.Size >= s).AsObservableCache();
        Assert.Equal([3, 4], Ids(two));
        Assert.Equal(2, Clauses(Assert.Single(source.Default.ActiveSubsets)).Count);

        using var three = table.Where(title, (i, t) => i.Title == t)
            .Where((title, size, id), (i, t, s, n) => i.Title == t && i.Size < s && i.Id > n).AsObservableCache();
        Assert.Equal([2], Ids(three));
        size.Value = 3;
        Assert.Equal([4], Ids(two));
        Assert.Equal([2, 3], Ids(three));
    }

    [Fact]
    public void OneExpressionCanBeUsedTwiceWithDifferentVariables()
    {
        var (_, table) = OnDemand();
        using var one = new ReactiveVar<int>(1);
        using var four = new ReactiveVar<int>(4);
        System.Linq.Expressions.Expression<Func<Item, int, bool>> isNot = (i, n) => i.Id != n;

        using var rows = table.Where(one, isNot).Where(four, isNot).AsObservableCache();

        Assert.Equal([2, 3], Ids(rows));
        one.Value = 2;
        Assert.Equal([1, 3], Ids(rows));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReactiveFilterAppliesBeforeTheLimit(bool eager)
    {
        var (_, table) = OnDemand(eager);
        using var title = new ReactiveVar<string>("b");
        using var size = new ReactiveVar<int>(1);
        using var id = new ReactiveVar<int>(0);

        using var one = table.OrderBy(i => i.Id).Take(1).Filter(title, (i, t) => i.Title == t).AsObservableCache();
        using var two = table.OrderBy(i => i.Id).Take(1).Filter(title, (i, t) => i.Title == t).Filter((size, id), (i, s, n) => i.Size > s && i.Id > n).AsObservableCache();
        using var three = table.OrderBy(i => i.Id).Take(1).Filter((title, size, id), (i, t, s, n) => i.Title == t && i.Size > s && i.Id > n).AsObservableCache();

        Assert.Equal([2], Ids(one));
        Assert.Equal([3], Ids(two));
        Assert.Equal([3], Ids(three));
        size.Value = 2;
        Assert.Equal([4], Ids(two));
        Assert.Equal([4], Ids(three));
        title.Value = "a";
        Assert.Equal([1], Ids(one));
        Assert.Empty(two.Keys);
    }

    [Fact]
    public void AReactiveWhereOnAnIndexQueryAppliesBeforeTheLimit()
    {
        var (_, table) = OnDemand(eager: true);
        var byTitle = LiveIndex.By((Item i) => i.Title);
        using var size = new ReactiveVar<int>(1);
        using var id = new ReactiveVar<int>(0);
        var page = table.Where(byTitle.Is("b")).OrderBy(i => i.Id).Take(1);

        using var one = page.Where(size, (i, s) => i.Size > s).AsObservableCache();
        using var two = page.Filter((size, id), (i, s, n) => i.Size > s && i.Id > n).AsObservableCache();
        using var three = page.Where((size, id, id), (i, s, n, _) => i.Size > s && i.Id > n).AsObservableCache();

        Assert.Equal([3], Ids(one));
        size.Value = 2;
        Assert.Equal([4], Ids(one));
        Assert.Equal([4], Ids(two));
        Assert.Equal([4], Ids(three));
    }

    [Fact]
    public void ALocalTableRefusesHandlersInEitherOrder()
    {
        static void Add(Action<LiveTableBuilder<Item, int>> configure) => new ServiceCollection().AddLiveSet().AddTable(i => i.Id, configure);

        Action<LiveTableBuilder<Item, int>>[] tables =
        [
            t => t.OnInsert(_ => Task.CompletedTask).Local(),
            t => t.Local().OnInsert(_ => Task.CompletedTask),
            t => t.Local().OnUpdate(_ => Task.CompletedTask),
            t => t.Local().OnDelete(_ => Task.CompletedTask),
            t => t.OnBatch(_ => Task.CompletedTask).Local(),
        ];
        Assert.All(tables, table => Assert.Contains("saves its own rows", Assert.Throws<InvalidOperationException>(() => Add(table)).Message, StringComparison.Ordinal));
        Add(t => t.Local());
    }

    /// <summary>A stream's <c>Where</c> would take the delegate and filter the rows that Take left.</summary>
    [Fact]
    public void ADelegateInWhereDoesNotCompile()
    {
        var delegates = typeof(LiveTableQuery<Item, int>).GetMethods()
            .Where(m => m.Name == "Where" && m.GetParameters()[^1].ParameterType.Name.StartsWith("Func", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(4, delegates.Length);
        Assert.All(delegates, m => Assert.True(m.GetCustomAttributes(typeof(ObsoleteAttribute), false).Cast<ObsoleteAttribute>().Single().IsError));
    }

    [Fact]
    public void ALocalTableWithAStoreCantBePublic() =>
        Assert.Contains("can't be Public()", Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLiveSet().AddTable<Item, int>(i => i.Id, t => t.Public().Local(_ => null!))).Message, StringComparison.Ordinal);

    [Fact]
    public void ATableHasOneSource()
    {
        var source = new InMemoryLiveSource<Item, int>(i => i.Id);

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLiveSet().AddTable<Item, int>(i => i.Id, t => t.Local().InMemory(source)));

        Assert.Contains("already has a source", error.Message, StringComparison.Ordinal);
    }
}
