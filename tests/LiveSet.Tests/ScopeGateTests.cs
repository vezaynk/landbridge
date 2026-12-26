using System.Collections.Concurrent;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LiveSet.Tests;

/// <summary>The scope's serial gate (<see cref="LiveScope"/>): one thread at a time, background work never waits.</summary>
public sealed class ScopeGateTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void AfterExit_RunsOnThisThreadOnceItLeavesTheOutermostSection_OutsideTheGate()
    {
        var scope = new LiveScope();
        var log = new List<string>();
        using (scope.Enter())
        {
            using (scope.Enter())
            {
                scope.AfterExit(() => log.Add($"after:{scope.IsEntered}"));
            }

            log.Add("inner left");
        }

        log.Add("outer left");
        scope.AfterExit(() => log.Add("outside: at once"));
        Assert.Equal(["inner left", "after:False", "outer left", "outside: at once"], log);
    }

    [Fact]
    public async Task AfterExit_FromAFreeGatePost_RunsAfterItReturns_OutsideTheGate()
    {
        // A switch decided from a delivery creates its source here: never on the source's own stack.
        var scope = new LiveScope();
        var poster = Environment.CurrentManagedThreadId;
        var ran = new TaskCompletionSource<(int Thread, bool Entered)>(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Post(() => scope.AfterExit(() => ran.TrySetResult((Environment.CurrentManagedThreadId, scope.IsEntered))));

        var (thread, entered) = await ran.Task.WaitAsync(Timeout);
        Assert.NotEqual(poster, thread);
        Assert.False(entered);
    }

    [Fact]
    public void AfterExit_AThrowingItem_DoesNotDropTheOnesAfterIt()
    {
        var scope = new LiveScope();
        var log = new List<string>();
        using (scope.Enter())
        {
            scope.AfterExit(() => throw new InvalidOperationException("factory failed"));
            scope.AfterExit(() => log.Add("next table's create"));
        }

        Assert.Equal(["next table's create"], log);
    }

    [Fact]
    public async Task AThrowingItem_IsLogged()
    {
        using var log = new LogCapture();
        var scope = new LiveScope { Log = log };
        scope.Post(() => throw new InvalidOperationException("a bug"));
        var (level, _, error) = await log.NextAsync();
        Assert.Equal((LogLevel.Error, "a bug"), (level, error!.Message));
    }

    [Fact]
    public void Enter_IsReentrant_AndDeferRunsAfterTheOutermostSection()
    {
        var scope = new LiveScope();
        var log = new List<string>();
        using (scope.Enter())
        {
            using (scope.Enter())
            {
                scope.Defer(() => log.Add("deferred"));
                log.Add("inner");
            }

            log.Add("outer");
        }

        Assert.Equal(["inner", "outer", "deferred"], log);
        Assert.False(scope.IsEntered);
    }

    [Fact]
    public void Post_OnTheHoldingThread_RunsInline_AfterEarlierDeliveries_ButNotDeferredWork()
    {
        var scope = new LiveScope();
        var log = new List<string>();
        using (scope.Enter())
        {
            scope.Defer(() => log.Add("deferred"));
            scope.EnqueueOnly(() => log.Add("earlier delivery"));
            scope.Post(() => log.Add("posted"));
            log.Add("after");
        }

        // Deferred work never runs in the middle of the section that deferred it, even when a delivery re-enters.
        Assert.Equal(["earlier delivery", "posted", "after", "deferred"], log);
    }

    [Fact]
    public async Task ADeliveryOnAFreeGate_NeverRunsDeferredWork_EvenWhenTheSourcePostsAgainFirst()
    {
        // The source posts again before the thread-pool turn for the first batch's deferred work: that work must not run
        // on the second delivery's stack either. Repeated, since the turn often wins the race. The source is a dedicated
        // thread: a pool thread could pick up the turn itself once it is free, which is not the source's stack.
        var poster = -1;
        var onPoster = 0;
        var pending = new List<Task>();
        var source = new Thread(() =>
        {
            poster = Environment.CurrentManagedThreadId;
            for (var i = 0; i < 2000; i++)
            {
                var scope = new LiveScope();
                var deferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                scope.Post(() => scope.Defer(() =>
                {
                    if (Environment.CurrentManagedThreadId == Volatile.Read(ref poster))
                    {
                        Interlocked.Increment(ref onPoster);
                    }

                    deferred.TrySetResult();
                }));
                scope.Post(() => { });
                pending.Add(deferred.Task);
            }
        });
        source.Start();
        Assert.True(source.Join(Timeout));

        await Task.WhenAll(pending).WaitAsync(Timeout);
        Assert.Equal(0, onPoster);
    }

    [Fact]
    public async Task Post_WhileAnotherThreadHoldsTheGate_ReturnsAtOnce_AndTheHolderRunsItInOrder()
    {
        var scope = new LiveScope();
        var log = new ConcurrentQueue<(string Item, int Thread)>();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            using (scope.Enter())
            {
                entered.Set();
                release.Wait(Timeout);
                log.Enqueue(("holder", Environment.CurrentManagedThreadId));
            }

            return Environment.CurrentManagedThreadId;
        });
        Assert.True(entered.Wait(Timeout));

        scope.Post(() => log.Enqueue(("a", Environment.CurrentManagedThreadId)));
        scope.Post(() => log.Enqueue(("b", Environment.CurrentManagedThreadId)));
        Assert.Empty(log); // queued, not run, and Post didn't wait

        release.Set();
        var holderThread = await holder.WaitAsync(Timeout);
        Assert.Equal(["holder", "a", "b"], log.Select(e => e.Item));
        Assert.All(log, e => Assert.Equal(holderThread, e.Thread));
    }

    [Fact]
    public void Enter_RunsWorkPostedBeforeIt_BeforeTheCallersCode()
    {
        // Work can be queued with the gate free: posted after the holder's last drain but before it left. Whoever enters
        // next must not overtake it (a handler completing after its fence must see the batch that resolved the fence).
        var scope = new LiveScope();
        var log = new List<string>();
        scope.EnqueueOnly(() => log.Add("batch"));
        using (scope.Enter())
        {
            log.Add("handler");
        }

        Assert.Equal(["batch", "handler"], log);
    }

    [Fact]
    public async Task AFeedThatNeverPauses_DoesNotHoldTheThreadThatEntersOrLeavesTheGate()
    {
        // Each delivery finds the next one already posted, as with a source that posts faster than batches are applied.
        // The thread using the scope runs what was queued before it, not everything that keeps arriving.
        var scope = new LiveScope();
        var stop = false;
        var delivered = 0;
        void Deliver()
        {
            Interlocked.Increment(ref delivered);
            if (!Volatile.Read(ref stop))
            {
                scope.EnqueueOnly(Deliver);
            }
        }

        scope.EnqueueOnly(Deliver);
        try
        {
            var caller = Task.Factory.StartNew(
                () =>
                {
                    for (var i = 0; i < 100; i++)
                    {
                        using (scope.Enter())
                        {
                        }
                    }
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await caller.WaitAsync(Timeout);

            // The rest isn't stranded: it goes on without anyone using the scope.
            var seen = Volatile.Read(ref delivered);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref delivered) > seen + 100, Timeout));
        }
        finally
        {
            Volatile.Write(ref stop, true);
        }
    }

    [Fact]
    public async Task Post_OnAFreeGate_RunsWhatItDefers_AfterItReturns_OffTheDeliveringThread()
    {
        // A source delivering to several scopes posts on its own thread: what the batch defers (an abort drain, a
        // timer that fired meanwhile) must not run on that stack, under the source's locks.
        var scope = new LiveScope();
        var poster = Environment.CurrentManagedThreadId;
        var deferred = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = false;
        scope.Post(() => scope.Defer(() => deferred.TrySetResult(Volatile.Read(ref returned) ? -1 : Environment.CurrentManagedThreadId)));
        Volatile.Write(ref returned, true);

        var ranOn = await deferred.Task.WaitAsync(Timeout);
        Assert.NotEqual(poster, ranOn);
        Assert.False(scope.IsEntered);
    }

    [Fact]
    public async Task Post_ThatThrows_DoesNotReachThePoster_AndTheRestOfTheQueueStillRuns()
    {
        var scope = new LiveScope();
        var log = new ConcurrentQueue<string>();
        Assert.Null(Record.Exception(() => scope.Post(() => throw new InvalidOperationException("bad batch"))));
        scope.Post(() => log.Enqueue("free"));

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            using (scope.Enter())
            {
                entered.Set();
                release.Wait(Timeout);
            }
        });
        Assert.True(entered.Wait(Timeout));
        scope.Post(() => log.Enqueue("a"));
        scope.Post(() => throw new InvalidOperationException("bad batch"));
        scope.Post(() => log.Enqueue("b"));
        release.Set();
        await holder.WaitAsync(Timeout);

        Assert.Equal(["free", "a", "b"], log);
        Assert.False(scope.IsEntered);
    }

    [Fact]
    public async Task Contention_RunsEveryPostedItem_OneAtATime()
    {
        var scope = new LiveScope();
        var inside = 0;
        var maxInside = 0;
        var ran = 0;
        const int Posters = 4;
        const int PerPoster = 2_000;

        void Work()
        {
            var now = Interlocked.Increment(ref inside);
            InterlockedMax(ref maxInside, now);
            ran++; // guarded by the gate
            Interlocked.Decrement(ref inside);
        }

        var posters = Enumerable.Range(0, Posters).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < PerPoster; i++)
            {
                scope.Post(Work);
            }
        }));
        var enterers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < PerPoster; i++)
            {
                using (scope.Enter())
                {
                    Work();
                }
            }
        }));
        await Task.WhenAll(posters.Concat(enterers)).WaitAsync(Timeout);

        // A post left for a thread-pool turn may still be running or queued: entering waits for it and runs the rest.
        using (scope.Enter())
        {
        }

        Assert.Equal((Posters + 2) * PerPoster, ran);
        Assert.Equal(1, maxInside);
    }

    [Fact]
    public async Task SharedCollection_ABusyScope_DoesNotStallDeliveryToOtherScopes()
    {
        using var host = Host.Create();
        host.Todos.Default.Reset([new Todo(1, "a")]);
        using var busy = host.CreateScope();
        using var other = host.CreateScope();
        using var busyRows = busy.Todos.Connect().AsObservableCache();
        using var otherRows = other.Todos.Connect().AsObservableCache();
        Assert.Equal(1, otherRows.Count);

        // A circuit stuck inside its own work (a slow render, say) holds its scope.
        var gate = busy.Services.GetRequiredService<LiveScope>();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            using (gate.Enter())
            {
                entered.Set();
                release.Wait(Timeout);
            }
        });
        Assert.True(entered.Wait(Timeout));

        var push = Task.Run(() => host.Todos.Default.Upsert(new Todo(2, "b")));
        await push.WaitAsync(Timeout); // times out if the shared collection's delivery waited for the busy scope
        Assert.Equal(2, otherRows.Count);
        Assert.Equal(1, busyRows.Count);

        release.Set();
        await holder.WaitAsync(Timeout);
        Assert.Equal(2, busyRows.Count); // delivered by the busy scope's own thread as it left
    }

    [Fact]
    public void TablesOfOneScope_ShareTheGate()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        var todos = (LiveTable<Todo, int>)scope.Todos;
        var projects = (LiveTable<Project, int>)scope.Projects;
        var gate = scope.Services.GetRequiredService<LiveScope>();
        Assert.Same(gate, todos.Scope);
        Assert.Same(gate, projects.Scope);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
