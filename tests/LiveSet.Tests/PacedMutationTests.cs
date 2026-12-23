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

    // onMutate sets the title; a title ending in "!" also disposes the pacer before returning.
    private LivePacedMutations<string> CreateDisposing(LivePacingStrategy strategy, Func<LivePacedContext, Task>? persist = null)
    {
        LivePacedMutations<string>? paced = null;
        paced = Transactions.CreatePacedMutations<string>(
            (title, b) =>
            {
                b.Update(Todos, 1, t => t with { Title = title });
                if (title.EndsWith('!'))
                {
                    paced!.Dispose();
                }
            },
            persist ?? (ctx =>
            {
                _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Modified!.Title)]);
                _host.Todos.Default.Upsert(ctx.MutationsFor(Todos)[^1].Modified!);
                return Task.CompletedTask;
            }),
            strategy);
        return paced;
    }

    [Theory]
    [InlineData("debounce")]
    [InlineData("debounce-leading")]
    [InlineData("throttle")]
    [InlineData("throttle-leading-only")]
    [InlineData("queue")]
    public async Task OnMutate_DisposingThePacer_PersistsThatCallAtOnce(string kind)
    {
        var paced = CreateDisposing(kind == "debounce" ? LivePacingStrategy.Debounce(TimeSpan.FromMinutes(1)) : Strategy(kind));

        var call = paced.Mutate("x!");

        // The clock does not move: disposal persists without waiting out a quiet period or window.
        await AsyncAssert.Within(call.IsPersisted);
        Assert.Equal([["x!"]], _persisted);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.IsIdle && paced.QueuedCount == 0));
    }

    [Fact]
    public async Task OnMutate_DisposingThePacer_WhileTheTrailingRunWaits_PersistsItAndTheCall()
    {
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        var paced = CreateDisposing(LivePacingStrategy.Debounce(Wait), async ctx =>
        {
            _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Modified!.Title)]);
            if (first)
            {
                first = false;
                await inFlight.Task;
            }

            _host.Todos.Default.Upsert(ctx.MutationsFor(Todos)[^1].Modified!);
        });

        var t1 = paced.Mutate("x");
        _host.Time.Advance(Wait); // "x" persists, held open
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));
        var t2 = paced.Mutate("xy");
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.QueuedCount == 1)); // "xy" waits behind "x"

        var t3 = paced.Mutate("z!"); // joins "xy"'s run, and disposes
        Assert.Equal(1, paced.QueuedCount);

        inFlight.SetResult();
        await AsyncAssert.Within(Task.WhenAll(t1.IsPersisted, t2.IsPersisted, t3.IsPersisted));
        Assert.Equal([["x"], ["xy", "z!"]], _persisted);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.IsIdle && paced.QueuedCount == 0));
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

    private static LivePacingStrategy Strategy(string kind) => kind switch
    {
        "debounce" => LivePacingStrategy.Debounce(Wait),
        "debounce-leading" => LivePacingStrategy.Debounce(Wait, leading: true),
        "debounce-leading-only" => LivePacingStrategy.Debounce(Wait, leading: true, trailing: false),
        "throttle" => LivePacingStrategy.Throttle(Wait),
        "throttle-leading-only" => LivePacingStrategy.Throttle(Wait, trailing: false),
        _ => LivePacingStrategy.Queue(),
    };

    // onMutate sets the title. "outer" also calls Mutate("inner") from inside it; "outer-throws" does that, then throws;
    // "bad" throws without admitting anything. Persists record their titles and sync the last one.
    private LivePacedMutations<string> CreateNesting(LivePacingStrategy strategy, Action<LiveTransaction>? nested = null, Func<LivePacedContext, Task>? persist = null)
    {
        LivePacedMutations<string>? paced = null;
        paced = Transactions.CreatePacedMutations<string>(
            (title, b) =>
            {
                if (title == "bad")
                {
                    throw new InvalidOperationException("bad input");
                }

                b.Update(Todos, 1, t => t with { Title = title });
                if (title is "outer" or "outer-throws")
                {
                    var inner = paced!.Mutate("inner");
                    nested?.Invoke(inner);
                }

                if (title == "outer-throws")
                {
                    throw new InvalidOperationException("outer failed");
                }
            },
            persist ?? (ctx =>
            {
                _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Modified!.Title)]);
                _host.Todos.Default.Upsert(ctx.MutationsFor(Todos)[^1].Modified!);
                return Task.CompletedTask;
            }),
            strategy);
        return paced;
    }

    [Theory]
    [InlineData("debounce", false)]
    [InlineData("debounce-leading", true)]
    [InlineData("debounce-leading-only", true)]
    [InlineData("throttle", true)]
    [InlineData("throttle-leading-only", true)]
    public async Task ANestedCall_FromOnMutate_JoinsTheRunOfTheCallAroundIt_AndPersistsWithItOnce(string kind, bool leading)
    {
        LiveTransaction? inner = null;
        using var paced = CreateNesting(Strategy(kind), t => inner = t);

        // "outer"'s changes apply when its onMutate returns, after the nested call's: the overlay and the merged persist
        // agree on that order, and both are one run (the leading one, if the strategy has it).
        var outer = paced.Mutate("outer");
        Assert.Equal("outer", Title);
        if (!leading)
        {
            _host.Time.Advance(Wait);
        }

        await AsyncAssert.Within(Task.WhenAll(outer.IsPersisted, inner!.IsPersisted));
        _host.Time.Advance(Wait * 3);
        await Task.Delay(20);
        Assert.Equal([["inner", "outer"]], _persisted);
        Assert.Equal("outer", Title);
    }

    [Fact]
    public async Task Queue_ANestedCall_IsItsOwnItem_AheadOfTheCallAroundIt()
    {
        LiveTransaction? inner = null;
        using var paced = CreateNesting(LivePacingStrategy.Queue(), t => inner = t);

        var outer = paced.Mutate("outer");
        await AsyncAssert.Within(Task.WhenAll(outer.IsPersisted, inner!.IsPersisted));
        Assert.Equal([["inner"], ["outer"]], _persisted);
        Assert.Equal("outer", Title);
    }

    [Fact]
    public async Task LifoQueue_ANestedCall_StillPersistsBeforeTheCallAroundIt()
    {
        LiveTransaction? inner = null;
        using var paced = CreateNesting(LivePacingStrategy.Queue(order: LiveQueueOrder.Lifo), t => inner = t);

        var outer = paced.Mutate("outer");
        Assert.Equal("outer", Title);
        await AsyncAssert.Within(Task.WhenAll(outer.IsPersisted, inner!.IsPersisted));
        Assert.Equal([["inner"], ["outer"]], _persisted);
        Assert.Equal("outer", Title);
    }

    [Fact]
    public async Task LifoQueue_ANewerUnrelatedCall_IsStillTakenBeforeANestedPair()
    {
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        using var paced = CreateNesting(LivePacingStrategy.Queue(order: LiveQueueOrder.Lifo), persist: async ctx =>
        {
            _persisted.Add([.. ctx.MutationsFor(Todos).Select(m => m.Modified!.Title)]);
            if (first)
            {
                first = false;
                await inFlight.Task;
            }

            _host.Todos.Default.Upsert(ctx.MutationsFor(Todos)[^1].Modified!);
        });

        var held = paced.Mutate("held");
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));
        var outer = paced.Mutate("outer"); // queues "inner", then "outer"
        var newest = paced.Mutate("newest");

        inFlight.SetResult();
        await AsyncAssert.Within(Task.WhenAll(held.IsPersisted, outer.IsPersisted, newest.IsPersisted));
        Assert.Equal([["held"], ["newest"], ["inner"], ["outer"]], _persisted);
    }

    [Theory]
    [InlineData("debounce", false)]
    [InlineData("debounce-leading", true)]
    [InlineData("debounce-leading-only", true)]
    [InlineData("throttle", true)]
    [InlineData("throttle-leading-only", true)]
    [InlineData("queue", true)]
    public async Task AnOnMutateThatThrowsAfterANestedCall_FailsAndRollsBackThatCall_AndOpensNothing(string kind, bool leading)
    {
        LiveTransaction? inner = null;
        using var paced = CreateNesting(Strategy(kind), t => inner = t);

        Assert.Throws<InvalidOperationException>(() => paced.Mutate("outer-throws"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AsyncAssert.Within(inner!.IsPersisted));
        await AsyncAssert.Within(WaitUntilAsync(() => Title == "a"));
        Assert.True(paced.IsIdle);
        Assert.Equal(0, paced.QueuedCount);
        _host.Time.Advance(Wait * 3);
        await Task.Delay(20);
        Assert.Empty(_persisted);

        // Nothing is left open, so the next call is a leading one again.
        var next = paced.Mutate("next");
        if (!leading)
        {
            _host.Time.Advance(Wait);
        }

        await AsyncAssert.Within(next.IsPersisted);
        Assert.Equal([["next"]], _persisted);
    }

    [Fact]
    public async Task AnOnMutateThatThrowsWithoutANestedCall_LeavesTheOtherCallsInTheRunAlone()
    {
        using var paced = CreateNesting(LivePacingStrategy.Debounce(Wait));

        var x = paced.Mutate("x");
        Assert.Throws<InvalidOperationException>(() => paced.Mutate("bad"));
        _host.Time.Advance(Wait);

        await AsyncAssert.Within(x.IsPersisted);
        Assert.Equal([["x"]], _persisted);
    }

    [Fact]
    public async Task Debounce_ACallThatFailsToStage_DoesNotRestartTheQuietPeriod()
    {
        using var paced = CreateNesting(LivePacingStrategy.Debounce(Wait));

        var x = paced.Mutate("x");
        _host.Time.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Throws<InvalidOperationException>(() => paced.Mutate("bad"));
        _host.Time.Advance(TimeSpan.FromMilliseconds(100)); // the original quiet period ends here

        await AsyncAssert.Within(x.IsPersisted);
        Assert.Equal([["x"]], _persisted);
    }

    [Fact]
    public async Task Debounce_ACallThatFailsToStage_LeavesARunQueuedBehindAnInFlightPersist_Queued()
    {
        var (persist, release) = HoldFirst();
        using var paced = CreateNesting(LivePacingStrategy.Debounce(Wait), persist: persist);

        var x = paced.Mutate("x");
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1)); // "x" is persisting, held open
        var xy = paced.Mutate("xy");
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(WaitUntilAsync(() => paced.QueuedCount == 1)); // "xy" waits for the runner

        Assert.Throws<InvalidOperationException>(() => paced.Mutate("bad"));
        Assert.Equal(1, paced.QueuedCount);

        release.SetResult(); // no more time passes: the queued run persists once the first settles
        await AsyncAssert.Within(Task.WhenAll(x.IsPersisted, xy.IsPersisted));
        Assert.Equal([["x"], ["xy"]], _persisted);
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

    // PR #412 review Finding 1: persist must never run while holding LiveScope._lock.
    [Fact]
    public async Task PersistCallback_RunsOutsideLiveScopeGate()
    {
        var tableScope = ((LiveTable<Todo, int>)_scope.Todos).Scope;
        var heldInsidePersist = false;
        using var paced = Create(LivePacingStrategy.Queue(TimeSpan.Zero), _ =>
        {
            // Its own thread, not the pool's: a busy pool may not start a task for a while, which says nothing about the gate.
            var enter = new Thread(() =>
            {
                using (tableScope.Enter())
                {
                }
            })
            {
                IsBackground = true,
            };
            enter.Start();
            heldInsidePersist = !enter.Join(TimeSpan.FromSeconds(5));
            return Task.CompletedTask;
        });

        await AsyncAssert.Within(paced.Mutate("a").IsPersisted);
        Assert.False(heldInsidePersist);
    }

    // PR #412 review Finding 2: leading Throttle/Debounce queued behind an in-flight persist tracks _waiting,
    // coalesces follow-ups, and keeps trailing:false cooldown aligned to actual persist start.
    [Fact]
    public async Task LeadingThrottle_QueuedBehindInFlightPersist_CoalescesAndDropsWithinActualCooldown()
    {
        var (persist, release) = HoldFirst();
        using var trailingPaced = Create(LivePacingStrategy.Throttle(Wait, leading: true, trailing: true), persist);

        var a = trailingPaced.Mutate("a");
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));
        _host.Time.Advance(Wait); // first window closes while "a" is still in flight
        var b = trailingPaced.Mutate("b"); // queued behind "a"
        var bc = trailingPaced.Mutate("bc"); // must join "b" rather than opening a second queued group
        Assert.Equal(1, trailingPaced.QueuedCount);

        release.SetResult();
        await AsyncAssert.Within(Task.WhenAll(a.IsPersisted, b.IsPersisted, bc.IsPersisted));
        Assert.Equal([["a"], ["b", "bc"]], _persisted);

        // Leading-only Throttle(trailing: false): once "b" actually starts persisting at t=800ms, calls at t=1150ms must drop.
        _persisted.Clear();
        var (persist2, release2) = HoldFirst();
        using var leadingOnly = Create(LivePacingStrategy.Throttle(Wait, leading: true, trailing: false), persist2);
        var x = leadingOnly.Mutate("x");
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));
        _host.Time.Advance(Wait); // window closes at t=500ms while "x" is still persisting
        _host.Time.Advance(TimeSpan.FromMilliseconds(100)); // t=600ms
        var y = leadingOnly.Mutate("y"); // queued behind "x"
        _host.Time.Advance(TimeSpan.FromMilliseconds(200)); // t=800ms
        release2.SetResult(); // "x" finishes; "y" starts persisting at t=800ms -> cooldown [800ms, 1300ms)
        await AsyncAssert.Within(Task.WhenAll(x.IsPersisted, y.IsPersisted));
        _host.Time.Advance(TimeSpan.FromMilliseconds(350)); // t=1150ms (350ms after "y" started; < 500ms)
        var dropped = leadingOnly.Mutate("z");
        await Assert.ThrowsAsync<LivePacedCallDroppedException>(() => dropped.IsPersisted);
    }

    // PR #412 review Finding 3: nested Mutate rolled back synchronously before throwing outer Mutate unwinds.
    [Fact]
    public void NestedMutate_RollsBackSynchronouslyWhenOuterOnMutateThrows()
    {
        LivePacedMutations<string>? paced = null;
        paced = _scope.Services.GetRequiredService<ILiveTransactions>().CreatePacedMutations<string>(
            (input, b) =>
            {
                if (input == "outer")
                {
                    paced!.Mutate("inner");
                    throw new InvalidOperationException("outer boom");
                }

                b.Update(_scope.Todos, 1, t => t with { Title = input });
            },
            _ => Task.CompletedTask,
            LivePacingStrategy.Debounce(Wait));

        using (paced)
        {
            Assert.Throws<InvalidOperationException>(() => paced.Mutate("outer"));
            // Immediately after Mutate throws (no polling/delay), table overlay must already be rolled back.
            Assert.Equal("a", _scope.Todos.Lookup(1).Value.Title);
            Assert.Equal(0, _scope.Todos.PendingCount);
        }
    }

    // PR #412 review Finding 4: merged Insert(k) + Delete(k) in one debounced burst must not leave a zombie tombstone.
    [Fact]
    public async Task MergedInsertThenDelete_InDebouncedBurst_LeavesNoZombieTombstone()
    {
        using var paced = _scope.Services.GetRequiredService<ILiveTransactions>().CreatePacedMutations<bool>(
            (insert, b) =>
            {
                if (insert)
                {
                    b.Insert(_scope.Todos, new Todo(99, "draft"));
                }
                else
                {
                    b.Delete(_scope.Todos, 99);
                }
            },
            _ => Task.CompletedTask,
            LivePacingStrategy.Debounce(Wait));

        var t1 = paced.Mutate(true);
        var t2 = paced.Mutate(false);
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(Task.WhenAll(t1.IsPersisted, t2.IsPersisted));
        Assert.Equal(0, _scope.Todos.PendingCount);

        _host.Todos.Default.Upsert(new Todo(99, "from-server"));
        Assert.True(_scope.Todos.Lookup(99).HasValue);
        Assert.Equal("from-server", _scope.Todos.Lookup(99).Value.Title);
    }

    // PR #412 review Finding 5 & 7: Debounce(false, false) rejected; context-aborted queue items don't consume MaxSize.
    [Fact]
    public async Task Debounce_RejectsNeitherEdge_AndContextAbortedQueueItemsDoNotBlockMaxSize()
    {
        Assert.Throws<ArgumentException>(() => LivePacingStrategy.Debounce(Wait, leading: false, trailing: false));

        var (persist, release) = HoldFirst();
        using var userHost = Host.Create(userDependent: true, manualIdentity: true);
        userHost.Todos["alice"].Reset([new Todo(1, "a")]);
        userHost.Todos["bob"].Reset([new Todo(1, "b")]);
        using var userScope = userHost.CreateScope();
        userScope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(userScope.Todos.Connect());

        using var paced = userScope.Services.GetRequiredService<ILiveTransactions>().CreatePacedMutations<string>(
            (title, b) => b.Update(userScope.Todos, 1, t => t with { Title = title }),
            persist,
            LivePacingStrategy.Queue(Wait, maxSize: 1));

        var a1 = paced.Mutate("a1");
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));
        var a2 = paced.Mutate("a2"); // fills maxSize=1

        // Switching to bob aborts a1 and a2; bob's call must not be dropped by maxSize.
        userScope.Identity.Set(TestIdentity.Principal("bob"));
        release.SetResult();
        await Assert.ThrowsAsync<LiveContextChangedException>(() => a1.IsPersisted);
        await Assert.ThrowsAsync<LiveContextChangedException>(() => a2.IsPersisted);

        var b1 = paced.Mutate("b1");
        userHost.Time.Advance(Wait);
        await AsyncAssert.Within(b1.IsPersisted);
        Assert.Equal(LiveTransactionState.Completed, b1.State);
    }

    // Cursor PR #412 review: leading-only Debounce must not drop new bursts after the quiet period elapses
    // merely because an earlier leading persist is still in flight.
    [Fact]
    public async Task Debounce_LeadingOnly_SlowInFlightPersist_DoesNotDropSubsequentLeadingBurstsAfterQuietPeriod()
    {
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var paced = Create(
            LivePacingStrategy.Debounce(Wait, leading: true, trailing: false),
            ctx =>
            {
                var titles = ctx.MutationsFor(Todos).Select(m => m.Modified!.Title).ToArray();
                _persisted.Add(titles);
                _host.Todos.Default.Upsert(ctx.MutationsFor(Todos)[^1].Modified!);
                return _persisted.Count == 1 ? firstGate.Task : Task.CompletedTask;
            });

        var a = paced.Mutate("a");
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));

        _host.Time.Advance(Wait);
        var b = paced.Mutate("b");
        _host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var bDropped = paced.Mutate("b-dropped");
        Assert.Equal(LiveTransactionState.Failed, bDropped.State);
        await Assert.ThrowsAsync<LivePacedCallDroppedException>(() => bDropped.IsPersisted);

        _host.Time.Advance(Wait);
        var c = paced.Mutate("c");

        firstGate.SetResult();
        await AsyncAssert.Within(Task.WhenAll(a.IsPersisted, b.IsPersisted, c.IsPersisted));
        Assert.Equal([["a"], ["b"], ["c"]], _persisted);
    }

    // Cursor PR #412 review: leading-only Throttle must admit new leading calls once a window elapses
    // even while an earlier leading persist is still in flight, spacing queued starts by Wait.
    [Fact]
    public async Task Throttle_LeadingOnly_SlowInFlightPersist_QueuesSubsequentWindowLeadingCallsSpacedByWait()
    {
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startTimes = new List<DateTimeOffset>();
        using var paced = Create(
            LivePacingStrategy.Throttle(Wait, leading: true, trailing: false),
            ctx =>
            {
                startTimes.Add(_host.Time.GetUtcNow());
                var titles = ctx.MutationsFor(Todos).Select(m => m.Modified!.Title).ToArray();
                _persisted.Add(titles);
                _host.Todos.Default.Upsert(ctx.MutationsFor(Todos)[^1].Modified!);
                return _persisted.Count == 1 ? firstGate.Task : Task.CompletedTask;
            });

        var x = paced.Mutate("x");
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 1));

        _host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var xDropped = paced.Mutate("x-dropped");
        Assert.Equal(LiveTransactionState.Failed, xDropped.State);
        await Assert.ThrowsAsync<LivePacedCallDroppedException>(() => xDropped.IsPersisted);

        _host.Time.Advance(TimeSpan.FromMilliseconds(300)); // t = 500ms: window closed
        var y = paced.Mutate("y");
        _host.Time.Advance(TimeSpan.FromMilliseconds(200)); // t = 700ms: inside y's window
        var yDropped = paced.Mutate("y-dropped");
        Assert.Equal(LiveTransactionState.Failed, yDropped.State);
        await Assert.ThrowsAsync<LivePacedCallDroppedException>(() => yDropped.IsPersisted);

        _host.Time.Advance(TimeSpan.FromMilliseconds(300)); // t = 1000ms: window closed again
        var z = paced.Mutate("z");

        _host.Time.Advance(TimeSpan.FromMilliseconds(100)); // t = 1100ms
        firstGate.SetResult();
        await AsyncAssert.Within(WaitUntilAsync(() => _persisted.Count == 2));

        // z waits out the throttle gap after y starts.
        _host.Time.Advance(Wait);
        await AsyncAssert.Within(Task.WhenAll(x.IsPersisted, y.IsPersisted, z.IsPersisted));
        Assert.Equal([["x"], ["y"], ["z"]], _persisted);
        Assert.Equal(3, startTimes.Count);
        Assert.True(startTimes[1] - startTimes[0] >= Wait);
        Assert.True(startTimes[2] - startTimes[1] >= Wait);
    }

    // Cursor PR #412 Round 3: switching context while an in-flight leading-only Throttle or Debounce run is active
    // must disarm the timer/window/gap so the next context's mutation is admitted immediately and persists without
    // waiting out the aborted context's cooldown.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContextSwitchDuringInFlightLeadingOnlyRun_DisarmsTimerWindowAndGapForNextContext(bool throttle)
    {
        var strategy = throttle
            ? LivePacingStrategy.Throttle(Wait, leading: true, trailing: false)
            : LivePacingStrategy.Debounce(Wait, leading: true, trailing: false);

        var aliceGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new List<string>();
        using var userHost = Host.Create(userDependent: true, manualIdentity: true);
        userHost.Todos["alice"].Reset([new Todo(1, "alice-init")]);
        userHost.Todos["bob"].Reset([new Todo(1, "bob-init")]);
        using var userScope = userHost.CreateScope();
        userScope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(userScope.Todos.Connect());

        using var paced = userScope.Services.GetRequiredService<ILiveTransactions>().CreatePacedMutations<string>(
            (title, b) => b.Update(userScope.Todos, 1, t => t with { Title = title }),
            ctx =>
            {
                var title = ctx.MutationsFor(userScope.Todos)[^1].Modified!.Title;
                persisted.Add(title);
                if (title == "a")
                {
                    return aliceGate.Task;
                }

                userHost.Todos["bob"].Upsert(ctx.MutationsFor(userScope.Todos)[^1].Modified!);
                return Task.CompletedTask;
            },
            strategy);

        var a = paced.Mutate("a");
        await AsyncAssert.Within(WaitUntilAsync(() => persisted.Count == 1));
        Assert.False(paced.IsIdle);

        // Switching to bob aborts alice's in-flight run; timer/window/gap must disarm for bob.
        userScope.Identity.Set(TestIdentity.Principal("bob"));
        Assert.True(paced.IsIdle);

        var z = paced.Mutate("z");
        Assert.NotEqual(LiveTransactionState.Failed, z.State);
        Assert.False(paced.IsIdle);

        // Releasing alice's persist lets bob's "z" persist immediately without advancing userHost.Time.
        aliceGate.SetResult();
        await Assert.ThrowsAsync<LiveContextChangedException>(() => a.IsPersisted);
        await AsyncAssert.Within(z.IsPersisted);
        Assert.Equal(LiveTransactionState.Completed, z.State);
        Assert.Equal(["a", "z"], persisted);
        Assert.Equal("z", userScope.Todos.Lookup(1).Value.Title);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        while (!condition())
        {
            await Task.Delay(5);
        }
    }
}
