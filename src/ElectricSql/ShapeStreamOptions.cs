using System.Text.Json.Nodes;

namespace ElectricSql;

/// <summary>Which columns Electric sends for updates and deletes.</summary>
public enum Replica
{
    /// <summary>Updates carry the primary key and changed columns. Deletes carry only the primary key.</summary>
    Default,

    /// <summary>Updates carry the full new row plus <c>old_value</c>. Deletes carry the full previous row.</summary>
    Full,
}

/// <summary>How a shape loads its initial data.</summary>
public enum LogMode
{
    /// <summary>Load the full initial snapshot, then stream changes.</summary>
    Full,

    /// <summary>Skip the initial snapshot and stream only changes. Load subsets with <see cref="ShapeStream.RequestSnapshotAsync"/>.</summary>
    ChangesOnly,
}

/// <summary>The HTTP method used for subset snapshot requests.</summary>
public enum SubsetMethod
{
    /// <summary>Send subset parameters in the query string.</summary>
    Get,

    /// <summary>Send subset parameters as a JSON body. Avoids URL length limits.</summary>
    Post,
}

/// <summary>Retry timing for failed requests. Mirrors the TypeScript client's <c>backoffOptions</c>.</summary>
public sealed record BackoffOptions
{
    /// <summary>The defaults used by the TypeScript client: 1s initial delay, ×2, 32s cap, unlimited retries.</summary>
    public static BackoffOptions Default { get; } = new();

    /// <summary>Upper bound of the first retry delay. Each delay is drawn uniformly from zero to the current bound (full jitter).</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The largest delay between retries.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(32);

    /// <summary>Growth factor of the delay bound after each failed attempt.</summary>
    public double Multiplier { get; init; } = 2;

    /// <summary>How many times a transient failure is retried before it is reported. <see langword="null"/> retries forever.</summary>
    public int? MaxRetries { get; init; }

    /// <summary>Called after each failed attempt, before the delay.</summary>
    public Action<Exception>? OnFailedAttempt { get; init; }
}

/// <summary>What an <see cref="ShapeStreamOptions.OnError"/> handler returns to keep a stream running.</summary>
/// <remarks>Entries are merged over the stream's current headers and parameters before the retry.</remarks>
public sealed record RetryOptions
{
    /// <summary>Retry with unchanged headers and parameters.</summary>
    public static RetryOptions Same { get; } = new();

    /// <summary>Query parameters to add or replace.</summary>
    public IReadOnlyDictionary<string, RequestValue>? Params { get; init; }

    /// <summary>Headers to add or replace.</summary>
    public IReadOnlyDictionary<string, RequestValue>? Headers { get; init; }
}

/// <summary>
/// Handles an error that automatic retries could not resolve.
/// Return <see cref="RetryOptions"/> to retry, or <see langword="null"/> to stop the stream.
/// </summary>
public delegate ValueTask<RetryOptions?> ShapeStreamErrorHandler(Exception error, CancellationToken cancellationToken);

/// <summary>
/// Configuration for a <see cref="ShapeStream"/>. Mirrors <c>ShapeStreamOptions</c> in <c>@electric-sql/client</c>.
/// </summary>
/// <remarks>
/// Instances compare by value (lists and dictionaries by content), so equal options share one cached stream in
/// <see cref="IElectricClient"/>. Delegates, mappers and parser tables compare by reference.
/// Use <c>with</c> expressions to derive variants.
/// </remarks>
public sealed record ShapeStreamOptions
{
    /// <summary>
    /// The full shape endpoint, for example <c>http://localhost:3000/v1/shape</c> or a proxy URL.
    /// When <see langword="null"/>, <see cref="IElectricClient"/> uses <see cref="ElectricClientOptions.ShapeUrl"/>.
    /// </summary>
    public Uri? Url { get; init; }

    /// <summary>The root table. Optional when a proxy sets it.</summary>
    public string? Table { get; init; }

    /// <summary>A SQL <c>WHERE</c> clause. Use <c>$1</c>, <c>$2</c>… placeholders with <see cref="WhereParams"/> instead of interpolating values.</summary>
    public string? Where { get; init; }

    /// <summary>Values for the <c>$n</c> placeholders in <see cref="Where"/>; index 0 binds <c>$1</c>.</summary>
    public IReadOnlyList<string>? WhereParams { get; init; }

    /// <summary>Columns to include. Must include the primary key. Names are encoded by <see cref="ColumnMapper"/> and quoted.</summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>Which columns updates and deletes carry. Shapes with different replica modes are distinct.</summary>
    public Replica Replica { get; init; } = Replica.Default;

    /// <summary>Whether the initial snapshot is loaded.</summary>
    public LogMode Log { get; init; } = LogMode.Full;

    /// <summary>Extra query parameters, for example for a proxy. Reserved Electric names are rejected.</summary>
    public IReadOnlyDictionary<string, RequestValue>? Params { get; init; }

    /// <summary>HTTP headers sent with every request.</summary>
    public IReadOnlyDictionary<string, RequestValue>? Headers { get; init; }

    /// <summary>Offset to resume from. Requires <see cref="Handle"/> unless it is <see cref="Offset.Initial"/> or <see cref="Offset.Now"/>.</summary>
    public Offset? Offset { get; init; }

    /// <summary>Shape handle to resume with.</summary>
    public string? Handle { get; init; }

    /// <summary>Keep streaming changes after the initial sync. <see langword="false"/> syncs once and stops (the TypeScript <c>subscribe: false</c>).</summary>
    public bool Live { get; init; } = true;

    /// <summary>Use Server-Sent Events for live updates instead of long polling. Falls back to long polling if SSE connections keep closing immediately.</summary>
    public bool LiveSse { get; init; }

    /// <summary>
    /// How long a live request (or an SSE connection with no data, including keep-alives) may hang before it is
    /// aborted and reconnected. Default 45 seconds. <see cref="Timeout.InfiniteTimeSpan"/> disables the watchdog.
    /// </summary>
    public TimeSpan LiveRequestTimeout { get; init; } = DefaultLiveRequestTimeout;

    internal static readonly TimeSpan DefaultLiveRequestTimeout = TimeSpan.FromSeconds(45);

    /// <summary>Retry timing for transient failures (network errors, 5xx, 429). <see langword="null"/> uses the client default.</summary>
    public BackoffOptions? Backoff { get; init; }

    /// <summary>Called for errors that automatic retries did not resolve. Without a handler, such errors stop the stream.</summary>
    public ShapeStreamErrorHandler? OnError { get; init; }

    /// <summary>Renames columns between the database and the application, including names inside <see cref="Where"/>.</summary>
    public IColumnMapper? ColumnMapper { get; init; }

    /// <summary>Per-Postgres-type value parsers, keyed by type name (for example <c>int8</c>). Merged over <see cref="PgParsers.Defaults"/>.</summary>
    public IReadOnlyDictionary<string, PgValueParser>? Parsers { get; init; }

    /// <summary>Transforms each parsed row (after <see cref="ColumnMapper"/>), for example to decrypt values.</summary>
    public Func<JsonObject, JsonObject>? Transformer { get; init; }

    /// <summary>The method used by <see cref="ShapeStream.RequestSnapshotAsync"/> when the request does not choose one.</summary>
    public SubsetMethod SubsetMethod { get; init; } = SubsetMethod.Get;

    /// <summary>
    /// Pauses the stream while the app is hidden and catches up when it is visible again.
    /// <see langword="null"/> uses <see cref="ElectricClientOptions.RuntimeVisibility"/>.
    /// </summary>
    public IRuntimeVisibility? RuntimeVisibility { get; init; }

    /// <summary>In the browser, log a warning when the shape URL is plain HTTP (HTTP/1.1 limits concurrent connections). Default true.</summary>
    public bool WarnOnHttp { get; init; } = true;

    /// <inheritdoc />
    public bool Equals(ShapeStreamOptions? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && Url == other.Url
            && string.Equals(Table, other.Table, StringComparison.Ordinal)
            && string.Equals(Where, other.Where, StringComparison.Ordinal)
            && SequenceEqual(WhereParams, other.WhereParams)
            && SequenceEqual(Columns, other.Columns)
            && Replica == other.Replica
            && Log == other.Log
            && DictionaryEqual(Params, other.Params, StringComparer.Ordinal)
            && DictionaryEqual(Headers, other.Headers, StringComparer.OrdinalIgnoreCase)
            && Nullable.Equals(Offset, other.Offset)
            && string.Equals(Handle, other.Handle, StringComparison.Ordinal)
            && Live == other.Live
            && LiveSse == other.LiveSse
            && LiveRequestTimeout == other.LiveRequestTimeout
            && Equals(Backoff, other.Backoff)
            && Equals(OnError, other.OnError)
            && ReferenceEquals(ColumnMapper, other.ColumnMapper)
            && ReferenceEquals(Parsers, other.Parsers)
            && Equals(Transformer, other.Transformer)
            && SubsetMethod == other.SubsetMethod
            && ReferenceEquals(RuntimeVisibility, other.RuntimeVisibility)
            && WarnOnHttp == other.WarnOnHttp;
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Url);
        hash.Add(Table, StringComparer.Ordinal);
        hash.Add(Where, StringComparer.Ordinal);
        AddAll(ref hash, WhereParams);
        AddAll(ref hash, Columns);
        hash.Add(HashEntries(Params, StringComparer.Ordinal));
        hash.Add(HashEntries(Headers, StringComparer.OrdinalIgnoreCase));
        hash.Add(Replica);
        hash.Add(Log);
        hash.Add(Params?.Count ?? -1);
        hash.Add(Headers?.Count ?? -1);
        hash.Add(Offset);
        hash.Add(Handle, StringComparer.Ordinal);
        hash.Add(Live);
        hash.Add(LiveSse);
        return hash.ToHashCode();
    }

    /// <summary>Returns a copy with <paramref name="url"/> applied when <see cref="Url"/> is not set.</summary>
    internal ShapeStreamOptions WithDefaultUrl(Uri url) => Url is not null ? this : this with { Url = url };

    private static bool SequenceEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static void AddAll(ref HashCode hash, IReadOnlyList<string>? values)
    {
        hash.Add(values?.Count ?? -1);
        if (values is not null)
        {
            foreach (var value in values)
            {
                hash.Add(value, StringComparer.Ordinal);
            }
        }
    }

    private static bool DictionaryEqual(
        IReadOnlyDictionary<string, RequestValue>? a,
        IReadOnlyDictionary<string, RequestValue>? b,
        StringComparer keyComparer)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.Count != b.Count)
        {
            return false;
        }

        // Compare with the given key comparer, whatever comparer the caller's dictionaries use.
        foreach (var (key, value) in a)
        {
            if (!TryGetValue(b, key, keyComparer, out var otherValue) || value != otherValue)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetValue(IReadOnlyDictionary<string, RequestValue> dictionary, string key, StringComparer comparer, out RequestValue value)
    {
        if (dictionary.TryGetValue(key, out value))
        {
            return true;
        }

        foreach (var (candidate, candidateValue) in dictionary)
        {
            if (comparer.Equals(candidate, key))
            {
                value = candidateValue;
                return true;
            }
        }

        return false;
    }

    // XOR keeps the hash independent of the dictionaries' enumeration order.
    private static int HashEntries(IReadOnlyDictionary<string, RequestValue>? entries, StringComparer keyComparer)
    {
        if (entries is null)
        {
            return -1;
        }

        var hash = entries.Count;
        foreach (var (key, value) in entries)
        {
            hash ^= HashCode.Combine(keyComparer.GetHashCode(key), value);
        }

        return hash;
    }
}
