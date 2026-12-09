using System.Reactive.Linq;
using DynamicData;

namespace LiveSet.Tests;

/// <summary>
/// The scope's gate is always taken before any lock a table's observers can be called under (a DynamicData cache's,
/// the identity stream's), so a callback that reads another table never waits on a gate holder that waits on it.
/// </summary>
public sealed class GateLockOrderTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ACrossTableLookup_InAFirstSnapshot_DoesNotDeadlockWithADelivery()
    {
        var host = Host.Create();
        var scope = host.CreateScope();
        var todos = scope.Todos;
        var projects = scope.Projects;
        var gate = ((LiveTable<Todo, int>)todos).Scope;
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 7)]);
        host.Projects.Default.Reset([new Project(7, "p")]);
        var warmTodos = todos.Connect().Subscribe();
        var warmProjects = projects.Connect().Subscribe();
        await WaitUntil(() => todos.IsSynced && projects.IsSynced);

        using var inSnapshot = new ManualResetEventSlim();
        using var holding = new ManualResetEventSlim();

        // Y: a query whose first snapshot reads another table.
        var reader = Task.Run(() =>
        {
            using var query = todos.Connect()
                .Transform(t =>
                {
                    inSnapshot.Set();
                    if (holding.Wait(TimeSpan.FromMilliseconds(500)))
                    {
                        Thread.Sleep(200); // let the holder reach the cache
                    }

                    return projects.Lookup(t.ProjectId).HasValue;
                })
                .Subscribe();
        });

        // X: holds the gate and applies a todos batch, which edits the todos cache.
        Assert.True(inSnapshot.Wait(Timeout));
        var writer = Task.Run(() =>
        {
            using (gate.Enter())
            {
                holding.Set();
                host.Todos.Default.Upsert(new Todo(2, "b"));
            }
        });

        await Completes(Task.WhenAll(reader, writer), warmTodos, warmProjects, scope, host);
    }

    [Fact]
    public async Task ASubscriptionInsideTheGate_DoesNotDeadlockWithAUserChange()
    {
        var host = Host.Create(userDependent: true, manualIdentity: true);
        var scope = host.CreateScope();
        var todos = scope.Todos;
        var projects = scope.Projects;
        var gate = ((LiveTable<Todo, int>)todos).Scope;
        scope.Identity.Set(TestIdentity.Principal("ada"));
        var warmTodos = todos.Connect().Subscribe();
        await WaitUntil(() => host.Todos["ada"].SubscriberCount > 0);

        using var holding = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        // B: holds the gate (say, a render callback) and then starts another table, which subscribes to the identity.
        var holder = Task.Run(() =>
        {
            using (gate.Enter())
            {
                holding.Set();
                release.Wait(TimeSpan.FromMilliseconds(300));
                using var sub = projects.Connect().Subscribe();
            }
        });

        // A: the user changes, delivered to the todos table from inside the identity stream.
        Assert.True(holding.Wait(Timeout));
        var signIn = Task.Run(() => scope.Identity.Set(TestIdentity.Principal("grace")));

        await Completes(Task.WhenAll(holder, signIn), warmTodos, scope, host);
    }

    [Fact]
    public void StatusPublishedWhileTheSyncedBatchIsQueued_IsNotSyncedBeforeItsRows()
    {
        using var host = Host.Create(userDependent: true, manualIdentity: true);
        using var scope = host.CreateScope();
        var todos = scope.Todos;
        var gate = ((LiveTable<Todo, int>)todos).Scope;
        scope.Identity.Set(TestIdentity.Principal("ada"));
        using var warm = todos.Connect().Subscribe();
        Assert.True(SpinWait.SpinUntil(() => host.Todos["ada"].SubscriberCount > 0, Timeout));
        Assert.False(todos.IsSynced);

        bool syncedInside, rowInside;
        using (gate.Enter())
        {
            // The source's first synced batch arrives on its own thread while this thread holds the gate: queued.
            // (A plain thread, joined: the gate belongs to this thread, so the test must not resume elsewhere.)
            var source = new Thread(() => host.Todos["ada"].Reset([new Todo(1, "a")]));
            source.Start();
            Assert.True(source.Join(Timeout));

            // Something republishes status before the queue drains (a token refresh for the same user).
            scope.Identity.Set(TestIdentity.Principal("ada"));
            syncedInside = todos.IsSynced;
            rowInside = todos.Lookup(1).HasValue;
        }

        Assert.False(syncedInside && !rowInside, "Synced before its rows arrived.");
        Assert.True(todos.IsSynced);
        Assert.True(todos.Lookup(1).HasValue);
    }

    /// <summary>Fails on a deadlock without disposing (that would wait on the deadlocked gate and hang the run).</summary>
    private static async Task Completes(Task work, params IDisposable[] cleanup)
    {
        if (await Task.WhenAny(work, Task.Delay(Timeout)) != work)
        {
            Assert.Fail("Deadlocked.");
        }

        await work;
        foreach (var item in cleanup)
        {
            item.Dispose();
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(5);
        }
    }
}
