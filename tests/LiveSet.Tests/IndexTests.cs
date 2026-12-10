using DynamicData;

namespace LiveSet.Tests;

public sealed class IndexTests
{
    private static readonly LiveIndex<Todo, int> ByProject = new(t => t.ProjectId);

    private static readonly LiveIndex<Todo, string> ByTitle = new(t => t.Title);

    private static readonly LiveIndex<Todo, string> ByTitleOrThrow = new(t => t.Title == "boom" ? throw new FormatException("bad row") : t.Title);

    [Fact]
    public void NullIndexedValue_JoinsNoGroup_AndTheIndexKeepsGoing()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a")]);
        using var recorder = new Recorder<Todo, int>(scope.Todos.Where(ByTitle.Is("a")));

        host.Todos.Default.Upsert(new Todo(2, null!));
        host.Todos.Default.Upsert(new Todo(3, "a"));

        Assert.Equal([1, 3], recorder.Items.Keys.Order());
        Assert.Null(recorder.Error);
        Assert.Null(((ILiveStatus)scope.Todos).Error);
    }

    [Fact]
    public void ANullLookupValue_MatchesNothing_NotTheRowsThatHaveNoValue_AndFollowsTheNextValue()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a"), new Todo(2, null!), new Todo(3, "c")]);
        using var title = new ReactiveVar<string>("a");
        using var recorder = new Recorder<Todo, int>(scope.Todos.Where(ByTitle.Is(title)));
        Assert.Equal([1], recorder.Items.Keys);

        title.Value = null!;
        Assert.Empty(recorder.Items);
        Assert.Null(recorder.Error);

        title.Value = "c";
        Assert.Equal([3], recorder.Items.Keys);
        Assert.DoesNotContain(recorder.ChangeSets.SelectMany(c => c), c => c.Key == 2);
    }

    [Fact]
    public void ANullLookupValue_NeverShowsARowWhoseSelectorThrows()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a"), new Todo(2, null!), new Todo(3, "boom")]);
        using var title = new ReactiveVar<string>(null!);
        using var recorder = new Recorder<Todo, int>(scope.Todos.Where(ByTitleOrThrow.Is(title)));

        Assert.IsType<FormatException>(recorder.Error); // the throwing row fails the index's queries
        Assert.DoesNotContain(recorder.ChangeSets.SelectMany(c => c), c => c.Key is 2 or 3);
    }

    [Fact]
    public void ThrowingSelector_FailsTheIndexQueries_NotTheTable_AndClearsWhenTheRowChanges()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a")]);
        using var indexed = new Recorder<Todo, int>(scope.Todos.Where(ByTitleOrThrow.Is("a")));
        using var other = new Recorder<Todo, int>(scope.Todos.Where(t => t.Title == "a"));

        host.Todos.Default.Upsert(new Todo(2, "boom"));

        Assert.IsType<FormatException>(indexed.Error);
        Assert.Null(other.Error);
        Assert.Null(((ILiveStatus)scope.Todos).Error);

        // A query while the bad row is there fails too; once it is fixed, queries work again.
        using var during = new Recorder<Todo, int>(scope.Todos.Where(ByTitleOrThrow.Is("a")));
        Assert.IsType<FormatException>(during.Error);
        host.Todos.Default.Upsert(new Todo(2, "a"));
        using var after = new Recorder<Todo, int>(scope.Todos.Where(ByTitleOrThrow.Is("a")));
        Assert.Null(after.Error);
        Assert.Equal([1, 2], after.Items.Keys.Order());
        host.Todos.Default.Upsert(new Todo(3, "a"));
        Assert.Equal([1, 2, 3], after.Items.Keys.Order());
    }

    [Fact]
    public void SubscriberThatThrows_EndsOnlyItsOwnQuery()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1)]);
        using var steady = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(1)));
        using var throwing = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(1)), rows =>
        {
            if (rows.ContainsKey(2))
            {
                throw new InvalidOperationException("render failed");
            }
        });

        host.Todos.Default.Upsert(new Todo(2, "b", ProjectId: 1));
        host.Todos.Default.Upsert(new Todo(3, "c", ProjectId: 1));

        Assert.Equal([1, 2, 3], steady.Items.Keys.Order());
        Assert.Null(steady.Error);
        Assert.False(throwing.Items.ContainsKey(3)); // detached: Rx drops a subscriber that throws
        Assert.Null(((ILiveStatus)scope.Todos).Error);
    }

    [Fact]
    public void Lookup_FollowsInsertsUpdatesMovesAndDeletes()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2), new Todo(3, "c", ProjectId: 1)]);
        using var recorder = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(1)));
        Assert.Equal([1, 3], recorder.Items.Keys.Order());

        host.Todos.Default.Upsert(new Todo(4, "d", ProjectId: 1));
        host.Todos.Default.Upsert(new Todo(1, "a2", ProjectId: 1));
        Assert.Equal("a2", recorder.Items[1].Title);

        host.Todos.Default.Upsert(new Todo(3, "c", ProjectId: 2)); // moves out
        host.Todos.Default.Upsert(new Todo(2, "b", ProjectId: 1)); // moves in
        host.Todos.Default.Delete(4);
        Assert.Equal([1, 2], recorder.Items.Keys.Order());
        Assert.Null(recorder.Error);
    }

    [Fact]
    public async Task Lookup_IncludesOptimisticRowsAndDropsThemOnRollback()
    {
        var persist = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnInsert(_ => persist.Task));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1)]);
        using var recorder = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(1)));

        var tx = scope.Todos.Insert(new Todo(2, "new", ProjectId: 1));
        Assert.Equal([1, 2], recorder.Items.Keys.Order());

        persist.SetException(new InvalidOperationException("nope"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted);
        Assert.Equal([1], recorder.Items.Keys);
    }

    [Fact]
    public void ReactiveValue_SwitchesGroupsIncludingEmptyOnes()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        using var project = new ReactiveVar<int>(1);
        using var recorder = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(project)));
        Assert.Equal([1], recorder.Items.Keys);

        project.Value = 2;
        Assert.Equal([2], recorder.Items.Keys);

        project.Value = 9; // no rows yet
        Assert.Empty(recorder.Items);

        host.Todos.Default.Upsert(new Todo(3, "c", ProjectId: 9));
        Assert.Equal([3], recorder.Items.Keys);
        Assert.Null(recorder.Error);
    }

    [Fact]
    public void GroupThatEmptiesAndRefills_IsFollowed()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1)]);
        using var recorder = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(1)));

        host.Todos.Default.Delete(1);
        Assert.Empty(recorder.Items);

        host.Todos.Default.Upsert(new Todo(2, "b", ProjectId: 1));
        host.Todos.Default.Upsert(new Todo(3, "c", ProjectId: 3), new Todo(4, "d", ProjectId: 1));
        Assert.Equal([2, 4], recorder.Items.Keys.Order());
    }

    [Fact]
    public void Index_IsBuiltOnFirstQuery_SharedAndDroppedWithTheLast()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        var table = scope.Todos;
        var index = new LiveIndex<Todo, int>(t => t.ProjectId);
        var host1 = LiveIndexHost<Todo, int, int>.For(table, index, table.Connect);
        var query1 = table.Where(index.Is(1));
        var query2 = table.Where(index.Is(2));
        Assert.False(host1.IsBuilt);

        var first = new Recorder<Todo, int>(query1);
        var second = new Recorder<Todo, int>(query2);
        Assert.True(host1.IsBuilt);
        Assert.Same(host1, LiveIndexHost<Todo, int, int>.For(table, index, table.Connect));
        Assert.NotSame(host1, LiveIndexHost<Todo, int, int>.For(table, ByProject, table.Connect));
        Assert.Equal([1], first.Items.Keys);
        Assert.Equal([2], second.Items.Keys);

        first.Dispose();
        Assert.True(host1.IsBuilt);
        second.Dispose();
        Assert.False(host1.IsBuilt);

        using var again = new Recorder<Todo, int>(query1);
        Assert.True(host1.IsBuilt);
        Assert.Equal([1], again.Items.Keys);
    }

    [Fact]
    public void LookupOfAbsentValue_EmitsLikeWhere()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1)]);
        using var viaWhere = new Recorder<Todo, int>(scope.Todos.Where(t => t.ProjectId == 5));
        using var viaIndex = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(5)));
        Assert.Equal(viaWhere.ChangeSets.Count, viaIndex.ChangeSets.Count);
        Assert.Empty(viaIndex.Items);
    }

    [Fact]
    public void Stream_CarriesTheTableAsItsStatusSource()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        var stream = scope.Todos.Where(ByProject.Is(1));
        Assert.Same(scope.Todos, Assert.Single(stream.Sources));
    }

    [Fact]
    public void RandomChanges_MatchWhere()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        var random = new Random(408);
        using var project = new ReactiveVar<int>(0);
        var byIndex = Enumerable.Range(0, 4).Select(p => new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(p)))).ToList();
        var byWhere = Enumerable.Range(0, 4).Select(p => new Recorder<Todo, int>(scope.Todos.Where(t => t.ProjectId == p))).ToList();
        using var switchingIndex = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(project)));
        using var switchingWhere = new Recorder<Todo, int>(scope.Todos.Where(project, (t, p) => t.ProjectId == p));
        try
        {
            for (var step = 0; step < 2000; step++)
            {
                var id = random.Next(30);
                switch (random.Next(10))
                {
                    case < 6: host.Todos.Default.Upsert(new Todo(id, "t" + step, ProjectId: random.Next(5))); break;
                    case < 9: host.Todos.Default.Delete(id); break;
                    default: project.Value = random.Next(5); break;
                }

                for (var p = 0; p < 4; p++)
                {
                    Assert.Equal(byWhere[p].Items, byIndex[p].Items);
                }

                Assert.Equal(switchingWhere.Items, switchingIndex.Items);
            }
        }
        finally
        {
            byIndex.ForEach(r => r.Dispose());
            byWhere.ForEach(r => r.Dispose());
        }
    }
}
