using LiveSet.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LiveSet.Fetch.Tests;

/// <summary>Pulls that fail where nobody may be looking.</summary>
public sealed class VisibleFailureTests
{
    private sealed record Todo(int Id, string Title);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstLoadThatTimesOut_IsLogged(bool onDemand)
    {
        var log = new LogCapture();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(log).SetMinimumLevel(LogLevel.Debug));
        services.AddLiveSet().AddTable<Todo, int>(r => r.Id, t =>
        {
            t.Fetch(async (_, _) =>
            {
                await TimedOutRequest.SendAsync();
                return (IEnumerable<Todo>)[];
            });
            if (onDemand)
            {
                t.OnDemand();
            }
        });
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        using var rows = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>().Query().Subscribe(_ => { });

        var entry = await log.NextAsync();
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<TaskCanceledException>(entry.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedFirstLoad_IsLogged(bool onDemand)
    {
        var log = new LogCapture();
        await using var provider = Build(log, () => throw new HttpRequestException("401"), onDemand ? t => t.OnDemand() : null);
        using var scope = provider.CreateScope();
        using var rows = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>().Query().Subscribe(_ => { });

        var entry = await log.NextAsync();
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("ILiveTable<Todo, Int32>", entry.Message, StringComparison.Ordinal);
        Assert.Equal("401", entry.Error!.Message);
    }

    [Fact]
    public async Task FailedRefresh_IsLoggedOncePerOutage()
    {
        var log = new LogCapture();
        var fail = false;
        await using var provider = Build(log, () => fail ? throw new HttpRequestException("503") : []);
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var rows = table.Query().Subscribe(_ => { });
        await table.RefreshAsync();

        for (var outage = 0; outage < 2; outage++)
        {
            fail = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => table.RefreshAsync());
            await Assert.ThrowsAsync<HttpRequestException>(() => table.RefreshAsync());
            Assert.Contains("Refreshing ILiveTable<Todo, Int32> failed", (await log.NextAsync()).Message, StringComparison.Ordinal);
            await log.AssertNoMoreAsync();

            fail = false;
            await table.RefreshAsync();
        }
    }

    private static ServiceProvider Build(LogCapture log, Func<IEnumerable<Todo>> rows, Action<LiveTableBuilder<Todo, int>>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(log));
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t =>
        {
            t.Fetch((_, _) => Task.FromResult(rows()));
            configure?.Invoke(t);
        });
        return services.BuildServiceProvider();
    }
}
