using System.Collections.Concurrent;
using System.Reactive.Subjects;
using System.Security.Claims;
using DynamicData;
using LiveSet;
using LiveSet.Fetch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LiveSet.Fetch.Tests;

public sealed class FetchSubsetTests
{
    private sealed record Todo(int Id, string Title, int ProjectId, bool Done = false);

    [Fact]
    public async Task OnDemand_PushesSubsetToFetchRequest_CollapsesSamePartitionAcrossScopes_AndStopsPollingWhenDisposed()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var recorded = new ConcurrentQueue<(string User, LiveSubset? Subset)>();
        var allRows = new List<Todo>
        {
            new(1, "p1-a", ProjectId: 1),
            new(2, "p1-b", ProjectId: 1),
            new(3, "p2-a", ProjectId: 2),
        };

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddScoped<CircuitUser>();
        services.AddScoped<ILiveUser>(sp => sp.GetRequiredService<CircuitUser>());
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t
            .OnDemand()
            .Fetch(
                (request, _) =>
                {
                    var uid = request.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anon";
                    recorded.Enqueue((uid, request.Subset));
                    var subset = request.Subset;
                    IEnumerable<Todo> result = allRows;
                    if (subset?.Where is LiveWhereComparison { Column: "ProjectId", Operator: LiveComparisonOperator.Equal, Value: int pid })
                    {
                        result = result.Where(r => r.ProjectId == pid);
                    }

                    if (subset?.Limit is { } lim)
                    {
                        result = result.OrderBy(r => r.Id).Take(lim);
                    }

                    return Task.FromResult(result);
                },
                o => o.PollEvery(TimeSpan.FromSeconds(10))));

        await using var provider = services.BuildServiceProvider();

        // Scope 1 connects raw table: 0 fetch calls before any query subscribes!
        using var ada1 = Open(provider, "ada");
        using var raw1 = ada1.Table.Connect().AsObservableCache();
        await Task.Delay(30);
        Assert.Empty(recorded);
        Assert.Empty(raw1.Items);

        // Ada opens a pushed-down query in Scope 1: Where + OrderBy + Limit(1)
        var q1Stream = ada1.Table.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Limit(1);
        var q1Status = Assert.Single(q1Stream.Sources);
        using var q1 = q1Stream.AsObservableCache();
        await WaitUntil(() => q1Status.IsSynced && q1.Count == 1);

        var firstReq = Assert.Single(recorded);
        Assert.Equal("ada", firstReq.User);
        Assert.NotNull(firstReq.Subset);
        Assert.Equal(new LiveWhereComparison("ProjectId", LiveComparisonOperator.Equal, 1, ColumnCanBeNull: false), firstReq.Subset!.Where);
        Assert.Equal([new LiveOrderClause("Id", LiveSortDirection.Ascending)], firstReq.Subset.OrderBy);
        Assert.Equal(1, firstReq.Subset.Limit);
        Assert.Equal([1], q1.Items.Select(r => r.Id));

        // Ada's second scope subscribing to the identical subset reuses the warm shared subset slot with 0 new fetch calls!
        using var ada2 = Open(provider, "ada");
        var q2Stream = ada2.Table.Where(r => 1 == r.ProjectId).OrderBy(r => r.Id).Limit(1);
        using var q2 = q2Stream.AsObservableCache();
        await WaitUntil(() => q2.Count == 1);
        Assert.Single(recorded);

        // Grace (different user partition) triggers her own subset fetch!
        using var grace = Open(provider, "grace");
        using var qGrace = grace.Table.Where(r => r.ProjectId == 1).OrderBy(r => r.Id).Limit(1).AsObservableCache();
        await WaitUntil(() => qGrace.Count == 1);
        Assert.Equal(2, recorded.Count);

        qGrace.Dispose();
        grace.Dispose();
        await Task.Delay(20);

        // Advance poll timer: only Ada's active subset polls (1 poll call, not Grace's disposed one!).
        var countBeforePoll = recorded.Count;
        time.Advance(TimeSpan.FromSeconds(10));
        await WaitUntil(() => recorded.Count == countBeforePoll + 1);
        await Task.Delay(25);
        Assert.Equal(countBeforePoll + 1, recorded.Count);

        // Dispose both of Ada's queries: subsequent timer ticks make 0 fetch calls!
        q1.Dispose();
        q2.Dispose();
        await Task.Delay(25);
        var countAfterDispose = recorded.Count;
        time.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(30);
        Assert.Equal(countAfterDispose, recorded.Count);
    }

    [Fact]
    public async Task OnDemand_MutationRefetchAsync_AndTableRefreshAsync_RefreshActiveSubsets()
    {
        var serverRows = new ConcurrentDictionary<int, Todo>
        {
            [1] = new(1, "initial", ProjectId: 1),
        };

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t
            .OnDemand()
            .Fetch(
                (request, _) =>
                {
                    var items = serverRows.Values.AsEnumerable();
                    if (request.Subset?.Where is LiveWhereComparison { Column: "ProjectId", Value: int pid })
                    {
                        items = items.Where(r => r.ProjectId == pid);
                    }

                    return Task.FromResult<IEnumerable<Todo>>(items.ToList());
                },
                refetchAfterMutations: false)
            .Public()
            .OnInsert(async ctx =>
            {
                var row = ctx.Modified!;
                serverRows[row.Id] = row;
                await ctx.RefetchAsync();
            }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var stream = table.Where(r => r.ProjectId == 1);
        var status = Assert.Single(stream.Sources);
        using var cache = stream.AsObservableCache();
        await WaitUntil(() => status.IsSynced && cache.Count == 1);

        // Optimistic Insert + ctx.RefetchAsync() refreshes active subset and settles transaction!
        var tx = table.Insert(new Todo(2, "created", ProjectId: 1));
        await tx.IsPersisted;
        Assert.Equal(LiveTransactionState.Completed, tx.State);
        Assert.Equal([1, 2], cache.Items.Select(r => r.Id).Order());

        // External backend edit + explicit table.RefreshAsync() updates active subset!
        serverRows[1] = new Todo(1, "server-updated", ProjectId: 1);
        await table.RefreshAsync();
        Assert.Equal("server-updated", cache.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task Progressive_ServesFastSubsetWhileFullPullIsInFlight_ThenHandsOffToEager()
    {
        var fullPullGate = new TaskCompletionSource<IEnumerable<Todo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subsetCalls = 0;
        var fullCalls = 0;

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t
            .Progressive()
            .Fetch(
                (request, _) =>
                {
                    if (request.Subset is not null)
                    {
                        Interlocked.Increment(ref subsetCalls);
                        return Task.FromResult<IEnumerable<Todo>>([new Todo(1, "fast-subset", ProjectId: 1)]);
                    }

                    Interlocked.Increment(ref fullCalls);
                    return fullPullGate.Task;
                })
            .Public());

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        var q1Stream = table.Where(r => r.ProjectId == 1);
        var q1Status = Assert.Single(q1Stream.Sources);
        using var q1 = q1Stream.AsObservableCache();

        // Fast subset finishes immediately while full pull is still blocked on fullPullGate!
        await WaitUntil(() => q1Status.IsSynced && q1.Count == 1);
        Assert.False(table.IsSynced);
        Assert.Equal("fast-subset", q1.Lookup(1).Value.Title);
        Assert.Equal(1, Volatile.Read(ref subsetCalls));
        Assert.Equal(1, Volatile.Read(ref fullCalls));

        // Now complete the full background fetch!
        fullPullGate.SetResult([
            new Todo(1, "fast-subset", ProjectId: 1),
            new Todo(2, "full-p2", ProjectId: 2),
        ]);

        await WaitUntil(() => table.IsSynced);
        Assert.Equal("fast-subset", q1.Lookup(1).Value.Title);

        // New queries now evaluate purely in-memory against the full synced table with 0 new subset pulls!
        using var q2 = table.Where(r => r.ProjectId == 2).AsObservableCache();
        Assert.Equal(["full-p2"], q2.Items.Select(r => r.Title));
        Assert.Equal(1, Volatile.Read(ref subsetCalls));
    }

    private static Circuit Open(ServiceProvider provider, string userId)
    {
        var scope = provider.CreateScope();
        var user = scope.ServiceProvider.GetRequiredService<CircuitUser>();
        user.Principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "test"));
        return new Circuit(scope, scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>());
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(5);
        }
    }

    private sealed class Circuit(IServiceScope scope, ILiveTable<Todo, int> table) : IDisposable
    {
        public IServiceScope Scope { get; } = scope;

        public ILiveTable<Todo, int> Table { get; } = table;

        public void Dispose() => Scope.Dispose();
    }

    private sealed class CircuitUser : ILiveUser, IDisposable
    {
        private readonly BehaviorSubject<ClaimsPrincipal> _user = new(new ClaimsPrincipal(new ClaimsIdentity()));

        public ClaimsPrincipal Principal
        {
            get => _user.Value;
            set => _user.OnNext(value);
        }

        public IObservable<ClaimsPrincipal> User => _user;

        public void Dispose() => _user.Dispose();
    }
}
