using System.Net.Http.Json;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Fetch.Tests;

/// <summary><c>Fetch</c> takes whatever collection the API client returns.</summary>
public sealed class EverydayCodeTests
{
    private static readonly HttpClient Http = new(new Json("[{\"id\":1,\"title\":\"a\"}]")) { BaseAddress = new Uri("http://localhost") };

    [Fact]
    public async Task Fetch_TakesAnyCollection()
    {
        await Loads(t => t.Fetch((_, ct) => Http.GetFromJsonAsync<List<Todo>>("todos", ct)));
        await Loads(t => t.Fetch((_, ct) => Http.GetFromJsonAsync<Todo[]>("todos", ct), o => o.PollInterval = TimeSpan.FromMinutes(1)));
        await Loads(t => t.Fetch(async (_, ct) => await Http.GetFromJsonAsync<List<Todo>>("todos", ct) ?? []));
        await Loads(t => t.Fetch((_, _) => Task.FromResult<IReadOnlyList<Todo>>([new(1, "a")]), o => o.RefreshAfterMutations = false));
        await Loads(t => t.Fetch((_, _) => Task.FromResult<HashSet<Todo>>([new(1, "a")])));

        // The original signature.
        await Loads(t => t.Fetch((_, _) => Task.FromResult<IEnumerable<Todo>>([new(1, "a")])));
        Func<FetchRequest, CancellationToken, Task<IEnumerable<Todo>>> declared = (_, _) => Task.FromResult<IEnumerable<Todo>>([new(1, "a")]);
        await Loads(t => t.Fetch(declared));

        static async Task Loads(Action<LiveTableBuilder<Todo, int>> configure)
        {
            await using var provider = Build(configure);
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var rows = table.Connect().AsObservableCache();
            await table.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(new Todo(1, "a"), Assert.Single(rows.Items));
        }
    }

    [Fact]
    public async Task NullFromATypedCollection_IsAFailedPull()
    {
        await using var provider = Build(t => t.Fetch((_, _) => Task.FromResult<List<Todo>?>(null)));
        using var scope = provider.CreateScope();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>().RefreshAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("returned null", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshingATableThatIsNotFetched_SaysSo()
    {
        await using var provider = Build(t => t.InMemory(new InMemoryLiveSource<Todo, int>(r => r.Id)));
        using var scope = provider.CreateScope();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>().RefreshAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("can't be read again", error.Message, StringComparison.Ordinal);
    }

    private static ServiceProvider Build(Action<LiveTableBuilder<Todo, int>> configure)
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(r => r.Id, configure);
        return services.BuildServiceProvider();
    }

    private sealed record Todo(int Id, string Title);

    private sealed class Json(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
    }
}
