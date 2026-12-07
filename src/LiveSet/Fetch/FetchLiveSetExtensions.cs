using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet;

/// <summary>
/// HTTP / async pull sources and refetch extensions (TanStack DB's <c>queryCollectionOptions</c>).
/// </summary>
public static class FetchLiveSetExtensions
{
    /// <summary>
    /// Configures the table to pull snapshots from an async delegate (for example <c>HttpClient.GetFromJsonAsync</c>),
    /// diffing updates incrementally via the table's comparer and optionally polling on a schedule.
    /// </summary>
    /// <remarks>
    /// When <paramref name="lifetime"/> is <see cref="ServiceLifetime.Singleton"/> (default), the collection is pooled
    /// across scopes and a fresh DI scope is created for each fetch call so scoped services (such as typed
    /// <c>HttpClient</c>s) resolve safely. When <paramref name="lifetime"/> is <see cref="ServiceLifetime.Scoped"/>, the
    /// owning scope's <see cref="IServiceProvider"/> is passed directly.
    /// </remarks>
    public static LiveTableBuilder<TRow, TKey> Fetch<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        Func<IServiceProvider, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        Action<LiveFetchOptions>? configure = null,
        ServiceLifetime lifetime = ServiceLifetime.Singleton)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(fetch);
        var options = BuildOptions(configure);
        var createScopePerFetch = lifetime == ServiceLifetime.Singleton;
        return builder.Source(
            sp => new FetchLiveSource<TRow, TKey>(
                sp,
                createScopePerFetch,
                builder.Options.KeySelector,
                keyForUser: null,
                (services, _, ct) => fetch(services, ct),
                options,
                sp.GetRequiredService<TimeProvider>()),
            lifetime);
    }

    /// <summary>
    /// Configures a user-dependent pull source partitioned by <paramref name="keyForUser"/>. Equal keys share one pooled
    /// collection within <paramref name="lifetime"/>; switching users switches collections atomically.
    /// </summary>
    public static LiveTableBuilder<TRow, TKey> Fetch<TRow, TKey>(
        this LiveTableBuilder<TRow, TKey> builder,
        Func<ClaimsPrincipal, string> keyForUser,
        Func<IServiceProvider, ClaimsPrincipal, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        Action<LiveFetchOptions>? configure = null,
        ServiceLifetime lifetime = ServiceLifetime.Singleton)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(keyForUser);
        ArgumentNullException.ThrowIfNull(fetch);
        var options = BuildOptions(configure);
        var createScopePerFetch = lifetime == ServiceLifetime.Singleton;
        return builder.Source(
            sp => new FetchLiveSource<TRow, TKey>(
                sp,
                createScopePerFetch,
                builder.Options.KeySelector,
                keyForUser,
                fetch,
                options,
                sp.GetRequiredService<TimeProvider>()),
            lifetime);
    }

    /// <summary>
    /// Triggers an immediate fetch on <paramref name="table"/>'s source (reconnecting first if an earlier load failed) and
    /// awaits until the fresh snapshot has been applied to the table.
    /// </summary>
    public static Task RefreshAsync<TRow, TKey>(
        this ILiveTable<TRow, TKey> table,
        CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table is not ILiveTransactionParticipant participant)
        {
            throw new NotSupportedException($"The table implementation '{table.GetType().Name}' does not support RefreshAsync.");
        }

        return participant.RefreshParticipantAsync(new LiveFetchRefresh(LiveSequence.Next()), cancellationToken);
    }

    /// <summary>
    /// Triggers a fresh fetch on this table's <c>.Fetch(...)</c> source after a backend write (reconnecting first if an
    /// earlier load failed) and awaits until the post-mutation snapshot is applied, providing glitch-free optimistic
    /// handoff for REST endpoints.
    /// </summary>
    public static Task RefetchAsync<TRow, TKey>(
        this MutationContext<TRow, TKey> context,
        CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        var token = new LiveFetchRefresh(LiveSequence.Next());
        var effectiveToken = cancellationToken.CanBeCanceled ? cancellationToken : context.CancellationToken;
        return context.Participant is { } participant
            ? participant.RefreshParticipantAsync(token, effectiveToken, context.Transaction)
            : context.WaitForTxAsync(token, effectiveToken);
    }

    /// <summary>
    /// Triggers a fresh fetch on this table's <c>.Fetch(...)</c> source after a batch write (reconnecting first if an
    /// earlier load failed) and awaits until the post-mutation snapshot is applied.
    /// </summary>
    public static Task RefetchAsync<TRow, TKey>(
        this BatchMutationContext<TRow, TKey> context,
        CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        var token = new LiveFetchRefresh(LiveSequence.Next());
        var effectiveToken = cancellationToken.CanBeCanceled ? cancellationToken : context.CancellationToken;
        return context.Participant is { } participant
            ? participant.RefreshParticipantAsync(token, effectiveToken, context.Transaction)
            : context.WaitForTxAsync(token, effectiveToken);
    }

    /// <summary>
    /// Triggers a fresh fetch on <paramref name="table"/>'s <c>.Fetch(...)</c> source inside a multi-table transaction
    /// (reconnecting first if an earlier load failed) and awaits until the post-mutation snapshot is applied.
    /// </summary>
    public static Task RefetchAsync<TRow, TKey>(
        this LiveTransactionContext context,
        ILiveTable<TRow, TKey> table,
        CancellationToken cancellationToken = default)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(table);
        var token = new LiveFetchRefresh(LiveSequence.Next());
        var effectiveToken = cancellationToken.CanBeCanceled ? cancellationToken : context.CancellationToken;
        return table is ILiveTransactionParticipant participant
            ? participant.RefreshParticipantAsync(token, effectiveToken, context.Transaction)
            : context.WaitForTxAsync(table, token, effectiveToken);
    }

    private static LiveFetchOptions BuildOptions(Action<LiveFetchOptions>? configure)
    {
        var options = new LiveFetchOptions();
        configure?.Invoke(options);
        return options;
    }
}
