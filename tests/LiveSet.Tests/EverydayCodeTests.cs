using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>Handlers written the obvious way: the row without <c>!</c>, and whatever integer the API returns as a txid.</summary>
public sealed class EverydayCodeTests
{
    [Fact]
    public async Task ATxidOfAnyIntegerType_IsWaitedFor()
    {
        await Waits(42);
        await Waits(42u);
        await Waits(42L);
        await Waits(42UL);

        static async Task Waits<T>(T txid)
        {
            var source = new InMemoryLiveSource<Todo, int>(r => r.Id);
            await using var provider = Build(source, t => t.OnUpdate(ctx => ctx.WaitForTxAsync(txid, ctx.CancellationToken)));
            using var scope = provider.CreateScope();
            var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            using var rows = table.Connect().Subscribe(_ => { });

            var tx = table.Update(1, t => t with { Title = "new" });
            await Task.Delay(50);
            Assert.False(tx.IsPersisted.IsCompleted);

            source.Default.Upsert(new Todo(1, "new"));
            source.Default.CompleteTx(42);
            await tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task ATokenTheSourceCannotHave_IsNamed()
    {
        await using var negative = Build(new(r => r.Id), t => t.OnUpdate(ctx => ctx.WaitForTxAsync(-1, ctx.CancellationToken)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Update(negative));

        await using var tooLarge = Build(new(r => r.Id), t => t.OnUpdate(ctx => ctx.WaitForTxAsync(ulong.MaxValue, ctx.CancellationToken)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Update(tooLarge));

        await using var text = Build(new(r => r.Id), t => t.OnUpdate(ctx => ctx.WaitForTxAsync("42", ctx.CancellationToken)));
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Update(text));
        Assert.Contains("ILiveTable<Todo, Int32> can't wait for a String", error.Message, StringComparison.Ordinal);

        static async Task Update(ServiceProvider provider)
        {
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>()
                .Update(1, t => t with { Title = "new" }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Row_IsTheNewRow_OrTheDeletedOne(bool batch)
    {
        List<(LiveMutationKind, string)> seen = [];
        Task Record(MutationContext<Todo, int> ctx)
        {
            lock (seen)
            {
                seen.Add((ctx.Kind, ctx.Row.Title));
            }

            return Task.CompletedTask;
        }

        await using var provider = Build(new(r => r.Id), t => t.OnInsert(Record).OnUpdate(Record).OnDelete(Record));
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var rows = table.Connect().Subscribe(_ => { });
        if (batch)
        {
            // A batch of one change runs that change's own handler.
            await table.Batch(b => b.Insert(new Todo(9, "added"))).IsPersisted;
            await table.Batch(b => b.Update(1, t => t with { Title = "renamed" })).IsPersisted;
            await table.Batch(b => b.Delete(2)).IsPersisted;
        }
        else
        {
            await table.Insert(new Todo(9, "added")).IsPersisted;
            await table.Update(1, t => t with { Title = "renamed" }).IsPersisted;
            await table.Delete(2).IsPersisted;
        }

        Assert.Equal(
            [(LiveMutationKind.Insert, "added"), (LiveMutationKind.Update, "renamed"), (LiveMutationKind.Delete, "second")],
            seen);
    }

    [Fact]
    public async Task Row_InABatchHandler()
    {
        string[] titles = [];
        await using var provider = Build(new(r => r.Id), t => t.OnBatch(ctx =>
        {
            titles = [.. ctx.Mutations.Select(m => m.Row.Title)];
            return Task.CompletedTask;
        }));
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var rows = table.Connect().Subscribe(_ => { });
        await table.Batch(b =>
        {
            b.Update(1, t => t with { Title = "renamed" });
            b.Delete(2);
        }).IsPersisted;
        Assert.Equal(["renamed", "second"], titles);
    }

    private static ServiceProvider Build(InMemoryLiveSource<Todo, int> source, Action<LiveTableBuilder<Todo, int>> configure)
    {
        source.Default.Reset([new(1, "first"), new(2, "second")]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(r => r.Id, t => configure(t.InMemory(source)));
        return services.BuildServiceProvider();
    }

    private sealed record Todo(int Id, string Title);
}
