using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary><c>.Local().Public()</c>: every scope of a container shares one set of rows.</summary>
public sealed class PublicLocalTableTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static IServiceCollection Services(Action<LiveTableBuilder<Todo, int>> configure)
    {
        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable(t => t.Id, configure)
            .AddTable<Project, int>(p => p.Id, t => t.Local([new Project(1, "one")]).Public());
        return services;
    }

    private static ServiceProvider Build(Action<LiveTableBuilder<Todo, int>>? configure = null) =>
        Services(configure ?? (t => t.Local([new Todo(1, "seed")]).Public()))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

    private static ILiveTable<Todo, int> Todos(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

    private static ILiveTable<Project, int> Projects(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<ILiveTable<Project, int>>();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeReachesEveryScope_AndLaterOnes(bool publicFirst)
    {
        using var root = Build(t => _ = publicFirst ? t.Public().Local([new Todo(1, "seed")]) : t.Local([new Todo(1, "seed")]).Public());
        using var a = root.CreateScope();
        using var b = root.CreateScope();
        using var rowsA = Todos(a).Connect().AsObservableCache();
        using var rowsB = Todos(b).Connect().AsObservableCache();

        await Todos(a).Insert(new Todo(2, "two")).AsTask().WaitAsync(Timeout);
        await Todos(b).Update(1, t => t with { Done = true }).AsTask().WaitAsync(Timeout);
        Assert.Equal(rowsA.Items.OrderBy(t => t.Id), rowsB.Items.OrderBy(t => t.Id));
        Assert.True(rowsA.Lookup(1).Value.Done);

        await Todos(b).Delete(2).AsTask().WaitAsync(Timeout);
        Assert.Equal([1], rowsA.Keys);

        using var late = root.CreateScope();
        using var rowsLate = Todos(late).Connect().AsObservableCache();
        Assert.True(Assert.Single(rowsLate.Items).Done);
    }

    [Fact]
    public async Task AScopeThatEnds_LeavesTheRowsToTheOthers()
    {
        using var root = Build();
        using var b = root.CreateScope();
        using var rowsB = Todos(b).Connect().AsObservableCache();
        using (var a = root.CreateScope())
        {
            await Todos(a).Insert(new Todo(2, "two")).AsTask().WaitAsync(Timeout);
        }

        await Todos(b).Insert(new Todo(3, "three")).AsTask().WaitAsync(Timeout);
        Assert.Equal([1, 2, 3], rowsB.Keys.Order());
        Assert.Null(((ILiveStatus)Todos(b)).Error);
    }

    /// <summary>What a component does when it is disposed, right before its circuit's scope.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AChangeRightBeforeTheScopeEnds_IsKept(bool someoneElseIsWriting, bool batch)
    {
        using var root = Build();
        using var b = root.CreateScope();
        using var rowsB = Todos(b).Connect().AsObservableCache();
        var other = someoneElseIsWriting ? await HoldWritesAsync(b) : null;
        using (var a = root.CreateScope())
        {
            _ = batch ? Todos(a).Batch(tx => tx.Delete(1)) : Todos(a).Delete(1);
        }

        other?.PublishAndRelease();
        Assert.True(SpinWait.SpinUntil(() => rowsB.Count == 0, Timeout));
    }

    [Fact]
    public async Task AnAbortedChange_IsNotMade()
    {
        using var root = Build();
        using var a = root.CreateScope();
        using var rows = Todos(a).Connect().AsObservableCache();
        var other = await HoldWritesAsync(a);
        var delete = Todos(a).Batch(tx => tx.Delete(1));
        Assert.Empty(rows.Items);

        delete.NotifyAborted(new InvalidOperationException("aborted"), null);
        other.PublishAndRelease();
        await Assert.ThrowsAnyAsync<Exception>(() => delete.AsTask().WaitAsync(Timeout));
        await Todos(a).Insert(new Todo(2, "after")).AsTask().WaitAsync(Timeout);

        // This abort fails the task at once, unlike a rollback, so the row can come back a moment later.
        await rows.CountChanged.FirstAsync(count => count == 2).ToTask().WaitAsync(Timeout);
        Assert.Equal([1, 2], rows.Keys.Order());
    }

    private static Task<ILocalPreparedBatch> HoldWritesAsync(IServiceScope scope) =>
        ((LocalLiveSource<Todo, int>)scope.ServiceProvider.GetRequiredService<LiveTableRegistration<Todo, int>>().Factory)
            .PrepareBatchAsync([], null, CancellationToken.None);

    [Fact]
    public async Task UpdatesMadeAtOnce_AllCount()
    {
        const int scopes = 8, updates = 50;
        using var root = Build();
        var open = Enumerable.Range(0, scopes).Select(_ => root.CreateScope()).ToArray();
        var watched = open.Select(s => Todos(s).Connect().AsObservableCache()).ToArray();
        await Todos(open[0]).Update(1, t => t with { Title = "0" }).AsTask().WaitAsync(Timeout);

        await Task.WhenAll(open.Select(scope => Task.Run(async () =>
        {
            for (var i = 0; i < updates; i++)
            {
                await Todos(scope).Update(1, t => t with { Title = $"{int.Parse(t.Title, System.Globalization.CultureInfo.InvariantCulture) + 1}" });
            }
        }))).WaitAsync(Timeout);

        for (var i = 0; i < 500 && !watched.All(w => w.Lookup(1).Value.Title == $"{scopes * updates}"); i++)
        {
            await Task.Delay(10);
        }

        Assert.All(watched, w => Assert.Equal($"{scopes * updates}", w.Lookup(1).Value.Title));
        Array.ForEach(watched, w => w.Dispose());
        Array.ForEach(open, s => s.Dispose());
    }

    /// <summary>The scopes create the two tables in opposite orders, which must not decide the order they lock them in.</summary>
    [Fact]
    public async Task TransactionsOverTwoSharedTables_DontWaitForEachOtherForever()
    {
        using var root = Build();
        using var a = root.CreateScope();
        using var b = root.CreateScope();
        _ = (Todos(a), Projects(a));
        _ = (Projects(b), Todos(b));

        await Task.WhenAll(new[] { a, b }.Select(scope => Task.Run(async () =>
        {
            var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
            for (var i = 0; i < 300; i++)
            {
                await transactions.Execute(tx =>
                {
                    tx.Update(Todos(scope), 1, t => t with { Title = t.Title + "." });
                    tx.Update(Projects(scope), 1, p => p with { Name = p.Name + "." });
                });
            }
        }))).WaitAsync(Timeout);

        using var late = root.CreateScope();
        using var todos = Todos(late).Connect().AsObservableCache();
        using var projects = Projects(late).Connect().AsObservableCache();
        Assert.Equal("seed".Length + 600, todos.Lookup(1).Value.Title.Length);
        Assert.Equal("one".Length + 600, projects.Lookup(1).Value.Name.Length);
    }

    [Fact]
    public async Task ContainersFromTheSameRegistration_DontShare()
    {
        var services = Services(t => t.Local().Public());
        using var one = services.BuildServiceProvider();
        using var two = services.BuildServiceProvider();
        using var a = one.CreateScope();
        using var b = two.CreateScope();
        using var rowsB = Todos(b).Connect().AsObservableCache();

        await Todos(a).Insert(new Todo(1, "a")).AsTask().WaitAsync(Timeout);
        Assert.Empty(rowsB.Items);
    }

    private sealed record Project(int Id, string Name);
}
