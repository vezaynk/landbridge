namespace ElectricSql;

/// <summary>Selects a subset of a shape for <see cref="ShapeStream.RequestSnapshotAsync"/>.</summary>
public sealed record SubsetParams
{
    /// <summary>Extra <c>WHERE</c> clause, combined with the shape's own. Column names are encoded by the column mapper.</summary>
    public string? Where { get; init; }

    /// <summary>Values for <c>$n</c> placeholders in <see cref="Where"/>; index 0 binds <c>$1</c>.</summary>
    public IReadOnlyList<string>? Params { get; init; }

    /// <summary>Maximum number of rows. Requires <see cref="OrderBy"/>.</summary>
    public int? Limit { get; init; }

    /// <summary>Rows to skip. Requires <see cref="OrderBy"/>.</summary>
    public int? Offset { get; init; }

    /// <summary>A SQL <c>ORDER BY</c> expression.</summary>
    public string? OrderBy { get; init; }

    /// <summary>A structured <c>WHERE</c> expression. Takes precedence over <see cref="Where"/>.</summary>
    public SubsetExpression? WhereExpr { get; init; }

    /// <summary>Structured <c>ORDER BY</c> clauses. Take precedence over <see cref="OrderBy"/>.</summary>
    public IReadOnlyList<SubsetOrderBy>? OrderByExpr { get; init; }

    /// <summary>Overrides <see cref="ShapeStreamOptions.SubsetMethod"/> for this request.</summary>
    public SubsetMethod? Method { get; init; }
}

/// <summary>Visibility information for a subset snapshot. Changes visible in it are not delivered again by the live stream.</summary>
/// <param name="SnapshotMark">Random number echoed in the <c>snapshot_mark</c> header of the snapshot's rows.</param>
/// <param name="DatabaseLsn">The database LSN when the snapshot was taken.</param>
/// <param name="Xmin">Lowest transaction id still running when the snapshot was taken.</param>
/// <param name="Xmax">First transaction id not yet assigned when the snapshot was taken.</param>
/// <param name="XipList">Transaction ids in progress when the snapshot was taken.</param>
public sealed record SnapshotMetadata(long SnapshotMark, string DatabaseLsn, ulong Xmin, ulong Xmax, IReadOnlyList<ulong> XipList)
{
    /// <summary>
    /// True when transaction <paramref name="txid"/> had committed when the snapshot was taken, so its changes are already
    /// in the snapshot. The TypeScript <c>isVisibleInSnapshot</c>.
    /// </summary>
    public bool IsVisible(ulong txid) => txid < Xmin || (txid < Xmax && !XipList.Contains(txid));
}

/// <summary>The result of a subset snapshot request.</summary>
/// <param name="Metadata">Visibility information for the snapshot.</param>
/// <param name="Data">The rows, as insert messages.</param>
public sealed record SnapshotResult(SnapshotMetadata Metadata, IReadOnlyList<ChangeMessage> Data);
