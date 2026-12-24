using System.Runtime.CompilerServices;
using System.Text.Json;
using DynamicData.Kernel;
using LiveSet;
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
    private const string ReturnRows = "return=representation";

    /// <summary>PostgREST takes the keys in the URL, and proxies in front of it refuse long ones.</summary>
    private const int MaxFilterCharacters = 12_000;

    // Set while a handler runs, for the ApplyServerRow it may call.
    private static readonly ConditionalWeakTable<object, SupabaseWriteStart> Starts = [];

    // ---- handlers ---------------------------------------------------------------------------------------------------

    public static async Task InsertAsync<TRow, TKey>(MutationContext<TRow, TKey> context)
        where TRow : notnull
        where TKey : notnull
    {
        var target = Target<TRow, TKey>(context.Fence);
        var sent = await SendInsertAsync(target, context.Services, [context.Row], context.CancellationToken).ConfigureAwait(false);
        await HandOverAsync(context, target, sent).ConfigureAwait(false);
    }

    public static async Task UpdateAsync<TRow, TKey>(MutationContext<TRow, TKey> context)
        where TRow : notnull
        where TKey : notnull
    {
        var target = Target<TRow, TKey>(context.Fence);
        var changes = target.Contract.ChangedColumns(context.Original!, context.Modified!);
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
        var inserts = new List<TRow>();
        var deletes = new List<TKey>();
        var updates = new List<(TKey Key, Dictionary<string, JsonElement> Changes)>();
        foreach (var steps in context.Mutations.GroupBy(static m => m.Key))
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
                default:
                    var changes = target.Contract.ChangedColumns(first.Original!, last.Row);
                    if (changes.Count > 0)
                    {
                        updates.Add((first.Key, changes));
                    }

                    break;
            }
        }

        var kinds = (inserts.Count > 0 ? 1 : 0) + (deletes.Count > 0 ? 1 : 0) + (updates.Count > 0 ? 1 : 0);
        if (kinds == 0)
        {
            return;
        }

        if (kinds > 1 || updates.Exists(u => !AreEqual(u.Changes, updates[0].Changes)))
        {
            throw new NotSupportedException(
                $"This batch on {typeof(TRow).Name} can't be saved as one transaction: PostgREST can insert many rows, delete many rows, or make " +
                "the same change to many rows, but not mix them in one request. Write a Postgres function and call it from " +
                "OnBatch with SupabaseRpc, or save the changes one by one.");
        }

        var ct = context.CancellationToken;
        var sent = inserts.Count > 0 ? await SendInsertAsync(target, context.Services, inserts, ct).ConfigureAwait(false)
            : deletes.Count > 0 ? await SendDeleteAsync(target, context.Services, [.. deletes], ct).ConfigureAwait(false)
            : await SendUpdateAsync(target, context.Services, [.. updates.Select(static u => u.Key)], updates[0].Changes, ct).ConfigureAwait(false);
        await HandOverAsync(context, target, sent).ConfigureAwait(false);
        ThrowIfStillThere(target, deletes);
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
        var start = new SupabaseWriteStart(SupabaseClock.Next(), target.Subject);
        Starts.Add(context, start);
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
        var start = new SupabaseWriteStart(SupabaseClock.Next(), target.Subject);
        Starts.Add(context, start);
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
        IReadOnlyList<SupabaseWrite<TRow, TKey>> Writes, bool IsRead, string? Subject, long Start, long End, IDisposable? Writing)
        where TRow : notnull
        where TKey : notnull
    {
        public static Sent<TRow, TKey> Unread(string? subject, IDisposable? writing, IReadOnlyList<SupabaseWrite<TRow, TKey>> accepted) =>
            new(accepted, false, subject, 0, 0, writing);
    }

    private static Task<Sent<TRow, TKey>> SendInsertAsync<TRow, TKey>(
        SupabaseLiveSync<TRow, TKey> target, IServiceProvider services, IReadOnlyList<TRow> rows, CancellationToken cancellationToken)
        where TRow : notnull
        where TKey : notnull
    {
        var contract = target.Contract;
        var bodies = rows.Select(contract.InsertColumns).ToList();
        byte[] body;
        var query = "select=*";
        var prefer = ReturnRows;
        if (bodies.Count == 1)
        {
            body = SupabaseRowContract<TRow, TKey>.Write(bodies[0]);
        }
        else
        {
            // Rows may leave out different columns (ignored nulls), and each should then get its default.
            var columns = bodies.SelectMany(static b => b.Keys).Distinct(StringComparer.Ordinal).Select(PostgrestFilter.Quote);
            query += "&columns=" + Uri.EscapeDataString(string.Join(',', columns));
            prefer += ",missing=default";
            body = SupabaseRowContract<TRow, TKey>.Write(bodies);
        }

        TKey[] keys = [.. rows.Select(target.KeySelector)];
        return SendAsync(target, services, HttpMethod.Post, query, prefer, body, keys, returned =>
            returned.Count > 0 ? returned : null,
            () => [.. rows.Select(row => new SupabaseWrite<TRow, TKey>(target.KeySelector(row), true, row))],
            cancellationToken);
    }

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
            target, services, HttpMethod.Patch, "select=*&" + KeyFilter(target, keys), ReturnRows, SupabaseRowContract<TRow, TKey>.Write(changes), keys,
            static returned => returned,
            static () => [],
            cancellationToken).ConfigureAwait(false);
        if (sent.Writes.Count < keys.Length)
        {
            sent.Writing?.Dispose();
            target.ReadAgain(keys);
            throw new SupabaseException(keys.Length == 1
                ? $"The update of {typeof(TRow).Name} changed nothing: the row no longer exists, or a row level security policy keeps it from this user."
                : $"The update of {typeof(TRow).Name} changed {sent.Writes.Count} of {keys.Length} rows: the others no longer exist, or a row level security policy keeps them from this user. The changed rows stay changed.");
        }

        return sent;
    }

    private static Task<Sent<TRow, TKey>> SendDeleteAsync<TRow, TKey>(
        SupabaseLiveSync<TRow, TKey> target, IServiceProvider services, TKey[] keys, CancellationToken cancellationToken)
        where TRow : notnull
        where TKey : notnull =>
        SendAsync(
            target, services, HttpMethod.Delete, "select=*&" + KeyFilter(target, keys), ReturnRows, null, keys,

            // Rows that aren't returned were gone already, or may not be deleted. A read tells.
            returned => returned.Count < keys.Length ? null : [.. returned.Select(static w => w with { Exists = false, Row = default })],
            () => [.. keys.Select(static key => new SupabaseWrite<TRow, TKey>(key, false, default))],
            cancellationToken);

    private static async Task<Sent<TRow, TKey>> SendAsync<TRow, TKey>(
        SupabaseLiveSync<TRow, TKey> target,
        IServiceProvider services,
        HttpMethod method,
        string query,
        string prefer,
        byte[]? body,
        IReadOnlyList<TKey> keys,
        Func<IReadOnlyList<SupabaseWrite<TRow, TKey>>, IReadOnlyList<SupabaseWrite<TRow, TKey>>?> read,
        Func<IReadOnlyList<SupabaseWrite<TRow, TKey>>> accepted,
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
        var writing = target.BeginWrite(keys);
        try
        {
            var start = SupabaseClock.Next();
            using var response = await session.Rest.SendAsync(
                method, Uri.EscapeDataString(target.Table), query, target.Schema, token, prefer, body, cancellationToken).ConfigureAwait(false);
            var end = SupabaseClock.Next();
            var returned = new List<SupabaseWrite<TRow, TKey>>();
            if (response.Rows is { RootElement: { ValueKind: JsonValueKind.Array } rows })
            {
                foreach (var json in rows.EnumerateArray())
                {
                    var row = target.Contract.ReadRow(json);
                    returned.Add(new SupabaseWrite<TRow, TKey>(target.KeySelector(row), true, row));
                }
            }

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
                target.ReadAgain(keys);
            }

            throw;
        }
    }

    private static string KeyFilter<TRow, TKey>(SupabaseLiveSync<TRow, TKey> target, TKey[] keys)
        where TRow : notnull
        where TKey : notnull
    {
        var column = target.Contract.KeyColumn;
        var condition = keys.Length == 1
            ? $"{PostgrestFilter.Column(column)}.eq.{PostgrestFilter.Quote(target.Contract.FormatKey(keys[0]))}"
            : PostgrestFilter.In(column, keys.Select(target.Contract.FormatKey));
        var filter = "and=" + Uri.EscapeDataString($"({condition})");
        return filter.Length <= MaxFilterCharacters
            ? filter
            : throw new NotSupportedException(
                $"{keys.Length} rows are too many for one PostgREST request, which has to name them all in its URL. Save fewer at a time, or call a Postgres function from OnBatch with SupabaseRpc.");
    }

    private static void ThrowIfStillThere<TRow, TKey>(SupabaseLiveSync<TRow, TKey> target, IReadOnlyList<TKey> deleted)
        where TRow : notnull
        where TKey : notnull
    {
        if (deleted.Any(target.Contains))
        {
            throw new SupabaseException($"The delete of {typeof(TRow).Name} left the row in place: a row level security policy keeps this user from deleting it.");
        }
    }

    private static bool AreEqual(Dictionary<string, JsonElement> a, Dictionary<string, JsonElement> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && JsonElement.DeepEquals(pair.Value, value));

    private static SupabaseWrite<TRow, TKey> Accepted<TRow, TKey>(LiveMutationKind kind, TKey key, TRow? row) =>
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
        // The probe is asked while the rows are being delivered, which can be before the ticket is returned.
        SupabaseLiveSync<TRow, TKey>.Ticket ticket = new();
        SupabaseLiveSync<TRow, TKey> applied;
        try
        {
            if (participant is LiveTable<TRow, TKey> live)
            {
                applied = live.ExecuteDirectSourceWrite<SupabaseLiveSync<TRow, TKey>, Sent<TRow, TKey>, SupabaseLiveSync<TRow, TKey>>(
                    transactions,
                    origin,
                    contextKey,
                    resolveTarget: static fence => Target<TRow, TKey>(fence),
                    collectOutsideGate: _ => (sent, [.. sent.Writes.Select(static w => w.Key)], [.. sent.Writes.Where(static w => w.Exists).Select(static w => w.Key)]),
                    prepareDelivery: (_, _) => () => ticket.IsDelivered,
                    deliver: (target, write) =>
                    {
                        Deliver(target, write, ticket);
                        return target;
                    })!;
            }
            else
            {
                applied = detachedTarget!;
                registerProbe?.Invoke(() => ticket.IsDelivered);
                Deliver(applied, sent, ticket);
            }
        }
        finally
        {
            sent.Writing?.Dispose();
        }

        return ticket.Done.Task.IsCompletedSuccessfully
            ? static (_, _) => Task.CompletedTask
            : (timeout, ct) => participant is LiveTable<TRow, TKey> table
                ? table.AwaitDirectWriteRefreshAsync(WaitAsync, timeout, ct)
                : WaitAsync(timeout, ct);

        async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
        {
            try
            {
                await ticket.Done.Task.WaitAsync(timeout, applied.Time, ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The server has the write. Whatever keeps it from being read back, undoing it on screen would be wrong.
            catch (Exception ex) when (ex is not LiveContextChangedException && !ct.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                if (!applied.IsPublic)
                {
                    applied.KeepAccepted(sent.Subject, sent.Writes);
                }
            }
        }

        static void Deliver(SupabaseLiveSync<TRow, TKey> target, Sent<TRow, TKey> write, SupabaseLiveSync<TRow, TKey>.Ticket ticket)
        {
            if (write.IsRead && !target.IsPublic)
            {
                target.ApplyWrite(write.Subject, write.Writes, write.Start, write.End, ticket);
            }
            else
            {
                target.ReadAgain(write.Writes.Select(static w => w.Key), ticket);
            }
        }
    }

    /// <summary>Rows a handler got from the server itself.</summary>
    internal static Sent<TRow, TKey> FromHandler<TRow, TKey>(object context, IReadOnlyList<SupabaseWrite<TRow, TKey>> writes)
        where TRow : notnull
        where TKey : notnull =>

        Starts.TryGetValue(context, out var start)
            ? new(writes, true, start.Subject, start.At, SupabaseClock.Next(), null)
            : throw new InvalidOperationException("Server rows can only be applied while the table's own handler runs.");

    internal static SupabaseLiveSync<TRow, TKey> Target<TRow, TKey>(object? fence)
        where TRow : notnull
        where TKey : notnull =>
        fence as SupabaseLiveSync<TRow, TKey>
        ?? throw new InvalidOperationException($"The {typeof(TRow).Name} table doesn't read from Supabase.");
}
