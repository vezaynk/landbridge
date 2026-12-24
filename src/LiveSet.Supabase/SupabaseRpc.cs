using LiveSet.Postgrest;

namespace LiveSet.Supabase;

/// <summary>
/// Calls Postgres functions of the Supabase project as the scope's user. A function runs in one transaction, so it is how
/// to save changes that must succeed or fail together: call it from <c>OnBatch</c> or from a multi-table transaction. An
/// error is a <see cref="SupabaseException"/>.
/// </summary>
public sealed class SupabaseRpc : PostgrestRpc
{
    internal SupabaseRpc(SupabaseSession session)
        : base(session.Rest, async ct => (await session.GetTokenAsync(ct).ConfigureAwait(false)).Value)
    {
    }
}
