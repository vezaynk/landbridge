using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LiveSet.Supabase;

/// <summary>A row and when the page that held it was asked for and answered.</summary>
internal readonly record struct SupabaseRead<TRow>(TRow Row, long Start, long End);

/// <summary>
/// Reads a table completely, however few rows the server returns per request. Supabase caps every response (1000 rows
/// by default) without saying so, so a short page proves nothing. A read ends with a page that holds as many rows as the
/// server counted, or an empty one.
/// </summary>
internal sealed class SupabaseReader<TRow, TKey>(SupabaseSession session, SupabaseSourceSettings<TRow, TKey> settings)
    where TRow : notnull
    where TKey : notnull
{
    // Exact up to the server's cap. Above it, an estimate that may be too low, but never as low as the cap: so a count that
    // a single page reaches is exact. Reads that start at a later row can't use it, and are refused if they start beyond it.
    private const string CountRows = "count=estimated";

    public Task<List<SupabaseRead<TRow>>> ReadAllAsync(SupabaseToken token, CancellationToken cancellationToken) =>
        ReadMatchesAsync(null, token, cancellationToken);

    public Task<List<SupabaseRead<TRow>>> ReadKeysAsync(IReadOnlyList<string> keys, SupabaseToken token, CancellationToken cancellationToken) =>
        ReadMatchesAsync(
            keys.Count == 1
                ? $"{PostgrestFilter.Column(settings.Contract.KeyColumn)}.eq.{PostgrestFilter.Quote(keys[0])}"
                : PostgrestFilter.In(settings.Contract.KeyColumn, keys),
            token,
            cancellationToken);

    public async Task<IReadOnlyList<SupabaseRead<TRow>>> ReadSubsetAsync(
        LiveSubset subset, LiveColumnResolver<TRow> columns, SupabaseToken token, CancellationToken cancellationToken)
    {
        var filter = PostgrestFilter.Render(subset.Where, settings.Contract.RowInfo);
        if (subset.Limit is null && subset.Offset is null)
        {
            return await ReadMatchesAsync(filter.Text, token, cancellationToken).ConfigureAwait(false);
        }

        if (filter.IsExact)
        {
            return await ReadSliceAsync(subset, filter.Text, token, cancellationToken).ConfigureAwait(false);
        }

        // The server would cut the page from too many rows. Read them all and cut it here.
        var rows = await ReadMatchesAsync(filter.Text, token, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return rows;
        }

        var keySelector = settings.KeySelector;
        var byKey = Comparer<TRow>.Create((a, b) => Comparer<TKey>.Default.Compare(keySelector(a), keySelector(b)));
        var start = rows[0].Start;
        var end = rows[^1].End;
        return [.. LiveSubsetEvaluator.Evaluate(rows.Select(static r => r.Row), subset, columns, byKey).Select(row => new SupabaseRead<TRow>(row, start, end))];
    }

    /// <summary>
    /// Every match, in key order. Each page starts after the last key of the one before, so rows that come and go
    /// meanwhile don't shift the pages.
    /// </summary>
    private async Task<List<SupabaseRead<TRow>>> ReadMatchesAsync(string? filter, SupabaseToken token, CancellationToken cancellationToken)
    {
        var rows = new List<SupabaseRead<TRow>>();
        var key = PostgrestFilter.Column(settings.Contract.KeyColumn);
        string? last = null;
        while (true)
        {
            var after = last is null ? null : $"{key}.gt.{PostgrestFilter.Quote(last)}";
            var condition = (filter, after) switch
            {
                (null, null) => null,
                (null, _) => after,
                (_, null) => filter,
                _ => $"{filter},{after}",
            };
            var (count, total, lastKey) = await ReadPageAsync(rows, condition, key + ".asc", settings.PageSize, 0, token, cancellationToken).ConfigureAwait(false);
            if (count == 0 || total <= count)
            {
                return rows;
            }

            last = lastKey;
        }
    }

    private async Task<List<SupabaseRead<TRow>>> ReadSliceAsync(LiveSubset subset, string? filter, SupabaseToken token, CancellationToken cancellationToken)
    {
        var rows = new List<SupabaseRead<TRow>>();
        var order = PostgrestFilter.Order(subset.OrderBy, settings.Contract.KeyColumn);
        var offset = subset.Offset ?? 0;
        while (true)
        {
            var limit = Math.Min(settings.PageSize, (subset.Limit ?? int.MaxValue) - rows.Count);
            var position = offset + rows.Count;
            var (count, total, _) = await ReadPageAsync(rows, filter, order, limit, position, token, cancellationToken).ConfigureAwait(false);
            if (count == 0 || total <= count || rows.Count >= subset.Limit)
            {
                return rows;
            }
        }
    }

    private async Task<(int Count, long? Total, string? LastKey)> ReadPageAsync(
        List<SupabaseRead<TRow>> rows, string? condition, string order, int limit, int offset, SupabaseToken token, CancellationToken cancellationToken)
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

        var start = SupabaseClock.Next();
        using var response = await session.Rest.SendAsync(
            HttpMethod.Get, Uri.EscapeDataString(settings.Table), query.ToString(), settings.Schema, token, offset == 0 ? CountRows : null, null, cancellationToken).ConfigureAwait(false);
        var end = SupabaseClock.Next();
        if (response.Rows is not { RootElement: { ValueKind: JsonValueKind.Array } page } || page.GetArrayLength() == 0)
        {
            return (0, response.Total, null);
        }

        foreach (var row in page.EnumerateArray())
        {
            rows.Add(new SupabaseRead<TRow>(settings.Contract.ReadRow(row), start, end));
        }

        var count = page.GetArrayLength();
        return (count, response.Total, settings.Contract.KeyText(page[count - 1]));
    }
}
