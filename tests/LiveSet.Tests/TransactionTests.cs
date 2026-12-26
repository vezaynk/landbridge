using DynamicData;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class TransactionTests
{
    [Fact]
    public async Task Handoff_EqualSyncedRow_ConnectEmitsNothing_MetadataFlips()
    {
        using var host = Host.Create(t => t.OnUpdate(async ctx => await ctx.WaitForTxAsync(7L)));
        using var scope = host.CreateScope();
        var sync = host.Todos.Default;
        sync.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        using var meta = new Recorder<LiveItem<Todo>, int>(scope.Todos.ConnectWithMetadata());
        rows.Clear();
        meta.Clear();

        var tx = scope.Todos.Update(1, t => t with { Done = true });
        Assert.Equal(LiveTransactionState.Persisting, tx.State);
        Assert.Equal(new Todo(1, "A", Done: true), rows.Items[1]);
        Assert.True(meta.Items[1].IsOptimistic);
        Assert.Equal(1, rows.Changes);
        Assert.Equal(1, meta.Changes);
        rows.Clear();
        meta.Clear();

        // The write syncs back (fresh instance, equal value) and the fence completes after the batch is applied.
        sync.Upsert([new Todo(1, "A", Done: true)], 7L);
        await AsyncAssert.Within(tx.AsTask());

        Assert.Equal(LiveTransactionState.Completed, tx.State);
        Assert.Equal(0, rows.Changes);
        Assert.Equal(1, meta.Changes);
        Assert.False(meta.Items[1].IsOptimistic);
        Assert.Equal(0, scope.Todos.PendingCount);
    }

    [Fact]
    public async Task Handoff_DifferentSyncedRow_SingleUpdate()
    {
        using var host = Host.Create(t => t.OnUpdate(async ctx => await ctx.WaitForTxAsync(8L)));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        var tx = scope.Todos.Update(1, t => t with { Title = "b " });
        rows.Clear();

        host.Todos.Default.Upsert([new Todo(1, "b")], 8L);
        await AsyncAssert.Within(tx.AsTask());

        var change = Assert.Single(rows.ChangeSets.SelectMany(c => c));
        Assert.Equal(ChangeReason.Update, change.Reason);
        Assert.Equal(new Todo(1, "b"), change.Current);
    }

    [Fact]
    public async Task Stacked_FailureRollsBackOnlyItsOwnEntry_AndReplaysSurvivors()
    {
        var gates = new Queue<TaskCompletionSource>();
        using var host = Host.Create(t => t.OnUpdate(_ =>
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gates.Enqueue(gate);
            return gate.Task;
        }));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A", Done: false)]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        var tx1 = scope.Todos.Update(1, t => t with { Done = true });
        var tx2 = scope.Todos.Update(1, t => t with { Title = "B" });
        Assert.Equal(new Todo(1, "B", Done: true), rows.Items[1]);
        Assert.Equal(2, scope.Todos.PendingCount);

        var gate1 = gates.Dequeue();
        var gate2 = gates.Dequeue();
        gate1.SetException(new InvalidOperationException("nope"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tx1.AsTask());

        // The §6.3 example: only Tx2 replays over the synced row.
        Assert.Equal(LiveTransactionState.Failed, tx1.State);
        Assert.Equal(LiveTransactionState.Persisting, tx2.State);
        Assert.Equal(new Todo(1, "B", Done: false), rows.Items[1]);
        Assert.Equal(1, scope.Todos.PendingCount);

        gate2.SetResult();
        await AsyncAssert.Within(tx2.AsTask());
        Assert.Equal(new Todo(1, "A", Done: false), rows.Items[1]);
        Assert.Equal(0, scope.Todos.PendingCount);
    }

    [Fact]
    public async Task FenceTimeout_RollsBack()
    {
        using var host = Host.Create(t => t
            .FenceTimeout(TimeSpan.FromSeconds(5))
            .OnDelete(async ctx => await ctx.WaitForTxAsync(99L)));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        var tx = scope.Todos.Delete(1);
        Assert.Empty(rows.Items);

        host.Time.Advance(TimeSpan.FromSeconds(4));
        Assert.False(tx.AsTask().IsCompleted);
        host.Time.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<TimeoutException>(() => tx.AsTask());

        Assert.Equal(LiveTransactionState.Failed, tx.State);
        Assert.Equal(new Todo(1, "A"), rows.Items[1]);
    }

    [Fact]
    public void UpstreamChangeToUntouchedColumn_ShowsThroughPendingUpdate()
    {
        using var host = Host.Create(t => t.OnUpdate(_ => new TaskCompletionSource().Task));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        scope.Todos.Update(1, t => t with { Done = true });
        host.Todos.Default.Upsert(new Todo(1, "Renamed upstream"));

        Assert.Equal(new Todo(1, "Renamed upstream", Done: true), rows.Items[1]);
    }

    [Fact]
    public void UpdateOfRowDeletedUpstream_IsSkipped_InsertReplaces()
    {
        using var host = Host.Create(t => t
            .OnUpdate(_ => new TaskCompletionSource().Task)
            .OnInsert(_ => new TaskCompletionSource().Task));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "Synced")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        scope.Todos.Update(1, t => t with { Done = true });
        host.Todos.Default.Delete(1);
        Assert.False(rows.Items.ContainsKey(1));
        Assert.Equal(1, scope.Todos.PendingCount);

        scope.Todos.Insert(new Todo(2, "Mine"));
        Assert.Equal(new Todo(2, "Mine"), rows.Items[2]);
    }

    [Fact]
    public void NoHandler_ThrowsBeforeAnyOptimisticChange()
    {
        // As TanStack DB's MissingInsertHandlerError / MissingUpdateHandlerError / MissingDeleteHandlerError: without a
        // handler the change would show and then silently revert, so the direct call throws instead.
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        rows.Clear();

        var update = Assert.Throws<LiveMissingHandlerException>(() => scope.Todos.Update(1, t => t with { Done = true }));
        Assert.Equal(LiveMutationKind.Update, update.Kind);
        Assert.Equal(LiveMutationKind.Insert, Assert.Throws<LiveMissingHandlerException>(() => scope.Todos.Insert(new Todo(2, "B"))).Kind);
        Assert.Equal(LiveMutationKind.Delete, Assert.Throws<LiveMissingHandlerException>(() => scope.Todos.Delete(1)).Kind);
        Assert.Equal(LiveMutationKind.Upsert, Assert.Throws<LiveMissingHandlerException>(() => scope.Todos.Upsert(new Todo(1, "B"))).Kind);

        // Checked before the key, like TanStack DB: a missing key still reports the missing handler.
        Assert.Throws<LiveMissingHandlerException>(() => scope.Todos.Update(42, t => t));

        Assert.Equal(0, rows.Changes);
        Assert.Equal(new Todo(1, "A"), rows.Items[1]);
        Assert.Equal(0, scope.Todos.PendingCount);
    }

    [Fact]
    public async Task MissingHandler_IsCheckedPerOperation()
    {
        using var host = Host.Create(t => t.OnUpdate(_ => Task.CompletedTask));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);

        await scope.Todos.Update(1, t => t with { Done = true });
        Assert.Throws<LiveMissingHandlerException>(() => scope.Todos.Insert(new Todo(2, "B")));
        Assert.Throws<LiveMissingHandlerException>(() => scope.Todos.Delete(1));
    }

    [Fact]
    public void Upsert_WithoutItsHandler_NeverFallsBackToInsertOrUpdate()
    {
        using var host = Host.Create(t => t.OnInsert(_ => throw new InvalidOperationException()).OnUpdate(_ => throw new InvalidOperationException()));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var runner = scope.Services.GetRequiredService<ILiveTransactions>();

        foreach (var upsert in (Func<LiveTransaction>[])
        [
            () => scope.Todos.Upsert(new Todo(1, "B")),
            () => scope.Todos.Batch(b => b.Upsert(new Todo(1, "B"))),
            () => runner.Execute(b => b.Upsert(scope.Todos, new Todo(1, "B"))),
        ])
        {
            var error = Assert.Throws<LiveMissingHandlerException>(upsert);
            Assert.Equal(LiveMutationKind.Upsert, error.Kind);
            Assert.Contains("OnUpsert", error.Message);
        }

        Assert.Equal(0, scope.Todos.PendingCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upsert_ShowsTheWholeRowAtOnce_AndRollsBack(bool viaBatch)
    {
        var seen = new List<(LiveMutationKind Kind, Todo? Original, Todo Row)>();
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpsert(ctx =>
        {
            seen.Add((ctx.Kind, ctx.Original, ctx.Row));
            return gate.Task;
        }));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A", Done: true)]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        LiveTransaction Upsert(Todo row) => viaBatch ? scope.Todos.Batch(b => b.Upsert(row)) : scope.Todos.Upsert(row);

        var replaced = Upsert(new Todo(1, "B"));
        var added = Upsert(new Todo(2, "New"));
        Assert.Equal([new Todo(1, "B"), new Todo(2, "New")], rows.Items.Values.OrderBy(t => t.Id));
        Assert.Equal(
            [(LiveMutationKind.Upsert, new Todo(1, "A", Done: true), new Todo(1, "B")), (LiveMutationKind.Upsert, null, new Todo(2, "New"))],
            seen);

        // It is the whole row, so a change by someone else doesn't show through.
        host.Todos.Default.Upsert(new Todo(1, "Theirs", Done: true));
        Assert.Equal(new Todo(1, "B"), rows.Items[1]);

        gate.SetException(new InvalidOperationException("nope"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => replaced.AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => added.AsTask());
        Assert.Equal([new Todo(1, "Theirs", Done: true)], rows.Items.Values);
    }

    [Fact]
    public async Task Upsert_WaitsForItsTransaction_AndHandsOverWithoutAGap()
    {
        using var host = Host.Create(t => t.OnUpsert(ctx => ctx.WaitForTxAsync(7L)));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        var tx = scope.Todos.Upsert(new Todo(1, "B"));
        rows.Clear();
        host.Todos.Default.Upsert([new Todo(1, "B")], 7L);
        await AsyncAssert.Within(tx.AsTask());
        Assert.Equal(0, rows.Changes);
        Assert.Equal(new Todo(1, "B"), rows.Items[1]);
    }

    /// <summary>The upsert may still add the row, as an insert would.</summary>
    [Fact]
    public async Task DeleteWhileAnUpsertIsPending_KeepsTheRowHidden()
    {
        var save = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpsert(_ => save.Task).OnDelete(_ => Task.CompletedTask));
        using var scope = host.CreateScope();
        host.Todos.Default.SetSynced();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        var upsert = scope.Todos.Upsert(new Todo(1, "A"));
        await AsyncAssert.Within(scope.Todos.Delete(1).AsTask());
        Assert.Empty(rows.Items);
        host.Todos.Default.Upsert(new Todo(1, "A"));
        save.SetResult();
        await AsyncAssert.Within(upsert.AsTask());
        Assert.Empty(rows.Items);
        host.Todos.Default.Delete(1);
        host.Todos.Default.Upsert(new Todo(1, "Again"));
        Assert.Equal(new Todo(1, "Again"), rows.Items[1]);
    }

    [Fact]
    public async Task MissingHandler_BatchAndExecute_RequirePersistOrAHandler()
    {
        // As TanStack DB, where a transaction needs a mutationFn: a batch without persist needs OnBatch or a handler for
        // every staged kind. With persist, no handler is needed.
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        var runner = scope.Services.GetRequiredService<ILiveTransactions>();

        var batch = Assert.Throws<LiveMissingHandlerException>(() => scope.Todos.Batch(b => b.Update(1, t => t with { Done = true })));
        Assert.Equal(LiveMutationKind.Update, batch.Kind);
        var execute = Assert.Throws<LiveMissingHandlerException>(() => runner.Execute(b => b.Delete(scope.Todos, 1)));
        Assert.Equal(LiveMutationKind.Delete, execute.Kind);
        Assert.Equal(0, scope.Todos.PendingCount);

        var persisted = false;
        await scope.Todos.Batch(b => b.Update(1, t => t with { Done = true }), _ =>
        {
            persisted = true;
            return Task.CompletedTask;
        }).AsTask();
        Assert.True(persisted);
    }

    [Fact]
    public async Task HandlerThrowsSynchronously_FailsAndRollsBack()
    {
        using var host = Host.Create(t => t.OnInsert(_ => throw new InvalidOperationException("sync")));
        using var scope = host.CreateScope();
        host.Todos.Default.SetSynced();
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        var tx = scope.Todos.Insert(new Todo(5, "New"));

        Assert.Equal(LiveTransactionState.Failed, tx.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.AsTask());
        Assert.Empty(rows.Items);
    }

    [Fact]
    public async Task MutationContext_CarriesOriginalModifiedServicesAndUser()
    {
        MutationContext<Todo, int>? seen = null;
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(ctx =>
        {
            seen = ctx;
            return gate.Task;
        }), userDependent: true, manualIdentity: true);
        using var scope = host.CreateScope();
        var alice = TestIdentity.Principal("alice");
        scope.Identity.Set(alice);
        host.Todos["alice"].Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        _ = scope.Todos.Update(1, t => t with { Title = "X" });
        var tx = scope.Todos.Update(1, t => t with { Done = true });

        Assert.NotNull(seen);
        Assert.Same(tx, seen.Transaction);
        Assert.Equal(1, seen.Key);
        Assert.Equal(new Todo(1, "X"), seen.Original);
        Assert.Equal(new Todo(1, "X", Done: true), seen.Modified);
        Assert.Same(alice, seen.User);
        Assert.Same(scope.Todos, seen.Services.GetRequiredService<ILiveTable<Todo, int>>());
        Assert.False(seen.CancellationToken.IsCancellationRequested);
        await Assert.ThrowsAsync<InvalidOperationException>(() => seen.WaitForTxAsync("not-a-long"));

        gate.SetResult();
        await AsyncAssert.Within(tx.AsTask());
    }

    [Fact]
    public void PendingKeys_ReplayAndTrack()
    {
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => gate.Task));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B")]);
        var seen = new List<int[]>();
        var counts = new List<int>();
        using var keys = scope.Todos.PendingKeys.Subscribe(k => seen.Add([.. k.Order()]));
        using var count = scope.Todos.PendingCountChanged.Subscribe(counts.Add);

        scope.Todos.Update(1, t => t);
        scope.Todos.Update(1, t => t);
        scope.Todos.Update(2, t => t);

        Assert.Equal([[], [1], [1, 2]], seen);
        Assert.Equal([0, 1, 2, 3], counts);
    }

    [Fact]
    public async Task PendingKeys_AreCurrentForALateSubscriber()
    {
        var gate = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => gate.Task));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B")]);
        using var rows = scope.Todos.Connect().Subscribe();
        var seen = new List<int[]>();
        var first = scope.Todos.Update(1, t => t);
        using (scope.Todos.PendingKeys.Subscribe(k => seen.Add([.. k.Order()])))
        {
        }

        var second = scope.Todos.Update(2, t => t);
        using (scope.Todos.PendingKeys.Subscribe(k => seen.Add([.. k.Order()])))
        {
        }

        gate.SetResult();
        await AsyncAssert.Within(Task.WhenAll(first.AsTask(), second.AsTask()));
        using (scope.Todos.PendingKeys.Subscribe(k => seen.Add([.. k.Order()])))
        {
        }

        Assert.Equal([[1], [1, 2], []], seen);
    }

    [Fact]
    public void UpdateMissingKey_Throws()
    {
        using var host = Host.Create(t => t.OnUpdate(_ => Task.CompletedTask).OnDelete(_ => Task.CompletedTask));
        using var scope = host.CreateScope();
        Assert.Throws<KeyNotFoundException>(() => scope.Todos.Update(42, t => t));
        Assert.Throws<KeyNotFoundException>(() => scope.Todos.Delete(42));
    }

    [Fact]
    public void Lookup_ReturnsEffectiveRow_WithoutSubscribers()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);

        Assert.Equal(new Todo(1, "A"), scope.Todos.Lookup(1).Value);
        Assert.False(scope.Todos.Lookup(2).HasValue);

        // A lookup doesn't keep the source.
        Assert.Equal(0, host.RefCount(Testing.InMemoryLiveSource<Todo, int>.DefaultKey));
    }
}
