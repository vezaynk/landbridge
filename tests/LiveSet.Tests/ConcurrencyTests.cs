using System.Collections.Concurrent;
using System.Diagnostics;
using DynamicData;

namespace LiveSet.Tests;

/// <summary>Concurrent upstream batches, subscriptions, mutations and identity switches: no deadlock, consistent at rest.</summary>
public sealed class ConcurrencyTests
{
    [Fact]
    public async Task ConcurrentActivity_DoesNotDeadlock_AndConvergesToSyncedState()
    {
        var gates = new ConcurrentQueue<TaskCompletionSource>();
        using var host = Host.Create(
            t => t.OnUpdate(_ =>
            {
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                gates.Enqueue(gate);
                return gate.Task;
            }),
            userDependent: true,
            manualIdentity: true);
        foreach (var key in new[] { "a", "b" })
        {
            host.Todos[key].Reset(Enumerable.Range(1, 20).Select(i => new Todo(i, key)));
        }

        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("a"));
        var table = scope.Todos;
        using var rows = table.Connect().AsObservableCache();
        // A clock, not a timer: a timer's callback needs a pool thread, and on a small machine the workers hold them all.
        var clock = Stopwatch.StartNew();
        bool Running() => clock.Elapsed < TimeSpan.FromSeconds(1);

        var workers = new List<Task>
        {
            Task.Run(() =>
            {
                var rng = new Random(1);
                for (var n = 1; Running(); n++)
                {
                    if (n % 100 == 0)
                    {
                        // Let the table catch up, as a real source's network does. Without it this loop posts batches
                        // faster than any table applies them, and the time to work off the backlog has no limit.
                        _ = table.Lookup(1);
                    }

                    var key = rng.Next(2) == 0 ? "a" : "b";
                    host.Todos[key].Upsert(new Todo(rng.Next(1, 25), $"{key}{rng.Next(100)}"));
                    if (rng.Next(10) == 0)
                    {
                        host.Todos[key].Delete(rng.Next(21, 25));
                    }
                }
            }),
            Task.Run(() =>
            {
                var rng = new Random(2);
                while (Running())
                {
                    try
                    {
                        table.Update(rng.Next(1, 21), t => t with { Value = t.Value + 1 });
                    }
                    catch (KeyNotFoundException)
                    {
                    }
                    catch (InvalidOperationException)
                    {
                        // A switch is in progress: the mutation is rejected instead of landing on the previous user.
                    }

                    if (gates.TryDequeue(out var gate))
                    {
                        if (rng.Next(3) == 0)
                        {
                            gate.SetException(new InvalidOperationException());
                        }
                        else
                        {
                            gate.SetResult();
                        }
                    }
                }
            }),
            Task.Run(() =>
            {
                var rng = new Random(3);
                while (Running())
                {
                    using var subscription = table.Connect().Subscribe();
                    using var status = table.IsSyncedChanged.Subscribe();
                    _ = table.Lookup(rng.Next(1, 21));
                }
            }),
            Task.Run(async () =>
            {
                var rng = new Random(4);
                while (Running())
                {
                    scope.Identity.Set(TestIdentity.Principal(rng.Next(2) == 0 ? "a" : "b"));
                    await Task.Yield();
                }
            }),
        };

        await AsyncAssert.Within(Task.WhenAll(workers), 20_000);

        // Quiesce: settle every handler, then settle on one identity.
        while (gates.TryDequeue(out var gate))
        {
            gate.TrySetResult();
        }

        for (var i = 0; i < 200 && table.PendingCount > 0; i++)
        {
            while (gates.TryDequeue(out var gate))
            {
                gate.TrySetResult();
            }

            await Task.Delay(10);
        }

        scope.Identity.Set(TestIdentity.Principal("b"));
        scope.Identity.Set(TestIdentity.Principal("a"));
        Assert.Equal(0, table.PendingCount);
        var expected = host.Todos["a"].Rows.OrderBy(p => p.Key).Select(p => p.Value);
        Assert.Equal(expected, rows.Items.OrderBy(t => t.Id));
        Assert.True(table.IsSynced);
        Assert.Equal(1, host.RefCount("a"));
        Assert.Equal(0, host.RefCount("b"));
    }
}
