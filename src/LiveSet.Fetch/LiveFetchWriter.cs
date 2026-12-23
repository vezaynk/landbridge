namespace LiveSet.Fetch;

/// <summary>
/// Writes pushed rows to the <c>.Fetch</c> source a table was reading when the writer was created
/// (<see cref="FetchLiveSetExtensions.BindWriter{TRow, TKey}"/>). Every method returns <see langword="false"/>, and writes
/// nothing, once the table reads another source because the user or a context value changed.
/// </summary>
public sealed class LiveFetchWriter<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Action<Action<ILiveFetchWriteBatch<TRow, TKey>>> _execute;

    internal LiveFetchWriter(Action<Action<ILiveFetchWriteBatch<TRow, TKey>>> execute) => _execute = execute;

    /// <summary>Upserts <paramref name="row"/>.</summary>
    public bool WriteUpsert(TRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return WriteBatch(batch => batch.Upsert(row));
    }

    /// <summary>Deletes the row with <paramref name="key"/>.</summary>
    public bool WriteDelete(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return WriteBatch(batch => batch.Delete(key));
    }

    /// <summary>Applies several writes atomically.</summary>
    public bool WriteBatch(Action<ILiveFetchWriteBatch<TRow, TKey>> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        try
        {
            _execute(write);
            return true;
        }
        catch (LiveContextChangedException)
        {
            return false;
        }
    }
}
