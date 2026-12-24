using System.Diagnostics;
using System.Reflection;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class ClearerNamesTests
{
    [Fact]
    public async Task WaitForPersistAsync_IsTheSave_AndCancellingLeavesTheSaveAlone()
    {
        var save = new TaskCompletionSource();
        await using var provider = Build(t => t.OnUpdate(_ => save.Task));
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var tx = table.Update(1, t => t with { Title = "new" });

        using var cancelled = new CancellationTokenSource();
        var waiting = tx.WaitForPersistAsync(cancelled.Token);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.False(tx.IsPersisted.IsCompleted);

        save.SetResult();
        await tx.WaitForPersistAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(LiveTransactionState.Completed, tx.State);
    }

    [Fact]
    public async Task TheDebugger_ShowsWhatMatters()
    {
        await using var provider = Build(t => t.OnUpdate(_ => throw new HttpRequestException("500")));
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        Assert.Equal("ILiveTable<Todo, Int32>: not synced, 0 pending", Display(table));
        using var rows = table.Connect().Subscribe(_ => { });
        Assert.Equal("ILiveTable<Todo, Int32>: synced, 0 pending", Display(table));

        var tx = table.Update(1, t => t with { Title = "new" });
        await Assert.ThrowsAsync<HttpRequestException>(() => tx.WaitForPersistAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal($"ILiveTable<Todo, Int32>.Update(...) #{tx.Sequence}: Failed (HttpRequestException: 500)", Display(tx));
    }

    private static string? Display(object value)
    {
        Assert.Equal("{DebuggerDisplay,nq}", value.GetType().GetCustomAttribute<DebuggerDisplayAttribute>()?.Value);
        return (string?)value.GetType().GetProperty("DebuggerDisplay", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value);
    }

    private static ServiceProvider Build(Action<LiveTableBuilder<Todo, int>> configure)
    {
        var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
        source.Default.Reset([new(1, "first")]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(r => r.Id, t => configure(t.InMemory(source)));
        return services.BuildServiceProvider();
    }

    private sealed record Todo(int Id, string Title);
}
