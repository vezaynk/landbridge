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
    public void RandomBatches_SmallAndLarge_MatchAFullSort(int seed)
    {
        var random = new Random(seed);
        var model = new Dictionary<int, Row>();
        var query = _binder.UseLiveQuery(() => _table.Connect(), order: ByTitle);

        for (var step = 0; step < 60; step++)
        {
            // Alternate small change sets (one shift per row) and large ones (the merge path).
            var size = step % 3 == 0 ? random.Next(17, 400) : random.Next(1, 16);
            var upserts = new Dictionary<int, Row>();
            var removes = new HashSet<int>();
            for (var i = 0; i < size; i++)
            {
                var id = random.Next(0, 600);
                if (random.Next(5) == 0)
                {
                    removes.Add(id);
                    upserts.Remove(id);
                }
                else
                {
                    // Few distinct titles, so ties are common.
                    upserts[id] = new Row(id, "t" + random.Next(0, 40), Note: "v" + step);
                    removes.Remove(id);
                }
            }

            _table.Edit(cache =>
            {
                cache.AddOrUpdate(upserts.Values);
                cache.RemoveKeys(removes);
            });
            foreach (var (id, row) in upserts)
            {
                model[id] = row;
            }

            foreach (var id in removes)
            {
                model.Remove(id);
            }

            var expected = model.Values.OrderBy(r => r.Title, StringComparer.Ordinal).Select(r => r.Id).ToHashSet();
            var actual = query.Items;
            Assert.Equal(model.Count, actual.Count);
            Assert.Equal(expected, actual.Select(r => r.Id).ToHashSet());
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
    public void LargeBatch_EditThatKeepsItsSortKey_KeepsItsPlaceAmongTies()
    {
        var query = _binder.UseLiveQuery(() => _table.Connect(), order: ByTitle);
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
        var query = _binder.UseLiveQuery(() => _table.Connect(), order: ByTitle);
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
