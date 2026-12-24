using System.Security.Claims;
using ElectricSql.AspNetCore.Internal;
using Microsoft.AspNetCore.Http;

namespace ElectricSql.AspNetCore;

/// <summary>
/// The shapes an endpoint serves. Requests are matched to an entry by the definition the browser sends (its
/// <c>table</c>), or by name in the path (<c>{pattern}/{name}</c>). Every entry declares its table up front, so only the
/// entries for the requested table are evaluated.
/// </summary>
/// <remarks>
/// Pass the same definitions and delegates the app uses elsewhere (for example in LiveSet's <c>.Electric(...)</c>), so
/// the browser and the server build the same shape for a user.
/// </remarks>
public sealed class ElectricShapeAllowList
{
    private readonly List<ShapeEntry> _entries = [];

    internal ElectricShapeAllowList()
    {
    }

    internal IReadOnlyList<ShapeEntry> Entries => _entries;

    /// <summary>Adds a fixed shape, named after <c>shape.Options.Table</c>. Validated now.</summary>
    /// <exception cref="InvalidOperationException">The table isn't a valid name, the name is taken, or the definition is invalid.</exception>
    public ElectricShapeAllowList Add<TRow>(ShapeDefinition<TRow> shape, Action<ElectricShapeOptions>? configure = null)
    {
        var table = shape.Options?.Table;
        if (string.IsNullOrEmpty(table))
        {
            throw new InvalidOperationException("The shape definition has no Table.");
        }

        return Add(table, shape, configure);
    }

    /// <summary>Adds a fixed shape under an explicit <paramref name="name"/>. Validated now.</summary>
    /// <exception cref="InvalidOperationException">The name is invalid or taken, or the definition is invalid.</exception>
    public ElectricShapeAllowList Add<TRow>(string name, ShapeDefinition<TRow> shape, Action<ElectricShapeOptions>? configure = null)
    {
        if (shape.Options is null)
        {
            throw new InvalidOperationException($"The shape definition for '{name}' is empty.");
        }

        var options = CreateOptions(configure);
        if (ShapeEntry.GetDefinitionError(shape.Options, options) is { } error)
        {
            throw new InvalidOperationException($"Shape '{name}': {error}");
        }

        return AddEntry(new ShapeEntry(name, shape.Options.Table!, options, shape.Options, null));
    }

    /// <summary>
    /// Adds a per-user shape on <paramref name="table"/>, named after it. <paramref name="factory"/> receives
    /// <c>HttpContext.User</c> on every request for that table; pass the same delegate as LiveSet's
    /// <c>.Shape(Func&lt;ClaimsPrincipal, ShapeDefinition&lt;TRow&gt;&gt;)</c>. Throw
    /// <see cref="UnauthorizedAccessException"/> to deny the user (403). The result is validated per request; a
    /// definition for another table is a 500.
    /// </summary>
    public ElectricShapeAllowList Add<TRow>(string table, Func<ClaimsPrincipal, ShapeDefinition<TRow>> factory, Action<ElectricShapeOptions>? configure = null) =>
        Add(table, table, factory, configure);

    /// <summary>Adds a per-user shape on <paramref name="table"/> under an explicit <paramref name="name"/>.</summary>
    /// <inheritdoc cref="Add{TRow}(string, Func{ClaimsPrincipal, ShapeDefinition{TRow}}, Action{ElectricShapeOptions}?)"/>
    public ElectricShapeAllowList Add<TRow>(string name, string table, Func<ClaimsPrincipal, ShapeDefinition<TRow>> factory, Action<ElectricShapeOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return AddEntry(new ShapeEntry(name, RequireTable(name, table), CreateOptions(configure), null,
            (context, _) => ValueTask.FromResult<ShapeStreamOptions?>(factory(context.User).Options)));
    }

    /// <summary>
    /// Adds a per-request shape on <paramref name="table"/>, named after it, whose definition needs I/O (team
    /// membership from a database, for example). It must produce the same definition the browser's registration
    /// produces for the same user. Throw <see cref="UnauthorizedAccessException"/> to deny the request (403); a
    /// definition for another table is a 500.
    /// </summary>
    public ElectricShapeAllowList Add<TRow>(string table, Func<HttpContext, CancellationToken, ValueTask<ShapeDefinition<TRow>>> factory, Action<ElectricShapeOptions>? configure = null) =>
        Add(table, table, factory, configure);

    /// <summary>Adds a per-request shape on <paramref name="table"/> under an explicit <paramref name="name"/>.</summary>
    /// <inheritdoc cref="Add{TRow}(string, Func{HttpContext, CancellationToken, ValueTask{ShapeDefinition{TRow}}}, Action{ElectricShapeOptions}?)"/>
    public ElectricShapeAllowList Add<TRow>(string name, string table, Func<HttpContext, CancellationToken, ValueTask<ShapeDefinition<TRow>>> factory, Action<ElectricShapeOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return AddEntry(new ShapeEntry(name, RequireTable(name, table), CreateOptions(configure), null,
            async (context, ct) => (await factory(context, ct).ConfigureAwait(false)).Options));
    }

    private static string RequireTable(string name, string table) =>
        string.IsNullOrEmpty(table) ? throw new InvalidOperationException($"Shape '{name}' needs a table.") : table;

    private static ElectricShapeOptions CreateOptions(Action<ElectricShapeOptions>? configure)
    {
        var options = new ElectricShapeOptions();
        configure?.Invoke(options);
        return options;
    }

    private ElectricShapeAllowList AddEntry(ShapeEntry entry)
    {
        if (!ShapeEntry.IsValidName(entry.Name))
        {
            throw new InvalidOperationException(
                $"'{entry.Name}' is not a valid shape name: use 1-128 characters of letters, digits, '_', '.' and '-'.");
        }

        if (_entries.Exists(e => string.Equals(e.Name, entry.Name, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"A shape named '{entry.Name}' is already allowed on this endpoint.");
        }

        if (entry.Fixed is { } definition)
        {
            var key = ShapeEntry.StaticDefinitionKey(definition);
            if (_entries.Find(e => e.Fixed is { } other && ShapeEntry.StaticDefinitionKey(other) == key) is { } duplicate)
            {
                throw new InvalidOperationException(
                    $"Shapes '{duplicate.Name}' and '{entry.Name}' have the same definition; allow it once.");
            }
        }

        _entries.Add(entry);
        return this;
    }
}

/// <summary>Per-shape settings.</summary>
public sealed class ElectricShapeOptions
{
    /// <summary>
    /// Subset snapshot parameters the browser may send. <see langword="null"/> (the default) rejects them with 403.
    /// A shape that allows subsets must not restrict <c>Columns</c>: subset filters could otherwise read the hidden
    /// columns by inference. Allowing subsets also lets the browser stream the shape with <c>log=changes_only</c>, as
    /// on-demand and progressive tables do, so the server can use the same definition as the client.
    /// </summary>
    public ElectricSubsetPolicy? Subsets { get; set; }
}

/// <summary>Limits on browser-supplied subset snapshot parameters.</summary>
public sealed record ElectricSubsetPolicy
{
    /// <summary><c>subset__limit</c> is required and must be between 1 and this value. Default 1000.</summary>
    public int MaxLimit { get; init; } = 1_000;

    /// <summary>Largest <c>subset__offset</c>. Default 100,000.</summary>
    public int MaxOffset { get; init; } = 100_000;

    /// <summary>Allows <c>subset__where</c>, <c>subset__where_expr</c> and <c>subset__params</c>. Default true.</summary>
    public bool AllowWhere { get; init; } = true;

    /// <summary>Allows <c>subset__order_by</c> and <c>subset__order_by_expr</c>. Default true.</summary>
    public bool AllowOrderBy { get; init; } = true;

    /// <summary>Longest value of each subset parameter. A POST body may be up to four times this. Default 4096.</summary>
    public int MaxExpressionLength { get; init; } = 4_096;

    /// <summary>Allows subset snapshots sent as POST (<c>SubsetMethod.Post</c>). Default true.</summary>
    public bool AllowPost { get; init; } = true;
}
