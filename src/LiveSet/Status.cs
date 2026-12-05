namespace LiveSet;

/// <summary>
/// Sync status of a collection or table (spec §6.1). Observables replay the current value on subscribe and emit only on
/// change; they notify even when no rows change.
/// </summary>
public interface ILiveStatus
{
    /// <summary>True once the source is caught up.</summary>
    bool IsSynced { get; }

    /// <summary>Current and future <see cref="IsSynced"/> values.</summary>
    IObservable<bool> IsSyncedChanged { get; }

    /// <summary>The source's error, or <see langword="null"/>.</summary>
    Exception? Error { get; }

    /// <summary>Current and future <see cref="Error"/> values.</summary>
    IObservable<Exception?> ErrorChanged { get; }

    /// <summary>Pending optimistic transactions (always 0 for a collection).</summary>
    int PendingCount { get; }

    /// <summary>Current and future <see cref="PendingCount"/> values.</summary>
    IObservable<int> PendingCountChanged { get; }
}
