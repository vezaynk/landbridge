namespace LiveSet.Tests;

/// <summary>A handler that returns a transaction id waits for it. One that returns something else, such as a row count, doesn't.</summary>
public sealed class ReturnedTxIdTests
{
    public static TheoryData<string> Waiting => ["call", "method group", "async call", "ulong call", "ulong async", "ulong method group"];

    public static TheoryData<string> NotWaiting => ["null", "count", "async count", "async body", "completed"];

    [Theory]
    [MemberData(nameof(Waiting))]
    public async Task ReturnedTxId_IsWaitedFor(string form)
    {
        using var host = Host.Create(t => Configure(t, form));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        var transaction = scope.Todos.Update(1, t => t with { Title = "typed" });
        await Task.Delay(30);
        Assert.Equal(LiveTransactionState.Persisting, transaction.State);

        host.Todos.Default.Upsert([new Todo(1, "synced")], 7L);
        await AsyncAssert.Within(transaction.AsTask());
        Assert.Equal("synced", rows.Items[1].Title);
    }

    [Theory]
    [MemberData(nameof(NotWaiting))]
    public async Task AnythingElse_IsNotATxId(string form)
    {
        using var host = Host.Create(t => Configure(t, form));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        await AsyncAssert.Within(scope.Todos.Update(1, t => t with { Title = "typed" }).AsTask());
    }

    [Fact]
    public async Task EveryHandlerWaits()
    {
        using var host = Host.Create(t => t
            .OnInsert(_ => TxId(1))
            .OnUpsert(_ => TxId(2))
            .OnDelete(_ => TxId(3))
            .OnBatch(_ => TxId(4)));
        using var scope = host.CreateScope();
        var source = host.Todos.Default;
        source.Reset([]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        async Task Settles(LiveTransaction transaction, long txid)
        {
            await Task.Delay(30);
            Assert.Equal(LiveTransactionState.Persisting, transaction.State);
            source.Upsert([new Todo(100, "other")], txid);
            await AsyncAssert.Within(transaction.AsTask());
        }

        await Settles(scope.Todos.Insert(new Todo(1, "A")), 1);
        await Settles(scope.Todos.Upsert(new Todo(2, "B")), 2);
        await Settles(scope.Todos.Delete(100), 3);
        await Settles(scope.Todos.Batch(b =>
        {
            b.Insert(new Todo(3, "C"));
            b.Insert(new Todo(4, "D"));
        }), 4);
        await Settles(scope.Todos.Batch(b => b.Insert(new Todo(5, "E")), persist: _ => TxId(5)), 5);
        await Settles(scope.Todos.Batch(b => b.Insert(new Todo(6, "F")), async _ => await Task.FromResult(6UL)), 6);
    }

    [Fact]
    public async Task BatchPersist_StillTakesOtherCallbacks()
    {
        using var host = Host.Create(t => t.OnBatch(_ => throw new InvalidOperationException("not this one")));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        await AsyncAssert.Within(scope.Todos.Batch(b => b.Delete(1), persist: _ => SaveChangesAsync()).AsTask());
        await AsyncAssert.Within(scope.Todos.Batch(b => b.Delete(1), persist: async _ => await SaveChangesAsync()).AsTask());
        await AsyncAssert.Within(scope.Todos.Batch(b => b.Delete(1), persist: async _ => { await SaveChangesAsync(); }).AsTask());
        await AsyncAssert.Within(scope.Todos.Batch(b => b.Delete(1), persist: _ => Task.FromResult<ulong?>(null)).AsTask());
        await Assert.ThrowsAsync<NotSupportedException>(() => scope.Todos.Batch(b => b.Delete(1), persist: _ => throw new NotSupportedException()).AsTask());

        // No callback: the table's own handler saves it.
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Todos.Batch(b => b.Delete(1), persist: null).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Todos.Batch(b => b.Delete(1)).AsTask());
    }

    [Fact]
    public async Task HandlerThatThrows_RollsBack()
    {
        using var host = Host.Create(t => t.OnUpdate(_ => throw new NotSupportedException("no")));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        await Assert.ThrowsAsync<NotSupportedException>(() => scope.Todos.Update(1, t => t with { Title = "typed" }).AsTask());
        Assert.Equal("A", rows.Items[1].Title);
    }

    private static void Configure(LiveTableBuilder<Todo, int> t, string form) => _ = form switch
    {
        "call" => t.OnUpdate(ctx => Save(ctx)),
        "method group" => t.OnUpdate(Save),
        "async call" => t.OnUpdate(async ctx => await Save(ctx)),
        "ulong call" => t.OnUpdate(ctx => SaveUlong(ctx)),
        "ulong async" => t.OnUpdate(async ctx => await SaveUlong(ctx)),
        "ulong method group" => t.OnUpdate(SaveUlong),
        "null" => t.OnUpdate(_ => Task.FromResult<ulong?>(null)),
        "count" => t.OnUpdate(_ => SaveChangesAsync()),
        "async count" => t.OnUpdate(async _ => await SaveChangesAsync()),
        "async body" => t.OnUpdate(async ctx => { await Save(ctx); }),
        "completed" => t.OnUpdate(_ => Task.CompletedTask),
        _ => throw new ArgumentOutOfRangeException(nameof(form), form, null),
    };

    private static Task<ulong?> TxId(ulong id) => Task.FromResult<ulong?>(id);

    private static Task<ulong?> Save(MutationContext<Todo, int> ctx) => TxId(7);

    private static Task<ulong> SaveUlong(MutationContext<Todo, int> ctx) => Task.FromResult(7UL);

    // Like Entity Framework's: how many rows were saved.
    private static async Task<int> SaveChangesAsync()
    {
        await Task.Yield();
        return 1;
    }
}
