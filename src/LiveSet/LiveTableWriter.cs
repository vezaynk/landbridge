namespace LiveSet;

/// <summary>
/// Writes pushed rows to the source a table was reading when the writer was created
/// (<see cref="LiveTableExtensions.BindWriter{TRow, TKey}"/>). Every method returns <see langword="false"/>, and writes
/// nothing, once the table reads another source because the user or a context value changed.
/// </summary>
public sealed class LiveTableWriter<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly Action<Action<ILiveWriteBatch<TRow, TKey>>> _execute;

    internal LiveTableWriter(Action<Action<ILiveWriteBatch<TRow, TKey>>> execute) => _execute = execute;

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
    public bool WriteBatch(Action<ILiveWriteBatch<TRow, TKey>> write)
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
