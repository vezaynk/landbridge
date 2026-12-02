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
