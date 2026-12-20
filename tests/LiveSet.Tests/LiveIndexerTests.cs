using System.Linq.Expressions;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class LiveIndexerTests
{
    private enum TaskPriority
    {
        Low = 0,
        Medium = 1,
        High = 2,
        Critical = 3,
    }

    private sealed record RichTask(
        int Id,
        int ProjectId,
        long? CreatedTicks,
        TaskPriority Priority,
        string? Email,
        string Title,
        string[]? Tags,
        bool Done = false);

    // Non-IComparable primary key struct to prove LiveBTree & RangeIndexerHost never require IComparable<TKey>:
    private readonly record struct NonComparableKey(int PartA, int PartB);

    private sealed record NonComparableRow(NonComparableKey Key, int Score, string Label);

    // Value-type struct row to verify LiveIndexRowDelta & capability hosts work identically for struct rows:
    private readonly record struct MetricSample(int Id, long Timestamp, string Series, double Value);

    // =================================================================================================================
    // 1. LiveSortedRangeStore (BCL SortedSet) 3,500-op Randomized Property Test Against Sorted Oracle
    // =================================================================================================================

    [Fact]
    public void LiveSortedRangeStore_RandomizedInsertsDuplicatesDeletesAndBidirectionalRanges_MatchSortedOracle()
    {
        var rng = new Random(20261220);
        var btree = new LiveSortedRangeStore<int, int>(Comparer<int>.Default);
        var oracle = new Dictionary<int, int>(); // key -> value

        void VerifyRange(bool hasLo, int lo, bool loInc, bool hasHi, int hi, bool hiInc, bool desc)
        {
            var actual = btree.EnumerateRange(hasLo, lo, loInc, hasHi, hi, hiInc, desc).ToArray();

            var filtered = oracle.Where(kv =>
            {
                if (hasLo && (kv.Value < lo || (kv.Value == lo && !loInc))) return false;
                if (hasHi && (kv.Value > hi || (kv.Value == hi && !hiInc))) return false;
                return true;
            });

            var expected = (desc
                ? filtered.OrderByDescending(static kv => kv.Value).ThenBy(static kv => kv.Key)
                : filtered.OrderBy(static kv => kv.Value).ThenBy(static kv => kv.Key))
                .Select(static kv => kv.Key)
                .ToArray();

            Assert.Equal(expected, actual);
        }

        // Phase 1: 3,000 random inserts/updates/deletes across dense & sparse value ranges (forcing multi-level splits):
        for (var step = 0; step < 3000; step++)
        {
            var key = rng.Next(0, 600);
            if (oracle.TryGetValue(key, out var prevVal) && rng.NextDouble() < 0.35)
            {
                btree.Remove(key, prevVal);
                oracle.Remove(key);
            }
            else
            {
                if (oracle.TryGetValue(key, out var oldVal))
                {
                    btree.Remove(key, oldVal);
                }

                // Mix high-collision values (0..15) with wide values (-500..500):
                var nextVal = rng.NextDouble() < 0.3 ? rng.Next(0, 16) : rng.Next(-500, 501);
                btree.Set(key, nextVal);
                oracle[key] = nextVal;
            }

            if (step % 50 == 0)
            {
                var a = rng.Next(-520, 520);
                var b = rng.Next(-520, 520);
                VerifyRange(true, a, rng.Next(2) == 0, true, b, rng.Next(2) == 0, desc: false);
                VerifyRange(true, a, rng.Next(2) == 0, true, b, rng.Next(2) == 0, desc: true);
                VerifyRange(false, 0, false, true, b, true, desc: false);
                VerifyRange(true, a, false, false, 0, false, desc: true);
                VerifyRange(false, 0, false, false, 0, false, desc: step % 100 == 0);
            }
        }

        // Phase 2: Drain 80% of keys to force empty-leaf unlinking & internal-node collapse, then re-insert into deleted gaps:
        foreach (var k in oracle.Keys.Take((oracle.Count * 4) / 5).ToArray())
        {
            btree.Remove(k, oracle[k]);
            oracle.Remove(k);
        }

        VerifyRange(false, 0, false, false, 0, false, desc: false);
        VerifyRange(false, 0, false, false, 0, false, desc: true);

        for (var step = 0; step < 500; step++)
        {
            var key = 1000 + step;
            var val = rng.Next(-500, 501);
            btree.Set(key, val);
            oracle[key] = val;
        }

        VerifyRange(true, -250, true, true, 250, false, desc: false);
        VerifyRange(true, -250, false, true, 250, true, desc: true);

        // Phase 3: Drain completely to 0 items and verify empty state + reuse:
        foreach (var (k, v) in oracle.ToArray())
        {
            btree.Remove(k, v);
            oracle.Remove(k);
        }

        Assert.Empty(btree.EnumerateRange(false, 0, false, false, 0, false, descending: false));
        Assert.Empty(btree.EnumerateRange(false, 0, false, false, 0, false, descending: true));

        btree.Set(42, 7);
        Assert.Equal([42], btree.EnumerateRange(false, 0, false, false, 0, false));
    }

    [Fact]
    public void OrderedIndexer_WorksWithNonComparablePrimaryKeyType()
    {
        var source = new InMemoryLiveSource<NonComparableRow, NonComparableKey>(r => r.Key);
        var k1 = new NonComparableKey(1, 10);
        var k2 = new NonComparableKey(2, 20);
        var k3 = new NonComparableKey(3, 30);
        source.Default.Reset([
            new NonComparableRow(k1, 10, "a"),
            new NonComparableRow(k2, 20, "b"),
            new NonComparableRow(k3, 20, "c"),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<NonComparableRow, NonComparableKey>(r => r.Key, t => t
                .InMemory(source)
                .AddIndex(r => r.Score, LiveIndexer.Ordered));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<NonComparableRow, NonComparableKey>>();

        using var rangeCache = table.Where(r => r.Score >= 15).AsObservableCache();
        Assert.Equal(2, rangeCache.Count);
        Assert.True(rangeCache.Lookup(k2).HasValue);
        Assert.True(rangeCache.Lookup(k3).HasValue);

        using var topCache = table.OrderByDescending(r => r.Score).Take(2).AsObservableCache();
        Assert.Equal(2, topCache.Count);
        Assert.True(topCache.Lookup(k2).HasValue);
        Assert.True(topCache.Lookup(k3).HasValue);
    }

    // =================================================================================================================
    // 2. Hash Indexer: Multi-Value IN + Case-Insensitive StringComparer + Intra-Set Move Atomicity
    // =================================================================================================================

    [Fact]
    public void HashIndex_MultiValueIn_AndCaseInsensitiveComparer_MaintainExactObservationalEquivalence()
    {
        var source = new InMemoryLiveSource<RichTask, int>(t => t.Id);
        source.Default.Reset([
            new RichTask(1, 10, 100, TaskPriority.Low, "Alice@Example.com", "Alpha", ["ui"]),
            new RichTask(2, 20, 200, TaskPriority.Medium, "alice@example.com", "Beta", ["api"]),
            new RichTask(3, 30, 300, TaskPriority.High, "bob@example.com", "Gamma", ["db"]),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<RichTask, int>(t => t.Id, t => t
                .InMemory(source)
                .AddIndex(r => r.ProjectId)
                .AddIndex(r => r.Email, LiveIndexer.Hash(StringComparer.OrdinalIgnoreCase)));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<RichTask, int>>();
        var liveTable = Assert.IsType<LiveTable<RichTask, int>>(table);
        var projReg = liveTable.RegisteredIndexes.Single(r => r.Property.Name == nameof(RichTask.ProjectId));
        var emailReg = liveTable.RegisteredIndexes.Single(r => r.Property.Name == nameof(RichTask.Email));

        // 1. Multi-item IN (`selectedProjects.Value.Contains(r.ProjectId)`) uses ProjectId hash index:
        using var selectedProjects = new ReactiveVar<int[]>([10, 20]);
        var reasons = new List<(int Key, ChangeReason Reason)>();
        using var inCache = table.Where(r => selectedProjects.Value.Contains(r.ProjectId)).AsObservableCache();
        using var reasonSub = table.Where(r => selectedProjects.Value.Contains(r.ProjectId)).Changes.Subscribe(cs =>
        {
            foreach (var c in cs) reasons.Add((c.Key, c.Reason));
        });

        Assert.True(projReg.IsBuiltOn(table));
        Assert.Equal([1, 2], inCache.Keys.Order());
        reasons.Clear();

        // Moving row 1 from ProjectId 10 -> 20 (both inside IN [10, 20]) emits a single Update, never Remove + Add!
        source.Default.Upsert(new RichTask(1, 20, 100, TaskPriority.Low, "Alice@Example.com", "Alpha-moved", ["ui"]));
        Assert.Equal([1, 2], inCache.Keys.Order());
        Assert.Equal([(1, ChangeReason.Update)], reasons);

        // Switching IN set reactively:
        selectedProjects.Value = [20, 30];
        Assert.Equal([1, 2, 3], inCache.Keys.Order());
        selectedProjects.Value = [];
        Assert.Empty(inCache.Items);

        // 2. Case-insensitive email index:
        // OrdinalIgnoreCase query matches BOTH row 1 ("Alice@...") and row 2 ("alice@...") directly:
        using var emailTarget = new ReactiveVar<string>("ALICE@EXAMPLE.COM");
        using var ciCache = table
            .Where(r => string.Equals(r.Email, emailTarget.Value, StringComparison.OrdinalIgnoreCase))
            .AsObservableCache();
        Assert.True(emailReg.IsBuiltOn(table));
        Assert.Equal([1, 2], ciCache.Keys.Order());

        // Ordinal `==` query STILL routes through the OrdinalIgnoreCase bucket as a candidate superset,
        // and filters out differently-cased row 1 via residual C# `==`!
        using var ordCache = table.Where(r => r.Email == "alice@example.com").AsObservableCache();
        Assert.Equal([2], ordCache.Keys);
    }

    // =================================================================================================================
    // 3. Range Indexer: Boundary-Delta O(log N + Δ) Panning & Top-K OrderBy/Take Watermarking (Spy Verification)
    // =================================================================================================================

    private sealed class SpyRangeIndexer : ILiveRangeIndexer<int>
    {
        public int EnumerateCallCount { get; private set; }

        public int KeysYieldedCount { get; private set; }

        public void ResetCounters()
        {
            EnumerateCallCount = 0;
            KeysYieldedCount = 0;
        }

        public int Compare(int left, int right) => left.CompareTo(right);

        public ILiveRangeIndexStore<int, TKey> CreateRangeStore<TKey>()
            where TKey : notnull =>
            new SpyStore<TKey>(this, new LiveSortedRangeStore<int, TKey>(Comparer<int>.Default));

        private sealed class SpyStore<TKey>(SpyRangeIndexer owner, LiveSortedRangeStore<int, TKey> inner) : ILiveRangeIndexStore<int, TKey>
            where TKey : notnull
        {
            public void Set(TKey key, int value) => inner.Set(key, value);

            public void Remove(TKey key, int value) => inner.Remove(key, value);

            public void Clear() => inner.Clear();

            public IEnumerable<TKey> EnumerateRange(
                bool hasLower,
                int lower,
                bool lowerInclusive,
                bool hasUpper,
                int upper,
                bool upperInclusive,
                bool descending = false)
            {
                owner.EnumerateCallCount++;
                foreach (var k in inner.EnumerateRange(hasLower, lower, lowerInclusive, hasUpper, upper, upperInclusive, descending))
                {
                    owner.KeysYieldedCount++;
                    yield return k;
                }
            }
        }
    }

    private sealed record ScoredItem(int Id, int Score, bool Archived = false);

    [Fact]
    public void RangeIndex_BoundaryDeltaPanning_ScansOnlyEnteringAndLeavingSlices_AndOrderedTopKSkipsBelowWatermarkUpdates()
    {
        var spy = new SpyRangeIndexer();
        var source = new InMemoryLiveSource<ScoredItem, int>(r => r.Id);
        source.Default.Reset(Enumerable.Range(0, 2000).Select(static i => new ScoredItem(i, Score: i)).ToArray());

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<ScoredItem, int>(r => r.Id, t => t
                .InMemory(source)
                .AddIndex(r => r.Score, spy));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<ScoredItem, int>>();

        // 1. Subscribe to [500, 1500) -> 1,000 items:
        using var minScore = new ReactiveVar<int>(500);
        using var maxScore = new ReactiveVar<int>(1500);
        var frames = new List<int>();
        using var rangeCache = table
            .Where(r => r.Score >= minScore.Value && r.Score < maxScore.Value)
            .AsObservableCache();
        using var frameSub = rangeCache.Connect().Subscribe(_ => frames.Add(rangeCache.Count));

        Assert.Equal(1000, rangeCache.Count);
        spy.ResetCounters();
        frames.Clear();

        // Pan lower bound 500 -> 505 (5 items leaving; 995 interior items untouched!):
        minScore.Value = 505;
        Assert.Equal(995, rangeCache.Count);
        Assert.Equal(5, spy.KeysYieldedCount); // Walked ONLY [500, 505) = 5 items, NOT 995!
        Assert.Single(frames);

        spy.ResetCounters();
        frames.Clear();

        // Pan upper bound 1500 -> 1508 (8 items entering; 995 interior items untouched!):
        maxScore.Value = 1508;
        Assert.Equal(1003, rangeCache.Count);
        Assert.Equal(8, spy.KeysYieldedCount); // Walked ONLY [1500, 1508) = 8 items, NOT 1,003!
        Assert.Single(frames);

        // 2. Index-ordered Top-K (`OrderByDescending(r => r.Score).Take(10)`):
        spy.ResetCounters();
        using var top10Cache = table
            .OrderByDescending(r => r.Score)
            .Take(10)
            .AsObservableCache();

        Assert.Equal(Enumerable.Range(1990, 10), top10Cache.Keys.Order());
        Assert.Equal(10, spy.KeysYieldedCount); // Stopped B+Tree reverse cursor after 10 items (out of 2,000)!

        // Mutate item #42 (Score 42 -> 42 updated Archived, far below top-10 watermark Score=1990):
        spy.ResetCounters();
        source.Default.Upsert(new ScoredItem(42, Score: 43, Archived: true));
        Assert.Equal(0, spy.EnumerateCallCount); // Watermark fast-path: 0 B+Tree scans!
        Assert.Equal(Enumerable.Range(1990, 10), top10Cache.Keys.Order());

        // Insert item #2000 with Score=5000 (beats watermark):
        source.Default.Upsert(new ScoredItem(2000, Score: 5000));
        Assert.Equal(1, spy.EnumerateCallCount);
        Assert.Equal(10, spy.KeysYieldedCount);
        Assert.True(top10Cache.Lookup(2000).HasValue);
        Assert.False(top10Cache.Lookup(1990).HasValue);
    }

    // =================================================================================================================
    // 4. Multi-Value Elements Indexer (`r.Tags.Contains(...)`) + Optimistic Draft Rollback
    // =================================================================================================================

    [Fact]
    public void ElementsIndexer_AcceleratesArrayAndEnumerableContains_WithCaseInsensitiveSupportAndOptimisticRollback()
    {
        var source = new InMemoryLiveSource<RichTask, int>(t => t.Id);
        source.Default.Reset([
            new RichTask(1, 1, 100, TaskPriority.Low, null, "One", ["Bug", "Frontend"]),
            new RichTask(2, 1, 200, TaskPriority.High, null, "Two", ["Feature", "Backend"]),
            new RichTask(3, 1, 300, TaskPriority.Medium, null, "Three", null),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<RichTask, int>(t => t.Id, t => t
                .InMemory(source)
                .AddIndex(r => r.Tags, LiveIndexer.Elements(StringComparer.OrdinalIgnoreCase))
                .OnInsert(_ => Task.CompletedTask)
                .OnUpdate(_ => Task.CompletedTask));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<RichTask, int>>();
        var txRunner = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        var liveTable = Assert.IsType<LiveTable<RichTask, int>>(table);
        var tagsReg = liveTable.RegisteredIndexes.Single(r => r.Property.Name == nameof(RichTask.Tags));

        Assert.False(tagsReg.IsBuiltOn(table));

        using var activeTag = new ReactiveVar<string>("bug");
        using var ciTagCache = table
            .Where(r => r.Tags != null && r.Tags.Contains(activeTag.Value, StringComparer.OrdinalIgnoreCase))
            .AsObservableCache();

        Assert.True(tagsReg.IsBuiltOn(table));
        Assert.Equal([1], ciTagCache.Keys);

        // Ordinal `Contains` ("Bug" vs "bug") uses the OrdinalIgnoreCase bucket as candidate and filters case accurately:
        using var exactCaseCache = table
            .Where(r => r.Tags != null && r.Tags.Contains("bug"))
            .AsObservableCache();
        Assert.Empty(exactCaseCache.Items);

        using var exactUpperCache = table
            .Where(r => r.Tags != null && r.Tags.Contains("Bug"))
            .AsObservableCache();
        Assert.Equal([1], exactUpperCache.Keys);

        // Stage a draft mutation adding "BUG" to row 2 and inserting row 4, then roll back:
        using (var draft = txRunner.BeginDraft())
        {
            draft.Mutate(tx =>
            {
                tx.Update(table, 2, r => r with { Tags = ["Feature", "BUG"] });
                tx.Insert(table, new RichTask(4, 1, 400, TaskPriority.Critical, null, "Four", ["Bug"]));
            });

            Assert.Equal([1, 2, 4], ciTagCache.Keys.Order());
            Assert.Equal([1, 4], exactUpperCache.Keys.Order());

            draft.Rollback();
        }

        Assert.Equal([1], ciTagCache.Keys);
        Assert.Equal([1], exactUpperCache.Keys);

        ciTagCache.Dispose();
        exactCaseCache.Dispose();
        exactUpperCache.Dispose();
        Assert.False(tagsReg.IsBuiltOn(table));
    }

    // =================================================================================================================
    // 5. Prefix & Trigram Text Indexers + Coexisting Multiple Indexers on the Same Property
    // =================================================================================================================

    [Fact]
    public void PrefixAndTrigramIndexers_CoexistOnSameProperty_SelectingOptimalIndexAndEliminatingTrigramFalsePositives()
    {
        var source = new InMemoryLiveSource<RichTask, int>(t => t.Id);
        source.Default.Reset([
            new RichTask(1, 1, 10, TaskPriority.Low, null, "Authentication Service", null),
            new RichTask(2, 1, 20, TaskPriority.Low, null, "Authorizer Gateway", null),
            // Shares trigrams "aut", "uth" with "auth" if reversed/split, testing candidate C# post-filtering:
            new RichTask(3, 1, 30, TaskPriority.Low, null, "uth-aut", null),
            new RichTask(4, 1, 40, TaskPriority.Low, null, "Billing Worker", null),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<RichTask, int>(t => t.Id, t => t
                .InMemory(source)
                .AddIndex(r => r.Title, LiveIndexer.Prefix)
                .AddIndex(r => r.Title, LiveIndexer.Trigram));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<RichTask, int>>();
        var liveTable = Assert.IsType<LiveTable<RichTask, int>>(table);
        var titleIndexes = liveTable.RegisteredIndexes.Where(r => r.Property.Name == nameof(RichTask.Title)).ToArray();
        Assert.Equal(2, titleIndexes.Length);
        var prefixReg = titleIndexes[0];
        var trigramReg = titleIndexes[1];

        // 1. 2-char StartsWith ("au") cannot use 3-gram index, so it builds ONLY Prefix index:
        using var prefixVar = new ReactiveVar<string>("au");
        var prefixCache = table
            .Where(r => r.Title.StartsWith(prefixVar.Value, StringComparison.OrdinalIgnoreCase))
            .AsObservableCache();

        Assert.True(prefixReg.IsBuiltOn(table));
        Assert.False(trigramReg.IsBuiltOn(table));
        Assert.Equal([1, 2], prefixCache.Keys.Order());

        prefixVar.Value = "autho";
        Assert.Equal([2], prefixCache.Keys);
        prefixCache.Dispose();
        Assert.False(prefixReg.IsBuiltOn(table));

        // 2. Substring Contains ("auth") builds ONLY Trigram index and filters out trigram permutation row 3 ("uth-aut"):
        using var searchVar = new ReactiveVar<string>("auth");
        var searchCache = table
            .Where(r => r.Title.Contains(searchVar.Value, StringComparison.OrdinalIgnoreCase))
            .AsObservableCache();

        Assert.False(prefixReg.IsBuiltOn(table));
        Assert.True(trigramReg.IsBuiltOn(table));
        Assert.Equal([1, 2], searchCache.Keys.Order());

        // Shortening reactive needle below 3 chars ("bi") seamlessly falls back to table scan and releases Trigram index:
        searchVar.Value = "bi";
        Assert.False(trigramReg.IsBuiltOn(table));
        Assert.Equal([4], searchCache.Keys);

        // Lengthening back to 3+ chars ("worker") re-acquires Trigram index seamlessly:
        searchVar.Value = "worker";
        Assert.True(trigramReg.IsBuiltOn(table));
        Assert.Equal([4], searchCache.Keys);

        searchCache.Dispose();
        Assert.False(trigramReg.IsBuiltOn(table));
    }

    [Fact]
    public void PrefixAndTrigramIndexers_NonAsciiLongSAndSurrogatePairs_MatchExactOrdinalIgnoreCaseSemantics()
    {
        // Regression for U+017F LATIN SMALL LETTER LONG S ('ſ', which ToUpperInvariant maps to 'S' whereas
        // StringComparison.OrdinalIgnoreCase does NOT), U+212A KELVIN SIGN ('K'), and supplementary Deseret
        // surrogate pairs (U+10400 '𐐀' uppercase vs U+10428 '𐐨' lowercase).
        var source = new InMemoryLiveSource<RichTask, int>(t => t.Id);
        source.Default.Reset([
            new RichTask(1, 1, 10, TaskPriority.Low, null, "\u017Fervice", null),
            new RichTask(2, 1, 20, TaskPriority.Low, null, "Service", null),
            new RichTask(3, 1, 30, TaskPriority.Low, null, "\u212Aelvin", null),
            new RichTask(4, 1, 40, TaskPriority.Low, null, "Kelvin", null),
            new RichTask(5, 1, 50, TaskPriority.Low, null, "\uD801\uDC28eseret", null),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<RichTask, int>(t => t.Id, t => t
                .InMemory(source)
                .AddIndex(r => r.Title, LiveIndexer.Prefix)
                .AddIndex(r => r.Title, LiveIndexer.Trigram));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<RichTask, int>>();

        // 1. Where StartsWith("S", OrdinalIgnoreCase) matches ONLY "Service" (row 2), never "\u017Fervice" (row 1):
        using var startsWithS = table
            .Where(r => r.Title.StartsWith("S", StringComparison.OrdinalIgnoreCase))
            .AsObservableCache();
        Assert.Equal([2], startsWithS.Keys);

        // 2. Where Equals("Service", OrdinalIgnoreCase) matches ONLY "Service" (row 2):
        using var equalsService = table
            .Where(r => r.Title.Equals("Service", StringComparison.OrdinalIgnoreCase))
            .AsObservableCache();
        Assert.Equal([2], equalsService.Keys);

        // 3. Query(LiveSubset) with LiveWhereNode.StringMatch StartsWith("S", OrdinalIgnoreCase) matches ONLY row 2:
        using var subsetStartsWithS = table
            .Query(new LiveSubset(where: LiveWhereNode.StringMatch(
                nameof(RichTask.Title),
                LiveStringOperator.StartsWith,
                "S",
                StringComparison.OrdinalIgnoreCase)))
            .AsObservableCache();
        Assert.Equal([2], subsetStartsWithS.Keys);

        // 4. Kelvin U+212A vs ASCII "K":
        using var startsWithK = table
            .Where(r => r.Title.StartsWith("K", StringComparison.OrdinalIgnoreCase))
            .AsObservableCache();
        Assert.Equal([4], startsWithK.Keys);

        // 5. Supplementary-plane Deseret uppercase U+10400 ('\uD801\uDC00') matches lowercase U+10428 ('\uD801\uDC28')
        // across both Prefix (StartsWith) and Trigram (Contains):
        using var deseretPrefix = table
            .Where(r => r.Title.StartsWith("\uD801\uDC00", StringComparison.OrdinalIgnoreCase))
            .AsObservableCache();
        Assert.Equal([5], deseretPrefix.Keys);

        using var deseretTrigram = table
            .Where(r => r.Title.Contains("\uD801\uDC00es", StringComparison.OrdinalIgnoreCase))
            .AsObservableCache();
        Assert.Equal([5], deseretTrigram.Keys);
    }

    // =================================================================================================================
    // 6. Custom Consumer Indexer Over Value-Type Struct Rows + Progressive Table Phase-2 Index Routing
    // =================================================================================================================

    private sealed class CustomSortedListRangeIndexer : ILiveRangeIndexer<long>
    {
        public int Compare(long left, long right) => left.CompareTo(right);

        public ILiveRangeIndexStore<long, TKey> CreateRangeStore<TKey>()
            where TKey : notnull =>
            new Store<TKey>();

        private sealed class Store<TKey> : ILiveRangeIndexStore<long, TKey>
            where TKey : notnull
        {
            private readonly List<(long Value, TKey Key)> _entries = [];

            public void Set(TKey key, long value)
            {
                _entries.Add((value, key));
                _entries.Sort(static (a, b) =>
                {
                    var c = a.Value.CompareTo(b.Value);
                    return c != 0 ? c : Comparer<TKey>.Default.Compare(a.Key, b.Key);
                });
            }

            public void Remove(TKey key, long value) =>
                _entries.RemoveAll(e => e.Value == value && EqualityComparer<TKey>.Default.Equals(e.Key, key));

            public void Clear() => _entries.Clear();

            public IEnumerable<TKey> EnumerateRange(
                bool hasLower,
                long lower,
                bool lowerInclusive,
                bool hasUpper,
                long upper,
                bool upperInclusive,
                bool descending = false)
            {
                var matches = _entries.Where(e =>
                    (!hasLower || e.Value > lower || (lowerInclusive && e.Value == lower))
                    && (!hasUpper || e.Value < upper || (upperInclusive && e.Value == upper)));

                if (!descending)
                {
                    return matches.Select(static e => e.Key);
                }

                return matches
                    .GroupBy(static e => e.Value)
                    .OrderByDescending(static g => g.Key)
                    .SelectMany(static g => g.Select(static e => e.Key));
            }
        }
    }

    [Fact]
    public void CustomConsumerIndexer_OverStructRows_AndProgressiveSyncedTable_RouteThroughRegisteredIndexes()
    {
        var customIndexer = new CustomSortedListRangeIndexer();
        var source = new InMemoryLiveSource<MetricSample, int>(m => m.Id);
        source.Default.Reset([
            new MetricSample(1, 100, "cpu", 0.4),
            new MetricSample(2, 200, "cpu", 0.7),
            new MetricSample(3, 300, "mem", 0.5),
            new MetricSample(4, 400, "cpu", 0.9),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddTable<MetricSample, int>(m => m.Id, t => t
                .InMemory(source)
                .Progressive()
                .AddIndex(m => m.Timestamp, customIndexer));

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<MetricSample, int>>();
        var liveTable = Assert.IsType<LiveTable<MetricSample, int>>(table);
        var tsReg = Assert.Single(liveTable.RegisteredIndexes);

        // Hold table so Progressive background sync completes (Phase 2):
        using var fullConn = table.Connect().Subscribe(_ => { });
        Assert.True(table.IsSynced);
        Assert.False(tsReg.IsBuiltOn(table));

        using var minTs = new ReactiveVar<long>(150);
        using var cache = table
            .Where(m => m.Timestamp >= minTs.Value && m.Series == "cpu")
            .OrderByDescending(m => m.Timestamp)
            .Take(1)
            .AsObservableCache();

        Assert.True(tsReg.IsBuiltOn(table));
        Assert.Equal([new MetricSample(4, 400, "cpu", 0.9)], cache.Items);

        // Update struct row 4 -> Series = "disk" so top matching cpu sample falls back to row 2:
        source.Default.Upsert(new MetricSample(4, 400, "disk", 0.9));
        Assert.Equal([new MetricSample(2, 200, "cpu", 0.7)], cache.Items);
    }

    // =================================================================================================================
    // 7. Multi-Index Oracle Equivalence Fuzz Suite (Indexed Table vs. Zero-Index Table Across 10 Live Queries)
    // =================================================================================================================

    [Fact]
    public async Task Fuzz_IndexedTable_MatchesUnindexedOracleAcrossAllBuiltInIndexKinds()
    {
        string[][] tagPools =
        [
            ["bug", "ui"],
            ["bug", "api", "urgent"],
            ["docs"],
            ["perf", "api"],
            [],
            null!,
        ];
        string[] titlePools =
        [
            "Authentication Gateway",
            "Authorizer Worker",
            "Billing Ledger",
            "auth-token-rotator",
            "\u017Fervice",
            "Service",
            "\u212Aelvin",
            "Kelvin",
            "\uD801\uDC28eseret",
            "ab",
            "a",
            "",
        ];
        string?[] emailPools = ["alice@test.io", "ALICE@test.io", "bob@test.io", null];

        for (var seed = 1; seed <= 80; seed++)
        {
            var rng = new Random(seed * 7919);
            var indexedSource = new InMemoryLiveSource<RichTask, int>(t => t.Id);
            var oracleSource = new InMemoryLiveSource<RichTask, int>(t => t.Id);

            var failNextPersist = false;
            Task MaybeFailPersist() =>
                failNextPersist ? Task.FromException(new InvalidOperationException("simulated persist error")) : Task.CompletedTask;

            var services = new ServiceCollection();
            services.AddLiveSet()
                .AddTable<RichTask, int>("indexed", t => t.Id, t => t
                    .InMemory(indexedSource)
                    .AddIndex(r => r.ProjectId)
                    .AddIndex(r => r.CreatedTicks, LiveIndexer.Ordered)
                    .AddIndex(r => r.Priority, LiveIndexer.Ordered)
                    .AddIndex(r => r.Email, LiveIndexer.Hash(StringComparer.OrdinalIgnoreCase))
                    .AddIndex(r => r.Tags, LiveIndexer.Elements<string>())
                    .AddIndex(r => r.Title, LiveIndexer.Prefix)
                    .AddIndex(r => r.Title, LiveIndexer.Trigram)
                    .OnInsert(_ => MaybeFailPersist())
                    .OnUpdate(_ => MaybeFailPersist())
                    .OnDelete(_ => MaybeFailPersist()))
                .AddTable<RichTask, int>("oracle", t => t.Id, t => t
                    .InMemory(oracleSource)
                    .OnInsert(_ => MaybeFailPersist())
                    .OnUpdate(_ => MaybeFailPersist())
                    .OnDelete(_ => MaybeFailPersist()));

            await using var root = services.BuildServiceProvider();
            using var scope = root.CreateScope();
            var indexed = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<RichTask, int>>("indexed");
            var oracle = scope.ServiceProvider.GetRequiredKeyedService<ILiveTable<RichTask, int>>("oracle");

            using var projVar = new ReactiveVar<int>(1);
            using var inVar = new ReactiveVar<int[]>([0, 2]);
            using var loTicksVar = new ReactiveVar<long>(20);
            using var hiTicksVar = new ReactiveVar<long>(80);
            using var minPrioVar = new ReactiveVar<TaskPriority>(TaskPriority.Medium);
            using var emailVar = new ReactiveVar<string?>("alice@test.io");
            using var tagVar = new ReactiveVar<string>("bug");
            using var prefixVar = new ReactiveVar<string>("au");
            using var searchVar = new ReactiveVar<string>("auth");
            using var dynExprVar = new ReactiveVar<Expression<Func<RichTask, bool>>?>(r => r.ProjectId == 1);

            (IObservableCache<RichTask, int> Indexed, IObservableCache<RichTask, int> Oracle, string Name)[] pairs =
            [
                BindPair("EqAndBool", t => t.Where(r => r.ProjectId == projVar.Value && !r.Done)),
                BindPair("MultiIn", t => t.Where(r => inVar.Value.Contains(r.ProjectId))),
                BindPair("NullTicks", t => t.Where(r => r.CreatedTicks == null)),
                BindPair("TicksRange", t => t.Where(r => r.CreatedTicks >= loTicksVar.Value && r.CreatedTicks < hiTicksVar.Value)),
                BindPair("EnumRange", t => t.Where(r => r.Priority >= minPrioVar.Value)),
                BindPair("EmailIgnoreCase", t => t.Where(r => string.Equals(r.Email, emailVar.Value, StringComparison.OrdinalIgnoreCase))),
                BindPair("TagsContains", t => t.Where(r => r.Tags != null && r.Tags.Contains(tagVar.Value))),
                BindPair("Prefix", t => t.Where(r => r.Title.StartsWith(prefixVar.Value, StringComparison.OrdinalIgnoreCase))),
                BindPair("Trigram", t => t.Where(r => r.Title.Contains(searchVar.Value, StringComparison.OrdinalIgnoreCase))),
                BindPair("TopKDesc", t => t.Where(r => !r.Done).OrderByDescending(r => r.CreatedTicks).Skip(1).Take(4)),
                BindPair("TopKAscWithRange", t => t.Where(r => r.CreatedTicks >= loTicksVar.Value).OrderBy(r => r.CreatedTicks).Take(3)),
                BindPair("DynamicSwitch", t => t.Where(dynExprVar)),
            ];

            (IObservableCache<RichTask, int>, IObservableCache<RichTask, int>, string) BindPair(
                string name,
                Func<ILiveTable<RichTask, int>, LiveStream<RichTask, int>> build) =>
                (build(indexed).AsObservableCache(), build(oracle).AsObservableCache(), name);

            RichTask RandomRow(int id) => new(
                id,
                ProjectId: rng.Next(0, 4),
                CreatedTicks: rng.NextDouble() < 0.2 ? null : rng.Next(0, 10) * 10L, // high tie rate + nulls
                Priority: (TaskPriority)rng.Next(0, 4),
                Email: emailPools[rng.Next(emailPools.Length)],
                Title: titlePools[rng.Next(titlePools.Length)],
                Tags: tagPools[rng.Next(tagPools.Length)],
                Done: rng.Next(2) == 0);

            try
            {
                for (var step = 0; step < 60; step++)
                {
                    var op = rng.Next(0, 10);
                    if (op < 4)
                    {
                        var id = rng.Next(1, 18);
                        var row = RandomRow(id);
                        indexedSource.Default.Upsert(row);
                        oracleSource.Default.Upsert(row);
                    }
                    else if (op == 4)
                    {
                        var id = rng.Next(1, 18);
                        indexedSource.Default.Delete(id);
                        oracleSource.Default.Delete(id);
                    }
                    else if (op == 5)
                    {
                        projVar.Value = rng.Next(0, 4);
                        inVar.Value = rng.Next(3) switch
                        {
                            0 => [],
                            1 => [rng.Next(0, 4)],
                            _ => [rng.Next(0, 4), rng.Next(0, 4)],
                        };
                    }
                    else if (op == 6)
                    {
                        loTicksVar.Value = rng.Next(-1, 11) * 10L;
                        hiTicksVar.Value = rng.Next(-1, 11) * 10L;
                        minPrioVar.Value = (TaskPriority)rng.Next(0, 4);
                    }
                    else if (op == 7)
                    {
                        emailVar.Value = emailPools[rng.Next(emailPools.Length)];
                        tagVar.Value = (new[] { "bug", "api", "ui", "urgent", "missing" })[rng.Next(5)];
                        prefixVar.Value = (new[] { "a", "au", "auth", "S", "K", "\uD801\uDC00", "zzz", "" })[rng.Next(8)];
                        searchVar.Value = (new[] { "auth", "Service", "Kelvin", "\uD801\uDC00es", "bi", "a", "none" })[rng.Next(7)];
                    }
                    else if (op == 8)
                    {
                        var pick = rng.Next(5);
                        dynExprVar.Value = pick switch
                        {
                            0 => r => r.CreatedTicks >= 30 && r.CreatedTicks <= 70,
                            1 => r => r.Tags != null && r.Tags.Contains("api"),
                            2 => r => r.Title.Contains("auth", StringComparison.OrdinalIgnoreCase),
                            3 => r => r.CreatedTicks == null,
                            _ => null,
                        };
                    }
                    else
                    {
                        // Optimistic insert or update (50% rollback, 50% succeed & sync):
                        var id = rng.Next(1, 18);
                        failNextPersist = rng.Next(2) == 0;
                        if (indexed.Lookup(id).HasValue)
                        {
                            var nextTitle = titlePools[rng.Next(titlePools.Length)];
                            var nextTicks = rng.NextDouble() < 0.2 ? (long?)null : rng.Next(0, 10) * 10L;
                            var txA = indexed.Update(id, r => r with { Title = nextTitle, CreatedTicks = nextTicks, Done = !r.Done });
                            var txB = oracle.Update(id, r => r with { Title = nextTitle, CreatedTicks = nextTicks, Done = !r.Done });
                            if (failNextPersist)
                            {
                                await Assert.ThrowsAsync<InvalidOperationException>(() => txA.IsPersisted);
                                await Assert.ThrowsAsync<InvalidOperationException>(() => txB.IsPersisted);
                            }
                            else
                            {
                                await txA.IsPersisted;
                                await txB.IsPersisted;
                                var settled = indexed.Lookup(id).Value;
                                indexedSource.Default.Upsert(settled);
                                oracleSource.Default.Upsert(settled);
                            }
                        }
                        else
                        {
                            var row = RandomRow(id);
                            var txA = indexed.Insert(row);
                            var txB = oracle.Insert(row);
                            if (failNextPersist)
                            {
                                await Assert.ThrowsAsync<InvalidOperationException>(() => txA.IsPersisted);
                                await Assert.ThrowsAsync<InvalidOperationException>(() => txB.IsPersisted);
                            }
                            else
                            {
                                await txA.IsPersisted;
                                await txB.IsPersisted;
                                indexedSource.Default.Upsert(row);
                                oracleSource.Default.Upsert(row);
                            }
                        }

                        failNextPersist = false;
                    }

                    foreach (var (idxCache, oraCache, name) in pairs)
                    {
                        var expected = oraCache.KeyValues.OrderBy(static kv => kv.Key).ToArray();
                        var actual = idxCache.KeyValues.OrderBy(static kv => kv.Key).ToArray();
                        Assert.True(
                            expected.SequenceEqual(actual),
                            $"Seed {seed} step {step} query '{name}' diverged.\nExpected keys: [{string.Join(", ", expected.Select(kv => kv.Key))}]\nActual keys:   [{string.Join(", ", actual.Select(kv => kv.Key))}]");
                    }
                }
            }
            finally
            {
                foreach (var (idxCache, oraCache, _) in pairs)
                {
                    idxCache.Dispose();
                    oraCache.Dispose();
                }
            }
        }
    }
}
