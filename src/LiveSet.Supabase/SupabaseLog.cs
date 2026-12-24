using Microsoft.Extensions.Logging;

namespace LiveSet.Supabase;

internal static partial class SupabaseLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "The Supabase Realtime connection was lost. Tables keep their rows and are read again once it is back.")]
    public static partial void ConnectionLost(ILogger logger, Exception error);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Supabase can't report changes to {Table}, so its rows stay as they were last read.")]
    public static partial void SubscriptionRefused(ILogger logger, string table, Exception error);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "A subscriber to {Table} threw while it was given new rows.")]
    public static partial void SubscriberFailed(ILogger logger, string table, Exception error);
}
