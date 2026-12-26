using System.Security.Claims;
using System.Reactive.Subjects;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Fetch.Tests;

/// <summary>Writes the server accepted stay, even when the list can't be read back; pushed rows stay with their user.</summary>
public sealed class AcceptedWriteTests
{
    private sealed record Todo(int Id, string Title);

    private sealed class Rig : IDisposable
    {
        private readonly ServiceProvider _root;
        private readonly IServiceScope _scope;
        private readonly IDisposable _subscription;

        public Rig(bool handlerRefreshes = false)
        {
            async Task Saved(Func<CancellationToken, Task> refetch, Action apply)
            {
                await Task.Yield();
                lock (Server)
                {
                    apply();
                }

                FailPulls = true;
                if (handlerRefreshes)
                {
                    await refetch(default);
                }
            }

            var services = new ServiceCollection();
            services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t
                .Fetch((_, _) =>
                {
                    if (FailPulls)
                    {
                        throw new HttpRequestException("503");
                    }

                    lock (Server)
                    {
                        return Task.FromResult<IEnumerable<Todo>>([.. Server.Values]);
                    }
                }, o => o.OnPollError = error => PullError = error)
                .OnInsert(ctx => Saved(ctx.RefreshAsync, () => Server[ctx.Key] = ctx.Modified!))
                .OnUpsert(ctx => Saved(ctx.RefreshAsync, () => Server[ctx.Key] = ctx.Row))
                .OnUpdate(ctx => Saved(ctx.RefreshAsync, () => Server[ctx.Key] = ctx.Modified!))
                .OnDelete(ctx => Saved(ctx.RefreshAsync, () => Server.Remove(ctx.Key)))
                .OnBatch(ctx => Saved(ctx.RefreshAsync, () =>
                {
                    foreach (var m in ctx.Mutations)
                    {
                        Server[m.Key] = m.Modified!;
                    }
                })));
            _root = services.BuildServiceProvider();
            _scope = _root.CreateScope();
            Table = _scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
            _subscription = Table.Connect().Subscribe();
        }

        public Dictionary<int, Todo> Server { get; } = new() { [1] = new(1, "one"), [2] = new(2, "two") };

        public bool FailPulls { get; set; }

        public Exception? PullError { get; private set; }

        public ILiveTable<Todo, int> Table { get; }

        public void Dispose()
        {
            _subscription.Dispose();
            _scope.Dispose();
            _root.Dispose();
        }
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("upsert")]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("batch")]
    public async Task An_accepted_write_stays_when_the_refetch_after_it_fails(string kind)
    {
        using var rig = new Rig();
        await WaitUntil(() => rig.Table.IsSynced);

        var tx = kind switch
        {
            "insert" => rig.Table.Insert(new Todo(3, "three")),
            "upsert" => rig.Table.Upsert(new Todo(1, "ONE")),
            "update" => rig.Table.Update(1, t => t with { Title = "ONE" }),
            "delete" => rig.Table.Delete(2),
            _ => rig.Table.Batch(b =>
            {
                b.Insert(new Todo(3, "three"));
                b.Update(1, t => t with { Title = "ONE" });
            }),
        };
        await tx.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(LiveTransactionState.Completed, tx.State);
        Assert.Equal(rig.Server.Values.OrderBy(t => t.Id), rig.Table.Snapshot().OrderBy(t => t.Id));
        Assert.IsType<HttpRequestException>(rig.PullError); // the failed pull is still reported

        // The next pull that works is authoritative again.
        rig.FailPulls = false;
        lock (rig.Server)
        {
            rig.Server[1] = new Todo(1, "from the server");
        }

        await rig.Table.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("from the server", rig.Table.Lookup(1).Value.Title);
    }

    [Fact]
    public async Task A_handler_that_refetches_itself_still_sees_the_failure()
    {
        using var rig = new Rig(handlerRefreshes: true);
        await WaitUntil(() => rig.Table.IsSynced);
        var tx = rig.Table.Insert(new Todo(3, "three"));
        await Assert.ThrowsAnyAsync<Exception>(() => tx.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(rig.Table.Lookup(3).HasValue);
    }

    [Fact]
    public async Task A_bound_writer_refuses_rows_after_the_user_changed()
    {
        var services = new ServiceCollection();
        services.AddScoped<SwitchableUser>();
        services.AddScoped<ILiveUser>(sp => sp.GetRequiredService<SwitchableUser>());
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Fetch(
            (request, _) => Task.FromResult<IEnumerable<Todo>>([new Todo(1, request.Context.User.FindFirst(ClaimTypes.NameIdentifier)!.Value)])));
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        using var bobsOtherSession = root.CreateScope();
        scope.ServiceProvider.GetRequiredService<SwitchableUser>().Set("ada");
        bobsOtherSession.ServiceProvider.GetRequiredService<SwitchableUser>().Set("bob");
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        var bobs = bobsOtherSession.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var a = table.Connect().Subscribe();
        using var b = bobs.Connect().Subscribe();
        await WaitUntil(() => table.IsSynced && bobs.IsSynced);

        var writer = table.BindWriter();
        Assert.True(writer.WriteUpsert(new Todo(2, "ada's push")));
        Assert.True(table.Lookup(2).HasValue);

        scope.ServiceProvider.GetRequiredService<SwitchableUser>().Set("ada"); // a token refresh
        Assert.True(writer.WriteUpsert(new Todo(3, "ada's next push")));

        scope.ServiceProvider.GetRequiredService<SwitchableUser>().Set("bob");
        await WaitUntil(() => table.Lookup(1) is { HasValue: true } row && row.Value.Title == "bob");
        Assert.False(writer.WriteUpsert(new Todo(9, "ada's late push")));
        Assert.False(writer.WriteDelete(1));
        Assert.Equal([1], table.Snapshot().Select(t => t.Id));
        Assert.Equal([1], bobs.Snapshot().Select(t => t.Id));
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

    private sealed class SwitchableUser : ILiveUser, IDisposable
    {
        private readonly ReplaySubject<ClaimsPrincipal> _user = new(1);

        public IObservable<ClaimsPrincipal> User => _user;

        public void Set(string id) => _user.OnNext(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "test")));

        public void Dispose() => _user.Dispose();
    }
}
