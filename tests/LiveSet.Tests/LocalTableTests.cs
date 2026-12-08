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
        await Task.WhenAll(insert.IsPersisted, update.IsPersisted, delete.IsPersisted);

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
        await Assert.ThrowsAnyAsync<Exception>(() => tx.IsPersisted);
        Assert.Equal("seed", Assert.Single(cache.Items).Title);
    }

    [Fact]
    public async Task Local_ScopesAreIsolated()
    {
        using var root = Build(t => t.Local());
        using var a = root.CreateScope();
        using var b = root.CreateScope();
        using var cacheA = Watch(a.ServiceProvider);
        using var cacheB = Watch(b.ServiceProvider);

        await a.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>().Insert(new Todo(1, "a")).IsPersisted;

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
        await Task.WhenAll(txs.Select(t => t.IsPersisted));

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
        await Assert.ThrowsAsync<IOException>(() => tx.IsPersisted);
        Assert.Equal("kept", Assert.Single(cache.Items).Title);

        // The next successful save starts from the unchanged rows.
        await table.Insert(new Todo(2, "next")).IsPersisted;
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
        await Assert.ThrowsAsync<IOException>(() => first.IsPersisted);
        await second.IsPersisted;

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
        await table.Insert(new Todo(2, "two")).IsPersisted;
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public async Task Local_DisposingOneCollectionsSource_DoesNotEndTheNext()
    {
        // Cursor on #399: the pool can build the next collection before the previous one's source is disposed; that
        // dispose must not complete the new collection's subscription to the scope's shared rows.
        var source = new LocalLiveSource<Todo, int>(t => t.Id, store: null, [new Todo(1, "one")]);
        var key = source.Resolve(new System.Security.Claims.ClaimsPrincipal());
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
        var write = await Assert.ThrowsAsync<InvalidOperationException>(() => table.Insert(new Todo(1, "x")).IsPersisted);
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

        await table.Insert(new Todo(3, "three")).IsPersisted;
        await table.Update(1, t => t with { Done = true }).IsPersisted;
        await table.Delete(2).IsPersisted;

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
        await Assert.ThrowsAsync<IOException>(() => table.Update(1, t => t with { Title = "lost" }).IsPersisted);
        Assert.Equal("one", Assert.Single(cache.Items).Title);

        await table.Insert(new Todo(2, "two")).IsPersisted;
        var saved = Assert.Single(store.Saves);
        Assert.Equal("one", saved.Single(t => t.Id == 1).Title);
        Assert.Equal([1, 2], saved.Select(t => t.Id).Order());
    }

    [Fact]
    public async Task Batch_InsertThenDeleteOfTheSameNewKey_PublishesNothing_AndSavesNothing()
    {
        var store = new FakeStore();
        using var root = Build(t => t.Local(_ => store));
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache = Watch(scope.ServiceProvider);
        store.CompleteLoad([new Todo(1, "one")]);
        await WaitUntil(() => cache.Count == 1);

        await table.Batch(b =>
        {
            b.Insert(new Todo(2, "temp"));
            b.Delete(2);
        }).IsPersisted;

        Assert.Empty(store.Saves);
        Assert.Equal([1], cache.Items.Select(t => t.Id));
    }

    [Fact]
    public async Task UnobservedTable_StaysAttachedForTheScope_SoWritesDontReplayEveryRow()
    {
        using var root = Build(t => t.Local([new Todo(1, "one")]));
        LiveTableRegistration<Todo, int> registration;
        using (var scope = root.CreateScope())
        {
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            registration = scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>();
            var source = new LiveSourceRef(LocalLiveSource<Todo, int>.Key);

            await table.Update(1, t => t with { Done = true }).IsPersisted;
            var collection = registration.Pool.Find(registration, source);
            Assert.NotNull(collection);
            Assert.Equal(1, registration.Pool.ReferenceCount(registration, source));

            // Nobody subscribes, yet the next write reuses the same collection rather than building (and loading) a new one.
            await table.Update(1, t => t with { Title = "uno" }).IsPersisted;
            Assert.Same(collection, registration.Pool.Find(registration, source));
            Assert.Equal("uno", table.Lookup(1).Value.Title);
        }

        Assert.Equal(0, registration.Pool.Count);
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

        public bool FailNextSave { get; set; }

        public void CompleteLoad(IReadOnlyList<Todo> rows) => _load.SetResult(rows);

        public void FailLoad(Exception error) => _load.SetException(error);

        public ValueTask<IReadOnlyList<Todo>> LoadAsync(CancellationToken cancellationToken) => new(_load.Task);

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
    public void PerScope_IsTheDefault_FactoryAndPoolPerScope()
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
        Assert.NotSame(registrationA.Pool, b.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>().Pool);
        Assert.Null(root.GetService<LiveCollectionPool>()); // no process-wide pool without a shared table
        Assert.Equal(2, created);

        // Singleton read access exists only for shared tables.
        Assert.Null(a.ServiceProvider.GetService<ILiveCollection<Todo, int>>());
        Assert.Null(a.ServiceProvider.GetService<ILiveCollectionSource<Todo, int>>());
    }

    [Fact]
    public void Shared_FactoryOnce_CollectionPooledAcrossScopes()
    {
        var created = 0;
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Source(_ =>
        {
            created++;
            return new InMemoryLiveSource<Todo, int>(x => x.Id);
        }).Shared());
        using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var a = root.CreateScope();
        using var b = root.CreateScope();
        Assert.Same(a.ServiceProvider.GetRequiredService<ILiveCollection<Todo, int>>(), b.ServiceProvider.GetRequiredService<ILiveCollection<Todo, int>>());
        Assert.Same(root.GetRequiredService<LiveCollectionPool>(), a.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>().Pool);
        Assert.Equal(1, created);
    }

    [Fact]
    public void Shared_CalledTwice_RegistersOnce()
    {
        var services = new ServiceCollection();
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.InMemory(source).Shared().Shared());
        Assert.Single(services, d => d.ServiceType == typeof(ILiveCollection<Todo, int>));
        Assert.Single(services, d => d.ServiceType == typeof(LiveTableRegistration<Todo, int>));
        Assert.Single(services, d => d.ServiceType == typeof(LiveCollectionPool));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LocalSource_CannotBeShared(bool sharedFirst)
    {
        var services = new ServiceCollection();
        var error = Assert.Throws<InvalidOperationException>(() => services.AddLiveSet().AddTable<Todo, int>(
            t => t.Id, t =>
            {
                if (sharedFirst)
                {
                    t.Shared().Local();
                }
                else
                {
                    t.Local().Shared();
                }
            }));
        Assert.Contains("Shared()", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ScopeDisposal_EndsTheLocalRows()
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Local([new Todo(1, "x")]));
        using var root = services.BuildServiceProvider();
        var scope = root.CreateScope();
        var registration = scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var sub = table.Connect().Subscribe(_ => { });
        Assert.Equal(1, registration.Pool.Count);
        Assert.True(table.IsSynced);

        sub.Dispose();
        scope.Dispose();

        // The local source ended with the scope, so its collection is gone from the scope's pool.
        Assert.Equal(0, registration.Pool.Count);
    }
}
