using System.Globalization;
using System.Runtime;
using LiveSet;

namespace LiveSet.Benchmarks;

public static class BenchmarkHelpers
{
    /// <summary>
    /// Forces a full, blocking, LOH-compacting Gen2 collection twice with finalizer drain, then returns live managed heap bytes.
    /// Call <see cref="GC.KeepAlive"/> on all rooted benchmark fixtures AFTER this call returns.
    /// </summary>
    public static long MeasureLiveHeapBytes()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        return GC.GetTotalMemory(forceFullCollection: false);
    }

    /// <summary>
    /// Periodic non-compacting Gen2 sweep used during large 500-circuit setup loops so transient reset-diffing LOH arrays
    /// in <c>Attachment.Apply</c> / <c>RecomputeCore</c> are reclaimed immediately instead of piling up during setup.
    /// </summary>
    public static void SweepTransientGarbage()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
    }

    public static async Task WaitUntilSyncedAsync<TRow, TKey>(ILiveTable<TRow, TKey> table, int timeoutSeconds = 60)
        where TRow : notnull
        where TKey : notnull
    {
        if (table.IsSynced)
        {
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = table.IsSyncedChanged.Subscribe(
            synced =>
            {
                if (synced)
                {
                    tcs.TrySetResult();
                }
            },
            ex => tcs.TrySetException(ex));

        if (table.IsSynced)
        {
            return;
        }

        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)).ConfigureAwait(false);
    }

    public static double Median(ReadOnlySpan<double> values)
    {
        if (values.Length == 0)
        {
            return 0;
        }

        var copy = values.ToArray();
        Array.Sort(copy);
        var mid = copy.Length / 2;
        return (copy.Length % 2 == 1)
            ? copy[mid]
            : (copy[mid - 1] + copy[mid]) / 2.0;
    }

    public static double Percentile(ReadOnlySpan<double> values, double percentile)
    {
        if (values.Length == 0)
        {
            return 0;
        }

        var copy = values.ToArray();
        Array.Sort(copy);
        var index = (int)Math.Ceiling((percentile / 100.0) * copy.Length) - 1;
        index = Math.Clamp(index, 0, copy.Length - 1);
        return copy[index];
    }

    public static string FormatBytes(double bytes)
    {
        var abs = Math.Abs(bytes);
        if (abs >= 1024.0 * 1024.0 * 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GiB");
        }

        if (abs >= 1024.0 * 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F2} MiB");
        }

        if (abs >= 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KiB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes:F0} B");
    }

    public static string FormatMiB(double bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F2} MiB");

    public static string FormatKiB(double bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KiB");
}

public sealed class NoOpObserver<T> : IObserver<T>
{
    public static readonly NoOpObserver<T> Instance = new();

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void OnNext(T value)
    {
    }
}
