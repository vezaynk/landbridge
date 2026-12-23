using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor.Tests;

public sealed class PacedMutationHookTests
{
    [Fact]
    public async Task SameLinePacedMutations_KeepTheirOwnPersistAndStrategy()
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Row, int>(r => r.Id, b => b.Local([new Row(1, "a")]));
        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Row, int>>();
        var tx = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        var saved = new List<string>();
        Action<string, ILiveTransactionBuilder> edit = (title, b) => b.Update(table, 1, r => r with { Title = title });
        Func<LivePacedContext, Task> first = _ => { saved.Add("first"); return Task.CompletedTask; };
        Func<LivePacedContext, Task> second = _ => { saved.Add("second"); return Task.CompletedTask; };
        var now = LivePacingStrategy.Queue(TimeSpan.Zero);
        var later = LivePacingStrategy.Debounce(TimeSpan.FromHours(1));
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });

        (LivePacedMutations<string> A, LivePacedMutations<string> B) Persists() => (binder.UsePacedMutations(tx, edit, first, now), binder.UsePacedMutations(tx, edit, second, now));
        (LivePacedMutations<string> A, LivePacedMutations<string> B) Strategies() => (binder.UsePacedMutations(tx, edit, first, now), binder.UsePacedMutations(tx, edit, first, later));
        var persists = Persists();
        var strategies = Strategies();
        Assert.Equal(persists, Persists());
        Assert.Equal(strategies, Strategies());

        await persists.A.Mutate("x").IsPersisted.WaitAsync(TimeSpan.FromSeconds(5));
        await persists.B.Mutate("y").IsPersisted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["first", "second"], saved);
    }

    [Fact]
    public async Task UsePacedMutations_IsOnePerCallSite_AndDisposingTheBinderPersistsWhatIsPending()
    {
        var source = new InMemoryLiveSource<Row, int>(r => r.Id);
        source.Default.Reset([new Row(1, "a")]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Row, int>(r => r.Id, t => t.Source(_ => source));
        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Row, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        var persisted = new List<string>();

        var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        LivePacedMutations<string> Render() => binder.UsePacedMutations<string>(
            transactions,
            (title, b) => b.Update(table, 1, r => r with { Title = title }),
            ctx =>
            {
                persisted.Add(ctx.MutationsFor(table)[^1].Modified!.Title);
                return Task.CompletedTask;
            },
            LivePacingStrategy.Debounce(TimeSpan.FromMinutes(1)));

        var first = Render();
        Assert.Same(first, Render());

        var tx = first.Mutate("typed");
        Assert.Equal("typed", table.Lookup(1).Value.Title);
        Assert.Empty(persisted);

        binder.Dispose();
        await tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["typed"], persisted);
        Assert.Throws<ObjectDisposedException>(() => first.Mutate("late"));
    }

    [Fact]
    public async Task UsePacedMutations_FollowsTheLatestRendersCallbacks_AndRestartsOnANewStrategy()
    {
        var source = new InMemoryLiveSource<Row, int>(r => r.Id);
        source.Default.Reset([new Row(1, "a"), new Row(2, "b")]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Row, int>(r => r.Id, t => t.Source(_ => source));
        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Row, int>>();
        var transactions = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        var persisted = new List<string>();

        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        LivePacedMutations<string> Render(int noteId, TimeSpan wait) => binder.UsePacedMutations<string>(
            transactions,
            (title, b) => b.Update(table, noteId, r => r with { Title = title }),
            ctx =>
            {
                persisted.Add($"{noteId}:{ctx.MutationsFor(table)[^1].Modified!.Title}");
                return Task.CompletedTask;
            },
            LivePacingStrategy.Debounce(wait));

        var first = Render(1, TimeSpan.FromMinutes(1));
        var second = Render(2, TimeSpan.FromMinutes(1)); // the parameter changed: same instance, new lambdas
        Assert.Same(first, second);

        var tx = second.Mutate("typed");
        Assert.Equal("typed", table.Lookup(2).Value.Title);
        Assert.Equal("a", table.Lookup(1).Value.Title);

        var third = Render(2, TimeSpan.FromSeconds(1)); // another strategy: the old one persists and is replaced
        Assert.NotSame(second, third);
        await tx.IsPersisted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["2:typed"], persisted);
    }
}
