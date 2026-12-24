using System.Security.Claims;
using DynamicData;
using LiveSet;
using LiveSet.Fetch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LiveSet.Fetch.Tests;

public sealed class FetchSharingTests
{
    private sealed record Todo(int Id, string Title);

    [Fact]
    public async Task SameUser_SharesOnePoll_AndALateScopeGetsTheRowsWithoutAnotherPull()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var calls = 0;
        await using var provider = Host(time, () => Interlocked.Increment(ref calls), publicData: false);
        using var first = Open(provider, "ada");
        using var firstCache = first.Table.Connect().AsObservableCache();
        await WaitUntil(() => first.Table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal("fetch:user:test::::id:ada", first.Table.SourceKey);

        using var second = Open(provider, "ada");
        using var secondCache = second.Table.Connect().AsObservableCache();
        await WaitUntil(() => second.Table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal("one", secondCache.Lookup(1).Value.Title);

        time.Advance(TimeSpan.FromSeconds(10));
        await WaitUntil(() => Volatile.Read(ref calls) == 2);
        await Task.Delay(25);
        Assert.Equal(2, Volatile.Read(ref calls));

        first.Scope.Dispose();
        time.Advance(TimeSpan.FromSeconds(10));
        await WaitUntil(() => Volatile.Read(ref calls) == 3);
        Assert.True(second.Table.IsSynced);
    }

    [Fact]
    public async Task TwoUsers_PollSeparately_UnlessTheTableIsPublic()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var calls = 0;
        await using var provider = Host(time, () => Interlocked.Increment(ref calls), publicData: false);
        using var ada = Open(provider, "ada");
        using var grace = Open(provider, "grace");
        using var adaCache = ada.Table.Connect().AsObservableCache();
        using var graceCache = grace.Table.Connect().AsObservableCache();
        await WaitUntil(() => ada.Table.IsSynced && grace.Table.IsSynced);
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.Equal("fetch:user:test::::id:ada", ada.Table.SourceKey);
        Assert.Equal("fetch:user:test::::id:grace", grace.Table.SourceKey);
        Assert.Equal("one", adaCache.Lookup(1).Value.Title);
        Assert.Equal("one", graceCache.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task Public_IsOnePollForEveryUser()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var calls = 0;
        await using var provider = Host(time, () => Interlocked.Increment(ref calls), publicData: true);
        using var ada = Open(provider, "ada");
        using var grace = Open(provider, "grace");
        using var adaCache = ada.Table.Connect().AsObservableCache();
        using var graceCache = grace.Table.Connect().AsObservableCache();
        await WaitUntil(() => ada.Table.IsSynced && grace.Table.IsSynced);
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(FetchLiveSetExtensions.DefaultKey, ada.Table.SourceKey);
        Assert.Equal(FetchLiveSetExtensions.DefaultKey, grace.Table.SourceKey);
        Assert.Equal("one", graceCache.Lookup(1).Value.Title);
        Assert.Equal("one", adaCache.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task ThePull_RunsAsThePartitionsUser_AndAPublicPullAsNobody()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var seen = new System.Collections.Concurrent.ConcurrentBag<string>();
        await using (var provider = Host(time, request => seen.Add(UserOf(request)), publicData: false))
        {
            using var ada = Open(provider, "ada").Watched();
            using var grace = Open(provider, "grace").Watched();
            await WaitUntil(() => ada.Table.IsSynced && grace.Table.IsSynced);
        }

        Assert.Equal(["ada", "grace"], seen.Order());

        seen.Clear();
        await using (var provider = Host(time, request => seen.Add(UserOf(request)), publicData: true))
        {
            using var ada = Open(provider, "ada").Watched();
            await WaitUntil(() => ada.Table.IsSynced);
        }

        Assert.Equal(["anonymous"], seen);

        static string UserOf(FetchRequest request) =>
            request.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anonymous";
    }

    [Fact]
    public async Task AnAuthenticatedUserWithNoStableId_SharesWithNobody()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var calls = 0;
        await using var provider = Host(time, () => Interlocked.Increment(ref calls), publicData: false);
        using var first = Open(provider, userId: null).Watched();
        using var second = Open(provider, userId: null).Watched();
        using var anonymous = OpenAnonymous(provider).Watched();
        await WaitUntil(() => first.Table.IsSynced && second.Table.IsSynced && anonymous.Table.IsSynced);
        Assert.Equal(3, Volatile.Read(ref calls));
        Assert.StartsWith("fetch:private:", first.Table.SourceKey);
        Assert.StartsWith("fetch:private:", second.Table.SourceKey);
        Assert.NotEqual(first.Table.SourceKey, second.Table.SourceKey);
        Assert.Equal("fetch:user:anonymous", anonymous.Table.SourceKey);
    }

    [Fact]
    public async Task AContextValue_SplitsTheUsersPartition()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var workspaces = new System.Collections.Concurrent.ConcurrentBag<string>();
        await using var provider = Host(
            time,
            request => workspaces.Add(request.Context.Get(Workspace) ?? "none"),
            publicData: false,
            withWorkspace: true);
        using var a1 = Open(provider, "ada", "acme").Watched();
        using var a2 = Open(provider, "ada", "acme").Watched();
        using var b = Open(provider, "ada", "globex").Watched();
        await WaitUntil(() => a1.Table.IsSynced && a2.Table.IsSynced && b.Table.IsSynced);
        Assert.Equal(["acme", "globex"], workspaces.Order());
        Assert.Equal(a1.Table.SourceKey, a2.Table.SourceKey);
        Assert.Equal("fetch:user:test::::id:ada|workspace=globex", b.Table.SourceKey);
    }

    private static readonly AsyncLocal<string?> Cookie = new();

    [Fact]
    public async Task ASharedPull_DoesNotCarryTheFirstCircuitsExecutionContext()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var provider = Host(time, _ => seen.Enqueue(Cookie.Value ?? "none"), publicData: true);

        Circuit ada;
        Cookie.Value = "ada-cookie";
        try
        {
            ada = Open(provider, "ada").Watched();
        }
        finally
        {
            Cookie.Value = null;
        }

        using (ada)
        {
            await WaitUntil(() => ada.Table.IsSynced);
            time.Advance(TimeSpan.FromSeconds(10));
            await WaitUntil(() => seen.Count == 2);
        }

        Assert.Equal(["none", "none"], seen);
    }

    [Fact]
    public async Task APoll_RunsAsTheLatestPrincipalOfItsPartition_AfterATokenRefresh()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var roles = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var provider = Host(time, request => roles.Enqueue(request.User.FindFirst("role")?.Value ?? "none"), publicData: false);
        using var first = Open(provider, "ada").Watched();
        using var second = Open(provider, "ada").Watched(); // shares the pull first started
        await WaitUntil(() => first.Table.IsSynced && second.Table.IsSynced);
        Assert.Equal(["none"], roles);

        // The second circuit's token is refreshed: same user, same partition key, so the same pull.
        second.Scope.ServiceProvider.GetRequiredService<CircuitUser>().Principal = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "ada"), new Claim("role", "editor")], "test"));
        Assert.Equal(first.Table.SourceKey, second.Table.SourceKey);

        time.Advance(TimeSpan.FromSeconds(10));
        await WaitUntil(() => roles.Count == 2);
        Assert.Equal(["none", "editor"], roles);
    }

    [Fact]
    public async Task SeparateContainersFromSameServiceCollection_DoNotSharePolls()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddLiveSet()
            .AddTable<Todo, int>(row => row.Id, table => table
                .Fetch((_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult<IEnumerable<Todo>>([new Todo(1, "one")]);
                })
                .Public());

        await using var providerA = services.BuildServiceProvider();
        await using var providerB = services.BuildServiceProvider();
        using var scopeA = providerA.CreateScope();
        using var scopeB = providerB.CreateScope();
        var tableA = scopeA.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var tableB = scopeB.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var subA = tableA.Connect().Subscribe();
        using var subB = tableB.Connect().Subscribe();

        await WaitUntil(() => tableA.IsSynced && tableB.IsSynced);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task TerminatedSharedFetchWithZeroObservers_IsEvictedAndReconnectsOnNextLease()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var failGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddLiveSet()
            .AddTable<Todo, int>(row => row.Id, table => table
                .Fetch(async (_, ct) =>
                {
                    var n = Interlocked.Increment(ref calls);
                    if (n == 1)
                    {
                        await failGate.Task.WaitAsync(ct);
                        throw new InvalidOperationException("upstream died");
                    }

                    return [new Todo(1, $"ok-{n}")];
                }, o => o.KeepStaleOnPollError = false)
                .Public());

        await using var provider = services.BuildServiceProvider();
        var shareScope = provider.CreateScope();
        var factory = provider.GetRequiredService<LiveTableOptions<Todo, int>>().SourceFactory!(shareScope.ServiceProvider);
        var key = new LiveSourceRef(FetchLiveSetExtensions.DefaultKey);
        var lease1 = factory.Create(key, seed: null);
        // Start loop, then unsubscribe before failure lands (lease1 still holds refcount, 0 observers).
        var sub1 = lease1.Sync.Batches.Subscribe(_ => { }, _ => { });
        await WaitUntil(() => Volatile.Read(ref calls) == 1);
        sub1.Dispose();

        failGate.SetResult();
        await WaitUntil(() => lease1.Sync.IsTerminated);

        // Next lease must not reuse the terminated sync; it must create a fresh one.
        using var scope2 = provider.CreateScope();
        var table2 = scope2.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var cache2 = table2.Connect().AsObservableCache();
        await WaitUntil(() => table2.IsSynced);
        Assert.Equal("ok-2", cache2.Lookup(1).Value.Title);

        await lease1.DisposeAsync();
        shareScope.Dispose();
    }

    private static readonly LiveContextKey<string> Workspace = new("workspace");

    private static ServiceProvider Host(FakeTimeProvider time, Action fetched, bool publicData) =>
        Host(time, _ => fetched(), publicData);

    private static ServiceProvider Host(
        FakeTimeProvider time,
        Action<FetchRequest> fetched,
        bool publicData,
        bool withWorkspace = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        var tables = services.AddLiveSet()
            .AddTable<Todo, int>(row => row.Id, table =>
            {
                table.Fetch(
                    (request, _) =>
                    {
                        fetched(request);
                        return Task.FromResult<IEnumerable<Todo>>([new Todo(1, "one")]);
                    },
                    options => options.PollInterval = TimeSpan.FromSeconds(10));
                if (publicData)
                {
                    table.Public();
                }
            });
        if (withWorkspace)
        {
            tables.WithContext(
                Workspace,
                sp => System.Reactive.Linq.Observable.Return(sp.GetRequiredService<CircuitUser>().Workspace));
        }

        services.AddScoped<CircuitUser>();
        services.AddScoped<ILiveUser>(sp => sp.GetRequiredService<CircuitUser>());
        return services.BuildServiceProvider();
    }

    private static Circuit Open(ServiceProvider provider, string? userId, string workspace = "default")
    {
        var scope = provider.CreateScope();
        var user = scope.ServiceProvider.GetRequiredService<CircuitUser>();
        Claim[] claims = userId is null ? [new Claim("role", "member")] : [new Claim(ClaimTypes.NameIdentifier, userId)];
        user.Principal = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "test"));
        user.Workspace = workspace;
        return new Circuit(scope, scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>());
    }

    private static Circuit OpenAnonymous(ServiceProvider provider)
    {
        var scope = provider.CreateScope();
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

        /// <summary>Subscribes, so the table starts its source.</summary>
        public Circuit Watched()
        {
            _watch = Table.Connect().Subscribe();
            return this;
        }

        private IDisposable? _watch;

        public void Dispose()
        {
            _watch?.Dispose();
            Scope.Dispose();
        }
    }

    private sealed class CircuitUser : ILiveUser, IDisposable
    {
        private readonly System.Reactive.Subjects.BehaviorSubject<ClaimsPrincipal> _user = new(new ClaimsPrincipal(new ClaimsIdentity()));

        /// <summary>The circuit's user; setting it later is a sign-in change or a token refresh.</summary>
        public ClaimsPrincipal Principal
        {
            get => _user.Value;
            set => _user.OnNext(value);
        }

        public string Workspace { get; set; } = "default";

        public IObservable<ClaimsPrincipal> User => _user;

        public void Dispose() => _user.Dispose();
    }
}
