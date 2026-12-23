using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class DraftTransactionTests
{
    private sealed record Project(int Id, string Name, int OpenCount);

    private static readonly LiveIndex<Todo, int> ByProject = LiveIndex.By((Todo t) => t.ProjectId);

    [Fact]
    public async Task BeginDraft_MultiStepCrossTableMutations_StayPendingAndReactive_ThenCommitAtomically()
    {
        var todosSource = new InMemoryLiveSource<Todo, int>(t => t.Id);
        var projectsSource = new InMemoryLiveSource<Project, int>(p => p.Id);

        todosSource.Default.Reset([
            new Todo(1, "existing", Done: false, ProjectId: 10),
        ]);
        projectsSource.Default.Reset([
            new Project(10, "Alpha", OpenCount: 1),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.InMemory(todosSource).AddIndex(ByProject))
            .AddTable<Project, int>(p => p.Id, p => p.InMemory(projectsSource));

        await using var root = services.BuildServiceProvider();
        using var scope1 = root.CreateScope();
        using var scope2 = root.CreateScope();

        var todos1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects1 = scope1.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var txRunner = scope1.ServiceProvider.GetRequiredService<ILiveTransactions>();

        var todos2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();

        using var joined1 = todos1
            .Where(t => t.ProjectId == 10 && !t.Done)
            .LeftJoin(projects1, t => t.ProjectId, (t, p) => (t.Id, t.Title, ProjectOpen: p?.OpenCount ?? -1))
            .AsObservableCache();
        using var metadata1 = todos1.ConnectWithMetadata().AsObservableCache();
        using var otherScopeTodos = todos2.Connect().AsObservableCache();
        using var otherScopeProjects = projects2.Connect().AsObservableCache();

        var persistCalls = 0;
        var allowPersist = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var draft = txRunner.BeginDraft(async ctx =>
        {
            Interlocked.Increment(ref persistCalls);
            await allowPersist.Task;

            var todoMutations = ctx.MutationsFor(todos1);
            var projectMutations = ctx.MutationsFor(projects1);
            Assert.Equal(3, todoMutations.Count);
            Assert.Equal(2, projectMutations.Count);

            todosSource.Default.Push(
                new SyncBatch<Todo, int>(
                    Upserts: [
                        new Todo(1, "existing", Done: true, ProjectId: 10),
                        new Todo(2, "draft-item-edited", Done: false, ProjectId: 10),
                    ],
                    Deletes: [],
                    IsReset: false,
                    IsSynced: true),
                901L);
            projectsSource.Default.Push(
                new SyncBatch<Project, int>(
                    Upserts: [new Project(10, "Alpha", OpenCount: 1)],
                    Deletes: [],
                    IsReset: false,
                    IsSynced: true),
                902L);

            await ctx.WaitForTxAsync(todos1, 901L, ctx.CancellationToken);
            await ctx.WaitForTxAsync(projects1, 902L, ctx.CancellationToken);
        });

        Assert.True(draft.IsEmpty);
        Assert.Equal(LiveTransactionState.Pending, draft.State);
        Assert.False(draft.Transaction.IsPersisted.IsCompleted);

        // Step 1: Insert a new draft todo and increment Project.OpenCount.
        draft.Mutate(tx =>
        {
            tx.Insert(todos1, new Todo(2, "draft-item", Done: false, ProjectId: 10));
            tx.Update(projects1, 10, p => p with { OpenCount = p.OpenCount + 1 });
        });

        Assert.False(draft.IsEmpty);
        Assert.Equal(LiveTransactionState.Pending, draft.State);
        Assert.Equal(0, persistCalls);
        Assert.Equal([(1, "existing", 2), (2, "draft-item", 2)], joined1.Items.OrderBy(x => x.Id));
        Assert.True(metadata1.Lookup(2).Value.IsOptimistic);

        // Step 2: Refine the newly inserted draft todo AND complete todo 1 + decrement Project.OpenCount.
        draft.Mutate(tx =>
        {
            tx.Update(todos1, 2, t => t with { Title = "draft-item-edited" });
            tx.Update(todos1, 1, t => t with { Done = true });
            tx.Update(projects1, 10, p => p with { OpenCount = p.OpenCount - 1 });
        });

        Assert.Equal(LiveTransactionState.Pending, draft.State);
        Assert.Equal(0, persistCalls);
        Assert.Equal([(2, "draft-item-edited", 1)], joined1.Items.OrderBy(x => x.Id));
        Assert.Equal(3, draft.MutationsFor(todos1).Count);
        Assert.Equal(2, draft.MutationsFor(projects1).Count);

        // Scope 2 remains completely isolated from uncommitted draft overlays!
        Assert.Equal([new Todo(1, "existing", Done: false, ProjectId: 10)], otherScopeTodos.Items);
        Assert.Equal([new Project(10, "Alpha", OpenCount: 1)], otherScopeProjects.Items);

        // Commit starts persistence atomically:
        var committedTx = draft.Commit();
        Assert.Same(draft.Transaction, committedTx);
        Assert.Equal(LiveTransactionState.Persisting, draft.State);
        Assert.Equal(1, persistCalls);

        // Mutate and Rollback after Commit started throw InvalidOperationException:
        Assert.Throws<InvalidOperationException>(() => draft.Mutate(tx => tx.Delete(todos1, 2)));
        Assert.Throws<InvalidOperationException>(() => draft.Rollback());

        allowPersist.SetResult();
        await AsyncAssert.Within(committedTx.IsPersisted);

        Assert.Equal(LiveTransactionState.Completed, draft.State);
        Assert.Equal(0, todos1.PendingCount);
        Assert.Equal(0, projects1.PendingCount);
        Assert.False(metadata1.Lookup(2).Value.IsOptimistic);
        Assert.Equal([(2, "draft-item-edited", 1)], joined1.Items);
        Assert.Equal(2, otherScopeTodos.Count);
    }

    [Fact]
    public async Task BeginDraft_Rollback_And_DisposeWhilePending_RevertAllSteps_AndFaultIsPersistedWithLiveDraftRolledBackException()
    {
        var todosSource = new InMemoryLiveSource<Todo, int>(t => t.Id);
        var projectsSource = new InMemoryLiveSource<Project, int>(p => p.Id);
        todosSource.Default.Reset([new Todo(1, "initial", Done: false, ProjectId: 1)]);
        projectsSource.Default.Reset([new Project(1, "Main", OpenCount: 1)]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.InMemory(todosSource))
            .AddTable<Project, int>(p => p.Id, p => p.InMemory(projectsSource));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var txRunner = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var todosCache = todos.Connect().AsObservableCache();
        using var projectsCache = projects.Connect().AsObservableCache();

        // 1. Explicit Rollback() reverts multi-step changes and faults IsPersisted with LiveDraftRolledBackException:
        var draft1 = txRunner.BeginDraft(_ => Task.CompletedTask);
        draft1.Mutate(tx => tx.Insert(todos, new Todo(2, "step1", ProjectId: 1)));
        draft1.Mutate(tx =>
        {
            tx.Update(todos, 1, t => t with { Title = "edited" });
            tx.Update(projects, 1, p => p with { Name = "EditedMain" });
        });

        Assert.Equal(2, todosCache.Count);
        Assert.Equal("EditedMain", projectsCache.Lookup(1).Value.Name);

        draft1.Rollback();
        draft1.Rollback(); // Idempotent!

        Assert.Equal(LiveTransactionState.Failed, draft1.State);
        Assert.Equal(0, todos.PendingCount);
        Assert.Equal(0, projects.PendingCount);
        Assert.Equal([new Todo(1, "initial", Done: false, ProjectId: 1)], todosCache.Items);
        Assert.Equal([new Project(1, "Main", OpenCount: 1)], projectsCache.Items);
        await Assert.ThrowsAsync<LiveDraftRolledBackException>(() => draft1.Transaction.IsPersisted);
        Assert.Throws<InvalidOperationException>(() => draft1.Commit());

        // 2. Dispose() while still Pending automatically rolls back uncommitted mutations without throwing from Dispose():
        LiveTransaction disposedTx;
        using (var draft2 = txRunner.BeginDraft(_ => Task.CompletedTask))
        {
            disposedTx = draft2.Transaction;
            draft2.Mutate(tx => tx.Insert(todos, new Todo(3, "abandoned-wizard", ProjectId: 1)));
            Assert.Equal(2, todosCache.Count);
        }

        Assert.Equal(LiveTransactionState.Failed, disposedTx.State);
        Assert.Equal([new Todo(1, "initial", Done: false, ProjectId: 1)], todosCache.Items);
        Assert.Equal(0, todos.PendingCount);
        await Assert.ThrowsAsync<LiveDraftRolledBackException>(() => disposedTx.IsPersisted);
    }

    [Fact]
    public async Task BeginDraft_ValidationErrorInSecondStep_UnwindsOnlyThatStep_KeepingFirstStepIntact()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "one")]);

        using var scope = host.CreateScope();
        var txRunner = scope.Services.GetRequiredService<ILiveTransactions>();
        using var cache = scope.Todos.Connect().AsObservableCache();

        using var draft = txRunner.BeginDraft(ctx =>
        {
            foreach (var m in ctx.MutationsFor(scope.Todos))
            {
                if (m.Modified is { } row)
                {
                    host.Todos.Default.Upsert(row);
                }
            }

            return Task.CompletedTask;
        });

        draft.Mutate(tx => tx.Insert(scope.Todos, new Todo(10, "valid-step-1")));
        Assert.Equal("valid-step-1", cache.Lookup(10).Value.Title);

        // Step 2 mutates key 10 AND attempts to update nonexistent key 999 -> throws KeyNotFoundException and unwinds ONLY Step 2!
        Assert.Throws<KeyNotFoundException>(() => draft.Mutate(tx =>
        {
            tx.Update(scope.Todos, 10, t => t with { Title = "should-unwind" });
            tx.Update(scope.Todos, 999, t => t with { Title = "missing" });
        }));

        Assert.Equal(LiveTransactionState.Pending, draft.State);
        Assert.Equal("valid-step-1", cache.Lookup(10).Value.Title);
        Assert.Single(draft.MutationsFor(scope.Todos));

        // Step 3 continues cleanly on top of Step 1 and commits!
        draft.Mutate(tx => tx.Update(scope.Todos, 10, t => t with { Title = "valid-step-3" }));
        await draft.CommitAsync();

        Assert.Equal(LiveTransactionState.Completed, draft.State);
        Assert.Equal("valid-step-3", cache.Lookup(10).Value.Title);
    }

    [Fact]
    public async Task BeginDraft_CascadeRollback_WhenEarlierPersistingTransactionOnSharedKeyFails_AbortsEntireMultiTableDraft()
    {
        var failEarlier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var todosSource = new InMemoryLiveSource<Todo, int>(t => t.Id);
        var projectsSource = new InMemoryLiveSource<Project, int>(p => p.Id);
        todosSource.Default.Reset([new Todo(1, "shared", Done: false, ProjectId: 1)]);
        projectsSource.Default.Reset([new Project(1, "Alpha", OpenCount: 1)]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t
                .InMemory(todosSource)
                .OnUpdate(async _ =>
                {
                    await failEarlier.Task;
                    throw new InvalidOperationException("server rejected earlier update");
                }))
            .AddTable<Project, int>(p => p.Id, p => p.InMemory(projectsSource));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var txRunner = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var todosCache = todos.Connect().AsObservableCache();
        using var projectsCache = projects.Connect().AsObservableCache();

        // Earlier auto-committing transaction enters Persisting on Todo 1:
        var earlierTx = todos.Update(1, t => t with { Title = "earlier-persisting" });
        Assert.Equal(LiveTransactionState.Persisting, earlierTx.State);

        // Open a Pending draft touching Project 1 in Step 1 and shared Todo 1 in Step 2:
        using var draft = txRunner.BeginDraft(_ => Task.CompletedTask);
        draft.Mutate(tx => tx.Update(projects, 1, p => p with { Name = "DraftAlpha" }));
        draft.Mutate(tx => tx.Update(todos, 1, t => t with { Done = true }));

        Assert.Equal("DraftAlpha", projectsCache.Lookup(1).Value.Name);
        Assert.True(todosCache.Lookup(1).Value.Done);

        // Fail the earlier Persisting transaction -> spec §6.3 cascades into the Pending draft and aborts ALL tables in the draft!
        failEarlier.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => earlierTx.IsPersisted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => draft.Transaction.IsPersisted);

        Assert.Equal(LiveTransactionState.Failed, draft.State);
        Assert.Equal(new Todo(1, "shared", Done: false, ProjectId: 1), todosCache.Lookup(1).Value);
        Assert.Equal(new Project(1, "Alpha", OpenCount: 1), projectsCache.Lookup(1).Value);
        Assert.Equal(0, todos.PendingCount);
        Assert.Equal(0, projects.PendingCount);
    }

    [Fact]
    public async Task BeginDraft_TwoPhaseLocalDefaultPersistence_And_InsertThenDeleteIntraDraftTombstoneCleanup()
    {
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.Local())
            .AddTable<Project, int>(p => p.Id, p => p.Local());

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var txRunner = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var todosCache = todos.Connect().AsObservableCache();
        using var projectsCache = projects.Connect().AsObservableCache();

        using (var draft = txRunner.BeginDraft())
        {
            // Step 1 inserts temporary key 99 + real key 1 + project 10:
            draft.Mutate(tx =>
            {
                tx.Insert(projects, new Project(10, "LocalProj", OpenCount: 2));
                tx.Insert(todos, new Todo(1, "kept", ProjectId: 10));
                tx.Insert(todos, new Todo(99, "temp-scratch", ProjectId: 10));
            });

            // Step 2 deletes scratch key 99 and updates project 10:
            draft.Mutate(tx =>
            {
                tx.Delete(todos, 99);
                tx.Update(projects, 10, p => p with { OpenCount = 1 });
            });

            // Commit with NO custom persist callback uses built-in two-phase local persistence across both tables!
            await draft.CommitAsync();
        }

        Assert.Equal([new Todo(1, "kept", ProjectId: 10)], todosCache.Items);
        Assert.Equal([new Project(10, "LocalProj", OpenCount: 1)], projectsCache.Items);

        // Verify key 99 left no lingering tombstone: a later insert of key 99 is immediately visible!
        await todos.Insert(new Todo(99, "reused-id", ProjectId: 10)).IsPersisted;
        Assert.Equal("reused-id", todosCache.Lookup(99).Value.Title);
    }

    [Fact]
    public async Task BeginDraft_SubscriberDrivenRollbackDisposeAndCommit_DuringMutatePublish_NeverTearDraftState()
    {
        var todosSource = new InMemoryLiveSource<Todo, int>(t => t.Id);
        var projectsSource = new InMemoryLiveSource<Project, int>(p => p.Id);
        todosSource.Default.Reset([new Todo(1, "original", Done: false, ProjectId: 10)]);
        projectsSource.Default.Reset([new Project(10, "Alpha", OpenCount: 1)]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t => t.InMemory(todosSource))
            .AddTable<Project, int>(p => p.Id, p => p.InMemory(projectsSource));

        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var projects = scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();
        var txRunner = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();

        using var todosCache = todos.Connect().AsObservableCache();
        using var projectsCache = projects.Connect().AsObservableCache();

        // 1. Subscriber calls Rollback() synchronously during the 2nd step's publish (across both todos & projects):
        var rollbackDraft = txRunner.BeginDraft(_ => Task.CompletedTask);
        rollbackDraft.Mutate(tx => tx.Update(todos, 1, t => t with { Title = "step-1-edit" }));

        using (var sub = todos.Connect().Subscribe(changes =>
               {
                   if (changes.Any(c => c.Key == 2 && c.Reason == ChangeReason.Add))
                   {
                       Assert.False(rollbackDraft.IsEmpty);
                       Assert.Equal(2, rollbackDraft.MutationsFor(todos).Count);
                       rollbackDraft.Rollback();
                   }
               }))
        {
            rollbackDraft.Mutate(tx =>
            {
                tx.Insert(todos, new Todo(2, "step-2-insert", ProjectId: 10));
                tx.Update(projects, 10, p => p with { OpenCount = 2 });
            });
        }

        Assert.Equal(LiveTransactionState.Failed, rollbackDraft.State);
        Assert.Equal(0, todos.PendingCount);
        Assert.Equal(0, projects.PendingCount);
        Assert.False(todosCache.Lookup(2).HasValue);
        Assert.Equal("original", todosCache.Lookup(1).Value.Title);
        Assert.Equal(1, projectsCache.Lookup(10).Value.OpenCount);
        await Assert.ThrowsAsync<LiveDraftRolledBackException>(() => rollbackDraft.Transaction.IsPersisted);

        // 2. Subscriber calls Dispose() synchronously during Mutate publish:
        var disposeDraft = txRunner.BeginDraft(_ => Task.CompletedTask);
        using (var sub = todos.Connect().Subscribe(changes =>
               {
                   if (changes.Any(c => c.Key == 3 && c.Reason == ChangeReason.Add))
                   {
                       disposeDraft.Dispose();
                   }
               }))
        {
            disposeDraft.Mutate(tx =>
            {
                tx.Insert(todos, new Todo(3, "disposed-on-publish", ProjectId: 10));
                tx.Update(projects, 10, p => p with { OpenCount = 99 });
            });
        }

        Assert.Equal(LiveTransactionState.Failed, disposeDraft.State);
        Assert.Equal(0, todos.PendingCount);
        Assert.Equal(0, projects.PendingCount);
        Assert.False(todosCache.Lookup(3).HasValue);
        Assert.Equal(1, projectsCache.Lookup(10).Value.OpenCount);
        await Assert.ThrowsAsync<LiveDraftRolledBackException>(() => disposeDraft.Transaction.IsPersisted);

        // 3. Subscriber calls Commit() synchronously during the first step's multi-table publish:
        var persistedTodoCount = 0;
        var persistedProjectCount = 0;
        var commitDraft = txRunner.BeginDraft(ctx =>
        {
            var todoMuts = ctx.MutationsFor(todos);
            var projMuts = ctx.MutationsFor(projects);
            persistedTodoCount = todoMuts.Count;
            persistedProjectCount = projMuts.Count;

            foreach (var m in todoMuts)
            {
                if (m.Modified is { } r)
                {
                    todosSource.Default.Upsert(r);
                }
            }

            foreach (var m in projMuts)
            {
                if (m.Modified is { } p)
                {
                    projectsSource.Default.Upsert(p);
                }
            }

            return Task.CompletedTask;
        });

        using (var sub = todos.Connect().Subscribe(changes =>
               {
                   if (changes.Any(c => c.Key == 4 && c.Reason == ChangeReason.Add))
                   {
                       commitDraft.Commit();
                   }
               }))
        {
            commitDraft.Mutate(tx =>
            {
                tx.Insert(todos, new Todo(4, "committed-from-subscriber", ProjectId: 10));
                tx.Update(projects, 10, p => p with { OpenCount = 2 });
            });
        }

        await AsyncAssert.Within(commitDraft.Transaction.IsPersisted);
        Assert.Equal(LiveTransactionState.Completed, commitDraft.State);
        Assert.Equal(1, persistedTodoCount);
        Assert.Equal(1, persistedProjectCount);
        Assert.Equal(0, todos.PendingCount);
        Assert.Equal(0, projects.PendingCount);
        Assert.Equal("committed-from-subscriber", todosCache.Lookup(4).Value.Title);
        Assert.Equal(2, projectsCache.Lookup(10).Value.OpenCount);
    }

    [Fact]
    public async Task BeginDraft_DisposeDuringInFlightMutateCallback_SameThreadDoubleDisposeAndCrossThread_RevertsImmediatelyBeforeReturning()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "synced")]);

        using var scope = host.CreateScope();
        var txRunner = scope.Services.GetRequiredService<ILiveTransactions>();
        using var cache = scope.Todos.Connect().AsObservableCache();

        // 1. Same-thread Dispose() (called twice for idempotency) inside a Mutate callback reverts earlier steps BEFORE Dispose() returns
        //    and causes Mutate to throw InvalidOperationException (wrapping LiveDraftRolledBackException, never ObjectDisposedException):
        var sameThreadDraft = txRunner.BeginDraft(_ => Task.CompletedTask);
        sameThreadDraft.Mutate(tx => tx.Update(scope.Todos, 1, t => t with { Title = "step-1-overlay" }));
        Assert.Equal("step-1-overlay", cache.Lookup(1).Value.Title);
        Assert.Equal(1, scope.Todos.PendingCount);

        var sameThreadEx = Assert.Throws<InvalidOperationException>(() => sameThreadDraft.Mutate(tx =>
        {
            tx.Insert(scope.Todos, new Todo(2, "never-staged"));
            sameThreadDraft.Dispose();

            // Immediately upon Dispose() returning, the draft is already rolled back and overlays are already cleared!
            Assert.Equal(LiveTransactionState.Failed, sameThreadDraft.State);
            Assert.Equal(0, scope.Todos.PendingCount);
            Assert.Equal("synced", cache.Lookup(1).Value.Title);

            // Second Dispose() during the same callback is a safe idempotent no-op:
            sameThreadDraft.Dispose();
        }));

        Assert.IsType<LiveDraftRolledBackException>(sameThreadEx.InnerException);
        Assert.False(cache.Lookup(2).HasValue);
        await Assert.ThrowsAsync<LiveDraftRolledBackException>(() => sameThreadDraft.Transaction.IsPersisted);

        // 2. Cross-thread Dispose() while another thread's Mutate callback is blocked reverts overlays BEFORE Dispose() returns:
        var crossThreadDraft = txRunner.BeginDraft(_ => Task.CompletedTask);
        crossThreadDraft.Mutate(tx => tx.Update(scope.Todos, 1, t => t with { Title = "cross-thread-overlay" }));
        Assert.Equal("cross-thread-overlay", cache.Lookup(1).Value.Title);
        Assert.Equal(1, scope.Todos.PendingCount);

        var callbackEntered = new ManualResetEventSlim(false);
        var releaseCallback = new ManualResetEventSlim(false);

        var mutateTask = Task.Run(() => crossThreadDraft.Mutate(tx =>
        {
            tx.Insert(scope.Todos, new Todo(3, "blocked-insert"));
            callbackEntered.Set();
            Assert.True(releaseCallback.Wait(TimeSpan.FromSeconds(5)));
        }));

        Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(5)));

        // Dispose from this thread while the Mutate callback is still blocked on mutateTask:
        crossThreadDraft.Dispose();
        Assert.Equal(LiveTransactionState.Failed, crossThreadDraft.State);
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal("synced", cache.Lookup(1).Value.Title);
        Assert.False(cache.Lookup(3).HasValue);

        // Now unblock the Mutate callback -> Mutate observes the aborted draft and throws InvalidOperationException without staging row 3:
        releaseCallback.Set();
        var crossEx = await Assert.ThrowsAsync<InvalidOperationException>(() => mutateTask);
        Assert.IsType<LiveDraftRolledBackException>(crossEx.InnerException);
        Assert.False(cache.Lookup(3).HasValue);
        Assert.Equal(0, scope.Todos.PendingCount);
    }

    [Fact]
    public async Task BeginDraft_CrossThreadCommitAndOverlappingMutate_SerializeInAdmissionOrderWithoutDroppingInFlightSteps()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "v0")]);

        using var scope = host.CreateScope();
        var txRunner = scope.Services.GetRequiredService<ILiveTransactions>();
        using var cache = scope.Todos.Connect().AsObservableCache();

        // 1. Cross-thread Commit() while the first Mutate callback is still collecting waits for that Mutate to finish
        //    staging & publishing rather than committing empty and dropping the in-flight step:
        var persistedFromFirstDraft = new List<Todo>();
        using var draft1 = txRunner.BeginDraft(ctx =>
        {
            foreach (var m in ctx.MutationsFor(scope.Todos))
            {
                if (m.Modified is { } row)
                {
                    persistedFromFirstDraft.Add(row);
                    host.Todos.Default.Upsert(row);
                }
            }

            return Task.CompletedTask;
        });

        var step1Entered = new ManualResetEventSlim(false);
        var releaseStep1 = new ManualResetEventSlim(false);
        var mutate1Task = Task.Run(() => draft1.Mutate(tx =>
        {
            tx.Insert(scope.Todos, new Todo(2, "in-flight-first-step"));
            step1Entered.Set();
            Assert.True(releaseStep1.Wait(TimeSpan.FromSeconds(5)));
        }));

        Assert.True(step1Entered.Wait(TimeSpan.FromSeconds(5)));

        // Start Commit() on another thread while Mutate #1 is still blocked in its callback:
        var commit1Task = StartUntilBlocked(() => draft1.CommitAsync());
        Assert.False(commit1Task.IsCompleted);

        releaseStep1.Set();
        await AsyncAssert.Within(Task.WhenAll(mutate1Task, commit1Task));

        Assert.Equal(LiveTransactionState.Completed, draft1.State);
        Assert.Single(persistedFromFirstDraft);
        Assert.Equal(new Todo(2, "in-flight-first-step"), persistedFromFirstDraft[0]);
        Assert.Equal("in-flight-first-step", cache.Lookup(2).Value.Title);

        // 2. Overlapping Mutate #1 + Mutate #2 + Commit() across threads apply strictly in admission order (v1 -> v2, never v2 -> v1):
        var persistedMutations = new List<TableMutation<Todo, int>>();
        using var draft2 = txRunner.BeginDraft(ctx =>
        {
            var muts = ctx.MutationsFor(scope.Todos);
            persistedMutations.AddRange(muts);
            if (muts is [.., { Modified: { } finalRow }])
            {
                host.Todos.Default.Upsert(finalRow);
            }

            return Task.CompletedTask;
        });

        var firstMutateEntered = new ManualResetEventSlim(false);
        var releaseFirstMutate = new ManualResetEventSlim(false);
        var secondMutateRanCallback = new ManualResetEventSlim(false);

        var firstTask = Task.Run(() => draft2.Mutate(tx =>
        {
            firstMutateEntered.Set();
            Assert.True(releaseFirstMutate.Wait(TimeSpan.FromSeconds(5)));
            tx.Update(scope.Todos, 1, t => t with { Title = "from-first-admitted" });
        }));

        Assert.True(firstMutateEntered.Wait(TimeSpan.FromSeconds(5)));

        var secondTask = StartUntilBlocked(() =>
        {
            draft2.Mutate(tx =>
            {
                secondMutateRanCallback.Set();
                tx.Update(scope.Todos, 1, t => t with { Title = t.Title + "+second-admitted" });
            });
            return Task.CompletedTask;
        });

        // Second Mutate waits at admission until First Mutate finishes staging & publishing:
        Assert.False(secondMutateRanCallback.IsSet);

        // Queue Commit() behind Second Mutate as well:
        var commit2Task = StartUntilBlocked(() => draft2.CommitAsync());
        Assert.False(commit2Task.IsCompleted);

        releaseFirstMutate.Set();
        await AsyncAssert.Within(Task.WhenAll(firstTask, secondTask, commit2Task));

        Assert.Equal(LiveTransactionState.Completed, draft2.State);
        Assert.Equal(2, persistedMutations.Count);
        Assert.Equal("from-first-admitted+second-admitted", cache.Lookup(1).Value.Title);
    }

    // Starts the call on its own thread and returns once that thread waits, so the caller knows the call has been
    // admitted behind the one that is running. (A pool thread might not have started it yet, however long we sleep.)
    private static Task StartUntilBlocked(Func<Task> call)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var called = false;
        var thread = new Thread(() =>
        {
            Volatile.Write(ref called, true);
            try
            {
                call().ContinueWith(t => result.SetFromTask(t), TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                result.SetException(ex);
            }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(SpinWait.SpinUntil(
            () => Volatile.Read(ref called) && (thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
            TimeSpan.FromSeconds(5)));
        return result.Task;
    }
}
