using DynamicData.Kernel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.Extensions.Logging;

namespace LiveSet;

/// <summary>States of a <see cref="LiveTransaction"/> (spec §6.2).</summary>
public enum LiveTransactionState
{
    /// <summary>Created and visible optimistically, not yet persisting (for example, an uncommitted <see cref="LiveDraftTransaction"/>).</summary>
    Pending,

    /// <summary>The handler is running or awaiting its fence.</summary>
    Persisting,

    /// <summary>Persisted and handed off to synced data.</summary>
    Completed,

    /// <summary>The handler threw, the fence timed out, the draft rolled back, or the context changed. Rolled back.</summary>
    Failed,
}

/// <summary>An optimistic transaction handle tracking persistence state and completion (spec §6.2).</summary>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
public sealed class LiveTransaction
{
    private readonly TaskCompletionSource _persisted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _state;
    private int _abortPropagated;
    private Exception? _abortError;
    private CancellationTokenSource? _abortCts;
    private Action<Exception, object?>? _onAborted;

    internal LiveTransaction(long sequence, DateTimeOffset createdAt)
    {
        Sequence = sequence;
        CreatedAt = createdAt;
    }

    private string DebuggerDisplay => string.Create(
        CultureInfo.InvariantCulture,
        $"{Operation ?? "Transaction"} #{Sequence}: {State}{(Error is { } error ? $" ({error.GetType().Name}: {error.Message})" : "")}");

    /// <summary>Unique id.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Creation time; transactions on a key apply in (<see cref="CreatedAt"/>, <see cref="Sequence"/>) order.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Monotonic sequence number within the process.</summary>
    public long Sequence { get; }

    /// <summary>Current state.</summary>
    public LiveTransactionState State => (LiveTransactionState)Volatile.Read(ref _state);

    /// <summary>
    /// Why the change was rolled back, or <see langword="null"/>: the handler's exception, <see cref="TimeoutException"/> or
    /// <see cref="LiveContextChangedException"/>. It is also logged as a warning, for a caller that doesn't look.
    /// </summary>
    public Exception? Error => _persisted.Task.Exception?.InnerException;

    /// <summary>
    /// Lets you write <c>await todos.Insert(row)</c>. It completes when the change is saved, and throws <see cref="Error"/>
    /// if it was rolled back.
    /// </summary>
    public TaskAwaiter GetAwaiter() => _persisted.Task.GetAwaiter();

    /// <summary>
    /// The same wait as a task, for <see cref="Task.WhenAll(Task[])"/> or a timeout:
    /// <c>await tx.AsTask().WaitAsync(cancellationToken)</c>. Cancelling that stops the wait, not the save.
    /// </summary>
    public Task AsTask() => _persisted.Task;

    internal void SetState(LiveTransactionState state) => Volatile.Write(ref _state, (int)state);

    /// <summary>Where a failure is logged, or <see langword="null"/> for one reported elsewhere (a draft's steps).</summary>
    internal ILogger? Log { get; init; }

    /// <summary>What the caller called, for the log.</summary>
    internal string? Operation { get; init; }

    internal bool IsMultiTable { get; set; }

    internal Exception? AbortError => Volatile.Read(ref _abortError);

    internal void ConfigureCoordinator(CancellationTokenSource abortCts, Action<Exception, object?>? onAborted = null)
    {
        _abortCts = abortCts;
        _onAborted = onAborted;
    }

    internal void CancelPersistence()
    {
        if (_abortCts is { } cts)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException)
            {
            }
        }
    }

    internal void BeginAbort(Exception error)
    {
        Interlocked.CompareExchange(ref _abortError, error, null);
        TryFinish(LiveTransactionState.Failed);
        CancelPersistence();
    }

    internal void NotifyAborted(Exception error, object? initiatingParticipant)
    {
        BeginAbort(error);
        var effective = Volatile.Read(ref _abortError) ?? error;
        if (Interlocked.Exchange(ref _abortPropagated, 1) == 0)
        {
            _onAborted?.Invoke(effective, initiatingParticipant);
        }

        Fault(effective);
    }

    /// <summary>Moves to <see cref="LiveTransactionState.Completed"/> unless already completed or failed.</summary>
    internal bool TryComplete() => TryFinish(LiveTransactionState.Completed) && _persisted.TrySetResult();

    /// <summary>Moves to <see cref="LiveTransactionState.Failed"/> unless already completed or failed.</summary>
    internal bool TryFail(Exception error)
    {
        Interlocked.CompareExchange(ref _abortError, error, null);
        var transitioned = TryFinish(LiveTransactionState.Failed);
        CancelPersistence();
        var effective = Volatile.Read(ref _abortError) ?? error;
        return (transitioned || State == LiveTransactionState.Failed) && Fault(effective);
    }

    private bool Fault(Exception error)
    {
        if (!_persisted.TrySetException(error))
        {
            return false;
        }

        // Observed here: a caller may ignore the task, so the failure is logged instead.
        _ = _persisted.Task.Exception;
        if (Log is { } log)
        {
            LiveSetLog.TransactionFailed(log, Operation, Id, error);
        }

        return true;
    }

    private bool TryFinish(LiveTransactionState final)
    {
        var current = Volatile.Read(ref _state);
        while (current is (int)LiveTransactionState.Pending or (int)LiveTransactionState.Persisting)
        {
            var seen = Interlocked.CompareExchange(ref _state, (int)final, current);
            if (seen == current)
            {
                return true;
            }

            current = seen;
        }

        return false;
    }
}

/// <summary>What a persistence handler receives (spec §6.2). Persist the intent, not <see cref="Modified"/> as a whole row.</summary>
public sealed class MutationContext<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly object? _fence;
    private readonly TimeSpan _fenceTimeout;

    internal MutationContext(
        LiveTransaction transaction, TKey key, TRow? original, TRow? modified, IServiceProvider services,
        ClaimsPrincipal user, object? fence, TimeSpan fenceTimeout, CancellationToken cancellationToken)
    {
        Transaction = transaction;
        Key = key;
        Original = original;
        Modified = modified;
        Services = services;
        User = user;
        _fence = fence;
        _fenceTimeout = fenceTimeout;
        CancellationToken = cancellationToken;
    }

    /// <summary>The transaction being persisted.</summary>
    public LiveTransaction Transaction { get; }

    /// <summary>The row key.</summary>
    public TKey Key { get; }

    /// <summary>The effective row the mutation was made against (<see langword="null"/>/default for an insert or upsert of a key the table doesn't show).</summary>
    public TRow? Original { get; }

    /// <summary>The effective row right after the mutation (default for a delete). May include other pending changes.</summary>
    public TRow? Modified { get; }

    /// <summary>Whether this is an insert, an update, a delete or an upsert.</summary>
    public LiveMutationKind Kind { get; internal init; }

    /// <summary>
    /// The row this mutation is about, never <see langword="null"/>: <see cref="Modified"/> for an insert, update or upsert, and
    /// <see cref="Original"/>, the deleted row, for a delete. For an update, send the fields that changed, not the whole row.
    /// </summary>
    public TRow Row => (Kind == LiveMutationKind.Delete ? Original : Modified)
        ?? throw new InvalidOperationException($"The {typeof(TRow).Name} with key '{Key}' is no longer visible.");

    /// <summary>
    /// The update's change function (<see langword="null"/> for the others). Local sources apply it to their own
    /// stored row, so they persist this mutation's intent and not other pending changes folded into <see cref="Modified"/>.
    /// </summary>
    internal Func<TRow, TRow>? Change { get; init; }

    internal Action? BeforeLocalPublish { get; init; }

    internal Action<Func<bool>>? RegisterFenceProbe { get; init; }

    internal object? Fence => _fence;

    internal bool HasDirectSourceWrite { get; set; }

    /// <summary>What the source said when the handler started (<see cref="ILiveWriteTarget{TRow, TKey}.BeginHandler"/>).</summary>
    internal object? WriteOrigin { get; private set; }

    /// <summary>Called right before the handler, so the source can tell how old the rows it writes may be.</summary>
    internal void BeginHandler() => WriteOrigin = (_fence as ILiveWriteTarget<TRow, TKey>)?.BeginHandler();

    internal Func<TimeSpan, CancellationToken, Task>? PendingDirectWriteRefresh { get; private set; }

    internal void AddDirectWriteRefresh(Func<TimeSpan, CancellationToken, Task> refresh)
    {
        if (PendingDirectWriteRefresh is not { } existing)
        {
            PendingDirectWriteRefresh = refresh;
            return;
        }

        PendingDirectWriteRefresh = async (timeout, ct) =>
        {
            await existing(timeout, ct).ConfigureAwait(false);
            await refresh(timeout, ct).ConfigureAwait(false);
        };
    }

    internal Task ConsumeDirectWriteRefreshAsync(CancellationToken cancellationToken = default)
    {
        var refresh = PendingDirectWriteRefresh;
        PendingDirectWriteRefresh = null;
        if (refresh is null)
        {
            return Task.CompletedTask;
        }

        var effectiveToken = cancellationToken.CanBeCanceled ? cancellationToken : CancellationToken;
        return refresh(_fenceTimeout, effectiveToken);
    }

    /// <summary>The table, so a fence wait can reconnect a terminated source (spec §5).</summary>
    internal ILiveTransactionParticipant? Participant { get; init; }

    /// <summary>The scope's services, for resolving API clients.</summary>
    public IServiceProvider Services { get; }

    /// <summary>The user the mutation was made as.</summary>
    public ClaimsPrincipal User { get; }

    /// <summary>The context snapshot the mutation was made under, when available.</summary>
    public LiveContext? Context { get; init; }

    /// <summary>Cancelled when the scope is disposed.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Waits until the write identified by <paramref name="token"/> has been synced into the collection, with the
    /// table's fence timeout. An id may be any of <see cref="int"/>, <see cref="uint"/>, <see cref="long"/> and
    /// <see cref="ulong"/>, whichever the source uses. Throws <see cref="InvalidOperationException"/> if the source has no
    /// fence for <typeparamref name="TTxToken"/>.
    /// </summary>
    public Task WaitForTxAsync<TTxToken>(TTxToken token, CancellationToken cancellationToken = default)
    {
        var effectiveToken = cancellationToken.CanBeCanceled ? cancellationToken : CancellationToken;
        if (Participant is { } participant)
        {
            return participant.WaitForFenceAsync(Transaction, token, effectiveToken);
        }

        var fence = TxFence.Resolve(_fence, token, $"ILiveTable<{typeof(TRow).Name}, {typeof(TKey).Name}>");
        if (fence.IsDeliveringOrSeen is { } probe)
        {
            RegisterFenceProbe?.Invoke(probe);
        }

        return fence.WaitAsync(_fenceTimeout, effectiveToken);
    }

    /// <summary>
    /// Reads the table from its source again and completes when those rows have been applied, so the optimistic rows stay
    /// until then. For Fetch, Postgrest and Supabase tables, which do this by themselves after a handler that
    /// returned without <see cref="WriteUpsert"/>, <see cref="WriteDelete"/> or <see cref="WriteBatch"/>.
    /// </summary>
    public Task RefreshAsync(CancellationToken cancellationToken = default) => WaitForTxAsync(new LiveRefresh(), cancellationToken);

    /// <summary>
    /// Shows the row the server returned in place of the optimistic one, in one step and without reading the table again.
    /// </summary>
    /// <remarks>
    /// For Fetch, Postgrest and Supabase tables. Pass only what the server returned: scopes that share the table's rows
    /// see it too.
    /// </remarks>
    public void WriteUpsert(TRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        WriteBatch(b => b.Upsert(row));
    }

    /// <summary>Removes the row with <paramref name="key"/>, which the server has deleted, without reading the table again.</summary>
    /// <remarks><inheritdoc cref="WriteUpsert" path="/remarks"/></remarks>
    public void WriteDelete(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        WriteBatch(b => b.Delete(key));
    }

    /// <summary>Shows several rows the server returned or deleted, together and without reading the table again.</summary>
    /// <remarks><inheritdoc cref="WriteUpsert" path="/remarks"/></remarks>
    /// <param name="write">Names the rows. It runs at once and must not wait for anything.</param>
    public void WriteBatch(Action<ILiveWriteBatch<TRow, TKey>> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var refresh = Participant is LiveTable<TRow, TKey> table
            ? LiveDirectWrites.OnTable(table, [Transaction], Context, Optional.Some(Key), WriteOrigin, write)
            : LiveDirectWrites.OnFence(_fence, RegisterFenceProbe, WriteOrigin, write);
        HasDirectSourceWrite = true;
        if (refresh is not null)
        {
            AddDirectWriteRefresh(refresh);
        }
    }
}

/// <summary>
/// Thrown synchronously, before any optimistic change, when a mutation has no way to be persisted: a direct
/// <see cref="ILiveTable{TRow, TKey}.Insert"/>, <see cref="ILiveTable{TRow, TKey}.Update"/>,
/// <see cref="ILiveTable{TRow, TKey}.Delete"/> or <see cref="ILiveTable{TRow, TKey}.Upsert"/> on a table without the matching
/// <c>OnInsert</c> / <c>OnUpdate</c> / <c>OnDelete</c> / <c>OnUpsert</c> handler, or a <c>Batch</c> / <see cref="ILiveTransactions.Execute"/> without a <c>persist</c> callback
/// that stages such a mutation on a table without an <c>OnBatch</c> handler. Mirrors TanStack DB's
/// <c>MissingInsertHandlerError</c> / <c>MissingUpdateHandlerError</c> / <c>MissingDeleteHandlerError</c>: without it the
/// change would show optimistically and then silently revert.
/// </summary>
public sealed class LiveMissingHandlerException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public LiveMissingHandlerException()
        : base("The mutation has no handler to persist it.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public LiveMissingHandlerException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public LiveMissingHandlerException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a mutation of <paramref name="kind"/>.</summary>
    public LiveMissingHandlerException(LiveMutationKind kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    /// <summary>The kind of mutation that had no handler, when known.</summary>
    public LiveMutationKind? Kind { get; }
}

/// <summary>Thrown into pending transactions when the table switches to another context's source (spec §4.4).</summary>
public sealed class LiveContextChangedException : Exception
{
    /// <summary>Creates the exception.</summary>
    public LiveContextChangedException()
        : base("The context changed while the transaction was pending; it was rolled back.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public LiveContextChangedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public LiveContextChangedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Faults <see cref="LiveTransaction"/> when a <see cref="LiveDraftTransaction"/> is rolled back via
/// <see cref="LiveDraftTransaction.Rollback"/> or disposed while still <see cref="LiveTransactionState.Pending"/>.
/// </summary>
public sealed class LiveDraftRolledBackException : OperationCanceledException
{
    /// <summary>Creates the exception.</summary>
    public LiveDraftRolledBackException()
        : base("The draft transaction was rolled back before being committed.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public LiveDraftRolledBackException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public LiveDraftRolledBackException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
