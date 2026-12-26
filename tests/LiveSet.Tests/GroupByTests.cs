using DynamicData;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class GroupByTests
{
    private sealed record Summary(int Project, int Count, int Done, long Sum, decimal Average, int Min, string? Max);

    private static LiveStream<Summary, int> Summaries(LiveStream<Todo, int> todos, Action? made = null) => todos.GroupBy(
        static t => t.ProjectId,
        g => g.Select(
            g.Count(),
            g.Count(static t => t.Done),
            g.Sum(static t => t.Value),
            g.Average(static t => t.Value),
            g.Min(static t => t.Value),
            g.Max(static t => t.Secret ? null : t.Title, StringComparer.Ordinal),
            (project, count, done, sum, average, min, max) =>
            {
                made?.Invoke();
                return new Summary(project, count, done, sum, average, min, max);
            }));

    /// <summary>Random changes from the source and the user, checked against LINQ over the rows after each, and while it is unsaved.</summary>
    [Fact]
    public async Task MatchesLinq_WhateverChanges()
    {
        for (var seed = 0; seed < 100; seed++)
        {
            var random = new Random(seed);
            var save = new TaskCompletionSource();
            using var host = Host.Create(t => t.OnInsert(Save).OnUpdate(Save).OnDelete(Save));
            Task Save(MutationContext<Todo, int> _) => save.Task;
            using var scope = host.CreateScope();
            var source = host.Todos.Default;
            Todo Row(int id) => new(id, $"t{random.Next(5)}", random.Next(2) == 0, random.Next(3), random.Next(3) == 0, random.Next(-3, 4));
            source.Reset(Enumerable.Range(0, random.Next(8)).Select(Row).ToList());
            using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
            using var groups = Summaries(scope.Todos.Query()).AsObservableCache();
            void Check()
            {
                var expected = rows.Items.Values.GroupBy(t => t.ProjectId).Select(g => new Summary(
                    g.Key, g.Count(), g.Count(t => t.Done), g.Sum(t => t.Value), g.Average(t => (decimal)t.Value), g.Min(t => t.Value),
                    g.Select(t => t.Secret ? null : t.Title).Max(StringComparer.Ordinal)));
                Assert.Equal(expected.OrderBy(s => s.Project), groups.Items.OrderBy(s => s.Project));
            }

            for (var step = 0; step < 60; step++)
            {
                switch (random.Next(5))
                {
                    case 0:
                        source.Upsert(Enumerable.Range(0, random.Next(1, 4)).Select(_ => Row(random.Next(10))).DistinctBy(r => r.Id).ToArray());
                        break;
                    case 1:
                        source.Delete(random.Next(10));
                        break;
                    case 2 when random.Next(5) == 0:
                        source.Reset(Enumerable.Range(0, random.Next(8)).Select(Row).ToList());
                        break;
                    default:
                        save = new TaskCompletionSource();
                        var row = Row(random.Next(10));
                        var change = !rows.Items.ContainsKey(row.Id) ? scope.Todos.Insert(row)
                            : random.Next(3) == 0 ? scope.Todos.Delete(row.Id)
                            : scope.Todos.Update(row.Id, _ => row);
                        Check();
                        if (random.Next(2) == 0)
                        {
                            save.SetException(new InvalidOperationException("refused"));
                        }
                        else
                        {
                            save.SetResult();
                        }

                        _ = await Record.ExceptionAsync(change.AsTask);
                        break;
                }

                Check();
            }
        }
    }

    [Fact]
    public void Draft_CountsUntilItIsRolledBack()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A", ProjectId: 1, Value: 1), new Todo(2, "B", ProjectId: 1, Value: 2), new Todo(3, "C", ProjectId: 2, Value: 3)]);
        using var groups = scope.Todos
            .GroupBy(static t => t.ProjectId, static g => g.Select(g.Count(), g.Sum(static t => t.Value), static (project, count, sum) => (project, count, sum)))
            .AsObservableCache();
        Assert.Equal([(1, 2, 3L), (2, 1, 3L)], groups.Items.Order());

        using var draft = scope.Services.GetRequiredService<ILiveTransactions>().BeginDraft();
        draft.Mutate(tx =>
        {
            tx.Insert(scope.Todos, new Todo(4, "D", ProjectId: 3, Value: 4));
            tx.Update(scope.Todos, 1, t => t with { Value = 10 });
            tx.Delete(scope.Todos, 3);
        });
        Assert.Equal([(1, 2, 12L), (3, 1, 4L)], groups.Items.Order());

        draft.Rollback();
        Assert.Equal([(1, 2, 3L), (2, 1, 3L)], groups.Items.Order());
    }

    [Fact]
    public void AChange_TouchesOnlyItsGroups()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        var source = host.Todos.Default;
        source.Reset(Enumerable.Range(0, 1000).Select(id => new Todo(id, "t", ProjectId: id % 10, Value: id)).ToList());
        var made = 0;
        using var groups = new Recorder<Summary, int>(Summaries(scope.Todos.Query(), () => made++).Changes);
        Assert.Equal(10, made);
        groups.Clear();

        made = 0;
        source.Upsert(new Todo(0, "t", ProjectId: 0, Value: 5000)); // was the smallest
        Assert.Equal((1, 10), (made, groups.Items[0].Min));

        made = 0;
        source.Upsert(new Todo(0, "t", ProjectId: 1, Value: 5000)); // moves
        Assert.Equal((2, 99, 101), (made, groups.Items[0].Count, groups.Items[1].Count));

        groups.Clear();
        source.Upsert(new Todo(0, "t", ProjectId: 1, Value: 5000, Secret: false)); // the same
        source.Upsert(new Todo(1, "s", ProjectId: 1, Value: 1)); // another title, but not the last one
        Assert.Equal(0, groups.Changes);
    }

    [Fact]
    public void Totals_LeaveOutNulls()
    {
        using var rows = new SourceCache<(int Id, int? Whole, decimal? Score), int>(static r => r.Id);
        using var groups = new LiveStream<(int Id, int? Whole, decimal? Score), int>(rows.Connect(), [])
            .GroupBy(static _ => 0, static g => g.Select(
                g.Sum(static r => r.Whole), g.Sum(static r => r.Score), g.Average(static r => r.Whole), g.Average(static r => r.Score),
                static (_, whole, score, wholeAverage, scoreAverage) => (whole, score, wholeAverage, scoreAverage)))
            .AsObservableCache();
        (long, decimal, decimal?, decimal?) Shown() => groups.Lookup(0).Value;

        rows.AddOrUpdate([(1, 10, 10.5m), (2, null, null)]);
        Assert.Equal((10L, 10.5m, 10m, 10.5m), Shown());
        rows.AddOrUpdate((2, 20, null));
        Assert.Equal((30L, 10.5m, 15m, 10.5m), Shown());
        rows.AddOrUpdate((1, null, null));
        Assert.Equal((20L, 0m, 20m, null), Shown());
        rows.Remove(2);
        Assert.Equal((0L, 0m, null, null), Shown());
    }

    /// <summary>Values that a comparer treats as equal are still different values, and the total has to be one that is there.</summary>
    [Fact]
    public void MinAndMax_ShowAValueThatExists()
    {
        for (var seed = 0; seed < 100; seed++)
        {
            var random = new Random(seed);
            using var rows = new SourceCache<Todo, int>(static t => t.Id);
            using var groups = new LiveStream<Todo, int>(rows.Connect(), [])
                .GroupBy(static t => t.ProjectId, static g => g.Select(
                    g.Min(static t => t.Title, StringComparer.OrdinalIgnoreCase),
                    g.Max(static t => t.Title, StringComparer.OrdinalIgnoreCase),
                    static (_, min, max) => (min, max)))
                .AsObservableCache();
            for (var step = 0; step < 60; step++)
            {
                var id = random.Next(6);
                if (random.Next(3) == 0)
                {
                    rows.Remove(id);
                }
                else
                {
                    rows.AddOrUpdate(new Todo(id, new[] { "a", "A", "b", "B", "bB", "Bb", "BB" }[random.Next(7)]));
                }

                var titles = rows.Items.Select(t => t.Title).ToList();
                Assert.Equal(titles.Count > 0, groups.Lookup(0).HasValue);
                if (titles.Count > 0)
                {
                    var (min, max) = groups.Lookup(0).Value;
                    Assert.Contains(min, titles);
                    Assert.Contains(max, titles);
                    Assert.Equal(titles.Min(StringComparer.OrdinalIgnoreCase), min, ignoreCase: true);
                    Assert.Equal(titles.Max(StringComparer.OrdinalIgnoreCase), max, ignoreCase: true);
                }
            }
        }
    }

    [Fact]
    public async Task EmptyTable_HasNoGroups_AndAnErrorInALambdaIsTheQuerysError()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([]);
        Assert.Empty(await Summaries(scope.Todos.Query()).ToListAsync());

        host.Todos.Default.Reset([new Todo(1, "A")]);
        var broken = scope.Todos.GroupBy(static t => t.ProjectId, g => g.Select(g.Sum(static t => (long)(1 / t.Value)), static (_, sum) => sum));
        await Assert.ThrowsAsync<DivideByZeroException>(() => broken.ToListAsync());
    }

    [Fact]
    public async Task ComposesWithFiltersAndJoins()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Projects.Default.Reset([new Project(1, "one"), new Project(2, "two")]);
        host.Todos.Default.Reset([new Todo(1, "A", ProjectId: 1), new Todo(2, "B", ProjectId: 1), new Todo(3, "C", ProjectId: 2), new Todo(4, "D", Done: true, ProjectId: 2)]);

        var busy = scope.Todos
            .Where(t => !t.Done)
            .GroupBy(static t => t.ProjectId, static g => g.Select(g.Count(), static (project, open) => (Project: project, Open: open)))
            .Where(static p => p.Open > 1)
            .LeftJoin(scope.Projects, static p => p.Project, static (p, project) => $"{project?.Name}: {p.Open}");
        Assert.Equal(["one: 2"], await busy.ToListAsync());
    }

    /// <summary>An equality check can hold back a new version of a row. The totals must take out the one they counted.</summary>
    [Fact]
    public void RowVersionsHeldBack_DoNotSkewTotals()
    {
        using var rows = new SourceCache<Todo, int>(static t => t.Id);
        using var groups = new LiveStream<Todo, int>(rows.Connect().IgnoreUpdateWhen(static (a, b) => a.Title == b.Title), [])
            .GroupBy(static t => t.ProjectId, static g => g.Select(g.Sum(static t => t.Value), static (_, sum) => sum))
            .AsObservableCache();
        rows.AddOrUpdate(new Todo(1, "A", Value: 1));
        rows.AddOrUpdate(new Todo(1, "A", Value: 10));
        rows.AddOrUpdate(new Todo(1, "B", Value: 3));
        Assert.Equal(3, groups.Lookup(0).ValueOrDefault());
    }
}
