using System.Globalization;
using System.Text.Json.Nodes;

namespace ElectricSql;

/// <summary>The kind of row change.</summary>
public enum ChangeOperation
{
    /// <summary>A row entered the shape.</summary>
    Insert,

    /// <summary>A row in the shape changed.</summary>
    Update,

    /// <summary>A row left the shape.</summary>
    Delete,
}

/// <summary>A message from a shape log: a <see cref="ChangeMessage"/>, <see cref="ControlMessage"/> or <see cref="EventMessage"/>.</summary>
/// <remarks>Messages are shared between subscribers. Treat them, including their JSON nodes, as read-only.</remarks>
public abstract class ShapeMessage
{
    private protected ShapeMessage(JsonObject headers)
    {
        Headers = headers;
    }

    /// <summary>The raw message headers.</summary>
    public JsonObject Headers { get; }
}

/// <summary>A row was inserted, updated or deleted.</summary>
public sealed class ChangeMessage : ShapeMessage
{
    /// <summary>Creates a change message.</summary>
    public ChangeMessage(string key, ChangeOperation operation, JsonObject value, JsonObject? oldValue, JsonObject headers)
        : base(headers)
    {
        Key = key;
        Operation = operation;
        Value = value;
        OldValue = oldValue;
    }

    /// <summary>Electric's stable key for the row.</summary>
    public string Key { get; }

    /// <summary>The kind of change.</summary>
    public ChangeOperation Operation { get; }

    /// <summary>
    /// The parsed row. For updates with <see cref="Replica.Default"/> it holds only the primary key and changed columns;
    /// for deletes, only the primary key (or the full row with <see cref="Replica.Full"/>).
    /// </summary>
    public JsonObject Value { get; }

    /// <summary>Previous values of the changed columns. Only sent for updates with <see cref="Replica.Full"/>.</summary>
    public JsonObject? OldValue { get; }

    /// <summary>
    /// Transaction ids that produced the change. The waiting methods take the same ids as <see cref="ulong"/>, as Postgres does.
    /// </summary>
    public IReadOnlyList<long> Txids
    {
        get
        {
            if (Headers["txids"] is not JsonArray array)
            {
                return [];
            }

            var result = new List<long>(array.Count);
            foreach (var item in array)
            {
                if (item is JsonValue v && v.TryGetValue<long>(out var id))
                {
                    result.Add(id);
                }
            }

            return result;
        }
    }

    /// <summary>The log sequence number of the change, when sent.</summary>
    public string? Lsn =>
        Headers["lsn"] is JsonValue v
            ? (v.TryGetValue<string>(out var s) ? s : v.TryGetValue<ulong>(out var n) ? n.ToString(CultureInfo.InvariantCulture) : null)
            : null;

    /// <summary>The operation position within <see cref="Lsn"/>, when sent.</summary>
    public ulong? OpPosition
    {
        get
        {
            if (Headers["op_position"] is not JsonValue v)
            {
                return null;
            }

            if (v.TryGetValue<ulong>(out var num))
            {
                return num;
            }

            return v.TryGetValue<string>(out var s) && ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }
    }

    internal Offset? LogOffset =>
        Lsn is { Length: > 0 } lsn ? new Offset($"{lsn}_{(OpPosition ?? 0).ToString(CultureInfo.InvariantCulture)}") : (Offset?)null;
}

/// <summary>A control message such as <c>up-to-date</c> or <c>must-refetch</c>.</summary>
public sealed class ControlMessage : ShapeMessage
{
    /// <summary>The client has every change up to the current point in the log.</summary>
    public const string UpToDate = "up-to-date";

    /// <summary>The shape was rotated. Discard local data; the stream refetches from scratch.</summary>
    public const string MustRefetch = "must-refetch";

    /// <summary>Marks the end of a subset snapshot's rows. Headers carry the snapshot's <c>xmin</c>, <c>xmax</c> and <c>xip_list</c>.</summary>
    public const string SnapshotEnd = "snapshot-end";

    /// <summary>Marks the end of a subset request. Headers carry the subset parameters.</summary>
    public const string SubsetEnd = "subset-end";

    /// <summary>Internal control message emitted under <c>_processLock</c> when an idle cached stream suspends.</summary>
    internal const string IdleStale = "electric-internal-idle-stale";

    /// <summary>Creates a control message.</summary>
    public ControlMessage(string control, JsonObject headers)
        : base(headers)
    {
        Control = control;
    }

    /// <summary>The control code.</summary>
    public string Control { get; }

    /// <summary>
    /// True for the <c>snapshot-end</c> the client emits after a subset snapshot. Its visibility only covers the subset's
    /// rows, so it is not evidence that a transaction's other writes have arrived.
    /// </summary>
    internal bool IsSubsetSnapshot { get; init; }

    /// <summary>The <c>global_last_seen_lsn</c> header on <c>up-to-date</c> messages in SSE mode.</summary>
    public string? GlobalLastSeenLsn =>
        Headers["global_last_seen_lsn"] is JsonValue v
            ? (v.TryGetValue<string>(out var s) ? s : v.TryGetValue<ulong>(out var n) ? n.ToString(CultureInfo.InvariantCulture) : null)
            : null;

    internal static ControlMessage Create(string control)
    {
        var headers = new JsonObject { ["control"] = control };
        return new ControlMessage(control, headers);
    }
}

/// <summary>An event message, such as <c>move-in</c> or <c>move-out</c> for shapes with subqueries.</summary>
public sealed class EventMessage : ShapeMessage
{
    /// <summary>Creates an event message.</summary>
    public EventMessage(string @event, JsonObject headers)
        : base(headers)
    {
        Event = @event;
    }

    /// <summary>The event name.</summary>
    public string Event { get; }
}
