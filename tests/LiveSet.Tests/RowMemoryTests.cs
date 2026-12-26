using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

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
            var rows = new SyncedRows<Row, int>(shown, EqualityComparer<int>.Default, static (_, _) => false, new(expected));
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

    /// <summary>A server sends what was saved as a new object, equal to the one the table shows already.</summary>
    [Fact]
    public async Task RowsTheServerSendsBack_AreNotHeldTwice()
    {
        using var host = Host.Create(t => t.OnInsert(_ => Task.FromResult<ulong?>(7)).OnUpdate(_ => Task.FromResult<ulong?>(7)));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset(Enumerable.Range(1, 50).Select(id => new Todo(id, "A")).ToList());
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        List<LiveTransaction> saves =
        [
            .. Enumerable.Range(1, 50).Select(id => scope.Todos.Update(id, t => t with { Title = "typed" })),
            .. Enumerable.Range(51, 20).Select(id => scope.Todos.Insert(new Todo(id, "typed"))),
        ];

        host.Todos.Default.Upsert(Enumerable.Range(1, 70).Select(id => new Todo(id, "typed")).ToArray(), 7L);
        await AsyncAssert.Within(Task.WhenAll(saves.Select(s => s.AsTask())));
        Assert.Equal(0, HeldCount(scope.Todos));
    }

    [Fact]
    public void AnotherUsersEqualRows_AreNotHeldTwice()
    {
        using var host = Host.Create(userDependent: true, manualIdentity: true);
        using var scope = host.CreateScope();
        foreach (var user in new[] { "alice", "bob" })
        {
            host.Todos[user].Reset(Enumerable.Range(1, 500).Select(id => new Todo(id, $"row-{id}")).ToList());
        }

        scope.Identity.Set(TestIdentity.Principal("alice"));
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());
        Assert.Equal(500, rows.Items.Count);
        scope.Identity.Set(TestIdentity.Principal("bob"));
        Assert.Equal(500, rows.Items.Count);
        Assert.Equal(0, HeldCount(scope.Todos));
    }

    /// <summary>The comparer calls these rows equal, but the next save has to go out with the version the server has.</summary>
    [Fact]
    public async Task WhatAComparerIgnores_IsStillTheServers()
    {
        var saved = new List<int>();
        using var host = Host.Create(t => t
            .Comparer(EqualityComparer<Todo>.Create((a, b) => a!.Id == b!.Id && a.Title == b.Title, t => t.Id))
            .OnUpdate(ctx =>
            {
                saved.Add(ctx.Modified!.Value);
                return Task.FromResult<ulong?>((ulong)saved.Count);
            }));
        using var scope = host.CreateScope();
        host.Todos.Default.Reset([new Todo(1, "A", Value: 1)]);
        using var rows = new Recorder<Todo, int>(scope.Todos.Connect());

        for (var version = 1; version <= 2; version++)
        {
            var save = scope.Todos.Update(1, t => t with { Title = $"typed {version}" });
            host.Todos.Default.Upsert([new Todo(1, $"typed {version}", Value: version + 1)], (long)version);
            await AsyncAssert.Within(save.AsTask());
        }

        Assert.Equal([1, 2], saved);
    }

    private sealed record Tagged(int Id, string[] Tags);

    [Fact]
    public async Task EqualLists_AreNotHeldTwice()
    {
        var source = new InMemoryLiveSource<Tagged, int>(r => r.Id);
        source.Default.Reset([new Tagged(1, ["a"]), new Tagged(2, ["a", "b"])]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Tagged, int>(r => r.Id, t => t
            .InMemory(source)
            .Comparer(EqualityComparer<Tagged>.Create((a, b) => a!.Id == b!.Id && a.Tags.SequenceEqual(b!.Tags), r => r.Id))
            .OnUpdate(_ => Task.FromResult<ulong?>(1)));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Tagged, int>>();
        using var rows = new Recorder<Tagged, int>(table.Connect());

        var save = table.Update(1, r => r with { Tags = ["x", "y"] });
        source.Default.Upsert([new Tagged(1, ["x", "y"])], 1L);
        await AsyncAssert.Within(save.AsTask());
        Assert.Equal(0, HeldCount(table));
    }

    [Fact]
    public void RowsWithEqualCollections_AreCopies()
    {
        var options = Options((a, b) => a.Id == b.Id);
        Assert.True(options.IsCopy(
            new Holder(1, new HashSet<string> { "a", "b" }), new Holder(1, new HashSet<string> { "b", "a" })));
        Assert.False(options.IsCopy(
            new Holder(1, new HashSet<string> { "a", "b" }), new Holder(1, new HashSet<string> { "a", "c" })));
        Assert.True(options.IsCopy(
            new Holder(1, new Dictionary<string, int[]> { ["a"] = [1], ["b"] = [2] }),
            new Holder(1, new Dictionary<string, int[]> { ["b"] = [2], ["a"] = [1] })));
        Assert.False(options.IsCopy(
            new Holder(1, new Dictionary<string, int[]> { ["a"] = [1] }), new Holder(1, new Dictionary<string, int[]> { ["a"] = [2] })));
    }

    [Fact]
    public void Sets_AreComparedItemByItem()
    {
        var options = Options((a, b) => a.Id == b.Id);
        bool Same(object a, object b) => options.IsCopy(new Holder(1, a), new Holder(1, b));

        // By reference, a set can hold two equal records.
        HashSet<Todo> ByReference(params Todo[] items) => new(items, ReferenceEqualityComparer.Instance);
        Assert.False(Same(ByReference(new Todo(1, "A"), new Todo(1, "A")), ByReference(new Todo(1, "A"))));
        Assert.False(Same(ByReference(new Todo(1, "A"), new Todo(1, "A")), ByReference(new Todo(1, "A"), new Todo(2, "B"))));
        Assert.True(Same(ByReference(new Todo(1, "A"), new Todo(1, "A")), ByReference(new Todo(1, "A"), new Todo(1, "A"))));

        Assert.True(Same(new HashSet<int[]> { new[] { 1 }, new[] { 2 } }, new HashSet<int[]> { new[] { 2 }, new[] { 1 } }));
        Assert.False(Same(new HashSet<int[]> { new[] { 1 }, new[] { 2 } }, new HashSet<int[]> { new[] { 1 }, new[] { 1 } }));

        var a = new Todo(1, "A");
        Assert.False(Same(
            new Dictionary<Todo, int>(ReferenceEqualityComparer.Instance) { [a] = 1, [new Todo(1, "A")] = 1 },
            new Dictionary<Todo, int> { [a] = 1, [new Todo(2, "B")] = 1 }));
    }

    [Fact]
    public void JsonAndFrozenSets_AreCopiesWhenTheirContentIs()
    {
        var options = Options((a, b) => a.Id == b.Id);
        bool Same(object a, object b) => options.IsCopy(new Holder(1, a), new Holder(1, b));
        static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

        Assert.True(Same(Json("{\"a\":[1,2]}"), Json("{\"a\":[1,2]}")));
        Assert.False(Same(Json("{\"a\":[1,2]}"), Json("{\"a\":[1,3]}")));
        Assert.True(Same(JsonNode.Parse("[{\"a\":1}]")!, JsonNode.Parse("[{\"a\":1}]")!));
        Assert.False(Same(JsonNode.Parse("[{\"a\":1}]")!, JsonNode.Parse("[{\"a\":2}]")!));

        var numbers = Enumerable.Range(0, 200).Select(i => i * 7919L).ToArray();
        Assert.True(Same(numbers.ToFrozenSet(), numbers.Reverse().ToFrozenSet()));
        Assert.False(Same(numbers.ToFrozenSet(), numbers.Skip(1).Append(5).ToFrozenSet()));
    }

    private abstract record Item(int Id);

    private sealed record Versioned(int Id, string Title, int Version) : Item(Id);

    [Fact]
    public void ADerivedRow_IsNotACopy_AsItsOwnPropertiesArentCompared()
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Item, int>(r => r.Id, t => t
            .InMemory(new InMemoryLiveSource<Item, int>(r => r.Id))
            .Comparer(EqualityComparer<Item>.Create((a, b) => ((Versioned)a!).Title == ((Versioned)b!).Title, r => r.Id)));
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<LiveTableOptions<Item, int>>();
        Assert.False(options.IsCopy(new Versioned(1, "A", 1), new Versioned(1, "A", 2)));
    }

    [Fact]
    public void ACollectionThatContainsItself_IsNotACopy()
    {
        var options = Options((a, b) => a.Id == b.Id);
        Assert.False(options.IsCopy(new Holder(1, Cyclic()), new Holder(1, Cyclic())));

        static List<object> Cyclic()
        {
            var list = new List<object>();
            list.Add(list);
            list.Add(list);
            return list;
        }
    }

    private sealed record Holder(int Id, object Value);

    private static LiveTableOptions<Holder, int> Options(Func<Holder, Holder, bool> equals)
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Holder, int>(r => r.Id, t => t
            .InMemory(new InMemoryLiveSource<Holder, int>(r => r.Id))
            .Comparer(EqualityComparer<Holder>.Create((a, b) => equals(a!, b!), r => r.Id)));
        return services.BuildServiceProvider().GetRequiredService<LiveTableOptions<Holder, int>>();
    }

    private static int HeldCount<TRow>(ILiveTable<TRow, int> table)
        where TRow : notnull
    {
        var attachment = typeof(LiveTable<TRow, int>)
            .GetField("_attachment", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(table)!;
        return ((SyncedRows<TRow, int>)attachment.GetType().GetProperty("Rows")!.GetValue(attachment)!).HeldCount;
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
