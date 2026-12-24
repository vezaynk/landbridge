using System.Reactive.Linq;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class BatchAndActionTests
{
    private sealed record ArchiveProjectInput(int ProjectId, IReadOnlyList<int> TodoIds);

    [Fact]
    public async Task Batch_AppliesMultipleMutationsInSingleChangeSet_AndCountsAsOnePendingTransaction()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyList<TableMutation<Todo, int>>? captured = null;

        using var host = Host.Create(t => t.OnBatch(async ctx =>
        {
            captured = ctx.Mutations;
            await gate.Task;
            await ctx.WaitForTxAsync(77L, ctx.CancellationToken);
        }));
        host.Todos.Default.Reset([
            new Todo(1, "keep-and-complete", Done: false),
            new Todo(2, "remove-me", Done: true),
            new Todo(3, "untouched", Done: false),
        ]);

        using var scope = host.CreateScope();
        using var recorder = new Recorder<Todo, int>(scope.Todos.Connect());
        var pendingCounts = new List<int>();
        var pendingKeySets = new List<IReadOnlySet<int>>();
        using var subCount = scope.Todos.PendingCountChanged.Subscribe(pendingCounts.Add);
        using var subKeys = scope.Todos.PendingKeys.Subscribe(pendingKeySets.Add);

        recorder.Clear();

        var tx = scope.Todos.Batch(b =>
        {
            b.Update(1, row => row with { Done = true });
            b.Delete(2);
            b.Insert(new Todo(4, "added", Done: false));
        });

        // All 3 row changes landed in one atomic ChangeSet diff.
        var singleDiff = Assert.Single(recorder.ChangeSets);
        Assert.Equal(3, singleDiff.Count);
        Assert.True(recorder.Items[1].Done);
        Assert.False(recorder.Items.ContainsKey(2));
        Assert.Equal("added", recorder.Items[4].Title);

        // Counted as 1 pending transaction touching 3 keys.
        Assert.Equal(1, scope.Todos.PendingCount);
        Assert.Equal([1, 2, 4], pendingKeySets[^1].Order());
        Assert.NotNull(captured);
        Assert.Equal(3, captured!.Count);

        // Complete persistence + handoff via SyncBatch at txid 77 with zero extra flicker.
        recorder.Clear();
        gate.SetResult();
        host.Todos.Default.Push(
            new SyncBatch<Todo, int>(
                Upserts: [new Todo(1, "keep-and-complete", Done: true), new Todo(4, "added", Done: false)],
                Deletes: [2],
                IsReset: false,
                IsSynced: true),
            77L);

        await AsyncAssert.Within(tx.IsPersisted);
        Assert.Equal(LiveTransactionState.Completed, tx.State);
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Empty(pendingKeySets[^1]);
        Assert.Empty(recorder.ChangeSets);
    }

    [Fact]
    public async Task Batch_SameKeyInsertThenUpdate_ComposesOptimisticallyAndPersists()
    {
        IReadOnlyList<TableMutation<Todo, int>>? captured = null;
        Host? hostRef = null;
        using var host = Host.Create(t => t.OnBatch(ctx =>
        {
            captured = ctx.Mutations;
            hostRef!.Todos.Default.Upsert([new Todo(10, "draft", Done: true)]);
            return Task.CompletedTask;
        }));
        hostRef = host;
        host.Todos.Default.Reset([]);

        using var scope = host.CreateScope();
        using var cache = scope.Todos.Connect().AsObservableCache();

        var tx = scope.Todos.Batch(b =>
        {
            b.Insert(new Todo(10, "draft", Done: false));
            b.Update(10, row => row with { Done = true });
        });

        await AsyncAssert.Within(tx.IsPersisted);
        Assert.Equal(new Todo(10, "draft", Done: true), Assert.Single(cache.Items));
        Assert.NotNull(captured);
        Assert.Equal(2, captured!.Count);
        Assert.Equal(LiveMutationKind.Insert, captured[0].Kind);
        Assert.Equal(LiveMutationKind.Update, captured[1].Kind);
        Assert.Equal(new Todo(10, "draft", Done: false), captured[1].Original);
        Assert.Equal(new Todo(10, "draft", Done: true), captured[1].Modified);
    }

    [Fact]
    public void Batch_ValidationFailureMidBatch_LeavesTableUnchanged()
    {
        using var host = Host.Create(t => t.OnBatch(_ => Task.CompletedTask));
        host.Todos.Default.Reset([new Todo(1, "one")]);

        using var scope = host.CreateScope();
        using var recorder = new Recorder<Todo, int>(scope.Todos.Connect());
        recorder.Clear();

        Assert.Throws<KeyNotFoundException>(() => scope.Todos.Batch(b =>
        {
            b.Insert(new Todo(2, "two"));
            b.Update(1, r => r with { Done = true });
            b.Delete(999); // missing key -> whole batch rejected before publishing
        }));

        Assert.Empty(recorder.ChangeSets);
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal([new Todo(1, "one")], scope.Todos.Snapshot());
    }

    [Fact]
    public async Task Batch_PersistenceFailure_RollsBackAllRowsAtomically()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = Host.Create(t => t.OnBatch(async _ =>
        {
            await gate.Task;
            throw new InvalidOperationException("server rejected batch");
        }));
        host.Todos.Default.Reset([new Todo(1, "one", Done: false), new Todo(2, "two", Done: true)]);

        using var scope = host.CreateScope();
        using var recorder = new Recorder<Todo, int>(scope.Todos.Connect());

        var tx = scope.Todos.Batch(b =>
        {
            b.Update(1, r => r with { Done = true });
            b.Delete(2);
            b.Insert(new Todo(3, "three"));
        });

        Assert.Equal(2, recorder.Items.Count);
        recorder.Clear();

        gate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted);

        // Rollback emitted a single atomic ChangeSet restoring all 3 keys.
        var rollbackDiff = Assert.Single(recorder.ChangeSets);
        Assert.Equal(3, rollbackDiff.Count);
        Assert.False(recorder.Items[1].Done);
        Assert.True(recorder.Items.ContainsKey(2));
        Assert.False(recorder.Items.ContainsKey(3));
        Assert.Equal(0, scope.Todos.PendingCount);
    }

    [Fact]
    public async Task Batch_WithoutOnBatchOrPersist_RejectsMultiMutationWhenItemHandlersExist_AndAllowsSingleMutation()
    {
        var calls = new List<string>();
        using var host = Host.Create(t => t
            .OnInsert(ctx =>
            {
                calls.Add($"insert:{ctx.Key}");
                return Task.CompletedTask;
            })
            .OnDelete(ctx =>
            {
                calls.Add($"delete:{ctx.Key}");
                return Task.CompletedTask;
            }));
        host.Todos.Default.Reset([new Todo(1, "existing")]);

        using var scope = host.CreateScope();
        using var cache = scope.Todos.Connect().AsObservableCache();

        // Multi-mutation batch without OnBatch or inline persist is rejected up front so earlier item writes cannot commit before a later failure.
        Assert.Throws<InvalidOperationException>(() => scope.Todos.Batch(b =>
        {
            b.Insert(new Todo(2, "optimistic"));
            b.Delete(1);
        }));
        Assert.Empty(calls);
        Assert.Equal([new Todo(1, "existing")], cache.Items);

        // Single-mutation batch can safely use the single item handler.
        await scope.Todos.Batch(b => b.Delete(1)).IsPersisted;
        Assert.Equal(["delete:1"], calls);
    }

    [Fact]
    public async Task Transactions_CrossTableAtomicStageHandoffAndRollback()
    {
        using var host = Host.Create();
        host.Projects.Default.Reset([new Todo(0, "unused") is var _ ? new Project(1, "Alpha") : default!]);
        host.Todos.Default.Reset([new Todo(10, "Ship v1", Done: false, ProjectId: 1)]);

        using var scope = host.CreateScope();
        var transactions = scope.Services.GetRequiredService<ILiveTransactions>();
        using var projectCache = scope.Projects.Connect().AsObservableCache();
        using var todoCache = scope.Todos.Connect().AsObservableCache();

        // 1. Successful cross-table transaction with dual fence handoff.
        var okGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var okTx = transactions.Execute(
            tx =>
            {
                tx.Update(scope.Projects, 1, p => p with { Name = "Alpha (Done)" });
                tx.Update(scope.Todos, 10, t => t with { Done = true });
            },
            async ctx =>
            {
                Assert.Single(ctx.MutationsFor(scope.Projects));
                Assert.Single(ctx.MutationsFor(scope.Todos));
                await okGate.Task;
                await Task.WhenAll(
                    ctx.WaitForTxAsync(scope.Projects, 100L, ctx.CancellationToken),
                    ctx.WaitForTxAsync(scope.Todos, 200L, ctx.CancellationToken));
            });

        Assert.Equal("Alpha (Done)", projectCache.Lookup(1).Value.Name);
        Assert.True(todoCache.Lookup(10).Value.Done);
        Assert.Equal(1, scope.Projects.PendingCount);
        Assert.Equal(1, scope.Todos.PendingCount);

        okGate.SetResult();
        host.Projects.Default.Upsert([new Project(1, "Alpha (Done)")], 100L);
        host.Todos.Default.Upsert([new Todo(10, "Ship v1", Done: true, ProjectId: 1)], 200L);

        await AsyncAssert.Within(okTx.IsPersisted);
        Assert.Equal(0, scope.Projects.PendingCount);
        Assert.Equal(0, scope.Todos.PendingCount);

        // 2. Failing cross-table transaction rolls back BOTH tables atomically.
        var failTx = transactions.Execute(
            tx =>
            {
                tx.Insert(scope.Projects, new Project(2, "Beta"));
                tx.Insert(scope.Todos, new Todo(20, "Beta task", ProjectId: 2));
            },
            _ => Task.FromException(new InvalidOperationException("cross-table backend failure")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => failTx.IsPersisted);
        Assert.False(projectCache.Lookup(2).HasValue);
        Assert.False(todoCache.Lookup(20).HasValue);
        Assert.Equal(0, scope.Projects.PendingCount);
        Assert.Equal(0, scope.Todos.PendingCount);
    }

    [Fact]
    public async Task Transactions_IdentitySwitchOnOneTable_CancelsAndRollsBackAllParticipatingTables()
    {
        using var host = Host.Create(userDependent: true, manualIdentity: true);
        host.Todos["alice"].Reset([new Todo(1, "Alice todo", ProjectId: 1)]);
        host.Todos["bob"].Reset([new Todo(9, "Bob todo", ProjectId: 1)]);
        host.Projects.Default.Reset([new Project(1, "Shared project")]);

        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));

        using var todoCache = scope.Todos.Connect().AsObservableCache();
        using var projectCache = scope.Projects.Connect().AsObservableCache();
        var transactions = scope.Services.GetRequiredService<ILiveTransactions>();

        var persistCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tx = transactions.Execute(
            b =>
            {
                b.Update(scope.Todos, 1, t => t with { Done = true });
                b.Update(scope.Projects, 1, p => p with { Name = "Edited by Alice" });
            },
            async ctx =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ctx.CancellationToken);
                }
                finally
                {
                    if (ctx.CancellationToken.IsCancellationRequested)
                    {
                        persistCancelled.TrySetResult();
                    }
                }
            });

        Assert.Equal("Edited by Alice", projectCache.Lookup(1).Value.Name);
        Assert.True(todoCache.Lookup(1).Value.Done);

        // Switch user on Todos (user-dependent). Projects is NOT user-dependent, yet must ALSO roll back!
        scope.Identity.Set(TestIdentity.Principal("bob"));

        await Assert.ThrowsAsync<LiveContextChangedException>(() => tx.IsPersisted);
        await AsyncAssert.Within(persistCancelled.Task);

        Assert.Equal("Shared project", projectCache.Lookup(1).Value.Name);
        Assert.Equal(0, scope.Projects.PendingCount);
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal([new Todo(9, "Bob todo", ProjectId: 1)], todoCache.Items);
    }

    [Fact]
    public async Task AddAction_ExecuteOptimisticDomainCommandAndRollBackOnFailure()
    {
        var shouldFail = false;
        var persistedInputs = new List<ArchiveProjectInput>();

        var todosSource = new InMemoryLiveSource<Todo, int>(t => t.Id);
        var projectsSource = new InMemoryLiveSource<Project, int>(p => p.Id);
        todosSource.Default.Reset([
            new Todo(1, "t1", Done: false, ProjectId: 5),
            new Todo(2, "t2", Done: false, ProjectId: 5),
        ]);
        projectsSource.Default.Reset([new Project(5, "Active")]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.InMemory(todosSource))
            .AddTable<Project, int>(p => p.Id, t => t.InMemory(projectsSource))
            .AddAction<ArchiveProjectInput>(
                (input, tx) =>
                {
                    var projects = tx.Table<Project, int>();
                    var todos = tx.Table<Todo, int>();
                    tx.Update(projects, input.ProjectId, p => p with { Name = $"{p.Name} (Archived)" });
                    foreach (var id in input.TodoIds)
                    {
                        tx.Update(todos, id, t => t with { Done = true });
                    }
                },
                (input, _) =>
                {
                    if (shouldFail)
                    {
                        return Task.FromException(new InvalidOperationException("archive denied"));
                    }

                    persistedInputs.Add(input);
                    projectsSource.Default.Upsert([new Project(input.ProjectId, "Active (Archived)")]);
                    todosSource.Default.Upsert(input.TodoIds.Select((id, idx) => new Todo(id, $"t{idx + 1}", Done: true, ProjectId: input.ProjectId)).ToArray());
                    return Task.CompletedTask;
                });

        using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = root.CreateScope();
        var archive = scope.ServiceProvider.GetRequiredService<LiveAction<ArchiveProjectInput>>();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        using var todoCache = todos.Connect().AsObservableCache();
        using var projectCache = projects.Connect().AsObservableCache();

        shouldFail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => archive.ExecuteAsync(new ArchiveProjectInput(5, [1, 2])));
        Assert.Equal("Active", projectCache.Lookup(5).Value.Name);
        Assert.All(todoCache.Items, t => Assert.False(t.Done));

        shouldFail = false;
        await archive.ExecuteAsync(new ArchiveProjectInput(5, [1, 2]));
        Assert.Single(persistedInputs);
        Assert.Equal("Active (Archived)", projectCache.Lookup(5).Value.Name);
        Assert.All(todoCache.Items, t => Assert.True(t.Done));
    }

    [Fact]
    public async Task Local_Store_BatchSavesOnceAndRollsBackAtomicallyOnSaveFailure()
    {
        var store = new CountingStore([
            new Todo(1, "one", Done: false),
            new Todo(2, "two", Done: true),
            new Todo(3, "three", Done: false),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Local(_ => store));
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        for (var i = 0; i < 200 && !table.IsSynced; i++)
        {
            await Task.Delay(10);
        }

        Assert.True(table.IsSynced);

        // 3 mutations in 1 batch -> exactly 1 SaveAsync call!
        await table.Batch(b =>
        {
            b.Update(1, t => t with { Done = true });
            b.Delete(2);
            b.Insert(new Todo(4, "four", Done: true));
        }).IsPersisted;

        Assert.Equal(1, store.SaveCalls);
        Assert.Equal([1, 3, 4], cache.Keys.Order());

        // Failing batch save rolls back all 3 mutations and performs no partial save.
        store.FailNext = true;
        var failed = table.Batch(b =>
        {
            b.Delete(1);
            b.Delete(3);
            b.Delete(4);
        });
        await Assert.ThrowsAsync<IOException>(() => failed.IsPersisted);
        Assert.Equal(1, store.SaveCalls);
        Assert.Equal([1, 3, 4], cache.Keys.Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transactions_IdentitySwitchDuringStaging_DoesNotStageLaterTablesOrInvokePersist(bool todosFirst)
    {
        using var host = Host.Create(userDependent: true, manualIdentity: true);
        host.Todos["alice"].Reset([new Todo(1, "Alice todo", Done: false, ProjectId: 1)]);
        host.Todos["bob"].Reset([new Todo(9, "Bob todo", Done: false, ProjectId: 1)]);
        host.Projects.Default.Reset([new Project(1, "Original project")]);

        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));

        using var todoCache = scope.Todos.Connect().AsObservableCache();
        using var projectCache = scope.Projects.Connect().AsObservableCache();
        var transactions = scope.Services.GetRequiredService<ILiveTransactions>();

        var switchedOnOptimisticTodo = false;
        using var trigger = scope.Todos.Connect().Subscribe(changes =>
        {
            if (!switchedOnOptimisticTodo && changes.Any(c => c.Key == 1 && c.Current.Done))
            {
                switchedOnOptimisticTodo = true;
                scope.Identity.Set(TestIdentity.Principal("bob"));
            }
        });

        var persistCalled = false;
        var tx = transactions.Execute(
            b =>
            {
                if (todosFirst)
                {
                    b.Update(scope.Todos, 1, t => t with { Done = true });
                    b.Update(scope.Projects, 1, p => p with { Name = "Leaked edit" });
                }
                else
                {
                    b.Update(scope.Projects, 1, p => p with { Name = "Leaked edit" });
                    b.Update(scope.Todos, 1, t => t with { Done = true });
                }
            },
            _ =>
            {
                persistCalled = true;
                return Task.CompletedTask;
            });

        await Assert.ThrowsAsync<LiveContextChangedException>(() => tx.IsPersisted);
        Assert.False(persistCalled);
        Assert.Equal("Original project", projectCache.Lookup(1).Value.Name);
        Assert.Equal(0, scope.Projects.PendingCount);
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal([new Todo(9, "Bob todo", Done: false, ProjectId: 1)], todoCache.Items);
    }

    [Fact]
    public async Task Transactions_TwoLocalTablesWithNullPersist_RevertsEarlierTableWhenSecondStoreSaveFails()
    {
        var todoStore = new CountingStore<Todo>([new Todo(1, "one", Done: false)]);
        var projectStore = new CountingStore<Project>([new Project(1, "Alpha")]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Local(_ => todoStore))
            .AddTable<Project, int>(p => p.Id, p => p.Local(_ => projectStore));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        using var todoCache = todos.Connect().AsObservableCache();
        using var projectCache = projects.Connect().AsObservableCache();

        for (var i = 0; i < 200 && (!todos.IsSynced || !projects.IsSynced); i++)
        {
            await Task.Delay(10);
        }

        projectStore.FailNext = true;
        var failedTx = transactions.Execute(b =>
        {
            b.Update(todos, 1, t => t with { Done = true });
            b.Update(projects, 1, p => p with { Name = "Beta" });
        });

        await Assert.ThrowsAsync<IOException>(() => failedTx.IsPersisted);
        Assert.False(todoCache.Lookup(1).Value.Done);
        Assert.All(todoStore.LastSaved, t => Assert.False(t.Done));
        Assert.Equal("Alpha", projectCache.Lookup(1).Value.Name);
        Assert.Equal(0, todos.PendingCount);
        Assert.Equal(0, projects.PendingCount);

        // Next cross-table local transaction succeeds atomically across both stores.
        await transactions.Execute(b =>
        {
            b.Update(todos, 1, t => t with { Done = true });
            b.Update(projects, 1, p => p with { Name = "Beta" });
        }).IsPersisted;

        Assert.True(todoCache.Lookup(1).Value.Done);
        Assert.Equal("Beta", projectCache.Lookup(1).Value.Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transactions_MultiTableCustomHandlersWithoutPersistCallback_ThrowsClearInvalidOperationException(bool todosFirst)
    {
        using var host = Host.Create(t => t.OnUpdate(_ => Task.CompletedTask), configureProjects: p => p.OnUpdate(_ => Task.CompletedTask));
        host.Todos.Default.Reset([new Todo(1, "t")]);
        host.Projects.Default.Reset([new Project(1, "p")]);

        using var scope = host.CreateScope();
        var transactions = scope.Services.GetRequiredService<ILiveTransactions>();

        Assert.Throws<InvalidOperationException>(() => transactions.Execute(b => UpdateBoth(b, scope, todosFirst)));
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal(0, scope.Projects.PendingCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transactions_HandlerlessParticipant_ThrowsMissingHandler_InEitherOrder(bool todosFirst)
    {
        // Todos can persist updates, Projects has no handlers: the missing handler wins over the cross-table rule.
        using var host = Host.Create(t => t.OnUpdate(_ => Task.CompletedTask));
        host.Todos.Default.Reset([new Todo(1, "t")]);
        host.Projects.Default.Reset([new Project(1, "p")]);

        using var scope = host.CreateScope();
        using var todos = scope.Todos.Connect().AsObservableCache();
        using var projects = scope.Projects.Connect().AsObservableCache();
        var transactions = scope.Services.GetRequiredService<ILiveTransactions>();

        var error = Assert.Throws<LiveMissingHandlerException>(() => transactions.Execute(b => UpdateBoth(b, scope, todosFirst)));

        Assert.Equal(LiveMutationKind.Update, error.Kind);
        Assert.StartsWith("An update on ILiveTable<Project, Int32>", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal(0, scope.Projects.PendingCount);
        Assert.False(todos.Lookup(1).Value.Done);
        Assert.Equal("p", projects.Lookup(1).Value.Name);
    }

    [Fact]
    public void Transactions_MultipleMutationsOnAHandlerlessTable_ThrowMissingHandler()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "t"), new Todo(2, "u")]);

        using var scope = host.CreateScope();
        var transactions = scope.Services.GetRequiredService<ILiveTransactions>();

        Assert.Throws<LiveMissingHandlerException>(() => transactions.Execute(b =>
        {
            b.Update(scope.Todos, 1, t => t with { Done = true });
            b.Update(scope.Todos, 2, t => t with { Done = true });
        }));
        Assert.Equal(0, scope.Todos.PendingCount);
    }

    private static void UpdateBoth(ILiveTransactionBuilder b, Scope scope, bool todosFirst)
    {
        if (todosFirst)
        {
            b.Update(scope.Todos, 1, t => t with { Done = true });
            b.Update(scope.Projects, 1, p => p with { Name = "P2" });
        }
        else
        {
            b.Update(scope.Projects, 1, p => p with { Name = "P2" });
            b.Update(scope.Todos, 1, t => t with { Done = true });
        }
    }

    [Fact]
    public async Task Batch_ThrowingEarlierUpdateLambdaOnReplay_DropsPoisonedUpdateWithoutLeakingPrivateException()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryLiveSource<FixedTodo, int>(t => t.Id);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<FixedTodo, int>(t => t.Id, b => b.InMemory(source).OnUpdate(_ => gate.Task));
        await using var provider = services.BuildServiceProvider();
        source.Default.Reset([new FixedTodo(1, "initial", Done: false)]);

        using var scope = provider.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<FixedTodo, int>>();
        using var cache = todos.Connect().AsObservableCache();

        var shouldThrowOnReplay = false;
        var poisoned = todos.Update(1, row =>
        {
            if (shouldThrowOnReplay)
            {
                throw new InvalidOperationException("poisoned on replay");
            }

            return row.With(title: "first-pass");
        });

        Assert.Equal(1, todos.PendingCount);
        shouldThrowOnReplay = true;

        // Staging a subsequent Batch replays key 1: poisoned must be dropped and faulted cleanly, and the Batch itself succeeds!
        var batchTx = todos.Batch(b => b.Update(1, row => row.With(done: true)), _ =>
        {
            source.Default.Upsert([new FixedTodo(1, "initial", Done: true)]);
            return Task.CompletedTask;
        });

        var poisonedEx = await Assert.ThrowsAsync<InvalidOperationException>(() => poisoned.IsPersisted);
        Assert.Equal("poisoned on replay", poisonedEx.Message);
        await AsyncAssert.Within(batchTx.IsPersisted);
        Assert.Equal(0, todos.PendingCount);
        Assert.Equal(new FixedTodo(1, "initial", Done: true), cache.Lookup(1).Value);
    }

    [Fact]
    public async Task Batch_SingleTableIdentitySwitch_CancelsBatchCancellationToken()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = Host.Create(
            t => t.OnBatch(async ctx =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ctx.CancellationToken);
                }
                finally
                {
                    if (ctx.CancellationToken.IsCancellationRequested)
                    {
                        cancelled.TrySetResult();
                    }
                }
            }),
            userDependent: true,
            manualIdentity: true);
        host.Todos["alice"].Reset([new Todo(1, "Alice")]);
        host.Todos["bob"].Reset([new Todo(2, "Bob")]);

        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var cache = scope.Todos.Connect().AsObservableCache();

        var tx = scope.Todos.Batch(b => b.Update(1, t => t with { Done = true }));
        scope.Identity.Set(TestIdentity.Principal("bob"));

        await Assert.ThrowsAsync<LiveContextChangedException>(() => tx.IsPersisted);
        await AsyncAssert.Within(cancelled.Task);
    }

    [Fact]
    public async Task Batch_SingleTableIdentitySwitchDuringStaging_DoesNotInvokeOnBatchOrPersist()
    {
        var onBatchCalled = false;
        using var host = Host.Create(
            t => t.OnBatch(_ =>
            {
                onBatchCalled = true;
                return Task.CompletedTask;
            }),
            userDependent: true,
            manualIdentity: true);
        host.Todos["alice"].Reset([new Todo(1, "Alice", Done: false)]);
        host.Todos["bob"].Reset([new Todo(2, "Bob", Done: false)]);

        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var cache = scope.Todos.Connect().AsObservableCache();

        var switched = false;
        using var sub = scope.Todos.Connect().Subscribe(changes =>
        {
            if (!switched && changes.Any(c => c.Key == 1 && c.Current.Done))
            {
                switched = true;
                scope.Identity.Set(TestIdentity.Principal("bob"));
            }
        });

        var tx = scope.Todos.Batch(b => b.Update(1, t => t with { Done = true }));
        await Assert.ThrowsAsync<LiveContextChangedException>(() => tx.IsPersisted);
        Assert.False(onBatchCalled);
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal([new Todo(2, "Bob", Done: false)], cache.Items);
    }

    [Fact]
    public async Task Transactions_TwoLocalTables_CompensatingRevertFailureSurfacesAggregateExceptionAndMarksDivergedTableError()
    {
        var todoStore = new CountingStore<Todo>([new Todo(1, "one", Done: false)]) { FailSecondSave = true };
        var projectStore = new CountingStore<Project>([new Project(1, "Alpha")]) { FailNext = true };

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Local(_ => todoStore))
            .AddTable<Project, int>(p => p.Id, p => p.Local(_ => projectStore));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        using var todoCache = todos.Connect().AsObservableCache();
        using var projectCache = projects.Connect().AsObservableCache();

        for (var i = 0; i < 200 && (!todos.IsSynced || !projects.IsSynced); i++)
        {
            await Task.Delay(10);
        }

        var tx = transactions.Execute(b =>
        {
            b.Update(todos, 1, t => t with { Done = true });
            b.Update(projects, 1, p => p with { Name = "Beta" });
        });

        var agg = await Assert.ThrowsAsync<AggregateException>(() => tx.IsPersisted);
        Assert.Equal(2, agg.InnerExceptions.Count);
        Assert.NotNull(todos.Error);
        Assert.False(todos.IsSynced);
    }

    [Fact]
    public async Task Local_RelativeIncrementUpdateBatchAndCrossTable_NeverEmitsDoubledIntermediateValue()
    {
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Local([new Todo(1, "counter", Value: 1)]))
            .AddTable<Project, int>(p => p.Id, p => p.Local([new Project(1, "p1")]));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        var observedValues = new List<int>();
        using var sub = todos.Connect().Subscribe(changes =>
        {
            foreach (var change in changes)
            {
                if (change.Reason != ChangeReason.Remove)
                {
                    observedValues.Add(change.Current.Value);
                }
            }
        });

        Assert.Equal([1], observedValues);

        // 1. Batch relative increment (+10 -> 11)
        await todos.Batch(b => b.Update(1, r => r with { Value = r.Value + 10 })).IsPersisted;
        Assert.Equal([1, 11], observedValues);

        // 2. Single Update relative increment (+10 -> 21)
        await todos.Update(1, r => r with { Value = r.Value + 10 }).IsPersisted;
        Assert.Equal([1, 11, 21], observedValues);

        // 3. Cross-table Local relative increment (+10 -> 31)
        await transactions.Execute(b =>
        {
            b.Update(todos, 1, r => r with { Value = r.Value + 10 });
            b.Update(projects, 1, p => p with { Name = "p2" });
        }).IsPersisted;
        Assert.Equal([1, 11, 21, 31], observedValues);
    }

    [Fact]
    public async Task AbortedTwoPhaseSave_RevertsStoreWhenSaveCompletesAfterCancellation()
    {
        // A cross-table default persist across two local tables, aborted (scope disposal) while the second table's
        // SaveAsync is parked; SaveAsync then ignores cancellation and finishes writing "Beta", so the store is reverted.
        var saveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revertCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var projectStore = new GatedUncancelableStore<Project>([new Project(1, "Alpha")], saveStarted, releaseSave, revertCompleted);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, b => b.Local([new Todo(1, "todo")]))
            .AddTable<Project, int>(p => p.Id, b => b.Local(_ => projectStore));

        await using var provider = services.BuildServiceProvider();
        LiveTransaction tx;
        var projectNames = new List<string>();
        using (var scope = provider.CreateScope())
        {
            var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
            var txRunner = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

            using var todoCache = todos.Connect().AsObservableCache();
            using var projectSub = projects.Connect().Subscribe(cs =>
            {
                foreach (var change in cs)
                {
                    if (change.Reason is ChangeReason.Add or ChangeReason.Update)
                    {
                        projectNames.Add(change.Current.Name);
                    }
                }
            });

            while (!todos.IsSynced || !projects.IsSynced)
            {
                await Task.Delay(5);
            }

            Assert.Equal(["Alpha"], projectNames);

            tx = txRunner.Execute(b =>
            {
                b.Update(todos, 1, t => t with { Title = "updated" });
                b.Update(projects, 1, p => p with { Name = "Beta" });
            });

            await saveStarted.Task;
            Assert.Equal(["Alpha", "Beta"], projectNames);
        }

        releaseSave.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tx.IsPersisted);
        await revertCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, projectStore.SaveCalls);
        Assert.Equal("Alpha", Assert.Single(projectStore.LastSaved).Name);
    }

    [Fact]
    public async Task NonLocalEchoOfRelativeUpdate_DoesNotDoubleApplyChangeLambda()
    {
        var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
        source.Default.Reset([new Todo(1, "counter", Value: 1)]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(
                r => r.Id,
                b => b
                    .InMemory(source)
                    .OnUpdate(async ctx =>
                    {
                        await Task.Yield();
                        source.Default.Upsert([ctx.Modified!], 77L);
                        await ctx.WaitForTxAsync(77L);
                    })
                    .OnBatch(async batch =>
                    {
                        await Task.Yield();
                        var upserts = batch.Mutations
                            .Where(m => m.Kind != LiveMutationKind.Delete)
                            .Select(m => m.Modified!)
                            .ToArray();
                        source.Default.Upsert(upserts);
                    }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var counters = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var observed = new List<int>();
        using var sub = counters.Connect().Subscribe(cs =>
        {
            foreach (var change in cs)
            {
                if (change.Reason is ChangeReason.Add or ChangeReason.Update)
                {
                    observed.Add(change.Current.Value);
                }
            }
        });

        Assert.Equal([1], observed);

        // 1. OnBatch echoing Modified directly without fence wait: 1 -> 11 (never 21)
        await counters.Batch(b => b.Update(1, r => r with { Value = r.Value + 10 })).IsPersisted;
        Assert.Equal([1, 11], observed);

        // 2. OnUpdate echoing Modified + awaiting fence: 11 -> 21 (never 31)
        await counters.Update(1, r => r with { Value = r.Value + 10 }).IsPersisted;
        Assert.Equal([1, 11, 21], observed);

        // 3. Handler awaits fence first while a separate background thread delivers the batch + token: 21 -> 31 (never 41)
        var bgFence = counters.Batch(
            b => b.Update(1, r => r with { Value = r.Value + 10 }),
            persist: ctx => ctx.WaitForTxAsync(88L));
        await Task.Run(() => source.Default.Upsert([new Todo(1, "counter", Value: 31)], 88L));
        await bgFence.IsPersisted;
        Assert.Equal([1, 11, 21, 31], observed);
    }

    [Fact]
    public async Task RelativeUpdateEcho_OffHandlerStack_BeforeFenceWait_AndWithPlainFence_NeverDoubleApplies()
    {
        // Case A (spec §9.4): handler awaits an API gate before calling WaitForTxAsync(77L); while parked, sync upserts
        // Modified with token 77L, followed by an unrelated upstream column update before the API gate opens.
        var apiGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
        source.Default.Reset([new Todo(1, "counter", Value: 1)]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(
                r => r.Id,
                b => b
                    .InMemory(source)
                    .OnUpdate(async ctx =>
                    {
                        handlerParked.TrySetResult();
                        await apiGate.Task;
                        await ctx.WaitForTxAsync(77L);
                    }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var counters = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var observed = new List<(string Title, int Value)>();
        using var sub = counters.Connect().Subscribe(cs =>
        {
            foreach (var change in cs)
            {
                if (change.Reason is ChangeReason.Add or ChangeReason.Update)
                {
                    observed.Add((change.Current.Title, change.Current.Value));
                }
            }
        });

        Assert.Equal([("counter", 1)], observed);

        var txA = counters.Update(1, r => r with { Value = r.Value + 10 });
        await handlerParked.Task;
        Assert.Equal([("counter", 1), ("counter", 11)], observed);

        // Sync delivers the echo with token 77L BEFORE WaitForTxAsync(77L) is registered, then updates Title while still parked.
        await Task.Run(() => source.Default.Upsert([new Todo(1, "counter", Value: 11)], 77L));
        Assert.Equal([("counter", 1), ("counter", 11)], observed);

        await Task.Run(() => source.Default.Upsert([new Todo(1, "renamed", Value: 11)]));
        Assert.Equal([("counter", 1), ("counter", 11), ("renamed", 11)], observed);

        apiGate.TrySetResult();
        await txA.IsPersisted;
        Assert.Equal([("counter", 1), ("counter", 11), ("renamed", 11)], observed);

        // Case B: Fence implements ONLY ITxFence<long> (no ITxFenceDeliveryProbe); handler is inside WaitForTxAsync while
        // a background thread delivers the post-image first and completes the fence afterward.
        var plainSync = new PlainFenceSync<Todo, int>(r => r.Id);
        plainSync.Reset([new Todo(1, "plain", Value: 1)]);

        var plainServices = new ServiceCollection();
        var waitingInFence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        plainServices.AddLiveSet()
            .AddTable<Todo, int>(
                r => r.Id,
                b => b
                    .Source(_ => new PlainFenceSource<Todo, int>(plainSync))
                    .OnUpdate(ctx =>
                    {
                        var wait = ctx.WaitForTxAsync(99L);
                        waitingInFence.TrySetResult();
                        return wait;
                    }));

        await using var plainProvider = plainServices.BuildServiceProvider();
        using var plainScope = plainProvider.CreateScope();
        var plainTable = plainScope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var plainValues = new List<int>();
        using var plainSub = plainTable.Connect().Subscribe(cs =>
        {
            foreach (var change in cs)
            {
                if (change.Reason is ChangeReason.Add or ChangeReason.Update)
                {
                    plainValues.Add(change.Current.Value);
                }
            }
        });

        Assert.Equal([1], plainValues);
        var txB = plainTable.Update(1, r => r with { Value = r.Value + 10 });
        await waitingInFence.Task;
        Assert.Equal([1, 11], plainValues);

        await Task.Run(() => plainSync.UpsertAndComplete([new Todo(1, "plain", Value: 11)], 99L));
        await txB.IsPersisted;
        Assert.Equal([1, 11], plainValues);
    }

    [Fact]
    public async Task AbortedLocalSave_ThatThrowsBeforeWriting_IsNotReverted()
    {
        var saveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revertCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var projectStore = new GatedCancelBeforeWriteStore<Project>(
            [new Project(1, "Alpha")],
            saveStarted,
            releaseSave,
            revertCompleted);

        // A cross-table default persist across two local tables, aborted (scope disposal) while the second table's
        // SaveAsync is parked; SaveAsync then throws OperationCanceledException before writing. A store that throws
        // wrote nothing (ILocalStore's contract), so there is nothing to revert: reverting would overwrite whatever the
        // store holds with this scope's rows. (A save that finishes after cancellation is reverted: see the uncancelable
        // store test.)
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Local([new Todo(1, "todo")]))
            .AddTable<Project, int>(p => p.Id, p => p.Local(_ => projectStore));

        await using var provider = services.BuildServiceProvider();
        LiveTransaction tx;
        using (var scope = provider.CreateScope())
        {
            var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
            var txRunner = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

            using var todoSub = todos.Connect().Subscribe(_ => { });
            using var projectCache = projects.Connect().AsObservableCache();
            while (!todos.IsSynced || !projects.IsSynced)
            {
                await Task.Delay(5);
            }

            tx = txRunner.Execute(b =>
            {
                b.Update(todos, 1, t => t with { Title = "updated" });
                b.Update(projects, 1, p => p with { Name = "Beta" });
            });

            await saveStarted.Task;
        }

        releaseSave.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tx.IsPersisted);
        await Task.Delay(50);
        Assert.False(revertCompleted.Task.IsCompleted);
        Assert.Equal(0, projectStore.SaveCalls);
        Assert.Equal("Alpha", Assert.Single(projectStore.LastSaved).Name);

        // Also verify single-table LocalLiveSource.WriteAsync when scope disposal cancels a save before it writes.
        var singleSaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var singleReleaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var singleRevertCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var singleStore = new GatedCancelBeforeWriteStore<Project>(
            [new Project(1, "Alpha")],
            singleSaveStarted,
            singleReleaseSave,
            singleRevertCompleted);

        var singleServices = new ServiceCollection();
        singleServices.AddLiveSet().AddTable<Project, int>(p => p.Id, p => p.Local(_ => singleStore));
        await using var singleProvider = singleServices.BuildServiceProvider();
        LiveTransaction singleTx;
        using (var singleScope = singleProvider.CreateScope())
        {
            var singleProjects = singleScope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
            using var singleSub = singleProjects.Connect().Subscribe(_ => { });
            while (!singleProjects.IsSynced)
            {
                await Task.Delay(5);
            }

            singleTx = singleProjects.Update(1, p => p with { Name = "Gamma" });
            await singleSaveStarted.Task;
        }

        singleReleaseSave.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => singleTx.IsPersisted);
        await Task.Delay(50);
        Assert.False(singleRevertCompleted.Task.IsCompleted);
        Assert.Equal(0, singleStore.SaveCalls);
        Assert.Equal("Alpha", Assert.Single(singleStore.LastSaved).Name);
    }

    [Fact]
    public async Task BatchStaging_NeverMarksPreExistingRowAsEcho_AndNetZeroBatchRetiresIntermediateEcho()
    {
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
        source.Default.Reset([new Todo(1, "item", Value: 1)]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(
                r => r.Id,
                b => b
                    .InMemory(source)
                    .OnUpdate(_ => gate1.Task)
                    .OnBatch(_ => gate2.Task));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        // 1a. In-flight Update (Value + 10 from 1 -> 11); Batch sets Value = 1 and then updates a missing key (throws).
        var tx1 = table.Update(1, r => r with { Value = r.Value + 10 });
        Assert.Equal(11, cache.Lookup(1).Value.Value);

        Assert.Throws<KeyNotFoundException>(() => table.Batch(b =>
        {
            b.Update(1, r => r with { Value = 1 });
            b.Update(999, r => r with { Value = 2 });
        }));

        // Upstream upserts Value = 2: tx1 is still pending and keeps the 11 it set (not 2).
        source.Default.Upsert([new Todo(1, "item", Value: 2)]);
        Assert.Equal(11, cache.Lookup(1).Value.Value);
        gate1.TrySetResult();
        await tx1.IsPersisted;

        // 1b. Batch Value = 1 while the value is already 1 changes nothing, so upstream's Value = 5 shows.
        source.Default.Upsert([new Todo(1, "item", Value: 1)]);
        var txConst = table.Batch(b => b.Update(1, r => r with { Value = 1 }));
        source.Default.Upsert([new Todo(1, "item", Value: 5)]);
        Assert.Equal(5, cache.Lookup(1).Value.Value);
        gate2.TrySetResult();
        await txConst.IsPersisted;
        Assert.Equal(5, cache.Lookup(1).Value.Value);

        // 2. Net-zero batch (+10 then -10 from 10): the server storing only the first step doesn't show -> 10 (not 20).
        gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Default.Upsert([new Todo(1, "item", Value: 10)]);
        var txNetZero = table.Batch(b =>
        {
            b.Update(1, r => r with { Value = r.Value + 10 });
            b.Update(1, r => r with { Value = r.Value - 10 });
        });
        Assert.Equal(10, cache.Lookup(1).Value.Value);

        source.Default.Upsert([new Todo(1, "item", Value: 20)]);
        Assert.Equal(10, cache.Lookup(1).Value.Value);
        gate2.TrySetResult();
        await txNetZero.IsPersisted;
    }

    [Fact]
    public async Task NormalizedEcho_BeforeWaitForTxAsync_DoesNotDoubleApply_AndNonCancelledThrowLeavesCollectionUp()
    {
        // 3. Handler parked before WaitForTxAsync(77L); sync upserts server-normalized { Title = "server", Value = 11 }
        //    with token 77L -> Connect shows ("counter", 1), ("counter", 11), ("server", 11), never ("server", 21).
        var apiGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
        source.Default.Reset([new Todo(1, "counter", Value: 1)]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(
                r => r.Id,
                b => b
                    .InMemory(source)
                    .OnUpdate(async ctx =>
                    {
                        parked.TrySetResult();
                        await apiGate.Task;
                        await ctx.WaitForTxAsync(77L);
                    }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var counters = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var observed = new List<(string Title, int Value)>();
        using var sub = counters.Connect().Subscribe(cs =>
        {
            foreach (var c in cs)
            {
                if (c.Reason is ChangeReason.Add or ChangeReason.Update)
                {
                    observed.Add((c.Current.Title, c.Current.Value));
                }
            }
        });

        Assert.Equal([("counter", 1)], observed);
        var tx = counters.Update(1, r => r with { Value = r.Value + 10 });
        await parked.Task;
        Assert.Equal([("counter", 1), ("counter", 11)], observed);

        // Unrelated upstream edit to Title before our write lands still replays +10: ("other", 1) -> ("other", 11).
        await Task.Run(() => source.Default.Upsert([new Todo(1, "other", Value: 1)]));
        Assert.Equal([("counter", 1), ("counter", 11), ("other", 11)], observed);

        // Server-normalized echo of our write arrives BEFORE WaitForTxAsync(77L) runs -> retires +10 cleanly!
        await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 11)], 77L));
        Assert.Equal([("counter", 1), ("counter", 11), ("other", 11), ("server", 11)], observed);

        apiGate.TrySetResult();
        await tx.IsPersisted;
        Assert.Equal([("counter", 1), ("counter", 11), ("other", 11), ("server", 11)], observed);

        // 4. Two .Local(store) tables whose SaveAsync throws IOException immediately: faults IsPersisted with IOException,
        //    calls SaveAsync only once on todoStore, and keeps todos.Error == null and todos.IsSynced == true.
        var todoStore = new AlwaysThrowingSaveStore<Todo>([new Todo(1, "t1")]);
        var projectStore = new AlwaysThrowingSaveStore<Project>([new Project(1, "p1")]);

        var localServices = new ServiceCollection();
        localServices.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Local(_ => todoStore))
            .AddTable<Project, int>(p => p.Id, p => p.Local(_ => projectStore));

        await using var localRoot = localServices.BuildServiceProvider();
        using var localScope = localRoot.CreateScope();
        var todos = localScope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = localScope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var txRunner = localScope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        using var todoCache = todos.Connect().AsObservableCache();
        using var projectCache = projects.Connect().AsObservableCache();
        while (!todos.IsSynced || !projects.IsSynced)
        {
            await Task.Delay(5);
        }

        var failedTx = txRunner.Execute(b =>
        {
            b.Update(todos, 1, t => t with { Done = true });
            b.Update(projects, 1, p => p with { Name = "Beta" });
        });

        await Assert.ThrowsAsync<IOException>(() => failedTx.IsPersisted);
        Assert.Equal(1, todoStore.SaveAttempts);
        Assert.Equal(0, projectStore.SaveAttempts);
        Assert.Null(todos.Error);
        Assert.True(todos.IsSynced);
        Assert.False(todoCache.Lookup(1).Value.Done);
    }

    [Fact]
    public async Task Tombstone_UpsertAfterTheRemovalWhileTheInsertIsPending_DoesNotReArmIt()
    {
        var insert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = Host.Create(t => t.OnInsert(_ => insert.Task).OnDelete(_ => Task.CompletedTask));
        using var scope = host.CreateScope();
        using var cache = scope.Todos.Connect().AsObservableCache();

        var inserted = scope.Todos.Insert(new Todo(1, "local"));
        var deleted = scope.Todos.Delete(1); // OnDelete completes at once: a tombstone over the pending insert
        Assert.Equal(LiveTransactionState.Completed, deleted.State);

        host.Todos.Default.Upsert(new Todo(1, "server", Value: 1));
        Assert.False(cache.Lookup(1).HasValue);
        host.Todos.Default.Delete([1]); // the removal the tombstone waits for
        host.Todos.Default.Upsert(new Todo(1, "recreated", Value: 7)); // before the insert's handler returns
        Assert.False(cache.Lookup(1).HasValue); // still hidden: the insert is pending

        insert.SetResult();
        await inserted.IsPersisted;
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal("recreated", cache.Lookup(1).Value.Title);
        host.Todos.Default.Upsert(new Todo(1, "edited", Value: 8));
        Settle(scope);
        Assert.Equal("edited", cache.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task Tombstone_RemovalLandsOnTheActiveDelete_NotOneALaterInsertSuperseded()
    {
        var inserts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = Host.Create(t => t.OnInsert(_ => inserts.Task).OnDelete(_ => Task.CompletedTask));
        using var scope = host.CreateScope();
        using var cache = scope.Todos.Connect().AsObservableCache();

        var first = scope.Todos.Insert(new Todo(1, "one"));
        scope.Todos.Delete(1);
        var second = scope.Todos.Insert(new Todo(1, "two"));
        scope.Todos.Delete(1);
        Assert.Equal(2, scope.Todos.PendingCount);

        host.Todos.Default.Upsert(new Todo(1, "server", Value: 1));
        host.Todos.Default.Delete([1]);

        inserts.SetResult();
        await Task.WhenAll(first.IsPersisted, second.IsPersisted);
        Assert.Equal(0, scope.Todos.PendingCount);
        host.Todos.Default.Upsert(new Todo(1, "recreated", Value: 3));
        Settle(scope);
        Assert.Equal("recreated", cache.Lookup(1).Value.Title);
    }

    /// <summary>
    /// Waits for the scope's gate and runs what is queued. An awaited handler can resume while its completion still holds
    /// the gate on another thread, so a batch pushed right after is queued rather than applied at once.
    /// </summary>
    private static void Settle(Scope scope) => Settle(scope.Todos);

    /// <inheritdoc cref="Settle(Scope)"/>
    private static void Settle(ILiveTable<Todo, int> table)
    {
        using (((LiveTable<Todo, int>)table).Scope.Enter())
        {
        }
    }

    [Fact]
    public async Task StackedPropertyDiffEcho_UsesSyncedBaseAndRetiresEarlierEntries()
    {
        // 1. One batch on {Title: "A", Value: 1}: Value + 10, then Title = "B".
        //    Optimistic row is {B, 11}. Upstream {B, 1} must NOT retire the batch to {B, 1}.
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([new Todo(1, "A", Value: 1)]);

            var services = new ServiceCollection();
            services.AddLiveSet().AddTable<Todo, int>(r => r.Id, b => b.InMemory(source));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var tx = table.Batch(
                b =>
                {
                    b.Update(1, r => r with { Value = r.Value + 10 });
                    b.Update(1, r => r with { Title = "B" });
                },
                async ctx =>
                {
                    await gate.Task;
                    await ctx.WaitForTxAsync(101L);
                });

            Assert.Equal(("B", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "B", Value: 1)]));
            Assert.Equal(("B", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "B", Done: true, Value: 11)], 101L));
            Assert.Equal(("B", 11, true), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value, Settled(scope, cache).Lookup(1).Value.Done));

            gate.TrySetResult();
            await tx.IsPersisted;
            Assert.Equal(("B", 11, true), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value, Settled(scope, cache).Lookup(1).Value.Done));
        }

        // 2. Insert {local, 1} and Update of Value + 10 as separate transactions.
        //    Optimistic row is {local, 11}. Upstream {server, 11} must NOT drop +10 to {local, 1}.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            await insertGate.Task;
                            await ctx.WaitForTxAsync(201L);
                        })
                        .OnUpdate(async ctx =>
                        {
                            await updateGate.Task;
                            await ctx.WaitForTxAsync(202L);
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var tx1 = table.Insert(new Todo(1, "local", Value: 1));
            var tx2 = table.Update(1, r => r with { Value = r.Value + 10 });
            Assert.Equal(("local", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 11)], 201L, 202L));
            Assert.Equal(("local", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            insertGate.TrySetResult();
            updateGate.TrySetResult();
            await Task.WhenAll(tx1.IsPersisted, tx2.IsPersisted);
            Assert.Equal(("server", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        // 3. Update to {Title: "A1", Value + 10}, then Update of Title to "B".
        //    Optimistic row is {B, 11}. Upstream {B, 1} must keep {B, 11} (not {A1, 11}), and normalized echo
        //    {B, Done: true, Value: 11} retires both transactions cleanly without replaying Title = "A1" or +10.
        {
            var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = 0;
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([new Todo(1, "A", Value: 1)]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnUpdate(async ctx =>
                        {
                            var idx = Interlocked.Increment(ref call);
                            if (idx == 1)
                            {
                                await gate1.Task;
                                await ctx.WaitForTxAsync(301L);
                            }
                            else
                            {
                                await gate2.Task;
                                await ctx.WaitForTxAsync(302L);
                            }
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var tx1 = table.Update(1, r => r with { Title = "A1", Value = r.Value + 10 });
            var tx2 = table.Update(1, r => r with { Title = "B" });
            Assert.Equal(("B", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "B", Value: 1)]));
            Assert.Equal(("B", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "B", Done: true, Value: 11)], 301L, 302L));
            Assert.Equal(("B", 11, true), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value, Settled(scope, cache).Lookup(1).Value.Done));

            // Finishing only the later handler while the first stays pending must keep {B, 11, true} (not {A1, 21, true}).
            gate2.TrySetResult();
            await tx2.IsPersisted;
            Assert.Equal(("B", 11, true), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value, Settled(scope, cache).Lookup(1).Value.Done));

            gate1.TrySetResult();
            await tx1.IsPersisted;
            Assert.Equal(("B", 11, true), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value, Settled(scope, cache).Lookup(1).Value.Done));
        }

        // 4. Same stacked updates when the later handler is ALREADY inside WaitForTxAsync(402L) before the echo arrives.
        {
            var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiting2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = 0;
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([new Todo(1, "A", Value: 1)]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnUpdate(async ctx =>
                        {
                            var idx = Interlocked.Increment(ref call);
                            if (idx == 1)
                            {
                                await gate1.Task;
                                await ctx.WaitForTxAsync(401L);
                            }
                            else
                            {
                                var waitTask = ctx.WaitForTxAsync(402L);
                                waiting2.TrySetResult();
                                await waitTask;
                            }
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var tx1 = table.Update(1, r => r with { Title = "A1", Value = r.Value + 10 });
            var tx2 = table.Update(1, r => r with { Title = "B" });
            await waiting2.Task;

            var observedDuringDelivery = new List<(string Title, int Value, bool Done)>();
            using var sub = table.Connect().Subscribe(cs =>
            {
                foreach (var c in cs)
                {
                    if (c.Reason is ChangeReason.Add or ChangeReason.Update)
                    {
                        observedDuringDelivery.Add((c.Current.Title, c.Current.Value, c.Current.Done));
                    }
                }
            });
            observedDuringDelivery.Clear();

            await Task.Run(() => source.Default.Upsert([new Todo(1, "B", Done: true, Value: 11)], 402L));
            await tx2.IsPersisted;
            Assert.Equal([("B", 11, true)], observedDuringDelivery);
            Assert.Equal(("B", 11, true), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value, Settled(scope, cache).Lookup(1).Value.Done));

            source.Default.CompleteTx(401L);
            gate1.TrySetResult();
            await tx1.IsPersisted;
            Assert.Equal(("B", 11, true), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value, Settled(scope, cache).Lookup(1).Value.Done));
        }

        // 5. Insert {local, 1} then Update Value + 10: exact echo {local, 11}, then finishing Update first keeps {local, 11}.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            await insertGate.Task;
                            await ctx.WaitForTxAsync(501L);
                        })
                        .OnUpdate(async ctx =>
                        {
                            await updateGate.Task;
                            await ctx.WaitForTxAsync(502L);
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var tx1 = table.Insert(new Todo(1, "local", Value: 1));
            var tx2 = table.Update(1, r => r with { Value = r.Value + 10 });

            await Task.Run(() => source.Default.Upsert([new Todo(1, "local", Value: 11)], 501L, 502L));
            Assert.Equal(("local", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            updateGate.TrySetResult();
            await tx2.IsPersisted;
            Assert.Equal(("local", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            insertGate.TrySetResult();
            await tx1.IsPersisted;
            Assert.Equal(("local", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        // 6. Insert {local, 1} then Update Value + 10 where Update is ALREADY inside WaitForTxAsync(602L) when
        //    normalized {server, 11} arrives with token 602L: keeps {local, 11} during delivery and after Update
        //    completes while Insert stays pending, then settles to {server, 11} once Insert finishes.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updateWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            await insertGate.Task;
                            await ctx.WaitForTxAsync(601L);
                        })
                        .OnUpdate(async ctx =>
                        {
                            var waitTask = ctx.WaitForTxAsync(602L);
                            updateWaiting.TrySetResult();
                            await waitTask;
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var tx1 = table.Insert(new Todo(1, "local", Value: 1));
            var tx2 = table.Update(1, r => r with { Value = r.Value + 10 });
            await updateWaiting.Task;
            Assert.Equal(("local", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            var observedAfterStaging = new List<(string Title, int Value)>();
            using var sub = table.Connect().Subscribe(cs =>
            {
                foreach (var c in cs)
                {
                    if (c.Reason is ChangeReason.Add or ChangeReason.Update)
                    {
                        observedAfterStaging.Add((c.Current.Title, c.Current.Value));
                    }
                }
            });
            observedAfterStaging.Clear();

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 11)], 602L));
            await tx2.IsPersisted;
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.Empty(observedAfterStaging);
            Assert.Equal(("local", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            source.Default.CompleteTx(601L);
            insertGate.TrySetResult();
            await tx1.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.Equal([("server", 11)], observedAfterStaging);
            Assert.Equal(("server", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        // 7. Insert {local, 1} blocked; Update1 (Title = "A1", Value + 10) then Update2 (Title = "B") both in WaitForTxAsync;
        //    upsert {B, Done: true, Value: 11} with later token 703L, then complete earlier token 702L -> stays {B, 11}.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var u1Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var u2Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = 0;
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            await insertGate.Task;
                            await ctx.WaitForTxAsync(701L);
                        })
                        .OnUpdate(async ctx =>
                        {
                            var idx = Interlocked.Increment(ref call);
                            if (idx == 1)
                            {
                                var w = ctx.WaitForTxAsync(702L);
                                u1Waiting.TrySetResult();
                                await w;
                            }
                            else
                            {
                                var w = ctx.WaitForTxAsync(703L);
                                u2Waiting.TrySetResult();
                                await w;
                            }
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var tx1 = table.Insert(new Todo(1, "local", Value: 1));
            var tx2 = table.Update(1, r => r with { Title = "A1", Value = r.Value + 10 });
            var tx3 = table.Update(1, r => r with { Title = "B" });
            await Task.WhenAll(u1Waiting.Task, u2Waiting.Task);

            await Task.Run(() => source.Default.Upsert([new Todo(1, "B", Done: true, Value: 11)], 703L));
            await tx3.IsPersisted;
            Assert.Equal(2, Settled(scope, table).PendingCount);
            Assert.Equal(("B", 11, false), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value, Settled(scope, cache).Lookup(1).Value.Done));

            source.Default.CompleteTx(702L);
            await tx2.IsPersisted;
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.Equal(("B", 11, false), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value, Settled(scope, cache).Lookup(1).Value.Done));

            source.Default.CompleteTx(701L);
            insertGate.TrySetResult();
            await tx1.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.Equal(("B", 11, true), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value, Settled(scope, cache).Lookup(1).Value.Done));
        }

        // 8. Insert {local, 1} blocked; two separate Value + 10 updates both in WaitForTxAsync;
        //    upsert {server, 21} with later token 803L, then complete earlier token 802L -> stays {local, 21}.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var u1Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var u2Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = 0;
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            await insertGate.Task;
                            await ctx.WaitForTxAsync(801L);
                        })
                        .OnUpdate(async ctx =>
                        {
                            var idx = Interlocked.Increment(ref call);
                            if (idx == 1)
                            {
                                var w = ctx.WaitForTxAsync(802L);
                                u1Waiting.TrySetResult();
                                await w;
                            }
                            else
                            {
                                var w = ctx.WaitForTxAsync(803L);
                                u2Waiting.TrySetResult();
                                await w;
                            }
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var tx1 = table.Insert(new Todo(1, "local", Value: 1));
            var tx2 = table.Update(1, r => r with { Value = r.Value + 10 });
            var tx3 = table.Update(1, r => r with { Value = r.Value + 10 });
            await Task.WhenAll(u1Waiting.Task, u2Waiting.Task);

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 21)], 803L));
            await tx3.IsPersisted;
            Assert.Equal(("local", 21), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            source.Default.CompleteTx(802L);
            await tx2.IsPersisted;
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.Equal(("local", 21), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            source.Default.CompleteTx(801L);
            insertGate.TrySetResult();
            await tx1.IsPersisted;
            Assert.Equal(("server", 21), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        // 9. Insert {local, 1} blocked; Update (Title = "edited", Value + 10) in WaitForTxAsync(902L);
        //    server normalizes Title to "server" ({server, 11}, 902L) -> stays {edited, 11} while Insert is pending.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updateWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            await insertGate.Task;
                            await ctx.WaitForTxAsync(901L);
                        })
                        .OnUpdate(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(902L);
                            updateWaiting.TrySetResult();
                            await w;
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var tx1 = table.Insert(new Todo(1, "local", Value: 1));
            var tx2 = table.Update(1, r => r with { Title = "edited", Value = r.Value + 10 });
            await updateWaiting.Task;

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 11)], 902L));
            await tx2.IsPersisted;
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.Equal(("edited", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            source.Default.CompleteTx(901L);
            insertGate.TrySetResult();
            await tx1.IsPersisted;
            Assert.Equal(("server", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        // 10. Delete stacked on a still-pending Insert. OnDelete completes at once, so the
        //     delete finishes immediately and the tombstone stays until the Insert finishes
        //     rather than popping the row back.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(_ => insertGate.Task)
                        .OnDelete(_ => Task.CompletedTask));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            Assert.True(Settled(scope, cache).Lookup(1).HasValue);

            var txDel = table.Delete(1);
            await txDel.IsPersisted;
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            insertGate.TrySetResult();
            await txIns.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);
        }

        // 11. Echoed Insert + Update stack ({local, 11} already in synced, PendingCount == 2), followed by Delete:
        //     (a) OnDelete completes at once -> emits absence once and stays hidden (never re-emitting {local, 11} before returning);
        //     (b) OnDelete awaiting fence -> CompleteTx on delete token without removing key upstream stays hidden.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(_ => insertGate.Task)
                        .OnUpdate(_ => updateGate.Task)
                        .OnDelete(_ => Task.CompletedTask));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            var events = new List<ChangeReason>();
            using var sub = table.Connect().Subscribe(cs =>
            {
                foreach (var c in cs)
                {
                    events.Add(c.Reason);
                }
            });
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txUpd = table.Update(1, r => r with { Value = r.Value + 10 });
            source.Default.Upsert([new Todo(1, "local", Value: 11)]);
            Assert.Equal(2, Settled(scope, table).PendingCount);
            Assert.Equal(("local", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            events.Clear();
            var txDel = table.Delete(1);
            await txDel.IsPersisted;
            Assert.Equal([ChangeReason.Remove], events);
            Assert.Equal(2, Settled(scope, table).PendingCount);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            insertGate.TrySetResult();
            updateGate.TrySetResult();
            await Task.WhenAll(txIns.IsPersisted, txUpd.IsPersisted);
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.Empty(await table.PendingKeys.FirstAsync());
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);
        }

        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var deleteWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(_ => insertGate.Task)
                        .OnUpdate(_ => updateGate.Task)
                        .OnDelete(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1103L);
                            deleteWaiting.TrySetResult();
                            await w;
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txUpd = table.Update(1, r => r with { Value = r.Value + 10 });
            source.Default.Upsert([new Todo(1, "local", Value: 11)]);
            Assert.Equal(2, Settled(scope, table).PendingCount);

            var txDel = table.Delete(1);
            await deleteWaiting.Task;
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            source.Default.CompleteTx(1103L);
            await txDel.IsPersisted;
            Assert.Equal(2, Settled(scope, table).PendingCount);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            insertGate.TrySetResult();
            updateGate.TrySetResult();
            await Task.WhenAll(txIns.IsPersisted, txUpd.IsPersisted);
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);
        }

        // 12. Delete completes while OnInsert is blocked; OnInsert then upserts Modified ({local, 1}) and completes ->
        //     tombstone hides {local, 1} until key 1 is actually absent upstream, then prunes cleanly.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            await insertGate.Task;
                            source.Default.Upsert([ctx.Modified!]);
                        })
                        .OnDelete(_ => Task.CompletedTask));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txDel = table.Delete(1);
            await txDel.IsPersisted;
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            insertGate.TrySetResult();
            await txIns.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.Empty(await table.PendingKeys.FirstAsync());
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            // Once upstream actually deletes key 1, the tombstone prunes so a subsequent upstream upsert is visible.
            source.Default.Delete([1]);
            source.Default.Upsert([new Todo(1, "recreated", Value: 9)]);
            Assert.Equal(("recreated", 9), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        // 12b. Echoed Insert + Update ({local, 11} in synced), then a Delete that completes at once, then the upstream removal:
        //      the echo is not the end of those transactions. The tombstone keeps hiding the key while either is still
        //      pending, including across the insert handler's own publish of {local, 1}.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            await insertGate.Task;
                            source.Default.Upsert([ctx.Modified!]);
                        })
                        .OnUpdate(_ => updateGate.Task)
                        .OnDelete(_ => Task.CompletedTask));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txUpd = table.Update(1, r => r with { Value = r.Value + 10 });
            source.Default.Upsert([new Todo(1, "local", Value: 11)]);
            Assert.Equal(("local", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await table.Delete(1).IsPersisted;
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);
            source.Default.Delete([1]);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            insertGate.TrySetResult();
            await txIns.IsPersisted;
            Settle(table);
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue); // the update is still pending: still hidden

            updateGate.TrySetResult();
            await txUpd.IsPersisted;
            Settle(table);
            Assert.Equal(0, Settled(scope, table).PendingCount);
        }

        // 13. Insert inside WaitForTxAsync(1301L), Delete already completed, then upsert {server, 1} with token 1301L ->
        //     row stays hidden across fence satisfaction and Insert completion.
        {
            var insertWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1301L);
                            insertWaiting.TrySetResult();
                            await w;
                        })
                        .OnDelete(_ => Task.CompletedTask));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            await insertWaiting.Task;
            var txDel = table.Delete(1);
            await txDel.IsPersisted;
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 1)], 1301L));
            await txIns.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.Empty(await table.PendingKeys.FirstAsync());
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);
        }

        // 14. Insert {local, 1} and Update Value + 10 both inside WaitForTxAsync:
        //     (a) Upsert {server, 11} with ONLY the insert token -> stays {server, 11} (does not double-add to 21);
        //     (b) Upsert {server, 1} with ONLY the insert token -> applies increment once ({server, 11}).
        {
            var insWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1401L);
                            insWaiting.TrySetResult();
                            await w;
                        })
                        .OnUpdate(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1402L);
                            updWaiting.TrySetResult();
                            await w;
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txUpd = table.Update(1, r => r with { Value = r.Value + 10 });
            await Task.WhenAll(insWaiting.Task, updWaiting.Task);
            Assert.Equal(("local", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 11)], 1401L));
            await txIns.IsPersisted;
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.Equal(("server", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            source.Default.CompleteTx(1402L);
            await txUpd.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.Equal(("server", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        {
            var insWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1411L);
                            insWaiting.TrySetResult();
                            await w;
                        })
                        .OnUpdate(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1412L);
                            updWaiting.TrySetResult();
                            await w;
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txUpd = table.Update(1, r => r with { Value = r.Value + 10 });
            await Task.WhenAll(insWaiting.Task, updWaiting.Task);

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 1)], 1411L));
            await txIns.IsPersisted;
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.Equal(("server", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 11)], 1412L));
            await txUpd.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.Equal(("server", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        // 15. Per-field retirement when a fence-satisfied Insert makes synced the base while stacked Updates stay pending:
        //     (a) Insert {local, 1}, then Title = "A", then Value + 10; upsert {server, 11} with ONLY insert token -> {A, 11};
        //     (b) Insert {local, 1}, then one lambda (Title = "edited", Value + 10); upsert {server, 11} with ONLY insert token -> {edited, 11};
        //     (c) Insert {local, 1}, then Title = "A", then Value + 10; upsert {server, 1} with ONLY insert token -> {A, 11};
        //     (d) Insert {local, 1}, then Value + 10 twice; upsert {server, 21} with ONLY insert token -> {server, 21}.
        {
            var insWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var u1Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var u2Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = 0;
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1501L);
                            insWaiting.TrySetResult();
                            await w;
                        })
                        .OnUpdate(async ctx =>
                        {
                            var idx = Interlocked.Increment(ref call);
                            if (idx == 1)
                            {
                                var w = ctx.WaitForTxAsync(1502L);
                                u1Waiting.TrySetResult();
                                await w;
                            }
                            else
                            {
                                var w = ctx.WaitForTxAsync(1503L);
                                u2Waiting.TrySetResult();
                                await w;
                            }
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txTitle = table.Update(1, r => r with { Title = "A" });
            var txVal = table.Update(1, r => r with { Value = r.Value + 10 });
            await Task.WhenAll(insWaiting.Task, u1Waiting.Task, u2Waiting.Task);
            Assert.Equal(("A", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 11)], 1501L));
            await txIns.IsPersisted;
            Assert.Equal(2, Settled(scope, table).PendingCount);
            Assert.Equal(("A", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            source.Default.CompleteTx(1503L);
            await txVal.IsPersisted;
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.Equal(("A", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "A", Value: 11)], 1502L));
            await txTitle.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.Equal(("A", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        {
            var insWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1511L);
                            insWaiting.TrySetResult();
                            await w;
                        })
                        .OnUpdate(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1512L);
                            updWaiting.TrySetResult();
                            await w;
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txBoth = table.Update(1, r => r with { Title = "edited", Value = r.Value + 10 });
            await Task.WhenAll(insWaiting.Task, updWaiting.Task);
            Assert.Equal(("edited", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 11)], 1511L));
            await txIns.IsPersisted;
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.Equal(("edited", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "edited", Value: 11)], 1512L));
            await txBoth.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.Equal(("edited", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        {
            var insWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var u1Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var u2Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = 0;
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1521L);
                            insWaiting.TrySetResult();
                            await w;
                        })
                        .OnUpdate(async ctx =>
                        {
                            var idx = Interlocked.Increment(ref call);
                            if (idx == 1)
                            {
                                var w = ctx.WaitForTxAsync(1522L);
                                u1Waiting.TrySetResult();
                                await w;
                            }
                            else
                            {
                                var w = ctx.WaitForTxAsync(1523L);
                                u2Waiting.TrySetResult();
                                await w;
                            }
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txTitle = table.Update(1, r => r with { Title = "A" });
            var txVal = table.Update(1, r => r with { Value = r.Value + 10 });
            await Task.WhenAll(insWaiting.Task, u1Waiting.Task, u2Waiting.Task);

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 1)], 1521L));
            await txIns.IsPersisted;
            Assert.Equal(2, Settled(scope, table).PendingCount);
            Assert.Equal(("A", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            source.Default.CompleteTx(1522L);
            source.Default.CompleteTx(1523L);
            await Task.WhenAll(txTitle.IsPersisted, txVal.IsPersisted);
        }

        // 16. Insert finishes while the key is STILL absent upstream, after Delete already completed:
        //     (a) OnInsert returns without writing yet -> late Upsert {local, 1} stays hidden until upstream Delete([1]);
        //     (b) OnInsert inside WaitForTxAsync(1801L) completes via CompleteTx(1801L) with no row -> late Upsert {server, 1} stays hidden.
        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(_ => insertGate.Task)
                        .OnDelete(_ => Task.CompletedTask));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txDel = table.Delete(1);
            await txDel.IsPersisted;
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            insertGate.TrySetResult();
            await txIns.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            source.Default.Upsert([new Todo(1, "local", Value: 1)]);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            source.Default.Delete([1]);
            source.Default.Upsert([new Todo(1, "recreated", Value: 7)]);
            Assert.Equal(("recreated", 7), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        {
            var insWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1801L);
                            insWaiting.TrySetResult();
                            await w;
                        })
                        .OnDelete(_ => Task.CompletedTask));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            await insWaiting.Task;
            var txDel = table.Delete(1);
            await txDel.IsPersisted;
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            source.Default.CompleteTx(1801L);
            await txIns.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            source.Default.Upsert([new Todo(1, "server", Value: 1)]);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);
        }

        // 17. Derived-property multi-field update on an insert epoch when only Value is echoed ({server, 11} / {server, 21}):
        //     (a) Insert {local, 1}, then Value = Value + 10, Title = $"n{Value + 10}"; upsert {server, 11} with insert token -> {n11, 11};
        //     (b) Insert {local, 1}, then Value + 10, then Value = Value + 10, Title = $"n{Value + 10}"; upsert {server, 21} with insert token -> {n21, 21}.
        {
            var insWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1901L);
                            insWaiting.TrySetResult();
                            await w;
                        })
                        .OnUpdate(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1902L);
                            updWaiting.TrySetResult();
                            await w;
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txDerived = table.Update(1, r => r with { Value = r.Value + 10, Title = $"n{r.Value + 10}" });
            await Task.WhenAll(insWaiting.Task, updWaiting.Task);
            Assert.Equal(("n11", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 11)], 1901L));
            await txIns.IsPersisted;
            Assert.Equal(1, Settled(scope, table).PendingCount);
            Assert.Equal(("n11", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            // (c) Both fields keep what the update set until it finishes: over a later server value, and over a row that
            //     came back after the key was removed.
            Settle(table);
            source.Default.Upsert([new Todo(1, "server", Value: 5)]);
            Assert.Equal(("n11", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
            source.Default.Delete([1]);
            source.Default.Upsert([new Todo(1, "other", Value: 1)]);
            Assert.Equal(("n11", 11), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            source.Default.CompleteTx(1902L);
            await txDerived.IsPersisted;
        }

        {
            var insWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var u1Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var u2Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = 0;
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(1911L);
                            insWaiting.TrySetResult();
                            await w;
                        })
                        .OnUpdate(async ctx =>
                        {
                            var idx = Interlocked.Increment(ref call);
                            if (idx == 1)
                            {
                                var w = ctx.WaitForTxAsync(1912L);
                                u1Waiting.TrySetResult();
                                await w;
                            }
                            else
                            {
                                var w = ctx.WaitForTxAsync(1913L);
                                u2Waiting.TrySetResult();
                                await w;
                            }
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txFirst = table.Update(1, r => r with { Value = r.Value + 10 });
            var txDerived = table.Update(1, r => r with { Value = r.Value + 10, Title = $"n{r.Value + 10}" });
            await Task.WhenAll(insWaiting.Task, u1Waiting.Task, u2Waiting.Task);
            Assert.Equal(("n21", 21), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 21)], 1911L));
            await txIns.IsPersisted;
            Assert.Equal(2, Settled(scope, table).PendingCount);
            Assert.Equal(("n21", 21), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));

            source.Default.CompleteTx(1912L);
            source.Default.CompleteTx(1913L);
            await Task.WhenAll(txFirst.IsPersisted, txDerived.IsPersisted);
        }

        // 18. Upstream removal recorded while Delete is inside WaitForTxAsync or while an earlier Insert is still blocked:
        //     (a) Insert & Delete both inside WaitForTxAsync; Upsert row, then Delete([1], deleteToken); complete both -> Upsert {recreated, 9} is visible;
        //     (b) Insert blocked, OnDelete completes at once; Upsert row, then Delete([1]) while Insert still blocked; release Insert -> Upsert {recreated, 7} is visible.
        {
            var insWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(2001L);
                            insWaiting.TrySetResult();
                            await w;
                        })
                        .OnDelete(async ctx =>
                        {
                            var w = ctx.WaitForTxAsync(2002L);
                            delWaiting.TrySetResult();
                            await w;
                        }));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txDel = table.Delete(1);
            await Task.WhenAll(insWaiting.Task, delWaiting.Task);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            await Task.Run(() => source.Default.Upsert([new Todo(1, "server", Value: 1)], 2001L));
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            await Task.Run(() => source.Default.Delete([1], 2002L));
            await Task.WhenAll(txIns.IsPersisted, txDel.IsPersisted);
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            source.Default.Upsert([new Todo(1, "recreated", Value: 9)]);
            Assert.Equal(("recreated", 9), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }

        {
            var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            source.Default.Reset([]);

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<Todo, int>(
                    r => r.Id,
                    b => b
                        .InMemory(source)
                        .OnInsert(_ => insertGate.Task)
                        .OnDelete(_ => Task.CompletedTask));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var cache = table.Connect().AsObservableCache();

            var txIns = table.Insert(new Todo(1, "local", Value: 1));
            var txDel = table.Delete(1);
            await txDel.IsPersisted;
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            source.Default.Upsert([new Todo(1, "server", Value: 1)]);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            source.Default.Delete([1]);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            insertGate.TrySetResult();
            await txIns.IsPersisted;
            Assert.Equal(0, Settled(scope, table).PendingCount);
            Assert.False(Settled(scope, cache).Lookup(1).HasValue);

            source.Default.Upsert([new Todo(1, "recreated", Value: 7)]);
            Assert.Equal(("recreated", 7), (Settled(scope, cache).Lookup(1).Value.Title, Settled(scope, cache).Lookup(1).Value.Value));
        }
    }

    /// <summary>
    /// Waits for a thread that is still leaving the scope's gate (one that just completed a transaction, say) and for what
    /// was delivered meanwhile. A source never waits for the gate, so a push from the test may be applied by that thread.
    /// </summary>
    private static T Settled<T>(IServiceScope scope, T value)
    {
        using (scope.ServiceProvider.GetRequiredService<LiveScope>().Enter())
        {
            return value;
        }
    }

    private sealed class AlwaysThrowingSaveStore<TRow>(IReadOnlyList<TRow> initial) : ILocalStore<TRow>
        where TRow : notnull
    {
        public int SaveAttempts { get; private set; }

        public ValueTask<IReadOnlyList<TRow>> LoadAsync(CancellationToken cancellationToken) => new(initial);

        public ValueTask SaveAsync(IReadOnlyCollection<TRow> rows, CancellationToken cancellationToken)
        {
            SaveAttempts++;
            throw new IOException("rejected before writing");
        }
    }

    private sealed class PlainFenceSource<TRow, TKey>(PlainFenceSync<TRow, TKey> sync) : ILiveSourceFactory<TRow, TKey>
        where TRow : notnull
        where TKey : notnull
    {
        public bool IsRequestDependent => false;

        public LiveSourceRef Resolve(LiveSourceRequest request) => new("plain");

        public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed) => new(sync, sync);
    }

    private sealed class PlainFenceSync<TRow, TKey>(Func<TRow, TKey> keySelector) : ILiveSync<TRow, TKey>, ITxFence<long>
        where TRow : notnull
        where TKey : notnull
    {
        private readonly InMemoryLiveSync<TRow, TKey> _inner = new(keySelector);
        private readonly object _gate = new();
        private readonly HashSet<long> _seen = [];
        private readonly List<(long Token, TaskCompletionSource Tcs)> _waiters = [];

        public IObservable<SyncBatch<TRow, TKey>> Batches => _inner.Batches;

        public void Reset(IEnumerable<TRow> rows) => _inner.Reset(rows);

        public void UpsertAndComplete(IEnumerable<TRow> rows, long token)
        {
            _inner.Upsert(rows);
            List<TaskCompletionSource>? ready = null;
            lock (_gate)
            {
                _seen.Add(token);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Token == token)
                    {
                        (ready ??= []).Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            if (ready is not null)
            {
                foreach (var tcs in ready)
                {
                    tcs.TrySetResult();
                }
            }
        }

        public Task WaitForTxAsync(long token, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_seen.Contains(token))
                {
                    return Task.CompletedTask;
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((token, tcs));
                return tcs.Task.WaitAsync(timeout, cancellationToken);
            }
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class GatedCancelBeforeWriteStore<TRow> : ILocalStore<TRow>
        where TRow : notnull
    {
        private readonly TaskCompletionSource _firstSaveStarted;
        private readonly TaskCompletionSource _releaseFirstSave;
        private readonly TaskCompletionSource _secondSaveCompleted;

        public GatedCancelBeforeWriteStore(
            IReadOnlyList<TRow> initial,
            TaskCompletionSource firstSaveStarted,
            TaskCompletionSource releaseFirstSave,
            TaskCompletionSource secondSaveCompleted)
        {
            LastSaved = initial;
            _firstSaveStarted = firstSaveStarted;
            _releaseFirstSave = releaseFirstSave;
            _secondSaveCompleted = secondSaveCompleted;
        }

        public int SaveCalls { get; private set; }

        public IReadOnlyList<TRow> LastSaved { get; private set; }

        public ValueTask<IReadOnlyList<TRow>> LoadAsync(CancellationToken cancellationToken) => new(LastSaved);

        public async ValueTask SaveAsync(IReadOnlyCollection<TRow> rows, CancellationToken cancellationToken)
        {
            if (SaveCalls == 0)
            {
                _firstSaveStarted.TrySetResult();
                await _releaseFirstSave.Task;
                cancellationToken.ThrowIfCancellationRequested(); // before writing anything
                SaveCalls++;
                LastSaved = [.. rows];
                return;
            }

            SaveCalls++;
            LastSaved = [.. rows];
            _secondSaveCompleted.TrySetResult();
        }
    }

    private sealed class GatedUncancelableStore<TRow> : ILocalStore<TRow>
        where TRow : notnull
    {
        private readonly IReadOnlyList<TRow> _initial;
        private readonly TaskCompletionSource _firstSaveStarted;
        private readonly TaskCompletionSource _releaseFirstSave;
        private readonly TaskCompletionSource _secondSaveCompleted;

        public GatedUncancelableStore(
            IReadOnlyList<TRow> initial,
            TaskCompletionSource firstSaveStarted,
            TaskCompletionSource releaseFirstSave,
            TaskCompletionSource secondSaveCompleted)
        {
            _initial = initial;
            _firstSaveStarted = firstSaveStarted;
            _releaseFirstSave = releaseFirstSave;
            _secondSaveCompleted = secondSaveCompleted;
            LastSaved = initial;
        }

        public int SaveCalls { get; private set; }

        public IReadOnlyList<TRow> LastSaved { get; private set; }

        public ValueTask<IReadOnlyList<TRow>> LoadAsync(CancellationToken cancellationToken) => new(_initial);

        public async ValueTask SaveAsync(IReadOnlyCollection<TRow> rows, CancellationToken cancellationToken)
        {
            if (SaveCalls == 0)
            {
                _firstSaveStarted.TrySetResult();
                await _releaseFirstSave.Task;
            }

            SaveCalls++;
            LastSaved = [.. rows];
            if (SaveCalls >= 2)
            {
                _secondSaveCompleted.TrySetResult();
            }
        }
    }

    private sealed class CountingStore(IReadOnlyList<Todo> initial) : CountingStore<Todo>(initial);

    private class CountingStore<TRow> : ILocalStore<TRow>
        where TRow : notnull
    {
        private readonly IReadOnlyList<TRow> _initial;

        public CountingStore(IReadOnlyList<TRow> initial)
        {
            _initial = initial;
            LastSaved = initial;
        }

        public int SaveCalls { get; private set; }

        public bool FailNext { get; set; }

        public bool FailSecondSave { get; set; }

        public IReadOnlyList<TRow> LastSaved { get; private set; }

        public ValueTask<IReadOnlyList<TRow>> LoadAsync(CancellationToken cancellationToken) => new(_initial);

        public async ValueTask SaveAsync(IReadOnlyCollection<TRow> rows, CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (FailNext)
            {
                FailNext = false;
                throw new IOException("save failed");
            }

            if (FailSecondSave && SaveCalls == 1)
            {
                FailSecondSave = false;
                throw new IOException("compensating revert save failed");
            }

            SaveCalls++;
            LastSaved = [.. rows];
        }
    }

    private sealed record ComputedTodo(int Id, string Title, int Value)
    {
        public string Display => $"{Title}:{Value}";
    }

    // PR #403 review Finding 1: multi-table Execute validation failure on table 2 must emit zero change sets on table 1.
    [Fact]
    public void Execute_ValidationFailureOnSecondTable_EmitsZeroChangesOnFirstTable()
    {
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, b => b.Local([new Todo(1, "t1")]))
            .AddTable<Project, int>(p => p.Id, b => b.Local([new Project(1, "p1")]));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        var todoEmissions = 0;
        using var subTodos = todos.Connect().Subscribe(_ => todoEmissions++);
        using var subProjects = projects.Connect().Subscribe(_ => { });
        var baseline = todoEmissions;

        Assert.Throws<KeyNotFoundException>(() => transactions.Execute(
            tx =>
            {
                tx.Insert(todos, new Todo(2, "never-flashed"));
                tx.Delete(projects, 999);
            },
            _ => Task.CompletedTask));

        Assert.Equal(baseline, todoEmissions);
        Assert.False(todos.Lookup(2).HasValue);
        Assert.Equal(0, todos.PendingCount);
    }

    // PR #403 review Finding 2: EchoObserved must clear when synced changes or deletes the key, so pending Inserts do
    // not vanish and single-property Updates re-apply on newer server values.
    [Fact]
    public async Task EchoObserved_ClearsOnSyncedChangeAndDelete_KeepingPendingInsertAndSinglePropertyUpdateAlive()
    {
        var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source.Default.Reset([]);

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, b => b
            .InMemory(source)
            .OnInsert(_ => insertGate.Task)
            .OnUpdate(_ => updateGate.Task));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        var txIns = table.Insert(new Todo(1, "local", Value: 1));
        var txUpd = table.Update(1, r => r with { Value = r.Value + 10 });

        source.Default.Upsert([new Todo(1, "local", Value: 11)]);
        Assert.Equal(11, Settled(scope, cache).Lookup(1).Value.Value);

        // Upstream deletes key 1 while txIns is still pending: txIns + txUpd must remain visible.
        source.Default.Delete([1]);
        Assert.True(Settled(scope, cache).Lookup(1).HasValue);
        Assert.Equal(11, Settled(scope, cache).Lookup(1).Value.Value);

        // With txIns settled, txUpd keeps the 11 it set, whatever value the server sends meanwhile.
        source.Default.Upsert([new Todo(1, "server", Value: 11)]);
        insertGate.SetResult();
        await txIns.IsPersisted;
        Assert.Equal(11, Settled(scope, cache).Lookup(1).Value.Value);

        source.Default.Upsert([new Todo(1, "server", Value: 5)]);
        Assert.Equal(11, Settled(scope, cache).Lookup(1).Value.Value);

        source.Default.Delete([1]);
        source.Default.Upsert([new Todo(1, "other", Value: 1)]);
        Assert.Equal(11, Settled(scope, cache).Lookup(1).Value.Value);

        updateGate.SetResult();
        await txUpd.IsPersisted;
    }

    // PR #403 review Finding 3: same-batch [Insert(k), Delete(k)] and absent-key upstream Delete/Reset must not leave
    // permanent zombie tombstones after PendingCount == 0.
    [Fact]
    public async Task SameBatchInsertThenDelete_AndAbsentKeyUpstreamDelete_LeaveNoZombieTombstone()
    {
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source.Default.Reset([]);

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, b => b
            .InMemory(source)
            .OnInsert(_ => Task.CompletedTask)
            .OnDelete(_ => Task.CompletedTask));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var sub = table.Connect().Subscribe(_ => { });

        await table.Batch(
            b =>
            {
                b.Insert(new Todo(8, "draft"));
                b.Delete(8);
            },
            _ => Task.CompletedTask).IsPersisted;

        Assert.Equal(0, table.PendingCount);
        source.Default.Upsert([new Todo(8, "from-teammate")]);
        Assert.True(table.Lookup(8).HasValue);
        Assert.Equal("from-teammate", table.Lookup(8).Value.Title);

        // Separate pending Insert + Delete followed by upstream Delete([9]) while 9 is absent from attachment.Rows.
        var insGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services2 = new ServiceCollection();
        var source2 = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source2.Default.Reset([]);
        services2.AddLiveSet().AddTable<Todo, int>(t => t.Id, b => b
            .InMemory(source2)
            .OnInsert(_ => insGate.Task)
            .OnDelete(_ => Task.CompletedTask));
        await using var provider2 = services2.BuildServiceProvider();
        using var scope2 = provider2.CreateScope();
        var table2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var sub2 = table2.Connect().Subscribe(_ => { });

        var tIns = table2.Insert(new Todo(9, "draft"));
        var tDel = table2.Delete(9);
        insGate.SetResult();
        await Task.WhenAll(tIns.IsPersisted, tDel.IsPersisted);

        source2.Default.Delete([9]);
        source2.Default.Upsert([new Todo(9, "recreated")]);
        Assert.True(table2.Lookup(9).HasValue);
        Assert.Equal("recreated", table2.Lookup(9).Value.Title);
    }

    // PR #403 review Finding 4: rolling back an earlier stacked update must refresh surviving updates' expectations so
    // their echo retires cleanly instead of double-applying.
    [Fact]
    public async Task RollingBackEarlierStackedUpdate_RefreshesSurvivingUpdateEchoExpectation()
    {
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = 0;
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source.Default.Reset([new Todo(1, "A", Value: 1)]);

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, b => b
            .InMemory(source)
            .OnUpdate(_ => Interlocked.Increment(ref call) == 1 ? gate1.Task : gate2.Task));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = table.Connect().AsObservableCache();

        var tx1 = table.Update(1, r => r with { Value = r.Value + 10 });
        var tx2 = table.Update(1, r => r with { Value = r.Value + 5 });
        Assert.Equal(16, cache.Lookup(1).Value.Value);

        gate1.SetException(new InvalidOperationException("tx1 failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tx1.IsPersisted);
        Assert.Equal(6, cache.Lookup(1).Value.Value);

        // Upstream delivers tx2's echo (Value = 6) before tx2 completes: must retire tx2 rather than double-applying to 11.
        source.Default.Upsert([new Todo(1, "A", Value: 6)]);
        Assert.Equal(6, cache.Lookup(1).Value.Value);

        gate2.SetResult();
        await tx2.IsPersisted;
        Assert.Equal(6, cache.Lookup(1).Value.Value);
    }

    // PR #403 review Finding 5: poisoning key 2 of a multi-key batch inside Recompute([2]) must remove sibling key 1 in
    // the same cache emission without publishing a torn intermediate state.
    [Fact]
    public async Task PoisonedMultiKeyBatch_RollsBackSiblingKeyInSameEmission()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryLiveSource<FixedTodo, int>(t => t.Id);
        source.Default.Reset([new FixedTodo(2, "seed", Value: 1)]);

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<FixedTodo, int>(t => t.Id, b => b.InMemory(source));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FixedTodo, int>>();

        var armed = false;
        var sawTorn = false;
        using var cache = table.Connect().AsObservableCache();
        using var sub = table.Connect().Subscribe(_ =>
        {
            if (armed && table.PendingCount == 0 && cache.Lookup(1).HasValue)
            {
                sawTorn = true;
            }
        });

        var tx = table.Batch(
            b =>
            {
                b.Insert(new FixedTodo(1, "phantom"));
                b.Update(2, r => r.Value < 0 ? throw new InvalidOperationException("poison") : r.With(title: "ok"));
            },
            _ => gate.Task);

        armed = true;
        source.Default.Upsert([new FixedTodo(2, "seed", Value: -1)]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted);

        Assert.False(sawTorn);
        Assert.False(cache.Lookup(1).HasValue);
        Assert.Equal(-1, cache.Lookup(2).Value.Value);
    }

    // PR #403 review Finding 6: FailAll cancels ctx.CancellationToken on persist failure, and MutationContext.WaitForTxAsync
    // honors ctx.CancellationToken when cancellationToken == default.
    [Fact]
    public async Task MultiTablePersistFailure_CancelsAbortToken_AndMutationContextWaitForTxHonorsDefaultCancellationToken()
    {
        var sourceA = new InMemoryLiveSource<Todo, int>(t => t.Id);
        var sourceB = new InMemoryLiveSource<Project, int>(p => p.Id);
        sourceA.Default.Reset([]);
        sourceB.Default.Reset([]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, b => b.InMemory(sourceA))
            .AddTable<Project, int>(p => p.Id, b => b.InMemory(sourceB));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        using var s1 = todos.Connect().Subscribe(_ => { });
        using var s2 = projects.Connect().Subscribe(_ => { });

        CancellationToken observedToken = default;
        var tx = transactions.Execute(
            b =>
            {
                b.Insert(todos, new Todo(1, "a"));
                b.Insert(projects, new Project(1, "p"));
            },
            async ctx =>
            {
                observedToken = ctx.CancellationToken;
                await Task.Yield();
                throw new InvalidOperationException("api failed");
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted);
        Assert.True(observedToken.IsCancellationRequested);

        // MutationContext.WaitForTxAsync with default CancellationToken must cancel when scope is disposed.
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? waitTask = null;
        var services2 = new ServiceCollection();
        var source2 = new InMemoryLiveSource<Todo, int>(t => t.Id);
        source2.Default.Reset([]);
        services2.AddLiveSet().AddTable<Todo, int>(t => t.Id, b => b
            .InMemory(source2)
            .OnInsert(ctx =>
            {
                waitTask = ctx.WaitForTxAsync(999L);
                waitStarted.TrySetResult();
                return waitTask;
            }));
        await using var provider2 = services2.BuildServiceProvider();
        var scope2 = provider2.CreateScope();
        var table2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var s3 = table2.Connect().Subscribe(_ => { });
        _ = table2.Insert(new Todo(1, "x"));
        await waitStarted.Task;
        scope2.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask!.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    // PR #403 review Finding 7: computed getter-only properties must not break property-diff echo retirement.
    [Fact]
    public async Task ComputedGetterOnlyProperty_DoesNotBreakPropertyDiffEchoMatching()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryLiveSource<ComputedTodo, int>(t => t.Id);
        source.Default.Reset([new ComputedTodo(1, "A", 1)]);

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<ComputedTodo, int>(t => t.Id, b => b
            .InMemory(source)
            .OnUpdate(_ => gate.Task));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<ComputedTodo, int>>();
        using var cache = table.Connect().AsObservableCache();

        var tx = table.Update(1, r => r with { Value = r.Value + 10 });
        Assert.Equal(11, cache.Lookup(1).Value.Value);

        // Another writer changes Title ("B") while our Value (11) lands: Display is "B:11", not "A:11".
        source.Default.Upsert([new ComputedTodo(1, "B", 11)]);
        Assert.Equal(11, cache.Lookup(1).Value.Value);
        Assert.Equal("B", cache.Lookup(1).Value.Title);

        gate.SetResult();
        await tx.IsPersisted;
    }

    // Cursor PR #403 review: replay poison during multi-table staging must fail the transaction immediately
    // before staging or publishing subsequent tables (no transient emission on table 2).
    [Fact]
    public async Task MultiTableExecute_ReplayPoisonOnFirstTable_NeverPublishesSecondTable()
    {
        var todosSource = new InMemoryLiveSource<FixedTodo, int>(t => t.Id);
        var projectsSource = new InMemoryLiveSource<Project, int>(p => p.Id);
        todosSource.Default.Reset([new FixedTodo(1, "init")]);
        projectsSource.Default.Reset([new Project(1, "existing")]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<FixedTodo, int>(t => t.Id, b => b.InMemory(todosSource))
            .AddTable<Project, int>(p => p.Id, b => b.InMemory(projectsSource));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<FixedTodo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var s1 = todos.Connect().Subscribe(_ => { });
        var projectEmissions = 0;
        using var s2 = projects.Connect().Subscribe(_ => projectEmissions++);
        Assert.Equal(1, projectEmissions);

        var calls = 0;
        var tx = transactions.Execute(
            b =>
            {
                b.Update(todos, 1, r =>
                {
                    if (++calls > 1)
                    {
                        throw new InvalidOperationException("replay poison");
                    }

                    return r.With(title: "first-probe");
                });
                b.Insert(projects, new Project(99, "should-never-publish"));
            },
            _ => Task.CompletedTask);

        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted);
        Assert.False(projects.Lookup(99).HasValue);
        Assert.Equal(1, projectEmissions);
    }

    // Cursor PR #403 Round 3: single-table Batch replay poison must never flash a subsequent or preceding Insert(2)
    // to Connect() subscribers, and must leave PendingCount == 0 and key 2 absent.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleTableBatch_ReplayPoison_NeverFlashesSubsequentOrPrecedingInsert(bool insertFirst)
    {
        var source = new InMemoryLiveSource<FixedTodo, int>(t => t.Id);
        source.Default.Reset([new FixedTodo(1, "init")]);

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<FixedTodo, int>(t => t.Id, b => b.InMemory(source));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FixedTodo, int>>();

        var emissions = 0;
        var persistCalled = false;
        using var sub = table.Connect().Subscribe(_ => emissions++);
        Assert.Equal(1, emissions);

        var calls = 0;
        var tx = table.Batch(
            b =>
            {
                if (insertFirst)
                {
                    b.Insert(new FixedTodo(2, "should-never-flash"));
                }

                b.Update(1, r =>
                {
                    if (++calls > 1)
                    {
                        throw new InvalidOperationException("replay poison");
                    }

                    return r.With(title: "first-probe");
                });

                if (!insertFirst)
                {
                    b.Insert(new FixedTodo(2, "should-never-flash"));
                }
            },
            _ =>
            {
                persistCalled = true;
                return Task.CompletedTask;
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted);
        Assert.False(persistCalled);
        Assert.False(table.Lookup(2).HasValue);
        Assert.Equal("init", table.Lookup(1).Value.Title);
        Assert.Equal(0, table.PendingCount);
        Assert.Equal(1, emissions);
    }

    // Cursor PR #403 Round 4 (1): multi-table Execute that poisons an already-visible in-flight update on table 1
    // and then fails validation (KeyNotFoundException) on table 2 must publish the rollback of the poisoned in-flight
    // update in both Lookup and Connect.
    [Fact]
    public async Task MultiTableExecute_PoisonsInFlightUpdateThenFailsValidationOnSecondTable_PublishesInFlightRollback()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var todosSource = new InMemoryLiveSource<FixedTodo, int>(t => t.Id);
        var projectsSource = new InMemoryLiveSource<Project, int>(p => p.Id);
        todosSource.Default.Reset([new FixedTodo(1, "init")]);
        projectsSource.Default.Reset([new Project(1, "existing")]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<FixedTodo, int>(t => t.Id, b => b.InMemory(todosSource).OnUpdate(_ => gate.Task))
            .AddTable<Project, int>(p => p.Id, b => b.InMemory(projectsSource));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<FixedTodo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var todosCache = todos.Connect().AsObservableCache();
        using var projectsCache = projects.Connect().AsObservableCache();

        var armPoison = false;
        var inFlight = todos.Update(1, r =>
            armPoison
                ? throw new InvalidOperationException("in-flight poisoned")
                : r.With(title: "in-flight"));

        Assert.Equal("in-flight", todos.Lookup(1).Value.Title);
        Assert.Equal("in-flight", todosCache.Lookup(1).Value.Title);

        armPoison = true;

        Assert.Throws<KeyNotFoundException>(() => transactions.Execute(
            b =>
            {
                b.Update(todos, 1, r => r.With(title: "batch-update"));
                b.Delete(projects, 999);
            },
            _ => Task.CompletedTask));

        await Assert.ThrowsAsync<InvalidOperationException>(() => inFlight.IsPersisted);
        Assert.Equal("init", todos.Lookup(1).Value.Title);
        Assert.Equal("init", todosCache.Lookup(1).Value.Title);
        Assert.Equal(0, todos.PendingCount);

        gate.TrySetResult();
    }

    // Cursor PR #403 Round 4 (2): multi-table Execute that poisons an already-visible in-flight update and also
    // poisons itself on table 1 must publish the rollback of the in-flight update in both Lookup and Connect, while
    // never flashing table 2.
    [Fact]
    public async Task MultiTableExecute_PoisonsInFlightUpdateAndSelfOnFirstTable_PublishesRollbackAndNeverFlashesSecondTable()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var todosSource = new InMemoryLiveSource<FixedTodo, int>(t => t.Id);
        var projectsSource = new InMemoryLiveSource<Project, int>(p => p.Id);
        todosSource.Default.Reset([new FixedTodo(1, "init-1"), new FixedTodo(2, "init-2")]);
        projectsSource.Default.Reset([new Project(1, "existing")]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<FixedTodo, int>(t => t.Id, b => b.InMemory(todosSource).OnUpdate(_ => gate.Task))
            .AddTable<Project, int>(p => p.Id, b => b.InMemory(projectsSource));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<FixedTodo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var todosCache = todos.Connect().AsObservableCache();
        var projectEmissions = 0;
        using var projectsSub = projects.Connect().Subscribe(_ => projectEmissions++);
        Assert.Equal(1, projectEmissions);

        var armPoison = false;
        var inFlight = todos.Update(1, r =>
            armPoison
                ? throw new InvalidOperationException("in-flight poisoned")
                : r.With(title: "in-flight"));

        Assert.Equal("in-flight", todos.Lookup(1).Value.Title);
        Assert.Equal("in-flight", todosCache.Lookup(1).Value.Title);

        armPoison = true;
        var selfCalls = 0;
        var batchTx = transactions.Execute(
            b =>
            {
                b.Update(todos, 1, r => r.With(title: "batch-1"));
                b.Update(todos, 2, r =>
                {
                    if (++selfCalls > 1)
                    {
                        throw new InvalidOperationException("self poisoned");
                    }

                    return r.With(title: "first-probe");
                });
                b.Insert(projects, new Project(99, "should-never-flash"));
            },
            _ => Task.CompletedTask);

        await Assert.ThrowsAsync<InvalidOperationException>(() => batchTx.IsPersisted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => inFlight.IsPersisted);
        Assert.Equal("init-1", todos.Lookup(1).Value.Title);
        Assert.Equal("init-1", todosCache.Lookup(1).Value.Title);
        Assert.Equal("init-2", todos.Lookup(2).Value.Title);
        Assert.Equal("init-2", todosCache.Lookup(2).Value.Title);
        Assert.False(projects.Lookup(99).HasValue);
        Assert.Equal(1, projectEmissions);
        Assert.Equal(0, todos.PendingCount);

        gate.TrySetResult();
    }

    // Cursor PR #403 Round 4 (3): single-row Update whose lambda throws on its 2nd call during Recompute must fault
    // IsPersisted, keep the synced row in place, and NOT invoke the OnUpdate handler.
    [Fact]
    public async Task SingleRowUpdate_LambdaThrowsDuringRecompute_FaultsWithoutInvokingOnUpdate()
    {
        var source = new InMemoryLiveSource<FixedTodo, int>(t => t.Id);
        source.Default.Reset([new FixedTodo(1, "synced")]);
        var onUpdateCalled = false;

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<FixedTodo, int>(t => t.Id, b => b
            .InMemory(source)
            .OnUpdate(_ =>
            {
                onUpdateCalled = true;
                return Task.CompletedTask;
            }));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<FixedTodo, int>>();
        using var cache = table.Connect().AsObservableCache();

        var calls = 0;
        var tx = table.Update(1, r =>
        {
            if (++calls > 1)
            {
                throw new InvalidOperationException("recompute poison");
            }

            return r.With(title: "optimistic");
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted);
        Assert.False(onUpdateCalled);
        Assert.Equal("synced", table.Lookup(1).Value.Title);
        Assert.Equal("synced", cache.Lookup(1).Value.Title);
        Assert.Equal(0, table.PendingCount);
    }
}
