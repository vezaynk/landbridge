using System.Security.Claims;
using LiveSet.Fetch;

namespace LiveSet.Postgrest;

/// <summary>
/// The default persistence handlers. The row the server returns becomes the synced row, and the optimistic one goes in
/// the same step. When there is no such row to show, Fetch pulls the table again after the handler.
/// </summary>
/// <param name="table">The table.</param>
/// <param name="isPublic">
/// Whether everyone shares the rows. A write returns what its user may see, which the others perhaps may not.
/// </param>
internal sealed class PostgrestHandlers<TRow, TKey>(PostgrestTable<TRow, TKey> table, Func<bool> isPublic)
    where TRow : notnull
    where TKey : notnull
{
    public async Task InsertAsync(MutationContext<TRow, TKey> context)
    {
        var rows = await InsertAsync(Request(context), context.RefetchAsync, [context.Row], context.CancellationToken).ConfigureAwait(false);
        if (rows.Count > 0 && !isPublic())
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

        var request = Request(context);
        var rows = await SendAsync(request, context.RefetchAsync, PostgrestWrites.Update(table, [context.Key], changes), context.CancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            await PullAsync(context.RefetchAsync, context.CancellationToken).ConfigureAwait(false);
            throw new PostgrestException(PostgrestWrites.NotUpdated<TRow>(0, 1));
        }

        if (!isPublic())
        {
            context.WriteBatch(b => b.UpsertRange(rows));
        }
    }

    public async Task DeleteAsync(MutationContext<TRow, TKey> context)
    {
        await DeleteAsync(Request(context), context.RefetchAsync, [context.Key], context.CancellationToken).ConfigureAwait(false);
        if (!isPublic())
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
        var request = new FetchRequest(context.Services, context.Context ?? ContextOf(context.User));
        List<TRow> rows = [];
        if (batch.Inserts.Count > 0)
        {
            rows = await InsertAsync(request, context.RefetchAsync, batch.Inserts, ct).ConfigureAwait(false);
            if (rows.Count < batch.Inserts.Count)
            {
                return;
            }
        }
        else if (batch.Deletes.Length > 0)
        {
            await DeleteAsync(request, context.RefetchAsync, batch.Deletes, ct).ConfigureAwait(false);
        }
        else
        {
            rows = await SendAsync(request, context.RefetchAsync, PostgrestWrites.Update(table, batch.Updates, batch.Changes), ct).ConfigureAwait(false);
            if (rows.Count < batch.Updates.Length)
            {
                await PullAsync(context.RefetchAsync, ct).ConfigureAwait(false);
                throw new PostgrestException(PostgrestWrites.NotUpdated<TRow>(rows.Count, batch.Updates.Length));
            }
        }

        if (!isPublic())
        {
            context.WriteBatch(b =>
            {
                b.UpsertRange(rows);
                b.DeleteRange(batch.Deletes);
            });
        }
    }

    private Task<List<TRow>> InsertAsync(
        FetchRequest request, Func<CancellationToken, Task> refetch, IReadOnlyList<TRow> rows, CancellationToken cancellationToken) =>
        SendAsync(request, refetch, PostgrestWrites.Insert(table, rows), cancellationToken);

    private async Task DeleteAsync(FetchRequest request, Func<CancellationToken, Task> refetch, TKey[] keys, CancellationToken cancellationToken)
    {
        var deleted = await SendAsync(request, refetch, PostgrestWrites.Delete(table, keys), cancellationToken).ConfigureAwait(false);
        if (deleted.Count >= keys.Length)
        {
            return;
        }

        // The others were gone already, or may not be deleted.
        var server = PostgrestServer.Of(request.Services);
        var token = await server.GetTokenAsync(request, cancellationToken).ConfigureAwait(false);
        var left = await new PostgrestReader<TRow, TKey>(server.Rest, table)
            .ReadKeysAsync([.. keys.Select(table.Contract.FormatKey)], token, cancellationToken).ConfigureAwait(false);
        if (left.Count > 0)
        {
            throw new PostgrestException(PostgrestWrites.NotDeleted<TRow>());
        }
    }

    private async Task<List<TRow>> SendAsync(
        FetchRequest request, Func<CancellationToken, Task> refetch, PostgrestWrite<TKey> write, CancellationToken cancellationToken)
    {
        var server = PostgrestServer.Of(request.Services);
        var token = await server.GetTokenAsync(request, cancellationToken).ConfigureAwait(false);
        try
        {
            return await PostgrestWrites.SendAsync(server.Rest, table, write, token, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not PostgrestException { IsTransient: false } && !cancellationToken.IsCancellationRequested)
        {
            // It may have been saved all the same (a lost answer), so look.
            await PullAsync(refetch, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Shows what the server has before a write is reported as failed.</summary>
    private static async Task PullAsync(Func<CancellationToken, Task> refetch, CancellationToken cancellationToken)
    {
        try
        {
            await refetch(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The failed write is what the caller has to hear about.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static FetchRequest Request(MutationContext<TRow, TKey> context) => new(context.Services, context.Context ?? ContextOf(context.User));

    private static LiveContext ContextOf(ClaimsPrincipal user) => new(user);
}
