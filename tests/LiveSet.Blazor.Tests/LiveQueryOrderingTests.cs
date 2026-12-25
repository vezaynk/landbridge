namespace LiveSet.Blazor.Tests;

/// <summary>
/// Ordered queries under large change sets (merged in one pass) and the lazily built <see cref="LiveQuery{TView}.Items"/>
/// snapshot, checked against a plain LINQ model.
/// </summary>
public sealed class LiveQueryOrderingTests : IDisposable
{
    private static readonly IComparer<Row> ByTitle = LiveOrder.By<Row, string>(r => r.Title, StringComparer.Ordinal);

    private readonly FakeLiveTable<Row, int> _table = new(r => r.Id);
    private readonly LiveBinder _binder = new(a => { a(); return Task.CompletedTask; }, () => { });

    public void Dispose()
    {
        _binder.Dispose();
        _table.Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void RandomBatches_SmallAndLarge_MatchPerRowPlacement(int seed)
    {
        // The reference query sees the same changes one change set per row (always per-row placement), so the two
        // must agree on the full order, ties included, whichever path the batched query takes.
        var random = new Random(seed);
        using var reference = new FakeLiveTable<Row, int>(r => r.Id);
        var query = _binder.LiveQuery(_table, static t => t.Connect(), order: ByTitle);
        var perRow = _binder.LiveQuery(reference, static t => t.Connect(), order: ByTitle);
        var model = new Dictionary<int, Row>();

        for (var step = 0; step < 60; step++)
        {
            // Alternate small change sets (one shift per row) and large ones (the merge path). Keys repeat within a
            // change set, so a row can be inserted, moved and removed several times in one.
            var size = step % 3 == 0 ? random.Next(17, 400) : random.Next(1, 16);
            var ops = new List<(int Id, Row? Row)>(size);
            for (var i = 0; i < size; i++)
            {
                var id = random.Next(0, 600);
                ops.Add(random.Next(5) == 0
                    ? (id, null)
                    : (id, new Row(id, "t" + random.Next(0, 40), Note: $"v{step}.{i}"))); // few titles: many ties
            }

            _table.Edit(cache =>
            {
                foreach (var (id, row) in ops)
                {
                    if (row is null)
                    {
                        cache.RemoveKey(id);
                    }
                    else
                    {
                        cache.AddOrUpdate(row);
                    }
                }
            });
            foreach (var (id, row) in ops)
            {
                reference.Edit(cache =>
                {
                    if (row is null)
                    {
                        cache.RemoveKey(id);
                    }
                    else
                    {
                        cache.AddOrUpdate(row);
                    }
                });
                if (row is null)
                {
                    model.Remove(id);
                }
                else
                {
                    model[id] = row;
                }
            }

            var actual = query.Items;
            Assert.Equal(perRow.Items.Select(r => r.Id), actual.Select(r => r.Id));
            Assert.Equal(model.Count, actual.Count);
            for (var i = 1; i < actual.Count; i++)
            {
                Assert.True(string.CompareOrdinal(actual[i - 1].Title, actual[i].Title) <= 0, $"seed {seed}, step {step}: out of order at {i}");
            }

            foreach (var row in actual)
            {
                Assert.Same(model[row.Id], row);
            }
        }
    }

    [Fact]
    public void LargeBatch_RowMovedTwice_TakesItsPlaceFromTheLastMove()
    {
        var query = _binder.LiveQuery(_table, static t => t.Connect(), order: ByTitle);
        _table.Upsert([new Row(1, "a"), .. Enumerable.Range(2, 30).Select(i => new Row(i, "m"))]);

        // One change set over the merge threshold: 100 enters as "z", 200 joins the "a" ties, then 100 moves to "a".
        _table.Edit(cache =>
        {
            cache.AddOrUpdate(new Row(100, "z"));
            cache.AddOrUpdate(new Row(200, "a"));
            cache.AddOrUpdate(new Row(100, "a"));
            cache.AddOrUpdate(Enumerable.Range(2, 30).Select(i => new Row(i, "m", Note: "edited")));
        });

        Assert.Equal([1, 200, 100], query.Items.Take(3).Select(r => r.Id));
    }

    [Fact]
    public void LargeBatch_EditThatKeepsItsSortKey_KeepsItsPlaceAmongTies()
    {
        var query = _binder.LiveQuery(_table, static t => t.Connect(), order: ByTitle);
        _table.Upsert([.. Enumerable.Range(0, 50).Select(i => new Row(i, "same"))]);
        var before = query.Items.Select(r => r.Id).ToArray();

        // A large change set: every row edited (same sort key) plus one new tie and one new row.
        _table.Edit(cache =>
        {
            cache.AddOrUpdate(Enumerable.Range(0, 50).Select(i => new Row(i, "same", Note: "edited")));
            cache.AddOrUpdate(new Row(100, "same"));
            cache.AddOrUpdate(new Row(101, "a"));
        });

        var after = query.Items.Select(r => r.Id).ToArray();
        Assert.Equal([101, .. before, 100], after);
        Assert.All(query.Items.Where(r => r.Id < 50), r => Assert.Equal("edited", r.Note));
    }

    [Fact]
    public void Items_IsOneSnapshotUntilTheNextChange()
    {
        var query = _binder.LiveQuery(_table, static t => t.Connect(), order: ByTitle);
        _table.Upsert(new Row(1, "a"), new Row(2, "b"));

        var first = query.Items;
        Assert.Same(first, query.Items);
        Assert.Equal(2, query.Count);

        _table.Upsert(new Row(3, "c"));
        var second = query.Items;
        Assert.NotSame(first, second);
        Assert.Equal(["a", "b"], first.Select(r => r.Title)); // an earlier snapshot never changes
        Assert.Equal(["a", "b", "c"], second.Select(r => r.Title));
    }
}
