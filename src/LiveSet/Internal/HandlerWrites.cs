using DynamicData.Kernel;

namespace LiveSet;

/// <summary>
/// What <see cref="MutationContext{TRow, TKey}"/> and <see cref="BatchMutationContext{TRow, TKey}"/> share: waiting for the
/// handler's write to sync, and showing the rows the server returned.
/// </summary>
internal sealed class HandlerWrites<TRow, TKey>(object? fence, TimeSpan fenceTimeout, CancellationToken cancellationToken)
    where TRow : notnull
    where TKey : notnull
{
    public object? Fence => fence;

    /// <summary>The table, so a fence wait can reconnect a terminated source (spec §5).</summary>
    public ILiveTransactionParticipant? Participant { get; set; }

    public Action<Func<bool>>? RegisterFenceProbe { get; set; }

    /// <summary>What the source said when the handler started (<see cref="ILiveWriteTarget{TRow, TKey}.BeginHandler"/>).</summary>
    public object? Origin { get; private set; }

    public bool HasDirectSourceWrite { get; set; }

    public Func<TimeSpan, CancellationToken, Task>? PendingRefresh { get; private set; }

    /// <summary>Called right before the handler, so the source can tell how old the rows it writes may be.</summary>
    public void BeginHandler() => Origin = (fence as ILiveWriteTarget<TRow, TKey>)?.BeginHandler();

    public void AddRefresh(Func<TimeSpan, CancellationToken, Task> refresh)
    {
        if (PendingRefresh is not { } existing)
        {
            PendingRefresh = refresh;
            return;
        }

        PendingRefresh = async (timeout, ct) =>
        {
            await existing(timeout, ct).ConfigureAwait(false);
            await refresh(timeout, ct).ConfigureAwait(false);
        };
    }

    public Task ConsumeRefreshAsync(CancellationToken ct)
    {
        var refresh = PendingRefresh;
        PendingRefresh = null;
        return refresh is null ? Task.CompletedTask : refresh(fenceTimeout, Effective(ct));
    }

    public Task WaitForTxAsync<TTxToken>(IReadOnlyList<LiveTransaction> transactions, TTxToken token, CancellationToken ct)
    {
        if (Participant is { } participant)
        {
            return participant.WaitForFenceAsync(transactions, token, Effective(ct));
        }

        var resolved = TxFence.Resolve(fence, token, $"ILiveTable<{typeof(TRow).Name}, {typeof(TKey).Name}>");
        if (resolved.IsDeliveringOrSeen is { } probe)
        {
            RegisterFenceProbe?.Invoke(probe);
        }

        return resolved.WaitAsync(fenceTimeout, Effective(ct));
    }

    public void Write(
        IReadOnlyList<LiveTransaction> transactions,
        LiveContext? context,
        Optional<TKey> key,
        Action<ILiveWriteBatch<TRow, TKey>> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var refresh = Participant is LiveTable<TRow, TKey> table
            ? LiveDirectWrites.OnTable(table, transactions, context, key, Origin, write)
            : LiveDirectWrites.OnFence(fence, RegisterFenceProbe, Origin, write);
        HasDirectSourceWrite = true;
        if (refresh is not null)
        {
            AddRefresh(refresh);
        }
    }

    private CancellationToken Effective(CancellationToken ct) => ct.CanBeCanceled ? ct : cancellationToken;
}

/// <summary>Turns a handler that returns a transaction id into one that waits until that transaction has synced.</summary>
internal static class TxIdHandlers
{
    public static Func<MutationContext<TRow, TKey>, Task> ThenWait<TRow, TKey>(this Func<MutationContext<TRow, TKey>, Task<ulong?>> handler)
        where TRow : notnull
        where TKey : notnull =>
        async ctx =>
        {
            if (await handler(ctx).ConfigureAwait(false) is { } txid)
            {
                await ctx.WaitForTxAsync(txid).ConfigureAwait(false);
            }
        };

    public static Func<MutationContext<TRow, TKey>, Task> ThenWait<TRow, TKey>(this Func<MutationContext<TRow, TKey>, Task<ulong>> handler)
        where TRow : notnull
        where TKey : notnull =>
        async ctx => await ctx.WaitForTxAsync(await handler(ctx).ConfigureAwait(false)).ConfigureAwait(false);

    public static Func<BatchMutationContext<TRow, TKey>, Task> ThenWait<TRow, TKey>(this Func<BatchMutationContext<TRow, TKey>, Task<ulong?>> handler)
        where TRow : notnull
        where TKey : notnull =>
        async ctx =>
        {
            if (await handler(ctx).ConfigureAwait(false) is { } txid)
            {
                await ctx.WaitForTxAsync(txid).ConfigureAwait(false);
            }
        };

    public static Func<BatchMutationContext<TRow, TKey>, Task> ThenWait<TRow, TKey>(this Func<BatchMutationContext<TRow, TKey>, Task<ulong>> handler)
        where TRow : notnull
        where TKey : notnull =>
        async ctx => await ctx.WaitForTxAsync(await handler(ctx).ConfigureAwait(false)).ConfigureAwait(false);
}
