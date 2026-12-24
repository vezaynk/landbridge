using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>What a pending update shows while the server's rows come and go under it (spec §6.3).</summary>
public sealed class PendingUpdateTests
{
    /// <summary>The server stamps a column with every write, so its copy never equals the row the update made.</summary>
    [Fact]
    public async Task AnIncrementTheServerStores_IsNotCountedTwice_WhenItAlsoChangesAnotherColumn()
    {
        using var rig = new Rig<Todo>(t => t.Id, new Todo(1, "v1", Value: 5));
        var tx = rig.Table.Update(1, t => t with { Value = t.Value + 1, Title = "mine" });

        rig.Source.Default.Upsert(new Todo(1, "stamped by the server", Done: true, Value: 6));
        Assert.Equal(new Todo(1, "mine", Done: true, Value: 6), rig.Row);

        await rig.Finish(0, tx);
        Assert.Equal([5, 6], rig.Values.Distinct());
        Assert.Equal(new Todo(1, "stamped by the server", Done: true, Value: 6), rig.Row);
    }

    [Fact]
    public async Task AToggleTheServerStores_StaysOn()
    {
        using var rig = new Rig<Todo>(t => t.Id, new Todo(1, "v1"));
        var tx = rig.Table.Update(1, t => t with { Done = !t.Done });

        rig.Source.Default.Upsert(new Todo(1, "v2", Done: true));
        Assert.True(rig.Row.Done);
        rig.Source.Default.Upsert(new Todo(1, "v3", Done: true));
        Assert.True(rig.Row.Done);

        await rig.Finish(0, tx);
        Assert.Equal(new Todo(1, "v3", Done: true), rig.Row);
    }

    [Fact]
    public async Task SomeoneElsesChange_ShowsAtOnceInOtherFields_AndInTheSameFieldOnceTheSaveFinishes()
    {
        using var rig = new Rig<Todo>(t => t.Id, new Todo(1, "old", Value: 1));
        var tx = rig.Table.Update(1, t => t with { Title = "mine" });

        rig.Source.Default.Upsert(new Todo(1, "theirs", Value: 9));
        Assert.Equal(new Todo(1, "mine", Value: 9), rig.Row);

        await rig.Finish(0, tx);
        Assert.Equal(new Todo(1, "theirs", Value: 9), rig.Row);
    }

    [Fact]
    public async Task StackedUpdates_TheEarlierOneFails_TheLaterOneIsMadeAgainWithoutIt()
    {
        using var rig = new Rig<Todo>(t => t.Id, new Todo(1, "row", Value: 1));
        var first = rig.Table.Update(1, t => t with { Value = t.Value + 10 });
        var second = rig.Table.Update(1, t => t with { Value = t.Value + 5 });
        Assert.Equal(16, rig.Row.Value);

        await rig.Fail(0, first);
        Assert.Equal(6, rig.Row.Value);

        rig.Source.Default.Upsert(new Todo(1, "stamped", Value: 6));
        Assert.Equal(6, rig.Row.Value);
        await rig.Finish(1, second);
        Assert.Equal(6, rig.Row.Value);
    }

    /// <summary>What the server changed between the two updates stays: the later one was made on it.</summary>
    [Fact]
    public async Task StackedUpdates_TheEarlierOneFails_TheServersChangesInBetweenStay()
    {
        using var rig = new Rig<Todo>(t => t.Id, new Todo(1, "A", Value: 1));
        var first = rig.Table.Update(1, t => t with { Value = t.Value + 10 });
        rig.Source.Default.Upsert(new Todo(1, "B", Value: 1));
        var second = rig.Table.Update(1, t => t with { Title = t.Title + "!" });
        Assert.Equal(new Todo(1, "B!", Value: 11), rig.Row);

        await rig.Fail(0, first);
        Assert.Equal(new Todo(1, "B!", Value: 1), rig.Row);
        await rig.Finish(1, second);
    }

    /// <summary>The save failed for the client only: the server has the value the later update was made on.</summary>
    [Fact]
    public async Task StackedUpdates_TheEarlierOneFailsAfterTheServerStoredIt_TheLaterOneStillCounts()
    {
        using var rig = new Rig<Todo>(t => t.Id, new Todo(1, "row", Value: 1));
        var first = rig.Table.Update(1, t => t with { Value = t.Value + 10 });
        rig.Source.Default.Upsert(new Todo(1, "row", Value: 11));
        var second = rig.Table.Update(1, t => t with { Value = t.Value + 5 });
        Assert.Equal(16, rig.Row.Value);

        await rig.Fail(0, first);
        Assert.Equal(16, rig.Row.Value);
        await rig.Finish(1, second);
    }

    /// <summary>The server already has the later update when the earlier one fails, so it can't be made on that row again.</summary>
    [Fact]
    public async Task StackedUpdates_TheEarlierOneFailsAfterTheLaterOneIsStored_TheLaterOneCountsOnce()
    {
        using var rig = new Rig<Todo>(t => t.Id, new Todo(1, "row", Value: 1));
        var first = rig.Table.Update(1, t => t with { Value = t.Value + 10 });
        var second = rig.Table.Update(1, t => t with { Value = t.Value + 5 });
        rig.Source.Default.Upsert(new Todo(1, "row", Value: 6));

        await rig.Fail(0, first);
        Assert.Equal(6, rig.Row.Value);
        await rig.Finish(1, second);
    }

    [Fact]
    public async Task StackedUpdatesOfARowWithoutSetters_TheLaterOneFinishesFirst_ItsValueStays()
    {
        using var rig = new Rig<FixedTodo>(t => t.Id, new FixedTodo(1, "row", Value: 1));
        var first = rig.Table.Update(1, t => t.With(title: "first"));
        var second = rig.Table.Update(1, t => t.With(title: "second"));

        rig.Source.Default.Upsert(new FixedTodo(1, "second", Value: 1));
        await rig.Finish(1, second);
        Assert.Equal(new FixedTodo(1, "second", Value: 1), rig.Row);

        await rig.Finish(0, first);
        Assert.Equal(new FixedTodo(1, "second", Value: 1), rig.Row);
    }

    /// <summary>The earlier, still pending update must not come back on top of the newer value.</summary>
    [Fact]
    public async Task StackedUpdates_TheLaterOneFinishesFirst_ItsValueStays()
    {
        using var rig = new Rig<Todo>(t => t.Id, new Todo(1, "row"));
        var first = rig.Table.Update(1, t => t with { Title = "first", Value = 1 });
        var second = rig.Table.Update(1, t => t with { Title = "second" });

        rig.Source.Default.Upsert(new Todo(1, "second"));
        await rig.Finish(1, second);
        Assert.Equal(new Todo(1, "second", Value: 1), rig.Row);

        rig.Source.Default.Upsert(new Todo(1, "second", Value: 1));
        await rig.Finish(0, first);
        Assert.Equal(new Todo(1, "second", Value: 1), rig.Row);
    }

    [Fact]
    public async Task TheUpdateRunsOnce_HoweverOftenTheServersRowChanges()
    {
        using var rig = new Rig<Todo>(t => t.Id, new Todo(1, "row"));
        var runs = 0;
        var tx = rig.Table.Update(1, t =>
        {
            runs++;
            return t with { Title = "mine" };
        });
        for (var i = 1; i <= 5; i++)
        {
            rig.Source.Default.Upsert(new Todo(1, "row", Value: i));
        }

        Assert.Equal(1, runs);
        Assert.Equal(new Todo(1, "mine", Value: 5), rig.Row);
        await rig.Finish(0, tx);
    }

    /// <summary>Without setters, what changed can't be put on another row, so the update itself runs again.</summary>
    [Fact]
    public async Task ARowWithoutSetters_IsUpdatedByRunningTheUpdateAgain()
    {
        using var rig = new Rig<FixedTodo>(t => t.Id, new FixedTodo(1, "row"));
        var tx = rig.Table.Update(1, t => t.With(title: "mine"));

        rig.Source.Default.Upsert(new FixedTodo(1, "theirs", Value: 9));
        Assert.Equal(new FixedTodo(1, "mine", Value: 9), rig.Row);

        await rig.Finish(0, tx);
        Assert.Equal(new FixedTodo(1, "theirs", Value: 9), rig.Row);
    }

    /// <summary>One table of one row, key 1, whose saves finish when the test says so.</summary>
    private sealed class Rig<TRow> : IDisposable
        where TRow : class
    {
        private readonly List<TaskCompletionSource> _saves = [];
        private readonly ServiceProvider _provider;
        private readonly IServiceScope _scope;
        private readonly IDisposable _subscription;

        public Rig(System.Linq.Expressions.Expression<Func<TRow, int>> key, TRow row)
        {
            Source = new InMemoryLiveSource<TRow, int>(key.Compile());
            Source.Default.Reset([row]);
            var services = new ServiceCollection();
            services.AddLiveSet().AddTable<TRow, int>(key.Compile(), t => t.InMemory(Source).OnUpdate(_ =>
            {
                _saves.Add(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                return _saves[^1].Task;
            }));
            _provider = services.BuildServiceProvider();
            _scope = _provider.CreateScope();
            Table = _scope.ServiceProvider.GetRequiredService<ILiveTable<TRow, int>>();
            _subscription = Table.Connect().Subscribe(changes => Seen.AddRange(changes.Select(c => c.Current)));
        }

        public InMemoryLiveSource<TRow, int> Source { get; }

        public ILiveTable<TRow, int> Table { get; }

        public TRow Row => Table.Lookup(1).Value;

        /// <summary>Every row a subscriber was shown.</summary>
        public List<TRow> Seen { get; } = [];

        public IEnumerable<int> Values => Seen.Cast<Todo>().Select(t => t.Value);

        public async Task Finish(int save, LiveTransaction transaction)
        {
            _saves[save].SetResult();
            await AsyncAssert.Within(transaction.IsPersisted);
        }

        public async Task Fail(int save, LiveTransaction transaction)
        {
            _saves[save].SetException(new InvalidOperationException("save failed"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.IsPersisted);
        }

        public void Dispose()
        {
            _subscription.Dispose();
            _scope.Dispose();
            _provider.Dispose();
        }
    }
}
