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
        Assert.Equal("fetch:user:ada", first.Table.SourceKey);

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
        Assert.Equal("fetch:user:ada", ada.Table.SourceKey);
        Assert.Equal("fetch:user:grace", grace.Table.SourceKey);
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

    private static ServiceProvider Host(FakeTimeProvider time, Action fetched, bool publicData)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        var tables = services.AddLiveSet()
            .AddTable<Todo, int>(row => row.Id, table =>
            {
                table.Fetch(
                    (_, _) =>
                    {
                        fetched();
                        return Task.FromResult<IEnumerable<Todo>>([new Todo(1, "one")]);
                    },
                    options => options.PollEvery(TimeSpan.FromSeconds(10)));
                if (publicData)
                {
                    table.Public();
                }
            });
        _ = tables;
        services.AddScoped<CircuitUser>();
        services.AddScoped<ILiveUser>(sp => sp.GetRequiredService<CircuitUser>());
        return services.BuildServiceProvider();
    }

    private static Circuit Open(ServiceProvider provider, string userId)
    {
        var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<CircuitUser>().Principal = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], authenticationType: "test"));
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

    private sealed class CircuitUser : ILiveUser
    {
        public ClaimsPrincipal Principal { get; set; } = new(new ClaimsIdentity());

        public IObservable<ClaimsPrincipal> User => System.Reactive.Linq.Observable.Return(Principal);
    }
}
