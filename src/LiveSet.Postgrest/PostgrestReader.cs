using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LiveSet.Postgrest;

/// <summary>A row and when the page that held it was asked for and answered.</summary>
internal readonly record struct PostgrestRead<TRow>(TRow Row, long Start, long End);

/// <summary>
/// Reads a table completely, however few rows the server returns per request. A server may cap every response
/// (<c>db-max-rows</c>, 1000 on Supabase) without saying so, so a short page proves nothing. A read ends with a page that holds as many rows as the
/// server counted, or an empty one.
/// </summary>
internal sealed class PostgrestReader<TRow, TKey>(PostgrestClient rest, PostgrestTable<TRow, TKey> table)
    where TRow : notnull
    where TKey : notnull
{
    // Exact up to the server's cap. Above it, an estimate that may be too low, but never as low as the cap: so a count that
    // a single page reaches is exact. Reads that start at a later row can't use it, and are refused if they start beyond it.
    private const string CountRows = "count=estimated";

    private const int KeysPerRead = 30;

    public Task<List<PostgrestRead<TRow>>> ReadAllAsync(string? token, CancellationToken cancellationToken) =>
        ReadMatchesAsync(null, token, cancellationToken);

    public Task<List<PostgrestRead<TRow>>> ReadKeysAsync(IReadOnlyList<string[]> keys, string? token, CancellationToken cancellationToken) =>
        ReadMatchesAsync(PostgrestFilter.Keys(table.Contract.KeyColumns, keys), token, cancellationToken);

    /// <param name="hasEvents">Asked after a read in parts: whether the caller heard of every row that changed meanwhile, or will read again.</param>
    public async Task<IReadOnlyList<PostgrestRead<TRow>>> ReadSubsetAsync(
        LiveSubset subset, LiveColumnResolver<TRow> columns, Func<bool> hasEvents, string? token, CancellationToken cancellationToken)
    {
        var parts = PostgrestFilter.Split(subset.Where, table.Contract.RowInfo);
        var isSliced = subset.Limit is not null || subset.Offset is not null;
        if (isSliced && parts.Count == 1 && PostgrestFilter.Render(subset.Where, table.Contract.RowInfo) is { IsExact: true } filter)
        {
            return await ReadSliceAsync(subset, filter.Text, token, cancellationToken).ConfigureAwait(false);
        }

        var rows = await ReadPartsAsync(parts, subset.Where!, columns, hasEvents, token, cancellationToken).ConfigureAwait(false);
        if (!isSliced || rows.Count == 0)
        {
            return rows;
        }

        // The server would cut the page from too many rows, or only from a part of them. Cut it here.
        var keySelector = table.KeySelector;
        var byKey = Comparer<TRow>.Create((a, b) => Comparer<TKey>.Default.Compare(keySelector(a), keySelector(b)));
        var start = rows.Min(static r => r.Start);
        var end = rows.Max(static r => r.End);
        return [.. LiveSubsetEvaluator.Evaluate(rows.Select(static r => r.Row), subset, columns, byKey).Select(row => new PostgrestRead<TRow>(row, start, end))];
    }

    private async Task<List<PostgrestRead<TRow>>> ReadPartsAsync(
        IReadOnlyList<LiveWhereNode?> parts, LiveWhereNode where, LiveColumnResolver<TRow> columns, Func<bool> hasEvents, string? token, CancellationToken cancellationToken)
    {
        if (parts.Count == 1)
        {
            return await ReadMatchesAsync(PostgrestFilter.Render(parts[0], table.Contract.RowInfo).Text, token, cancellationToken).ConfigureAwait(false);
        }

        // A row can move from a part still to come into one already read, and be in neither answer. Without events to tell,
        // read once more, and look up by key what only the first pass saw. A key can't move, but one column of several can.
        var rows = await ReadPassAsync(parts, token, cancellationToken).ConfigureAwait(false);
        if (!AreSplitByKey(parts) && !hasEvents())
        {
            var first = rows;
            rows = await ReadPassAsync(parts, token, cancellationToken).ConfigureAwait(false);
            foreach (var keys in first.Keys.Where(key => !rows.ContainsKey(key)).ToList().Chunk(KeysPerRead))
            {
                foreach (var read in await ReadKeysAsync([.. keys.Select(table.Contract.FormatKey)], token, cancellationToken).ConfigureAwait(false))
                {
                    if (LiveSubsetEvaluator.EvaluateNode(read.Row, where, columns))
                    {
                        rows[table.KeySelector(read.Row)] = read;
                    }
                }
            }
        }

        return [.. rows.Values];
    }

    private async Task<Dictionary<TKey, PostgrestRead<TRow>>> ReadPassAsync(
        IReadOnlyList<LiveWhereNode?> parts, string? token, CancellationToken cancellationToken)
    {
        // A row that moves the other way is in two answers. The later one is the newer row.
        var rows = new Dictionary<TKey, PostgrestRead<TRow>>();
        foreach (var part in parts)
        {
            var filter = PostgrestFilter.Render(part, table.Contract.RowInfo).Text;
            foreach (var read in await ReadMatchesAsync(filter, token, cancellationToken).ConfigureAwait(false))
            {
                rows[table.KeySelector(read.Row)] = read;
            }
        }

        return rows;
    }

    /// <summary>Whether the parts differ only in their keys.</summary>
    private bool AreSplitByKey(IReadOnlyList<LiveWhereNode?> parts)
    {
        var first = ((LiveWhereAnd)parts[0]!).Clauses;
        return parts.All(part => ((LiveWhereAnd)part!).Clauses.Zip(first).All(pair =>
            ReferenceEquals(pair.First, pair.Second) || pair.First is LiveWhereIn list && table.Contract.KeyColumns is [var key] && list.Column == key));
    }

    /// <summary>
    /// Every match, in key order. Each page starts after the last key of the one before, so rows that come and go
    /// meanwhile don't shift the pages.
    /// </summary>
    private async Task<List<PostgrestRead<TRow>>> ReadMatchesAsync(string? filter, string? token, CancellationToken cancellationToken)
    {
        var rows = new List<PostgrestRead<TRow>>();
        var columns = table.Contract.KeyColumns;
        var order = PostgrestFilter.Order([], columns);
        string[]? last = null;
        while (true)
        {
            var after = last is null ? null : PostgrestFilter.After(columns, last);
            var condition = (filter, after) switch
            {
                (null, null) => null,
                (null, _) => after,
                (_, null) => filter,
                _ => $"{filter},{after}",
            };
            var (count, total, lastKey) = await ReadPageAsync(rows, condition, order, table.PageSize, 0, token, cancellationToken).ConfigureAwait(false);
            if (count == 0 || total <= count)
            {
                return rows;
            }

            last = lastKey;
        }
    }

    private async Task<List<PostgrestRead<TRow>>> ReadSliceAsync(LiveSubset subset, string? filter, string? token, CancellationToken cancellationToken)
    {
        var rows = new List<PostgrestRead<TRow>>();
        var order = PostgrestFilter.Order(subset.OrderBy, table.Contract.KeyColumns);
        var offset = subset.Offset ?? 0;
        while (true)
        {
            var limit = Math.Min(table.PageSize, (subset.Limit ?? int.MaxValue) - rows.Count);
            var position = offset + rows.Count;
            var (count, total, _) = await ReadPageAsync(rows, filter, order, limit, position, token, cancellationToken).ConfigureAwait(false);
            if (count == 0 || total <= count || rows.Count >= subset.Limit)
            {
                return rows;
            }
        }
    }

    private async Task<(int Count, long? Total, string[]? LastKey)> ReadPageAsync(
        List<PostgrestRead<TRow>> rows, string? condition, string order, int limit, int offset, string? token, CancellationToken cancellationToken)
    {
        var query = new StringBuilder("select=*");
        if (condition is not null)
        {
            query.Append("&and=").Append(Uri.EscapeDataString($"({condition})"));
        }

        query.Append("&order=").Append(Uri.EscapeDataString(order));
        query.Append(CultureInfo.InvariantCulture, $"&limit={limit}");
        if (offset > 0)
        {
            query.Append(CultureInfo.InvariantCulture, $"&offset={offset}");
        }

        var start = PostgrestClock.Next();
        using var response = await rest.SendAsync(
            HttpMethod.Get, Uri.EscapeDataString(table.Name), query.ToString(), table.Schema, token, offset == 0 ? CountRows : null, null, cancellationToken).ConfigureAwait(false);
        var end = PostgrestClock.Next();
        if (response.Rows is not { RootElement: { ValueKind: JsonValueKind.Array } page } || page.GetArrayLength() == 0)
        {
            return (0, response.Total, null);
        }

        foreach (var row in page.EnumerateArray())
        {
            rows.Add(new PostgrestRead<TRow>(table.Contract.ReadRow(row), start, end));
        }

        var count = page.GetArrayLength();
        return (count, response.Total, table.Contract.KeyText(page[count - 1]));
    }
}
