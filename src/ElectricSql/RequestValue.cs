namespace ElectricSql;

/// <summary>
/// A header or query-parameter value that is either fixed or computed before each request
/// (for example a bearer token that refreshes).
/// </summary>
/// <remarks>
/// A <see cref="string"/> converts implicitly. Use <see cref="From(Func{CancellationToken, ValueTask{string}})"/> for values
/// that change. A computed value of <see langword="null"/> leaves the header or parameter out of the request.
/// </remarks>
public readonly struct RequestValue : IEquatable<RequestValue>
{
    private readonly string? _value;
    private readonly Func<CancellationToken, ValueTask<string?>>? _factory;

    private RequestValue(string? value, Func<CancellationToken, ValueTask<string?>>? factory)
    {
        _value = value;
        _factory = factory;
    }

    /// <summary>True when the value is computed before each request.</summary>
    public bool IsDynamic => _factory is not null;

    /// <summary>Creates a fixed value.</summary>
    public static RequestValue FromValue(string value) => new(value, null);

    /// <summary>Creates a value that is computed asynchronously before each request.</summary>
    public static RequestValue From(Func<CancellationToken, ValueTask<string?>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return new(null, factory);
    }

    /// <summary>Creates a value that is computed before each request.</summary>
    public static RequestValue From(Func<string?> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return new(null, _ => ValueTask.FromResult(factory()));
    }

    /// <summary>Converts a fixed string.</summary>
    public static implicit operator RequestValue(string value) => FromValue(value);

    internal ValueTask<string?> ResolveAsync(CancellationToken cancellationToken) =>
        _factory is null ? ValueTask.FromResult(_value) : _factory(cancellationToken);

    /// <inheritdoc />
    public bool Equals(RequestValue other) =>
        string.Equals(_value, other._value, StringComparison.Ordinal) && Equals(_factory, other._factory);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is RequestValue other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_value, _factory);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(RequestValue left, RequestValue right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(RequestValue left, RequestValue right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => _factory is null ? _value ?? "" : "<dynamic>";
}
