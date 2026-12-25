using System.Text.Json;
using DynamicData.Kernel;
using LiveSet;
using LiveSet.Postgrest;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Supabase;

/// <summary>Who a handler started for, and when.</summary>
internal sealed record SupabaseWriteStart(long At, string? Subject);

/// <summary>
/// The default persistence handlers, and what makes a write's optimistic row give way to the server's row without a
/// gap: the row PostgREST returns goes into the table's synced rows, and the optimistic one is retired in the same step.
/// </summary>
internal static class SupabaseWrites
{
    // ---- handlers ---------------------------------------------------------------------------------------------------

    public static async Task InsertAsync<TRow, TKey>(MutationContext<TRow, TKey> context)
        where TRow : notnull
        where TKey : notnull
    {
        var target = Target<TRow, TKey>(context.Fence);
        var sent = await SendInsertAsync(target, context.Services, [context.Row], context.CancellationToken).ConfigureAwait(false);
        await HandOverAsync(context, target, sent).ConfigureAwait(false);
    }

    public static async Task UpsertAsync<TRow, TKey>(MutationContext<TRow, TKey> context)
        where TRow : notnull
        where TKey : notnull
    {
        var target = Target<TRow, TKey>(context.Fence);
        var sent = await SendUpsertAsync(target, context.Services, [new(context.Row, context.Original)], context.CancellationToken).ConfigureAwait(false);
        await HandOverAsync(context, target, sent).ConfigureAwait(false);
    }

    public static async Task UpdateAsync<TRow, TKey>(MutationContext<TRow, TKey> context)
        where TRow : notnull
        where TKey : notnull
    {
        var target = Target<TRow, TKey>(context.Fence);
        var changes = target.Table.Contract.ChangedColumns(context.Original!, context.Modified!);
        if (changes.Count == 0)
        {
            return;
        }

        var sent = await SendUpdateAsync(target, context.Services, [context.Key], changes, context.CancellationToken).ConfigureAwait(false);
        await HandOverAsync(context, target, sent).ConfigureAwait(false);
    }

    public static async Task DeleteAsync<TRow, TKey>(MutationContext<TRow, TKey> context)
        where TRow : notnull
        where TKey : notnull
    {
        var target = Target<TRow, TKey>(context.Fence);
        var sent = await SendDeleteAsync(target, context.Services, [context.Key], context.CancellationToken).ConfigureAwait(false);
        await HandOverAsync(context, target, sent).ConfigureAwait(false);
        ThrowIfStillThere(target, [context.Key]);
    }

    /// <summary>
    /// Saves a batch when one request can carry it, which makes it one transaction in the database. Anything else is
    /// refused before the first request.
    /// </summary>
    public static async Task BatchAsync<TRow, TKey>(BatchMutationContext<TRow, TKey> context)
        where TRow : notnull
        where TKey : notnull
    {
        var target = Target<TRow, TKey>(context.Fence);
        var batch = PostgrestWrites.Plan(target.Table, context.Mutations, nameof(SupabaseRpc));
        if (batch.IsEmpty)
        {
            return;
        }

        var ct = context.CancellationToken;
        var sent = batch.Inserts.Count > 0 ? await SendInsertAsync(target, context.Services, batch.Inserts, ct).ConfigureAwait(false)
            : batch.Upserts.Count > 0 ? await SendUpsertAsync(target, context.Services, batch.Upserts, ct).ConfigureAwait(false)
            : batch.Deletes.Length > 0 ? await SendDeleteAsync(target, context.Services, batch.Deletes, ct).ConfigureAwait(false)
            : await SendUpdateAsync(target, context.Services, batch.Updates, batch.Changes, ct).ConfigureAwait(false);
        await HandOverAsync(context, target, sent).ConfigureAwait(false);
        ThrowIfStillThere(target, batch.Deletes);
    }

    /// <summary>
    /// Runs the app's own handler, and then reads the row again unless the handler passed on the server's row: the
    /// optimistic row stays until the saved one is there.
    /// </summary>
    public static Func<MutationContext<TRow, TKey>, Task> Wrap<TRow, TKey>(Func<MutationContext<TRow, TKey>, Task> handler)
        where TRow : notnull
        where TKey : notnull => async context =>
    {
        var target = Target<TRow, TKey>(context.Fence);
        var start = (SupabaseWriteStart)context.WriteOrigin!;
        using var writing = target.BeginWrite([context.Key]);
        await (handler(context) ?? Task.CompletedTask).ConfigureAwait(false);
        if (!context.HasDirectSourceWrite)
        {
            await HandOverAsync(context, target, Sent<TRow, TKey>.Unread(start.Subject, writing, [Accepted(context.Kind, context.Key, context.Kind == LiveMutationKind.Delete ? default : context.Row)])).ConfigureAwait(false);
        }
    };

    /// <inheritdoc cref="Wrap{TRow, TKey}(Func{MutationContext{TRow, TKey}, Task})"/>
    public static Func<BatchMutationContext<TRow, TKey>, Task> Wrap<TRow, TKey>(Func<BatchMutationContext<TRow, TKey>, Task> handler)
        where TRow : notnull
        where TKey : notnull => async context =>
    {
        var target = Target<TRow, TKey>(context.Fence);
        var start = (SupabaseWriteStart)context.WriteOrigin!;
        var last = context.Mutations.GroupBy(static m => m.Key).Select(static g => g.Last()).ToList();
        using var writing = target.BeginWrite([.. last.Select(static m => m.Key)]);
        await (handler(context) ?? Task.CompletedTask).ConfigureAwait(false);
        if (!context.HasDirectSourceWrite)
        {
            await HandOverAsync(context, target, Sent<TRow, TKey>.Unread(
                start.Subject, writing, [.. last.Select(static m => Accepted(m.Kind, m.Key, m.Kind == LiveMutationKind.Delete ? default : m.Row))])).ConfigureAwait(false);
        }
    };

    // ---- requests ---------------------------------------------------------------------------------------------------

    /// <summary>A write the server accepted.</summary>
    /// <param name="Writes">The rows it returned, or what was asked for if it returned nothing to go by.</param>
    /// <param name="IsRead">Whether <paramref name="Writes"/> are the server's rows.</param>
    /// <param name="Subject">Who made it.</param>
    /// <param name="Start">When it was sent.</param>
    /// <param name="End">When it was answered.</param>
    /// <param name="Writing">Ends the hold on re-reads of its keys.</param>
    internal sealed record Sent<TRow, TKey>(
        IReadOnlyList<LiveWrite<TRow, TKey>> Writes, bool IsRead, string? Subject, long Start, long End, IDisposable? Writing)
        where TRow : notnull
        where TKey : notnull
    {
        public static Sent<TRow, TKey> Unread(string? subject, IDisposable? writing, IReadOnlyList<LiveWrite<TRow, TKey>> accepted) =>
            new(accepted, false, subject, 0, 0, writing);
    }

    private static Task<Sent<TRow, TKey>> SendInsertAsync<TRow, TKey>(
        SupabaseLiveSync<TRow, TKey> target, IServiceProvider services, IReadOnlyList<TRow> rows, CancellationToken cancellationToken)
        where TRow : notnull
        where TKey : notnull =>
        SendAsync(
            target, services, PostgrestWrites.Insert(target.Table, rows),
            static returned => returned.Count > 0 ? returned : null,
            () => [.. rows.Select(row => new LiveWrite<TRow, TKey>(target.KeySelector(row), true, row))],
            cancellationToken);

    private static Task<Sent<TRow, TKey>> SendUpsertAsync<TRow, TKey>(
        SupabaseLiveSync<TRow, TKey> target, IServiceProvider services, IReadOnlyList<PostgrestUpsert<TRow>> rows, CancellationToken cancellationToken)
        where TRow : notnull
        where TKey : notnull =>
        SendAsync(
            target, services, PostgrestWrites.Upsert(target.Table, rows),
            returned => returned.Count == rows.Count ? returned : null,
            () => [.. rows.Select(r => new LiveWrite<TRow, TKey>(target.KeySelector(r.Row), true, r.Row))],
            cancellationToken);

    private static async Task<Sent<TRow, TKey>> SendUpdateAsync<TRow, TKey>(
        SupabaseLiveSync<TRow, TKey> target,
        IServiceProvider services,
        TKey[] keys,
        Dictionary<string, JsonElement> changes,
        CancellationToken cancellationToken)
        where TRow : notnull
        where TKey : notnull
    {
        var sent = await SendAsync(
            target, services, PostgrestWrites.Update(target.Table, keys, changes),
            static returned => returned,
            static () => [],
            cancellationToken).ConfigureAwait(false);
        if (sent.Writes.Count < keys.Length)
        {
            sent.Writing?.Dispose();
            target.ReadAgain(keys);
            throw new SupabaseException(PostgrestWrites.NotUpdated<TRow>(sent.Writes.Count, keys.Length));
        }

        return sent;
    }

    private static Task<Sent<TRow, TKey>> SendDeleteAsync<TRow, TKey>(
        SupabaseLiveSync<TRow, TKey> target, IServiceProvider services, TKey[] keys, CancellationToken cancellationToken)
        where TRow : notnull
        where TKey : notnull =>
        SendAsync(
            target, services, PostgrestWrites.Delete(target.Table, keys),

            // Rows that aren't returned were gone already, or may not be deleted. A read tells.
            returned => returned.Count < keys.Length ? null : [.. returned.Select(static w => w with { Exists = false, Row = default })],
            () => [.. keys.Select(static key => new LiveWrite<TRow, TKey>(key, false, default))],
            cancellationToken);

    private static async Task<Sent<TRow, TKey>> SendAsync<TRow, TKey>(
        SupabaseLiveSync<TRow, TKey> target,
        IServiceProvider services,
        PostgrestWrite<TKey> write,
        Func<IReadOnlyList<LiveWrite<TRow, TKey>>, IReadOnlyList<LiveWrite<TRow, TKey>>?> read,
        Func<IReadOnlyList<LiveWrite<TRow, TKey>>> accepted,
        CancellationToken cancellationToken)
        where TRow : notnull
        where TKey : notnull
    {
        // A write is always made as the scope's user, even on a table whose rows are read with the API key.
        var session = services.GetRequiredService<SupabaseSession>();
        var madeAs = target.IsPublic ? null : target.Subject;
        var token = await session.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        if (madeAs is not null && madeAs != token.Subject)
        {
            // The change was made on the screen of the user before.
            throw new LiveContextChangedException();
        }

        var subject = target.IsPublic ? null : token.Subject;
        var writing = target.BeginWrite(write.Keys);
        try
        {
            var start = PostgrestClock.Next();
            var rows = await PostgrestWrites.SendAsync(session.Rest, target.Table, write, token.Value, cancellationToken).ConfigureAwait(false);
            var end = PostgrestClock.Next();
            var returned = rows.ConvertAll(row => new LiveWrite<TRow, TKey>(target.KeySelector(row), true, row));
            return read(returned) is { } writes
                ? new Sent<TRow, TKey>(writes, true, subject, start, end, writing)
                : Sent<TRow, TKey>.Unread(subject, writing, accepted());
        }
        catch
        {
            // It may have been saved all the same (a lost answer), so look.
            writing.Dispose();
            if (!cancellationToken.IsCancellationRequested)
            {
                target.ReadAgain(write.Keys);
            }

            throw;
        }
    }

    private static void ThrowIfStillThere<TRow, TKey>(SupabaseLiveSync<TRow, TKey> target, IReadOnlyList<TKey> deleted)
        where TRow : notnull
        where TKey : notnull
    {
        if (deleted.Any(target.Contains))
        {
            throw new SupabaseException(PostgrestWrites.NotDeleted<TRow>());
        }
    }

    private static LiveWrite<TRow, TKey> Accepted<TRow, TKey>(LiveMutationKind kind, TKey key, TRow? row) =>
        new(key, kind != LiveMutationKind.Delete, row);

    // ---- handover ---------------------------------------------------------------------------------------------------

    private static async Task HandOverAsync<TRow, TKey>(MutationContext<TRow, TKey> context, SupabaseLiveSync<TRow, TKey> target, Sent<TRow, TKey> sent)
        where TRow : notnull
        where TKey : notnull
    {
        var refresh = Apply(context.Participant, [context.Transaction], context.Context, Optional.Some(context.Key), target, context.RegisterFenceProbe, sent, context.CancellationToken);
        context.HasDirectSourceWrite = true;
        await refresh(DefaultTimeout, context.CancellationToken).ConfigureAwait(false);
    }

    private static async Task HandOverAsync<TRow, TKey>(BatchMutationContext<TRow, TKey> context, SupabaseLiveSync<TRow, TKey> target, Sent<TRow, TKey> sent)
        where TRow : notnull
        where TKey : notnull
    {
        var refresh = Apply(context.Participant, context.AllTransactions, context.Context, Optional<TKey>.None, target, context.RegisterFenceProbe, sent, context.CancellationToken);
        context.HasDirectSourceWrite = true;
        await refresh(DefaultTimeout, context.CancellationToken).ConfigureAwait(false);
    }

    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Puts an accepted write into the synced rows and retires its transactions' optimistic rows with it. The result
    /// waits until that is done, which it nearly always is already.
    /// </summary>
    internal static Func<TimeSpan, CancellationToken, Task> Apply<TRow, TKey>(
        object? participant,
        IReadOnlyList<LiveTransaction> transactions,
        LiveContext? origin,
        Optional<TKey> contextKey,
        SupabaseLiveSync<TRow, TKey>? detachedTarget,
        Action<Func<bool>>? registerProbe,
        Sent<TRow, TKey> sent,
        CancellationToken cancellationToken)
        where TRow : notnull
        where TKey : notnull
    {
        SupabaseDirectWrite<TRow, TKey>? write = null;
        try
        {
            if (participant is not LiveTable<TRow, TKey> table)
            {
                var detached = write = new SupabaseDirectWrite<TRow, TKey>(detachedTarget!, sent, cancellationToken);
                registerProbe?.Invoke(() => detached.IsDelivered);
                return detached.Deliver() ?? Done;
            }

            var refresh = table.ExecuteDirectSourceWrite<SupabaseLiveSync<TRow, TKey>, Sent<TRow, TKey>, Func<TimeSpan, CancellationToken, Task>>(
                transactions,
                origin,
                contextKey,
                resolveTarget: static fence => Target<TRow, TKey>(fence),
                collectOutsideGate: _ => (sent, [.. sent.Writes.Select(static w => w.Key)], [.. sent.Writes.Where(static w => w.Exists).Select(static w => w.Key)]),
                prepareDelivery: (target, _) =>
                {
                    var next = write = new SupabaseDirectWrite<TRow, TKey>(target, sent, cancellationToken);
                    return () => next.IsDelivered;
                },
                deliver: (_, _) => write!.Deliver());
            return refresh is null ? Done : (timeout, ct) => table.AwaitDirectWriteRefreshAsync(refresh, timeout, ct);
        }
        finally
        {
            sent.Writing?.Dispose();
        }

        static Task Done(TimeSpan timeout, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    internal static SupabaseLiveSync<TRow, TKey> Target<TRow, TKey>(object? fence)
        where TRow : notnull
        where TKey : notnull =>
        fence as SupabaseLiveSync<TRow, TKey>
        ?? throw new InvalidOperationException($"The {typeof(TRow).Name} table doesn't read from Supabase.");
}

/// <summary>An accepted write on its way into the synced rows.</summary>
internal sealed class SupabaseDirectWrite<TRow, TKey>(
    SupabaseLiveSync<TRow, TKey> target, SupabaseWrites.Sent<TRow, TKey> sent, CancellationToken cancellationToken = default) : ILiveDirectWrite
    where TRow : notnull
    where TKey : notnull
{
    // It is asked for while the rows are being delivered, which can be before Deliver returns.
    private readonly SupabaseLiveSync<TRow, TKey>.Ticket _ticket = new();

    public bool IsDelivered => _ticket.IsDelivered;

    public Func<TimeSpan, CancellationToken, Task>? Deliver()
    {
        if (sent.IsRead && !target.IsPublic)
        {
            target.ApplyWrite(sent.Subject, sent.Writes, sent.Start, sent.End, _ticket);
        }
        else
        {
            target.ReadAgain(sent.Writes.Select(static w => w.Key), _ticket);
        }

        return _ticket.Done.Task.IsCompletedSuccessfully ? null : WaitAsync;
    }

    private async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await _ticket.Done.Task.WaitAsync(timeout, target.Time, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The server has the write. Whatever keeps it from being read back, undoing it on screen would be wrong.
        catch (Exception ex) when (ex is not LiveContextChangedException && !ct.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            if (!target.IsPublic)
            {
                target.KeepAccepted(sent.Subject, sent.Writes);
            }
        }
    }
}
