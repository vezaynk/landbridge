using System.Reactive.Linq;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>Incremental and watchable local stores: IndexedDB-style writes and cross-tab sync.</summary>
public sealed class LocalStoreSyncTests
{
    private static ServiceProvider Build(SharedStorage storage, bool complete = false)
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Local(_ => storage.OpenTab(complete)));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static (ILiveTable<Todo, int> Table, IObservableCache<Todo, int> Cache) Open(IServiceScope scope)
    {
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        return (table, table.Connect().AsObservableCache());
    }

    [Fact]
    public async Task IncrementalStore_GetsOnlyTheChangedRows_AndNeverAFullSave()
    {
        var storage = new SharedStorage([new Todo(1, "a"), new Todo(2, "b"), new Todo(3, "c")]);
        using var root = Build(storage);
        using var scope = root.CreateScope();
        var (table, cache) = Open(scope);
        using var _ = cache;

        await table.Update(2, t => t with { Done = true }).IsPersisted;
        await table.Delete(3).IsPersisted;
        await table.Batch(b =>
        {
            b.Insert(new Todo(4, "d"));
            b.Update(1, t => t with { Title = "A" });
        }).IsPersisted;

        var tab = storage.Tabs.Single();
        Assert.Equal(0, tab.FullSaves);
        Assert.Equal(
            ["+2", "-3", "+4 +1"],
            tab.Applies.Select(a => string.Join(' ', a.Upserts.Select(r => "+" + r.Id).Concat(a.Deletes.Select(k => "-" + k)))));
        Assert.Equal(["A", "b", "d"], storage.Rows.Values.OrderBy(r => r.Id).Select(r => r.Title));
    }

    [Fact]
    public async Task IncrementalStore_FailedApply_RollsBackAndStoresNothing()
    {
        var storage = new SharedStorage([new Todo(1, "a")]);
        using var root = Build(storage);
        using var scope = root.CreateScope();
        var (table, cache) = Open(scope);
        using var _ = cache;
        await WaitUntil(() => cache.Count == 1);

        storage.FailNextApply = true;
        var tx = table.Update(1, t => t with { Title = "lost" });
        await Assert.ThrowsAsync<IOException>(() => tx.IsPersisted);

        Assert.Equal("a", cache.Lookup(1).Value.Title);
        Assert.Equal("a", storage.Rows[1].Title);
    }

    [Fact]
    public async Task ChangesFromAnotherTab_AppearAsSyncedRows()
    {
        var storage = new SharedStorage([new Todo(1, "a"), new Todo(2, "b")]);
        using var root = Build(storage);
        using var tabA = root.CreateScope();
        using var tabB = root.CreateScope();
        var (a, cacheA) = Open(tabA);
        var (b, cacheB) = Open(tabB);
        using var _ = cacheA;
        using var __ = cacheB;
        await WaitUntil(() => cacheA.Count == 2 && cacheB.Count == 2);

        await a.Insert(new Todo(3, "from A")).IsPersisted;
        await a.Update(1, t => t with { Done = true }).IsPersisted;
        await a.Delete(2).IsPersisted;
        await storage.Settled();
        // The other tab applies the batch on its scope gate, after the store notification returns.
        await WaitUntil(() => cacheB.Count == 2 && cacheB.Lookup(1).Value.Done && cacheB.Lookup(3).Value.Title == "from A");

        Assert.Equal([1, 3], cacheB.Keys.Order());
        Assert.True(cacheB.Lookup(1).Value.Done);
        Assert.Equal("from A", cacheB.Lookup(3).Value.Title);
        Assert.Equal(0, ((ILiveStatus)b).PendingCount);

        // B's own write starts from A's row, and A sees it in turn.
        await b.Update(1, t => t with { Title = "B" }).IsPersisted;
        await storage.Settled();
        await WaitUntil(() => cacheA.Lookup(1).Value.Title == "B");
        Assert.Equal(new Todo(1, "B", true), cacheA.Lookup(1).Value);
        Assert.Equal(new Todo(1, "B", true), storage.Rows[1]);
    }

    [Fact]
    public async Task CompleteRead_DeletesRowsTheStoreNoLongerHas_AndSkipsUnchangedRows()
    {
        var storage = new SharedStorage([new Todo(1, "a"), new Todo(2, "b")]);
        using var root = Build(storage, complete: true);
        using var tabA = root.CreateScope();
        using var tabB = root.CreateScope();
        var (a, cacheA) = Open(tabA);
        var (_, cacheB) = Open(tabB);
        using var _ = cacheA;
        using var __ = cacheB;
        await WaitUntil(() => cacheA.Count == 2 && cacheB.Count == 2);
        var changeSets = new List<IChangeSet<Todo, int>>();
        using var sub = cacheB.Connect().Skip(1).Subscribe(changeSets.Add);

        await a.Delete(2).IsPersisted;
        await storage.Settled();
        await WaitUntil(() => cacheB.Count == 1);

        Assert.Equal([1], cacheB.Keys);
        var change = Assert.Single(Assert.Single(changeSets));
        Assert.Equal(ChangeReason.Remove, change.Reason);
    }

    [Fact]
    public async Task ARemoteChange_WaitsForAnInFlightWrite_AndThePendingChangeStaysOnTop()
    {
        var storage = new SharedStorage([new Todo(1, "a"), new Todo(2, "b")]);
        using var root = Build(storage);
        using var tabA = root.CreateScope();
        using var tabB = root.CreateScope();
        var (a, cacheA) = Open(tabA);
        var (b, cacheB) = Open(tabB);
        using var _ = cacheA;
        using var __ = cacheB;
        await WaitUntil(() => cacheA.Count == 2 && cacheB.Count == 2);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.Tabs[1].HoldNextApply = gate.Task;
        var pending = b.Update(1, t => t with { Title = "B pending" });

        await a.Update(1, t => t with { Done = true }).IsPersisted;
        await a.Update(2, t => t with { Title = "A" }).IsPersisted;
        await Task.Delay(50);

        // B still shows its own pending title over the synced row; A's change to row 2 waits for B's write.
        Assert.Equal("B pending", cacheB.Lookup(1).Value.Title);
        Assert.Equal("b", cacheB.Lookup(2).Value.Title);

        gate.SetResult();
        await pending.IsPersisted;
        await storage.Settled();
        await WaitUntil(() => cacheB.Lookup(2).Value.Title == "A" && cacheA.Lookup(1).Value.Title == "B pending");
        Assert.Equal("A", cacheB.Lookup(2).Value.Title);
        Assert.Equal(0, ((ILiveStatus)b).PendingCount);

        // Row-level last writer wins: B's write was computed before A's reached it.
        Assert.Equal(new Todo(1, "B pending"), storage.Rows[1]);
        Assert.Equal(new Todo(1, "B pending"), cacheA.Lookup(1).Value);
    }

    [Fact]
    public async Task DisposingTheScope_StopsWatching()
    {
        var storage = new SharedStorage([]);
        using var root = Build(storage);
        var scope = root.CreateScope();
        var (_, cache) = Open(scope);
        await WaitUntil(() => storage.Tabs.Count == 1 && storage.Tabs[0].IsWatching);
        cache.Dispose();

        scope.Dispose();
        Assert.False(storage.Tabs[0].IsWatching);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(5);
        }
    }

    /// <summary>One storage area shared by several tabs (scopes): a write in one tab is reported to the others.</summary>
    private sealed class SharedStorage(IEnumerable<Todo> rows)
    {
        private readonly Lock _gate = new();
        private readonly List<Task> _notifications = [];

        public Dictionary<int, Todo> Rows { get; } = rows.ToDictionary(r => r.Id);

        public List<Tab> Tabs { get; } = [];

        public bool FailNextApply { get; set; }

        public Tab OpenTab(bool complete)
        {
            var tab = new Tab(this, complete);
            lock (_gate)
            {
                Tabs.Add(tab);
            }

            return tab;
        }

        public async Task Settled()
        {
            while (true)
            {
                Task[] pending;
                lock (_gate)
                {
                    pending = [.. _notifications];
                    _notifications.Clear();
                }

                if (pending.Length == 0)
                {
                    return;
                }

                await Task.WhenAll(pending);
            }
        }

        public void Notify(Tab writer, IReadOnlyCollection<int> keys)
        {
            lock (_gate)
            {
                foreach (var tab in Tabs)
                {
                    if (tab != writer && tab.Changed is { } changed)
                    {
                        _notifications.Add(changed(tab.Reader(keys)));
                    }
                }
            }
        }

        public Todo[] Snapshot()
        {
            lock (_gate)
            {
                return [.. Rows.Values];
            }
        }
    }

    private sealed class Tab(SharedStorage storage, bool complete) : IIncrementalLocalStore<Todo, int>, IWatchableLocalStore<Todo, int>
    {
        public Func<LocalStoreChangeReader<Todo, int>, Task>? Changed { get; private set; }

        public bool IsWatching => Changed is not null;

        public int FullSaves { get; private set; }

        public List<(Todo[] Upserts, int[] Deletes)> Applies { get; } = [];

        public Task? HoldNextApply { get; set; }

        public ValueTask<IReadOnlyList<Todo>> LoadAsync(CancellationToken cancellationToken) => new(storage.Snapshot());

        public ValueTask SaveAsync(IReadOnlyCollection<Todo> rows, CancellationToken cancellationToken)
        {
            FullSaves++;
            return ValueTask.CompletedTask;
        }

        public async ValueTask ApplyAsync(IReadOnlyCollection<Todo> upserts, IReadOnlyCollection<int> deletes, CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (HoldNextApply is { } hold)
            {
                HoldNextApply = null;
                await hold;
            }

            if (storage.FailNextApply)
            {
                storage.FailNextApply = false;
                throw new IOException("quota");
            }

            Applies.Add(([.. upserts], [.. deletes]));
            foreach (var row in upserts)
            {
                storage.Rows[row.Id] = row;
            }

            foreach (var key in deletes)
            {
                storage.Rows.Remove(key);
            }

            storage.Notify(this, [.. upserts.Select(r => r.Id), .. deletes]);
        }

        public IDisposable Watch(Func<LocalStoreChangeReader<Todo, int>, Task> changed)
        {
            Changed = changed;
            return new Unwatch(this);
        }

        public LocalStoreChangeReader<Todo, int> Reader(IReadOnlyCollection<int> keys) => _ =>
        {
            if (complete)
            {
                return new(new LocalStoreChanges<Todo, int>(storage.Snapshot(), isComplete: true));
            }

            var rows = storage.Snapshot().Where(r => keys.Contains(r.Id)).ToArray();
            var deleted = keys.Where(k => !rows.Any(r => r.Id == k)).ToArray();
            return new(new LocalStoreChanges<Todo, int>(rows, deleted));
        };

        private sealed class Unwatch(Tab tab) : IDisposable
        {
            public void Dispose() => tab.Changed = null;
        }
    }
}
