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

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        while (!condition())
        {
            await Task.Delay(5);
        }
    }
}
