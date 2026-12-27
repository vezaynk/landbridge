using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class LocalTableTests
{
    private static ServiceProvider Build(Action<LiveTableBuilder<Todo, int>> configure)
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, configure);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static IObservableCache<Todo, int> Watch(IServiceProvider scope) =>
        scope.GetRequiredService<ILiveTable<Todo, int>>().Connect().AsObservableCache();

    [Fact]
    public async Task Local_AppliesMutations_AndPersists()
    {
        using var root = Build(t => t.Local([new Todo(1, "seed")]));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);
        Assert.Equal("seed", Assert.Single(cache.Items).Title);

        var insert = table.Insert(new Todo(2, "two"));
        var update = table.Update(1, t => t with { Done = true });
        var delete = table.Delete(2);
        await Task.WhenAll(insert.AsTask(), update.AsTask(), delete.AsTask());

        var only = Assert.Single(cache.Items);
        Assert.True(only.Done);
        Assert.Equal(LiveTransactionState.Completed, insert.State);
        Assert.Equal(0, ((ILiveStatus)table).PendingCount);
    }

    [Fact]
    public async Task Local_DuplicateInsert_RollsBack()
    {
        using var root = Build(t => t.Local([new Todo(1, "seed")]));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);

        var tx = table.Insert(new Todo(1, "dupe"));
        await Assert.ThrowsAnyAsync<Exception>(() => tx.AsTask());
        Assert.Equal("seed", Assert.Single(cache.Items).Title);
    }

    [Fact]
    public async Task Local_Upsert_ReplacesOrAdds_OnEveryPath()
    {
        using var root = Build(t => t.Local([new Todo(1, "seed")]));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        using var cache = Watch(scope.ServiceProvider);
        using var draft = transactions.BeginDraft();
        var paths = new Func<string, LiveTransaction>[]
        {
            title => table.Upsert(new Todo(1, title)),
            title => table.Batch(b => b.Upsert(new Todo(1, title))),
            title => transactions.Execute(b => b.Upsert(table, new Todo(1, title))),
            title =>
            {
                draft.Mutate(b => b.Upsert(table, new Todo(1, title)));
                return draft.Commit();
            },
        };
        for (var i = 0; i < paths.Length; i++)
        {
            await AsyncAssert.Within(paths[i]($"replaced {i}").AsTask());
            Assert.Equal($"replaced {i}", Assert.Single(cache.Items).Title);

            // Saved, not only shown: an update changes the stored row.
            await AsyncAssert.Within(table.Update(1, t => t with { Title = t.Title + "!" }).AsTask());
            Assert.Equal($"replaced {i}!", Assert.Single(cache.Items).Title);
        }

        await AsyncAssert.Within(table.Upsert(new Todo(2, "added")).AsTask());
        await AsyncAssert.Within(table.Batch(b =>
        {
            b.Upsert(new Todo(3, "added"));
            b.Upsert(new Todo(2, "replaced"));
        }).AsTask());
        Assert.Equal(["replaced 3!", "replaced", "added"], cache.Items.OrderBy(t => t.Id).Select(t => t.Title));
    }

    [Fact]
    public async Task TryDelete_IsFalseWhenNoSuchRowShows()
    {
        using var root = Build(t => t.Local([new Todo(1, "mine"), new Todo(2, "hidden")]).VisibleWhen((_, row) => row.Title != "hidden"));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);

        Assert.True(table.TryDelete(1, out var transaction));
        Assert.Empty(cache.Items);
        await AsyncAssert.Within(transaction.AsTask());

        Assert.False(table.TryDelete(1, out transaction));
        Assert.Null(transaction);
        Assert.False(table.TryDelete(2, out _));
        Assert.Equal(0, table.PendingCount);
        Assert.Throws<KeyNotFoundException>(() => table.Delete(1));
        Assert.Throws<KeyNotFoundException>(() => table.Update(1, t => t));
    }

    [Fact]
    public async Task TryDelete_OfOneRowAtOnce_IsTrueOnce()
    {
        using var root = Build(t => t.Local(Enumerable.Range(0, 500).Select(i => new Todo(i, "row"))));
        using var scope = root.CreateScope();
        using var cache = Watch(scope.ServiceProvider);
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var together = new Barrier(2);
        var deleted = 0;
        await AsyncAssert.Within(Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(
            () =>
            {
                for (var id = 0; id < 500; id++)
                {
                    together.SignalAndWait();
                    if (table.TryDelete(id, out var transaction))
                    {
                        Interlocked.Increment(ref deleted);
                        transaction.AsTask().Wait();
                    }
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default))), milliseconds: 60_000);
        Assert.Equal(500, deleted);
        Assert.Empty(cache.Items);
    }

    [Fact]
    public async Task TryDelete_InTwoScopesThatBothShowTheRow_IsTrueInBoth()
    {
        using var root = Build(t => t.Local([new Todo(1, "row")]).Public());
        using var a = root.CreateScope();
        using var b = root.CreateScope();
        using var cacheA = Watch(a.ServiceProvider);
        using var cacheB = Watch(b.ServiceProvider);
        LiveTransaction? other = null;

        // Runs when the row is gone in a, before that is saved.
        using var subscription = cacheA.Connect().SkipInitial().Subscribe(
            _ => b.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>().TryDelete(1, out other));
        Assert.True(a.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>().TryDelete(1, out var transaction));
        Assert.NotNull(other);
        await AsyncAssert.Within(Task.WhenAll(transaction.AsTask(), other.AsTask()));
        Assert.Empty(cacheA.Items);
        Assert.Empty(cacheB.Items);
    }

    /// <summary>The delete's write comes first and finds no row, so no removal follows. It must not go on hiding the key.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PublicLocal_DeleteWrittenBeforeTheAdd_LeavesTheScopesAgreeing(bool upsert, bool batch)
    {
        using var root = Build(t => t.Local().Public());
        using var a = root.CreateScope();
        using var b = root.CreateScope();
        using var cacheA = Watch(a.ServiceProvider);
        using var cacheB = Watch(b.ServiceProvider);
        var table = a.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        LiveTransaction? delete = null;

        // Runs when the row shows, before the add is written.
        using var subscription = cacheA.Connect().Subscribe(_ => delete ??= batch ? table.Batch(d => d.Delete(1)) : table.Delete(1));
        var added = new Todo(1, "added");
        await AsyncAssert.Within((upsert ? table.Upsert(added) : table.Insert(added)).AsTask());
        await AsyncAssert.Within(delete!.AsTask());

        Assert.Equal(added, Assert.Single(cacheB.Items));
        Assert.Equal(cacheB.Items, cacheA.Items);
        await AsyncAssert.Within(b.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>().Update(1, t => t with { Title = "changed" }).AsTask());
        Assert.Equal("changed", Assert.Single(cacheA.Items).Title);
    }

    [Fact]
    public async Task PublicLocal_AddsAndDeletesOfOneKeyAtOnce_LeaveTheScopesAgreeing()
    {
        using var root = Build(t => t.Local().Public());
        var scopes = Enumerable.Range(0, 2).Select(_ => root.CreateScope()).ToArray();
        var tables = scopes.Select(s => s.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>()).ToArray();
        var caches = scopes.Select(s => Watch(s.ServiceProvider)).ToArray();
        using var together = new Barrier(4);
        await AsyncAssert.Within(Task.WhenAll(Enumerable.Range(0, 4).Select(w => Task.Factory.StartNew(
            () =>
            {
                for (var id = 0; id < 1000; id++)
                {
                    together.SignalAndWait();
                    Thread.SpinWait(w * (id % 40) * 5);
                    try
                    {
                        (w % 2 == 0 ? tables[w / 2].Upsert(new Todo(id, $"from {w}")) : tables[w / 2].Delete(id)).AsTask().Wait();
                    }
                    catch (KeyNotFoundException)
                    {
                        // The row doesn't show yet, so there is nothing to delete.
                    }
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default))), milliseconds: 60_000);

        using var later = root.CreateScope();
        using var stored = Watch(later.ServiceProvider);
        foreach (var cache in caches)
        {
            Assert.Equal(stored.Items.OrderBy(t => t.Id), cache.Items.OrderBy(t => t.Id));
            cache.Dispose();
        }

        Assert.All(tables, t => Assert.Equal(0, t.PendingCount));
        foreach (var scope in scopes)
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task PublicLocal_UpsertsOfOneNewKeyAtOnce_AllSave()
    {
        using var root = Build(t => t.Local().Public());
        using var a = root.CreateScope();
        using var b = root.CreateScope();
        using var cache = Watch(a.ServiceProvider);
        var tables = new[] { a, b }.Select(s => s.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>()).ToArray();
        for (var key = 0; key < 200; key++)
        {
            var id = key;
            using var together = new Barrier(tables.Length);
            await AsyncAssert.Within(Task.WhenAll(tables.Select((table, i) => Task.Run(async () =>
            {
                together.SignalAndWait();
                await table.Upsert(new Todo(id, $"from {i}"));
            }))));
        }

        Assert.Equal(200, cache.Count);
    }

    [Fact]
    public async Task Local_ScopesAreIsolated()
    {
        using var root = Build(t => t.Local());
        using var a = root.CreateScope();
        using var b = root.CreateScope();
        using var cacheA = Watch(a.ServiceProvider);
        using var cacheB = Watch(b.ServiceProvider);

        await a.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>().Insert(new Todo(1, "a"));

        Assert.Single(cacheA.Items);
        Assert.Empty(cacheB.Items);
    }

    [Fact]
    public async Task Store_LoadHoldsLoading_ThenRowsAppear()
    {
        var store = new FakeStore();
        using var root = Build(t => t.Local(_ => store));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);
        Assert.False(((ILiveStatus)table).IsSynced);

        store.CompleteLoad([new Todo(7, "stored")]);
        await WaitUntil(() => ((ILiveStatus)table).IsSynced);

        Assert.Equal("stored", Assert.Single(cache.Items).Title);
    }

    [Fact]
    public async Task Store_SavesEachMutation_InOrder()
    {
        var store = new FakeStore();
        store.CompleteLoad([]);
        using var root = Build(t => t.Local(_ => store));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);

        var txs = Enumerable.Range(1, 5).Select(i => table.Insert(new Todo(i, $"t{i}"))).ToList();
        await Task.WhenAll(txs.Select(t => t.AsTask()));

        Assert.Equal([1, 2, 3, 4, 5], store.Saves.Select(s => s.Count));
        Assert.Equal(5, store.Saves[^1].Count);
        Assert.Equal(5, cache.Count);
    }

    [Fact]
    public async Task Store_SaveFailure_RollsBackAndKeepsRows()
    {
        var store = new FakeStore();
        store.CompleteLoad([new Todo(1, "kept")]);
        using var root = Build(t => t.Local(_ => store));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);
        await WaitUntil(() => cache.Count == 1);

        store.FailNextSave = true;
        var tx = table.Update(1, t => t with { Title = "lost" });
        await Assert.ThrowsAsync<IOException>(() => tx.AsTask());
        Assert.Equal("kept", Assert.Single(cache.Items).Title);

        // The next successful save starts from the unchanged rows.
        await table.Insert(new Todo(2, "next"));
        Assert.Equal(["kept", "next"], store.Saves[^1].Select(t => t.Title).Order());
    }

    [Fact]
    public async Task Store_LoadFailure_SurfacesAsError()
    {
        var store = new FakeStore();
        using var root = Build(t => t.Local(_ => store));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);

        store.FailLoad(new IOException("corrupt"));
        await WaitUntil(() => ((ILiveStatus)table).Error is not null);
        Assert.IsType<IOException>(((ILiveStatus)table).Error);
    }

    [Fact]
    public async Task Store_StackedUpdate_SavesOnlyItsOwnChange_WhenAnEarlierOneFails()
    {
        // Cursor on #399: the handler saved ctx.Modified, which folds in earlier pending updates to the key.
        var store = new FakeStore();
        store.CompleteLoad([new Todo(1, "A")]);
        using var root = Build(t => t.Local(_ => store));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);
        await WaitUntil(() => cache.Count == 1);

        store.FailNextSave = true;
        var first = table.Update(1, t => t with { Done = true });
        var second = table.Update(1, t => t with { Title = "B" });
        await Assert.ThrowsAsync<IOException>(() => first.AsTask());
        await second;

        var saved = Assert.Single(store.Saves[^1]);
        Assert.Equal(new Todo(1, "B", Done: false), saved);
        Assert.Equal(new Todo(1, "B", Done: false), Assert.Single(cache.Items));
    }

    [Fact]
    public async Task Local_ReconnectsAfterIdle()
    {
        using var root = Build(t => t.Local([new Todo(1, "one")]));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using (Watch(scope.ServiceProvider))
        {
        }

        using var cache = Watch(scope.ServiceProvider);
        await table.Insert(new Todo(2, "two"));
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public async Task IncrementalStore_AKeyInsertedAndRemovedInOneWrite_IsNeverDeleted_NorOnTheAbortedWritesUndo()
    {
        // The key's storage name may hold a record this scope doesn't own (one it couldn't read, another tab's row).
        // A write that inserts and removes it again never stored it, so neither the write nor its undo deletes it.
        using var cancel = new CancellationTokenSource();
        var store = new RecordingIncrementalStore([new Todo(1, "one")], onApply: cancel.Cancel);
        var source = new LocalLiveSource<Todo, int>(t => t.Id, store, null);
        var key = source.Resolve(new LiveSourceRequest(new LiveContext(new System.Security.Claims.ClaimsPrincipal())));
        await using var created = source.Create(key, seed: null);
        using var sub = created.Sync.Batches.Subscribe(_ => { });

        TableMutation<Todo, int>[] mutations =
        [
            new(LiveMutationKind.Insert, 5, default, new Todo(5, "five"), null),
            new(LiveMutationKind.Delete, 5, new Todo(5, "five"), default, null),
            new(LiveMutationKind.Update, 1, new Todo(1, "one"), new Todo(1, "ONE"), t => t with { Title = "ONE" }),
        ];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ApplyBatchAsync(mutations, cancel.Token));

        Assert.Equal(2, store.Applies.Count); // the write, then its undo (the token was cancelled meanwhile)
        Assert.All(store.Applies, apply => Assert.DoesNotContain(5, apply.Deletes));
        Assert.Equal([new Todo(1, "one")], store.Applies[1].Upserts);
        source.Dispose();
    }

    [Fact]
    public async Task IncrementalStore_AWriteCancelledBeforeTheStoreWrote_IsNotUndone()
    {
        // Cancelled while the first write waits for the load: the store sees a cancelled token and writes nothing (as
        // JS interop does), so there is nothing to undo, and undoing would delete record 5, which this scope doesn't own.
        var store = new CancellableIncrementalStore([new Todo(1, "one")]);
        var source = new LocalLiveSource<Todo, int>(t => t.Id, store, null);
        var key = source.Resolve(new LiveSourceRequest(new LiveContext(new System.Security.Claims.ClaimsPrincipal())));
        await using var created = source.Create(key, seed: null);
        using var sub = created.Sync.Batches.Subscribe(_ => { });

        using var cancel = new CancellationTokenSource();
        var insert = source.InsertAsync(new Todo(5, "five"), cancel.Token);
        await cancel.CancelAsync();
        store.Load.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => insert);
        Assert.Empty(store.Applies);
        source.Dispose();
    }

    [Fact]
    public async Task IncrementalStore_ATwoPhaseWriteCancelledBeforeTheStoreWrote_IsNotUndone()
    {
        var store = new CancellableIncrementalStore([new Todo(1, "one")]);
        store.Load.SetResult();
        var source = new LocalLiveSource<Todo, int>(t => t.Id, store, null);
        var key = source.Resolve(new LiveSourceRequest(new LiveContext(new System.Security.Claims.ClaimsPrincipal())));
        await using var created = source.Create(key, seed: null);
        using var sub = created.Sync.Batches.Subscribe(_ => { });

        var batch = await source.PrepareBatchAsync([new(LiveMutationKind.Insert, 5, default, new Todo(5, "five"), null)], null, CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.SaveStoreAsync(new CancellationToken(canceled: true)));
        await batch.RollbackAndReleaseAsync();

        Assert.Empty(store.Applies);
        source.Dispose();
    }

    // Like JS interop: a call whose token is already cancelled throws before it starts, and writes nothing.
    private sealed class CancellableIncrementalStore(IReadOnlyList<Todo> rows) : IIncrementalLocalStore<Todo, int>
    {
        public TaskCompletionSource Load { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(Todo[] Upserts, int[] Deletes)> Applies { get; } = [];

        public async ValueTask<IReadOnlyList<Todo>> LoadAsync(CancellationToken cancellationToken)
        {
            await Load.Task;
            return rows;
        }

        public ValueTask SaveAsync(IReadOnlyCollection<Todo> rows, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask ApplyAsync(IReadOnlyCollection<Todo> upserts, IReadOnlyCollection<int> deletes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Applies.Add(([.. upserts], [.. deletes]));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingIncrementalStore(IReadOnlyList<Todo> rows, Action onApply) : IIncrementalLocalStore<Todo, int>
    {
        public List<(Todo[] Upserts, int[] Deletes)> Applies { get; } = [];

        public ValueTask<IReadOnlyList<Todo>> LoadAsync(CancellationToken cancellationToken) => ValueTask.FromResult(rows);

        public ValueTask SaveAsync(IReadOnlyCollection<Todo> rows, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask ApplyAsync(IReadOnlyCollection<Todo> upserts, IReadOnlyCollection<int> deletes, CancellationToken cancellationToken)
        {
            Applies.Add(([.. upserts], [.. deletes]));
            onApply();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Local_DisposingOneCollectionsSource_DoesNotEndTheNext()
    {
        // Cursor on #399: the next source can be created before the previous one is disposed; that
        // dispose must not complete the new source's subscription to the scope's shared rows.
        var source = new LocalLiveSource<Todo, int>(t => t.Id, store: null, [new Todo(1, "one")]);
        var key = source.Resolve(new LiveSourceRequest(new LiveContext(new System.Security.Claims.ClaimsPrincipal())));
        var old = source.Create(key, seed: null);
        var next = source.Create(key, seed: null);
        var completed = false;
        var batches = 0;
        using var sub = next.Sync.Batches.Subscribe(_ => batches++, () => completed = true);

        await old.DisposeAsync();
        await source.InsertAsync(new Todo(2, "two"), CancellationToken.None);

        Assert.False(completed);
        Assert.Equal(2, batches); // initial reset + the insert
        source.Dispose();
        Assert.True(completed);
    }

    [Fact]
    public async Task Store_LoadFailure_DoesNotFaultTheLoadTask_AndFailsWrites()
    {
        // Cursor on #399: a faulted load task nobody awaits becomes an unobserved task exception.
        var store = new FakeStore();
        using var root = Build(t => t.Local(_ => store));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);
        var source = (LocalLiveSource<Todo, int>)scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>().Factory;

        store.FailLoad(new IOException("corrupt"));
        await source.Loading;

        Assert.True(source.Loading.IsCompletedSuccessfully);
        Assert.IsType<IOException>(((ILiveStatus)table).Error);
        var write = await Assert.ThrowsAsync<InvalidOperationException>(() => table.Insert(new Todo(1, "x")).AsTask());
        Assert.IsType<IOException>(write.InnerException);
    }

    [Fact]
    public async Task Store_EachSave_SeesTheRowsAfterThatWrite()
    {
        // Writes are staged over the committed rows rather than copied; the store still gets the whole table each time.
        var store = new FakeStore();
        using var root = Build(t => t.Local(_ => store));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);
        store.CompleteLoad([new Todo(1, "one"), new Todo(2, "two")]);

        await table.Insert(new Todo(3, "three"));
        await table.Update(1, t => t with { Done = true });
        await table.Delete(2);

        Assert.Equal(3, store.Saves.Count);
        Assert.Equal([1, 2, 3], store.Saves[0].Select(t => t.Id).Order());
        Assert.Equal([1, 2, 3], store.Saves[1].Select(t => t.Id).Order());
        Assert.True(store.Saves[1].Single(t => t.Id == 1).Done);
        Assert.Equal([1, 3], store.Saves[2].Select(t => t.Id).Order());
        Assert.Equal([1, 3], cache.Items.Select(t => t.Id).Order());
    }

    [Fact]
    public async Task Store_FailedSave_CommitsNothing_SoTheNextSaveOmitsIt()
    {
        var store = new FakeStore();
        using var root = Build(t => t.Local(_ => store));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);
        store.CompleteLoad([new Todo(1, "one")]);
        await WaitUntil(() => cache.Count == 1);

        store.FailNextSave = true;
        await Assert.ThrowsAsync<IOException>(() => table.Update(1, t => t with { Title = "lost" }).AsTask());
        Assert.Equal("one", Assert.Single(cache.Items).Title);

        await table.Insert(new Todo(2, "two"));
        var saved = Assert.Single(store.Saves);
        Assert.Equal("one", saved.Single(t => t.Id == 1).Title);
        Assert.Equal([1, 2], saved.Select(t => t.Id).Order());
    }

    [Fact]
    public async Task UnobservedTable_StaysAttachedForTheScope_SoWritesDontReplayEveryRow()
    {
        var store = new FakeStore();
        using var root = Build(t => t.Local(_ => store));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var source = (LocalLiveSource<Todo, int>)scope.ServiceProvider
            .GetRequiredService<LiveTableRegistration<Todo, int>>().Factory;
        store.CompleteLoad([new Todo(1, "one")]);

        // Nobody subscribes. The first write attaches and loads; the source then stays for the scope, so the next write
        // does not create another one (which would replay every row) or load the store again.
        await table.Update(1, t => t with { Done = true });
        await table.Update(1, t => t with { Title = "uno" });

        Assert.Equal(1, source.CreateCount);
        Assert.Equal(1, store.Loads);
        Assert.True(((ILiveStatus)table).IsSynced);
        Assert.Equal("uno", table.Lookup(1).Value.Title);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private sealed class FakeStore : ILocalStore<Todo>
    {
        private readonly TaskCompletionSource<IReadOnlyList<Todo>> _load = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<IReadOnlyList<Todo>> Saves { get; } = [];

        public int Loads { get; private set; }

        public bool FailNextSave { get; set; }

        public void CompleteLoad(IReadOnlyList<Todo> rows) => _load.SetResult(rows);

        public void FailLoad(Exception error) => _load.SetException(error);

        public ValueTask<IReadOnlyList<Todo>> LoadAsync(CancellationToken cancellationToken)
        {
            Loads++;
            return new(_load.Task);
        }

        public async ValueTask SaveAsync(IReadOnlyCollection<Todo> rows, CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new IOException("disk full");
            }

            Saves.Add([.. rows]);
        }
    }
}

public sealed class SourceLifetimeTests
{
    [Fact]
    public void FactoryPerScope()
    {
        var created = 0;
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Source(_ =>
        {
            created++;
            return new InMemoryLiveSource<Todo, int>(x => x.Id);
        }));
        using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        using var a = root.CreateScope();
        using var b = root.CreateScope();
        var registrationA = a.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>();
        Assert.Same(registrationA, a.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>());
        Assert.NotSame(registrationA.Factory, b.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>().Factory);
        Assert.Equal(2, created);
    }

    [Fact]
    public void ScopeDisposal_EndsTheLocalRows()
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Local([new Todo(1, "x")]));
        using var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var table = (LiveTable<Todo, int>)scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var sub = table.Connect().Subscribe(_ => { });
        Assert.NotNull(table.CurrentAttachment);
        Assert.True(table.IsSynced);

        sub.Dispose();
        scope.Dispose();

        // The local source ended with the scope.
        Assert.Null(table.CurrentAttachment);
    }

    [Fact]
    public async Task LocalSource_UpdateThatChangesKey_ThrowsWithoutCorruptingRows()
    {
        var source = new LocalLiveSource<Todo, int>(t => t.Id, store: null, initialData: [new Todo(1, "a")]);
        await using var conn = source.Create(new LiveSourceRef(LocalLiveSource<Todo, int>.Key), seed: null);
        using var sub = conn.Sync.Batches.Subscribe(_ => { });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.UpdateAsync(1, r => r with { Id = 2, Title = "mutated" }, CancellationToken.None));

        // Original row under key 1 must remain intact.
        var title = string.Empty;
        await source.UpdateAsync(1, r =>
        {
            title = r.Title;
            return r;
        }, CancellationToken.None);
        Assert.Equal("a", title);
        source.Dispose();
    }

    [Fact]
    public async Task LocalSource_OnStoreChanged_UsesConfiguredRowComparer()
    {
        var store = new WatchableTodoStore([new Todo(1, "alpha")]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t
            .Local(_ => store)
            .Comparer(new CaseInsensitiveTitleComparer()));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var batches = 0;
        using var sub = table.Connect().Subscribe(_ => batches++);
        Assert.True(table.IsSynced);
        var before = batches;

        // Equivalent under custom comparer: should not publish a spurious batch.
        await store.NotifyAsync([new Todo(1, "ALPHA")]);
        Assert.Equal(before, batches);

        // Distinct under custom comparer: should publish an update.
        await store.NotifyAsync([new Todo(1, "beta")]);
        Assert.True(batches > before);
    }

    private sealed class CaseInsensitiveTitleComparer : IEqualityComparer<Todo>
    {
        public bool Equals(Todo? x, Todo? y) =>
            x is not null && y is not null && x.Id == y.Id && StringComparer.OrdinalIgnoreCase.Equals(x.Title, y.Title);

        public int GetHashCode(Todo obj) => HashCode.Combine(obj.Id, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Title));
    }

    private sealed class WatchableTodoStore(IReadOnlyList<Todo> initial) : IWatchableLocalStore<Todo, int>
    {
        private Func<LocalStoreChangeReader<Todo, int>, Task>? _changed;

        public ValueTask<IReadOnlyList<Todo>> LoadAsync(CancellationToken cancellationToken) => new(initial);

        public ValueTask SaveAsync(IReadOnlyCollection<Todo> rows, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public IDisposable Watch(Func<LocalStoreChangeReader<Todo, int>, Task> changed)
        {
            _changed = changed;
            return System.Reactive.Disposables.Disposable.Empty;
        }

        public Task NotifyAsync(IReadOnlyList<Todo> rows) =>
            _changed!(ct => ValueTask.FromResult(new LocalStoreChanges<Todo, int>(rows, isComplete: true)));
    }
}
