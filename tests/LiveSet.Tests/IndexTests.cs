using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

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

    // PR #414 review Finding 3: nullable columns (int?, string?) and Is(null) must work and match nothing.
    [Fact]
    public void NullableIndex_SupportsNullableValueTypesAndNullLookup()
    {
        var byNullableProject = new LiveIndex<Todo, int?>(t => t.ProjectId == 0 ? null : t.ProjectId);
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "unassigned", ProjectId: 0), new Todo(2, "p1", ProjectId: 1)]);
        using var scope = host.CreateScope();

        using var nullLookup = new Recorder<Todo, int>(scope.Todos.Where(byNullableProject.Is((int?)null)));
        Assert.Empty(nullLookup.Items);

        using var reactive = new ReactiveVar<int?>(null);
        using var matched = new Recorder<Todo, int>(scope.Todos.Where(byNullableProject.Is(reactive)));
        Assert.Empty(matched.Items);

        reactive.Value = 1;
        Assert.Equal([2], matched.Items.Keys);

        reactive.Value = null;
        Assert.Empty(matched.Items);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NonNullableIndex_TakesANullableLookupValue_AndNullMatchesNothing(bool onDemand)
    {
        var byProject = LiveIndex.By((Todo t) => t.ProjectId);
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source.Default.Reset([new Todo(1, "a", ProjectId: 0), new Todo(2, "b", ProjectId: 1)]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(
            t => t.Id, t => _ = onDemand ? t.InMemory(source).OnDemand(o => o.Strict = true) : t.InMemory(source));
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        int? selected = null;
        using var none = new Recorder<Todo, int>(table.Where(byProject.Is(selected)));
        Assert.Empty(none.Items); // not the rows whose value is default(int)

        selected = 1;
        using var one = new Recorder<Todo, int>(table.Where(byProject.Is(selected)));
        Assert.Equal([2], one.Items.Keys);

        using var reactive = new ReactiveVar<int?>(null);
        using var latest = new Recorder<Todo, int>(table.Where(byProject.Is(reactive)));
        Assert.Empty(latest.Items);
        reactive.Value = 1;
        Assert.Equal([2], latest.Items.Keys);

        Assert.Same(byProject.Is(selected).Index, byProject.Is(reactive).Index); // one set of groups
        Assert.Contains("typed null", Assert.Throws<ArgumentNullException>(() => byProject.Is(null!)).Message, StringComparison.Ordinal);
    }

    // PR #414 review Finding 2: scope disposal completes indexed queries (unsubscribing external ReactiveVars even on
    // null lookup) and post-dispose subscriptions throw/fail with ObjectDisposedException instead of hanging.
    [Fact]
    public void Disposal_CompletesIndexedQueryAndUnsubscribesReactiveVar_AndPostDisposeFailsWithOde()
    {
        var byTitle = new LiveIndex<Todo, string?>(t => t.Title);
        var reactiveDisposed = 0;
        var reactiveSubject = new System.Reactive.Subjects.BehaviorSubject<string?>(null);
        var tracked = System.Reactive.Linq.Observable.Create<string?>(o =>
        {
            var sub = reactiveSubject.Subscribe(o);
            return System.Reactive.Disposables.Disposable.Create(() =>
            {
                Interlocked.Increment(ref reactiveDisposed);
                sub.Dispose();
            });
        });

        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a")]);
        var scope = host.CreateScope();
        var completed = false;
        using var sub = scope.Todos.Where(byTitle.Is(tracked)).Subscribe(_ => { }, _ => { }, () => completed = true);

        scope.Dispose();
        Assert.True(completed);
        Assert.Equal(1, reactiveDisposed);

        Exception? postDisposeError = null;
        var thrown = Record.Exception(() =>
        {
            using var late = scope.Todos.Where(byTitle.Is("a")).Subscribe(_ => { }, ex => postDisposeError = ex);
        });
        Assert.True(thrown is ObjectDisposedException || postDisposeError is ObjectDisposedException);
    }

    // PR #414 review Finding 4: subscribing to an already-faulted index must emit OnError without a partial initial OnNext.
    [Fact]
    public void AlreadyFaultedIndex_EmitsErrorWithoutPartialInitialSnapshot()
    {
        var throwing = new LiveIndex<Todo, int>(t => t.Id == 2 ? throw new InvalidOperationException("bad row") : t.ProjectId);
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "ok", ProjectId: 1), new Todo(2, "bad", ProjectId: 1)]);
        using var scope = host.CreateScope();

        Exception? firstError = null;
        using var first = scope.Todos.Where(throwing.Is(1)).Subscribe(_ => { }, ex => firstError = ex);
        Assert.IsType<InvalidOperationException>(firstError);

        var emissions = 0;
        Exception? secondError = null;
        using var second = scope.Todos.Where(throwing.Is(1)).Subscribe(_ => emissions++, ex => secondError = ex);
        Assert.IsType<InvalidOperationException>(secondError);
        Assert.Equal(0, emissions);
    }

    // PR #414 review Finding 1: cross-table Lookup inside an indexed subscriber concurrent with background Upserts must not deadlock.
    [Fact]
    public async Task ConcurrentIndexedSubscribeWithCrossTableLookup_DoesNotDeadlock()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1)]);
        host.Projects.Default.Reset([new Project(1, "p1")]);
        using var scope = host.CreateScope();
        using var pKeep = scope.Projects.Connect().Subscribe(_ => { });
        using var tKeep = scope.Todos.Connect().Subscribe(_ => { });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 400 && !cts.IsCancellationRequested; i++)
            {
                host.Todos.Default.Upsert(new Todo(1, "v" + i, ProjectId: (i % 2) + 1));
            }
        });
        var reader = Task.Run(() =>
        {
            for (var i = 0; i < 200 && !cts.IsCancellationRequested; i++)
            {
                using var sub = scope.Todos.Where(ByProject.Is((i % 2) + 1)).Subscribe(_ =>
                {
                    var found = scope.Projects.Lookup(1);
                    Assert.True(found.HasValue);
                });
            }
        });

        await Task.WhenAll(writer, reader).WaitAsync(TimeSpan.FromSeconds(5));
    }

    // Cursor PR #414 review: reactive parameter updates on LiveIndexHost.Lookup must acquire LiveScope
    // before ObservableCacheEx.Switch's internal lock so cross-table Lookup cannot AB-BA deadlock.
    [Fact]
    public async Task ReactiveWhere_ConcurrentTableMutationsAndParameterChanges_DoNotDeadlock()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        host.Projects.Default.Reset([new Project(1, "p1"), new Project(2, "p2")]);
        using var scope = host.CreateScope();
        using var pKeep = scope.Projects.Connect().Subscribe(_ => { });
        using var tKeep = scope.Todos.Connect().Subscribe(_ => { });
        using var projectVar = new ReactiveVar<int>(1);

        var sub = scope.Todos.Where(ByProject.Is(projectVar)).Subscribe(_ =>
        {
            var found = scope.Projects.Lookup(1);
            Assert.True(found.HasValue);
        });

        using var start = new ManualResetEventSlim(false);
        var writer = Task.Run(() =>
        {
            start.Wait();
            for (var i = 0; i < 500; i++)
            {
                host.Todos.Default.Upsert(new Todo((i % 4) + 1, "v" + i, ProjectId: (i % 2) + 1));
            }
        });
        var switcher = Task.Run(() =>
        {
            start.Wait();
            for (var i = 0; i < 500; i++)
            {
                projectVar.Value = (i % 2) + 1;
            }
        });

        start.Set();
        await Task.WhenAll(writer, switcher).WaitAsync(TimeSpan.FromSeconds(10));
        sub.Dispose();
    }

    // Cursor PR #414 Round 3: setting a ReactiveVar from a Connect() subscriber (under LiveScope) concurrently
    // with another thread setting the same ReactiveVar must not AB-BA deadlock between ReactiveVar._gate and LiveScope.
    [Fact]
    public async Task ReactiveWhere_ConnectSubscriberMutatingSameReactiveVarConcurrentlyWithSetter_DoesNotDeadlock()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        using var scope = host.CreateScope();
        using var project = new ReactiveVar<int>(1);

        var nextFromRow = 1;
        using var connectSub = scope.Todos.Connect().Subscribe(_ =>
        {
            var n = Interlocked.Increment(ref nextFromRow);
            if (n % 20 == 0)
            {
                Thread.Sleep(1);
            }

            project.Value = (n % 2) + 1;
        });

        var querySub = scope.Todos.Where(ByProject.Is(project)).Subscribe(cs =>
        {
            _ = cs;
            _ = scope.Todos.Lookup(1);
        });

        using var start = new ManualResetEventSlim(false);
        var writer = Task.Run(() =>
        {
            start.Wait();
            for (var i = 0; i < 400; i++)
            {
                host.Todos.Default.Upsert(new Todo((i % 4) + 1, "v" + i, ProjectId: (i % 2) + 1));
            }
        });
        var setter = Task.Run(() =>
        {
            start.Wait();
            for (var i = 0; i < 400; i++)
            {
                project.Value = (i % 2) + 1;
            }
        });

        start.Set();
        await Task.WhenAll(writer, setter).WaitAsync(TimeSpan.FromSeconds(10));
        querySub.Dispose();
    }

    // Cursor PR #414 Round 4: when a subscriber to Where(index.Is(reactiveVar)) mutates the reactiveVar
    // synchronously inside onNext (both on initial Subscribe and on subsequent Upsert), ScopedNotifications must
    // defer rather than re-entering out-of-order so the cache settles on the updated group without corruption.
    [Fact]
    public async Task ReactiveWhere_SubscriberMutatingQueryReactiveVar_DeliversUpdatedGroupOnSubscribeAndUpsert()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        using var scope = host.CreateScope();
        using var project = new ReactiveVar<int>(1);

        var switchedOnSubscribe = false;
        var switchedOnUpsert = false;
        var settledAfterUpsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var recorder = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(project)), items =>
        {
            if (!switchedOnSubscribe)
            {
                switchedOnSubscribe = true;
                project.Value = 2;
            }
            else if (!switchedOnUpsert && items.ContainsKey(3))
            {
                switchedOnUpsert = true;
                project.Value = 2;
            }
            else if (switchedOnUpsert && items.Count == 1 && items.ContainsKey(2))
            {
                settledAfterUpsert.TrySetResult();
            }
        });

        Assert.True(switchedOnSubscribe);
        Assert.Null(recorder.Error);
        Assert.Equal([2], recorder.Items.Keys.Order());

        project.Value = 9;
        Assert.Null(recorder.Error);
        Assert.Empty(recorder.Items);

        project.Value = 1;
        Assert.Equal([1], recorder.Items.Keys.Order());

        host.Todos.Default.Upsert(new Todo(3, "c", ProjectId: 1));
        await settledAfterUpsert.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (((LiveTable<Todo, int>)scope.Todos).Scope.Enter())
        {
        }

        Assert.True(switchedOnUpsert);
        Assert.Null(recorder.Error);
        Assert.Equal([2], recorder.Items.Keys.Order());
    }

    // Cursor PR #414 Round 5: subscribing to an indexed query while LiveScope is already held (e.g. inside a
    // Connect callback during a source batch or nested Scope.Enter) must replay rows synchronously on the subscribe stack.
    [Fact]
    public void ReactiveWhere_SubscribingWhileScopeAlreadyHeldOrInsideSourceBatch_ReplaysSynchronously()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        using var scope = host.CreateScope();
        using var project = new ReactiveVar<int>(1);

        // 1. Nested Scope.Enter()
        using (((LiveTable<Todo, int>)scope.Todos).Scope.Enter())
        {
            using var constRec = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(1)));
            Assert.Equal([1], constRec.Items.Keys.Order());

            using var varRec = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(project)));
            Assert.Equal([1], varRec.Items.Keys.Order());
        }

        // 2. Subscribing from inside a Connect() callback while handling a source batch (Upsert)
        Recorder<Todo, int>? batchConstRec = null;
        Recorder<Todo, int>? batchVarRec = null;
        int[]? constKeysInsideCallback = null;
        int[]? varKeysInsideCallback = null;
        using var connectSub = new Recorder<Todo, int>(scope.Todos.Connect(), items =>
        {
            if (batchConstRec is null && items.ContainsKey(4))
            {
                batchConstRec = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(1)));
                constKeysInsideCallback = [.. batchConstRec.Items.Keys.Order()];
                batchVarRec = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(project)));
                varKeysInsideCallback = [.. batchVarRec.Items.Keys.Order()];
            }
        });

        try
        {
            host.Todos.Default.Upsert(new Todo(4, "d", ProjectId: 1));
            Assert.NotNull(constKeysInsideCallback);
            Assert.NotNull(varKeysInsideCallback);
            Assert.Equal([1, 4], constKeysInsideCallback!);
            Assert.Equal([1, 4], varKeysInsideCallback!);
            Assert.Equal([1, 4], batchConstRec!.Items.Keys.Order());
            Assert.Equal([1, 4], batchVarRec!.Items.Keys.Order());
        }
        finally
        {
            batchConstRec?.Dispose();
            batchVarRec?.Dispose();
        }
    }

    // Cursor PR #414 Round 6: switching between two non-empty groups must emit old removes + new adds in one atomic
    // changeset so subscribers never observe an artificial empty snapshot between them; switching to an actually empty
    // group still produces one empty notification.
    [Fact]
    public void ReactiveWhere_SwitchingBetweenNonEmptyGroups_EmitsSingleAtomicChangeSetWithoutIntermediateEmpty()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        using var scope = host.CreateScope();
        using var indexProject = new ReactiveVar<int>(1);
        using var whereProject = new ReactiveVar<int>(1);

        List<int[]> indexSnapshots = [];
        List<int[]> whereSnapshots = [];
        using var indexRecorder = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(indexProject)), items =>
        {
            indexSnapshots.Add([.. items.Keys.Order()]);
            if (items.Count == 0)
            {
                indexProject.Value = 1;
            }
        });
        using var whereRecorder = new Recorder<Todo, int>(scope.Todos.Where(whereProject, (row, p) => row.ProjectId == p), items =>
        {
            whereSnapshots.Add([.. items.Keys.Order()]);
            if (items.Count == 0)
            {
                whereProject.Value = 1;
            }
        });

        indexProject.Value = 2;
        whereProject.Value = 2;

        Assert.Equal(2, indexProject.Value);
        Assert.Equal(2, whereProject.Value);
        Assert.Equal([2], indexRecorder.Items.Keys.Order());
        Assert.Equal(whereSnapshots.Count, indexSnapshots.Count);
        Assert.Equal([[1], [2]], indexSnapshots);
        Assert.Equal(2, indexRecorder.ChangeSets.Count);
        Assert.Equal(2, indexRecorder.ChangeSets[1].Count);
        Assert.Contains(indexRecorder.ChangeSets[1], c => c.Reason == ChangeReason.Remove && c.Key == 1);
        Assert.Contains(indexRecorder.ChangeSets[1], c => c.Reason == ChangeReason.Add && c.Key == 2);

        // Switching to an actually empty group still emits one empty notification (which our callback bounces back to 1).
        indexProject.Value = 9;
        whereProject.Value = 9;

        Assert.Equal(1, indexProject.Value);
        Assert.Equal(1, whereProject.Value);
        Assert.Equal([1], indexRecorder.Items.Keys.Order());
        Assert.Equal(whereSnapshots.Count, indexSnapshots.Count);
        Assert.Equal([[1], [2], [], [1]], indexSnapshots);
    }

    // Cursor PR #414 Round 7: a single upstream batch that moves a group's last row out and another row in
    // (or swaps two rows' indexed values) must deliver the removes and adds in one ChangeSet without an
    // intermediate empty snapshot; a batch that truly leaves the group empty still emits one empty notification.
    [Fact]
    public void BatchRewritingGroupMembership_DeliversRemovesAndAddsInOneChangeSetWithoutIntermediateEmpty()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        using var scope = host.CreateScope();

        // 1. Static index lookup vs Where
        List<int[]> staticIndexSnapshots = [];
        List<int[]> staticWhereSnapshots = [];
        using var staticIndex = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(1)), items => staticIndexSnapshots.Add([.. items.Keys.Order()]));
        using var staticWhere = new Recorder<Todo, int>(scope.Todos.Where(t => t.ProjectId == 1), items => staticWhereSnapshots.Add([.. items.Keys.Order()]));

        // 2. Reactive index lookup vs reactive Where with an empty-reacting callback
        using var indexProject = new ReactiveVar<int>(1);
        using var whereProject = new ReactiveVar<int>(1);
        List<int[]> reactiveIndexSnapshots = [];
        List<int[]> reactiveWhereSnapshots = [];
        using var reactiveIndex = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(indexProject)), items =>
        {
            reactiveIndexSnapshots.Add([.. items.Keys.Order()]);
            if (items.Count == 0)
            {
                indexProject.Value = 2;
            }
        });
        using var reactiveWhere = new Recorder<Todo, int>(scope.Todos.Where(whereProject, (row, p) => row.ProjectId == p), items =>
        {
            reactiveWhereSnapshots.Add([.. items.Keys.Order()]);
            if (items.Count == 0)
            {
                whereProject.Value = 2;
            }
        });

        // Remove the only row in project 1 and add row 5 to project 1 in the same batch.
        host.Todos.Default.Upsert(new Todo(1, "a", ProjectId: 9), new Todo(5, "e", ProjectId: 1));

        Assert.Equal([[1], [5]], staticIndexSnapshots);
        Assert.Equal(staticWhereSnapshots, staticIndexSnapshots);
        Assert.Equal(2, staticIndex.ChangeSets.Count);
        Assert.Equal(2, staticIndex.ChangeSets[1].Count);
        Assert.Contains(staticIndex.ChangeSets[1], c => c.Reason == ChangeReason.Remove && c.Key == 1);
        Assert.Contains(staticIndex.ChangeSets[1], c => c.Reason == ChangeReason.Add && c.Key == 5);
        Assert.Equal(1, indexProject.Value);
        Assert.Equal(1, whereProject.Value);
        Assert.Equal(reactiveWhereSnapshots, reactiveIndexSnapshots);

        // Swap two rows' projects in one batch.
        host.Todos.Default.Upsert(new Todo(5, "e", ProjectId: 2), new Todo(2, "b", ProjectId: 1));

        Assert.Equal([[1], [5], [2]], staticIndexSnapshots);
        Assert.Equal(staticWhereSnapshots, staticIndexSnapshots);
        Assert.Equal(3, staticIndex.ChangeSets.Count);
        Assert.Equal(2, staticIndex.ChangeSets[2].Count);
        Assert.Contains(staticIndex.ChangeSets[2], c => c.Reason == ChangeReason.Remove && c.Key == 5);
        Assert.Contains(staticIndex.ChangeSets[2], c => c.Reason == ChangeReason.Add && c.Key == 2);
        Assert.Equal(1, indexProject.Value);
        Assert.Equal(1, whereProject.Value);
        Assert.Equal(reactiveWhereSnapshots, reactiveIndexSnapshots);

        // Truly emptying project 1 still emits one empty notification, letting the reactive callback switch to project 2.
        host.Todos.Default.Upsert(new Todo(2, "b", ProjectId: 9));

        Assert.Equal([[1], [5], [2], []], staticIndexSnapshots);
        Assert.Equal(staticWhereSnapshots, staticIndexSnapshots);
        Assert.Equal(2, indexProject.Value);
        Assert.Equal(2, whereProject.Value);
        Assert.Equal([5], reactiveIndex.Items.Keys.Order());
        Assert.Equal(reactiveWhereSnapshots, reactiveIndexSnapshots);
    }

    // Cursor PR #414 Round 8: assigning this query's ReactiveVar from a source-row callback (LiveScope.Post) must
    // switch groups synchronously before the callback check and before Upsert returns, matching Where.
    [Fact]
    public void ReactiveWhere_AssigningQueryReactiveVarInsideSourceBatchCallback_SwitchesSynchronouslyBeforeCallbackAndUpsertReturn()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        using var scope = host.CreateScope();

        // 1. Callback assigns project = 2 on key 3, then reverts to 1 if key 1 is still present.
        using var indexProject = new ReactiveVar<int>(1);
        using var whereProject = new ReactiveVar<int>(1);
        List<int[]> indexSnapshots = [];
        List<int[]> whereSnapshots = [];
        using var indexRecorder = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(indexProject)), items =>
        {
            indexSnapshots.Add([.. items.Keys.Order()]);
            if (items.ContainsKey(3))
            {
                indexProject.Value = 2;
                if (items.ContainsKey(1))
                {
                    indexProject.Value = 1;
                }
            }
        });
        using var whereRecorder = new Recorder<Todo, int>(scope.Todos.Where(whereProject, (row, p) => row.ProjectId == p), items =>
        {
            whereSnapshots.Add([.. items.Keys.Order()]);
            if (items.ContainsKey(3))
            {
                whereProject.Value = 2;
                if (items.ContainsKey(1))
                {
                    whereProject.Value = 1;
                }
            }
        });

        host.Todos.Default.Upsert(new Todo(3, "c", ProjectId: 1));

        Assert.Equal(2, indexProject.Value);
        Assert.Equal(2, whereProject.Value);
        Assert.Equal([2], indexRecorder.Items.Keys.Order());
        Assert.Equal(whereSnapshots, indexSnapshots);
        Assert.Equal([[1], [1, 3], [2]], indexSnapshots);

        // 2. Without revert: Upsert returns synchronously with the new group already applied.
        using var directProject = new ReactiveVar<int>(1);
        using var directRecorder = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(directProject)), items =>
        {
            if (items.ContainsKey(4))
            {
                directProject.Value = 2;
            }
        });

        host.Todos.Default.Upsert(new Todo(4, "d", ProjectId: 1));

        Assert.Equal(2, directProject.Value);
        Assert.Equal([2], directRecorder.Items.Keys.Order());
    }

    // Cursor PR #414 Round 9: a ReactiveVar value set from another thread while a source delivery (Post) holds the scope
    // must be applied before that delivery's index watcher callbacks run, matching Where without deadlocking on ReactiveVar._gate.
    [Fact]
    public async Task ReactiveWhere_CrossThreadValueSetDuringSourcePost_AppliesBeforeIndexWatcherCallback()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        using var scope = host.CreateScope();

        using var inDelivery = new ManualResetEventSlim();
        using var releaseDelivery = new ManualResetEventSlim();
        using var earlySub = scope.Todos.Connect().Subscribe(changes =>
        {
            if (changes.Any(c => c.Key == 3))
            {
                inDelivery.Set();
                Assert.True(releaseDelivery.Wait(TimeSpan.FromSeconds(5)));
            }
        });

        using var indexProject = new ReactiveVar<int>(1);
        using var whereProject = new ReactiveVar<int>(1);
        List<int[]> indexSnapshots = [];
        List<int[]> whereSnapshots = [];
        using var indexRecorder = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(indexProject)), items =>
        {
            indexSnapshots.Add([.. items.Keys.Order()]);
            if (items.ContainsKey(3))
            {
                indexProject.Value = 2;
            }
        });
        using var whereRecorder = new Recorder<Todo, int>(scope.Todos.Where(whereProject, (row, p) => row.ProjectId == p), items =>
        {
            whereSnapshots.Add([.. items.Keys.Order()]);
            if (items.ContainsKey(3))
            {
                whereProject.Value = 2;
            }
        });

        var upsertTask = Task.Run(() => host.Todos.Default.Upsert(new Todo(3, "c", ProjectId: 1)));
        try
        {
            Assert.True(inDelivery.Wait(TimeSpan.FromSeconds(5)));
            indexProject.Value = 9;
            whereProject.Value = 9;
        }
        finally
        {
            releaseDelivery.Set();
        }

        await upsertTask.WaitAsync(TimeSpan.FromSeconds(5));
        using (((LiveTable<Todo, int>)scope.Todos).Scope.Enter())
        {
        }

        Assert.Equal(9, indexProject.Value);
        Assert.Equal(9, whereProject.Value);
        Assert.Empty(indexRecorder.Items);
        Assert.Empty(whereRecorder.Items);
        Assert.Equal(whereSnapshots, indexSnapshots);
        Assert.Equal([[1], []], indexSnapshots);
    }

    // Cursor PR #414 Round 10 (bc-aa37299f): a cross-thread ReactiveVar setter must switch the index query on the
    // setter's stack before Value returns (without taking LiveScope), so code already holding the scope (whether
    // before Apply in an earlier Connect subscriber, or inside an explicit Scope.Enter with no upsert) immediately
    // observes the updated query items, matching Where.
    [Fact]
    public async Task ReactiveWhere_CrossThreadValueSetWhileScopeHeld_UpdatesQueryBeforeSetterReturnsWithoutTakingScope()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 1), new Todo(2, "b", ProjectId: 2)]);
        using var scope = host.CreateScope();

        // 1. No upsert: hold the scope, set value = 2 on another thread and await its return, then check query items.
        using (var indexProject1 = new ReactiveVar<int>(1))
        using (var whereProject1 = new ReactiveVar<int>(1))
        using (var indexRecorder1 = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(indexProject1))))
        using (var whereRecorder1 = new Recorder<Todo, int>(scope.Todos.Where(whereProject1, (row, p) => row.ProjectId == p)))
        {
            using (((LiveTable<Todo, int>)scope.Todos).Scope.Enter())
            {
                var setterThread = new Thread(() =>
                {
                    indexProject1.Value = 2;
                    whereProject1.Value = 2;
                })
                {
                    IsBackground = true,
                };
                setterThread.Start();
                Assert.True(setterThread.Join(TimeSpan.FromSeconds(5)));

                if (indexRecorder1.Items.ContainsKey(1))
                {
                    indexProject1.Value = 9;
                }

                if (whereRecorder1.Items.ContainsKey(1))
                {
                    whereProject1.Value = 9;
                }
            }

            Assert.Equal(2, indexProject1.Value);
            Assert.Equal(2, whereProject1.Value);
            Assert.Equal([2], indexRecorder1.Items.Keys.Order());
            Assert.Equal([2], whereRecorder1.Items.Keys.Order());
        }

        // 2. Earlier Connect subscriber during Upsert reads query items right after cross-thread setter returns (before Apply).
        using var inDelivery = new ManualResetEventSlim();
        using var releaseDelivery = new ManualResetEventSlim();
        using var indexProject2 = new ReactiveVar<int>(1);
        using var whereProject2 = new ReactiveVar<int>(1);
        Recorder<Todo, int>? indexRecorder2 = null;
        Recorder<Todo, int>? whereRecorder2 = null;

        using var earlySub = scope.Todos.Connect().Subscribe(changes =>
        {
            if (changes.Any(c => c.Key == 3))
            {
                inDelivery.Set();
                Assert.True(releaseDelivery.Wait(TimeSpan.FromSeconds(5)));

                if (indexRecorder2!.Items.ContainsKey(1))
                {
                    indexProject2.Value = 4;
                }

                if (whereRecorder2!.Items.ContainsKey(1))
                {
                    whereProject2.Value = 4;
                }
            }
        });

        indexRecorder2 = new Recorder<Todo, int>(scope.Todos.Where(ByProject.Is(indexProject2)));
        whereRecorder2 = new Recorder<Todo, int>(scope.Todos.Where(whereProject2, (row, p) => row.ProjectId == p));
        using var _1 = indexRecorder2;
        using var _2 = whereRecorder2;

        var upsertTask = Task.Run(() => host.Todos.Default.Upsert(new Todo(3, "c", ProjectId: 1)));
        try
        {
            Assert.True(inDelivery.Wait(TimeSpan.FromSeconds(5)));
            indexProject2.Value = 9;
            whereProject2.Value = 9;
        }
        finally
        {
            releaseDelivery.Set();
        }

        await upsertTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(9, indexProject2.Value);
        Assert.Equal(9, whereProject2.Value);
        Assert.Empty(indexRecorder2.Items);
        Assert.Empty(whereRecorder2.Items);
    }

    [Fact]
    public async Task OnDemandTable_RejectsDelegateIndex_AndPushesDownExpressionIndexWithStaleWhileRevalidate()
    {
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source.Default.Reset([
            new Todo(1, "p1-a", ProjectId: 1),
            new Todo(2, "p2-a", ProjectId: 2),
            new Todo(3, "p1-b", ProjectId: 1),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.InMemory(source).OnDemand());

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        // 1. Delegate-only LiveIndex throws InvalidOperationException immediately on OnDemand instead of returning 0 rows:
        Assert.Throws<InvalidOperationException>(() => { _ = table.Where(ByProject.Is(1)); });

        // 2. Expression-backed LiveIndex.By pushes down ProjectId == value and stale-while-revalidates on reactive switches:
        var exprIndex = LiveIndex.By((Todo t) => t.ProjectId);
        var nullableIndex = LiveIndex.By((Todo t) => (int?)t.ProjectId);
        using var selectedProject = new ReactiveVar<int?>(1);

        source.Default.DeferSubsetLoads = true;
        var stream = table.Where(nullableIndex.Is(selectedProject));
        var queryStatus = Assert.Single(stream.Sources);
        using var cache = stream.AsObservableCache();

        Assert.False(queryStatus.IsSynced);
        var subset1 = Assert.Single(source.Default.ActiveSubsets);
        Assert.Equal(
            new LiveSubset(where: LiveWhereNode.Compare(nameof(Todo.ProjectId), LiveComparisonOperator.Equal, 1, columnCanBeNull: false)),
            subset1);

        source.Default.CompleteDeferredSubsets();
        Assert.True(queryStatus.IsSynced);
        Assert.Equal([1, 3], cache.Keys.OrderBy(static k => k));

        // Switch reactive lookup from 1 -> 2 while deferred: keeps displaying project 1 until project 2 subset finishes loading!
        selectedProject.Value = 2;
        Assert.Equal([1, 3], cache.Keys.OrderBy(static k => k));
        Assert.Equal(2, source.Default.ActiveSubsets.Count);

        source.Default.CompleteDeferredSubsets();
        Assert.Equal([2], cache.Keys.OrderBy(static k => k));
        Assert.True(SpinWait.SpinUntil(() => source.Default.ActiveSubsets.Count == 1, TimeSpan.FromSeconds(30)));
        Assert.Single(source.Default.ActiveSubsets);

        // Switching to null releases subset lease and emits empty immediately without requesting a new server subset:
        var loadsBeforeNull = source.Default.SubsetLoadCount;
        selectedProject.Value = null;
        Assert.Empty(cache.Keys);
        Assert.Empty(source.Default.ActiveSubsets);
        Assert.Equal(loadsBeforeNull, source.Default.SubsetLoadCount);

        // Constant non-nullable index lookup also pushes down cleanly:
        source.Default.DeferSubsetLoads = false;
        using var p1Cache = table.Where(exprIndex.Is(1)).AsObservableCache();
        Assert.Equal([1, 3], p1Cache.Keys.OrderBy(static k => k));
    }

    private sealed record IndexedTask(int Id, string Title, int ProjectId, string? Assignee = null, bool Done = false);

    [Fact]
    public void AddIndex_StaticAndCompoundWhere_AutomaticallyRoutesThroughSharedLiveIndexHost_AndTearsDownOnDispose()
    {
        var sharedProjectIndex = LiveIndex.By((IndexedTask t) => t.ProjectId);
        var source = new InMemoryLiveSource<IndexedTask, int>(t => t.Id);
        source.Default.Reset([
            new IndexedTask(1, "p1-open", ProjectId: 1, Assignee: "u1", Done: false),
            new IndexedTask(2, "p1-done", ProjectId: 1, Assignee: "u1", Done: true),
            new IndexedTask(3, "p2-open", ProjectId: 2, Assignee: null, Done: false),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<IndexedTask, int>(t => t.Id, t => t
                .InMemory(source)
                .AddIndex(sharedProjectIndex)
                .AddIndex(x => x.Assignee));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<IndexedTask, int>>();
        var liveTable = Assert.IsType<LiveTable<IndexedTask, int>>(table);
        var projectHost = LiveIndexHost<IndexedTask, int, int>.For(table, sharedProjectIndex, table.Connect);
        var assigneeReg = liveTable.RegisteredIndexes.Single(r => r.Property.Name == nameof(IndexedTask.Assignee));

        // Lazily unbuilt before any matching query subscribes:
        Assert.False(projectHost.IsBuilt);
        Assert.False(assigneeReg.IsBuiltOn(table));

        // Standard compound LINQ-style Where automatically routes through sharedProjectIndex's O(1) bucket!
        var compoundSub = table.Where(t => t.ProjectId == 1 && !t.Done).AsObservableCache();
        Assert.True(projectHost.IsBuilt);
        Assert.False(assigneeReg.IsBuiltOn(table));
        Assert.Equal([1], compoundSub.Keys);

        // Live updates moving rows into and out of the indexed bucket update downstream immediately:
        source.Default.Upsert(new IndexedTask(3, "p2-moved-to-p1", ProjectId: 1, Assignee: null, Done: false));
        Assert.Equal([1, 3], compoundSub.Keys.Order());

        // Null equality (`t.Assignee == null`) automatically routes through Assignee's Slot.Null bucket!
        var unassignedSub = table.Where(t => t.Assignee == null).AsObservableCache();
        Assert.True(assigneeReg.IsBuiltOn(table));
        Assert.Equal([3], unassignedSub.Keys);

        // Explicit `LiveIndex.Is(null)` on the exact same registered index still matches nothing (preserving spec §7.4)!
        var assigneeLiveIndex = (LiveIndex<IndexedTask, string?>)assigneeReg.IndexInstance;
        using var explicitNullLookup = table.Where(assigneeLiveIndex.Is((string?)null)).AsObservableCache();
        Assert.Empty(explicitNullLookup.Items);

        // Disposing the queries drops each index host lazily when its last user unsubscribes:
        compoundSub.Dispose();
        Assert.False(projectHost.IsBuilt);

        unassignedSub.Dispose();
        Assert.True(assigneeReg.IsBuiltOn(table)); // explicitNullLookup still holds it!
        explicitNullLookup.Dispose();
        Assert.False(assigneeReg.IsBuiltOn(table));
    }

    [Fact]
    public void AddIndex_ReactiveVarAndDynamicExpressionWhere_SwitchIndexBucketsAtomically_WithZeroEmptyFlicker()
    {
        var projectIndex = LiveIndex.By((IndexedTask t) => t.ProjectId);
        var assigneeIndex = LiveIndex.By((IndexedTask t) => t.Assignee);
        var source = new InMemoryLiveSource<IndexedTask, int>(t => t.Id);
        source.Default.Reset([
            new IndexedTask(1, "p1-a", ProjectId: 1, Assignee: "alice", Done: false),
            new IndexedTask(2, "p1-b", ProjectId: 1, Assignee: null, Done: false),
            new IndexedTask(3, "p1-done", ProjectId: 1, Assignee: "alice", Done: true),
            new IndexedTask(4, "p2-a", ProjectId: 2, Assignee: null, Done: false),
            new IndexedTask(5, "p2-b", ProjectId: 2, Assignee: "bob", Done: false),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<IndexedTask, int>(t => t.Id, t => t
                .InMemory(source)
                .AddIndex(projectIndex)
                .AddIndex(assigneeIndex));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<IndexedTask, int>>();
        var projectHost = LiveIndexHost<IndexedTask, int, int>.For(table, projectIndex, table.Connect);
        var assigneeHost = LiveIndexHost<IndexedTask, int, string?>.For(table, assigneeIndex, table.Connect);

        // 1. ReactiveVar Where with OrderBy + Limit routes through projectHost and switches buckets in one atomic ChangeSet:
        using var selectedProject = new ReactiveVar<int>(1);
        var snapshots = new List<int[]>();
        using var reactiveCache = table
            .Where(t => t.ProjectId == selectedProject.Value && !t.Done)
            .OrderByDescending(t => t.Id)
            .Limit(1)
            .AsObservableCache();
        using var track = reactiveCache.Connect().Subscribe(_ => snapshots.Add([.. reactiveCache.Keys.Order()]));

        Assert.True(projectHost.IsBuilt);
        Assert.Equal([2], reactiveCache.Keys);
        snapshots.Clear();

        selectedProject.Value = 2;
        Assert.Equal([5], reactiveCache.Keys);
        var singleSwitchFrame = Assert.Single(snapshots);
        Assert.Equal([5], singleSwitchFrame); // Atomic Remove(2) + Add(5) in one frame, zero intermediate empty frame!

        reactiveCache.Dispose();
        Assert.False(projectHost.IsBuilt);

        // 2. Dynamic IObservable<Expression<Func<TRow, bool>>?> switches dynamically between ProjectId index, Assignee null bucket, and full scan:
        using var dynamicExpr = new ReactiveVar<System.Linq.Expressions.Expression<Func<IndexedTask, bool>>?>(
            t => t.ProjectId == 1 && !t.Done);
        var dynFrames = new List<int[]>();
        using var dynCache = table.Where(dynamicExpr).AsObservableCache();
        using var trackDyn = dynCache.Connect().Subscribe(_ => dynFrames.Add([.. dynCache.Keys.Order()]));

        Assert.True(projectHost.IsBuilt);
        Assert.False(assigneeHost.IsBuilt);
        Assert.Equal([1, 2], dynCache.Keys.Order());
        dynFrames.Clear();

        // Switch expression to nullable Assignee == null -> releases ProjectId index and acquires Assignee index!
        dynamicExpr.Value = t => t.Assignee == null;
        Assert.False(projectHost.IsBuilt);
        Assert.True(assigneeHost.IsBuilt);
        Assert.Equal([2, 4], dynCache.Keys.Order());
        Assert.Single(dynFrames); // Single atomic diff!

        // Switch expression to unindexed predicate -> releases Assignee index and scans full table seamlessly!
        dynFrames.Clear();
        dynamicExpr.Value = t => t.Done;
        Assert.False(projectHost.IsBuilt);
        Assert.False(assigneeHost.IsBuilt);
        Assert.Equal([3], dynCache.Keys);
        Assert.Single(dynFrames);
    }

    [Fact]
    public void AddIndex_DirectAndReactiveLiveSubset_WithCustomColumnMapping_RoutesThroughRegisteredIndex()
    {
        var projectIndex = LiveIndex.By((IndexedTask t) => t.ProjectId);
        var source = new InMemoryLiveSource<IndexedTask, int>(t => t.Id);
        source.Default.Reset([
            new IndexedTask(1, "p1", ProjectId: 1),
            new IndexedTask(2, "p2", ProjectId: 2),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            // Register AddIndex BEFORE Column(...) to verify column resolution uses final table mappings!
            .AddTable<IndexedTask, int>(t => t.Id, t => t
                .InMemory(source)
                .AddIndex(projectIndex)
                .Column(x => x.ProjectId, "project_id"));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<IndexedTask, int>>();
        var projectHost = LiveIndexHost<IndexedTask, int, int>.For(table, projectIndex, table.Connect);

        // Lossless int64 scalar (1L) in LiveSubset binds cleanly to int32 ProjectId index:
        using var staticSubsetCache = table
            .Query(new LiveSubset(where: LiveWhereNode.Compare("project_id", LiveComparisonOperator.Equal, 1L)))
            .AsObservableCache();
        Assert.True(projectHost.IsBuilt);
        Assert.Equal([1], staticSubsetCache.Keys);
        staticSubsetCache.Dispose();
        Assert.False(projectHost.IsBuilt);

        // Fractional double (1.5) does NOT round to int 2; falls back safely and matches 0 rows:
        using var fractionalSubsetCache = table
            .Query(new LiveSubset(where: LiveWhereNode.Compare("project_id", LiveComparisonOperator.Equal, 1.5d)))
            .AsObservableCache();
        Assert.False(projectHost.IsBuilt);
        Assert.Empty(fractionalSubsetCache.Items);
        fractionalSubsetCache.Dispose();

        // Reactive IObservable<LiveSubset> switches through registered index:
        using var subsetVar = new ReactiveVar<LiveSubset>(
            new LiveSubset(where: LiveWhereNode.In("project_id", [2])));
        using var reactiveSubsetCache = table.Query(subsetVar).AsObservableCache();
        Assert.True(projectHost.IsBuilt);
        Assert.Equal([2], reactiveSubsetCache.Keys);

        subsetVar.Value = new LiveSubset(where: LiveWhereNode.Compare("project_id", LiveComparisonOperator.Equal, 1));
        Assert.True(projectHost.IsBuilt);
        Assert.Equal([1], reactiveSubsetCache.Keys);
    }
}
