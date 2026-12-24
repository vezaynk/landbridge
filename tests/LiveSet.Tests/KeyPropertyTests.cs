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

    [Fact]
    public void AKeyOfSeveralProperties_IsFoundInItsOrder()
    {
        Assert.Equal(["Other", "Id"], PartsOf<(int, int)>(r => (r.Other, r.Id)));
        Assert.Equal(["Id", "Other"], PartsOf<(int Id, int Other)>(static (Item row) => (Id: row.Id, Other: row!.@Other!)));
        Assert.Equal(["Id", "Other", "Id"], PartsOf<(int, int, int)>((r) =>
            (
                r.Id,
                r.Other,
                r.Id)));

        // Anything else is not guessed.
        var captured = new Item(7, 8);
        Func<Item, (int, int)> variable = r => (r.Id, r.Other);
        Assert.Empty(PartsOf<(int, int)>(variable));
        Assert.Empty(PartsOf<(int, int)>(r => (r.Id, r.Other + 1)));
        Assert.Empty(PartsOf<(int, int)>(r => (r.Id, r.Computed)));
        Assert.Empty(PartsOf<(int, int)>(r => (r.Id, captured.Id)));
        Assert.Empty(PartsOf<(int, long)>(r => (r.Id, r.Other)));
        Assert.Empty(PartsOf<int>(r => (r.Id)));
        Assert.Empty(PartsOf<(int, (int, int))>(r => (r.Id, (r.Id, r.Other))));
    }

    [Fact]
    public void AKeyOfSeveralProperties_IsPushedDown()
    {
        List<LiveUntranslatedFragment> reported = [];
        var source = new InMemoryLiveSource<Item, (int, int)>(r => (r.Other, r.Id));
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Item, (int, int)>(r => (r.Other, r.Id), t => t.InMemory(source).OnDemand(o => o.OnUntranslated = reported.Add));
        using var provider = services.BuildServiceProvider();
        var table = provider.GetRequiredService<ILiveTable<Item, (int, int)>>();
        var page = table.OrderByDescending(r => r.Id).Limit(2).TranslateCurrentSubset();
        Assert.Equal(2, page.Limit);
        Assert.Equal([new LiveOrderClause("Id", LiveSortDirection.Descending), new LiveOrderClause("Other", LiveSortDirection.Ascending)], page.OrderBy);
        using var watch = table.Watch((1, 2)).Subscribe(_ => { });
        Assert.Empty(reported);

        // A list of such keys can't be asked for, and the reason doesn't suggest a fix that doesn't exist.
        using var join = table.LeftJoin(table, r => (r.Id, r.Other), (l, r) => l).Subscribe(_ => { });
        var reason = Assert.Single(reported).Reason;
        Assert.Contains("several columns", reason);
        Assert.DoesNotContain("KeyColumn", reason);
    }

    private static string[] PartsOf<TKey>(Func<Item, TKey> key, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(key))] string? source = null)
        where TKey : notnull
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Item, TKey>(key, t => t.InMemory(new InMemoryLiveSource<Item, TKey>(key)), source);
        using var provider = services.BuildServiceProvider();
        return [.. provider.GetRequiredService<LiveTableOptions<Item, TKey>>().DiscoveredKeyParts.Select(p => p.Name)];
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
            Assert.DoesNotContain("Filter(", error.Message);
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

    /// <summary>What is reported has to help: some keys need another option, and some can't be ordered by the source at all.</summary>
    [Fact]
    public void AReportedLimitNamesAFixThatWorks()
    {
        Assert.Contains("TrustSourceOrdering", LimitReport<TextItem, string>(new("a"), r => r.Id));
        Assert.Null(LimitReport<TextItem, string>(new("a"), r => r.Id, trust: true));
        Assert.Contains("TrustSourceOrdering", LimitReport<EnumItem, DayOfWeek>(new(DayOfWeek.Friday), r => r.Id));
        Assert.Null(LimitReport<EnumItem, DayOfWeek>(new(DayOfWeek.Friday), r => r.Id, trust: true));
        foreach (var trust in (bool[])[false, true])
        {
            foreach (var reason in (string?[])[
                LimitReport<LetterItem, char>(new('a'), r => r.Id, trust),
                LimitReport<TimeItem, TimeSpan>(new(TimeSpan.Zero), r => r.Id, trust),
                LimitReport<RatioItem, double>(new(1.5), r => r.Id, trust)])
            {
                Assert.NotNull(reason);
                Assert.DoesNotContain("KeyColumn", reason);
                Assert.DoesNotContain("TrustSourceOrdering", reason);
                Assert.Contains("in memory", reason);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALookupTheSourceCantAnswer_IsReported(bool strict)
    {
        List<LiveUntranslatedFragment> reported = [];
        using var unknown = Table(KeyMethod, strict, reported);
        var table = unknown.GetRequiredService<ILiveTable<Item, int>>();
        if (strict)
        {
            var error = Assert.Throws<LiveSubsetTranslationException>(() => table.Watch(1));
            Assert.Contains("KeyColumn", error.Message);
            Assert.DoesNotContain("Filter(", error.Message);
            return;
        }

        using var watch = table.Watch(1).Subscribe(_ => { });
        Assert.Contains("KeyColumn", Assert.Single(reported).Reason);
        reported.Clear();
        using var join = table.LeftJoin(table, r => r.Other, (l, r) => l).Subscribe(_ => { });
        Assert.Contains("KeyColumn", Assert.Single(reported).Reason);

        reported.Clear();
        using var known = Table(KeyMethod, strict: true, reported, r => r.Id);
        using var watchKnown = known.GetRequiredService<ILiveTable<Item, int>>().Watch(1).Subscribe(_ => { });
        Assert.Empty(reported);
    }

    private static string? LimitReport<TRow, TKey>(TRow row, Func<TRow, TKey> key, bool trust = false)
        where TRow : class
        where TKey : notnull
    {
        // The compiler would pass on "key".
        List<LiveUntranslatedFragment> reported = [];
        var source = new InMemoryLiveSource<TRow, TKey>(key);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<TRow, TKey>(key, t => t.InMemory(source).OnDemand(o =>
        {
            o.TrustSourceOrdering = trust;
            o.OnUntranslated = reported.Add;
        }), "r => r.Id");
        using var provider = services.BuildServiceProvider();
        var limited = provider.GetRequiredService<ILiveTable<TRow, TKey>>().Limit(1);
        Assert.Equal(reported.Count == 0 && trust ? 1 : null, limited.TranslateCurrentSubset().Limit);
        using var changes = limited.Subscribe(_ => { });
        return reported.DistinctBy(f => f.Reason).SingleOrDefault()?.Reason;
    }

    private sealed record TextItem(string Id);

    private sealed record EnumItem(DayOfWeek Id);

    private sealed record LetterItem(char Id);

    private sealed record TimeItem(TimeSpan Id);

    private sealed record RatioItem(double Id);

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
