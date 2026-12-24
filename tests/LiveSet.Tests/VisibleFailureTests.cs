using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LiveSet.Tests;

/// <summary>Failures that no property or awaited task may show: they are logged, or refused before they happen.</summary>
public sealed class VisibleFailureTests
{
    [Fact]
    public async Task FailedSaveNobodyAwaits_IsLoggedOnce()
    {
        await using var rig = new Rig(t => t.OnUpdate(async _ =>
        {
            await Task.Yield();
            throw new HttpRequestException("500");
        }));

        rig.Table.Update(1, t => t with { Title = "typed" });

        var entry = await rig.Log.NextAsync();
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("ILiveTable<Todo, Int32>.Update(...) failed and was rolled back", entry.Message, StringComparison.Ordinal);
        Assert.IsType<HttpRequestException>(entry.Error);
        await rig.Log.AssertNoMoreAsync();
    }

    [Fact]
    public async Task FailedMultiTableTransaction_IsLoggedOnce()
    {
        await using var rig = new Rig();
        rig.Transactions.Execute(tx => tx.Update(rig.Table, 1, t => t with { Title = "x" }), _ => throw new HttpRequestException("500"));

        Assert.Contains("ILiveTransactions.Execute(...)", (await rig.Log.NextAsync()).Message, StringComparison.Ordinal);
        await rig.Log.AssertNoMoreAsync();
    }

    [Fact]
    public async Task PacedBurstThatFails_IsLoggedOnce()
    {
        await using var rig = new Rig();
        var paced = rig.Transactions.CreatePacedMutations<string>(
            (title, tx) => tx.Update(rig.Table, 1, t => t with { Title = title }),
            _ => throw new HttpRequestException("500"),
            LivePacingStrategy.Debounce(TimeSpan.FromMilliseconds(20)));
        paced.Mutate("a");
        paced.Mutate("ab");
        paced.Mutate("abc");
        paced.Dispose();

        Assert.Contains("LivePacedMutations.Mutate(...)", (await rig.Log.NextAsync()).Message, StringComparison.Ordinal);
        await rig.Log.AssertNoMoreAsync();
    }

    [Fact]
    public async Task DeliberateRollback_IsNotAWarning_ButATimeoutIs()
    {
        await using var rig = new Rig(t => t.OnUpdate(_ => throw new TaskCanceledException("timeout", new TimeoutException())));
        var draft = rig.Transactions.BeginDraft(_ => Task.CompletedTask);
        draft.Mutate(tx => tx.Update(rig.Table, 1, t => t with { Title = "x" }));
        draft.Rollback();
        Assert.Equal(LogLevel.Debug, (await rig.Log.NextAsync()).Level);

        rig.Table.Update(1, t => t with { Title = "typed" });
        Assert.Equal(LogLevel.Warning, (await rig.Log.NextAsync()).Level);
    }

    [Fact]
    public async Task SourceError_IsLogged()
    {
        await using var rig = new Rig();
        rig.Source.Default.Fail(new HttpRequestException("401"));

        Assert.Contains("ILiveTable<Todo, Int32> could not load or sync", (await rig.Log.NextAsync()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UntranslatableFilter_IsLoggedOncePerFragment_AndFilterIsNot()
    {
        await using var rig = new Rig(t => t.OnDemand());
        for (var i = 0; i < 3; i++)
        {
            using var again = rig.Table.Where(t => IsOdd(t)).Subscribe(_ => { });
        }

        Assert.Contains("can't run at the source", (await rig.Log.NextAsync()).Message, StringComparison.Ordinal);

        using var intended = rig.Table.Filter(t => IsOdd(t)).Subscribe(_ => { });
        using var pushed = rig.Table.Where(t => t.ProjectId == 1).Subscribe(_ => { });
        await rig.Log.AssertNoMoreAsync();
    }

    [Fact]
    public async Task UntranslatableFilter_OnAnEagerTableOrWithACallback_IsNotLogged()
    {
        await using var eager = new Rig();
        using var first = eager.Table.Where(t => IsOdd(t)).Subscribe(_ => { });
        await eager.Log.AssertNoMoreAsync();

        var reported = 0;
        await using var own = new Rig(t => t.OnDemand(o => o.OnUntranslated = _ => reported++));
        using var second = own.Table.Where(t => IsOdd(t)).Subscribe(_ => { });
        await own.Log.AssertNoMoreAsync();
        Assert.True(reported > 0);
    }

    [Fact]
    public async Task WriteOnTheTableInsideExecute_IsRefused_AndNothingIsSaved()
    {
        var saved = 0;
        await using var rig = new Rig(t => t.OnUpdate(_ =>
        {
            saved++;
            return Task.CompletedTask;
        }).OnBatch(_ =>
        {
            saved++;
            return Task.CompletedTask;
        }));

        Action[] escapes =
        [
            () => rig.Table.Update(1, t => t with { Title = "x" }),
            () => rig.Table.Batch(b => b.Update(1, t => t with { Title = "x" })),
            () => rig.Transactions.Execute(tx => tx.Update(rig.Table, 1, t => t)),
        ];
        foreach (var escape in escapes)
        {
            var error = Assert.Throws<InvalidOperationException>(() => rig.Transactions.Execute(_ => escape(), _ => Task.CompletedTask));
            Assert.Contains("inside the callback of ILiveTransactions.Execute(...)", error.Message, StringComparison.Ordinal);
            Assert.Throws<InvalidOperationException>(() => rig.Table.Batch(_ => escape()));
            using var draft = rig.Transactions.BeginDraft(_ => Task.CompletedTask);
            Assert.Throws<InvalidOperationException>(() => draft.Mutate(_ => escape()));
        }

        Assert.Equal(0, saved);
        Assert.Equal("one", rig.Table.Lookup(1).Value.Title);

        // The guard ends with the callback, including one that threw.
        await rig.Table.Update(1, t => t with { Title = "after" }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, saved);
    }

    [Fact]
    public async Task WriteFromANotificationOrThePersistCallback_IsAllowed()
    {
        await using var rig = new Rig(t => t.OnUpdate(_ => Task.CompletedTask));
        LiveTransaction? nested = null;
        using var observer = rig.Table.Where(t => t.Title == "x").Subscribe(changes =>
        {
            if (changes.Adds > 0)
            {
                nested ??= rig.Table.Update(2, t => t with { Title = "from a notification" });
            }
        });

        var transaction = rig.Transactions.Execute(
            tx =>
            {
                // Runs the notification while this callback is still collecting.
                rig.Source.Default.Upsert(new Todo(1, "x"));
                _ = rig.Table.Lookup(1);
                tx.Update(rig.Table, 1, t => t with { Done = true });
            },
            async _ => await rig.Table.Update(2, t => t with { Done = true }).IsPersisted);

        await transaction.IsPersisted.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(nested);
        await nested.IsPersisted.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ThrowingLoggingProvider_DoesNotReachTheCaller()
    {
        await using var rig = new Rig(t => t.OnUpdate(_ => throw new HttpRequestException("500")));
        rig.Log.Throw = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => rig.Table.Update(1, t => t with { Title = "x" }).IsPersisted);
        await rig.Log.NextAsync();
    }

    private static bool IsOdd(Todo todo) => todo.Id % 2 == 1;

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ServiceProvider _root;
        private readonly AsyncServiceScope _scope;
        private readonly IDisposable _connection;

        public Rig(Action<LiveTableBuilder<Todo, int>>? configure = null)
        {
            Source = new InMemoryLiveSource<Todo, int>(t => t.Id);
            var services = new ServiceCollection();
            services.AddLogging(b => b.AddProvider(Log).SetMinimumLevel(LogLevel.Trace));
            services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t =>
            {
                t.InMemory(Source);
                configure?.Invoke(t);
            });
            _root = services.BuildServiceProvider();
            _scope = _root.CreateAsyncScope();
            Table = _scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            Transactions = _scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
            _connection = Table.Query().Subscribe(_ => { });
            Source.Default.Reset([new Todo(1, "one"), new Todo(2, "two")]);
        }

        public LogCapture Log { get; } = new();

        public InMemoryLiveSource<Todo, int> Source { get; }

        public ILiveTable<Todo, int> Table { get; }

        public ILiveTransactions Transactions { get; }

        public async ValueTask DisposeAsync()
        {
            _connection.Dispose();
            await _scope.DisposeAsync();
            await _root.DisposeAsync();
        }
    }
}
