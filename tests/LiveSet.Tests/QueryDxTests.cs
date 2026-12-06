using System.Reactive.Linq;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet.Tests;

public sealed class QueryDxTests
{
    private sealed record TaskRow(int Id, string Title, int? ProjectId, int Priority = 0);

    private sealed record JoinedView(int Id, string Title, string? ProjectName);

    [Fact]
    public void LeftJoin_NullableForeignKey_HandlesZeroKeyParentWithoutSentinelCollision_AndPropagatesParentEdits()
    {
        using var tasks = new SourceCache<TaskRow, int>(t => t.Id);
        using var projects = new SourceCache<Project, int>(p => p.Id);

        // Seed both caches before subscribing: right-first subscription must emit one clean snapshot with no transient null.
        projects.AddOrUpdate(new Project(0, "ZeroProject"));
        projects.AddOrUpdate(new Project(1, "Alpha"));
        tasks.AddOrUpdate(new TaskRow(1, "with-null", ProjectId: null));
        tasks.AddOrUpdate(new TaskRow(2, "with-zero", ProjectId: 0));
        tasks.AddOrUpdate(new TaskRow(3, "with-one-a", ProjectId: 1));
        tasks.AddOrUpdate(new TaskRow(4, "with-one-b", ProjectId: 1));
        tasks.AddOrUpdate(new TaskRow(5, "with-missing", ProjectId: 99));

        var batches = 0;
        using var joined = tasks.Connect()
            .LeftJoin(projects.Connect(), t => t.ProjectId, (t, p) => new JoinedView(t.Id, t.Title, p?.Name))
            .Do(_ => batches++)
            .AsObservableCache();

        Assert.Equal(1, batches);
        Assert.Null(joined.Lookup(1).Value.ProjectName);
        Assert.Equal("ZeroProject", joined.Lookup(2).Value.ProjectName);
        Assert.Equal("Alpha", joined.Lookup(3).Value.ProjectName);
        Assert.Equal("Alpha", joined.Lookup(4).Value.ProjectName);
        Assert.Null(joined.Lookup(5).Value.ProjectName);

        // Parent rename reaches every child referencing that parent in one batch.
        projects.AddOrUpdate(new Project(1, "AlphaPrime"));
        Assert.Equal("AlphaPrime", joined.Lookup(3).Value.ProjectName);
        Assert.Equal("AlphaPrime", joined.Lookup(4).Value.ProjectName);

        // Parent arriving late resolves waiting child.
        projects.AddOrUpdate(new Project(99, "Late"));
        Assert.Equal("Late", joined.Lookup(5).Value.ProjectName);

        // Child reassigning FK moves between parents (and to null).
        tasks.AddOrUpdate(new TaskRow(3, "moved-to-zero", ProjectId: 0));
        Assert.Equal("ZeroProject", joined.Lookup(3).Value.ProjectName);
        tasks.AddOrUpdate(new TaskRow(3, "detached", ProjectId: null));
        Assert.Null(joined.Lookup(3).Value.ProjectName);

        // Parent delete clears remaining child's parent without removing the child row.
        projects.RemoveKey(1);
        Assert.True(joined.Lookup(4).HasValue);
        Assert.Null(joined.Lookup(4).Value.ProjectName);
    }

    [Fact]
    public void InnerJoin_AddsAndRemovesRowsAsParentMatchesChange()
    {
        using var tasks = new SourceCache<TaskRow, int>(t => t.Id);
        using var projects = new SourceCache<Project, int>(p => p.Id);

        tasks.AddOrUpdate(new TaskRow(1, "unassigned", ProjectId: null));
        tasks.AddOrUpdate(new TaskRow(2, "waiting", ProjectId: 10));

        using var joined = tasks.Connect()
            .InnerJoin(projects.Connect(), t => t.ProjectId, (t, p) => new JoinedView(t.Id, t.Title, p.Name))
            .AsObservableCache();

        Assert.Empty(joined.Items);

        projects.AddOrUpdate(new Project(10, "Ten"));
        Assert.Equal([new JoinedView(2, "waiting", "Ten")], joined.Items);

        tasks.AddOrUpdate(new TaskRow(2, "unassigned-now", ProjectId: null));
        Assert.Empty(joined.Items);

        tasks.AddOrUpdate(new TaskRow(2, "reassigned", ProjectId: 10));
        Assert.Single(joined.Items);

        projects.RemoveKey(10);
        Assert.Empty(joined.Items);
    }

    [Fact]
    public void LiveStream_TracksSourcesAcrossWhereSelectAndJoins_WithoutDuplicates()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();

        var search = new ReactiveVar<string>("");
        var stream = scope.Todos
            .Where(search, (t, s) => s.Length == 0 || t.Title.Contains(s, StringComparison.Ordinal))
            .LeftJoin(scope.Projects!, t => t.ProjectId, (t, p) => new JoinedView(t.Id, t.Title, p?.Name))
            .LeftJoin(scope.Projects!, v => 1, (v, _) => v)
            .Select(v => v.Title);

        Assert.Equal(2, stream.Sources.Count);
        Assert.Same(scope.Todos, stream.Sources[0]);
        Assert.Same(scope.Projects, stream.Sources[1]);
    }

    [Fact]
    public void LiveOrder_ComposesAscendingDescendingAndReverse()
    {
        TaskRow[] items =
        [
            new(1, "b", null, Priority: 2),
            new(2, "a", null, Priority: 1),
            new(3, "a", null, Priority: 2),
            new(4, "c", null, Priority: 1),
        ];

        var order = LiveOrder
            .ByDescending((TaskRow r) => r.Priority)
            .ThenBy(r => r.Title, StringComparer.Ordinal)
            .ThenBy(r => r.Id);

        Assert.Equal([3, 1, 2, 4], items.Order(order).Select(r => r.Id));
        Assert.Equal([4, 2, 1, 3], items.Order(order.Reverse()).Select(r => r.Id));
    }

    [Fact]
    public void Watch_ReplaysNoneOrCurrentImmediately_AndTracksInsertUpdateDeleteWithoutDuplicateEmits()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();

        var seen = new List<Optional<Todo>>();
        using var sub = scope.Todos.Watch(7).Subscribe(seen.Add);

        // Immediately replays None when absent.
        Assert.Single(seen);
        Assert.False(seen[0].HasValue);

        // Unrelated key does not emit.
        host.Todos.Default.Upsert(new Todo(1, "other"));
        Assert.Single(seen);

        // Watched key inserted -> Some.
        host.Todos.Default.Upsert(new Todo(7, "first"));
        Assert.Equal(2, seen.Count);
        Assert.Equal("first", seen[1].Value.Title);

        // Equal upsert -> suppressed.
        host.Todos.Default.Upsert(new Todo(7, "first"));
        Assert.Equal(2, seen.Count);

        // Updated -> Some(new).
        host.Todos.Default.Upsert(new Todo(7, "second"));
        Assert.Equal(3, seen.Count);
        Assert.Equal("second", seen[2].Value.Title);

        // Deleted -> None.
        host.Todos.Default.Delete(7);
        Assert.Equal(4, seen.Count);
        Assert.False(seen[3].HasValue);

        // Subscribing when key already exists replays Some immediately without None first.
        host.Todos.Default.Upsert(new Todo(9, "existing"));
        var existingSeen = new List<Optional<Todo>>();
        using var sub2 = scope.Todos.Watch(9).Subscribe(existingSeen.Add);
        Assert.Single(existingSeen);
        Assert.Equal("existing", existingSeen[0].Value.Title);
    }

    [Fact]
    public async Task LeftJoin_ConcurrentLeftAndRightUpdates_SerializesOnNextAndNeverLeavesStaleJoinedValue()
    {
        using var tasks = new SourceCache<TaskRow, int>(t => t.Id);
        using var projects = new SourceCache<Project, int>(p => p.Id);
        tasks.AddOrUpdate(new TaskRow(1, "0", ProjectId: 1));
        projects.AddOrUpdate(new Project(1, "0"));

        var activeOnNext = 0;
        var maxOverlap = 0;
        JoinedView? latest = null;

        using var sub = tasks.Connect()
            .LeftJoin(projects.Connect(), t => t.ProjectId, (t, p) => new JoinedView(t.Id, t.Title, p?.Name))
            .Subscribe(changes =>
            {
                var current = Interlocked.Increment(ref activeOnNext);
                int seenMax;
                do
                {
                    seenMax = Volatile.Read(ref maxOverlap);
                }
                while (current > seenMax && Interlocked.CompareExchange(ref maxOverlap, current, seenMax) != seenMax);

                try
                {
                    foreach (var change in changes)
                    {
                        if (change.Reason != ChangeReason.Remove)
                        {
                            latest = change.Current;
                        }
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref activeOnNext);
                }
            });

        for (var i = 1; i <= 500; i++)
        {
            var stamp = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var t1 = Task.Run(() => tasks.AddOrUpdate(new TaskRow(1, stamp, ProjectId: 1)));
            var t2 = Task.Run(() => projects.AddOrUpdate(new Project(1, stamp)));
            await Task.WhenAll(t1, t2);

            Assert.Equal(1, Volatile.Read(ref maxOverlap));
            Assert.Equal(new JoinedView(1, stamp, stamp), latest);
        }
    }

    [Fact]
    public void ToLiveStream_ParamsSources_PreservesSourcesAndComposesWithLiveStreamOperators()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "alpha", ProjectId: 1)]);
        host.Projects.Default.Reset([new Project(1, "One")]);

        using var scope = host.CreateScope();
        var stream = scope.Todos.Connect()
            .Transform(t => t with { Title = t.Title.ToUpperInvariant() })
            .ToLiveStream(scope.Todos, scope.Projects);

        Assert.Equal([scope.Todos, scope.Projects], stream.Sources);
        using var cache = stream.Where(t => t.Title == "ALPHA").AsObservableCache();
        Assert.Equal(1, cache.Count);
    }
}
