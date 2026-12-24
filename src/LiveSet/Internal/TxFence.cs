using System.Globalization;

namespace LiveSet;

/// <summary>
/// Finds a source's fence for a transaction token. A source has one integer type for its ids (Electric: <see cref="ulong"/>),
/// but an API may return the same id as another one, so any of <see cref="int"/>, <see cref="uint"/>, <see cref="long"/>
/// and <see cref="ulong"/> works with either.
/// </summary>
internal static class TxFence
{
    /// <summary>The source's own fence, or one that converts <paramref name="token"/> to the source's integer type.</summary>
    /// <exception cref="InvalidOperationException">The source has no fence for this kind of token.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The id doesn't fit the source's type (it is negative, say).</exception>
    public static Resolved Resolve<TTxToken>(object? fence, TTxToken token, string table)
    {
        if (fence is ITxFence<TTxToken> own)
        {
            return Create(own, fence as ITxFenceDeliveryProbe<TTxToken>, token);
        }

        if (AsInteger(token) is { } id)
        {
            switch (fence)
            {
                case ITxFence<ulong> unsigned:
                    return Create(unsigned, fence as ITxFenceDeliveryProbe<ulong>, (ulong)InRange(id, ulong.MaxValue));
                case ITxFence<long> signed:
                    return Create(signed, fence as ITxFenceDeliveryProbe<long>, (long)InRange(id, long.MaxValue));
            }
        }

        throw new InvalidOperationException((token as IFenceToken)?.DescribeMissingFence(table) ??
            $"{table} can't wait for a {typeof(TTxToken).Name}: its source has no ITxFence for it. WaitForTxAsync is for sources " +
            "that report transaction ids (an Electric shape: the Postgres txid). On a Fetch table, call WriteUpsert(row) or RefetchAsync().");
    }

    private static Resolved Create<T>(ITxFence<T> fence, ITxFenceDeliveryProbe<T>? probe, T token) => new(
        (timeout, cancellationToken) => fence.WaitForTxAsync(token, timeout, cancellationToken),
        probe is null ? null : () => probe.IsDeliveringOrSeen(token));

    private static Int128? AsInteger<T>(T token) => token switch
    {
        int value => value,
        uint value => value,
        long value => value,
        ulong value => value,
        _ => null,
    };

    private static Int128 InRange(Int128 token, Int128 max) => token >= 0 && token <= max
        ? token
        : throw new ArgumentOutOfRangeException(nameof(token), token.ToString(CultureInfo.InvariantCulture), "Not a transaction id this table's source can have.");

    /// <summary>A wait for one token, and whether that token is arriving or has arrived (if the source can tell).</summary>
    public readonly record struct Resolved(Func<TimeSpan, CancellationToken, Task> WaitAsync, Func<bool>? IsDeliveringOrSeen);
}

/// <summary>A connector's own token, which can say what is wrong when a table of another kind is asked to wait for it.</summary>
internal interface IFenceToken
{
    /// <summary>The error for <paramref name="table"/>, whose source doesn't know this token.</summary>
    string DescribeMissingFence(string table);
}
