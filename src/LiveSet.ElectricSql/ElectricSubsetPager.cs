using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ElectricSql;

namespace LiveSet.ElectricSql;

/// <summary>
/// Splits a subset snapshot that has no limit, or a limit above the page size, into bounded requests. Pages follow a
/// total order: the subset's own order when it is sliced (limit or offset), otherwise just the key column, always
/// ending with the key so ties break deterministically. Each page after the first continues strictly after the last row
/// of the previous one (keyset pagination), so rows inserted or deleted between pages never shift a page boundary.
/// </summary>
internal sealed class ElectricSubsetPager
{
    private readonly SubsetParams _base;
    private readonly IReadOnlyList<SubsetOrderBy> _order;
    private readonly int _pageSize;
    private int? _remaining;
    private int _requested;

    private ElectricSubsetPager(SubsetParams baseParams, IReadOnlyList<SubsetOrderBy> order, int pageSize, int? remaining)
    {
        _base = baseParams;
        _order = order;
        _pageSize = pageSize;
        _remaining = remaining;
    }

    /// <summary>The first page's request.</summary>
    public SubsetParams First { get; private set; } = null!;

    /// <summary>
    /// A pager for <paramref name="subset"/>, or <see langword="null"/> when it should go as one request: paging is off,
    /// its limit already fits in a page, or there is no key column (or only a raw SQL filter) to continue from.
    /// </summary>
    public static ElectricSubsetPager? TryCreate(SubsetParams subset, string? keyColumn, int? pageSize)
    {
        ArgumentNullException.ThrowIfNull(subset);
        if (pageSize is not { } size || subset.Limit is { } limit && limit <= size)
        {
            return null;
        }

        if (keyColumn is null || subset.Where is not null || subset.OrderBy is not null)
        {
            return null;
        }

        var sliced = subset.Limit is not null || subset.Offset is > 0;
        List<SubsetOrderBy> order;
        if (sliced)
        {
            if (subset.OrderByExpr is not { Count: > 0 } requested)
            {
                return null;
            }

            order = [.. requested];
            if (!order.Any(o => string.Equals(o.Column, keyColumn, StringComparison.Ordinal)))
            {
                order.Add(new SubsetOrderBy(keyColumn, SortDirection.Ascending, NullsOrder.First));
            }
        }
        else
        {
            // Unsliced: the result is a set, so page by key alone.
            order = [new SubsetOrderBy(keyColumn, SortDirection.Ascending, NullsOrder.First)];
        }

        var pager = new ElectricSubsetPager(subset, order, size, subset.Limit);
        pager.First = pager.Request(continuation: null, offset: sliced ? subset.Offset : null);
        return pager;
    }

    /// <summary>
    /// Given the rows of the page just fetched (in order), returns the next page's request, or <see langword="false"/>
    /// when this was the last page.
    /// </summary>
    /// <exception cref="InvalidOperationException">A row lacks a value for an order column, so paging can't continue.</exception>
    public bool TryNext(IReadOnlyList<ChangeMessage> page, out SubsetParams next)
    {
        ArgumentNullException.ThrowIfNull(page);
        next = null!;
        if (page.Count < _requested)
        {
            return false;
        }

        if (_remaining is { } remaining)
        {
            _remaining = remaining - page.Count;
            if (_remaining <= 0)
            {
                return false;
            }
        }

        var last = page[^1].Value;
        var values = new string?[_order.Count];
        for (var i = 0; i < _order.Count; i++)
        {
            if (!last.TryGetPropertyValue(_order[i].Column, out var node))
            {
                throw new InvalidOperationException(
                    $"Can't page the subset: snapshot rows have no '{_order[i].Column}' column to continue from.");
            }

            values[i] = Text(node);
        }

        var parameters = new List<string>(_base.Params ?? []);
        var after = After(values, parameters);
        if (after is null)
        {
            // Nothing can sort after the last row (it ended on nulls that sort last).
            return false;
        }

        var continuation = (After: after, Params: parameters);
        next = Request(continuation, offset: null);
        return true;
    }

    private SubsetParams Request((SubsetExpression After, List<string> Params)? continuation, int? offset)
    {
        _requested = _remaining is { } remaining ? Math.Min(_pageSize, remaining) : _pageSize;
        var where = _base.WhereExpr;
        IReadOnlyList<string>? parameters = _base.Params;
        if (continuation is { } c)
        {
            where = where is null ? c.After : SubsetExpression.And(where, c.After);
            parameters = c.Params;
        }

        return _base with
        {
            WhereExpr = where,
            Params = parameters,
            OrderByExpr = _order,
            Limit = _requested,
            Offset = offset,
        };
    }

    /// <summary>
    /// The predicate "sorts strictly after <paramref name="values"/>" for the page order: for each order column, the
    /// earlier columns equal and this one after, honouring direction and where nulls sort.
    /// </summary>
    private SubsetExpression? After(string?[] values, List<string> parameters)
    {
        var disjuncts = new List<SubsetExpression>();
        var equalSoFar = new List<SubsetExpression>();
        for (var i = 0; i < _order.Count; i++)
        {
            var clause = _order[i];
            var column = SubsetExpression.Column(clause.Column);
            var value = values[i];
            if (StrictlyAfter(clause, column, value, parameters) is { } strictly)
            {
                disjuncts.Add(equalSoFar.Count == 0 ? strictly : SubsetExpression.And([.. equalSoFar, strictly]));
            }

            if (i == _order.Count - 1)
            {
                // Nothing follows the last column, so it needs no equality term (an unused parameter can't be typed).
                break;
            }

            equalSoFar.Add(value is null
                ? SubsetExpression.Function("isNull", column)
                : SubsetExpression.Eq(column, Param(parameters, value)));
        }

        return disjuncts.Count switch
        {
            0 => null,
            1 => disjuncts[0],
            _ => SubsetExpression.Or([.. disjuncts]),
        };
    }

    private static SubsetExpression? StrictlyAfter(SubsetOrderBy clause, SubsetExpression column, string? value, List<string> parameters)
    {
        var descending = clause.Direction == SortDirection.Descending;

        // Postgres defaults: ASC sorts nulls last, DESC sorts them first.
        var nullsFirst = (clause.Nulls ?? (descending ? NullsOrder.First : NullsOrder.Last)) == NullsOrder.First;
        if (value is null)
        {
            // After a null come the non-null values when nulls sort first; when they sort last, nothing does.
            return nullsFirst ? SubsetExpression.Function("not", SubsetExpression.Function("isNull", column)) : null;
        }

        var beyond = SubsetExpression.Function(descending ? "lt" : "gt", column, Param(parameters, value));
        return nullsFirst ? beyond : SubsetExpression.Or(beyond, SubsetExpression.Function("isNull", column));
    }

    private static SubsetExpression Param(List<string> parameters, string value)
    {
        parameters.Add(value);
        return SubsetExpression.Param(parameters.Count);
    }

    /// <summary>
    /// A snapshot value as text Postgres can read back as the column's type. Electric's parsers type some values
    /// (<c>timestamptz</c> as <see cref="DateTimeOffset"/>, <c>timestamp</c> as <see cref="DateTime"/>, integers, booleans),
    /// so a value of JSON kind string is not always a CLR string.
    /// </summary>
    private static string? Text(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonValue v when v.TryGetValue<string>(out var text):
                return text;
            case JsonValue v when v.TryGetValue<DateTimeOffset>(out var instant):
                return instant.ToString("o", CultureInfo.InvariantCulture);
            case JsonValue v when v.TryGetValue<DateTime>(out var local):
                return local.ToString("o", CultureInfo.InvariantCulture);
            case JsonValue v when v.GetValueKind() == JsonValueKind.Null:
                return null;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
            {
                // Another typed value that serializes as a JSON string: use its JSON text, unquoted.
                using var document = JsonDocument.Parse(v.ToJsonString());
                return document.RootElement.GetString();
            }

            case JsonValue v:
                return v.ToJsonString();
            default:
                throw new InvalidOperationException("Can't page the subset on a JSON array or object column.");
        }
    }
}
