using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LiveSet;

/// <summary>
/// What LiveSet writes to the host's log, under the category <see cref="Category"/>: failures that otherwise only show on
/// a property or a task nobody may be reading. Entries are written from the thread pool, never on the caller's stack: most
/// are reported while the scope's gate is held, which a logging provider must not block or re-enter.
/// </summary>
internal static partial class LiveSetLog
{
    public const string Category = "LiveSet";

    // One failure can reach several transactions (a paced run's calls) or a table and a transaction: it is logged once.
    private static readonly ConditionalWeakTable<Exception, object> Logged = new();

    public static ILogger Create(IServiceProvider services) =>
        services.GetService<ILoggerFactory>()?.CreateLogger(Category) ?? NullLogger.Instance;

    public static void TransactionFailed(ILogger logger, string? operation, Guid id, Exception error)
    {
        var name = operation ?? "A transaction";
        if (IsDeliberate(error))
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var reason = error.GetType().Name;
                Queue(() => TransactionDropped(logger, name, id, reason));
            }
        }
        else if (logger.IsEnabled(LogLevel.Warning) && Logged.TryAdd(error, Logged))
        {
            Queue(() => TransactionRolledBack(logger, name, id, error));
        }
    }

    public static void TableFailed(ILogger logger, string table, Exception error)
    {
        if (logger.IsEnabled(LogLevel.Warning) && !IsDeliberate(error) && Logged.TryAdd(error, Logged))
        {
            Queue(() => TableError(logger, table, error));
        }
    }

    public static void WorkFailed(ILogger logger, Exception error)
    {
        if (logger.IsEnabled(LogLevel.Error) && !IsDeliberate(error) && Logged.TryAdd(error, Logged))
        {
            Queue(() => WorkDropped(logger, error));
        }
    }

    public static void FilterNotPushedDown(ILogger logger, string table, string fragment, string reason) =>
        Queue(() => Untranslated(logger, table, fragment, reason));

    /// <summary>Not a failed save: the app (or the end of the scope) gave up on it, or the user it belonged to is gone.</summary>
    private static bool IsDeliberate(Exception error) => error is
        LiveDraftRolledBackException or
        LiveContextChangedException or
        LivePacedCallDroppedException or
        ObjectDisposedException
        // Only a cancellation that was asked for. An HttpClient timeout also carries a cancelled token; its cause is a TimeoutException.
        || error is OperationCanceledException { CancellationToken.IsCancellationRequested: true, InnerException: not TimeoutException };

    private static void Queue(Action write) => ThreadPool.UnsafeQueueUserWorkItem(
        static action =>
        {
            try
            {
                action();
            }
#pragma warning disable CA1031 // A logging provider that throws must not end the process.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        },
        write,
        preferLocal: false);

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "{Operation} failed and was rolled back (transaction {TransactionId}).")]
    private static partial void TransactionRolledBack(ILogger logger, string operation, Guid transactionId, Exception error);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "{Operation} was dropped before it was saved: {Reason} (transaction {TransactionId}).")]
    private static partial void TransactionDropped(ILogger logger, string operation, Guid transactionId, string reason);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "{Table} could not load or sync its rows.")]
    private static partial void TableError(ILogger logger, string table, Exception error);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "Part of a query on {Table} can't run at the source, so more rows than it matches are loaded and filtered in memory: {Fragment} ({Reason}). If that is intended, set OnUntranslated, or use Filter(...) for a condition.")]
    private static partial void Untranslated(ILogger logger, string table, string fragment, string reason);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "Refreshing {Table} failed; its last rows stay on screen.")]
    public static partial void RefreshFailed(ILogger logger, string table, Exception error);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "The user is signed in, but LiveSet treats everyone as anonymous because AddBlazor() was not called. Add it: services.AddLiveSet().AddBlazor().")]
    public static partial void SignedInUserIgnored(ILogger logger);

    [LoggerMessage(EventId = 7, Level = LogLevel.Error, Message = "An unexpected exception interrupted a change LiveSet was applying. The rest of that change was dropped, so what is on screen may be out of date.")]
    private static partial void WorkDropped(ILogger logger, Exception error);
}
