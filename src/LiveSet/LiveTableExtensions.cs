using DynamicData.Kernel;

namespace LiveSet;

/// <summary>Reads a table again, and applies rows that arrived from outside its source.</summary>
public static class LiveTableExtensions
{
    /// <summary>
    /// Reads <paramref name="table"/> from its source again (connecting it again first if the source has ended) and
    /// completes when those rows have been applied. In a handler or a <c>persist</c> callback, use the context's
    /// <c>RefreshAsync</c>, which also keeps the optimistic rows until then.
    /// </summary>
    /// <remarks>For Fetch, Postgrest and Supabase tables. An Electric table is always up to date.</remarks>
    /// <exception cref="InvalidOperationException">The table's source can't be read again.</exception>
    public static Task RefreshAsync<TRow, TKey>(this ILiveTable<TRow, TKey> table, CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull =>
        LiveDirectWrites.Require(table, nameof(RefreshAsync)).WaitForTokenAsync(new LiveRefresh(), cancellationToken);

    /// <summary>
    /// Adds <paramref name="row"/> to the rows <paramref name="table"/> has from its source, or replaces the one with its
    /// key. For a row the server sent some other way, such as a push notification.
    /// </summary>
    /// <remarks><inheritdoc cref="WriteBatch{TRow, TKey}(ILiveTable{TRow, TKey}, Action{ILiveWriteBatch{TRow, TKey}})" path="/remarks"/></remarks>
    public static void WriteUpsert<TRow, TKey>(this ILiveTable<TRow, TKey> table, TRow row)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(row);
        table.WriteBatch(b => b.Upsert(row));
    }

    /// <summary>Removes the row with <paramref name="key"/> from the rows <paramref name="table"/> has from its source.</summary>
    /// <remarks><inheritdoc cref="WriteBatch{TRow, TKey}(ILiveTable{TRow, TKey}, Action{ILiveWriteBatch{TRow, TKey}})" path="/remarks"/></remarks>
    public static void WriteDelete<TRow, TKey>(this ILiveTable<TRow, TKey> table, TKey key)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(key);
        table.WriteBatch(b => b.Delete(key));
    }

    /// <summary>
    /// Applies several rows and deletes to the rows <paramref name="table"/> has from its source, together. A read that was
    /// already running can't undo them.
    /// </summary>
    /// <remarks>
    /// For Fetch, Postgrest and Supabase tables. Pass only what the server sent: scopes that share the table's rows see it
    /// too. A Supabase table reads the named rows again as its user instead of showing what was passed.
    /// If the user can change while you listen for pushes, use <see cref="BindWriter{TRow, TKey}"/>.
    /// </remarks>
    /// <param name="table">The table.</param>
    /// <param name="write">Names the rows. It runs at once and must not wait for anything.</param>
    public static void WriteBatch<TRow, TKey>(this ILiveTable<TRow, TKey> table, Action<ILiveWriteBatch<TRow, TKey>> write)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(write);
        LiveDirectWrites.OnTable(LiveDirectWrites.Require(table, nameof(WriteBatch)), transactions: null, originContext: null, Optional<TKey>.None, origin: null, write);
    }

    /// <summary>
    /// A writer for rows pushed from outside a handler (SignalR, server-sent events) that is tied to the source
    /// <paramref name="table"/> reads now. Create it when you subscribe to the push channel. If the user or tenant has
    /// changed by the time a push arrives, the writer refuses it, where <c>table.WriteUpsert</c> would put the old
    /// user's row into the new one's shared rows.
    /// </summary>
    /// <exception cref="InvalidOperationException">The table's context has not resolved yet, so there is no source to bind to.</exception>
    public static LiveTableWriter<TRow, TKey> BindWriter<TRow, TKey>(this ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        var live = LiveDirectWrites.Require(table, nameof(BindWriter));
        var context = live.CurrentContext
            ?? throw new InvalidOperationException("The table's user or context has not resolved yet. Bind the writer after the table has loaded.");
        return new LiveTableWriter<TRow, TKey>(write => LiveDirectWrites.OnTable(live, transactions: null, context, Optional<TKey>.None, origin: null, write));
    }
}
