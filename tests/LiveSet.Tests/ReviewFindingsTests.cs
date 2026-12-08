using System.Security.Claims;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>
/// Repros for review findings. Each comment names the finding; the tests must keep passing.
/// </summary>
public sealed class ReviewFindingsTests
{
    // FINDING 1 (security, spec §4.4): when the shape factory throws for the new principal (sign-out with a factory that
    // reads a claim, e.g. user.GetUserId()), LiveTable.OnUser only sets Error and keeps the previous source and rows, so
    // the signed-out (or next) principal keeps seeing the previous user's rows.
    [Fact]
    public void ShapeFactoryThrowingOnNewPrincipal_MustNotKeepPreviousUsersRows()
    {
        using var rig = Rig.Create(user => user.Identity?.IsAuthenticated == true
            ? user.Identity.Name!
            : throw new InvalidOperationException("no user id claim"));
        rig.Source["alice"].Reset([new Todo(1, "alice's secret")]);
        using var scope = rig.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        Assert.Equal([1], rows.Items.Keys);

        scope.Identity.Set(new ClaimsPrincipal(new ClaimsIdentity())); // sign-out

        Assert.False(scope.Todos.Lookup(1).HasValue, "previous user's row still visible through Lookup after sign-out");
        Assert.Empty(rows.Items);
    }

    // FINDING 2 (security, spec §4.4): when acquiring the new identity's collection throws (source factory Create
    // fails), UpdateAttachment rethrows but leaves _attachment on the previous identity's collection: the new principal
    // keeps reading the previous user's rows.
    [Fact]
    public void AttachFailureOnIdentitySwitch_MustNotKeepPreviousUsersRows()
    {
        using var rig = Rig.Create(user => user.Identity!.Name!, onCreate: key =>
        {
            if (key == "bob")
            {
                throw new InvalidOperationException("transient connect failure");
            }
        });
        rig.Source["alice"].Reset([new Todo(1, "alice's secret")]);
        using var scope = rig.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        _ = Record.Exception(() => scope.Identity.Set(TestIdentity.Principal("bob")));

        Assert.False(scope.Todos.Lookup(1).HasValue, "bob reads alice's row");
        Assert.Empty(rows.Items);
    }

    // FINDING 3 (exception isolation, spec §4.1 shared truth): a throwing downstream subscriber in ONE scope propagates
    // out of LiveTable.OnDelta into the shared LiveCollection's SourceCache delivery, so scopes subscribed after it never
    // receive the delta (their mirrors are permanently stale), and the collection's IsSynced update is skipped.
    [Fact]
    public void ThrowingSubscriberInOneScope_MustNotStarveOtherScopes()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var bad = host.CreateScope();
        using var good = host.CreateScope();
        using var badSub = bad.Todos.Connect().Subscribe(changes =>
        {
            if (changes.Any(c => c.Current.Title == "boom"))
            {
                throw new InvalidOperationException("bug in one component");
            }
        });
        using var rows = new Recorder<Todo, int>(good.Todos.Connect());

        _ = Record.Exception(() => host.Todos.Default.Upsert(new Todo(2, "boom")));
        host.Todos.Default.Upsert(new Todo(3, "after"));

        Assert.True(good.Todos.Lookup(2).HasValue, "other scope missed the delta");
        Assert.Equal([1, 2, 3], rows.Items.Keys.Order());
    }

    // FINDING 3b: same root cause with a pending update lambda (user code replayed on every synced change, spec §6.3)
    // that throws on an upstream row it didn't anticipate: another scope sharing the collection misses the change.
    [Fact]
    public void ThrowingUpdateLambdaInOneScope_MustNotStarveOtherScopes()
    {
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => gate.Task));
        host.Todos.Default.Reset([new Todo(1, "a")]);
        using var bad = host.CreateScope();
        using var good = host.CreateScope();
        using var badRows = new Recorder<Todo, int>(bad.Todos.Connect());
        using var goodRows = new Recorder<Todo, int>(good.Todos.Connect());
        bad.Todos.Update(1, t => t with { Title = t.Title.ToUpperInvariant() });

        _ = Record.Exception(() => host.Todos.Default.Upsert(new Todo(1, null!, Done: true)));

        Assert.True(goodRows.Items[1].Done, "other scope missed the synced change");
        gate.SetResult();
    }

    // FINDING 4 (leak, spec §4.1/§8.2): disposing a table while another thread is attaching it (identity resolution or a
    // Hold on a background thread) makes the attaching thread call StatusValue.Set on disposed status values
    // (ObjectDisposedException). The switch stays Running and the new lease is never released: the pooled
    // collection is pinned for the life of the process.
    [Fact]
    public async Task DisposeDuringAttach_MustReleaseThePoolReference()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var rig = Rig.Create(keyForUser: null, onCreate: _ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        });
        rig.Source.Default.Reset([new Todo(1, "A")]);
        var scope = rig.CreateScope(manualIdentity: false);
        var table = scope.Todos;

        var attaching = Task.Run(() =>
        {
            try
            {
                using var sub = table.Connect().Subscribe(_ => { });
            }
            catch (Exception)
            {
                // Whatever the attaching thread sees, the reference must not leak.
            }
        });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        scope.Dispose();
        release.Set();
        await AsyncAssert.Settled(attaching);

        Assert.Equal(0, rig.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));
    }

    // FINDING 5 (status, spec §6.1): a collection status change that lands after UpdateAttachment has copied the new
    // collection's status (2nd lock) but before it returns the switch to Idle (3rd lock, after previous.Dispose()) is
    // dropped by OnCollectionStatus (it ignores changes while a switch is running). The table then reports IsSynced
    // false indefinitely although its collection is synced. Here the change is raised while the old source is disposed.
    [Fact]
    public void StatusChangeWhileOldCollectionIsReleased_MustNotBeLost()
    {
        InMemoryLiveSync<Todo, int>? bob = null;
        using var rig = Rig.Create(user => user.Identity!.Name!, onDispose: key =>
        {
            if (key == "alice")
            {
                bob!.SetSynced(true); // e.g. Electric's up-to-date arriving on another thread during the switch
            }
        });
        bob = rig.Source["bob"];
        rig.Source["alice"].Reset([new Todo(1, "A")]);
        bob.Reset([new Todo(2, "B")], isSynced: false);
        using var scope = rig.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        Assert.True(scope.Todos.IsSynced);

        scope.Identity.Set(TestIdentity.Principal("bob"));

        Assert.True(rig.Source["bob"].IsSynced);
        Assert.True(scope.Todos.IsSynced, "table missed its collection's IsSynced change");
    }

    // FINDING 6 (availability, spec §4.1/§6.1): a pooled collection whose source fails stays in the pool, errored and
    // unsubscribed, for as long as any scope references it. It never resubscribes, so every NEW scope gets a dead
    // collection even after the source has recovered (the Electric client evicts errored streams "so the next use
    // retries", but the pool never asks). For a fixed shape on Blazor Server that is until every circuit is gone.
    [Fact]
    public void FailedCollection_MustRecoverForNewScopes_AfterTheSourceRecovers()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var first = host.CreateScope();
        using var firstRows = new Recorder<Todo, int>(first.Todos.Connect());
        host.Todos.Default.Fail(new InvalidOperationException("electric 500 after retries"));
        Assert.NotNull(first.Todos.Error);

        host.Todos.Default.Recover();
        using var second = host.CreateScope();
        using var secondRows = new Recorder<Todo, int>(second.Todos.Connect());
        host.Todos.Default.Upsert(new Todo(2, "B"));

        Assert.Null(second.Todos.Error);
        Assert.True(second.Todos.Lookup(2).HasValue, "new scope is stuck on the dead pooled collection");
    }

    // FINDING 7 (leak): Hold() increments _holders before UpdateAttachment; when attaching throws (source Create fails)
    // the hold is never returned, so _holders stays > 0 and the table keeps its collection referenced after every
    // subscriber is gone (until the scope is disposed).
    [Fact]
    public void FailedHold_MustNotPinTheCollection()
    {
        var fail = true;
        using var rig = Rig.Create(keyForUser: null, onCreate: _ =>
        {
            if (fail)
            {
                throw new InvalidOperationException("transient");
            }
        });
        rig.Source.Default.Reset([new Todo(1, "A")]);
        using var scope = rig.CreateScope(manualIdentity: false);
        _ = Record.Exception(() => scope.Todos.Lookup(1));
        fail = false;

        using (new Recorder<Todo, int>(scope.Todos.Connect()))
        {
            Assert.Equal(1, rig.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));
        }

        Assert.Equal(0, rig.RefCount(InMemoryLiveSource<Todo, int>.DefaultKey));
    }

    // FINDING 8 (security, spec §4.4): a mutation that arrives after the principal has changed but before the switch
    // finishes must not apply against the previous user's rows under the new user. It fails so the caller can retry.
    [Fact]
    public async Task MutationDuringIdentitySwitch_MustNotWriteThePreviousUsersRow()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var rig = Rig.Create(
            user => user.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
            },
            configure: t => t.OnUpdate(_ => Task.CompletedTask));
        rig.Source["alice"].Reset([new Todo(1, "alice's secret")]);
        using var scope = rig.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        var switching = Task.Run(() => scope.Identity.Set(TestIdentity.Principal("bob")));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        var error = Record.Exception(() => scope.Todos.Update(1, todo => todo with { Title = "bob wrote this" }));
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal("alice's secret", rows.Items[1].Title);

        release.Set();
        await AsyncAssert.Settled(switching);
        Assert.False(scope.Todos.Lookup(1).HasValue, "bob sees alice's row after the switch");
    }

    // FINDING 9 (availability, spec §4.1/§6.1): source completion (the client evicts or disposes an in-use shape) must
    // mark the table not synced and leave the pool, so a later scope syncs a fresh collection once the source is usable.
    [Fact]
    public async Task CompletedCollection_MustNotStaySynced_AndNewScopesRecover()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var first = host.CreateScope();
        using var firstRows = new Recorder<Todo, int>(first.Todos.Connect());
        Assert.True(first.Todos.IsSynced);

        await host.Todos.Default.DisposeAsync();

        Assert.False(first.Todos.IsSynced, "completed source left the table looking synced");
        Assert.Equal("A", firstRows.Items[1].Title);

        using var second = host.CreateScope();
        using var secondRows = new Recorder<Todo, int>(second.Todos.Connect());
        host.Todos.Default.Upsert(new Todo(2, "B"));

        Assert.True(second.Todos.IsSynced);
        Assert.Equal([1, 2], secondRows.Items.Keys.Order());
        Assert.False(firstRows.Items.ContainsKey(2), "the completed collection kept accepting batches");
    }

    // Review round: disposing the last scope from inside a Connect callback runs during collection delivery.
    // Must return (a non-reentrant lock held across that callback would hang here).
    [Fact]
    public void DisposingTheLastScope_DuringDelivery_DoesNotHang()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var scope = host.CreateScope();
        IDisposable? sub = null;
        sub = scope.Todos.Connect().Subscribe(changes =>
        {
            if (changes.Any(c => c.Current.Title == "drop"))
            {
                sub!.Dispose();
                scope.Dispose();
            }
        });

        host.Todos.Default.Upsert(new Todo(2, "drop"));

        using var next = host.CreateScope();
        using var rows = new Recorder<Todo, int>(next.Todos.Connect());
        host.Todos.Default.Upsert(new Todo(3, "after"));
        Assert.Equal([1, 2, 3], rows.Items.Keys.Order());
    }

    /// <summary>A Todo table over an in-memory source with hooks on create and dispose.</summary>
    // Cursor (PR #392, LiveTable.cs:832): an identity switch failed pending transactions before the caches dropped
    // their overlay, so a continuation could observe a failed transaction that was still shown.
    [Fact]
    public void IdentitySwitch_FailsPendingTransactions_OnlyOnceTheOverlayIsGone()
    {
        var gate = new TaskCompletionSource();
        Host? host = null;
        LiveTransaction? tx = null;
        Recorder<Todo, int>? rows = null;
        var failedWhileShown = false;
        host = Host.Create(
            t => t.OnUpdate(_ => gate.Task).Source(_ => new HookedFactory(host!.Todos, key =>
            {
                if (key == "bob" && tx is { State: LiveTransactionState.Failed } && rows!.Items[1].Title == "Optimistic")
                {
                    failedWhileShown = true;
                }
            }, null)),
            userDependent: true,
            manualIdentity: true);
        using var _ = host;
        using var scope = host.CreateScope();
        host.Todos["alice"].Reset([new Todo(1, "Shared")]);
        host.Todos["bob"].Reset([new Todo(1, "Shared")]);
        scope.Identity.Set(TestIdentity.Principal("alice"));
        rows = new Recorder<Todo, int>(scope.Todos.Connect());
        tx = scope.Todos.Update(1, t => t with { Title = "Optimistic" });

        scope.Identity.Set(TestIdentity.Principal("bob"));

        Assert.False(failedWhileShown);
        Assert.Equal(LiveTransactionState.Failed, tx.State);
        Assert.Equal("Shared", rows.Items[1].Title);
        rows.Dispose();
    }

    // Cursor (PR #392, LiveTable.cs:905): a switch to bob that was overtaken by a switch to carol while bob's collection
    // was being attached installed bob's collection anyway, so carol briefly saw bob's rows.
    [Fact]
    public void IdentitySwitchOvertakenWhileAttaching_NeverShowsTheStaleSource()
    {
        // A plain subject delivers re-entrantly, standing in for a switch on another thread while bob attaches.
        var identity = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        using var rig = Rig.Create(user => user.Identity!.Name!, onCreate: key =>
        {
            if (key == "bob")
            {
                identity.OnNext(TestIdentity.Principal("carol"));
            }
        });
        rig.Source["alice"].Reset([new Todo(1, "alice")]);
        rig.Source["bob"].Reset([new Todo(2, "bob")]);
        rig.Source["carol"].Reset([new Todo(3, "carol")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            new SubjectIdentity(identity),
            scope.ServiceProvider,
            TimeProvider.System);
        identity.OnNext(TestIdentity.Principal("alice"));
        var seen = new HashSet<int>();
        using var rows = new Recorder<Todo, int>(table.Connect(), items => seen.UnionWith(items.Keys));

        identity.OnNext(TestIdentity.Principal("bob"));

        Assert.DoesNotContain(2, seen);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal(0, rig.RefCount("bob"));
        Assert.Equal(1, rig.RefCount("carol"));
    }

    private sealed class SubjectIdentity(IObservable<ClaimsPrincipal> user) : ILiveIdentity
    {
        public IObservable<ClaimsPrincipal> User => user;
    }

    /// <summary>Invokes subscribers directly on the caller thread without serializing OnError behind an in-flight OnNext.</summary>
    private sealed class DirectIdentity : ILiveIdentity, IObservable<ClaimsPrincipal>
    {
        private IObserver<ClaimsPrincipal>? _observer;
        private ClaimsPrincipal? _last;

        public IObservable<ClaimsPrincipal> User => this;

        public IDisposable Subscribe(IObserver<ClaimsPrincipal> observer)
        {
            _observer = observer;
            if (_last is { } last)
            {
                observer.OnNext(last);
            }

            return System.Reactive.Disposables.Disposable.Create(() => _observer = null);
        }

        public void Emit(ClaimsPrincipal user)
        {
            _last = user;
            _observer?.OnNext(user);
        }

        public void Fail(Exception error) => _observer?.OnError(error);
    }

    // Cursor (PR #392, LiveTable.cs:369): a handler failing after the table was disposed never failed the transaction.
    [Fact]
    public async Task HandlerFailingAfterDispose_StillFailsIsPersisted()
    {
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => gate.Task));
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var scope = host.CreateScope();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        var tx = scope.Todos.Update(1, t => t with { Title = "B" });

        scope.Dispose();
        gate.SetException(new InvalidOperationException("server said no"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("server said no", error.Message);
    }

    // Cursor (PR #392, LiveTable.cs:512): an update whose replay over a newer synced row changed the key was skipped
    // silently while staying pending; it now rolls back like a throwing change.
    [Fact]
    public async Task ReplayThatChangesTheKey_RollsBackTheTransaction()
    {
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => gate.Task));
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var scope = host.CreateScope();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        var tx = scope.Todos.Update(1, t => t with { Id = t.Title == "moved" ? 2 : 1, Done = true });
        Assert.True(rows.Items[1].Done);

        host.Todos.Default.Upsert(new Todo(1, "moved"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new Todo(1, "moved"), rows.Items[1]);
        Assert.Equal(0, scope.Todos.PendingCount);
    }

    // Cursor (PR #392, LiveCollection.cs:183, second review): the key selector or comparer failing inside the cache
    // edit leaves rows that can't be trusted. The error sticks (a later clean batch doesn't clear it) and the pool
    // evicts the collection.
    [Fact]
    public void CacheEditThatThrows_FailsTheCollection_AndTheErrorSticks()
    {
        var armed = false;
        var comparer = new ThrowingComparer(() => armed);
        using var host = Host.Create(t => t.Comparer(comparer));
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var lease = host.Pool.Acquire(host.TodoRegistration, new LiveSourceRef(InMemoryLiveSource<Todo, int>.DefaultKey));
        var collection = lease.Collection;
        Assert.True(collection.IsSynced);

        armed = true;
        var escaped = Record.Exception(() => host.Todos.Default.Upsert(new Todo(1, "B")));
        armed = false;
        host.Todos.Default.Upsert(new Todo(2, "C"));

        Assert.Null(escaped);
        Assert.False(collection.IsSynced);
        Assert.Equal("comparer bug", Assert.IsType<InvalidOperationException>(collection.Error).Message);
        // Lookups keep reading the failed collection while it is held; the next acquire starts a fresh one.
        var source = new LiveSourceRef(InMemoryLiveSource<Todo, int>.DefaultKey);
        Assert.Same(collection, host.Pool.Find(host.TodoRegistration, source));
        using var fresh = host.Pool.Acquire(host.TodoRegistration, source);
        Assert.NotSame(collection, fresh.Collection);
    }

    // Cursor (PR #392, LiveTableRegistration.cs:76): a throwing ILiveCollection subscriber registered before a table
    // threw back into the shared cache, so the table's mirror missed the row.
    [Fact]
    public void ThrowingSingletonSubscriber_DoesNotStarveATableSubscribedAfterIt()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var collection = host.Root.GetRequiredService<ILiveCollection<Todo, int>>();
        var armed = false;
        using var throwing = collection.Connect().Subscribe(_ =>
        {
            if (armed)
            {
                throw new InvalidOperationException("subscriber bug");
            }
        });
        using var throwingStatus = collection.IsSyncedChanged.Subscribe(_ =>
        {
            if (armed)
            {
                throw new InvalidOperationException("status subscriber bug");
            }
        });
        using var scope = host.CreateScope();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        armed = true;
        var escaped = Record.Exception(() =>
        {
            host.Todos.Default.Upsert(new Todo(2, "B"));
            host.Todos.Default.SetSynced(false);
        });

        Assert.Null(escaped);
        Assert.Equal([1, 2], rows.Items.Keys.Order());
        Assert.Null(collection.Error);
    }

    // Cursor (PR #392, LiveTable.cs:358): a handler finishing while the new identity's collection was being created
    // completed a transaction the switch had already dropped.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerFinishingDuringTheIdentitySwitch_LeavesTheTransactionFailed(bool handlerFaults)
    {
        var gate = new TaskCompletionSource();
        Host? host = null;
        Recorder<Todo, int>? rows = null;
        string? shownWhenFinished = null;
        host = Host.Create(
            t => t.OnUpdate(_ => gate.Task).Source(_ => new HookedFactory(host!.Todos, key =>
            {
                if (key == "bob")
                {
                    shownWhenFinished = rows!.Items[1].Title;
                    if (handlerFaults)
                    {
                        gate.SetException(new InvalidOperationException("server said no"));
                    }
                    else
                    {
                        gate.SetResult();
                    }
                }
            }, null)),
            userDependent: true,
            manualIdentity: true);
        using var _ = host;
        using var scope = host.CreateScope();
        host.Todos["alice"].Reset([new Todo(1, "Shared")]);
        host.Todos["bob"].Reset([new Todo(1, "Shared")]);
        scope.Identity.Set(TestIdentity.Principal("alice"));
        rows = new Recorder<Todo, int>(scope.Todos.Connect());
        var tx = scope.Todos.Update(1, t => t with { Title = "Optimistic" });

        scope.Identity.Set(TestIdentity.Principal("bob"));

        await Assert.ThrowsAsync<LiveIdentityChangedException>(() => tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Shared", shownWhenFinished);
        rows.Dispose();
    }

    // Cursor (PR #392, LiveTable.cs:887): dropping the overlay before attaching re-evaluated VisibleWhen for the new
    // user against the previous source, publishing an empty view while the new source attached.
    [Fact]
    public void IdentitySwitchWithVisibleWhen_NeverShowsAnEmptyView()
    {
        var gate = new TaskCompletionSource();
        using var host = Host.Create(
            t => t.OnUpdate(_ => gate.Task).VisibleWhen((user, row) => row.Title.StartsWith(user.Identity!.Name!, StringComparison.Ordinal)),
            userDependent: true,
            manualIdentity: true);
        using var scope = host.CreateScope();
        host.Todos["alice"].Reset([new Todo(1, "alice"), new Todo(2, "alice two")]);
        host.Todos["bob"].Reset([new Todo(1, "bob")]);
        scope.Identity.Set(TestIdentity.Principal("alice"));
        var sawEmpty = false;
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect(), items => sawEmpty |= items.Count == 0);
        var tx = scope.Todos.Update(2, t => t with { Done = true });

        scope.Identity.Set(TestIdentity.Principal("bob"));

        Assert.False(sawEmpty);
        Assert.Equal([1], rows.Items.Keys);
        Assert.Equal("bob", rows.Items[1].Title);
        Assert.Equal(LiveTransactionState.Failed, tx.State);
    }

    // Cursor (PR #392, LiveTable.cs:1047): a delta from the previous source while the new one was still being created
    // was published with the new principal's VisibleWhen, emptying the view until the new collection attached.
    [Fact]
    public async Task DeltaOnThePreviousSourceDuringABlockedSwitch_NeverShowsAnEmptyView()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var rig = Rig.Create(
            u => u.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
            },
            configure: t => t.VisibleWhen((user, row) => row.Title.StartsWith(user.Identity!.Name!, StringComparison.Ordinal)));
        rig.Source["alice"].Reset([new Todo(1, "alice"), new Todo(2, "alice two")]);
        rig.Source["bob"].Reset([new Todo(1, "bob")]);
        using var scope = rig.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        var sawEmpty = false;
        var sawPlanted = false;
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect(), items =>
        {
            sawEmpty |= items.Count == 0;
            sawPlanted |= items.Values.Any(t => t.Title == "bob planted");
        });
        Assert.Equal(2, rows.Items.Count);

        var switching = Task.Run(() => scope.Identity.Set(TestIdentity.Principal("bob")));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        rig.Source["alice"].Upsert(new Todo(1, "alice edited"), new Todo(2, "alice two edited"));
        rig.Source["alice"].Upsert(new Todo(99, "bob planted"));
        Assert.False(sawEmpty);
        Assert.False(sawPlanted);
        Assert.Equal(["alice", "alice two"], rows.Items.Values.Select(t => t.Title).OrderBy(t => t));
        release.Set();
        await switching;

        Assert.False(sawEmpty);
        Assert.False(sawPlanted);
        Assert.Equal("bob", Assert.Single(rows.Items.Values).Title);
    }

    // Cursor (PR #392, LiveTable.cs:1062): suppressing deltas on _switching dropped batches from the newly installed
    // collection while previous.Dispose() was still running outside the lock.
    [Fact]
    public async Task DeltaOnTheNewSourceWhilePreviousIsDisposing_PublishesImmediately()
    {
        using var disposingAlice = new ManualResetEventSlim();
        using var releaseDispose = new ManualResetEventSlim();
        using var rig = Rig.Create(
            u => u.Identity!.Name!,
            onDispose: key =>
            {
                if (key == "alice")
                {
                    disposingAlice.Set();
                    releaseDispose.Wait(TimeSpan.FromSeconds(10));
                }
            });
        rig.Source["alice"].Reset([new Todo(1, "alice")]);
        rig.Source["bob"].Reset([new Todo(1, "bob one")]);
        using var scope = rig.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        Assert.Equal("alice", rows.Items[1].Title);

        var switching = Task.Run(() => scope.Identity.Set(TestIdentity.Principal("bob")));
        Assert.True(disposingAlice.Wait(TimeSpan.FromSeconds(10)));

        // bob is now _attachment, while _switching is still true until alice finishes disposing.
        rig.Source["bob"].Upsert(new Todo(2, "bob two"));
        Assert.True(rows.Items.ContainsKey(2));
        Assert.Equal("bob two", rows.Items[2].Title);

        releaseDispose.Set();
        await switching;
        Assert.Equal([1, 2], rows.Items.Keys.OrderBy(k => k));
    }

    // Cursor (PR #392, LiveTable.cs:979): a thrown Attach for a principal that had already been superseded cleared
    // _attachment, published an empty view, and surfaced the abandoned error while the current principal attached.
    [Fact]
    public async Task ThrownAttachForAnAbandonedPrincipal_KeepsPreviousRowsAndDoesNotSurfaceStaleError()
    {
        using var bobEntered = new ManualResetEventSlim();
        using var bobRelease = new ManualResetEventSlim();
        using var carolEntered = new ManualResetEventSlim();
        using var carolRelease = new ManualResetEventSlim();
        var identity = new DirectIdentity();
        using var rig = Rig.Create(
            u => u.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    bobEntered.Set();
                    bobRelease.Wait(TimeSpan.FromSeconds(10));
                    throw new InvalidOperationException("bob create failed");
                }

                if (key == "carol")
                {
                    carolEntered.Set();
                    carolRelease.Wait(TimeSpan.FromSeconds(10));
                }
            });
        rig.Source["alice"].Reset([new Todo(1, "alice")]);
        rig.Source["carol"].Reset([new Todo(3, "carol")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            identity,
            scope.ServiceProvider,
            TimeProvider.System);
        identity.Emit(TestIdentity.Principal("alice"));
        var sawEmpty = false;
        using var rows = new Recorder<Todo, int>(table.Connect(), items => sawEmpty |= items.Count == 0);
        Assert.Equal("alice", rows.Items[1].Title);

        var switchToBob = Task.Run(() => identity.Emit(TestIdentity.Principal("bob")));
        Assert.True(bobEntered.Wait(TimeSpan.FromSeconds(10)));

        identity.Emit(TestIdentity.Principal("carol"));
        bobRelease.Set();
        Assert.True(carolEntered.Wait(TimeSpan.FromSeconds(10)));

        Assert.False(sawEmpty);
        Assert.Equal("alice", rows.Items[1].Title);
        Assert.Null(table.Error);

        carolRelease.Set();
        await switchToBob;

        Assert.False(sawEmpty);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("carol", rows.Items[3].Title);
        Assert.Null(table.Error);
    }

    // Cursor (PR #392, LiveTable.cs:924): an identity stream fault (or a throwing Resolve) arriving while an attach
    // was blocked in Create left the previous user's rows visible on Connect until Create returned.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailClosedIdentityChangeDuringABlockedSwitch_EmptiesTheViewImmediately(bool streamFault)
    {
        using var bobEntered = new ManualResetEventSlim();
        using var bobRelease = new ManualResetEventSlim();
        var fault = new InvalidOperationException("identity failed");
        var identity = new DirectIdentity();
        using var rig = Rig.Create(
            u => u.Identity?.Name == "bad" ? throw fault : u.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    bobEntered.Set();
                    bobRelease.Wait(TimeSpan.FromSeconds(10));
                }
            });
        rig.Source["alice"].Reset([new Todo(1, "alice's secret")]);
        rig.Source["bob"].Reset([new Todo(2, "bob")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            identity,
            scope.ServiceProvider,
            TimeProvider.System);
        identity.Emit(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(table.Connect());
        Assert.Equal([1], rows.Items.Keys);

        var switchToBob = Task.Run(() => identity.Emit(TestIdentity.Principal("bob")));
        Assert.True(bobEntered.Wait(TimeSpan.FromSeconds(10)));

        if (streamFault)
        {
            identity.Fail(fault);
        }
        else
        {
            identity.Emit(TestIdentity.Principal("bad"));
        }

        // Before bob's Create returns, the previous user's rows must already be gone from Connect.
        Assert.Empty(rows.Items);
        Assert.Same(fault, table.Error);
        Assert.False(table.Lookup(1).HasValue);

        bobRelease.Set();
        await switchToBob;

        Assert.Empty(rows.Items);
        Assert.Same(fault, table.Error);
        Assert.Equal(0, rig.RefCount("alice"));
        Assert.Equal(0, rig.RefCount("bob"));
    }

    // Cursor (PR #392, InMemoryLiveSource.cs:61): every create shared one sync, so releasing the failed collection
    // completed its replacement too.
    [Fact]
    public void ReleasingAFailedCollection_DoesNotEndItsReplacement()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var first = host.CreateScope();
        var firstRows = new Recorder<Todo, int>(first.Todos.Connect());
        host.Todos.Default.Fail(new InvalidOperationException("electric 500 after retries"));
        host.Todos.Default.Recover();
        using var second = host.CreateScope();
        using var secondRows = new Recorder<Todo, int>(second.Todos.Connect());
        Assert.True(second.Todos.Lookup(1).HasValue);

        firstRows.Dispose();
        first.Dispose();
        host.Todos.Default.Upsert(new Todo(2, "B"));

        Assert.True(((ILiveStatus)second.Todos).IsSynced);
        Assert.Null(second.Todos.Error);
        Assert.True(second.Todos.Lookup(2).HasValue);
    }

    // Cursor (PR #392, LiveCollectionPool.cs:47): the failed entry left the pool before the replacement's Create, so
    // lookups read nothing while that Create ran.
    [Fact]
    public async Task FailedCollection_StaysFindableWhileItsReplacementIsCreated()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var creates = 0;
        using var rig = Rig.Create(null, onCreate: _ =>
        {
            if (Interlocked.Increment(ref creates) == 2)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        rig.Source.Default.Reset([new Todo(1, "A")]);
        var collection = rig.Root.GetRequiredService<ILiveCollection<Todo, int>>();
        using var rows = collection.Connect().Subscribe(_ => { });
        var fault = new InvalidOperationException("source died");
        rig.Source.Default.Fail(fault);

        var registration = rig.Root.GetRequiredService<LiveTableRegistration<Todo, int>>();
        var pool = rig.Root.GetRequiredService<LiveCollectionPool>();
        var acquiring = Task.Run(() => pool.Acquire(registration, new LiveSourceRef(InMemoryLiveSource<Todo, int>.DefaultKey)));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        Assert.Same(fault, collection.Error);
        Assert.Equal("A", collection.Lookup(1).Value.Title);
        release.Set();
        using var lease = await acquiring;
    }

    [Fact]
    public void FailedCollection_StaysFindableWhenReplacementCreateThrows()
    {
        var creates = 0;
        using var rig = Rig.Create(null, onCreate: _ =>
        {
            if (Interlocked.Increment(ref creates) == 2)
            {
                throw new InvalidOperationException("create boom");
            }
        });
        rig.Source.Default.Reset([new Todo(1, "A")]);
        var collection = rig.Root.GetRequiredService<ILiveCollection<Todo, int>>();
        using var rows = collection.Connect().Subscribe(_ => { });
        var fault = new InvalidOperationException("source died");
        rig.Source.Default.Fail(fault);

        var registration = rig.Root.GetRequiredService<LiveTableRegistration<Todo, int>>();
        var pool = rig.Root.GetRequiredService<LiveCollectionPool>();
        Assert.Throws<InvalidOperationException>(() =>
            pool.Acquire(registration, new LiveSourceRef(InMemoryLiveSource<Todo, int>.DefaultKey)));

        Assert.Same(fault, collection.Error);
        Assert.Equal("A", collection.Lookup(1).Value.Title);
        Assert.False(collection.IsSynced);
    }

    // Cursor (PR #392, LiveCollectionPool.cs:86): a second Connect while the source was still failed replaced the
    // pooled entry with an empty shell, and disposing that second Connect left the pool empty while the first Connect
    // still held the rows.
    [Fact]
    public void SecondConnectWhileSourceStillFailed_KeepsHeldRowsAndError_ThroughDisposal()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var collection = host.Root.GetRequiredService<ILiveCollection<Todo, int>>();
        using var first = new Recorder<Todo, int>(collection.Connect());
        var fault = new InvalidOperationException("source died");
        host.Todos.Default.Fail(fault);

        var second = new Recorder<Todo, int>(collection.Connect());
        Assert.Equal("A", collection.Lookup(1).Value.Title);
        Assert.Same(fault, collection.Error);
        Assert.Equal("A", second.Items[1].Title);

        second.Dispose();
        Assert.Equal(1, host.Pool.Count);
        Assert.Equal("A", collection.Lookup(1).Value.Title);
        Assert.Same(fault, collection.Error);
        Assert.False(collection.IsSynced);
    }

    [Fact]
    public void ReleasingARecoveredReplacementWhileAFailedHolderRemains_RestoresTheHeldEntryInThePool()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var collection = host.Root.GetRequiredService<ILiveCollection<Todo, int>>();
        var first = new Recorder<Todo, int>(collection.Connect());
        var fault = new InvalidOperationException("source died");
        host.Todos.Default.Fail(fault);

        host.Todos.Default.Recover();
        host.Todos.Default.Reset([new Todo(2, "B")]);
        var second = new Recorder<Todo, int>(collection.Connect());
        Assert.Equal("B", collection.Lookup(2).Value.Title);
        Assert.Null(collection.Error);
        Assert.True(collection.IsSynced);

        second.Dispose();
        Assert.Equal(1, host.Pool.Count);
        Assert.Equal("A", collection.Lookup(1).Value.Title);
        Assert.Same(fault, collection.Error);
        Assert.False(collection.IsSynced);

        first.Dispose();
        Assert.Equal(0, host.Pool.Count);
    }

    // Cursor (PR #392, LiveTable.cs:918): after fail-closed set _resolved = null while _attachment was still alice's
    // source (bob's Create blocked), the next principal took the !switching token-refresh branch and applied its
    // VisibleWhen to alice's rows.
    [Fact]
    public async Task NextPrincipalAfterFailClosedDuringBlockedSwitch_NeverAppliesVisibleWhenToPreviousSource()
    {
        using var bobEntered = new ManualResetEventSlim();
        using var bobRelease = new ManualResetEventSlim();
        using var carolEntered = new ManualResetEventSlim();
        using var carolRelease = new ManualResetEventSlim();
        var fault = new InvalidOperationException("identity failed");
        var identity = new DirectIdentity();
        using var rig = Rig.Create(
            u => u.Identity?.Name == "bad" ? throw fault : u.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    bobEntered.Set();
                    bobRelease.Wait(TimeSpan.FromSeconds(10));
                }
                else if (key == "carol")
                {
                    carolEntered.Set();
                    carolRelease.Wait(TimeSpan.FromSeconds(10));
                }
            },
            configure: t => t.VisibleWhen((user, todo) =>
                user.Identity?.Name is { } name && todo.Title.StartsWith(name, StringComparison.Ordinal)));

        rig.Source["alice"].Reset([new Todo(1, "alice"), new Todo(2, "carol planted")]);
        rig.Source["carol"].Reset([new Todo(3, "carol real")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            identity,
            scope.ServiceProvider,
            TimeProvider.System);

        identity.Emit(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(table.Connect());
        Assert.Equal([1], rows.Items.Keys);

        var switchToBob = Task.Run(() => identity.Emit(TestIdentity.Principal("bob")));
        Assert.True(bobEntered.Wait(TimeSpan.FromSeconds(10)));

        identity.Emit(TestIdentity.Principal("bad"));
        Assert.Empty(rows.Items);
        Assert.Same(fault, table.Error);

        // Carol arrives (and even refreshes claims) before bob's Create returns: alice's "carol planted" row must stay hidden.
        identity.Emit(TestIdentity.Principal("carol"));
        identity.Emit(TestIdentity.Principal("carol", admin: true));
        Assert.Empty(rows.Items);
        Assert.False(table.Lookup(2).HasValue);
        Assert.Null(table.Error);

        bobRelease.Set();
        Assert.True(carolEntered.Wait(TimeSpan.FromSeconds(10)));
        Assert.Empty(rows.Items);

        carolRelease.Set();
        await switchToBob;
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("carol real", rows.Items[3].Title);
    }

    // Cursor (PR #392, LiveTable.cs:951): fail-closed cleared the view without setting _deferredRecompute, so swinging
    // back to the still-attached source (no VisibleWhen) left an empty synced view.
    [Fact]
    public async Task ReturningToAttachedSourceAfterFailClosedDuringBlockedSwitch_RestoresViewAndSync()
    {
        using var bobEntered = new ManualResetEventSlim();
        using var bobRelease = new ManualResetEventSlim();
        var fault = new InvalidOperationException("identity failed");
        var identity = new DirectIdentity();
        using var rig = Rig.Create(
            u => u.Identity?.Name == "bad" ? throw fault : u.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    bobEntered.Set();
                    bobRelease.Wait(TimeSpan.FromSeconds(10));
                }
            });

        rig.Source["alice"].Reset([new Todo(1, "alice one"), new Todo(2, "alice two")]);
        rig.Source["bob"].Reset([new Todo(3, "bob")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            identity,
            scope.ServiceProvider,
            TimeProvider.System);

        identity.Emit(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(table.Connect());
        Assert.Equal([1, 2], rows.Items.Keys.OrderBy(k => k));

        var switchToBob = Task.Run(() => identity.Emit(TestIdentity.Principal("bob")));
        Assert.True(bobEntered.Wait(TimeSpan.FromSeconds(10)));

        identity.Emit(TestIdentity.Principal("bad"));
        Assert.Empty(rows.Items);

        identity.Emit(TestIdentity.Principal("alice"));
        Assert.Equal([1, 2], rows.Items.Keys.OrderBy(k => k));
        Assert.Equal("alice one", table.Lookup(1).Value.Title);
        Assert.Null(table.Error);

        bobRelease.Set();
        await switchToBob;

        Assert.Equal([1, 2], rows.Items.Keys.OrderBy(k => k));
        Assert.Equal("alice one", table.Lookup(1).Value.Title);
        Assert.Equal("alice two", table.Lookup(2).Value.Title);
        Assert.True(table.IsSynced);
        Assert.Null(table.Error);
        Assert.Equal(1, rig.RefCount("alice"));
        Assert.Equal(0, rig.RefCount("bob"));

        rig.Source["alice"].Upsert(new Todo(1, "alice one edited"));
        Assert.Equal("alice one edited", rows.Items[1].Title);
        Assert.Equal("alice two", rows.Items[2].Title);
    }

    [Fact]
    public async Task ReturningToAttachedSourceWithChangedClaimsDuringBlockedSwitch_RecomputesVisibility()
    {
        using var bobEntered = new ManualResetEventSlim();
        using var bobRelease = new ManualResetEventSlim();
        var identity = new DirectIdentity();
        using var rig = Rig.Create(
            u => u.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    bobEntered.Set();
                    bobRelease.Wait(TimeSpan.FromSeconds(10));
                }
            },
            configure: t => t.VisibleWhen((user, _) => user.HasClaim("admin", "1")));

        rig.Source["alice"].Reset([new Todo(1, "admin secret")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            identity,
            scope.ServiceProvider,
            TimeProvider.System);

        identity.Emit(TestIdentity.Principal("alice", admin: true));
        using var rows = new Recorder<Todo, int>(table.Connect());
        Assert.Equal([1], rows.Items.Keys);

        var switchToBob = Task.Run(() => identity.Emit(TestIdentity.Principal("bob", admin: true)));
        Assert.True(bobEntered.Wait(TimeSpan.FromSeconds(10)));

        identity.Emit(TestIdentity.Principal("alice"));
        Assert.Empty(rows.Items);
        Assert.False(table.Lookup(1).HasValue);

        bobRelease.Set();
        await switchToBob;

        Assert.Empty(rows.Items);
        Assert.False(table.Lookup(1).HasValue);
        Assert.True(table.IsSynced);
    }

    // Cursor (PR #392, LiveCollectionPool.cs:71): after Recover + Reset + a new Fail, Acquire reused the previous
    // failed entry, hiding the later failure and restoring stale rows on the new subscription.
    [Fact]
    public void RecoverResetAndLaterFailureWhileHolderRemains_SurfacesNewFailureAndRestoresPreviousOnRelease()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var collection = host.Root.GetRequiredService<ILiveCollection<Todo, int>>();
        var first = new Recorder<Todo, int>(collection.Connect());
        var firstFault = new InvalidOperationException("first failure");
        host.Todos.Default.Fail(firstFault);

        host.Todos.Default.Recover();
        host.Todos.Default.Reset([new Todo(2, "B")]);
        var secondFault = new InvalidOperationException("second failure");
        host.Todos.Default.Fail(secondFault);

        var second = new Recorder<Todo, int>(collection.Connect());
        Assert.Same(secondFault, collection.Error);
        Assert.False(collection.Lookup(1).HasValue);
        Assert.Empty(second.Items);

        second.Dispose();
        Assert.Equal(1, host.Pool.Count);
        Assert.Same(firstFault, collection.Error);
        Assert.Equal("A", collection.Lookup(1).Value.Title);

        first.Dispose();
        Assert.Equal(0, host.Pool.Count);
    }

    [Fact]
    public void ReplacementThatEmitsSnapshotBeforeSameFailure_ReplacesHeldEntryInsteadOfDiscardingSnapshot()
    {
        var sharedFault = new InvalidOperationException("same cached fault");
        var attempt = 0;
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Source(_ => new InlineSyncFactory(() =>
        {
            attempt++;
            return System.Reactive.Linq.Observable.Create<SyncBatch<Todo, int>>(obs =>
            {
                var row = attempt == 1 ? new Todo(1, "A") : new Todo(2, "B");
                obs.OnNext(new SyncBatch<Todo, int>([row], [], IsReset: true, IsSynced: true));
                obs.OnError(sharedFault);
                return System.Reactive.Disposables.Disposable.Empty;
            });
        })).Shared());
        using var root = services.BuildServiceProvider();
        var collection = root.GetRequiredService<ILiveCollection<Todo, int>>();

        var first = new Recorder<Todo, int>(collection.Connect());
        Assert.Equal([1], first.Items.Keys);
        Assert.Same(sharedFault, collection.Error);

        var second = new Recorder<Todo, int>(collection.Connect());
        Assert.Equal([2], second.Items.Keys);
        Assert.Equal("B", collection.Lookup(2).Value.Title);
        Assert.False(collection.Lookup(1).HasValue);

        second.Dispose();
        Assert.Equal("A", collection.Lookup(1).Value.Title);
        first.Dispose();
    }

    // Cursor (PR #392, LiveTableRegistration.cs:66): a failed source evicted the collection while a Connect still held
    // it, so the singleton's Lookup and Error read nothing.
    [Fact]
    public void SourceFailingUnderAnActiveConnect_KeepsLookupAndErrorOnTheHeldCollection()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var collection = host.Root.GetRequiredService<ILiveCollection<Todo, int>>();
        Exception? emitted = null;
        using var rows = collection.Connect().Subscribe(_ => { });
        using var errors = collection.ErrorChanged.Subscribe(e => emitted ??= e);
        var fault = new InvalidOperationException("source died");

        host.Todos.Default.Fail(fault);

        Assert.Same(fault, emitted);
        Assert.Equal("A", collection.Lookup(1).Value.Title);
        Assert.Same(fault, collection.Error);
        Assert.False(collection.IsSynced);
    }

    // Cursor (PR #392, LiveTable.cs:812): a faulted identity stream left the last user's rows attached with no error.
    [Fact]
    public void IdentityStreamFault_FailsClosed_AndSurfacesTheError()
    {
        var identity = new System.Reactive.Subjects.ReplaySubject<ClaimsPrincipal>(1);
        using var rig = Rig.Create(user => user.Identity!.Name!);
        rig.Source["alice"].Reset([new Todo(1, "alice's secret")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            new SubjectIdentity(identity),
            scope.ServiceProvider,
            TimeProvider.System);
        identity.OnNext(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(table.Connect());
        Assert.Equal([1], rows.Items.Keys);

        var fault = new InvalidOperationException("auth state provider died");
        identity.OnError(fault);

        Assert.Empty(rows.Items);
        Assert.False(table.Lookup(1).HasValue);
        Assert.Same(fault, table.Error);
        Assert.Equal(0, rig.RefCount("alice"));
    }

    [Fact]
    public void IdentityStreamFault_OnAFixedSource_KeepsTheRows()
    {
        var identity = new System.Reactive.Subjects.ReplaySubject<ClaimsPrincipal>(1);
        using var rig = Rig.Create(keyForUser: null);
        rig.Source.Default.Reset([new Todo(1, "shared")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            new SubjectIdentity(identity),
            scope.ServiceProvider,
            TimeProvider.System);
        identity.OnError(new InvalidOperationException("no authentication state provider"));

        using var rows = new Recorder<Todo, int>(table.Connect());

        Assert.Equal([1], rows.Items.Keys);
        Assert.Null(table.Error);
    }

    // Cursor (PR #392, LiveTable.cs:1121): TrySeed claimed a seed was used before the principal was known.
    [Fact]
    public void TrySeed_BeforeThePrincipalIsKnown_ReturnsFalse_ButStillSeedsAMatchingFirstAttach()
    {
        using var host = Host.Create(userDependent: true, manualIdentity: true);
        using var scope = host.CreateScope();
        var seeding = scope.Services.GetRequiredService<ILiveTableSeeding<Todo>>();
        var seed = new LiveSeed<Todo>("alice", "token", [new LiveSeedRow<Todo>("1", new Todo(1, "Seeded"))]);

        Assert.False(seeding.TrySeed(seed));

        scope.Identity.Set(TestIdentity.Principal("bob"));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        Assert.Null(host.Todos.Creates.Single().Seed);
    }

    private sealed class ThrowingComparer(Func<bool> armed) : IEqualityComparer<Todo>
    {
        public bool Equals(Todo? x, Todo? y) => armed() ? throw new InvalidOperationException("comparer bug") : EqualityComparer<Todo>.Default.Equals(x, y);

        public int GetHashCode(Todo obj) => obj.GetHashCode();
    }

    // Cursor (PR #392, LiveCollectionPool.cs:43): an acquire between a collection's termination and its eviction was
    // handed the dead collection.
    [Fact]
    public void AcquireBetweenTerminationAndEviction_GetsAFreshCollection()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var collection = host.Root.GetRequiredService<ILiveCollection<Todo, int>>();
        var source = new LiveSourceRef(InMemoryLiveSource<Todo, int>.DefaultKey);
        PoolLease<Todo, int>? acquired = null;
        using var rows = collection.Connect().Subscribe(_ => { });
        var original = host.Pool.Find(host.TodoRegistration, source)!;
        using var errors = original.ErrorChanged.Subscribe(error =>
        {
            // Runs inside termination, before the pool evicts the collection.
            if (error is not null && acquired is null)
            {
                host.Todos.Default.Recover();
                acquired = host.Pool.Acquire(host.TodoRegistration, source);
            }
        });

        host.Todos.Default.Fail(new InvalidOperationException("source died"));

        Assert.NotNull(acquired);
        Assert.NotSame(original, acquired.Collection);
        acquired.Dispose();
    }

    private sealed class Rig : IDisposable
    {
        private Rig(ServiceProvider root, InMemoryLiveSource<Todo, int> source)
        {
            Root = root;
            Source = source;
        }

        public ServiceProvider Root { get; }

        public InMemoryLiveSource<Todo, int> Source { get; }

        public static Rig Create(
            Func<ClaimsPrincipal, string>? keyForUser,
            Action<string>? onCreate = null,
            Action<string>? onDispose = null,
            Action<LiveTableBuilder<Todo, int>>? configure = null)
        {
            var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, keyForUser);
            var factory = new HookedFactory(inner, onCreate, onDispose);
            var services = new ServiceCollection();
            services.AddScoped<TestIdentity>();
            services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t =>
            {
                t.Source(_ => factory).Shared();
                configure?.Invoke(t);
            });
            var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            return new Rig(root, inner);
        }

        public RigScope CreateScope(bool manualIdentity = true)
        {
            var scope = Root.CreateScope();
            return new RigScope(scope, manualIdentity);
        }

        public int RefCount(string key) =>
            Root.GetRequiredService<LiveCollectionPool>().ReferenceCount(
                Root.GetRequiredService<LiveTableRegistration<Todo, int>>(), new LiveSourceRef(key));

        public void Dispose() => Root.Dispose();
    }

    private sealed class RigScope : IDisposable
    {
        private readonly IServiceScope _scope;
        private readonly LiveTable<Todo, int> _table;

        public RigScope(IServiceScope scope, bool manualIdentity)
        {
            _scope = scope;
            Identity = scope.ServiceProvider.GetRequiredService<TestIdentity>();
            var registration = scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>();
            _table = new LiveTable<Todo, int>(
                registration,
                manualIdentity ? Identity : new FixedLiveIdentity(),
                scope.ServiceProvider,
                TimeProvider.System);
        }

        public TestIdentity Identity { get; }

        public ILiveTable<Todo, int> Todos => _table;

        public void Dispose()
        {
            _table.Dispose();
            _scope.Dispose();
        }
    }

    private sealed class HookedFactory(InMemoryLiveSource<Todo, int> inner, Action<string>? onCreate, Action<string>? onDispose)
        : ILiveSourceFactory<Todo, int>
    {
        public bool IsUserDependent => inner.IsUserDependent;

        public LiveSourceRef Resolve(ClaimsPrincipal user) => inner.Resolve(user);

        public LiveSource<Todo, int> Create(LiveSourceRef source, LiveSeed<Todo>? seed)
        {
            onCreate?.Invoke(source.Key);
            var created = inner.Create(source, seed);
            return new LiveSource<Todo, int>(new HookedSync(created.Sync, () => onDispose?.Invoke(source.Key)), fence: created.Fence, createSeed: created.CreateSeed);
        }
    }

    private sealed class HookedSync(ILiveSync<Todo, int> inner, Action onDispose) : ILiveSync<Todo, int>
    {
        public IObservable<SyncBatch<Todo, int>> Batches => inner.Batches;

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            onDispose();
        }
    }

    private sealed class InlineSyncFactory(Func<IObservable<SyncBatch<Todo, int>>> batches) : ILiveSourceFactory<Todo, int>
    {
        public bool IsUserDependent => false;

        public LiveSourceRef Resolve(ClaimsPrincipal user) => new("inline");

        public LiveSource<Todo, int> Create(LiveSourceRef source, LiveSeed<Todo>? seed) =>
            new(new InlineSync(batches()));
    }

    private sealed class InlineSync(IObservable<SyncBatch<Todo, int>> batches) : ILiveSync<Todo, int>
    {
        public IObservable<SyncBatch<Todo, int>> Batches => batches;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
