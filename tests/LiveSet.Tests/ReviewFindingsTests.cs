using System.Reactive.Linq;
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
        using var rig = Rig.Create(request => request.Context.User.Identity?.IsAuthenticated == true
            ? request.Context.User.Identity.Name!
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
        using var rig = Rig.Create(request => request.Context.User.Identity!.Name!, onCreate: key =>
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

    // FINDING 3 (exception isolation, spec §4.1): a throwing downstream subscriber in ONE scope must not propagate into
    // the shared source's delivery, or scopes subscribed after it never receive the delta.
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
    // Hold on a background thread) must still dispose the source that attach created.
    [Fact]
    public async Task DisposeDuringAttach_MustReleaseTheSource()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var rig = Rig.Create(keyForRequest: null, onCreate: _ =>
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

    // FINDING 5 (status, spec §6.1): a source status change that lands while a switch is still running must not be
    // dropped. The table then reports IsSynced false indefinitely although its source is synced. Here the change is
    // raised while the old source is disposed.
    [Fact]
    public void StatusChangeWhileOldCollectionIsReleased_MustNotBeLost()
    {
        InMemoryLiveSync<Todo, int>? bob = null;
        using var rig = Rig.Create(request => request.Context.User.Identity!.Name!, onDispose: key =>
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
        Assert.True(scope.Todos.IsSynced, "table missed its source's IsSynced change");
    }

    // FINDING 6 (availability, spec §4.1/§6.1): a source that fails stays on the table that subscribed, with its rows
    // and error. A later scope creates its own source, so once the upstream has recovered the new scope syncs.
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
        Assert.True(second.Todos.Lookup(2).HasValue, "new scope is stuck on the failed source");
    }

    // FINDING 7 (leak): Hold() increments _holders before UpdateAttachment; when attaching throws (source Create fails)
    // the hold is never returned, so _holders stays > 0 and the table keeps its source after every subscriber is gone
    // (until the scope is disposed).
    [Fact]
    public void FailedHold_MustNotPinTheCollection()
    {
        var fail = true;
        using var rig = Rig.Create(keyForRequest: null, onCreate: _ =>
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
        using var rig = Rig.Create(request => request.Context.User.Identity!.Name!, onCreate: key =>
        {
            if (key == "bob")
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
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
    // mark the table not synced and ignore later batches. A later scope creates a fresh source once the upstream is usable.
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
        Assert.False(firstRows.Items.ContainsKey(2), "the completed source kept accepting batches");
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
        using var rig = Rig.Create(request => request.Context.User.Identity!.Name!, onCreate: key =>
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
            new SubjectContext(identity),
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

    private sealed class SubjectContext(IObservable<ClaimsPrincipal> user) : ILiveContext
    {
        public IObservable<LiveContext> Context { get; } = user.Select(principal => new LiveContext(principal));
    }

    [Fact]
    public async Task BlockingCreate_DoesNotHoldTheScopesGate()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var identity = new DirectContext();
        using var rig = Rig.Create(request => request.Context.User.Identity!.Name!, onCreate: key =>
        {
            if (key == "bob")
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        rig.Source["alice"].Reset([new Todo(1, "alice")]);
        rig.Source["bob"].Reset([]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(), identity, scope.ServiceProvider, TimeProvider.System);
        identity.Emit(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(table.Connect());

        var switchToBob = Task.Run(() => identity.Emit(TestIdentity.Principal("bob")));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        // While bob's factory blocks, the scope's own code still gets the gate, and sees the attached rows.
        var gateFree = Task.Run(() =>
        {
            using (table.Scope.Enter())
            {
            }
        });
        await gateFree.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("alice", rows.Items[1].Title);
        Assert.False(((ILiveStatus)table).IsSynced);

        release.Set();
        await switchToBob;
        Assert.Empty(rows.Items);
        Assert.True(((ILiveStatus)table).IsSynced);
    }

    [Fact]
    public async Task OvertakenCreate_IsDisposed_AndTheNewestSwitchWins()
    {
        using var bobEntered = new ManualResetEventSlim();
        using var bobRelease = new ManualResetEventSlim();
        var disposed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var identity = new DirectContext();
        using var rig = Rig.Create(
            request => request.Context.User.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    bobEntered.Set();
                    bobRelease.Wait(TimeSpan.FromSeconds(10));
                }
            },
            onDispose: disposed.Enqueue);
        rig.Source["alice"].Reset([new Todo(1, "alice")]);
        rig.Source["bob"].Reset([new Todo(2, "bob")]);
        rig.Source["carol"].Reset([new Todo(3, "carol")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(), identity, scope.ServiceProvider, TimeProvider.System);
        identity.Emit(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(table.Connect());

        var switchToBob = Task.Run(() => identity.Emit(TestIdentity.Principal("bob")));
        Assert.True(bobEntered.Wait(TimeSpan.FromSeconds(10)));

        // Carol's create isn't blocked: she is attached while bob's create is still running.
        identity.Emit(TestIdentity.Principal("carol"));
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal(["alice"], disposed);

        bobRelease.Set();
        await switchToBob;

        // Bob's source, created for an overtaken switch, is disposed and never shown.
        Assert.Equal(["alice", "bob"], disposed);
        Assert.Equal(0, rig.RefCount("bob"));
        Assert.Equal([3], rows.Items.Keys);
        Assert.Null(table.Error);
    }

    [Fact]
    public async Task UserThenWorkspace_WhileTheFirstCreateIsBlocked_EndsOnTheLatestContext()
    {
        using var bobEntered = new ManualResetEventSlim();
        using var bobRelease = new ManualResetEventSlim();
        var workspace = new LiveContextKey<string>("workspace");
        var disposed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var context = new DirectContext();
        using var rig = Rig.Create(
            request => $"{request.Context.User.Identity!.Name}:{request.Context.Get(workspace)}",
            onCreate: key =>
            {
                if (key == "bob:alpha")
                {
                    bobEntered.Set();
                    bobRelease.Wait(TimeSpan.FromSeconds(10));
                }
            },
            onDispose: disposed.Enqueue);
        rig.Source["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        rig.Source["bob:alpha"].Reset([new Todo(2, "bob-alpha")]);
        rig.Source["bob:beta"].Reset([new Todo(3, "bob-beta")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            context,
            scope.ServiceProvider,
            TimeProvider.System);
        context.Emit(ContextFor(workspace, "alice", "alpha"));
        var seen = new HashSet<int>();
        using var rows = new Recorder<Todo, int>(table.Connect(), items => seen.UnionWith(items.Keys));
        Assert.Equal([1], rows.Items.Keys);

        var switchUser = Task.Run(() => context.Emit(ContextFor(workspace, "bob", "alpha")));
        Assert.True(bobEntered.Wait(TimeSpan.FromSeconds(10)));

        // The workspace change creates on this thread and wins while the user-change create is still blocked.
        context.Emit(ContextFor(workspace, "bob", "beta"));
        Assert.Equal([3], rows.Items.Keys);
        Assert.DoesNotContain(2, seen);
        Assert.Equal(["alice:alpha"], disposed);

        bobRelease.Set();
        await switchUser;

        Assert.Equal(["alice:alpha", "bob:alpha"], disposed);
        Assert.Equal(0, rig.RefCount("bob:alpha"));
        Assert.Equal(1, rig.RefCount("bob:beta"));
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("bob-beta", rows.Items[3].Title);
        Assert.Null(table.Error);
    }

    // Cursor (PR #429, LiveTable.cs:948): the context stream's inputs notify concurrently, so an older context could be
    // applied after a newer one, or after the stream had already failed closed.
    [Fact]
    public void AnOlderContext_IsIgnored_AndNoContextAppliesAfterTheStreamFaulted()
    {
        var context = new DirectContext();
        using var rig = Rig.Create(request => request.Context.User.Identity!.Name!);
        rig.Source["alice"].Reset([new Todo(1, "alice")]);
        rig.Source["bob"].Reset([new Todo(2, "bob")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            context,
            scope.ServiceProvider,
            TimeProvider.System);
        context.Emit(new LiveContext(TestIdentity.Principal("bob")) { Sequence = 2 });
        using var rows = new Recorder<Todo, int>(table.Connect());
        Assert.Equal([2], rows.Items.Keys);

        // A slower input's snapshot, taken before bob's, lands late.
        context.Emit(new LiveContext(TestIdentity.Principal("alice")) { Sequence = 1 });
        Assert.Equal([2], rows.Items.Keys);
        Assert.Equal(0, rig.RefCount("alice"));

        context.Fail(new InvalidOperationException("context down"));
        Assert.Empty(rows.Items);
        context.Emit(new LiveContext(TestIdentity.Principal("bob")) { Sequence = 3 });
        Assert.Empty(rows.Items);
        Assert.Equal("context down", table.Error!.Message);
    }

    private static LiveContext ContextFor(LiveContextKey<string> workspace, string user, string value) =>
        new(TestIdentity.Principal(user), new Dictionary<string, object> { [workspace.Name] = value });

    /// <summary>Invokes subscribers directly on the caller thread without serializing OnError behind an in-flight OnNext.</summary>
    private sealed class DirectContext : ILiveContext, IObservable<LiveContext>
    {
        private IObserver<LiveContext>? _observer;
        private LiveContext? _last;

        public IObservable<LiveContext> Context => this;

        public IDisposable Subscribe(IObserver<LiveContext> observer)
        {
            _observer = observer;
            if (_last is { } last)
            {
                observer.OnNext(last);
            }

            return System.Reactive.Disposables.Disposable.Create(() => _observer = null);
        }

        public void Emit(ClaimsPrincipal user) => Emit(new LiveContext(user));

        public void Emit(LiveContext context)
        {
            _last = context;
            _observer?.OnNext(context);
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

    // A comparer or key selector that throws while a batch is applied fails that source. The error sticks (a later
    // clean batch doesn't clear it) until the table releases the source and observes again.
    [Fact]
    public void BatchThatThrowsWhileApplying_FailsTheSource_AndTheErrorSticksUntilReconnect()
    {
        var armed = false;
        var comparer = new ThrowingComparer(() => armed);
        using var host = Host.Create(t => t.Comparer(comparer));
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var scope = host.CreateScope();
        var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        Assert.True(scope.Todos.IsSynced);

        armed = true;
        var escaped = Record.Exception(() => host.Todos.Default.Upsert(new Todo(1, "B")));
        armed = false;
        host.Todos.Default.Upsert(new Todo(2, "C"));

        Assert.Null(escaped);
        Assert.False(scope.Todos.IsSynced);
        Assert.Equal("comparer bug", Assert.IsType<InvalidOperationException>(scope.Todos.Error).Message);
        Assert.Equal([1], rows.Items.Keys); // no longer kept current

        // Released and observed again: a fresh source.
        rows.Dispose();
        using var again = new Recorder<Todo, int>(scope.Todos.Connect());
        Assert.Null(scope.Todos.Error);
        Assert.Equal([1, 2], again.Items.Keys.Order());
    }

    // Cursor (PR #422, LiveTable.cs:1519): an incremental batch wrote its first rows before a later row threw, so the
    // source's rows (what the next recompute publishes) held half a batch.
    [Fact]
    public void BatchThatThrowsPartWay_LeavesTheSourcesRowsAsTheyWere()
    {
        var armed = false;
        var comparer = new ThrowingComparer(() => armed);
        using var host = Host.Create(t => t.Comparer(comparer));
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var scope = host.CreateScope();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        armed = true;
        // Key 5 is new (no comparison); key 1 exists, and comparing it throws.
        host.Todos.Default.Upsert(new Todo(5, "new"), new Todo(1, "B"));
        armed = false;

        Assert.Equal("comparer bug", scope.Todos.Error!.Message);
        Assert.Equal([1], SourceRows(scope.Todos).Keys);
        Assert.Equal("A", SourceRows(scope.Todos)[1].Title);
    }

    // Cursor (PR #422): a reset installed a new instance for a row the comparer called unchanged, so the next full
    // recompute replayed overlays against an object subscribers never saw.
    [Fact]
    public void Reset_KeepsTheInstanceOfAnUnchangedRow()
    {
        using var host = Host.Create();
        var original = new Todo(1, "A");
        host.Todos.Default.Reset([original]);
        using var scope = host.CreateScope();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        host.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B")]);

        Assert.Same(original, SourceRows(scope.Todos)[1]);
        Assert.Same(original, rows.Items[1]);
        Assert.Equal([1, 2], rows.Items.Keys.Order());
    }

    /// <summary>The attached source's rows: what the table's next recompute publishes.</summary>
    private static IReadOnlyDictionary<int, Todo> SourceRows(ILiveTable<Todo, int> table)
    {
        var attachment = typeof(LiveTable<Todo, int>)
            .GetField("_attachment", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(table)!;
        return (IReadOnlyDictionary<int, Todo>)attachment.GetType().GetProperty("Rows")!.GetValue(attachment)!;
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

        await Assert.ThrowsAsync<LiveContextChangedException>(() => tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5)));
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
            t => t.OnUpdate(_ => gate.Task).VisibleWhen((context, row) => row.Title.StartsWith(context.User.Identity!.Name!, StringComparison.Ordinal)),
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
            request => request.Context.User.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
            },
            configure: t => t.VisibleWhen((context, row) => row.Title.StartsWith(context.User.Identity!.Name!, StringComparison.Ordinal)));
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

    // A batch from the new source that arrives while the previous source is still disposing must be published.
    // Dispose runs after the new source is installed, outside the gate.
    [Fact]
    public async Task DeltaOnTheNewSourceWhilePreviousIsDisposing_PublishesImmediately()
    {
        using var disposingAlice = new ManualResetEventSlim();
        using var releaseDispose = new ManualResetEventSlim();
        using var rig = Rig.Create(
            request => request.Context.User.Identity!.Name!,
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

        // bob is installed, and alice's dispose is still running outside the gate.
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
        var identity = new DirectContext();
        using var rig = Rig.Create(
            request => request.Context.User.Identity!.Name!,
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

        // Carol's switch creates on its own thread while bob's create is still blocked; bob's then fails, overtaken.
        var switchToCarol = Task.Run(() => identity.Emit(TestIdentity.Principal("carol")));
        Assert.True(carolEntered.Wait(TimeSpan.FromSeconds(10)));
        bobRelease.Set();
        await switchToBob;

        Assert.False(sawEmpty);
        Assert.Equal("alice", rows.Items[1].Title);
        Assert.Null(table.Error);

        carolRelease.Set();
        await switchToCarol;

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
        var identity = new DirectContext();
        using var rig = Rig.Create(
            request => request.Context.User.Identity?.Name == "bad" ? throw fault : request.Context.User.Identity!.Name!,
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
        var identity = new DirectContext();
        using var rig = Rig.Create(
            request => request.Context.User.Identity?.Name == "bad" ? throw fault : request.Context.User.Identity!.Name!,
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
            configure: t => t.VisibleWhen((context, todo) =>
                context.User.Identity?.Name is { } name && todo.Title.StartsWith(name, StringComparison.Ordinal)));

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
        var switchToCarol = Task.Run(() => identity.Emit(TestIdentity.Principal("carol")));
        Assert.True(carolEntered.Wait(TimeSpan.FromSeconds(10)));
        identity.Emit(TestIdentity.Principal("carol", admin: true));
        Assert.Empty(rows.Items);
        Assert.False(table.Lookup(2).HasValue);
        Assert.Null(table.Error);

        bobRelease.Set();
        await switchToBob;
        Assert.Empty(rows.Items);

        carolRelease.Set();
        await switchToCarol;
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
        var identity = new DirectContext();
        using var rig = Rig.Create(
            request => request.Context.User.Identity?.Name == "bad" ? throw fault : request.Context.User.Identity!.Name!,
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
        var identity = new DirectContext();
        using var rig = Rig.Create(
            request => request.Context.User.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    bobEntered.Set();
                    bobRelease.Wait(TimeSpan.FromSeconds(10));
                }
            },
            configure: t => t.VisibleWhen((context, _) => context.User.HasClaim("admin", "1")));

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

    [Fact]
    public void SourceFailingUnderAnActiveConnect_KeepsLookupAndError()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var scope = host.CreateScope();
        Exception? emitted = null;
        using var rows = scope.Todos.Connect().Subscribe(_ => { });
        using var errors = scope.Todos.ErrorChanged.Subscribe(e => emitted ??= e);
        var fault = new InvalidOperationException("source died");

        host.Todos.Default.Fail(fault);

        Assert.Same(fault, emitted);
        Assert.Equal("A", scope.Todos.Lookup(1).Value.Title);
        Assert.Same(fault, scope.Todos.Error);
        Assert.False(scope.Todos.IsSynced);
    }

    // Cursor (PR #392, LiveTable.cs:812): a faulted identity stream left the last user's rows attached with no error.
    [Fact]
    public void IdentityStreamFault_FailsClosed_AndSurfacesTheError()
    {
        var identity = new System.Reactive.Subjects.ReplaySubject<ClaimsPrincipal>(1);
        using var rig = Rig.Create(request => request.Context.User.Identity!.Name!);
        rig.Source["alice"].Reset([new Todo(1, "alice's secret")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            new SubjectContext(identity),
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
        using var rig = Rig.Create(keyForRequest: null);
        rig.Source.Default.Reset([new Todo(1, "shared")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            new SubjectContext(identity),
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

    // PR #429 review: a throwing external subscriber on ILiveContext.Context (or a 1-arg Subscribe whose OnError
    // rethrows synchronously) must not prevent LiveTable from switching or failing closed.
    [Fact]
    public void ComposedLiveContext_ThrowingExternalObserver_StillNotifiesTableOnChangeAndError()
    {
        var userSubject = new System.Reactive.Subjects.BehaviorSubject<ClaimsPrincipal>(TestIdentity.Principal("alice"));
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id, request => request.Context.User.Identity!.Name!);
        source["alice"].Reset([new Todo(1, "alice secret")]);
        source["bob"].Reset([new Todo(2, "bob row")]);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.InMemory(source));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        var liveContext = scope.ServiceProvider.GetRequiredService<ILiveContext>();
        var throwOnNext = false;
        using var external = liveContext.Context.Subscribe(_ =>
        {
            if (throwOnNext)
            {
                throw new InvalidOperationException("external observer bug");
            }
        });

        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var rows = new Recorder<Todo, int>(table.Connect());
        Assert.Equal([1], rows.Items.Keys);

        throwOnNext = true;
        var nextEx = Record.Exception(() => userSubject.OnNext(TestIdentity.Principal("bob")));
        Assert.IsType<InvalidOperationException>(nextEx);
        Assert.Equal([2], rows.Items.Keys);
        Assert.False(table.Lookup(1).HasValue);

        var authError = new InvalidOperationException("auth died");
        var errEx = Record.Exception(() => userSubject.OnError(authError));
        Assert.Same(authError, errEx);
        Assert.Empty(rows.Items);
        Assert.Same(authError, table.Error);
    }

    // PR #429 review: ComposedLiveContext gates until all WithContext contributors emit, faults closed on null,
    // exposes Context on MutationContext, and disposes upstream subscriptions on scope disposal.
    [Fact]
    public async Task ComposedLiveContext_GatesContributors_FaultsOnNull_ExposesMutationContext_AndDisposesInputs()
    {
        var tenantKey = new LiveContextKey<string>("tenant");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var tenantSubject = new System.Reactive.Subjects.Subject<string>();
        var userDisposed = 0;
        var tenantDisposed = 0;
        var userObs = Observable.Create<ClaimsPrincipal>(o =>
        {
            var sub = userSubject.Subscribe(o);
            return System.Reactive.Disposables.Disposable.Create(() =>
            {
                Interlocked.Increment(ref userDisposed);
                sub.Dispose();
            });
        });
        var tenantObs = Observable.Create<string>(o =>
        {
            var sub = tenantSubject.Subscribe(o);
            return System.Reactive.Disposables.Disposable.Create(() =>
            {
                Interlocked.Increment(ref tenantDisposed);
                sub.Dispose();
            });
        });

        string? seenTenant = null;
        var source = new InMemoryLiveSource<Todo, int>(t => t.Id, request => request.Context.Get(tenantKey)!);
        source["t1"].Reset([new Todo(1, "t1 row")]);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userObs));
        services.AddLiveSet()
            .WithContext(tenantKey, _ => tenantObs)
            .AddTable<Todo, int>(t => t.Id, t => t
                .InMemory(source)
                .OnUpdate(ctx =>
                {
                    seenTenant = ctx.Context?.Get(tenantKey);
                    return Task.CompletedTask;
                }));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using (var scope = provider.CreateScope())
        {
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var rows = new Recorder<Todo, int>(table.Connect());

            userSubject.OnNext(TestIdentity.Principal("alice"));
            Assert.Empty(rows.Items); // waiting on tenant contributor

            tenantSubject.OnNext("t1");
            Assert.Equal([1], rows.Items.Keys);

            await table.Update(1, r => r with { Title = "edited" }).IsPersisted;
            Assert.Equal("t1", seenTenant);

            tenantSubject.OnNext(null!);
            Assert.Empty(rows.Items);
            Assert.NotNull(table.Error);
        }

        Assert.Equal(1, userDisposed);
        Assert.Equal(1, tenantDisposed);
    }

    [Fact]
    public async Task ComposedLiveContext_BlockedCreate_IsOvertakenByWorkspaceChange_AndFailClosesOnInputError()
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();
        using var enteredBobAlpha = new ManualResetEventSlim();
        using var releaseBobAlpha = new ManualResetEventSlim();
        using var enteredCarolBeta = new ManualResetEventSlim();
        using var releaseCarolBeta = new ManualResetEventSlim();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["bob:alpha"].Reset([new Todo(2, "bob-alpha")]);
        inner["bob:beta"].Reset([new Todo(3, "bob-beta")]);
        inner["carol:beta"].Reset([new Todo(4, "carol-beta")]);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t.Source(_ => new HookedFactory(
                inner,
                onCreate: key =>
                {
                    if (key == "bob:alpha")
                    {
                        enteredBobAlpha.Set();
                        releaseBobAlpha.Wait(TimeSpan.FromSeconds(10));
                    }
                    else if (key == "carol:beta")
                    {
                        enteredCarolBeta.Set();
                        releaseCarolBeta.Wait(TimeSpan.FromSeconds(10));
                    }
                },
                onDispose: null)));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var seenIds = new HashSet<int>();
        using var rows = new Recorder<Todo, int>(table.Connect(), items =>
        {
            lock (seenIds)
            {
                seenIds.UnionWith(items.Keys);
            }
        });

        userSubject.OnNext(TestIdentity.Principal("alice"));
        workspaceSubject.OnNext("alpha");
        Assert.Equal([1], rows.Items.Keys);

        // User change blocks in Create("bob:alpha"); workspace change on another thread must overtake it immediately.
        var userSwitch = Task.Run(() => userSubject.OnNext(TestIdentity.Principal("bob")));
        Assert.True(enteredBobAlpha.Wait(TimeSpan.FromSeconds(5)));

        workspaceSubject.OnNext("beta");
        Assert.Equal([3], rows.Items.Keys);

        releaseBobAlpha.Set();
        await AsyncAssert.Settled(userSwitch);
        Assert.Equal([3], rows.Items.Keys);
        lock (seenIds)
        {
            Assert.DoesNotContain(2, seenIds);
        }

        // Next user change blocks in Create("carol:beta"); input error must fail-close immediately while Create is blocked.
        var blockedSwitch = Task.Run(() => userSubject.OnNext(TestIdentity.Principal("carol")));
        Assert.True(enteredCarolBeta.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            workspaceSubject.OnError(new InvalidOperationException("workspace lost"));
            Assert.Empty(rows.Items);
            Assert.IsType<InvalidOperationException>(table.Error);
        }
        finally
        {
            releaseCarolBeta.Set();
        }

        await AsyncAssert.Settled(blockedSwitch);
        Assert.Empty(rows.Items);
        lock (seenIds)
        {
            Assert.DoesNotContain(4, seenIds);
        }
    }

    // Cursor PR #429 Round 3 & Round 4: if a row subscriber emits a newer context synchronously on the same thread during
    // FailAllTransactions rollback in OnContext, the outer OnContext must not overwrite the newer context/source, and
    // the outgoing rolled-back rows must stay in the cache until the newer source's Create installs.
    [Fact]
    public async Task OnContext_SameThreadSubscriberEmitsNewerContextDuringRollback_KeepsNewerSource()
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();
        var persistGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var createEntered = new ManualResetEventSlim();
        using var releaseCreate = new ManualResetEventSlim();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["bob:alpha"].Reset([new Todo(2, "bob-alpha")]);
        inner["bob:beta"].Reset([new Todo(3, "bob-beta")]);

        var factory = new HookedFactory(
            inner,
            onCreate: key =>
            {
                if (key == "bob:beta")
                {
                    createEntered.Set();
                    Assert.True(releaseCreate.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting to release bob:beta Create");
                }
            },
            onDispose: null);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .Source(_ => factory)
                .OnUpdate(_ => persistGate.Task));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var sawOptimistic = false;
        var switchedDuringRollback = false;
        var sawEmptyAfterInitialLoad = false;
        using var rows = new Recorder<Todo, int>(table.Connect(), items =>
        {
            if (sawOptimistic && items.Count == 0)
            {
                sawEmptyAfterInitialLoad = true;
            }

            if (items.TryGetValue(1, out var row))
            {
                if (row.Title == "optimistic")
                {
                    sawOptimistic = true;
                }
                else if (sawOptimistic && !switchedDuringRollback && row.Title == "alice-alpha")
                {
                    switchedDuringRollback = true;
                    workspaceSubject.OnNext("beta");
                }
            }
        });

        userSubject.OnNext(TestIdentity.Principal("alice"));
        workspaceSubject.OnNext("alpha");
        Assert.Equal([1], rows.Items.Keys);
        Assert.Equal("alice-alpha", rows.Items[1].Title);

        var pending = table.Update(1, r => r with { Title = "optimistic" });
        Assert.True(sawOptimistic);
        Assert.Equal(1, table.PendingCount);

        var switchTask = Task.Run(() => userSubject.OnNext(TestIdentity.Principal("bob")));
        try
        {
            Assert.True(createEntered.Wait(TimeSpan.FromSeconds(5)), "Expected bob:beta Create to start");
            Assert.True(switchedDuringRollback);
            Assert.False(sawEmptyAfterInitialLoad);
            Assert.Equal([1], rows.Items.Keys);
            Assert.Equal("alice-alpha", rows.Items[1].Title);
        }
        finally
        {
            releaseCreate.Set();
        }

        await switchTask;

        Assert.False(sawEmptyAfterInitialLoad);
        await Assert.ThrowsAnyAsync<Exception>(() => pending.IsPersisted);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("bob-beta", rows.Items[3].Title);
        Assert.False(table.Lookup(2).HasValue);
        Assert.True(table.Lookup(3).HasValue);

        persistGate.TrySetResult();
    }

    // Cursor PR #429 Round 5: a PendingCountChanged subscriber switching context during FailAllTransactions must
    // run after the rollback Recompute publishes the synced row, so the cache keeps alice:alpha (not empty) while Create blocks.
    [Fact]
    public async Task OnContext_PendingStatusSubscriberEmitsNewerContextDuringRollback_KeepsRolledBackRowsWhileCreateBlocks()
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();
        var persistGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var createEntered = new ManualResetEventSlim();
        using var releaseCreate = new ManualResetEventSlim();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["bob:alpha"].Reset([new Todo(2, "bob-alpha")]);
        inner["bob:beta"].Reset([new Todo(3, "bob-beta")]);

        var factory = new HookedFactory(
            inner,
            onCreate: key =>
            {
                if (key == "bob:beta")
                {
                    createEntered.Set();
                    Assert.True(releaseCreate.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting to release bob:beta Create");
                }
            },
            onDispose: null);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .Source(_ => factory)
                .OnUpdate(_ => persistGate.Task));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var sawPending = false;
        var switchedOnPendingDrop = false;
        var sawEmptyAfterInitialLoad = false;
        using var rows = new Recorder<Todo, int>(table.Connect(), items =>
        {
            if (sawPending && items.Count == 0)
            {
                sawEmptyAfterInitialLoad = true;
            }
        });
        using var pendingSub = table.PendingCountChanged.Subscribe(count =>
        {
            if (count > 0)
            {
                sawPending = true;
            }
            else if (sawPending && !switchedOnPendingDrop)
            {
                switchedOnPendingDrop = true;
                workspaceSubject.OnNext("beta");
            }
        });

        userSubject.OnNext(TestIdentity.Principal("alice"));
        workspaceSubject.OnNext("alpha");
        Assert.Equal([1], rows.Items.Keys);
        Assert.Equal("alice-alpha", rows.Items[1].Title);

        var pending = table.Update(1, r => r with { Title = "optimistic" });
        Assert.True(sawPending);
        Assert.Equal("optimistic", rows.Items[1].Title);

        var switchTask = Task.Run(() => userSubject.OnNext(TestIdentity.Principal("bob")));
        try
        {
            Assert.True(createEntered.Wait(TimeSpan.FromSeconds(5)), "Expected bob:beta Create to start");
            Assert.True(switchedOnPendingDrop);
            Assert.False(sawEmptyAfterInitialLoad);
            Assert.Equal([1], rows.Items.Keys);
            Assert.Equal("alice-alpha", rows.Items[1].Title);
        }
        finally
        {
            releaseCreate.Set();
        }

        await switchTask;

        Assert.False(sawEmptyAfterInitialLoad);
        await Assert.ThrowsAnyAsync<Exception>(() => pending.IsPersisted);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("bob-beta", rows.Items[3].Title);
        Assert.False(table.Lookup(2).HasValue);
        Assert.True(table.Lookup(3).HasValue);

        persistGate.TrySetResult();
    }

    [Fact]
    public async Task HandlerFault_PendingStatusSubscriberEmitsNewerContextDuringRollback_KeepsRolledBackRowsWhileCreateBlocks()
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();
        var persistGate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistGate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var createEntered = new ManualResetEventSlim();
        using var releaseCreate = new ManualResetEventSlim();
        using var switchedToBeta = new ManualResetEventSlim();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha"), new Todo(2, "alice-alpha-2")]);
        inner["alice:beta"].Reset([new Todo(3, "alice-beta")]);

        var factory = new HookedFactory(
            inner,
            onCreate: key =>
            {
                if (key == "alice:beta")
                {
                    createEntered.Set();
                    Assert.True(releaseCreate.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting to release alice:beta Create");
                }
            },
            onDispose: null);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .Source(_ => factory)
                .OnUpdate(ctx => ctx.Key == 1 ? persistGate1.Task : persistGate2.Task));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var sawTwoPending = false;
        var switchedOnPendingDrop = false;
        var sawEmptyAfterInitialLoad = false;
        using var rows = new Recorder<Todo, int>(table.Connect(), items =>
        {
            if (sawTwoPending && items.Count == 0)
            {
                sawEmptyAfterInitialLoad = true;
            }

            if (items.ContainsKey(3))
            {
                switchedToBeta.Set();
            }
        });
        using var items = new Recorder<LiveItem<Todo>, int>(table.ConnectWithMetadata());
        using var pendingSub = table.PendingCountChanged.Subscribe(count =>
        {
            if (count == 2)
            {
                sawTwoPending = true;
            }
            else if (sawTwoPending && !switchedOnPendingDrop && count < 2)
            {
                switchedOnPendingDrop = true;
                workspaceSubject.OnNext("beta");
            }
        });

        userSubject.OnNext(TestIdentity.Principal("alice"));
        workspaceSubject.OnNext("alpha");
        Assert.Equal([1, 2], rows.Items.Keys.Order());
        Assert.Equal("alice-alpha", rows.Items[1].Title);
        Assert.Equal("alice-alpha-2", rows.Items[2].Title);

        var pending1 = table.Update(1, r => r with { Title = "optimistic" });
        var pending2 = table.Update(2, r => r with { Title = "row2-optimistic" });
        Assert.True(sawTwoPending);
        Assert.Equal("optimistic", rows.Items[1].Title);
        Assert.Equal("row2-optimistic", rows.Items[2].Title);
        Assert.True(items.Items[1].IsOptimistic);
        Assert.True(items.Items[2].IsOptimistic);

        var failTask = Task.Run(() => persistGate1.SetException(new InvalidOperationException("boom")));
        try
        {
            Assert.True(createEntered.Wait(TimeSpan.FromSeconds(5)), "Expected alice:beta Create to start");
            Assert.True(switchedOnPendingDrop);
            Assert.False(sawEmptyAfterInitialLoad);
            Assert.Equal([1, 2], rows.Items.Keys.Order());
            Assert.Equal("alice-alpha", rows.Items[1].Title);
            Assert.Equal("alice-alpha", items.Items[1].Value.Title);
            Assert.False(items.Items[1].IsOptimistic);
            Assert.Equal("alice-alpha-2", rows.Items[2].Title);
            Assert.Equal("alice-alpha-2", items.Items[2].Value.Title);
            Assert.False(items.Items[2].IsOptimistic);
            Assert.Equal(LiveTransactionState.Failed, pending1.State);
            Assert.Equal(LiveTransactionState.Failed, pending2.State);
            Assert.Equal(0, table.PendingCount);
        }
        finally
        {
            releaseCreate.Set();
        }

        await failTask;

        Assert.True(switchedToBeta.Wait(TimeSpan.FromSeconds(5)), "Expected alice:beta rows to install");
        using (((LiveTable<Todo, int>)table).Scope.Enter())
        {
        }

        Assert.False(sawEmptyAfterInitialLoad);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => pending1.IsPersisted);
        Assert.Equal("boom", ex.Message);
        await Assert.ThrowsAsync<LiveContextChangedException>(() => pending2.IsPersisted);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("alice-beta", rows.Items[3].Title);
        Assert.False(table.Lookup(1).HasValue);
        Assert.False(table.Lookup(2).HasValue);
        Assert.True(table.Lookup(3).HasValue);

        persistGate2.TrySetResult();
    }

    [Fact]
    public async Task HandlerFaultDuringInFlightRecompute_PendingStatusSubscriberEmitsNewerContext_KeepsRolledBackRowsWhileCreateBlocks()
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();
        var persistGate = new TaskCompletionSource();
        using var createEntered = new ManualResetEventSlim();
        using var releaseCreate = new ManualResetEventSlim();
        using var switchedToBeta = new ManualResetEventSlim();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["alice:beta"].Reset([new Todo(3, "alice-beta")]);

        var factory = new HookedFactory(
            inner,
            onCreate: key =>
            {
                if (key == "alice:beta")
                {
                    createEntered.Set();
                    Assert.True(releaseCreate.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting to release alice:beta Create");
                }
            },
            onDispose: null);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .Source(_ => factory)
                .OnUpdate(_ => persistGate.Task));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var sawPending = false;
        var switchedOnPendingDrop = false;
        var sawEmptyAfterInitialLoad = false;
        using var rows = new Recorder<Todo, int>(table.Connect(), items =>
        {
            if (sawPending && items.Count == 0)
            {
                sawEmptyAfterInitialLoad = true;
            }

            if (items.ContainsKey(99))
            {
                persistGate.TrySetException(new InvalidOperationException("boom"));
            }

            if (items.ContainsKey(3))
            {
                switchedToBeta.Set();
            }
        });
        using var items = new Recorder<LiveItem<Todo>, int>(table.ConnectWithMetadata());
        using var pendingSub = table.PendingCountChanged.Subscribe(count =>
        {
            if (count > 0)
            {
                sawPending = true;
            }
            else if (sawPending && !switchedOnPendingDrop)
            {
                switchedOnPendingDrop = true;
                workspaceSubject.OnNext("beta");
            }
        });

        userSubject.OnNext(TestIdentity.Principal("alice"));
        workspaceSubject.OnNext("alpha");
        Assert.Equal([1], rows.Items.Keys);
        Assert.Equal("alice-alpha", rows.Items[1].Title);

        var pending = table.Update(1, r => r with { Title = "optimistic" });
        Assert.True(sawPending);
        Assert.Equal("optimistic", rows.Items[1].Title);
        Assert.True(items.Items[1].IsOptimistic);

        var upsertTask = Task.Run(() => inner["alice:alpha"].Upsert(new Todo(99, "trigger")));
        try
        {
            Assert.True(createEntered.Wait(TimeSpan.FromSeconds(5)), "Expected alice:beta Create to start");
            Assert.True(switchedOnPendingDrop);
            Assert.False(sawEmptyAfterInitialLoad);
            Assert.Equal("alice-alpha", rows.Items[1].Title);
            Assert.Equal("alice-alpha", items.Items[1].Value.Title);
            Assert.False(items.Items[1].IsOptimistic);
            Assert.Equal(LiveTransactionState.Failed, pending.State);
        }
        finally
        {
            releaseCreate.Set();
        }

        await upsertTask;

        Assert.True(switchedToBeta.Wait(TimeSpan.FromSeconds(5)), "Expected alice:beta rows to install");
        using (((LiveTable<Todo, int>)table).Scope.Enter())
        {
        }

        Assert.False(sawEmptyAfterInitialLoad);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => pending.IsPersisted);
        Assert.Equal("boom", ex.Message);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("alice-beta", rows.Items[3].Title);
        Assert.False(table.Lookup(1).HasValue);
        Assert.True(table.Lookup(3).HasValue);
    }

    [Fact]
    public async Task RowSubscriberEmitsNewerContextDuringRollbackWithSecondPendingUpdate_KeepsBothSyncedRowsWhileCreateBlocks()
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();
        var persistGate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistGate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var createEntered = new ManualResetEventSlim();
        using var releaseCreate = new ManualResetEventSlim();
        using var switchedToBeta = new ManualResetEventSlim();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha"), new Todo(2, "alice-alpha-2")]);
        inner["alice:beta"].Reset([new Todo(3, "alice-beta")]);

        var factory = new HookedFactory(
            inner,
            onCreate: key =>
            {
                if (key == "alice:beta")
                {
                    createEntered.Set();
                    Assert.True(releaseCreate.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting to release alice:beta Create");
                }
            },
            onDispose: null);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .Source(_ => factory)
                .OnUpdate(ctx => ctx.Key == 1 ? persistGate1.Task : persistGate2.Task));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var sawBothOptimistic = false;
        var switchedDuringRollback = false;
        var sawEmptyAfterInitialLoad = false;
        using var rows = new Recorder<Todo, int>(table.Connect(), items =>
        {
            if (sawBothOptimistic && items.Count == 0)
            {
                sawEmptyAfterInitialLoad = true;
            }

            if (items.TryGetValue(1, out var row1) && items.TryGetValue(2, out var row2))
            {
                if (row1.Title == "optimistic" && row2.Title == "row2-optimistic")
                {
                    sawBothOptimistic = true;
                }
                else if (sawBothOptimistic && !switchedDuringRollback && row1.Title == "alice-alpha")
                {
                    switchedDuringRollback = true;
                    workspaceSubject.OnNext("beta");
                }
            }

            if (items.ContainsKey(3))
            {
                switchedToBeta.Set();
            }
        });
        using var items = new Recorder<LiveItem<Todo>, int>(table.ConnectWithMetadata());

        userSubject.OnNext(TestIdentity.Principal("alice"));
        workspaceSubject.OnNext("alpha");
        Assert.Equal([1, 2], rows.Items.Keys.Order());

        var pending1 = table.Update(1, r => r with { Title = "optimistic" });
        var pending2 = table.Update(2, r => r with { Title = "row2-optimistic" });
        Assert.True(sawBothOptimistic);

        var failTask = Task.Run(() => persistGate1.SetException(new InvalidOperationException("boom")));
        try
        {
            Assert.True(createEntered.Wait(TimeSpan.FromSeconds(5)), "Expected alice:beta Create to start");
            Assert.True(switchedDuringRollback);
            Assert.False(sawEmptyAfterInitialLoad);
            Assert.Equal([1, 2], rows.Items.Keys.Order());
            Assert.Equal("alice-alpha", rows.Items[1].Title);
            Assert.False(items.Items[1].IsOptimistic);
            Assert.Equal("alice-alpha-2", rows.Items[2].Title);
            Assert.False(items.Items[2].IsOptimistic);
            Assert.Equal(LiveTransactionState.Failed, pending1.State);
            Assert.Equal(LiveTransactionState.Failed, pending2.State);
            Assert.Equal(0, table.PendingCount);
        }
        finally
        {
            releaseCreate.Set();
        }

        await failTask;

        Assert.True(switchedToBeta.Wait(TimeSpan.FromSeconds(5)), "Expected alice:beta rows to install");
        using (((LiveTable<Todo, int>)table).Scope.Enter())
        {
        }

        Assert.False(sawEmptyAfterInitialLoad);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => pending1.IsPersisted);
        Assert.Equal("boom", ex.Message);
        await Assert.ThrowsAsync<LiveContextChangedException>(() => pending2.IsPersisted);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("alice-beta", rows.Items[3].Title);

        persistGate2.TrySetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerFinishesAndSwitchesContextInSameUpsertCallback_PublishesSyncedRowBeforeTerminalStateWhileCreateBlocks(bool succeed)
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();
        var persistGate = new TaskCompletionSource();
        using var createEntered = new ManualResetEventSlim();
        using var releaseCreate = new ManualResetEventSlim();
        using var switchedToBeta = new ManualResetEventSlim();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["alice:beta"].Reset([new Todo(3, "alice-beta")]);

        var factory = new HookedFactory(
            inner,
            onCreate: key =>
            {
                if (key == "alice:beta")
                {
                    createEntered.Set();
                    Assert.True(releaseCreate.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting to release alice:beta Create");
                }
            },
            onDispose: null);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .Source(_ => factory)
                .OnUpdate(_ => persistGate.Task));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        LiveTransaction? pending = null;
        LiveTransactionState? stateRightAfterHandlerResolved = null;
        var sawEmptyAfterInitialLoad = false;
        using var rows = new Recorder<Todo, int>(table.Connect(), items =>
        {
            if (pending is not null && items.Count == 0)
            {
                sawEmptyAfterInitialLoad = true;
            }

            if (items.ContainsKey(99) && stateRightAfterHandlerResolved is null)
            {
                if (succeed)
                {
                    persistGate.TrySetResult();
                }
                else
                {
                    persistGate.TrySetException(new InvalidOperationException("boom"));
                }

                stateRightAfterHandlerResolved = pending!.State;
                workspaceSubject.OnNext("beta");
            }

            if (items.ContainsKey(3))
            {
                switchedToBeta.Set();
            }
        });
        using var items = new Recorder<LiveItem<Todo>, int>(table.ConnectWithMetadata());

        userSubject.OnNext(TestIdentity.Principal("alice"));
        workspaceSubject.OnNext("alpha");
        Assert.Equal([1], rows.Items.Keys);
        Assert.Equal("alice-alpha", rows.Items[1].Title);

        pending = table.Update(1, r => r with { Title = "optimistic" });
        Assert.Equal("optimistic", rows.Items[1].Title);
        Assert.True(items.Items[1].IsOptimistic);

        var upsertTask = Task.Run(() => inner["alice:alpha"].Upsert(new Todo(99, "trigger")));
        try
        {
            Assert.True(createEntered.Wait(TimeSpan.FromSeconds(5)), "Expected alice:beta Create to start");
            Assert.Equal(LiveTransactionState.Persisting, stateRightAfterHandlerResolved);
            Assert.False(sawEmptyAfterInitialLoad);
            Assert.Equal("alice-alpha", rows.Items[1].Title);
            Assert.Equal("alice-alpha", items.Items[1].Value.Title);
            Assert.False(items.Items[1].IsOptimistic);
            Assert.Equal(succeed ? LiveTransactionState.Completed : LiveTransactionState.Failed, pending.State);
            Assert.Equal(0, table.PendingCount);
        }
        finally
        {
            releaseCreate.Set();
        }

        await upsertTask;

        Assert.True(switchedToBeta.Wait(TimeSpan.FromSeconds(5)), "Expected alice:beta rows to install");
        using (((LiveTable<Todo, int>)table).Scope.Enter())
        {
        }

        Assert.False(sawEmptyAfterInitialLoad);
        if (succeed)
        {
            await pending.IsPersisted;
        }
        else
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => pending.IsPersisted);
            Assert.Equal("boom", ex.Message);
        }

        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("alice-beta", rows.Items[3].Title);
        Assert.False(table.Lookup(1).HasValue);
        Assert.True(table.Lookup(3).HasValue);
    }

    private sealed class SubjectLiveUser(IObservable<ClaimsPrincipal> user) : ILiveUser
    {
        public IObservable<ClaimsPrincipal> User { get; } = user;
    }

    private sealed class ThrowingComparer(Func<bool> armed) : IEqualityComparer<Todo>
    {
        public bool Equals(Todo? x, Todo? y) => armed() ? throw new InvalidOperationException("comparer bug") : EqualityComparer<Todo>.Default.Equals(x, y);

        public int GetHashCode(Todo obj) => obj.GetHashCode();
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
            Func<LiveSourceRequest, string>? keyForRequest,
            Action<string>? onCreate = null,
            Action<string>? onDispose = null,
            Action<LiveTableBuilder<Todo, int>>? configure = null)
        {
            var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, keyForRequest);
            var factory = new HookedFactory(inner, onCreate, onDispose);
            var services = new ServiceCollection();
            services.AddScoped<TestIdentity>();
            services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t =>
            {
                t.Source(_ => factory);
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

        /// <summary>How many tables are subscribed to <paramref name="key"/>'s sync.</summary>
        public int RefCount(string key) => Source[key].SubscriberCount;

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
                manualIdentity ? Identity : new FixedLiveContext(),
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
        public bool IsRequestDependent => inner.IsRequestDependent;

        public LiveSourceRef Resolve(LiveSourceRequest request) => inner.Resolve(request);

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

}
