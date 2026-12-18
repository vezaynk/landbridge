using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DynamicData;
using LiveSet;

namespace LiveSet.Benchmarks;

public sealed record MicroDecompositionResult(
    int RowCount,
    int CopiesMeasured,
    double RowPayloadTotalBytes,
    double RowPayloadBytesPerRow,
    double AttachmentDictionaryBytesPerCopy,
    double RowsSourceCacheBytesPerCopy,
    double ItemsSourceCacheBytesPerCopy,
    double SumThreeStructuresBytesPerCopy,
    double ImmutableDictionarySingleCopyBytes,
    double DictionaryBuildMs,
    double DictionaryBuildAllocBytes,
    double ImmutableBuildMs,
    double ImmutableBuildAllocBytes,
    double DictionarySet1Us,
    double DictionarySet1AllocBytes,
    double ImmutableSet1Us,
    double ImmutableSet1AllocBytes,
    double DictionarySet50Us,
    double DictionarySet50AllocBytes,
    double ImmutableSet50Us,
    double ImmutableSet50AllocBytes,
    double DictionaryLookup1000Us,
    double ImmutableLookup1000Us);

/// <summary>
/// Isolates the exact memory footprint of each internal collection inside <c>LiveTable&lt;TRow, TKey&gt;</c>
/// (<c>Attachment.Rows</c>, <c>_rows</c> <see cref="SourceCache{TObject, TKey}"/>, and <c>_items</c>
/// <see cref="SourceCache{TObject, TKey}"/>) and compares against <see cref="ImmutableDictionary{TKey, TValue}"/>.
/// </summary>
public static class MicroDecompositionBenchmark
{
    public static MicroDecompositionResult Run(int rowCount)
    {
        Warmup();

        var copies = rowCount >= 100_000 ? 25 : 50;
        var beforeRows = BenchmarkHelpers.MeasureLiveHeapBytes();
        var rows = DatasetGenerator.CreatePublicRows(rowCount);
        var afterRows = BenchmarkHelpers.MeasureLiveHeapBytes();
        var rowPayloadBytes = Math.Max(0, afterRows - beforeRows);

        // 1. Attachment.Rows: Dictionary<Guid, PublicWorkItem> populated via indexer (matching Attachment.Apply on reset).
        var baseDict = BenchmarkHelpers.MeasureLiveHeapBytes();
        var dicts = new Dictionary<Guid, PublicWorkItem>[copies];
        for (var c = 0; c < copies; c++)
        {
            var d = new Dictionary<Guid, PublicWorkItem>();
            for (var i = 0; i < rows.Length; i++)
            {
                var r = rows[i];
                d[r.Id] = r;
            }

            dicts[c] = d;
        }

        var afterDict = BenchmarkHelpers.MeasureLiveHeapBytes();
        var dictBytesPerCopy = (double)(afterDict - baseDict) / copies;
        GC.KeepAlive(dicts);
        dicts = null!;

        // 2. LiveTable._rows: SourceCache<PublicWorkItem, Guid> populated via Edit(AddOrUpdate).
        var baseRowsCache = BenchmarkHelpers.MeasureLiveHeapBytes();
        var rowCaches = new SourceCache<PublicWorkItem, Guid>[copies];
        for (var c = 0; c < copies; c++)
        {
            var cache = new SourceCache<PublicWorkItem, Guid>(static r => r.Id);
            cache.Edit(u => u.AddOrUpdate(rows));
            rowCaches[c] = cache;
        }

        var afterRowsCache = BenchmarkHelpers.MeasureLiveHeapBytes();
        var rowsCacheBytesPerCopy = (double)(afterRowsCache - baseRowsCache) / copies;
        for (var c = 0; c < copies; c++)
        {
            rowCaches[c].Dispose();
        }

        GC.KeepAlive(rowCaches);
        rowCaches = null!;

        // 3. LiveTable._items: SourceCache<LiveItem<PublicWorkItem>, Guid> populated via Edit(AddOrUpdate).
        var liveItems = new LiveItem<PublicWorkItem>[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            liveItems[i] = new LiveItem<PublicWorkItem>(rows[i], IsOptimistic: false);
        }

        var baseItemsCache = BenchmarkHelpers.MeasureLiveHeapBytes();
        var itemCaches = new SourceCache<LiveItem<PublicWorkItem>, Guid>[copies];
        for (var c = 0; c < copies; c++)
        {
            var cache = new SourceCache<LiveItem<PublicWorkItem>, Guid>(static item => item.Value.Id);
            cache.Edit(u => u.AddOrUpdate(liveItems));
            itemCaches[c] = cache;
        }

        var afterItemsCache = BenchmarkHelpers.MeasureLiveHeapBytes();
        var itemsCacheBytesPerCopy = (double)(afterItemsCache - baseItemsCache) / copies;
        for (var c = 0; c < copies; c++)
        {
            itemCaches[c].Dispose();
        }

        GC.KeepAlive(itemCaches);
        GC.KeepAlive(liveItems);
        itemCaches = null!;
        liveItems = null!;

        // 4. ImmutableDictionary<Guid, PublicWorkItem> single shared snapshot footprint + operation costs.
        var kvps = new KeyValuePair<Guid, PublicWorkItem>[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            kvps[i] = new KeyValuePair<Guid, PublicWorkItem>(rows[i].Id, rows[i]);
        }

        var baseImm = BenchmarkHelpers.MeasureLiveHeapBytes();
        var immCopies = 5;
        var imms = new ImmutableDictionary<Guid, PublicWorkItem>[immCopies];
        for (var c = 0; c < immCopies; c++)
        {
            imms[c] = ImmutableDictionary.CreateRange(kvps);
        }

        var afterImm = BenchmarkHelpers.MeasureLiveHeapBytes();
        var immBytesSingle = (double)(afterImm - baseImm) / immCopies;
        var sharedImm = imms[0];
        GC.KeepAlive(imms);
        imms = null!;

        // Measure build cost (Dictionary vs ImmutableDictionary), 1-row update, 50-row update, and 1,000-key lookup.
        const int buildTrials = 7;
        Span<double> dictBuildMs = stackalloc double[buildTrials];
        Span<double> dictBuildAlloc = stackalloc double[buildTrials];
        Span<double> immBuildMs = stackalloc double[buildTrials];
        Span<double> immBuildAlloc = stackalloc double[buildTrials];

        Dictionary<Guid, PublicWorkItem>? workingDict = null;
        for (var t = 0; t < buildTrials; t++)
        {
            var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            var t0 = Stopwatch.GetTimestamp();
            var d = new Dictionary<Guid, PublicWorkItem>();
            for (var i = 0; i < rows.Length; i++)
            {
                d[rows[i].Id] = rows[i];
            }

            var elapsed = Stopwatch.GetElapsedTime(t0);
            var alloc1 = GC.GetTotalAllocatedBytes(precise: true);
            dictBuildMs[t] = elapsed.TotalMilliseconds;
            dictBuildAlloc[t] = alloc1 - alloc0;
            workingDict = d;
        }

        for (var t = 0; t < buildTrials; t++)
        {
            var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            var t0 = Stopwatch.GetTimestamp();
            var imm = ImmutableDictionary.CreateRange(kvps);
            var elapsed = Stopwatch.GetElapsedTime(t0);
            var alloc1 = GC.GetTotalAllocatedBytes(precise: true);
            immBuildMs[t] = elapsed.TotalMilliseconds;
            immBuildAlloc[t] = alloc1 - alloc0;
            sharedImm = imm;
        }

        var updated1 = rows[0] with { SequenceNumber = rows[0].SequenceNumber + 1_000_000 };
        var updated50 = new KeyValuePair<Guid, PublicWorkItem>[50];
        for (var i = 0; i < 50; i++)
        {
            var idx = (i * 197) % rows.Length;
            var r = rows[idx] with { SequenceNumber = rows[idx].SequenceNumber + 2_000_000 };
            updated50[i] = new KeyValuePair<Guid, PublicWorkItem>(r.Id, r);
        }

        const int opTrials = 25;
        Span<double> dictSet1Us = stackalloc double[opTrials];
        Span<double> dictSet1Alloc = stackalloc double[opTrials];
        Span<double> immSet1Us = stackalloc double[opTrials];
        Span<double> immSet1Alloc = stackalloc double[opTrials];
        Span<double> dictSet50Us = stackalloc double[opTrials];
        Span<double> dictSet50Alloc = stackalloc double[opTrials];
        Span<double> immSet50Us = stackalloc double[opTrials];
        Span<double> immSet50Alloc = stackalloc double[opTrials];

        for (var t = 0; t < opTrials; t++)
        {
            var nextRow = updated1 with { SequenceNumber = updated1.SequenceNumber + t };
            var a0 = GC.GetTotalAllocatedBytes(precise: true);
            var t0 = Stopwatch.GetTimestamp();
            workingDict![nextRow.Id] = nextRow;
            var elapsed1 = Stopwatch.GetElapsedTime(t0);
            var a1 = GC.GetTotalAllocatedBytes(precise: true);
            dictSet1Us[t] = elapsed1.TotalMicroseconds;
            dictSet1Alloc[t] = a1 - a0;

            a0 = GC.GetTotalAllocatedBytes(precise: true);
            t0 = Stopwatch.GetTimestamp();
            sharedImm = sharedImm.SetItem(nextRow.Id, nextRow);
            var elapsed2 = Stopwatch.GetElapsedTime(t0);
            a1 = GC.GetTotalAllocatedBytes(precise: true);
            immSet1Us[t] = elapsed2.TotalMicroseconds;
            immSet1Alloc[t] = a1 - a0;
        }

        for (var t = 0; t < opTrials; t++)
        {
            for (var i = 0; i < updated50.Length; i++)
            {
                var cur = updated50[i].Value;
                updated50[i] = new KeyValuePair<Guid, PublicWorkItem>(cur.Id, cur with { SequenceNumber = cur.SequenceNumber + 1 });
            }

            var a0 = GC.GetTotalAllocatedBytes(precise: true);
            var t0 = Stopwatch.GetTimestamp();
            for (var i = 0; i < updated50.Length; i++)
            {
                var kv = updated50[i];
                workingDict![kv.Key] = kv.Value;
            }

            var elapsed1 = Stopwatch.GetElapsedTime(t0);
            var a1 = GC.GetTotalAllocatedBytes(precise: true);
            dictSet50Us[t] = elapsed1.TotalMicroseconds;
            dictSet50Alloc[t] = a1 - a0;

            a0 = GC.GetTotalAllocatedBytes(precise: true);
            t0 = Stopwatch.GetTimestamp();
            sharedImm = sharedImm.SetItems(updated50);
            var elapsed2 = Stopwatch.GetElapsedTime(t0);
            a1 = GC.GetTotalAllocatedBytes(precise: true);
            immSet50Us[t] = elapsed2.TotalMicroseconds;
            immSet50Alloc[t] = a1 - a0;
        }

        var lookupKeys = new Guid[1000];
        for (var i = 0; i < lookupKeys.Length; i++)
        {
            lookupKeys[i] = rows[(i * 97) % rows.Length].Id;
        }

        Span<double> dictLookupUs = stackalloc double[opTrials];
        Span<double> immLookupUs = stackalloc double[opTrials];
        var sink = 0;
        for (var t = 0; t < opTrials; t++)
        {
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < lookupKeys.Length; i++)
            {
                if (workingDict!.TryGetValue(lookupKeys[i], out var found))
                {
                    sink ^= found.SequenceNumber;
                }
            }

            sw.Stop();
            dictLookupUs[t] = sw.Elapsed.TotalMicroseconds;

            sw.Restart();
            for (var i = 0; i < lookupKeys.Length; i++)
            {
                if (sharedImm.TryGetValue(lookupKeys[i], out var found))
                {
                    sink ^= found.SequenceNumber;
                }
            }

            sw.Stop();
            immLookupUs[t] = sw.Elapsed.TotalMicroseconds;
        }

        GC.KeepAlive(rows);
        GC.KeepAlive(kvps);
        GC.KeepAlive(workingDict);
        GC.KeepAlive(sharedImm);
        GC.KeepAlive(sink);

        return new MicroDecompositionResult(
            RowCount: rowCount,
            CopiesMeasured: copies,
            RowPayloadTotalBytes: rowPayloadBytes,
            RowPayloadBytesPerRow: rowPayloadBytes / rowCount,
            AttachmentDictionaryBytesPerCopy: dictBytesPerCopy,
            RowsSourceCacheBytesPerCopy: rowsCacheBytesPerCopy,
            ItemsSourceCacheBytesPerCopy: itemsCacheBytesPerCopy,
            SumThreeStructuresBytesPerCopy: dictBytesPerCopy + rowsCacheBytesPerCopy + itemsCacheBytesPerCopy,
            ImmutableDictionarySingleCopyBytes: immBytesSingle,
            DictionaryBuildMs: BenchmarkHelpers.Median(dictBuildMs),
            DictionaryBuildAllocBytes: BenchmarkHelpers.Median(dictBuildAlloc),
            ImmutableBuildMs: BenchmarkHelpers.Median(immBuildMs),
            ImmutableBuildAllocBytes: BenchmarkHelpers.Median(immBuildAlloc),
            DictionarySet1Us: BenchmarkHelpers.Median(dictSet1Us),
            DictionarySet1AllocBytes: BenchmarkHelpers.Median(dictSet1Alloc),
            ImmutableSet1Us: BenchmarkHelpers.Median(immSet1Us),
            ImmutableSet1AllocBytes: BenchmarkHelpers.Median(immSet1Alloc),
            DictionarySet50Us: BenchmarkHelpers.Median(dictSet50Us),
            DictionarySet50AllocBytes: BenchmarkHelpers.Median(dictSet50Alloc),
            ImmutableSet50Us: BenchmarkHelpers.Median(immSet50Us),
            ImmutableSet50AllocBytes: BenchmarkHelpers.Median(immSet50Alloc),
            DictionaryLookup1000Us: BenchmarkHelpers.Median(dictLookupUs),
            ImmutableLookup1000Us: BenchmarkHelpers.Median(immLookupUs));
    }

    private static void Warmup()
    {
        var rows = DatasetGenerator.CreatePublicRows(250);
        var d = new Dictionary<Guid, PublicWorkItem>();
        var kvps = new KeyValuePair<Guid, PublicWorkItem>[rows.Length];
        var items = new LiveItem<PublicWorkItem>[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            d[rows[i].Id] = rows[i];
            kvps[i] = new KeyValuePair<Guid, PublicWorkItem>(rows[i].Id, rows[i]);
            items[i] = new LiveItem<PublicWorkItem>(rows[i], false);
        }

        using var rc = new SourceCache<PublicWorkItem, Guid>(static r => r.Id);
        rc.Edit(u => u.AddOrUpdate(rows));
        using var ic = new SourceCache<LiveItem<PublicWorkItem>, Guid>(static item => item.Value.Id);
        ic.Edit(u => u.AddOrUpdate(items));
        var imm = ImmutableDictionary.CreateRange(kvps);
        imm = imm.SetItem(rows[0].Id, rows[0]);
        imm = imm.SetItems(kvps[..5]);
        _ = imm.TryGetValue(rows[0].Id, out _);
        _ = BenchmarkHelpers.MeasureLiveHeapBytes();
    }

    public static string SerializeJson(MicroDecompositionResult result) =>
        JsonSerializer.Serialize(result);
}
