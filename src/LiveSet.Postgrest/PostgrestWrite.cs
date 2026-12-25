using System.Text.Json;

namespace LiveSet.Postgrest;

/// <summary>One request that changes rows and asks for them back.</summary>
internal sealed record PostgrestWrite<TKey>(HttpMethod Method, string Query, string Prefer, byte[]? Body, TKey[] Keys);

/// <summary>What a batch comes down to: at most one of the four is set, because one request can't mix them.</summary>
internal sealed record PostgrestBatch<TRow, TKey>(
    IReadOnlyList<TRow> Inserts, IReadOnlyList<PostgrestUpsert<TRow>> Upserts, TKey[] Deletes, TKey[] Updates, Dictionary<string, JsonElement> Changes)
{
    public bool IsEmpty => Inserts.Count + Upserts.Count + Deletes.Length + Updates.Length == 0;
}

/// <summary>A row to insert or update.</summary>
/// <param name="Row">The row.</param>
/// <param name="Original">The row it replaces, if the table had it.</param>
internal readonly record struct PostgrestUpsert<TRow>(TRow Row, TRow? Original);

/// <summary>Writes changes as PostgREST requests.</summary>
internal static class PostgrestWrites
{
    private const string ReturnRows = "return=representation";

    /// <summary>PostgREST takes the keys in the URL, and proxies in front of it refuse long ones.</summary>
    private const int MaxFilterCharacters = 12_000;

    public static PostgrestWrite<TKey> Insert<TRow, TKey>(PostgrestTable<TRow, TKey> table, IReadOnlyList<TRow> rows)
        where TRow : notnull
        where TKey : notnull
    {
        var bodies = rows.Select(table.Contract.InsertColumns).ToList();
        TKey[] keys = [.. rows.Select(table.KeySelector)];
        if (bodies.Count == 1)
        {
            return new(HttpMethod.Post, "select=*", ReturnRows, PostgrestRowContract<TRow, TKey>.Write(bodies[0]), keys);
        }

        // Rows may leave out different columns (ignored nulls), and each should then get its default.
        var columns = bodies.SelectMany(static b => b.Keys).Distinct(StringComparer.Ordinal).Select(PostgrestFilter.Quote);
        return new(
            HttpMethod.Post,
            "select=*&columns=" + Uri.EscapeDataString(string.Join(',', columns)),
            ReturnRows + ",missing=default",
            PostgrestRowContract<TRow, TKey>.Write(bodies),
            keys);
    }

    /// <exception cref="NotSupportedException">One request can't upsert the rows.</exception>
    public static PostgrestWrite<TKey> Upsert<TRow, TKey>(PostgrestTable<TRow, TKey> table, IReadOnlyList<PostgrestUpsert<TRow>> rows)
        where TRow : notnull
        where TKey : notnull
    {
        if (!table.Contract.WritesKey)
        {
            throw new NotSupportedException(
                $"{typeof(TRow).Name} can't be upserted: its key is read-only, so the database would add a new row each time.");
        }

        var bodies = rows.Select(r => table.Contract.UpsertColumns(r.Row, r.Original)).ToList();
        if (bodies.Exists(b => b.Count != bodies[0].Count || !b.Keys.All(bodies[0].ContainsKey)))
        {
            // One request writes the same columns of every row, which would reset those a row leaves out.
            throw new NotSupportedException(
                $"These {typeof(TRow).Name} rows can't be upserted together: some leave out columns that others have, because the JSON contract ignores " +
                "null or default values. Let the contract write them, or save the rows one by one.");
        }

        return new(
            HttpMethod.Post,
            "select=*&on_conflict=" + Uri.EscapeDataString(string.Join(',', table.Contract.KeyColumns.Select(PostgrestFilter.Quote))),
            ReturnRows + ",resolution=merge-duplicates",
            bodies.Count == 1 ? PostgrestRowContract<TRow, TKey>.Write(bodies[0]) : PostgrestRowContract<TRow, TKey>.Write(bodies),
            [.. rows.Select(r => table.KeySelector(r.Row))]);
    }

    public static PostgrestWrite<TKey> Update<TRow, TKey>(PostgrestTable<TRow, TKey> table, TKey[] keys, Dictionary<string, JsonElement> changes)
        where TRow : notnull
        where TKey : notnull =>
        new(HttpMethod.Patch, "select=*&" + KeyFilter(table, keys), ReturnRows, PostgrestRowContract<TRow, TKey>.Write(changes), keys);

    public static PostgrestWrite<TKey> Delete<TRow, TKey>(PostgrestTable<TRow, TKey> table, TKey[] keys)
        where TRow : notnull
        where TKey : notnull =>
        new(HttpMethod.Delete, "select=*&" + KeyFilter(table, keys), ReturnRows, null, keys);

    /// <summary>
    /// Reduces a batch to what one request can carry, which makes it one transaction in the database.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="mutations">The batch.</param>
    /// <param name="rpc">The service that calls a Postgres function, for the error message.</param>
    /// <exception cref="NotSupportedException">It takes more than one request.</exception>
    public static PostgrestBatch<TRow, TKey> Plan<TRow, TKey>(PostgrestTable<TRow, TKey> table, IReadOnlyList<TableMutation<TRow, TKey>> mutations, string rpc)
        where TRow : notnull
        where TKey : notnull
    {
        var inserts = new List<TRow>();
        var upserts = new List<PostgrestUpsert<TRow>>();
        var deletes = new List<TKey>();
        var updates = new List<(TKey Key, Dictionary<string, JsonElement> Changes)>();
        foreach (var steps in mutations.GroupBy(static m => m.Key))
        {
            var first = steps.First();
            var last = steps.Last();
            switch (first.Kind, last.Kind)
            {
                case (LiveMutationKind.Insert, LiveMutationKind.Delete):
                    break;
                case (LiveMutationKind.Insert, _):
                    inserts.Add(last.Row);
                    break;
                case (_, LiveMutationKind.Delete):
                    deletes.Add(first.Key);
                    break;
                case var _ when steps.Any(static m => m.Kind == LiveMutationKind.Upsert):
                    upserts.Add(new(last.Row, first.Original));
                    break;
                default:
                    var changes = table.Contract.ChangedColumns(first.Original!, last.Row);
                    if (changes.Count > 0)
                    {
                        updates.Add((first.Key, changes));
                    }

                    break;
            }
        }

        var kinds = (inserts.Count > 0 ? 1 : 0) + (upserts.Count > 0 ? 1 : 0) + (deletes.Count > 0 ? 1 : 0) + (updates.Count > 0 ? 1 : 0);
        if (kinds > 1 || updates.Exists(u => !AreEqual(u.Changes, updates[0].Changes)))
        {
            throw new NotSupportedException(
                $"This batch on {typeof(TRow).Name} can't be saved as one transaction: PostgREST can insert many rows, upsert many rows, delete many rows, or make " +
                $"the same change to many rows, but not mix them in one request. Write a Postgres function and call it from OnBatch with {rpc}, or save the changes one by one.");
        }

        return new(inserts, upserts, [.. deletes], [.. updates.Select(static u => u.Key)], updates.Count > 0 ? updates[0].Changes : []);
    }

    /// <summary>Sends a write and returns the rows the server answered with.</summary>
    public static async Task<List<TRow>> SendAsync<TRow, TKey>(
        PostgrestClient rest, PostgrestTable<TRow, TKey> table, PostgrestWrite<TKey> write, string? token, CancellationToken cancellationToken)
        where TRow : notnull
        where TKey : notnull
    {
        using var response = await rest.SendAsync(
            write.Method, Uri.EscapeDataString(table.Name), write.Query, table.Schema, token, write.Prefer, write.Body, cancellationToken).ConfigureAwait(false);
        return response.Rows is { RootElement: { ValueKind: JsonValueKind.Array } rows }
            ? [.. rows.EnumerateArray().Select(table.Contract.ReadRow)]
            : [];
    }

    public static string NotUpdated<TRow>(int updated, int count) => count == 1
        ? $"The update of {typeof(TRow).Name} changed nothing: the row no longer exists, or a row level security policy keeps it from this user."
        : $"The update of {typeof(TRow).Name} changed {updated} of {count} rows: the others no longer exist, or a row level security policy keeps them from this user. The changed rows stay changed.";

    public static string NotDeleted<TRow>() =>
        $"The delete of {typeof(TRow).Name} left the row in place: a row level security policy keeps this user from deleting it.";

    private static string KeyFilter<TRow, TKey>(PostgrestTable<TRow, TKey> table, TKey[] keys)
        where TRow : notnull
        where TKey : notnull
    {
        var filter = "and=" + Uri.EscapeDataString($"({PostgrestFilter.Keys(table.Contract.KeyColumns, [.. keys.Select(table.Contract.FormatKey)])})");
        return filter.Length <= MaxFilterCharacters
            ? filter
            : throw new NotSupportedException(
                $"{keys.Length} rows are too many for one PostgREST request, which has to name them all in its URL. Save fewer at a time, or call a Postgres function from OnBatch.");
    }

    private static bool AreEqual(Dictionary<string, JsonElement> a, Dictionary<string, JsonElement> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && JsonElement.DeepEquals(pair.Value, value));
}
