namespace LiveSet.Postgrest;

/// <summary>
/// Orders the start and end of requests and the arrival of events within this process. One counter for all sources, so
/// a write that began on a source which was since replaced still compares.
/// </summary>
internal static class PostgrestClock
{
    private static long s_now;

    public static long Next() => Interlocked.Increment(ref s_now);
}
