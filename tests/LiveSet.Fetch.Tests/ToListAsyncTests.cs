using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Fetch.Tests;

public sealed class ToListAsyncTests
{
    private sealed record Item(int Id);

    [Fact]
    public async Task EachCallAsksTheServer_AndAnOldErrorIsForgotten()
    {
        var timeout = TimeSpan.FromSeconds(10);
        var calls = 0;
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Item, int>(i => i.Id, t => t.Fetch(async (_, ct) =>
        {
            await Task.Delay(5, ct);
            return Interlocked.Increment(ref calls) == 1 ? throw new HttpRequestException("server down") : new List<Item> { new(calls) };
        }));
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var items = scope.ServiceProvider.GetRequiredService<ILiveTable<Item, int>>();

        await Assert.ThrowsAsync<HttpRequestException>(() => items.ToListAsync().WaitAsync(timeout));
        Assert.Equal([new Item(2)], await items.ToListAsync().WaitAsync(timeout));
    }
}
