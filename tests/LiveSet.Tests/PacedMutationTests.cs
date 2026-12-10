using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>Paced mutations (TanStack DB's <c>createPacedMutations</c>): optimistic at once, persistence paced.</summary>
public sealed class PacedMutationTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(500);

    private readonly Host _host = Host.Create();
    private readonly Scope _scope;
    private readonly List<string[]> _persisted = [];

    public PacedMutationTests()
    {
        _scope = _host.CreateScope();
        _host.Todos.Default.Reset([new Todo(1, "a"), new Todo(2, "b")]);
    }

    private ILiveTable<Todo, int> Todos => _scope.Todos;

    private ILiveTransactions Transactions => _scope.Services.GetRequiredService<ILiveTransactions>();

    public void Dispose()
    {
        _scope.Dispose();
        _host.Dispose();
    }

    private LivePacedMutations<string> Create(LivePacingStrategy strategy, Func<LivePacedContext, Task>? persist = null) =>
        Transactions.CreatePacedMutations<string>(
            (title, b) => b.Update(Todos, 1, t => t with { Title = title }),
            persist ?? (ctx =>
            {
                _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Modified!.Title)]);
                _host.Todos.Default.Upsert(ctx.MutationsFor(Todos)[^1].Modified!);
                return Task.CompletedTask;
            }),
            strategy);

    private string Title => Todos.Lookup(1).Value.Title;

    [Fact]
    public async Task Debounce_AppliesEachCallAtOnce_AndPersistsTheMergedCallsOnceAfterTheQuietPeriod()
    {
        using var paced = Create(LivePacingStrategy.Debounce(Wait));

        var t1 = paced.Mutate("x");
        _host.Time.Advance(TimeSpan.FromMilliseconds(300));
        var t2 = paced.Mutate("xy");
        _host.Time.Advance(TimeSpan.FromMilliseconds(300));
        var t3 = paced.Mutate("xyz");

        Assert.Equal("xyz", Title);
        Assert.Empty(_persisted);
        Assert.All([t1, t2, t3], t => Assert.Equal(LiveTransactionState.Persisting, t.State));

        _host.Time.Advance(TimeSpan.FromMilliseconds(499));
        Assert.Empty(_persisted);
        _host.Time.Advance(TimeSpan.FromMilliseconds(1));

        await AsyncAssert.Within(Task.WhenAll(t1.IsPersisted, t2.IsPersisted, t3.IsPersisted));
        Assert.Equal([["x", "xy", "xyz"]], _persisted);
        Assert.Equal("xyz", Title);
        Assert.Equal(0, ((ILiveStatus)Todos).PendingCount);
    }

    [Fact]
    public async Task Debounce_FailedPersist_FailsAndRollsBackEveryMergedCall()
    {
        using var paced = Create(LivePacingStrategy.Debounce(Wait), _ => throw new IOException("offline"));

        var t1 = paced.Mutate("x");
        var t2 = paced.Mutate("xy");
        Assert.Equal("xy", Title);

        _host.Time.Advance(Wait);
        await AsyncAssert.Settled(Task.WhenAll(t1.IsPersisted, t2.IsPersisted).ContinueWith(_ => { }, TaskScheduler.Default));
        await Assert.ThrowsAsync<IOException>(() => t1.IsPersisted);
        await Assert.ThrowsAsync<IOException>(() => t2.IsPersisted);
        Assert.Equal("a", Title);
    }

    [Fact]
    public async Task Debounce_Leading_PersistsTheFirstCallAtOnce_AndMergesTheRestIntoTheTrailingRun()
    {
        using var paced = Create(LivePacingStrategy.Debounce(Wait, leading: true));

        var first = paced.Mutate("x");
        await AsyncAssert.Within(first.IsPersisted);
        Assert.Equal([["x"]], _persisted);

        var t2 = paced.Mutate("xy");
        var t3 = paced.Mutate("xyz");
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(Task.WhenAll(t2.IsPersisted, t3.IsPersisted));
        Assert.Equal([["x"], ["xy", "xyz"]], _persisted);
    }

    [Fact]
    public async Task Debounce_LeadingOnly_DropsCallsInsideTheBurst_WithoutApplyingThem()
    {
        using var paced = Create(LivePacingStrategy.Debounce(Wait, leading: true, trailing: false));

        var first = paced.Mutate("x");
        var dropped = paced.Mutate("xy");

        Assert.Equal(LiveTransactionState.Failed, dropped.State);
        await Assert.ThrowsAsync<LivePacedCallDroppedException>(() => dropped.IsPersisted);
        Assert.Equal("x", Title);
        await AsyncAssert.Within(first.IsPersisted);

        // After a quiet period the next call leads a new burst.
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.IsIdle));
        await AsyncAssert.Within(paced.Mutate("new").IsPersisted);
        Assert.Equal([["x"], ["new"]], _persisted);
    }

    [Fact]
    public async Task Throttle_LeadingCallPersistsAtOnce_WindowCallsMergeIntoTheTrailingRun()
    {
        using var paced = Create(LivePacingStrategy.Throttle(Wait));

        var leading = paced.Mutate("x");
        await AsyncAssert.Within(leading.IsPersisted);

        var t2 = paced.Mutate("xy");
        _host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var t3 = paced.Mutate("xyz");
        _host.Time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal([["x"]], _persisted);

        // The window ends 500 ms after the leading call, however recent the last call.
        _host.Time.Advance(TimeSpan.FromMilliseconds(100));
        await AsyncAssert.Within(Task.WhenAll(t2.IsPersisted, t3.IsPersisted));
        Assert.Equal([["x"], ["xy", "xyz"]], _persisted);
    }

    [Fact]
    public async Task Throttle_WithoutTrailing_DropsCallsInsideTheWindow()
    {
        using var paced = Create(LivePacingStrategy.Throttle(Wait, trailing: false));

        await AsyncAssert.Within(paced.Mutate("x").IsPersisted);
        var dropped = paced.Mutate("xy");
        await Assert.ThrowsAsync<LivePacedCallDroppedException>(() => dropped.IsPersisted);
        Assert.Equal("x", Title);

        _host.Time.Advance(Wait);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.IsIdle));
        await AsyncAssert.Within(paced.Mutate("later").IsPersisted);
        Assert.Equal([["x"], ["later"]], _persisted);
    }

    [Fact]
    public async Task Queue_PersistsEachCallOnItsOwn_InOrder_AndOneAtATime_AndAFailureDoesNotStopIt()
    {
        var gates = new Dictionary<string, TaskCompletionSource>();
        var running = 0;
        var maxRunning = 0;
        using var paced = Create(LivePacingStrategy.Queue(), async ctx =>
        {
            var title = ctx.MutationsFor(Todos)[0].Modified!.Title;
            maxRunning = Math.Max(maxRunning, Interlocked.Increment(ref running));
            _persisted.Add([title]);
            try
            {
                await gates[title].Task;
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        });
        foreach (var title in new[] { "1", "2", "3" })
        {
            gates[title] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var t1 = paced.Mutate("1");
        var t2 = paced.Mutate("2");
        var t3 = paced.Mutate("3");
        Assert.Equal("3", Title);

        gates["1"].SetResult();
        await AsyncAssert.Within(t1.IsPersisted);
        gates["2"].SetException(new IOException("2 failed"));
        await Assert.ThrowsAsync<IOException>(() => t2.IsPersisted);
        gates["3"].SetResult();
        await AsyncAssert.Within(t3.IsPersisted);

        Assert.Equal([["1"], ["2"], ["3"]], _persisted);
        Assert.Equal(1, maxRunning);
    }

    [Fact]
    public async Task Queue_Lifo_TakesTheNewestWaitingCallNext_AndMaxSizeDropsTheOverflow()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var paced = Create(LivePacingStrategy.Queue(order: LiveQueueOrder.Lifo, maxSize: 2), async ctx =>
        {
            var title = ctx.MutationsFor(Todos)[0].Modified!.Title;
            _persisted.Add([title]);
            if (title == "1")
            {
                await first.Task;
            }
        });

        var t1 = paced.Mutate("1"); // starts at once
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));
        var t2 = paced.Mutate("2");
        var t3 = paced.Mutate("3");
        var overflow = paced.Mutate("4");
        await Assert.ThrowsAsync<LivePacedCallDroppedException>(() => overflow.IsPersisted);

        first.SetResult();
        await AsyncAssert.Within(Task.WhenAll(t1.IsPersisted, t2.IsPersisted, t3.IsPersisted));
        Assert.Equal([["1"], ["3"], ["2"]], _persisted);
    }

    [Fact]
    public async Task CallsDuringAnInFlightPersist_GoToTheNextRun_WhichStartsAfterItSettles()
    {
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        using var paced = Create(LivePacingStrategy.Debounce(TimeSpan.Zero), async ctx =>
        {
            _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Modified!.Title)]);
            if (Interlocked.Increment(ref runs) == 1)
            {
                await inFlight.Task;
            }
        });

        var t1 = paced.Mutate("x");
        _host.Time.Advance(TimeSpan.FromMilliseconds(1));
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));

        var t2 = paced.Mutate("xy");
        _host.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Task.Delay(50);
        Assert.Single(_persisted); // waits for the first run

        inFlight.SetResult();
        await AsyncAssert.Within(Task.WhenAll(t1.IsPersisted, t2.IsPersisted));
        Assert.Equal([["x"], ["xy"]], _persisted);
    }

    [Fact]
    public async Task Dispose_PersistsWhatIsPending_AndRejectsNewCalls()
    {
        var paced = Create(LivePacingStrategy.Debounce(TimeSpan.FromMinutes(1)));
        var pending = paced.Mutate("x");

        paced.Dispose();
        await AsyncAssert.Within(pending.IsPersisted);
        Assert.Equal([["x"]], _persisted);
        Assert.Throws<ObjectDisposedException>(() => paced.Mutate("y"));
    }

    [Fact]
    public async Task ValidationError_Throws_AndDoesNotHoldBackTheMergedRun()
    {
        using var paced = Transactions.CreatePacedMutations<int>(
            (id, b) => b.Update(Todos, id, t => t with { Title = "set" }),
            ctx =>
            {
                _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Key.ToString(System.Globalization.CultureInfo.InvariantCulture))]);
                return Task.CompletedTask;
            },
            LivePacingStrategy.Debounce(Wait));

        var ok = paced.Mutate(1);
        Assert.Throws<KeyNotFoundException>(() => paced.Mutate(42));
        _host.Time.Advance(Wait);

        await AsyncAssert.Within(ok.IsPersisted);
        Assert.Equal([["1"]], _persisted);
    }

    // A persist that records its calls and holds the first run open until released.
    private (Func<LivePacedContext, Task> Persist, TaskCompletionSource Release) HoldFirst()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        return (async ctx =>
        {
            _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Modified!.Title)]);
            if (Interlocked.Increment(ref runs) == 1)
            {
                await release.Task;
            }
        }, release);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Debounce_CallWhileTheTrailingRunWaitsForTheRunner_JoinsIt_AndRestartsTheQuietPeriod(bool leading)
    {
        var (persist, release) = HoldFirst();
        using var paced = Create(LivePacingStrategy.Debounce(Wait, leading), persist);

        var a = paced.Mutate("a");
        if (!leading)
        {
            _host.Time.Advance(Wait);
        }

        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1)); // "a" is persisting, held open
        var ab = paced.Mutate("ab");
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.QueuedCount == 1)); // "ab" is queued behind "a"
        var abc = paced.Mutate("abc"); // not a new leading edge: the burst goes on

        release.SetResult();
        await AsyncAssert.Within(a.IsPersisted);
        Assert.Single(_persisted);
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(Task.WhenAll(ab.IsPersisted, abc.IsPersisted));
        Assert.Equal([["a"], ["ab", "abc"]], _persisted);
    }

    [Fact]
    public async Task Throttle_CallWhileTheTrailingRunWaitsForTheRunner_JoinsIt()
    {
        var (persist, release) = HoldFirst();
        using var paced = Create(LivePacingStrategy.Throttle(Wait), persist);

        var a = paced.Mutate("a");
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));
        var ab = paced.Mutate("ab");
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.QueuedCount == 1));
        var abc = paced.Mutate("abc");

        release.SetResult();
        await AsyncAssert.Within(Task.WhenAll(a.IsPersisted, ab.IsPersisted, abc.IsPersisted));
        Assert.Equal([["a"], ["ab", "abc"]], _persisted);
    }

    [Fact]
    public async Task Debounce_Leading_DoesNotWaitAfterThePreviousPersist_NorDoesDispose()
    {
        var paced = Create(LivePacingStrategy.Debounce(Wait, leading: true));

        await AsyncAssert.Within(paced.Mutate("a").IsPersisted);
        var ab = paced.Mutate("ab");
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(ab.IsPersisted);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.IsIdle));

        await AsyncAssert.Within(paced.Mutate("c").IsPersisted); // the next leading edge, at once
        var cd = paced.Mutate("cd");
        paced.Dispose(); // persists what's pending, at once
        await AsyncAssert.Within(cd.IsPersisted);
        Assert.Equal([["a"], ["ab"], ["c"], ["cd"]], _persisted);
    }

    [Fact]
    public async Task Queue_MaxSize_CountsACallWaitingOutTheGap()
    {
        using var paced = Create(LivePacingStrategy.Queue(Wait, maxSize: 1));

        await AsyncAssert.Within(paced.Mutate("1").IsPersisted);
        var waiting = paced.Mutate("2"); // waits out the gap after "1"
        var dropped = paced.Mutate("3");

        Assert.Equal(LiveTransactionState.Failed, dropped.State);
        await Assert.ThrowsAsync<LivePacedCallDroppedException>(() => dropped.IsPersisted);
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(waiting.IsPersisted);
        Assert.Equal([["1"], ["2"]], _persisted);
    }

    [Fact]
    public async Task Throttle_TrailingCallThatFailsToStage_DoesNotOpenAnotherWindow()
    {
        using var paced = Transactions.CreatePacedMutations<int>(
            (id, b) => b.Update(Todos, id, t => t with { Title = "x" }),
            ctx =>
            {
                _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Key.ToString(System.Globalization.CultureInfo.InvariantCulture))]);
                return Task.CompletedTask;
            },
            LivePacingStrategy.Throttle(Wait));

        await AsyncAssert.Within(paced.Mutate(1).IsPersisted);
        Assert.Throws<KeyNotFoundException>(() => paced.Mutate(42));
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.IsIdle));

        await AsyncAssert.Within(paced.Mutate(2).IsPersisted); // a new leading edge
        Assert.Equal([["1"], ["2"]], _persisted);
    }

    [Fact]
    public async Task OverlappingCalls_StageAndMergeInTheOrderTheyWereMade()
    {
        var firstEntered = new ManualResetEventSlim();
        using var paced = Transactions.CreatePacedMutations<string>(
            (title, b) =>
            {
                if (title == "first")
                {
                    firstEntered.Set();
                    Thread.Sleep(100); // "second" is called meanwhile, from another thread
                }

                b.Update(Todos, 1, t => t with { Title = title });
            },
            ctx =>
            {
                _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Modified!.Title)]);
                return Task.CompletedTask;
            },
            LivePacingStrategy.Debounce(Wait));

        var first = Task.Run(() => paced.Mutate("first"));
        firstEntered.Wait(TimeSpan.FromSeconds(5));
        var second = await Task.Run(() => paced.Mutate("second"));
        var firstTx = await first;

        Assert.Equal("second", Title); // the later call wins the overlay
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(Task.WhenAll(firstTx.IsPersisted, second.IsPersisted));
        Assert.Equal([["first", "second"]], _persisted);
    }

    private LivePacedMutations<int> CreateById(LivePacingStrategy strategy) =>
        Transactions.CreatePacedMutations<int>(
            (id, b) => b.Update(Todos, id, t => t with { Title = "set" }),
            ctx =>
            {
                _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Key.ToString(System.Globalization.CultureInfo.InvariantCulture))]);
                return Task.CompletedTask;
            },
            strategy);

    [Theory]
    [InlineData("debounce-leading-only")]
    [InlineData("debounce-leading")]
    [InlineData("throttle-leading-only")]
    public async Task ACallThatFailsToStage_DoesNotOpenTheBurst_SoTheNextCallLeads(string kind)
    {
        using var paced = CreateById(kind switch
        {
            "debounce-leading-only" => LivePacingStrategy.Debounce(Wait, leading: true, trailing: false),
            "debounce-leading" => LivePacingStrategy.Debounce(Wait, leading: true),
            _ => LivePacingStrategy.Throttle(Wait, trailing: false),
        });

        Assert.Throws<KeyNotFoundException>(() => paced.Mutate(42));
        var next = paced.Mutate(1); // the first call that applied anything: the leading edge
        Assert.NotEqual(LiveTransactionState.Failed, next.State);
        await AsyncAssert.Within(next.IsPersisted);
        Assert.Equal([["1"]], _persisted);
    }

    [Fact]
    public async Task Queue_ACallThatFailsToStage_IsNotAWaitingItem()
    {
        using (var paced = CreateById(LivePacingStrategy.Queue(Wait, maxSize: 1)))
        {
            await AsyncAssert.Within(paced.Mutate(1).IsPersisted);
            Assert.Throws<KeyNotFoundException>(() => paced.Mutate(42));
            Assert.Equal(0, paced.QueuedCount);
            var retry = paced.Mutate(1); // not dropped: the failed call holds no slot
            Assert.NotEqual(LiveTransactionState.Failed, retry.State);
            _host.Time.Advance(Wait);
            await AsyncAssert.Within(retry.IsPersisted);
        }

        _persisted.Clear();
        using (var paced = CreateById(LivePacingStrategy.Queue(Wait)))
        {
            Assert.Throws<KeyNotFoundException>(() => paced.Mutate(42));
            await AsyncAssert.Within(paced.Mutate(1).IsPersisted); // no gap after a call that never ran
            Assert.Equal([["1"]], _persisted);
        }
    }

    [Fact]
    public async Task ANestedCall_FromOnMutate_AppliesFirst_AndPersistsInTheOrderItWasApplied()
    {
        LivePacedMutations<string>? paced = null;
        paced = Transactions.CreatePacedMutations<string>(
            (title, b) =>
            {
                b.Update(Todos, 1, t => t with { Title = title });
                if (title == "outer")
                {
                    paced!.Mutate("inner");
                }
            },
            ctx =>
            {
                _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Modified!.Title)]);
                return Task.CompletedTask;
            },
            LivePacingStrategy.Debounce(Wait));
        using var _ = paced;

        // "outer"'s changes apply when its onMutate returns, after the nested call has applied: the overlay and the
        // merged persist agree on that order.
        var outer = paced.Mutate("outer");
        Assert.Equal("outer", Title);
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(outer.IsPersisted);
        Assert.Equal([["inner", "outer"]], _persisted);
    }

    [Fact]
    public async Task Throttle_ACallAfterTheFollowUpWindowElapses_StillJoinsTheWaitingRun()
    {
        var (persist, release) = HoldFirst();
        using var paced = Create(LivePacingStrategy.Throttle(Wait), persist);

        var a = paced.Mutate("a");
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));
        var ab = paced.Mutate("ab");
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.QueuedCount == 1));
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.IsIdle));
        var abc = paced.Mutate("abc"); // "ab" hasn't started persisting: still joinable

        release.SetResult();
        await AsyncAssert.Within(Task.WhenAll(a.IsPersisted, ab.IsPersisted, abc.IsPersisted));
        Assert.Equal([["a"], ["ab", "abc"]], _persisted);
    }

    [Fact]
    public async Task Dispose_WakesARunnerWaitingOutTheGap()
    {
        var paced = Create(LivePacingStrategy.Queue(Wait));
        await AsyncAssert.Within(paced.Mutate("1").IsPersisted);
        var second = paced.Mutate("2"); // waits out the gap after "1"
        await Task.Delay(50);
        Assert.Single(_persisted);

        paced.Dispose(); // queued items run without waiting out the gap (the clock does not move)
        await AsyncAssert.Within(second.IsPersisted);
        Assert.Equal([["1"], ["2"]], _persisted);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        while (!condition())
        {
            await Task.Delay(5);
        }
    }
}
