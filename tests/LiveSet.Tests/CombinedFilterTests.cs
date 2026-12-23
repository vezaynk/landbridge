using System.Linq.Expressions;
using DynamicData;

namespace LiveSet.Tests;

/// <summary>Queries that combine two kinds of filter apply both. (They once called themselves until the process died.)</summary>
public sealed class CombinedFilterTests
{
    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var table in new[] { "eager", "eager+index", "on-demand", "progressive" })
        {
            foreach (var query in new[] { "where+filter+top", "subset+where", "subset+where+top", "where+reactive-where", "subset+reactive-where" })
            {
                data.Add(table, query);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Both_filters_apply(string table, string query)
    {
        using var host = Host.Create(t =>
        {
            switch (table)
            {
                case "eager+index": t.AddIndex(x => x.Value, LiveIndexer.Ordered); break;
                case "on-demand": t.OnDemand(); break;
                case "progressive": t.Progressive(); break;
            }
        });
        host.Todos.Default.Reset(Enumerable.Range(0, 60).Select(i => new Todo(i, $"t{i}", Done: i % 2 == 0, ProjectId: i % 3, Value: 60 - i)));
        using var scope = host.CreateScope();
        var project = new LiveSubset(LiveWhereNode.Compare(nameof(Todo.ProjectId), LiveComparisonOperator.Equal, 1));
        using var dynamicWhere = new ReactiveVar<Expression<Func<Todo, bool>>?>(t => t.ProjectId == 1);
        using var results = (query switch
        {
            "where+filter+top" => scope.Todos.Where(t => !t.Done).Filter(t => t.ProjectId == 1).OrderBy(t => t.Value).Take(4),
            "subset+where" => scope.Todos.Query(project).Where(t => !t.Done),
            "subset+where+top" => scope.Todos.Query(project).Where(t => !t.Done).OrderBy(t => t.Value).Take(4),
            "where+reactive-where" => scope.Todos.Where(t => !t.Done).Where(dynamicWhere),
            _ => scope.Todos.Query(project).Where(dynamicWhere).Where(t => !t.Done),
        }).AsObservableCache();

        int[] Expected()
        {
            var rows = host.Todos.Default.Rows.Values.Where(t => !t.Done && t.ProjectId == 1).OrderBy(t => t.Value);
            return [.. (query.EndsWith("top", StringComparison.Ordinal) ? rows.Take(4) : rows).Select(t => t.Id).Order()];
        }

        Assert.NotEmpty(Expected());
        Assert.Equal(Expected(), results.Keys.Order());
        host.Todos.Default.Upsert(new Todo(100, "new", ProjectId: 1, Value: 0), new Todo(101, "other project", ProjectId: 2, Value: 0));
        Assert.Contains(100, results.Keys);
        Assert.Equal(Expected(), results.Keys.Order());
    }
}
