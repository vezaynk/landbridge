using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>A change to one row costs a query about one row of work, whichever engine serves it.</summary>
public sealed class WorkPerChangeTests
{
    private const int Rows = 2_000;

    private static readonly LiveIndex<Todo, int> ByProject = LiveIndex.By((Todo t) => t.ProjectId);

    private static Action<LiveTableBuilder<Todo, int>>? Setup(string mode) => mode switch
    {
        "eager" => null,
        "unrelated index" => t => t.AddIndex(x => x.Title),
        "used index" => t => t.AddIndex(x => x.ProjectId),
        "ordered index" => t => t.AddIndex(x => x.Value, LiveIndexer.Ordered),
        "progressive" => t => t.Progressive(),
        "progressive with index" => t => t.Progressive().AddIndex(x => x.ProjectId),
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    public static TheoryData<string, int, int?> Queries()
    {
        var data = new TheoryData<string, int, int?>();
        foreach (var mode in new[] { "eager", "unrelated index", "used index", "ordered index", "progressive", "progressive with index" })
        {
            data.Add(mode, 0, null);
            data.Add(mode, 0, 5);
            data.Add(mode, 3, 5);
        }

        return data;
    }

    private static LiveTableQuery<Todo, int> Build(ILiveTable<Todo, int> todos, ReactiveVar<int> project, Func<Todo, bool> filter, int skip, int? take)
    {
        var query = todos.Where(t => t.ProjectId == project.Value).Filter(filter).OrderBy(t => t.Value);
        query = skip > 0 ? query.Skip(skip) : query;
        return take is { } count ? query.Take(count) : query;
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public void AChangeIsNotFollowedByAScan(string mode, int skip, int? take)
    {
        using var host = Host.Create(Setup(mode));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset(Enumerable.Range(0, Rows).Select(i => new Todo(i, $"t{i}", Value: i)));
        using var project = new ReactiveVar<int>(0);
        var evaluated = 0;
        using var recorder = new Recorder<Todo, int>(Build(scope.Todos, project, t =>
        {
            evaluated++;
            return !t.Done;
        }, skip, take));
        Assert.Equal(take ?? Rows - skip, recorder.Items.Count);

        evaluated = 0;
        host.Todos.Default.Upsert(new Todo(skip, "changed", Value: skip));
        Assert.Equal("changed", recorder.Items[skip].Title);
        Assert.InRange(evaluated, 1, 40);
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public void TheResultStaysWhatAFullEvaluationGives(string mode, int skip, int? take)
    {
        using var host = Host.Create(Setup(mode));
        using var scope = host.CreateScope();
        var random = new Random(skip + (take ?? 0) + mode.Length);
        var model = new Dictionary<int, Todo>();
        Todo Row(int id) => new(id, $"t{random.Next(3)}", Done: random.Next(4) == 0, ProjectId: random.Next(3), Value: random.Next(6));
        void Put(int id) => model[id] = Row(id);

        for (var id = 0; id < 60; id++)
        {
            Put(id);
        }

        var source = host.Todos.Default;
        source.Reset([.. model.Values]);
        using var project = new ReactiveVar<int>(0);
        using var recorder = new Recorder<Todo, int>(Build(scope.Todos, project, t => !t.Done, skip, take));
        for (var step = 0; step < 300; step++)
        {
            switch (random.Next(12))
            {
                case < 7:
                    var changed = random.Next(80);
                    Put(changed);
                    source.Upsert(model[changed]);
                    break;
                case < 9:
                    var removed = random.Next(80);
                    model.Remove(removed);
                    source.Delete(removed);
                    break;
                case < 11:
                    project.Value = random.Next(4);
                    break;
                default:
                    foreach (var id in model.Keys.ToList())
                    {
                        Put(id);
                    }

                    source.Reset([.. model.Values]);
                    break;
            }

            var expected = model.Values.Where(t => t.ProjectId == project.Value && !t.Done)
                .OrderBy(t => t.Value).ThenBy(t => t.Id).Skip(skip).Take(take ?? int.MaxValue).ToDictionary(t => t.Id);
            Assert.Equal(expected.OrderBy(p => p.Key), recorder.Items.OrderBy(p => p.Key));
        }
    }

    [Fact]
    public void AnIndexLookupDoesNotCopyItsGroupOnEveryChange()
    {
        static long PerChange(int rows)
        {
            using var host = Host.Create();
            using var scope = host.CreateScope();
            host.Todos.Default.Reset(Enumerable.Range(0, rows).Select(i => new Todo(i, "a", ProjectId: 1)));
            using var recorder = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(1)));
            for (var i = 0; i < 20; i++)
            {
                host.Todos.Default.Upsert(new Todo(0, $"warm{i}", ProjectId: 1));
            }

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 50; i++)
            {
                host.Todos.Default.Upsert(new Todo(0, $"b{i}", ProjectId: 1));
            }

            return (GC.GetAllocatedBytesForCurrentThread() - before) / 50;
        }

        Assert.InRange(PerChange(5_000), 1, 3 * PerChange(10));
    }

    [Theory]
    [InlineData("eager")]
    [InlineData("progressive")]
    public void AnIndexLookupCanBeOrderedFilteredAndCut(string mode)
    {
        using var host = Host.Create(Setup(mode));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset(Enumerable.Range(0, 20).Select(i => new Todo(i, $"t{i % 2}", Done: i == 18, ProjectId: i % 2, Value: i)));
        using var project = new ReactiveVar<int>(0);
        var query = scope.Todos.Where(ByProject.Is(project)).OrderByDescending(t => t.Title).ThenByDescending(t => t.Value).Take(3).Where(t => !t.Done);
        using var recorder = new Recorder<Todo, int>(query);
        Assert.Equal([12, 14, 16], recorder.Items.Keys.Order());
        Assert.True(query.Order!.Compare(recorder.Items[16], recorder.Items[14]) < 0);

        host.Todos.Default.Upsert(new Todo(30, "t0", Value: 15));
        Assert.Equal([14, 16, 30], recorder.Items.Keys.Order());

        project.Value = 1;
        Assert.Equal([15, 17, 19], recorder.Items.Keys.Order());

        using var second = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(1)).OrderBy(t => t.Value).Skip(1).Take(2));
        Assert.Equal([3, 5], second.Items.Keys.Order());
    }
}
