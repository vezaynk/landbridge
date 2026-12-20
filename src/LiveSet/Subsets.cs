using System.Collections;
using System.Globalization;
using System.Linq.Expressions;

namespace LiveSet;

/// <summary>How a table synchronizes rows from its source.</summary>
public enum LiveSyncMode
{
    /// <summary>Syncs the full source or shape upfront and evaluates queries in memory. Default.</summary>
    Eager,

    /// <summary>Starts empty and loads only the subsets requested by active queries, evicting unreferenced rows on release.</summary>
    OnDemand,

    /// <summary>Loads requested query subsets immediately for a fast first paint while syncing the full source in the background, then transitions to eager.</summary>
    Progressive,
}

/// <summary>Options controlling expression translation and diagnostics for query-driven sync (<see cref="LiveSyncMode.OnDemand"/> and <see cref="LiveSyncMode.Progressive"/>).</summary>
public sealed class LiveSubsetOptions
{
    /// <summary>
    /// When <see langword="true"/>, any expression fragment in a table-head <c>Where</c> or <c>OrderBy</c> that cannot be
    /// translated to <see cref="LiveSubset"/> throws <see cref="LiveSubsetTranslationException"/> instead of broadening
    /// conservatively to client-side evaluation. Default <see langword="false"/>.
    /// </summary>
    public bool Strict { get; set; }

    /// <summary>
    /// Optional diagnostic callback invoked whenever a fragment of a table-head <c>Where</c> or <c>OrderBy</c> expression
    /// cannot be pushed down and is broadened conservatively for in-memory evaluation.
    /// </summary>
    public Action<LiveUntranslatedFragment>? OnUntranslated { get; set; }

    /// <summary>
    /// When <see langword="true"/>, <c>OrderBy</c>/<c>ThenBy</c> clauses and primary-key slice tie-breakers on
    /// <see cref="string"/> and <c>enum</c> columns are pushed down to the sync source rather than withheld for
    /// client-only collation sorting. Default <see langword="false"/>.
    /// </summary>
    public bool TrustSourceOrdering { get; set; }
}

/// <summary>Describes an expression fragment that could not be translated into a pushed-down <see cref="LiveSubset"/>.</summary>
/// <param name="Expression">The untranslatable expression subtree.</param>
/// <param name="Reason">Why the fragment could not be translated.</param>
public sealed record LiveUntranslatedFragment(Expression Expression, string Reason);

/// <summary>
/// Thrown when <see cref="LiveSubsetOptions.Strict"/> is enabled and a table-head <c>Where</c> or <c>OrderBy</c>
/// contains an expression fragment that cannot be pushed down to the sync source.
/// </summary>
public sealed class LiveSubsetTranslationException : NotSupportedException
{
    /// <summary>Creates the exception for <paramref name="fragment"/> and <paramref name="reason"/>.</summary>
    public LiveSubsetTranslationException(Expression fragment, string reason)
        : base($"Cannot translate expression '{fragment}' to a pushed-down LiveSubset ({reason}). Use table.Filter(...) for in-memory-only C# predicates, or disable strict mode to broaden conservatively.")
    {
        ArgumentNullException.ThrowIfNull(fragment);
        ArgumentNullException.ThrowIfNull(reason);
        Fragment = fragment;
        Reason = reason;
    }

    /// <summary>The untranslatable expression subtree.</summary>
    public Expression Fragment { get; }

    /// <summary>Why the fragment could not be translated.</summary>
    public string Reason { get; }
}

/// <summary>Sort direction for a <see cref="LiveOrderClause"/>.</summary>
public enum LiveSortDirection
{
    /// <summary>Ascending order.</summary>
    Ascending,

    /// <summary>Descending order.</summary>
    Descending,
}

/// <summary>One pushed-down <c>ORDER BY</c> column and direction in a <see cref="LiveSubset"/>.</summary>
/// <param name="Column">The resolved column name.</param>
/// <param name="Direction">The sort direction.</param>
public sealed record LiveOrderClause(string Column, LiveSortDirection Direction = LiveSortDirection.Ascending);

/// <summary>Comparison operators in <see cref="LiveWhereComparison"/>.</summary>
public enum LiveComparisonOperator
{
    /// <summary><c>column == value</c>.</summary>
    Equal,

    /// <summary><c>column != value</c>.</summary>
    NotEqual,

    /// <summary><c>column &lt; value</c>.</summary>
    LessThan,

    /// <summary><c>column &lt;= value</c>.</summary>
    LessThanOrEqual,

    /// <summary><c>column &gt; value</c>.</summary>
    GreaterThan,

    /// <summary><c>column &gt;= value</c>.</summary>
    GreaterThanOrEqual,
}

/// <summary>String matching operators in <see cref="LiveWhereString"/>.</summary>
public enum LiveStringOperator
{
    /// <summary><c>string.StartsWith</c>.</summary>
    StartsWith,

    /// <summary><c>string.Contains</c>.</summary>
    Contains,

    /// <summary><c>string.EndsWith</c>.</summary>
    EndsWith,

    /// <summary><c>string.Equals</c> with an explicit <see cref="StringComparison"/>.</summary>
    Equals,
}

/// <summary>
/// A normalized, connector-agnostic boolean filter expression in a <see cref="LiveSubset"/>. Instances compare by structural
/// value equality so identical queries collapse to one subset request.
/// </summary>
public abstract record LiveWhereNode
{
    private protected LiveWhereNode()
    {
    }

    /// <summary>Builds a scalar comparison node (or a null check when <paramref name="value"/> is <see langword="null"/> for <c>Equal</c>/<c>NotEqual</c>).</summary>
    public static LiveWhereNode Compare(string column, LiveComparisonOperator op, object? value, bool columnCanBeNull = true)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (value is null)
        {
            return op switch
            {
                LiveComparisonOperator.Equal => new LiveWhereIsNull(column),
                LiveComparisonOperator.NotEqual => new LiveWhereNot(new LiveWhereIsNull(column)),
                _ => new LiveWhereConstant(false),
            };
        }

        return new LiveWhereComparison(column, op, value, columnCanBeNull);
    }

    /// <summary><c>column IS NULL</c>.</summary>
    public static LiveWhereNode IsNull(string column)
    {
        ArgumentNullException.ThrowIfNull(column);
        return new LiveWhereIsNull(column);
    }

    /// <summary><c>column IS NOT NULL</c>.</summary>
    public static LiveWhereNode IsNotNull(string column)
    {
        ArgumentNullException.ThrowIfNull(column);
        return new LiveWhereNot(new LiveWhereIsNull(column));
    }

    /// <summary><c>column IN (values)</c>.</summary>
    public static LiveWhereNode In(string column, IEnumerable<object> values)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(values);
        return new LiveWhereIn(column, [.. values]);
    }

    /// <summary>String prefix, substring, suffix, or comparison match.</summary>
    public static LiveWhereNode StringMatch(string column, LiveStringOperator op, string value, StringComparison comparison = StringComparison.Ordinal)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(value);
        return new LiveWhereString(column, op, value, comparison);
    }

    /// <summary>Logical conjunction, flattening nested <see cref="LiveWhereAnd"/> nodes and folding constants.</summary>
    public static LiveWhereNode? And(params ReadOnlySpan<LiveWhereNode?> clauses)
    {
        var flat = new List<LiveWhereNode>();
        foreach (var clause in clauses)
        {
            if (clause is null or LiveWhereConstant { Value: true })
            {
                continue;
            }

            if (clause is LiveWhereConstant { Value: false })
            {
                return new LiveWhereConstant(false);
            }

            if (clause is LiveWhereAnd nested)
            {
                foreach (var child in nested.Clauses)
                {
                    if (!flat.Contains(child))
                    {
                        flat.Add(child);
                    }
                }
            }
            else if (!flat.Contains(clause))
            {
                flat.Add(clause);
            }
        }

        return flat.Count switch
        {
            0 => null,
            1 => flat[0],
            _ => new LiveWhereAnd(flat),
        };
    }

    /// <summary>
    /// Logical disjunction, flattening nested <see cref="LiveWhereOr"/> nodes and folding constants. A <see langword="null"/>
    /// (unconditional) branch broadens the entire disjunction to <see langword="null"/> (unconditional).
    /// </summary>
    public static LiveWhereNode? Or(params ReadOnlySpan<LiveWhereNode?> clauses)
    {
        var flat = new List<LiveWhereNode>();
        foreach (var clause in clauses)
        {
            if (clause is null or LiveWhereConstant { Value: true })
            {
                return null;
            }

            if (clause is LiveWhereConstant { Value: false })
            {
                continue;
            }

            if (clause is LiveWhereOr nested)
            {
                foreach (var child in nested.Clauses)
                {
                    if (!flat.Contains(child))
                    {
                        flat.Add(child);
                    }
                }
            }
            else if (!flat.Contains(clause))
            {
                flat.Add(clause);
            }
        }

        return flat.Count switch
        {
            0 => new LiveWhereConstant(false),
            1 => flat[0],
            _ => new LiveWhereOr(flat),
        };
    }

    /// <summary>Logical negation, simplifying double negation and constants.</summary>
    public static LiveWhereNode Not(LiveWhereNode operand)
    {
        ArgumentNullException.ThrowIfNull(operand);
        return operand switch
        {
            LiveWhereNot inner => inner.Operand,
            LiveWhereConstant c => new LiveWhereConstant(!c.Value),
            _ => new LiveWhereNot(operand),
        };
    }

    /// <summary>
    /// Creates a pure-data, server-evaluated connector filter clause carrying a value-equatable <paramref name="payload"/>
    /// (such as a GraphQL relational filter, JSONB path predicate, or full-text search descriptor) for a server-backed
    /// <see cref="LiveSyncMode.OnDemand"/> <see cref="ILiveSubsetLoader{TRow, TKey}"/> whose
    /// <see cref="ILiveSubsetLoader{TRow, TKey}.SupportsCustomPayload"/> returns <see langword="true"/> for
    /// <paramref name="payload"/>. For client-side C# predicates, pass <c>filter</c> to
    /// <see cref="LiveQueryExtensions.Query{TRow, TKey}(ILiveTable{TRow, TKey}, LiveSubset, Func{TRow, bool}?, IComparer{TRow}?)"/>
    /// or call <c>.Filter(...)</c>.
    /// </summary>
    public static LiveWhereCustom<TPayload> Custom<TPayload>(TPayload payload)
        where TPayload : notnull
    {
        ArgumentNullException.ThrowIfNull(payload);
        return new LiveWhereCustom<TPayload>(payload);
    }

    internal static bool ContainsCustom(LiveWhereNode? node) => node switch
    {
        null => false,
        ILiveWhereCustomNode => true,
        LiveWhereNot n => ContainsCustom(n.Operand),
        LiveWhereAnd a => AnyCustom(a.Clauses),
        LiveWhereOr o => AnyCustom(o.Clauses),
        _ => false,
    };

    internal static bool AreAllCustomPayloadsSupported(LiveWhereNode? node, Func<object, bool> supportsPayload) => node switch
    {
        null => true,
        ILiveWhereCustomNode c => supportsPayload(c.PayloadObject),
        LiveWhereNot n => AreAllCustomPayloadsSupported(n.Operand, supportsPayload),
        LiveWhereAnd a => AllCustomClausesSupported(a.Clauses, supportsPayload),
        LiveWhereOr o => AllCustomClausesSupported(o.Clauses, supportsPayload),
        _ => true,
    };

    private static bool AnyCustom(IReadOnlyList<LiveWhereNode> clauses)
    {
        for (var i = 0; i < clauses.Count; i++)
        {
            if (ContainsCustom(clauses[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AllCustomClausesSupported(IReadOnlyList<LiveWhereNode> clauses, Func<object, bool> supportsPayload)
    {
        for (var i = 0; i < clauses.Count; i++)
        {
            if (!AreAllCustomPayloadsSupported(clauses[i], supportsPayload))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool ScalarEquals(object? a, object? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        if (a.GetType() != b.GetType())
        {
            return false;
        }

        return a.Equals(b);
    }

    internal static int ScalarHash(object? value) =>
        value is null ? 0 : HashCode.Combine(value.GetType(), value.GetHashCode());
}

/// <summary>A scalar comparison between a column and a non-null constant/parameter value.</summary>
/// <param name="Column">The resolved column name.</param>
/// <param name="Operator">The comparison operator.</param>
/// <param name="Value">The non-null scalar value.</param>
/// <param name="ColumnCanBeNull">Whether the column may hold SQL <c>NULL</c> (affects 3-valued SQL rendering of <see cref="LiveComparisonOperator.NotEqual"/>).</param>
public sealed record LiveWhereComparison(
    string Column,
    LiveComparisonOperator Operator,
    object Value,
    bool ColumnCanBeNull = true) : LiveWhereNode
{
    /// <inheritdoc />
    public bool Equals(LiveWhereComparison? other) =>
        other is not null
        && string.Equals(Column, other.Column, StringComparison.Ordinal)
        && Operator == other.Operator
        && ColumnCanBeNull == other.ColumnCanBeNull
        && ScalarEquals(Value, other.Value);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(StringComparer.Ordinal.GetHashCode(Column), Operator, ColumnCanBeNull, ScalarHash(Value));
}

/// <summary>Matches rows where <paramref name="Column"/> is <see langword="null"/>.</summary>
/// <param name="Column">The resolved column name.</param>
public sealed record LiveWhereIsNull(string Column) : LiveWhereNode;

/// <summary>Matches rows where <paramref name="Column"/> equals any element of <paramref name="Values"/>.</summary>
/// <param name="Column">The resolved column name.</param>
/// <param name="Values">The non-null candidate values.</param>
public sealed record LiveWhereIn(string Column, IReadOnlyList<object> Values) : LiveWhereNode
{
    /// <inheritdoc />
    public bool Equals(LiveWhereIn? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null || !string.Equals(Column, other.Column, StringComparison.Ordinal) || Values.Count != other.Values.Count)
        {
            return false;
        }

        for (var i = 0; i < Values.Count; i++)
        {
            if (!ScalarEquals(Values[i], other.Values[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Column, StringComparer.Ordinal);
        hash.Add(Values.Count);
        foreach (var v in Values)
        {
            hash.Add(ScalarHash(v));
        }

        return hash.ToHashCode();
    }
}

/// <summary>A string operation (<c>StartsWith</c>, <c>Contains</c>, <c>EndsWith</c>, or <c>Equals</c>) on <paramref name="Column"/>.</summary>
/// <param name="Column">The resolved column name.</param>
/// <param name="Operator">The string operation.</param>
/// <param name="Value">The pattern or target string.</param>
/// <param name="Comparison">The C# <see cref="StringComparison"/> semantics requested.</param>
public sealed record LiveWhereString(
    string Column,
    LiveStringOperator Operator,
    string Value,
    StringComparison Comparison = StringComparison.Ordinal) : LiveWhereNode;

/// <summary>Logical conjunction (<c>AND</c>) of two or more <see cref="LiveWhereNode"/> clauses.</summary>
/// <param name="Clauses">The conjuncts.</param>
public sealed record LiveWhereAnd(IReadOnlyList<LiveWhereNode> Clauses) : LiveWhereNode
{
    /// <inheritdoc />
    public bool Equals(LiveWhereAnd? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null || Clauses.Count != other.Clauses.Count)
        {
            return false;
        }

        for (var i = 0; i < Clauses.Count; i++)
        {
            if (!Clauses[i].Equals(other.Clauses[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Clauses.Count);
        foreach (var clause in Clauses)
        {
            hash.Add(clause);
        }

        return hash.ToHashCode();
    }
}

/// <summary>Logical disjunction (<c>OR</c>) of two or more <see cref="LiveWhereNode"/> clauses.</summary>
/// <param name="Clauses">The disjuncts.</param>
public sealed record LiveWhereOr(IReadOnlyList<LiveWhereNode> Clauses) : LiveWhereNode
{
    /// <inheritdoc />
    public bool Equals(LiveWhereOr? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null || Clauses.Count != other.Clauses.Count)
        {
            return false;
        }

        for (var i = 0; i < Clauses.Count; i++)
        {
            if (!Clauses[i].Equals(other.Clauses[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Clauses.Count);
        foreach (var clause in Clauses)
        {
            hash.Add(clause);
        }

        return hash.ToHashCode();
    }
}

/// <summary>Logical negation (<c>NOT</c>) of <paramref name="Operand"/>.</summary>
/// <param name="Operand">The negated node.</param>
public sealed record LiveWhereNot(LiveWhereNode Operand) : LiveWhereNode;

/// <summary>A constant boolean node (used when a predicate folds statically to <see langword="false"/> or <see langword="true"/>).</summary>
/// <param name="Value">The boolean constant.</param>
public sealed record LiveWhereConstant(bool Value) : LiveWhereNode;

internal interface ILiveWhereCustomNode
{
    object PayloadObject { get; }
}

/// <summary>
/// A pure-data, connector-extensible filter clause carrying a value-equatable <typeparamref name="TPayload"/> evaluated by a
/// server-backed <see cref="LiveSyncMode.OnDemand"/> <see cref="ILiveSubsetLoader{TRow, TKey}"/> whose
/// <see cref="ILiveSubsetLoader{TRow, TKey}.SupportsCustomPayload"/> returns <see langword="true"/> for <see cref="Payload"/>.
/// </summary>
/// <typeparam name="TPayload">The value-equatable connector predicate payload type.</typeparam>
/// <param name="Payload">The connector-specific predicate descriptor.</param>
public sealed record LiveWhereCustom<TPayload>(TPayload Payload) : LiveWhereNode, ILiveWhereCustomNode
    where TPayload : notnull
{
    object ILiveWhereCustomNode.PayloadObject => Payload;
}

/// <summary>
/// A normalized query subset request (filter, ordering, limit, and offset) pushed down to an <see cref="ILiveSubsetLoader{TRow, TKey}"/>
/// in <see cref="LiveSyncMode.OnDemand"/> and <see cref="LiveSyncMode.Progressive"/> modes. Compares by value so identical
/// active queries collapse into one request.
/// </summary>
public sealed record LiveSubset
{
    /// <summary>The unconditional subset (no <c>Where</c>, no <c>OrderBy</c>, no <c>Limit</c>, no <c>Offset</c>).</summary>
    public static LiveSubset All { get; } = new();

    /// <summary>Creates a normalized subset specification.</summary>
    public LiveSubset(
        LiveWhereNode? where = null,
        IReadOnlyList<LiveOrderClause>? orderBy = null,
        int? limit = null,
        int? offset = null)
    {
        if (limit is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "Subset limit must be positive.");
        }

        if (offset is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Subset offset cannot be negative.");
        }

        Where = where is LiveWhereConstant { Value: true } ? null : where;
        OrderBy = orderBy is { Count: > 0 } ? [.. orderBy] : [];
        Limit = limit;
        Offset = offset is > 0 ? offset : null;
    }

    /// <summary>The normalized filter predicate, or <see langword="null"/> when unfiltered.</summary>
    public LiveWhereNode? Where { get; }

    /// <summary>The ordering clauses, or empty when unordered.</summary>
    public IReadOnlyList<LiveOrderClause> OrderBy { get; }

    /// <summary>The maximum number of rows requested, or <see langword="null"/> when unlimited.</summary>
    public int? Limit { get; }

    /// <summary>The number of rows to skip, or <see langword="null"/> when zero.</summary>
    public int? Offset { get; }

    /// <summary>True when this subset requests all rows without filtering or slicing.</summary>
    public bool IsUnconditional => Where is null && Limit is null && Offset is null;

    /// <inheritdoc />
    public bool Equals(LiveSubset? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null
            || !Equals(Where, other.Where)
            || Limit != other.Limit
            || Offset != other.Offset
            || OrderBy.Count != other.OrderBy.Count)
        {
            return false;
        }

        for (var i = 0; i < OrderBy.Count; i++)
        {
            if (!OrderBy[i].Equals(other.OrderBy[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Where);
        hash.Add(Limit);
        hash.Add(Offset);
        hash.Add(OrderBy.Count);
        foreach (var clause in OrderBy)
        {
            hash.Add(clause);
        }

        return hash.ToHashCode();
    }

    /// <inheritdoc />
    public override string ToString()
    {
        var parts = new List<string>(4);
        if (Where is not null)
        {
            parts.Add($"Where={Where}");
        }

        if (OrderBy.Count > 0)
        {
            parts.Add($"OrderBy=[{string.Join(", ", OrderBy.Select(o => o.Direction == LiveSortDirection.Descending ? o.Column + " DESC" : o.Column))}]");
        }

        if (Limit is { } l)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"Limit={l}"));
        }

        if (Offset is { } o)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"Offset={o}"));
        }

        return parts.Count == 0 ? "LiveSubset(*)" : $"LiveSubset({string.Join(", ", parts)})";
    }
}

/// <summary>
/// Optional capability implemented by an <see cref="ILiveSync{TRow, TKey}"/> that supports loading query subsets on demand
/// (<see cref="LiveSyncMode.OnDemand"/>) or progressively (<see cref="LiveSyncMode.Progressive"/>).
/// </summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <typeparam name="TKey">The row key type.</typeparam>
public interface ILiveSubsetLoader<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>
    /// Acquires a subscription to <paramref name="subset"/>, delivering its initial snapshot (and any subsequent refreshes
    /// of that subset, such as periodic polls, post-rotation reloads, or live membership updates for server-only
    /// <see cref="LiveWhereCustom{TPayload}"/> clauses whose <see cref="EvaluateCustomPayload"/> returns <see langword="null"/>)
    /// to <paramref name="onSnapshot"/>, or reporting a load error to <paramref name="onError"/>. Disposing the returned
    /// handle releases one reference to the subset.
    /// </summary>
    IDisposable SubscribeSubset(
        LiveSubset subset,
        Action<IReadOnlyList<TRow>> onSnapshot,
        Action<Exception> onError);

    /// <summary>
    /// Returns <see langword="true"/> when this <see cref="LiveSyncMode.OnDemand"/> subset loader natively evaluates
    /// <see cref="LiveWhereCustom{TPayload}"/> clauses carrying <paramref name="payload"/> on the server before applying
    /// <c>Limit</c>/<c>Offset</c>. Must agree with <see cref="ILiveSourceFactory{TRow, TKey}.SupportsCustomPayload"/>.
    /// When <see cref="EvaluateCustomPayload"/> returns <see langword="null"/> for a supported payload, the loader must
    /// re-deliver <c>onSnapshot</c> whenever live changes affect the custom subset's membership. Defaults to <see langword="false"/>.
    /// </summary>
    bool SupportsCustomPayload(object payload) => false;

    /// <summary>
    /// Optionally evaluates a supported <see cref="LiveWhereCustom{TPayload}"/> <paramref name="payload"/> against a single
    /// <paramref name="row"/> in memory so incremental <see cref="ILiveSync{TRow, TKey}.Batches"/> upserts and pending
    /// optimistic mutations can update custom subset membership without waiting for a full subset snapshot reload. Return
    /// <see langword="null"/> (the default) when <paramref name="payload"/> depends on server-only relational state (such as
    /// multi-hop SQL/GraphQL joins) and membership updates are delivered by re-invoking <c>onSnapshot</c>.
    /// </summary>
    bool? EvaluateCustomPayload(object payload, TRow row) => null;
}

internal interface IColumnAwareSubsetLoader<TRow>
    where TRow : notnull
{
    void SetColumnResolver(LiveColumnResolver<TRow> resolver);
}

/// <summary>
/// Internal capability allowing a subset loader to expose pre-snapshot direct-write rows to late-joining queries while
/// a subset's initial fetch is still in flight, without prematurely marking the subset as synced.
/// </summary>
internal interface IPreSyncSubsetLoader<TRow>
    where TRow : notnull
{
    IReadOnlyList<TRow>? TryGetPreSyncRows(LiveSubset subset);
}
