using System.Reactive.Linq;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary><c>ToListAsync</c>: the rows once, for code outside components.</summary>
public sealed class ToListAsyncTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly Todo[] Rows = [new(1, "c"), new(2, "a"), new(3, "b", Done: true), new(4, "d")];

    [Fact]
    public async Task WaitsForTheTable_AndLetsGoAfterwards()
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        var all = scope.Todos.ToListAsync();
        var open = scope.Todos.Where(t => !t.Done).OrderBy(t => t.Title).ToListAsync();
        host.Todos.Default.Upsert(Rows[0]);
        Assert.False(all.IsCompleted);

        host.Todos.Default.Reset(Rows);
        Assert.Equal([1, 2, 3, 4], (await all.WaitAsync(Timeout)).Select(t => t.Id).Order());
        Assert.Equal(["a", "c", "d"], (await open.WaitAsync(Timeout)).Select(t => t.Title));
        Assert.True(SpinWait.SpinUntil(() => host.Todos.Default.SubscriberCount == 0, Timeout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnDemand_LoadsOnlyWhatTheQueryAsksFor(bool alreadyShown)
    {
        using var host = Host.Create(t => t.OnDemand());
        using var scope = host.CreateScope();
        host.Todos.Default.Reset(Rows);
        host.Todos.Default.DeferSubsetLoads = true;
        var query = scope.Todos.Where(t => !t.Done).OrderByDescending(t => t.Title).Take(2);
        using var shown = alreadyShown ? query.Subscribe(_ => { }) : null;
        if (alreadyShown)
        {
            host.Todos.Default.CompleteDeferredSubsets();
        }

        var rows = query.ToListAsync();
        host.Todos.Default.CompleteDeferredSubsets();
        Assert.Equal(["d", "c"], (await rows.WaitAsync(Timeout)).Select(t => t.Title));
        Assert.Equal(1, host.Todos.Default.SubsetLoadCount);
    }

    [Fact]
    public async Task AJoin_WaitsForBothTables()
    {
        using var host = Host.Create(configureProjects: t => t.OnDemand());
        using var scope = host.CreateScope();
        host.Projects.Default.Reset([new Project(7, "seven")]);
        host.Projects.Default.DeferSubsetLoads = true;
        var rows = scope.Todos.Query().LeftJoin(scope.Projects, t => t.ProjectId, (t, p) => (t.Id, p?.Name)).ToListAsync();
        host.Todos.Default.Reset([new Todo(1, "a", ProjectId: 7)]);
        await Task.Delay(20);
        Assert.False(rows.IsCompleted);

        host.Projects.Default.CompleteDeferredSubsets();
        Assert.Equal([(1, "seven")], await rows.WaitAsync(Timeout));
    }

    [Fact]
    public async Task IncludesUnsavedChanges()
    {
        var save = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => save.Task));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset(Rows);
        using var held = scope.Todos.Connect().Subscribe();
        var update = scope.Todos.Update(1, t => t with { Title = "z" });
        Assert.Equal(["a", "b", "d", "z"], (await scope.Todos.Query().OrderBy(t => t.Title).ToListAsync().WaitAsync(Timeout)).Select(t => t.Title));
        save.SetResult();
        await update.AsTask().WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedLoad_Throws_AndTheNextCallTriesAgain(bool onDemand)
    {
        using var host = Host.Create(t => _ = onDemand ? t.OnDemand() : t);
        using var scope = host.CreateScope();
        host.Todos.Default.DeferSubsetLoads = true;
        var first = scope.Todos.Where(t => !t.Done).ToListAsync();
        host.Todos.Default.Fail(new InvalidOperationException("server down"));
        Assert.Equal("server down", (await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(Timeout))).Message);

        host.Todos.Default.Recover();
        host.Todos.Default.Reset(Rows);
        host.Todos.Default.DeferSubsetLoads = false;
        Assert.Equal(3, (await scope.Todos.Where(t => !t.Done).ToListAsync().WaitAsync(Timeout)).Count);
    }

    [Fact]
    public async Task CancelledOrDisposed_ItStopsWaiting()
    {
        using var host = Host.Create();
        var scope = host.CreateScope();
        using var stop = new CancellationTokenSource();
        var cancelled = scope.Todos.ToListAsync(stop.Token);
        var abandoned = scope.Todos.ToListAsync();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Timeout));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.Todos.ToListAsync(stop.Token));

        scope.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => abandoned.WaitAsync(Timeout));
    }

    [Theory]
    [InlineData(LiveSyncMode.Eager)]
    [InlineData(LiveSyncMode.OnDemand)]
    [InlineData(LiveSyncMode.Progressive)]
    public async Task WhenTheScopeEnds_NoCallWaitsForever(LiveSyncMode mode)
    {
        using var host = Host.Create(t => _ = mode switch
        {
            LiveSyncMode.OnDemand => t.OnDemand(),
            LiveSyncMode.Progressive => t.Progressive(),
            _ => t,
        });
        host.Todos.Default.DeferSubsetLoads = true;
        var scope = host.CreateScope();
        var byProject = LiveIndex.By((Todo t) => t.ProjectId);
        Task[] calls =
        [
            scope.Todos.ToListAsync(),
            scope.Todos.Where(t => !t.Done).ToListAsync(),
            scope.Todos.Where(byProject.Is(1)).ToListAsync(),
            scope.Todos.QueryWithMetadata().ToListAsync(),
            scope.Todos.Query().LeftJoin(scope.Projects, t => t.ProjectId, (t, p) => (t.Id, p?.Name)).ToListAsync(),
            scope.Projects.Query().LeftJoin(scope.Todos, p => p.Id, (p, t) => (p.Id, t?.Title)).ToListAsync(),
        ];
        scope.Dispose();
        foreach (var call in calls)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => call.WaitAsync(Timeout));
        }
    }

    [Fact]
    public async Task ManyAtOnce_WhileRowsArrive_AreNeverIncomplete()
    {
        using var host = Host.Create();
        var rows = Enumerable.Range(0, 200).Select(i => new Todo(i, "t")).ToArray();
        for (var round = 0; round < 50; round++)
        {
            host.Todos.Default.Reset([], isSynced: false);
            using var scope = host.CreateScope();
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => scope.Todos.ToListAsync())).ToArray();
            await Task.Run(() => host.Todos.Default.Reset(rows));
            foreach (var reader in readers)
            {
                Assert.Equal(200, (await reader.WaitAsync(Timeout)).Count);
            }
        }
    }
}
