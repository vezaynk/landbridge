namespace LiveSet.Postgrest;

/// <summary>
/// The default persistence handlers. The row the server returns becomes the synced row, and the optimistic one goes in
/// the same step. When there is no such row to show, Fetch pulls the table again after the handler.
/// </summary>
/// <param name="table">The table.</param>
/// <param name="isPublic">
/// Whether everyone shares the rows. A write returns what its user may see, which the others perhaps may not.
/// </param>
internal sealed class PostgrestHandlers<TRow, TKey>(PostgrestTable<TRow, TKey> table, bool isPublic)
    where TRow : notnull
    where TKey : notnull
{
    public async Task InsertAsync(MutationContext<TRow, TKey> context)
    {
        var rows = await InsertAsync(context.Services, context.RefreshAsync, [context.Row], context.CancellationToken).ConfigureAwait(false);
        if (rows.Count > 0 && !isPublic)
        {
            context.WriteBatch(b => b.UpsertRange(rows));
        }
    }

    public async Task UpsertAsync(MutationContext<TRow, TKey> context)
    {
        var write = PostgrestWrites.Upsert(table, [new(context.Row, context.Original)]);
        var rows = await SendAsync(context.Services, context.RefreshAsync, write, context.CancellationToken).ConfigureAwait(false);
        if (rows.Count > 0 && !isPublic)
        {
            context.WriteBatch(b => b.UpsertRange(rows));
        }
    }

    public async Task UpdateAsync(MutationContext<TRow, TKey> context)
    {
        var changes = table.Contract.ChangedColumns(context.Original!, context.Modified!);
        if (changes.Count == 0)
        {
            // Nothing to save, so nothing to read either.
            context.HasDirectSourceWrite = true;
            return;
        }

        var rows = await SendAsync(context.Services, context.RefreshAsync, PostgrestWrites.Update(table, [context.Key], changes), context.CancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            await PullAsync(context.RefreshAsync, context.CancellationToken).ConfigureAwait(false);
            throw new PostgrestException(PostgrestWrites.NotUpdated<TRow>(0, 1));
        }

        if (!isPublic)
        {
            context.WriteBatch(b => b.UpsertRange(rows));
        }
    }

    public async Task DeleteAsync(MutationContext<TRow, TKey> context)
    {
        await DeleteAsync(context.Services, context.RefreshAsync, [context.Key], context.CancellationToken).ConfigureAwait(false);
        if (!isPublic)
        {
            context.WriteDelete(context.Key);
        }
    }

    public async Task BatchAsync(BatchMutationContext<TRow, TKey> context)
    {
        var batch = PostgrestWrites.Plan(table, context.Mutations, nameof(PostgrestRpc));
        if (batch.IsEmpty)
        {
            context.HasDirectSourceWrite = true;
            return;
        }

        var ct = context.CancellationToken;
        List<TRow> rows = [];
        if (batch.Inserts.Count > 0)
        {
            rows = await InsertAsync(context.Services, context.RefreshAsync, batch.Inserts, ct).ConfigureAwait(false);
            if (rows.Count < batch.Inserts.Count)
            {
                return;
            }
        }
        else if (batch.Upserts.Count > 0)
        {
            rows = await SendAsync(context.Services, context.RefreshAsync, PostgrestWrites.Upsert(table, batch.Upserts), ct).ConfigureAwait(false);
            if (rows.Count < batch.Upserts.Count)
            {
                return;
            }
        }
        else if (batch.Deletes.Length > 0)
        {
            await DeleteAsync(context.Services, context.RefreshAsync, batch.Deletes, ct).ConfigureAwait(false);
        }
        else
        {
            rows = await SendAsync(context.Services, context.RefreshAsync, PostgrestWrites.Update(table, batch.Updates, batch.Changes), ct).ConfigureAwait(false);
            if (rows.Count < batch.Updates.Length)
            {
                await PullAsync(context.RefreshAsync, ct).ConfigureAwait(false);
                throw new PostgrestException(PostgrestWrites.NotUpdated<TRow>(rows.Count, batch.Updates.Length));
            }
        }

        if (!isPublic)
        {
            context.WriteBatch(b =>
            {
                b.UpsertRange(rows);
                b.DeleteRange(batch.Deletes);
            });
        }
    }

    private Task<List<TRow>> InsertAsync(
        IServiceProvider services, Func<CancellationToken, Task> refresh, IReadOnlyList<TRow> rows, CancellationToken cancellationToken) =>
        SendAsync(services, refresh, PostgrestWrites.Insert(table, rows), cancellationToken);

    private async Task DeleteAsync(IServiceProvider services, Func<CancellationToken, Task> refresh, TKey[] keys, CancellationToken cancellationToken)
    {
        var deleted = await SendAsync(services, refresh, PostgrestWrites.Delete(table, keys), cancellationToken).ConfigureAwait(false);
        if (deleted.Count >= keys.Length)
        {
            return;
        }

        // The others were gone already, or may not be deleted.
        var server = PostgrestServer.Of(services);
        var token = await server.GetTokenAsync(services, cancellationToken).ConfigureAwait(false);
        var left = await new PostgrestReader<TRow, TKey>(server.Rest, table)
            .ReadKeysAsync([.. keys.Select(table.Contract.FormatKey)], token, cancellationToken).ConfigureAwait(false);
        if (left.Count > 0)
        {
            throw new PostgrestException(PostgrestWrites.NotDeleted<TRow>());
        }
    }

    private async Task<List<TRow>> SendAsync(
        IServiceProvider services, Func<CancellationToken, Task> refresh, PostgrestWrite<TKey> write, CancellationToken cancellationToken)
    {
        var server = PostgrestServer.Of(services);
        var token = await server.GetTokenAsync(services, cancellationToken).ConfigureAwait(false);
        try
        {
            return await PostgrestWrites.SendAsync(server.Rest, table, write, token, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not PostgrestException { IsTransient: false } && !cancellationToken.IsCancellationRequested)
        {
            // It may have been saved all the same (a lost answer), so look.
            await PullAsync(refresh, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Shows what the server has before a write is reported as failed.</summary>
    private static async Task PullAsync(Func<CancellationToken, Task> refresh, CancellationToken cancellationToken)
    {
        try
        {
            await refresh(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The failed write is what the caller has to hear about.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
