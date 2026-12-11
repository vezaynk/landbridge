using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class VisibilityTests
{
    [Fact]
    public void InvisibleRow_BehavesAsMissingKey_AndNeverReachesHandler()
    {
        var handled = 0;
        using var host = Host.Create(t => t
            .VisibleWhen((context, row) => !row.Secret || context.User.HasClaim("admin", "1"))
            .OnInsert(_ => { handled++; return Task.CompletedTask; })
            .OnUpdate(_ => { handled++; return Task.CompletedTask; })
            .OnDelete(_ => { handled++; return Task.CompletedTask; }),
            manualIdentity: true);
        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        host.Todos.Default.Reset([new Todo(1, "Public"), new Todo(2, "Hidden", Secret: true)]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        Assert.Equal([1], rows.Items.Keys);
        Assert.False(scope.Todos.Lookup(2).HasValue);
        Assert.Throws<KeyNotFoundException>(() => scope.Todos.Update(2, t => t with { Title = "x" }));
        Assert.Throws<KeyNotFoundException>(() => scope.Todos.Delete(2));
        Assert.Throws<KeyNotFoundException>(() => scope.Todos.Insert(new Todo(3, "Sneaky", Secret: true)));
        Assert.Equal(0, handled);
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal([1], rows.Items.Keys);

        // Same source, new claims: visibility is re-evaluated as one diff.
        rows.Clear();
        scope.Identity.Set(TestIdentity.Principal("alice", admin: true));
        Assert.Equal([1, 2], rows.Items.Keys.Order());
        Assert.Single(rows.ChangeSets);
    }

    [Fact]
    public void BeforeFirstPrincipal_TableIsEmptyAndNotSynced()
    {
        using var host = Host.Create(t => t.VisibleWhen((_, _) => true), manualIdentity: true);
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        Assert.Empty(rows.Items);
        Assert.False(scope.Todos.IsSynced);

        scope.Identity.Set(TestIdentity.Principal("alice"));
        Assert.Equal([1], rows.Items.Keys);
        Assert.True(scope.Todos.IsSynced);
    }
}

public sealed class IdentityTests
{
    [Fact]
    public void TokenRefresh_EqualSource_ChangesNothing()
    {
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => gate.Task), userDependent: true, manualIdentity: true);
        using var scope = host.CreateScope();
        host.Todos["alice"].Reset([new Todo(1, "A")]);
        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        var tx = scope.Todos.Update(1, t => t with { Done = true });
        rows.Clear();
        var creates = host.Todos.Creates.Count;

        scope.Identity.Set(TestIdentity.Principal("alice"));

        Assert.Equal(0, rows.Changes);
        Assert.Equal(creates, host.Todos.Creates.Count);
        Assert.Equal(LiveTransactionState.Persisting, tx.State);
        Assert.Equal(1, host.RefCount("alice"));
    }

    [Fact]
    public async Task DifferentSource_SwitchesWithoutEmptyFlash_AndFailsPending()
    {
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => gate.Task), userDependent: true, manualIdentity: true);
        using var scope = host.CreateScope();
        host.Todos["alice"].Reset([new Todo(1, "Shared"), new Todo(2, "Alice only")]);
        host.Todos["bob"].Reset([new Todo(1, "Shared"), new Todo(3, "Bob only")]);
        scope.Identity.Set(TestIdentity.Principal("alice"));
        var synced = new List<bool>();
        using var status = scope.Todos.IsSyncedChanged.Subscribe(synced.Add);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect(), items => Assert.NotEmpty(items));
        var tx = scope.Todos.Update(1, t => t with { Title = "Optimistic" });
        rows.Clear();

        scope.Identity.Set(TestIdentity.Principal("bob"));

        await Assert.ThrowsAsync<LiveContextChangedException>(() => tx.IsPersisted);
        Assert.Equal(LiveTransactionState.Failed, tx.State);
        Assert.Equal([1, 3], rows.Items.Keys.Order());
        Assert.Equal(new Todo(1, "Shared"), rows.Items[1]);
        // Two edits, never empty: the dropped overlay first (before the new source attaches, so the failed transaction
        // is never shown), then the switch as one diff.
        Assert.Equal(2, rows.ChangeSets.Count);
        Assert.Equal(1, rows.ChangeSets[0].Updates);
        Assert.Equal(1, rows.ChangeSets[1].Removes);
        Assert.Equal(1, rows.ChangeSets[1].Adds);
        Assert.Equal(0, rows.ChangeSets[1].Updates);
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal([true, false, true], synced);

        // The old source was released; the new one is held.
        Assert.Equal(0, host.RefCount("alice"));
        Assert.Equal(0, host.Todos["alice"].SubscriberCount);
        Assert.Equal(1, host.RefCount("bob"));

        // The orphaned handler finishing later changes nothing.
        gate.SetResult();
        await Task.Delay(20);
        Assert.Equal(new Todo(1, "Shared"), rows.Items[1]);
    }

    [Fact]
    public async Task WorkspaceChange_SwitchesWithoutEmptyFlash_AndFailsPending()
    {
        var gate = new TaskCompletionSource();
        using var workspace = new ReactiveVar<string>("alpha");
        var workspaceKey = new LiveContextKey<string>("workspace");
        using var host = Host.Create(
            t => t.OnUpdate(_ => gate.Task),
            manualIdentity: true,
            keyForRequest: request => request.Context.Get(workspaceKey) ?? "none",
            contexts: set => set.WithContext(workspaceKey, workspace));
        using var scope = host.CreateScope();
        host.Todos["alpha"].Reset([new Todo(1, "Shared"), new Todo(2, "Alpha only")]);
        host.Todos["beta"].Reset([new Todo(1, "Shared"), new Todo(3, "Beta only")]);
        scope.Identity.Set(TestIdentity.Principal("alice"));
        var synced = new List<bool>();
        using var status = scope.Todos.IsSyncedChanged.Subscribe(synced.Add);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect(), items => Assert.NotEmpty(items));
        var tx = scope.Todos.Update(1, t => t with { Title = "Optimistic" });
        rows.Clear();

        workspace.Value = "beta";

        await Assert.ThrowsAsync<LiveContextChangedException>(() => tx.IsPersisted);
        Assert.Equal(LiveTransactionState.Failed, tx.State);
        Assert.Equal([1, 3], rows.Items.Keys.Order());
        Assert.Equal(new Todo(1, "Shared"), rows.Items[1]);
        Assert.Equal(2, rows.ChangeSets.Count);
        Assert.Equal(1, rows.ChangeSets[0].Updates);
        Assert.Equal(1, rows.ChangeSets[1].Removes);
        Assert.Equal(1, rows.ChangeSets[1].Adds);
        Assert.Equal(0, rows.ChangeSets[1].Updates);
        Assert.Equal(0, scope.Todos.PendingCount);
        Assert.Equal([true, false, true], synced);
        Assert.Equal(0, host.RefCount("alpha"));
        Assert.Equal(1, host.RefCount("beta"));

        gate.SetResult();
        await Task.Delay(20);
        Assert.Equal(new Todo(1, "Shared"), rows.Items[1]);
    }
}

public sealed class ContextVisibilityTests
{
    [Fact]
    public void VisibleWhen_ReadingAContextValue_RefiltersWithoutANewSource_AndKeepsThePendingTransaction()
    {
        var gate = new TaskCompletionSource();
        using var audience = new ReactiveVar<string>("hide");
        var audienceKey = new LiveContextKey<string>("audience");
        using var host = Host.Create(
            t => t.OnUpdate(_ => gate.Task)
                .VisibleWhen((context, row) => !row.Secret || context.Get(audienceKey) == "show"),
            manualIdentity: true,
            contexts: set => set.WithContext(audienceKey, audience));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "Public"), new Todo(2, "Hidden", Secret: true)]);
        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        Assert.Equal([1], rows.Items.Keys);
        var tx = scope.Todos.Update(1, t => t with { Done = true });
        var creates = host.Todos.Creates.Count;
        rows.Clear();

        audience.Value = "show";

        Assert.Equal([1, 2], rows.Items.Keys.Order());
        Assert.True(rows.Items[1].Done);
        Assert.Single(rows.ChangeSets);
        Assert.Equal(1, rows.ChangeSets[0].Adds);
        Assert.Equal(0, rows.ChangeSets[0].Removes);
        Assert.Equal(creates, host.Todos.Creates.Count);
        Assert.Equal(LiveTransactionState.Persisting, tx.State);
        Assert.Equal(1, scope.Todos.PendingCount);
    }
}

/// <summary>Each table owns its sources; tables on an equal key share only what the source shares (the upstream).</summary>
public sealed class SourceOwnershipTests
{
    [Fact]
    public void EqualKeys_EachTableHasItsOwnSource_OverTheSharedUpstream_WithIndependentOverlays()
    {
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => gate.Task), userDependent: true, manualIdentity: true);
        host.Todos["team"].Reset([new Todo(1, "A")]);
        using var first = host.CreateScope();
        using var second = host.CreateScope();
        first.Identity.Set(TestIdentity.Principal("team"));
        second.Identity.Set(TestIdentity.Principal("team"));
        using var a = new Recorder<Todo, int>(first.Todos.Connect());
        using var b = new Recorder<Todo, int>(second.Todos.Connect());

        Assert.Equal(2, host.RefCount("team"));
        Assert.Equal(2, host.Todos.Creates.Count);

        first.Todos.Update(1, t => t with { Title = "Mine" });
        Assert.Equal("Mine", a.Items[1].Title);
        Assert.Equal("A", b.Items[1].Title);
        Assert.Equal("A", second.Todos.Lookup(1).Value.Title);
    }

    [Fact]
    public void DifferentKeys_NeverSeeEachOther()
    {
        using var host = Host.Create(t => t
            .OnUpdate(_ => new TaskCompletionSource().Task)
            .OnInsert(_ => new TaskCompletionSource().Task), userDependent: true, manualIdentity: true);
        host.Todos["alice"].Reset([new Todo(1, "Alice")]);
        host.Todos["bob"].Reset([new Todo(2, "Bob")]);
        using var first = host.CreateScope();
        using var second = host.CreateScope();
        first.Identity.Set(TestIdentity.Principal("alice"));
        second.Identity.Set(TestIdentity.Principal("bob"));
        using var a = new Recorder<Todo, int>(first.Todos.Connect());
        using var b = new Recorder<Todo, int>(second.Todos.Connect());
        first.Todos.Update(1, t => t with { Title = "Alice!" });
        first.Todos.Insert(new Todo(2, "Alice's 2"));

        Assert.Equal([1, 2], a.Items.Keys.Order());
        Assert.Equal([2], b.Items.Keys);
        Assert.Equal(new Todo(2, "Bob"), b.Items[2]);
        Assert.False(second.Todos.Lookup(1).HasValue);
        Assert.Equal(1, host.RefCount("alice"));
        Assert.Equal(1, host.RefCount("bob"));
    }

    [Fact]
    public void DisposingLastScope_DropsCountAndStopsSource()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var first = host.CreateScope();
        var second = host.CreateScope();
        var a = new Recorder<Todo, int>(first.Todos.Connect());
        var b = new Recorder<Todo, int>(second.Todos.Connect());
        Assert.Equal(2, host.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));

        first.Dispose();
        Assert.Equal(1, host.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));
        Assert.Equal(1, host.Todos.Default.SubscriberCount);

        second.Dispose();
        Assert.Equal(0, host.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));
        Assert.Equal(0, host.Todos.Default.SubscriberCount);
        Assert.Equal(2, host.Todos.Default.DisposeCount); // each table disposed its own source
        a.Dispose();
        b.Dispose();
    }

    [Fact]
    public void UnsubscribingLastSubscriber_ReleasesCollection_AndReacquireRebuilds()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var scope = host.CreateScope();
        var table = scope.Todos;
        Assert.Equal(0, host.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));

        var rows = new Recorder<Todo, int>(table.Connect());
        Assert.Equal(1, host.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));
        rows.Dispose();
        Assert.Equal(0, host.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));
        Assert.Equal(0, host.Todos.Default.SubscriberCount);

        using var again = new Recorder<Todo, int>(table.Connect());
        Assert.Equal([1], again.Items.Keys);
        Assert.Equal(2, host.Todos.Creates.Count);
    }

    [Fact]
    public async Task PendingTransaction_HoldsCollection_UntilItSettles()
    {
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => gate.Task));
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var scope = host.CreateScope();

        var tx = scope.Todos.Update(1, t => t with { Done = true });
        Assert.Equal(1, host.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));
        Assert.True(scope.Todos.Lookup(1).Value.Done);

        gate.SetResult();
        await AsyncAssert.Within(tx.IsPersisted);
        for (var i = 0; i < 100 && host.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey) != 0; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(0, host.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));
    }
}

public sealed class RegistrationTests
{
    private sealed class CaptiveSingleton(ILiveTable<Todo, int> table)
    {
        public ILiveTable<Todo, int> Table { get; } = table;
    }

    [Fact]
    public void SingletonDependingOnLiveTable_FailsScopeValidation()
    {
        var error = Assert.ThrowsAny<Exception>(() =>
        {
            using var host = Host.Create(services: s => s.AddSingleton<CaptiveSingleton>());
            host.Root.GetRequiredService<CaptiveSingleton>();
        });
        Assert.Contains("Cannot consume scoped service 'LiveSet.ILiveTable", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Registration_IsIdempotentForCore_AndRejectsDuplicateTables()
    {
        var services = new ServiceCollection();
        services.AddLiveSet();
        services.AddLiveSet();
        Assert.Single(services, d => d.ServiceType == typeof(LiveScope));
        Assert.Single(services, d => d.ServiceType == typeof(ILiveContext));
        Assert.Single(services, d => d.ServiceType == typeof(ILiveUser));
        Assert.Single(services, d => d.ServiceType == typeof(TimeProvider));
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id);
        var builder = services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.InMemory(source));
        Assert.Throws<InvalidOperationException>(() => builder.AddTable<Todo, int>(t => t.Id, t => t.InMemory(source)));
        Assert.Throws<InvalidOperationException>(() => builder.AddTable<Project, int>(p => p.Id, _ => { }));
    }
}

public sealed class CollectionTests
{
    [Fact]
    public void ResetWithUnchangedFreshRows_EmitsNothing()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B")]);
        using var scope = host.CreateScope();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        using var meta = new Recorder<LiveItem<Todo>, int>(scope.Todos.ConnectWithMetadata());
        rows.Clear();
        meta.Clear();

        host.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B")]);

        Assert.Equal(0, rows.Changes);
        Assert.Equal(0, meta.Changes);
    }

    [Fact]
    public void Reset_AppliesAsOneDiff_WithNoEmptyIntermediateState()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B"), new Todo(3, "C")]);
        using var scope = host.CreateScope();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect(), items => Assert.NotEmpty(items));
        rows.Clear();

        host.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B2"), new Todo(4, "D")]);

        var changes = Assert.Single(rows.ChangeSets);
        Assert.Equal(1, changes.Adds);
        Assert.Equal(1, changes.Updates);
        Assert.Equal(1, changes.Removes);
        Assert.Equal([1, 2, 4], rows.Items.Keys.Order());
    }

    [Fact]
    public void EmptyTable_BecomingSynced_Notifies()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        var tableStatus = new List<bool>();
        using var a = scope.Todos.IsSyncedChanged.Subscribe(tableStatus.Add);

        host.Todos.Default.SetSynced();
        host.Todos.Default.SetSynced();

        Assert.Equal([false, true], tableStatus);
        Assert.True(scope.Todos.IsSynced);
    }

    [Fact]
    public void BecomingSynced_IsPublishedAfterTheRows()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        var rowsWhenSynced = new List<int>();
        using var status = scope.Todos.IsSyncedChanged.Subscribe(synced =>
        {
            if (synced)
            {
                rowsWhenSynced.Add(rows.Items.Count);
            }
        });

        host.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B")]);

        Assert.Equal([2], rowsWhenSynced);
    }

    [Fact]
    public void SourceError_SurfacesAsError()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        var errors = new List<Exception?>();
        using var subscription = scope.Todos.ErrorChanged.Subscribe(errors.Add);
        var boom = new InvalidOperationException("boom");

        host.Todos.Default.Fail(boom);

        Assert.Equal([null, boom], errors);
        Assert.Same(boom, scope.Todos.Error);
    }

    [Fact]
    public void CustomComparer_GovernsResetsAndDistinctRecords()
    {
        using var host = Host.Create(t => t.Comparer(new TitleOnlyComparer()));
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var scope = host.CreateScope();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        rows.Clear();

        host.Todos.Default.Reset([new Todo(1, "A", Value: 9)]);
        host.Todos.Default.Upsert(new Todo(1, "A", Value: 10));
        Assert.Equal(0, rows.Changes);

        host.Todos.Default.Upsert(new Todo(1, "B"));
        Assert.Equal(1, rows.Changes);
    }

    private sealed class TitleOnlyComparer : IEqualityComparer<Todo>
    {
        public bool Equals(Todo? x, Todo? y) => x?.Id == y?.Id && x?.Title == y?.Title;

        public int GetHashCode(Todo obj) => HashCode.Combine(obj.Id, obj.Title);
    }
}

public sealed class SeedingTests
{
    [Fact]
    public void TrySeed_MatchingKey_ShowsRowsBeforeSync()
    {
        using var host = Host.Create(userDependent: true, manualIdentity: true);
        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        var seeding = scope.Services.GetRequiredService<ILiveTableSeeding<Todo>>();
        Assert.Same(scope.Todos, seeding);

        // The in-memory source delivers its first reset synchronously, so the seed is replaced (by a diff) at once;
        // TableStartsFromSeed covers the seeded state itself.
        host.Todos["alice"].Reset([new Todo(1, "Server")], isSynced: false);
        var seed = new LiveSeed<Todo>("alice", "token", [new LiveSeedRow<Todo>("1", new Todo(1, "Server")), new LiveSeedRow<Todo>("2", new Todo(2, "Stale"))]);
        Assert.True(seeding.TrySeed(seed));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        Assert.Equal([1], rows.Items.Keys);
        Assert.False(scope.Todos.IsSynced);
        Assert.Same(seed, host.Todos.Creates.Single().Seed);
        Assert.False(seeding.TrySeed(seed));
    }

    [Fact]
    public void TableStartsFromSeed_ThenAppliesTheFirstResetAsADiff()
    {
        using var host = Host.Create(userDependent: true, manualIdentity: true);
        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("k"));
        var seeding = scope.Services.GetRequiredService<ILiveTableSeeding<Todo>>();

        // The in-memory source sends its current rows when subscribed; they match the seed, so nothing changes.
        host.Todos["k"].Reset([new Todo(1, "Seeded")], isSynced: false);
        Assert.True(seeding.TrySeed(new LiveSeed<Todo>("k", null, [new LiveSeedRow<Todo>("1", new Todo(1, "Seeded"))])));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        Assert.Equal(new Todo(1, "Seeded"), rows.Items[1]);
        Assert.False(scope.Todos.IsSynced);

        rows.Clear();
        host.Todos["k"].Reset([new Todo(1, "Seeded"), new Todo(2, "New")]);
        var changes = Assert.Single(rows.ChangeSets);
        Assert.Equal(1, changes.Adds);
        Assert.Equal(0, changes.Updates);
        Assert.True(scope.Todos.IsSynced);
    }

    // Cursor (PR #431): a seeded table reports IsSynced only once its own source catches up (§8.3), even when the source
    // publishes nothing until then (Electric resumes a seeded shape without replaying it).
    [Fact]
    public void ASeededTable_OverASourceThatHasNotPublished_IsNotSynced()
    {
        var batches = new System.Reactive.Subjects.Subject<SyncBatch<Todo, int>>();
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Source(_ => new SilentFactory(batches)));
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        Assert.True(((ILiveTableSeeding<Todo>)table).TrySeed(new LiveSeed<Todo>("silent", "token", [new LiveSeedRow<Todo>("1", new Todo(1, "Seeded"))])));
        using var rows = new Recorder<Todo, int>(table.Connect());

        Assert.Equal(new Todo(1, "Seeded"), rows.Items[1]);
        Assert.False(table.IsSynced);

        batches.OnNext(new SyncBatch<Todo, int>([new Todo(1, "Seeded")], [], IsReset: true, IsSynced: true));
        Assert.True(table.IsSynced);
    }

    private sealed class SilentFactory(IObservable<SyncBatch<Todo, int>> batches) : ILiveSourceFactory<Todo, int>, ILiveSync<Todo, int>
    {
        public bool IsRequestDependent => false;

        public IObservable<SyncBatch<Todo, int>> Batches => batches;

        public LiveSourceRef Resolve(LiveSourceRequest request) => new("silent");

        public LiveSource<Todo, int> Create(LiveSourceRef source, LiveSeed<Todo>? seed) => new(this);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void TrySeed_MismatchedKey_IsIgnored_AnotherScopesTableDoesNotMatter()
    {
        using var host = Host.Create(userDependent: true, manualIdentity: true);
        using var other = host.CreateScope();
        other.Identity.Set(TestIdentity.Principal("alice"));
        using var held = new Recorder<Todo, int>(other.Todos.Connect());

        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        var seeding = scope.Services.GetRequiredService<ILiveTableSeeding<Todo>>();
        Assert.False(seeding.TrySeed(new LiveSeed<Todo>("bob", null, [])));
        Assert.True(seeding.TrySeed(new LiveSeed<Todo>("alice", null, [])));
    }

    [Fact]
    public void CreateSeed_FillsSourceKey_AndWithVisibleWhenDropsHiddenRowsAndToken()
    {
        using var plain = Host.Create();
        plain.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B", Secret: true)]);
        using (var scope = plain.CreateScope())
        {
            var seed = scope.Services.GetRequiredService<ILiveTableSeeding<Todo>>().CreateSeed();
            Assert.NotNull(seed);
            Assert.Equal(InMemoryLiveSource<Todo, int>.DefaultKey, seed.SourceKey);
            Assert.Equal("in-memory", seed.ResumeToken);
            Assert.Equal(2, seed.Rows.Count);
        }

        using var filtered = Host.Create(t => t.VisibleWhen((_, row) => !row.Secret));
        filtered.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B", Secret: true)]);
        using (var scope = filtered.CreateScope())
        {
            var seed = scope.Services.GetRequiredService<ILiveTableSeeding<Todo>>().CreateSeed();
            Assert.NotNull(seed);
            Assert.Null(seed.ResumeToken);
            Assert.Equal([1], seed.Rows.Select(r => r.Row.Id));
        }

        using var notSynced = Host.Create();
        using (var scope = notSynced.CreateScope())
        {
            Assert.Null(scope.Services.GetRequiredService<ILiveTableSeeding<Todo>>().CreateSeed());
        }
    }
}
