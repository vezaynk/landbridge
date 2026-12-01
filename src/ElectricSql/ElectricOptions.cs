namespace ElectricSql;

public sealed class ElectricOptions
{
    public Uri BaseUri { get; set; } = new("http://127.0.0.1:3000");

    /// <summary>How long an idle shared shape stream stays open after its last subscriber disposes.</summary>
    public TimeSpan IdleLinger { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Initial reconnect delay on transient transport failure.</summary>
    public TimeSpan ReconnectBaseDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Maximum reconnect backoff delay.</summary>
    public TimeSpan ReconnectMaxDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Optional secret header or query parameter if Electric is behind an internal secret gate.</summary>
    public string? Secret { get; set; }
}

public sealed record ShapeDefinition(
    string Table,
    string? Where = null,
    string? Columns = null);
