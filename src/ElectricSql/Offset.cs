using System.Globalization;

namespace ElectricSql;

/// <summary>
/// A position in a shape log, such as <c>-1</c> (the start), <c>now</c>, or <c>{lsn}_{op}</c>.
/// </summary>
/// <remarks>
/// Offsets are opaque to the client. Persist one together with its shape handle to resume a stream later.
/// <c>default(Offset)</c> equals <see cref="Initial"/>.
/// </remarks>
public readonly struct Offset : IEquatable<Offset>
{
    private readonly string? _value;

    /// <summary>The start of the shape log. Requests the full initial snapshot.</summary>
    public static Offset Initial => default;

    /// <summary>The current end of the shape log. Skips historical data.</summary>
    public static Offset Now { get; } = new("now");

    /// <summary>Creates an offset from its wire representation.</summary>
    public Offset(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        _value = value;
    }

    /// <summary>The wire representation of the offset.</summary>
    public string Value => _value ?? "-1";

    /// <summary>True when this is <see cref="Initial"/>.</summary>
    public bool IsInitial => Value == "-1";

    /// <summary>Builds the offset that follows an up-to-date message carrying <c>global_last_seen_lsn</c>.</summary>
    internal static Offset FromLsn(string lsn) => new($"{lsn}_0");

    /// <summary>
    /// Advances an SSE stream's offset at a completed <c>up-to-date</c> batch without rewinding past either the response's
    /// <c>electric-offset</c> header or the batch's last <c>{lsn}_{op_position}</c> change when a transaction produced
    /// multiple ops at the same LSN (electric#4806).
    /// </summary>
    internal static Offset AdvanceSse(
        Offset current,
        Offset? headerOffset,
        Offset? batchLastChangeOffset,
        string? globalLastSeenLsn)
    {
        var best = current;
        if (headerOffset is { } header)
        {
            best = MaxPosition(best, header);
        }

        if (batchLastChangeOffset is { } lastChange)
        {
            best = MaxPosition(best, lastChange);
        }

        if (!string.IsNullOrEmpty(globalLastSeenLsn))
        {
            best = MaxPosition(best, FromLsn(globalLastSeenLsn));
        }

        return best;
    }

    internal static Offset MaxPosition(Offset current, Offset candidate) =>
        current.IsInitial || current == Now || IsStrictlyAhead(candidate, current)
            ? candidate
            : current;

    internal static bool IsStrictlyAhead(Offset candidate, Offset baseline)
    {
        if (!TryParsePosition(candidate.Value, out var cLsn, out var cInf, out var cOp) ||
            !TryParsePosition(baseline.Value, out var bLsn, out var bInf, out var bOp))
        {
            return false;
        }

        if (cLsn != bLsn)
        {
            return cLsn > bLsn;
        }

        if (cInf != bInf)
        {
            return cInf;
        }

        return cOp > bOp;
    }

    private static bool TryParsePosition(string raw, out ulong lsn, out bool opIsInfinity, out ulong op)
    {
        lsn = 0;
        opIsInfinity = false;
        op = 0;

        var sep = raw.IndexOf('_');
        if (sep <= 0 || sep == raw.Length - 1)
        {
            return false;
        }

        if (!ulong.TryParse(raw.AsSpan(0, sep), NumberStyles.None, CultureInfo.InvariantCulture, out lsn))
        {
            return false;
        }

        var opSpan = raw.AsSpan(sep + 1);
        if (opSpan.Equals("inf", StringComparison.OrdinalIgnoreCase))
        {
            opIsInfinity = true;
            return true;
        }

        return ulong.TryParse(opSpan, NumberStyles.None, CultureInfo.InvariantCulture, out op);
    }

    /// <inheritdoc />
    public bool Equals(Offset other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Offset other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    /// <inheritdoc />
    public override string ToString() => Value;

    /// <summary>Equality operator.</summary>
    public static bool operator ==(Offset left, Offset right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(Offset left, Offset right) => !left.Equals(right);

    /// <summary>Converts a wire string into an offset.</summary>
    public static implicit operator Offset(string value) => new(value);
}
