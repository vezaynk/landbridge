using System.Linq.Expressions;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>The guide's table of what runs on the server ("What Runs on the Server, and What in Memory").</summary>
public sealed class ServerOrMemoryTests
{
    public enum Level
    {
        Low,
        High,
    }

    public sealed record Row(int Id, string Text, string Other, Level Level, char Letter, double Ratio, DateTimeOffset At, Guid Owner, bool Done, int? Parent)
    {
    }

    private static readonly int[] Ids = [1, 2];
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static bool Mine(Row row) => row.Done;

    private static LiveTableQuery<Row, int> Query(Func<ILiveTable<Row, int>, LiveTableQuery<Row, int>> build, bool trust = false)
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Row, int>(r => r.Id, t => t.InMemory(new InMemoryLiveSource<Row, int>(r => r.Id)).OnDemand(o =>
        {
            o.TrustSourceOrdering = trust;
            o.OnUntranslated = _ => { };
        }));
        return build(services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<ILiveTable<Row, int>>());
    }

    public static TheoryData<string, Expression<Func<Row, bool>>, bool> Conditions() => new()
    {
        { "==", r => r.Text == "a", true },
        { "== enum", r => r.Level == Level.High, true },
        { "== double", r => r.Ratio == 1.5, true },
        { "!= null", r => r.Parent != null, true },
        { "list.Contains", r => Ids.Contains(r.Id), true },
        { "NaN", r => r.Ratio == double.NaN, false },
        { "< date", r => r.At < Now, true },
        { ">= number", r => r.Id >= 3, true },
        { "< string", r => string.Compare(r.Text, "b", StringComparison.Ordinal) < 0, false },
        { "< enum", r => r.Level < Level.High, false },
        { "< char", r => r.Letter < 'c', false },
        { "< double", r => r.Ratio < 2.0, false },
        { "StartsWith", r => r.Text.StartsWith("a", StringComparison.Ordinal), true },
        { "Contains, any case", r => r.Text.Contains("a", StringComparison.OrdinalIgnoreCase), true },
        { "Equals, any case", r => string.Equals(r.Text, "a", StringComparison.OrdinalIgnoreCase), true },
        { "columns", r => r.Text == r.Other, false },
        { "method", r => Mine(r), false },
        { "computed", r => r.Id + 1 == 3, false },
    };

    [Theory]
    [MemberData(nameof(Conditions))]
    public void Where(string name, Expression<Func<Row, bool>> condition, bool runsOnServer)
    {
        var subset = Query(t => t.Where(condition).Take(5)).TranslateCurrentSubset();
        Assert.True(runsOnServer == (subset.Where is not null), name);

        // A page is only cut on the server when all of the filter runs there.
        Assert.Equal(runsOnServer ? 5 : null, subset.Limit);

        // The other half of an "and" still narrows what is loaded. Half an "or" can't.
        var row = condition.Parameters[0];
        Expression<Func<Row, bool>> done = r => r.Done;
        var doneBody = new Rebind(done.Parameters[0], row).Visit(done.Body);
        Assert.NotNull(Query(t => t.Where(Expression.Lambda<Func<Row, bool>>(Expression.AndAlso(condition.Body, doneBody), row))).TranslateCurrentSubset().Where);
        var or = Query(t => t.Where(Expression.Lambda<Func<Row, bool>>(Expression.OrElse(condition.Body, doneBody), row))).TranslateCurrentSubset();
        Assert.True(runsOnServer == (or.Where is not null), name + " in an or");
    }

    [Fact]
    public void OrderByAndPages()
    {
        static int? Limit(Func<ILiveTable<Row, int>, LiveTableQuery<Row, int>> build, bool trust = false) =>
            Query(t => build(t).Take(5), trust).TranslateCurrentSubset().Limit;

        Assert.Equal(5, Limit(t => t.OrderBy(r => r.At)));
        Assert.Equal(5, Limit(t => t.OrderByDescending(r => r.Owner).ThenBy(r => r.Done)));
        Assert.Null(Limit(t => t.OrderBy(r => r.Text)));
        Assert.Null(Limit(t => t.OrderBy(r => r.Level)));
        Assert.Equal(5, Limit(t => t.OrderBy(r => r.Text), trust: true));
        Assert.Equal(5, Limit(t => t.OrderBy(r => r.Level), trust: true));
        Assert.Null(Limit(t => t.OrderBy(r => r.Ratio), trust: true));
        Assert.Null(Limit(t => t.OrderBy(r => r.Letter), trust: true));
        Assert.Null(Limit(t => t.OrderBy(r => r.Id * 2), trust: true));
        Assert.Null(Limit(t => t.OrderBy(r => r.Text, StringComparer.OrdinalIgnoreCase), trust: true));
        Assert.Null(Limit(t => t.Where(r => r.Done).Filter(r => r.Id > 1)));
    }

    private sealed class Rebind(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
