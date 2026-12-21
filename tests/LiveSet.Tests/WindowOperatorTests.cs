using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>
/// The in-memory <c>OrderBy</c> + <c>Limit</c>/<c>Offset</c> window on an eager table, checked after every upstream
/// batch against a reference that filters, sorts (order, then key) and slices the whole table from scratch.
/// </summary>
public sealed class WindowOperatorTests
{
    [Theory]
    [InlineData(0, 5, 1)]
    [InlineData(0, 1, 2)]
    [InlineData(3, 7, 3)]
    [InlineData(10, 4, 4)]
    [InlineData(0, 200, 5)]
    [InlineData(6, null, 6)]
    public void Window_MatchesReference_UnderRandomBatches(int offset, int? limit, int seed)
    {
        using var host = Host.Create();
        using var scope = host.CreateScope();
        var sync = host.Todos.Default;
        var random = new Random(seed);
        var model = new Dictionary<int, Todo>();

        Todo RandomRow(int id) => new(id, $"t{id}", Done: random.Next(4) == 0, Value: random.Next(8));

        // Narrow Value range so many rows tie and the key tie-breaker decides membership.
        var initial = Enumerable.Range(0, 60).Select(RandomRow).ToList();
        foreach (var row in initial)
        {
            model[row.Id] = row;
        }

        sync.Reset(initial);

        var query = scope.Todos.Where(t => !t.Done).OrderBy(t => t.Value).Skip(offset);
        if (limit is { } take)
        {
            query = query.Take(take);
        }

        using var recorder = new Recorder<Todo, int>(query);
        AssertMatches(model, recorder, offset, limit, "initial");

        for (var step = 0; step < 400; step++)
        {
            switch (random.Next(10))
            {
                case < 5:
                {
                    var row = RandomRow(random.Next(80));
                    model[row.Id] = row;
                    sync.Upsert(row);
                    break;
                }

                case < 7:
                {
                    var batch = Enumerable.Range(0, random.Next(1, 60)).Select(_ => RandomRow(random.Next(80)))
                        .GroupBy(r => r.Id).Select(g => g.Last()).ToList();
                    foreach (var row in batch)
                    {
                        model[row.Id] = row;
                    }

                    sync.Upsert(batch);
                    break;
                }

                case < 9:
                {
                    var key = random.Next(80);
                    if (model.Remove(key))
                    {
                        sync.Delete(key);
                    }

                    break;
                }

                default:
                {
                    if (step % 50 != 0)
                    {
                        break;
                    }

                    var reset = Enumerable.Range(0, random.Next(0, 70)).Select(_ => RandomRow(random.Next(80)))
                        .GroupBy(r => r.Id).Select(g => g.Last()).ToList();
                    model.Clear();
                    foreach (var row in reset)
                    {
                        model[row.Id] = row;
                    }

                    sync.Reset(reset);
                    break;
                }
            }

            AssertMatches(model, recorder, offset, limit, $"step {step}");
        }

        Assert.Null(recorder.Error);
    }

    [Fact]
    public void Window_KeepsTiedRows_WhenKeysAreNotComparable()
    {
        var source = new InMemoryLiveSource<OpaqueRow, OpaqueKey>(r => r.Key);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<OpaqueRow, OpaqueKey>(r => r.Key, t => t.InMemory(source));
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<OpaqueRow, OpaqueKey>>();

        // Every row ties on the order and the keys cannot be compared: none may be lost from the window.
        source.Default.Reset(Enumerable.Range(0, 10).Select(i => new OpaqueRow(new OpaqueKey(i), Rank: 1)));
        using var recorder = new Recorder<OpaqueRow, OpaqueKey>(table.OrderBy(r => r.Rank).Limit(4));
        Assert.Equal(4, recorder.Items.Count);

        // A row that sorts first must enter the window and push one tied row out.
        source.Default.Upsert(new OpaqueRow(new OpaqueKey(42), Rank: 0));
        Assert.Equal(4, recorder.Items.Count);
        Assert.Contains(new OpaqueKey(42), recorder.Items.Keys);

        // Updating a tied row in place keeps the window full and its members distinct.
        var member = recorder.Items.Keys.First(k => k.Value != 42);
        source.Default.Upsert(new OpaqueRow(member, Rank: 1));
        Assert.Equal(4, recorder.Items.Count);

        // Deleting a member pulls in another tied row.
        source.Default.Delete(member);
        Assert.Equal(4, recorder.Items.Count);
        Assert.DoesNotContain(member, recorder.Items.Keys);
        Assert.Null(recorder.Error);
    }

    private static void AssertMatches(Dictionary<int, Todo> model, Recorder<Todo, int> recorder, int offset, int? limit, string at)
    {
        IEnumerable<Todo> expected = model.Values.Where(t => !t.Done).OrderBy(t => t.Value).ThenBy(t => t.Id).Skip(offset);
        if (limit is { } take)
        {
            expected = expected.Take(take);
        }

        var expectedRows = expected.OrderBy(t => t.Id).ToList();
        var actualRows = recorder.Items.Values.OrderBy(t => t.Id).ToList();
        Assert.True(expectedRows.SequenceEqual(actualRows), $"window mismatch at {at}: expected [{string.Join(",", expectedRows.Select(t => t.Id))}] actual [{string.Join(",", actualRows.Select(t => t.Id))}]");
    }

    public sealed record OpaqueKey(int Value);

    public sealed record OpaqueRow(OpaqueKey Key, int Rank);
}
