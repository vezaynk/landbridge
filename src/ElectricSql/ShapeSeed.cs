namespace ElectricSql;

/// <summary>
/// A shape's rows together with the handle and offset they correspond to. Created by
/// <see cref="Shape{TRow}.CreateSeed"/> and passed to
/// <see cref="IElectricClient.GetShape{TRow}(ShapeStreamOptions, System.Text.Json.Serialization.Metadata.JsonTypeInfo{TRow}?, ShapeSeed{TRow}?)"/>
/// to resume a shape without refetching it, for example across Blazor prerendering.
/// </summary>
/// <param name="Handle">The shape handle the rows belong to.</param>
/// <param name="Offset">The log offset the rows are current to.</param>
/// <param name="Rows">The rows, keyed by Electric's row key (as in <see cref="ShapeState{TRow}.Value"/>).</param>
public sealed record ShapeSeed<TRow>(string Handle, Offset Offset, IReadOnlyDictionary<string, TRow> Rows)
{
    /// <summary>The shape handle the rows belong to.</summary>
    public string Handle { get; init; } = !string.IsNullOrEmpty(Handle) ? Handle : throw new ArgumentException("A seed needs a shape handle.", nameof(Handle));

    /// <summary>The rows, keyed by Electric's row key.</summary>
    public IReadOnlyDictionary<string, TRow> Rows { get; init; } = Rows ?? throw new ArgumentNullException(nameof(Rows));

    /// <summary>
    /// Snapshots (<c>snapshot-end</c> visibility) the rows already reflect. A resumed shape counts them as evidence for
    /// <see cref="Shape{TRow}.WaitForTxIdAsync"/>, so a transaction visible only through the original snapshot still
    /// resolves. Set by <see cref="Shape{TRow}.CreateSeed"/>; empty by default.
    /// </summary>
    public IReadOnlyList<SnapshotMetadata> Snapshots { get; init; } = [];

    /// <summary>Recently committed transaction ids the rows already include. Set by <see cref="Shape{TRow}.CreateSeed"/>.</summary>
    public IReadOnlyList<ulong> TxIds { get; init; } = [];
}
