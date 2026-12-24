using System.Text.Json;
using System.Text.Json.Nodes;
using static LiveSet.LiveWhereNode;

namespace LiveSet.Postgrest.Tests;

/// <summary>Filters in PostgREST's syntax: exact where possible, and otherwise wider than asked for, never narrower.</summary>
public sealed class FilterTests
{
    private static string? Render(LiveWhereNode node) => PostgrestFilter.Render(node, TestJson.Default.FilterRow).Text;

    [Fact]
    public void WritesOperatorsQuotedAndEscaped()
    {
        Assert.Equal("name.eq.\"a,b)\"", Render(Compare("name", LiveComparisonOperator.Equal, "a,b)")));
        Assert.Equal("""name.eq."say \"hi\" \\o/" """.TrimEnd(), Render(Compare("name", LiveComparisonOperator.Equal, "say \"hi\" \\o/")));
        Assert.Equal("or(name.is.null,name.neq.\"x\")", Render(Compare("name", LiveComparisonOperator.NotEqual, "x")));
        Assert.Equal("rank.neq.\"3\"", Render(Compare("rank", LiveComparisonOperator.NotEqual, 3, columnCanBeNull: false)));
        Assert.Equal("name.is.null", Render(IsNull("name")));
        Assert.Equal("name.not.is.null", Render(IsNotNull("name")));
        Assert.Equal("rank.in.(\"1\",\"2\")", Render(In("rank", [1, 2])));
        Assert.Equal("name.eq.\"\"", Render(In("name", [""])));
        Assert.Equal("name.like.\"100\\\\%\\\\_\\\\\\\\%\"", Render(StringMatch("name", LiveStringOperator.StartsWith, "100%_\\")));
        Assert.Equal("name.ilike.\"%ab%\"", Render(StringMatch("name", LiveStringOperator.Contains, "ab", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal("\"Odd Name\".eq.\"1\"", Render(Compare("Odd Name", LiveComparisonOperator.Equal, 1)));
        Assert.Equal("and(done.eq.\"true\",or(rank.gt.\"1\",name.is.null))", Render(And(
            Compare("done", LiveComparisonOperator.Equal, true),
            Or(Compare("rank", LiveComparisonOperator.GreaterThan, 1), IsNull("name")))!));
        Assert.Equal("kind.eq.\"1\"", Render(Compare("kind", LiveComparisonOperator.Equal, Kind.High)));
    }

    [Fact]
    public void WritesTimesInUtc_AndNeverCutsBetweenTwoMicroseconds()
    {
        var at = new DateTimeOffset(2026, 1, 2, 5, 0, 0, TimeSpan.FromHours(2)).AddTicks(15);
        Assert.Equal("at.gt.\"2026-01-02T03:00:00.000001Z\"", Render(Compare("at", LiveComparisonOperator.GreaterThanOrEqual, at)));
        Assert.Equal("at.lte.\"2026-01-02T03:00:00.000001Z\"", Render(Compare("at", LiveComparisonOperator.LessThan, at)));
        Assert.Null(Render(Compare("at", LiveComparisonOperator.Equal, at)));
        Assert.Equal("at.eq.\"2026-01-02T03:00:00.000001Z\"", Render(Compare("at", LiveComparisonOperator.Equal, at.AddTicks(-5))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xD800)]
    public void WhatPostgresCannotHoldIsLeftToMemory(int character)
    {
        var value = "a" + (char)character;
        Assert.Null(Render(Compare("name", LiveComparisonOperator.Equal, value)));
        Assert.Null(Render(In("name", ["x", value])));
        Assert.Null(Render(Or(Compare("name", LiveComparisonOperator.Equal, value), IsNull("name"))!));

        // In a conjunction the other part still narrows.
        var and = PostgrestFilter.Render(And(Compare("name", LiveComparisonOperator.Equal, value), IsNull("name")), null);
        Assert.Equal(("name.is.null", false), (and.Text, and.IsExact));
    }

    [Fact]
    public void ALongListIsSplit_AndThePartsAreTheSameRows()
    {
        var codes = Enumerable.Range(0, 400).Select(i => (object)Guid.NewGuid()).ToList();
        var ranks = Enumerable.Range(0, 1500).Select(i => (object)i).ToList();
        var where = And(Compare("done", LiveComparisonOperator.Equal, true), In("code", codes), In("rank", ranks))!;
        var parts = PostgrestFilter.Split(where, TestJson.Default.FilterRow);

        var pairs = new HashSet<(object, object)>();
        foreach (var part in parts)
        {
            var filter = PostgrestFilter.Render(part, TestJson.Default.FilterRow);
            Assert.True(filter.IsExact);
            Assert.True(Uri.EscapeDataString(filter.Text!).Length <= 6000);
            var clauses = Assert.IsType<LiveWhereAnd>(part).Clauses;
            Assert.Equal(((LiveWhereAnd)where).Clauses[0], clauses[0]);
            Assert.All(((LiveWhereIn)clauses[1]).Values.SelectMany(c => ((LiveWhereIn)clauses[2]).Values.Select(r => (c, r))), pair => Assert.True(pairs.Add(pair)));
        }

        Assert.Equal(codes.Count * ranks.Count, pairs.Count);
    }

    [Fact]
    public void WhatCannotBeSplitStaysWhole()
    {
        var list = In("rank", Enumerable.Range(0, 3000).Select(i => (object)i));
        foreach (var where in new[] { null, In("rank", [1, 2]), Not(list), Or(list, IsNull("name")), And(list, Not(list)) })
        {
            Assert.Same(where, Assert.Single(PostgrestFilter.Split(where, TestJson.Default.FilterRow)));
        }
    }

    [Fact]
    public void AWidenedConditionIsNotNegated()
    {
        Assert.Null(Render(Not(StringMatch("name", LiveStringOperator.Contains, "a*b"))));
        Assert.Null(Render(Not(StringMatch("name", LiveStringOperator.Contains, "a", StringComparison.OrdinalIgnoreCase))));
        Assert.Null(Render(Not(And(IsNull("name"), StringMatch("name", LiveStringOperator.Contains, "é", StringComparison.CurrentCulture))!)));
        Assert.Equal("not.and(name.like.\"%a%\")", Render(Not(StringMatch("name", LiveStringOperator.Contains, "a"))));
    }

    [Fact]
    public void OrdersNullsAsDotNetDoes_WithTheKeyLast()
    {
        Assert.Equal("rank.desc.nullslast,name.asc.nullsfirst,id.asc", PostgrestFilter.Order([new("rank", LiveSortDirection.Descending), new("name")], ["id"]));
        Assert.Equal("id.desc.nullslast", PostgrestFilter.Order([new("id", LiveSortDirection.Descending)], ["id"]));
        Assert.Equal("b.desc.nullslast,a.asc,c.asc", PostgrestFilter.Order([new("b", LiveSortDirection.Descending)], ["a", "b", "c"]));
    }

    [Fact]
    public void WritesKeysOfSeveralColumns()
    {
        Assert.Equal("a.eq.\"1\",b.eq.\"x,\"", PostgrestFilter.Keys(["a", "b"], [["1", "x,"]]));
        Assert.Equal("or(and(a.eq.\"1\",b.eq.\"x\"),and(a.eq.\"2\",b.eq.\"y\"))", PostgrestFilter.Keys(["a", "b"], [["1", "x"], ["2", "y"]]));
        Assert.Equal("a.gt.\"1\"", PostgrestFilter.After(["a"], ["1"]));
        Assert.Equal(
            "or(a.gt.\"1\",and(a.eq.\"1\",b.gt.\"2\"),and(a.eq.\"1\",b.eq.\"2\",c.gt.\"3\"))", PostgrestFilter.After(["a", "b", "c"], ["1", "2", "3"]));
    }

    [Fact]
    public void RandomFiltersNeverMissARow()
    {
        var random = new RandomFilters(20260101);
        var json = random.Rows.Select(r => JsonSerializer.SerializeToNode(r, TestJson.Default.FilterRow)!.AsObject()).ToList();
        foreach (var row in json)
        {
            // Compared as text here, so in one format.
            row["at"] = row["at"]!.GetValue<DateTimeOffset>().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        }

        var exact = 0;
        for (var i = 0; i < 4000; i++)
        {
            var node = random.Next();
            var filter = PostgrestFilter.Render(node, TestJson.Default.FilterRow);
            var match = filter.Text is null ? _ => true : FakeFilter.Parse($"({filter.Text})");
            random.AssertCovers(node, filter, [.. random.Rows.Where((_, index) => match(json[index])).Select(r => r.Id)]);
            exact += filter.IsExact ? 1 : 0;
        }

        Assert.InRange(exact, 1000, 3900);
    }
}
