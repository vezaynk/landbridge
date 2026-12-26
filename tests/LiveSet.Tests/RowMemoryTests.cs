using DynamicData;

namespace LiveSet.Tests;

/// <summary>A table keeps each row once: the synced rows are read from the shown ones, except where they differ.</summary>
public sealed class RowMemoryTests
{
    private sealed record Row(int Id, int Value);

    /// <summary>Random changes to the synced and the shown rows, checked against two plain dictionaries.</summary>
    [Fact]
    public void SyncedRows_ReadTheSameWhateverIsShown()
    {
        for (var seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            using var shown = new SourceCache<Row, int>(r => r.Id);
            shown.AddOrUpdate(Enumerable.Range(0, random.Next(6)).Select(id => new Row(id, -1))); // of the source before
            var expected = Enumerable.Range(0, random.Next(8)).ToDictionary(id => id, id => new Row(id, 0));
            var rows = new SyncedRows<Row, int>(shown, EqualityComparer<int>.Default, new(expected));
            for (var step = 0; step < 60; step++)
            {
                var key = random.Next(8);
                switch (random.Next(5))
                {
                    case 0:
                        rows[key] = expected[key] = new Row(key, step);
                        break;
                    case 1:
                        Assert.Equal(expected.Remove(key), rows.Remove(key));
                        break;
                    case 2: // publishes some synced rows
                        Show(rows, shown, [.. Enumerable.Range(0, 8).Where(_ => random.Next(2) == 0)], k => expected.GetValueOrDefault(k));
                        break;
                    case 3: // an unsaved change, or a hidden row
                        var optimistic = random.Next(2) == 0 ? new Row(key, 1000 + step) : null;
                        Show(rows, shown, [key], _ => optimistic);
                        break;
                    default:
                        rows.ShareWithShown();
                        break;
                }

                for (var k = 0; k < 8; k++)
                {
                    Assert.Equal(expected.ContainsKey(k), rows.TryGetValue(k, out var row));
                    Assert.Same(expected.GetValueOrDefault(k), row);
                }

                Assert.Equal(expected.OrderBy(r => r.Key), rows.ToDictionary().OrderBy(r => r.Key));
                var keys = rows.KeysAndShownKeys.ToList();
                Assert.Equal(keys.Distinct(), keys);
                Assert.Subset(keys.ToHashSet(), expected.Keys.ToHashSet());
            }

            rows.ShareWithShown();
            Show(rows, shown, [.. Enumerable.Range(0, 8)], k => expected.GetValueOrDefault(k));
            Assert.Equal(0, rows.HeldCount);
        }
    }

    [Fact]
    public async Task Table_HoldsOnlyTheRowsItDoesNotShow()
    {
        var save = new TaskCompletionSource();
        using var host = Host.Create(t => t.VisibleWhen((_, todo) => !todo.Secret).OnUpdate(_ => save.Task));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset(Enumerable.Range(1, 100).Select(id => new Todo(id, "A", Secret: id == 100)).ToList());
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        Assert.Equal(1, HeldCount(scope.Todos)); // the hidden one

        var transaction = scope.Todos.Update(1, t => t with { Title = "typed" });
        Assert.Equal(2, HeldCount(scope.Todos));

        host.Todos.Default.Upsert([new Todo(1, "synced"), new Todo(2, "B"), new Todo(101, "C")]);
        save.SetResult();
        await AsyncAssert.Within(transaction.AsTask());
        Assert.Equal("synced", rows.Items[1].Title);
        Assert.Equal(1, HeldCount(scope.Todos));

        host.Todos.Default.Reset([new Todo(1, "again"), new Todo(3, "A")]);
        Assert.Equal([1, 3], rows.Items.Keys.Order());
        Assert.Equal(0, HeldCount(scope.Todos));
    }

    private static int HeldCount(ILiveTable<Todo, int> table)
    {
        var attachment = typeof(LiveTable<Todo, int>)
            .GetField("_attachment", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(table)!;
        return ((SyncedRows<Todo, int>)attachment.GetType().GetProperty("Rows")!.GetValue(attachment)!).HeldCount;
    }

    [Fact]
    public async Task MetadataAskedForLate_ShowsWhatIsUnsaved_AndFollows()
    {
        var save = new TaskCompletionSource();
        using var host = Host.Create(t => t.OnUpdate(_ => save.Task));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A"), new Todo(2, "B")]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        var transaction = scope.Todos.Update(1, t => t with { Title = "typed" });

        using var items = new Recorder<LiveItem<Todo>, int>(scope.Todos.ConnectWithMetadata());
        Assert.Equal(new LiveItem<Todo>(new Todo(1, "typed"), IsOptimistic: true), items.Items[1]);
        Assert.Equal(new LiveItem<Todo>(new Todo(2, "B"), IsOptimistic: false), items.Items[2]);

        host.Todos.Default.Upsert([new Todo(1, "typed"), new Todo(3, "C")]);
        save.SetResult();
        await AsyncAssert.Within(transaction.AsTask());
        Assert.False(items.Items[1].IsOptimistic);
        Assert.Equal("C", items.Items[3].Value.Title);
    }

    private static void Show(SyncedRows<Row, int> rows, SourceCache<Row, int> shown, int[] keys, Func<int, Row?> row)
    {
        rows.KeepBeforeShowing(keys);
        shown.Edit(updater =>
        {
            foreach (var key in keys)
            {
                if (row(key) is { } value)
                {
                    updater.AddOrUpdate(value);
                }
                else
                {
                    updater.RemoveKey(key);
                }
            }
        });
        rows.DropShown(keys);
    }
}
