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

    // FINDING 4 (leak, spec §4.1/§8.2): disposing a table re-entrantly while it is attaching must still dispose the
    // source that attach created.
    [Fact]
    public void DisposeDuringAttach_MustReleaseTheSource()
    {
        RigScope? scope = null;
        using var rig = Rig.Create(keyForRequest: null, onCreate: _ => scope!.Dispose());
        rig.Source.Default.Reset([new Todo(1, "A")]);
        scope = rig.CreateScope(manualIdentity: false);

        using var sub = scope.Todos.Connect().Subscribe(_ => { });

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

    // FINDING 8 (security, spec §4.4): a mutation attempted re-entrantly after the principal has changed but before the
    // new source is installed must not apply against the previous user's rows under the new user.
    [Fact]
    public void MutationDuringIdentitySwitch_MustNotWriteThePreviousUsersRow()
    {
        RigScope? scope = null;
        Exception? error = null;
        using var rig = Rig.Create(
            request => request.Context.User.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    error = Record.Exception(() => scope!.Todos.Update(1, todo => todo with { Title = "bob wrote this" }));
                }
            },
            configure: t => t.OnUpdate(_ => Task.CompletedTask));
        rig.Source["alice"].Reset([new Todo(1, "alice's secret")]);
        scope = rig.CreateScope();
        using var _ = scope;
        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        scope.Identity.Set(TestIdentity.Principal("bob"));

        Assert.IsType<InvalidOperationException>(error);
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
        var identity = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var disposed = new List<string>();
        using var rig = Rig.Create(
            request => request.Context.User.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    identity.OnNext(TestIdentity.Principal("carol"));
                }
            },
            onDispose: disposed.Add);
        rig.Source["alice"].Reset([new Todo(1, "alice")]);
        rig.Source["bob"].Reset([new Todo(2, "bob")]);
        rig.Source["carol"].Reset([new Todo(3, "carol")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            new SubjectContext(identity),
            scope.ServiceProvider,
            TimeProvider.System);
        var seen = new HashSet<int>();
        using var rows = new Recorder<Todo, int>(table.Connect(), items => seen.UnionWith(items.Keys));
        identity.OnNext(TestIdentity.Principal("alice"));
        Assert.Equal([1], rows.Items.Keys);

        identity.OnNext(TestIdentity.Principal("bob"));

        Assert.DoesNotContain(2, seen);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Contains("alice", disposed);
        Assert.Contains("bob", disposed);
        Assert.Equal(0, rig.RefCount("alice"));
        Assert.Equal(0, rig.RefCount("bob"));
        Assert.Equal(1, rig.RefCount("carol"));
    }

    private sealed class SubjectContext(IObservable<ClaimsPrincipal> user) : ILiveContext
    {
        public IObservable<LiveContext> Context { get; } = user.Select(principal => new LiveContext(principal));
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

    // Cursor (PR #431, FetchLiveSource.cs): a factory recorded per-context state in Resolve, which runs before the table
    // decides the delivery is current, so an overtaken context still reached the shared pull.
    [Fact]
    public void OnlyAnAcceptedResolve_ReachesTheFactory()
    {
        var accepted = new List<string>();
        var context = new DirectContext();
        using var rig = Rig.Create(request => request.Context.User.Identity!.Name!, onAccepted: source => accepted.Add(source.Key));
        rig.Source["alice"].Reset([new Todo(1, "alice")]);
        rig.Source["bob"].Reset([new Todo(2, "bob")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            context,
            scope.ServiceProvider,
            TimeProvider.System);
        using var rows = new Recorder<Todo, int>(table.Connect());
        context.Emit(new LiveContext(TestIdentity.Principal("bob")) { Sequence = 2 });
        context.Emit(new LiveContext(TestIdentity.Principal("alice")) { Sequence = 1 }); // overtaken
        context.Emit(new LiveContext(TestIdentity.Principal("bob")) { Sequence = 3 }); // a refresh: same ref, accepted again
        context.Fail(new InvalidOperationException("context down"));
        context.Emit(new LiveContext(TestIdentity.Principal("alice")) { Sequence = 4 }); // after the stream failed
        Assert.Equal(["bob", "bob"], accepted);

        table.Dispose();
        context.Emit(new LiveContext(TestIdentity.Principal("alice")) { Sequence = 5 });
        Assert.Equal(["bob", "bob"], accepted);
    }

    /// <summary>Invokes subscribers directly on the caller thread.</summary>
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
        var source = new InMemoryLiveSource<FixedTodo, int>(t => t.Id);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<FixedTodo, int>(t => t.Id, b => b.InMemory(source).OnUpdate(_ => gate.Task));
        await using var provider = services.BuildServiceProvider();
        source.Default.Reset([new FixedTodo(1, "A")]);
        using var scope = provider.CreateScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<FixedTodo, int>>();
        using var rows = new Recorder<FixedTodo, int>(todos.Connect());
        var tx = todos.Update(1, t => t.With(id: t.Title == "moved" ? 2 : 1, done: true));
        Assert.True(rows.Items[1].Done);

        source.Default.Upsert(new FixedTodo(1, "moved"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new FixedTodo(1, "moved"), rows.Items[1]);
        Assert.Equal(0, todos.PendingCount);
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

    // Cursor (PR #392, LiveTable.cs:979): a thrown Attach for a principal that was re-entrantly superseded must not
    // clear the view or surface the abandoned error.
    [Fact]
    public void ThrownAttachForAnAbandonedPrincipal_DoesNotSurfaceStaleError()
    {
        var identity = new DirectContext();
        using var rig = Rig.Create(
            request => request.Context.User.Identity!.Name!,
            onCreate: key =>
            {
                if (key == "bob")
                {
                    identity.Emit(TestIdentity.Principal("carol"));
                    throw new InvalidOperationException("bob create failed");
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

        identity.Emit(TestIdentity.Principal("bob"));

        Assert.False(sawEmpty);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("carol", rows.Items[3].Title);
        Assert.Null(table.Error);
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

    [Fact]
    public void NextPrincipalAfterFailClosed_NeverAppliesVisibleWhenToPreviousSource()
    {
        var fault = new InvalidOperationException("identity failed");
        var identity = new DirectContext();
        using var rig = Rig.Create(
            request => request.Context.User.Identity?.Name == "bad" ? throw fault : request.Context.User.Identity!.Name!,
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
        var sawPlanted = false;
        using var rows = new Recorder<Todo, int>(table.Connect(), items => sawPlanted |= items.ContainsKey(2));
        Assert.Equal([1], rows.Items.Keys);

        identity.Emit(TestIdentity.Principal("bad"));
        Assert.Empty(rows.Items);
        Assert.Same(fault, table.Error);

        identity.Emit(TestIdentity.Principal("carol"));
        identity.Emit(TestIdentity.Principal("carol", admin: true));
        Assert.False(sawPlanted);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("carol real", rows.Items[3].Title);
        Assert.Null(table.Error);
    }

    [Fact]
    public void ReturningToPreviousPrincipalAfterFailClosed_RestoresViewAndSync()
    {
        var fault = new InvalidOperationException("identity failed");
        var identity = new DirectContext();
        using var rig = Rig.Create(
            request => request.Context.User.Identity?.Name == "bad" ? throw fault : request.Context.User.Identity!.Name!);

        rig.Source["alice"].Reset([new Todo(1, "alice one"), new Todo(2, "alice two")]);
        using var scope = rig.Root.CreateScope();
        using var table = new LiveTable<Todo, int>(
            scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>(),
            identity,
            scope.ServiceProvider,
            TimeProvider.System);

        identity.Emit(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(table.Connect());
        Assert.Equal([1, 2], rows.Items.Keys.OrderBy(k => k));

        identity.Emit(TestIdentity.Principal("bad"));
        Assert.Empty(rows.Items);

        identity.Emit(TestIdentity.Principal("alice"));
        Assert.Equal([1, 2], rows.Items.Keys.OrderBy(k => k));
        Assert.Equal("alice one", table.Lookup(1).Value.Title);
        Assert.Equal("alice two", table.Lookup(2).Value.Title);
        Assert.True(table.IsSynced);
        Assert.Null(table.Error);
        Assert.Equal(1, rig.RefCount("alice"));

        rig.Source["alice"].Upsert(new Todo(1, "alice one edited"));
        Assert.Equal("alice one edited", rows.Items[1].Title);
        Assert.Equal("alice two", rows.Items[2].Title);
    }

    [Fact]
    public void ReturningToPreviousPrincipalWithChangedClaimsAfterFailClosed_RecomputesVisibility()
    {
        var fault = new InvalidOperationException("identity failed");
        var identity = new DirectContext();
        using var rig = Rig.Create(
            request => request.Context.User.Identity?.Name == "bad" ? throw fault : request.Context.User.Identity!.Name!,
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

        identity.Emit(TestIdentity.Principal("bad"));
        Assert.Empty(rows.Items);

        identity.Emit(TestIdentity.Principal("alice"));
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
    public void ComposedLiveContext_SwitchesAcrossUserAndWorkspace_AndFailClosesOnInputError()
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["bob:alpha"].Reset([new Todo(2, "bob-alpha")]);
        inner["bob:beta"].Reset([new Todo(3, "bob-beta")]);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t.InMemory(inner));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var rows = new Recorder<Todo, int>(table.Connect());

        userSubject.OnNext(TestIdentity.Principal("alice"));
        workspaceSubject.OnNext("alpha");
        Assert.Equal([1], rows.Items.Keys);

        userSubject.OnNext(TestIdentity.Principal("bob"));
        Assert.Equal([2], rows.Items.Keys);
        Assert.Equal(0, inner["alice:alpha"].SubscriberCount);
        Assert.Equal(1, inner["bob:alpha"].SubscriberCount);

        workspaceSubject.OnNext("beta");
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal(0, inner["bob:alpha"].SubscriberCount);
        Assert.Equal(1, inner["bob:beta"].SubscriberCount);

        workspaceSubject.OnError(new InvalidOperationException("workspace lost"));
        Assert.Empty(rows.Items);
        Assert.IsType<InvalidOperationException>(table.Error);
        Assert.Equal(0, inner["bob:beta"].SubscriberCount);
    }

    // Cursor PR #429 Round 3 & Round 4: if a row subscriber emits a newer context synchronously on the same thread during
    // FailAllTransactions rollback in OnContext, the outer OnContext must not overwrite the newer context/source, and
    // the view must switch without an empty flash.
    [Fact]
    public async Task OnContext_SameThreadSubscriberEmitsNewerContextDuringRollback_KeepsNewerSource()
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();
        var persistGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["bob:alpha"].Reset([new Todo(2, "bob-alpha")]);
        inner["bob:beta"].Reset([new Todo(3, "bob-beta")]);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .InMemory(inner)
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

        userSubject.OnNext(TestIdentity.Principal("bob"));

        Assert.True(switchedDuringRollback);
        Assert.False(sawEmptyAfterInitialLoad);
        await Assert.ThrowsAsync<LiveContextChangedException>(() => pending.IsPersisted);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("bob-beta", rows.Items[3].Title);
        Assert.False(table.Lookup(2).HasValue);
        Assert.True(table.Lookup(3).HasValue);

        persistGate.TrySetResult();
    }

    // Cursor PR #429 Round 5: a PendingCountChanged subscriber switching context during FailAllTransactions must
    // run after the rollback Recompute publishes the synced row and switch cleanly to the newer source without an empty flash.
    [Fact]
    public async Task OnContext_PendingStatusSubscriberEmitsNewerContextDuringRollback_KeepsNewerSource()
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();
        var persistGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["bob:alpha"].Reset([new Todo(2, "bob-alpha")]);
        inner["bob:beta"].Reset([new Todo(3, "bob-beta")]);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .InMemory(inner)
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

        userSubject.OnNext(TestIdentity.Principal("bob"));

        Assert.True(switchedOnPendingDrop);
        Assert.False(sawEmptyAfterInitialLoad);
        await Assert.ThrowsAsync<LiveContextChangedException>(() => pending.IsPersisted);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("bob-beta", rows.Items[3].Title);
        Assert.False(table.Lookup(2).HasValue);
        Assert.True(table.Lookup(3).HasValue);

        persistGate.TrySetResult();
    }

    // Cursor PR #429 (bc-c3ad6c05): if a handler completes during an in-flight RecomputeCore callback and that same
    // callback disposes the scope/table, the completed transaction's IsPersisted task must still resolve.
    [Fact]
    public async Task InFlightRecompute_HandlerCompletesAndCallbackDisposesScope_StillCompletesIsPersisted()
    {
        var persistGate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => persistGate.Task));
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var scope = host.CreateScope();
        IDisposable? sub = null;
        sub = scope.Todos.Connect().Subscribe(changes =>
        {
            if (changes.Any(c => c.Key == 99))
            {
                persistGate.TrySetResult();
                sub!.Dispose();
                scope.Dispose();
            }
        });

        var tx = scope.Todos.Update(1, t => t with { Title = "B" });
        host.Todos.Default.Upsert(new Todo(99, "trigger"));

        await tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LiveTransactionState.Completed, tx.State);
    }

    // Cursor PR #429 (bc-006a8bf0, bc-43212a5b, bc-75a472e6): a mutation attempted from a subscriber notified during
    // FailAllTransactions's rollback publish must be rejected without throwing out of the callback (so direct Connect,
    // Watch, and DynamicData operators like Connect().Filter all stay subscribed as the sole holder), Lookup must still
    // see the current row during that rollback publish, the new source must be created and observed by that same
    // subscription, and Error must end null.
    [Theory]
    [InlineData("connect")]
    [InlineData("filter")]
    [InlineData("watch")]
    public async Task ContextSwitch_MutationInRollbackSubscriber_KeepsOperatorSubscriptionsAndInstallsNewSource(string subscriberKind)
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();
        var persistGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["alice:beta"].Reset([new Todo(3, "alice-beta")]);

        var insertHandlerCalled = false;
        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .InMemory(inner)
                .OnInsert(_ =>
                {
                    insertHandlerCalled = true;
                    return persistGate.Task;
                })
                .OnUpdate(_ => persistGate.Task));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var sawOptimistic = false;
        var attemptedSneakyInsert = false;
        LiveTransaction? sneakyTx = null;
        DynamicData.Kernel.Optional<Todo> lookupDuringRollback = default;
        List<DynamicData.Kernel.Optional<Todo>> watched = [];
        Recorder<Todo, int>? rows = null;
        IDisposable? watchSub = null;

        if (subscriberKind == "watch")
        {
            watchSub = table.Watch(1).Subscribe(opt =>
            {
                watched.Add(opt);
                if (opt.HasValue)
                {
                    if (opt.Value.Title == "optimistic")
                    {
                        sawOptimistic = true;
                    }
                    else if (sawOptimistic && !attemptedSneakyInsert && opt.Value.Title == "alice-alpha")
                    {
                        attemptedSneakyInsert = true;
                        lookupDuringRollback = table.Lookup(1);
                        sneakyTx = table.Insert(new Todo(50, "sneaky"));
                    }
                }
            });
        }
        else
        {
            var stream = subscriberKind == "filter"
                ? table.Connect().Filter(static _ => true)
                : table.Connect();
            rows = new Recorder<Todo, int>(stream, items =>
            {
                if (items.TryGetValue(1, out var row))
                {
                    if (row.Title == "optimistic")
                    {
                        sawOptimistic = true;
                    }
                    else if (sawOptimistic && !attemptedSneakyInsert && row.Title == "alice-alpha")
                    {
                        attemptedSneakyInsert = true;
                        lookupDuringRollback = table.Lookup(1);
                        sneakyTx = table.Insert(new Todo(50, "sneaky"));
                    }
                }
            });
        }

        try
        {
            userSubject.OnNext(TestIdentity.Principal("alice"));
            workspaceSubject.OnNext("alpha");
            if (rows is not null)
            {
                Assert.Equal([1], rows.Items.Keys);
            }
            else
            {
                Assert.True(watched[^1].HasValue);
                Assert.Equal("alice-alpha", watched[^1].Value.Title);
            }

            var pending = table.Update(1, r => r with { Title = "optimistic" });
            Assert.True(sawOptimistic);

            workspaceSubject.OnNext("beta");

            Assert.True(attemptedSneakyInsert);
            Assert.True(lookupDuringRollback.HasValue);
            Assert.Equal("alice-alpha", lookupDuringRollback.Value.Title);
            Assert.NotNull(sneakyTx);
            Assert.Equal(LiveTransactionState.Failed, sneakyTx!.State);
            await Assert.ThrowsAsync<LiveContextChangedException>(() => sneakyTx.IsPersisted);
            Assert.False(insertHandlerCalled);
            await Assert.ThrowsAsync<LiveContextChangedException>(() => pending.IsPersisted);
            Assert.Equal(0, table.PendingCount);
            Assert.Equal(0, inner["alice:alpha"].SubscriberCount);
            Assert.Equal(1, inner["alice:beta"].SubscriberCount);
            Assert.False(table.Lookup(50).HasValue);
            Assert.Null(table.Error);

            if (rows is not null)
            {
                Assert.Equal([3], rows.Items.Keys);
                Assert.Equal("alice-beta", rows.Items[3].Title);
            }
            else
            {
                Assert.False(watched[^1].HasValue);
            }
        }
        finally
        {
            rows?.Dispose();
            watchSub?.Dispose();
            persistGate.TrySetResult();
        }
    }

    // Cursor PR #429 (bc-006a8bf0, Hole 2): if a PendingCountChanged or row subscriber switches context during Mutate,
    // FailAllTransactions has already failed the staged transaction, so Mutate must not invoke the handler afterwards.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mutate_SubscriberSwitchesContext_SkipsHandlerAndLeavesTransactionFailed(bool switchFromRowSubscriber)
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["alice:beta"].Reset([new Todo(3, "alice-beta")]);

        var handlerInvocations = 0;
        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .InMemory(inner)
                .OnUpdate(_ =>
                {
                    Interlocked.Increment(ref handlerInvocations);
                    return Task.CompletedTask;
                }));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var switched = false;
        using var rows = new Recorder<Todo, int>(table.Connect(), items =>
        {
            if (switchFromRowSubscriber && !switched && items.TryGetValue(1, out var r) && r.Title == "optimistic")
            {
                switched = true;
                workspaceSubject.OnNext("beta");
            }
        });
        userSubject.OnNext(TestIdentity.Principal("alice"));
        workspaceSubject.OnNext("alpha");
        Assert.Equal([1], rows.Items.Keys);

        using var pendingSub = table.PendingCountChanged.Subscribe(count =>
        {
            if (!switchFromRowSubscriber && count == 1 && !switched)
            {
                switched = true;
                workspaceSubject.OnNext("beta");
            }
        });

        var tx = table.Update(1, r => r with { Title = "optimistic" });

        Assert.True(switched);
        Assert.Equal(0, handlerInvocations);
        Assert.Equal(LiveTransactionState.Failed, tx.State);
        await Assert.ThrowsAsync<LiveContextChangedException>(() => tx.IsPersisted);
        Assert.Equal(0, table.PendingCount);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal("alice-beta", rows.Items[3].Title);
    }

    // Cursor PR #429 (bc-c673f666): when the sole subscriber (Connect, Connect().Filter, or Watch) receiving a newly
    // installed source's rows emits a newer context value and then immediately calls Insert, ComposedLiveContext must
    // deliver the newer context before OnNext returns, Mutate must reject the insert with a LiveContextChangedException-
    // faulted transaction (never invoking the handler or detaching AutoDetachObserver), and the table must end on the
    // newest source with Error == null.
    [Theory]
    [InlineData("connect")]
    [InlineData("filter")]
    [InlineData("watch")]
    public async Task ContextSwitch_NewSourceSubscriberEmitsNewerContextBeforeMutating_RejectsMutationAndInstallsLatestSource(string subscriberKind)
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["alice:beta"].Reset([new Todo(3, "alice-beta")]);
        inner["alice:gamma"].Reset([new Todo(4, "alice-gamma")]);

        var insertHandlerInvocations = 0;
        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t
                .InMemory(inner)
                .OnInsert(_ =>
                {
                    Interlocked.Increment(ref insertHandlerInvocations);
                    return Task.CompletedTask;
                }));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var switchedToGamma = false;
        LiveTransaction? sneakyTx = null;
        List<DynamicData.Kernel.Optional<Todo>> watched = [];
        Recorder<Todo, int>? rows = null;
        IDisposable? watchSub = null;

        if (subscriberKind == "watch")
        {
            watchSub = table.Watch(3).Subscribe(opt =>
            {
                watched.Add(opt);
                if (!switchedToGamma && opt.HasValue && opt.Value.Title == "alice-beta")
                {
                    switchedToGamma = true;
                    workspaceSubject.OnNext("gamma");
                    sneakyTx = table.Insert(new Todo(50, "sneaky"));
                }
            });
        }
        else
        {
            var stream = subscriberKind == "filter"
                ? table.Connect().Filter(static _ => true)
                : table.Connect();
            rows = new Recorder<Todo, int>(stream, items =>
            {
                if (!switchedToGamma && items.TryGetValue(3, out var row) && row.Title == "alice-beta")
                {
                    switchedToGamma = true;
                    workspaceSubject.OnNext("gamma");
                    sneakyTx = table.Insert(new Todo(50, "sneaky"));
                }
            });
        }

        try
        {
            userSubject.OnNext(TestIdentity.Principal("alice"));
            workspaceSubject.OnNext("alpha");
            workspaceSubject.OnNext("beta");

            Assert.True(switchedToGamma);
            Assert.NotNull(sneakyTx);
            Assert.Equal(0, insertHandlerInvocations);
            Assert.Equal(LiveTransactionState.Failed, sneakyTx!.State);
            await Assert.ThrowsAsync<LiveContextChangedException>(() => sneakyTx.IsPersisted);
            Assert.Equal(0, table.PendingCount);
            Assert.Equal(0, inner["alice:alpha"].SubscriberCount);
            Assert.Equal(0, inner["alice:beta"].SubscriberCount);
            Assert.Equal(1, inner["alice:gamma"].SubscriberCount);
            Assert.False(table.Lookup(50).HasValue);
            Assert.True(table.Lookup(4).HasValue);
            Assert.Null(table.Error);

            if (rows is not null)
            {
                Assert.Equal([4], rows.Items.Keys);
                Assert.Equal("alice-gamma", rows.Items[4].Title);
            }
            else
            {
                Assert.False(watched[^1].HasValue);
            }
        }
        finally
        {
            rows?.Dispose();
            watchSub?.Dispose();
        }
    }

    // Cursor PR #429 (bc-7dd042c7): direct external subscribers on ILiveContext.Context must not have OnNext or OnError
    // re-entered on the same stack when they emit a newer context value (or fault) inside OnNext, while LiveTable still
    // applies the newer context immediately on its own slot.
    [Fact]
    public void ComposedLiveContext_ExternalSubscriberEmittingInsideOnNext_DeliversAfterOuterOnNextReturns()
    {
        var workspaceKey = new LiveContextKey<string>("workspace");
        var userSubject = new System.Reactive.Subjects.Subject<ClaimsPrincipal>();
        var workspaceSubject = new System.Reactive.Subjects.Subject<string>();

        var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, req => $"{req.Context.User.Identity?.Name}:{req.Context.Get(workspaceKey)}");
        inner["alice:alpha"].Reset([new Todo(1, "alice-alpha")]);
        inner["alice:beta"].Reset([new Todo(3, "alice-beta")]);

        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new SubjectLiveUser(userSubject));
        services.AddLiveSet()
            .WithContext(workspaceKey, _ => workspaceSubject)
            .AddTable<Todo, int>(t => t.Id, t => t.InMemory(inner));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var rows = new Recorder<Todo, int>(table.Connect());

        var liveContext = scope.ServiceProvider.GetRequiredService<ILiveContext>();
        string? applied = null;
        var inOnNext = false;
        var overlappedError = false;
        Exception? seenError = null;
        using var sub = liveContext.Context.Subscribe(
            ctx =>
            {
                inOnNext = true;
                var ws = ctx.Get(workspaceKey);
                if (ws == "alpha")
                {
                    workspaceSubject.OnNext("beta");
                }
                else if (ws == "gamma")
                {
                    workspaceSubject.OnNext(null!);
                }

                applied = ws;
                inOnNext = false;
            },
            err =>
            {
                overlappedError = inOnNext;
                seenError = err;
            });

        userSubject.OnNext(TestIdentity.Principal("alice"));
        workspaceSubject.OnNext("alpha");

        Assert.Equal("beta", applied);
        Assert.Equal([3], rows.Items.Keys);
        Assert.Equal(1, inner["alice:beta"].SubscriberCount);

        workspaceSubject.OnNext("gamma");
        Assert.Equal("gamma", applied);
        Assert.False(overlappedError);
        Assert.NotNull(seenError);
        Assert.Empty(rows.Items);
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
            Action<LiveTableBuilder<Todo, int>>? configure = null,
            Action<LiveSourceRef>? onAccepted = null)
        {
            var inner = new InMemoryLiveSource<Todo, int>(t => t.Id, keyForRequest);
            var factory = new HookedFactory(inner, onCreate, onDispose, onAccepted);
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

    private sealed class HookedFactory(
        InMemoryLiveSource<Todo, int> inner,
        Action<string>? onCreate,
        Action<string>? onDispose,
        Action<LiveSourceRef>? onAccepted = null)
        : ILiveSourceFactory<Todo, int>
    {
        public bool IsRequestDependent => inner.IsRequestDependent;

        public LiveSourceRef Resolve(LiveSourceRequest request) => inner.Resolve(request);

        public void OnAccepted(LiveSourceRef source) => onAccepted?.Invoke(source);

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
