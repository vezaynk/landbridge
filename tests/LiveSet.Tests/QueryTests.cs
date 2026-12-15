using DynamicData;
using DynamicData.Binding;

namespace LiveSet.Tests;

public sealed class QueryTests
{
    private sealed record TodoView(int Id, string Title, string? Project);

    private sealed record TitleView(int Id, string Title);

    [Fact]
    public void Pipeline_FilterJoinSort_FollowsUpstreamAndParameters()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        using var search = new ReactiveVar<string>(string.Empty);
        var view = new List<TodoView>();
        using var subscription = scope.Projects.Connect()
            .RightJoin(
                scope.Todos.Connect().Filter(search, (t, s) => t.Title.Contains(s, StringComparison.OrdinalIgnoreCase)),
                t => t.ProjectId,
                (key, project, todo) => new TodoView(todo.Id, todo.Title, project.HasValue ? project.Value.Name : null))
            .SortAndBind(view, SortExpressionComparer<TodoView>.Ascending(v => v.Id))
            .Subscribe();

        // Child before its parent.
        host.Todos.Default.Upsert(new Todo(2, "Write spec", ProjectId: 1), new Todo(1, "Buy milk", ProjectId: 2));
        Assert.Equal([new(1, "Buy milk", null), new(2, "Write spec", null)], view);

        // Parent arrives late.
        host.Projects.Default.Upsert(new Project(1, "Docs"));
        Assert.Equal([new(1, "Buy milk", null), new(2, "Write spec", "Docs")], view);

        // Parent rename.
        host.Projects.Default.Upsert(new Project(1, "Documentation"));
        Assert.Equal([new(1, "Buy milk", null), new(2, "Write spec", "Documentation")], view);

        // Reactive filter.
        search.Value = "spec";
        Assert.Equal([new TodoView(2, "Write spec", "Documentation")], view);
        search.Value = string.Empty;
        Assert.Equal(2, view.Count);

        // Parent delete.
        host.Projects.Default.Delete(1);
        Assert.Equal([new(1, "Buy milk", null), new(2, "Write spec", null)], view);

        // Sort follows inserts.
        host.Todos.Default.Upsert(new Todo(0, "First"));
        Assert.Equal([0, 1, 2], view.Select(v => v.Id));
    }

    [Fact]
    public void UnprojectedColumnUpdate_EmitsNothingDownstream()
    {
        using var host = Host.Create(t => t.OnUpdate(_ => new TaskCompletionSource().Task)); // stays pending
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var recorder = new Recorder<TitleView, int>(
            scope.Todos.Connect().Transform(t => new TitleView(t.Id, t.Title)).DistinctRecords());
        Assert.Equal(1, recorder.Changes);
        recorder.Clear();

        host.Todos.Default.Upsert(new Todo(1, "A", Done: true));
        scope.Todos.Update(1, t => t with { Value = 5 });

        Assert.Equal(0, recorder.Changes);

        host.Todos.Default.Upsert(new Todo(1, "B", Done: true));
        Assert.Equal(1, recorder.Changes);
    }

    [Fact]
    public void ReactiveVar_ReplaysAndEmitsOnlyOnChange()
    {
        using var variable = new ReactiveVar<int>(1);
        var seen = new List<int>();
        using var subscription = variable.Subscribe(seen.Add);
        variable.Value = 1;
        variable.Value = 2;
        variable.Value = 2;
        Assert.Equal([1, 2], seen);
    }

    [Fact]
    public async Task ReactiveVar_ThrowingSubscriber_StillDrainsConcurrentQueuedValue()
    {
        using var variable = new ReactiveVar<int>(0);
        using var inOnNext1 = new ManualResetEventSlim();
        using var releaseOnNext1 = new ManualResetEventSlim();
        var seen = new List<int>();
        using var subscription = variable.Subscribe(v =>
        {
            seen.Add(v);
            if (v == 1)
            {
                inOnNext1.Set();
                Assert.True(releaseOnNext1.Wait(TimeSpan.FromSeconds(5)));
                throw new InvalidOperationException("boom on 1");
            }
        });

        var set1Task = Task.Run(() => variable.Value = 1);
        try
        {
            Assert.True(inOnNext1.Wait(TimeSpan.FromSeconds(5)));
            variable.Value = 2;
        }
        finally
        {
            releaseOnNext1.Set();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => set1Task);
        Assert.Equal(2, variable.Value);
        Assert.Equal([0, 1, 2], seen);
    }

    [Fact]
    public void Filter_TwoAndThreeVariables()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a", Value: 1, ProjectId: 1), new Todo(2, "b", Value: 2, ProjectId: 1), new Todo(3, "c", Value: 2, ProjectId: 2)]);
        using var value = new ReactiveVar<int>(2);
        using var project = new ReactiveVar<int>(1);
        using var done = new ReactiveVar<bool>(false);
        using var two = scope.Todos.Connect().Filter((value, project), (t, v, p) => t.Value == v && t.ProjectId == p).AsObservableCache();
        using var three = scope.Todos.Connect().Filter((value, project, done), (t, v, p, d) => t.Value == v && t.ProjectId == p && t.Done == d).AsObservableCache();
        Assert.Equal([2], two.Keys);
        Assert.Equal([2], three.Keys);
        project.Value = 2;
        Assert.Equal([3], two.Keys);
        done.Value = true;
        Assert.Empty(three.Keys);
    }
}
