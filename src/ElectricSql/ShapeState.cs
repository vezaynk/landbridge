using System.Collections.Immutable;

namespace ElectricSql;

/// <summary>One row change between two consecutive <see cref="ShapeState{TRow}"/> values.</summary>
/// <param name="Operation">The kind of change.</param>
/// <param name="Key">Electric's key for the row.</param>
/// <param name="Row">The row after the change; <see langword="default"/> for deletes.</param>
/// <param name="PreviousRow">The row before the change; <see langword="default"/> for new rows.</param>
public readonly record struct ShapeChange<TRow>(ChangeOperation Operation, string Key, TRow? Row, TRow? PreviousRow);

/// <summary>An immutable snapshot of a <see cref="Shape{TRow}"/>: its rows plus sync status.</summary>
public sealed class ShapeState<TRow>
{
    private IReadOnlyList<TRow>? _rows;

    internal ShapeState(
        long version,
        ImmutableDictionary<string, TRow> value,
        bool isUpToDate,
        DateTimeOffset? lastSyncedAt,
        Exception? error,
        Offset lastOffset,
        string? handle,
        IReadOnlyList<ShapeChange<TRow>> changes,
        bool isReset)
    {
        Version = version;
        Value = value;
        IsUpToDate = isUpToDate;
        LastSyncedAt = lastSyncedAt;
        Error = error;
        LastOffset = lastOffset;
        Handle = handle;
        Changes = changes;
        IsReset = isReset;
    }

    /// <summary>Increases by one with every state a shape publishes.</summary>
    public long Version { get; }

    /// <summary>The rows, keyed by Electric's row key.</summary>
    public ImmutableDictionary<string, TRow> Value { get; }

    /// <summary>The rows in no particular order.</summary>
    public IReadOnlyList<TRow> Rows => _rows ??= [.. Value.Values];

    /// <summary>True when the rows reflect everything in the log so far.</summary>
    public bool IsUpToDate { get; }

    /// <summary>True until the first sync completes. The <c>isLoading</c> of <c>useShape</c>.</summary>
    public bool IsLoading => Version == 0 && !IsUpToDate && Error is null;

    /// <summary>When the shape last caught up with the log.</summary>
    public DateTimeOffset? LastSyncedAt { get; }

    /// <summary>The error that stopped the shape, if any. Rows that fail to deserialize are logged and skipped rather than stopping the shape.</summary>
    public Exception? Error { get; }

    /// <summary>True when <see cref="Error"/> is set.</summary>
    public bool IsError => Error is not null;

    /// <summary>The stream's offset when this state was published.</summary>
    public Offset LastOffset { get; }

    /// <summary>The stream's shape handle when this state was published.</summary>
    public string? Handle { get; }

    /// <summary>Row changes since the state with <see cref="Version"/> − 1. Empty for the first state.</summary>
    public IReadOnlyList<ShapeChange<TRow>> Changes { get; }

    /// <summary>True when the shape was rotated since the previous state, so <see cref="Changes"/> do not apply to it; rebuild from <see cref="Value"/>.</summary>
    public bool IsReset { get; }
}
