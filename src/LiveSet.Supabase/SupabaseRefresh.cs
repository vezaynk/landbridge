namespace LiveSet.Supabase;

/// <summary>
/// Stands for "read again from Supabase, starting now". Waiting for it completes when a read that started after the wait
/// began has been applied to the table: <c>await tx.WaitForTxAsync(todos, SupabaseRefresh.Now)</c>.
/// </summary>
public sealed class SupabaseRefresh : IFenceToken
{
    private volatile bool _delivered;

    private SupabaseRefresh()
    {
    }

    /// <summary>A new refresh. Use each value for one wait.</summary>
    public static SupabaseRefresh Now => new();

    internal bool Delivered
    {
        get => _delivered;
        set => _delivered = value;
    }

    string IFenceToken.DescribeMissingFence(string table) =>
        $"{table} is not a Supabase table, so it can't wait for a SupabaseRefresh.";
}
