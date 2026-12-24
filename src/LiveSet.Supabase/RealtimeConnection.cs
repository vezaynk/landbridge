using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace LiveSet.Supabase;

/// <summary>Hears about one subscription. Calls come from the socket's read loop, one at a time.</summary>
internal interface IRealtimeSink
{
    /// <summary>
    /// Changes committed from now on will be reported. It is called again whenever the server subscribed anew, since
    /// changes in between may be missing.
    /// </summary>
    void OnLive();

    /// <summary>Changes may be missed until the next <see cref="OnLive"/>.</summary>
    void OnDown();

    /// <summary>One change: the <c>data</c> of a <c>postgres_changes</c> message.</summary>
    void OnChange(JsonElement data);

    /// <summary>The server refuses the subscription, and trying again won't help.</summary>
    void OnRefused(SupabaseException error);
}

/// <summary>
/// One WebSocket to Supabase Realtime (Phoenix protocol 1.0.0) that carries every subscription of a scope. It connects
/// with the first subscription, reconnects with backoff, and closes some time after the last one ends.
/// </summary>
internal sealed class RealtimeConnection : IDisposable
{
    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(25);
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(5);
    private static readonly int[] BackoffSeconds = [1, 2, 5, 10];
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    private readonly Func<Uri> _endpoint;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly Func<CancellationToken, ValueTask<SupabaseToken>> _getToken;
    private readonly Func<double> _jitter;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly List<Subscription> _subscriptions = [];
    private CancellationTokenSource? _running;
    private Session? _session;
    private SupabaseToken? _latest;
    private ITimer? _idle;
    private bool _disposed;
    private bool _outageLogged;

    public RealtimeConnection(
        Func<Uri> endpoint,
        Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Func<CancellationToken, ValueTask<SupabaseToken>> getToken,
        Func<double> jitter,
        TimeProvider time,
        ILogger logger)
    {
        _endpoint = endpoint;
        _connect = connect;
        _getToken = getToken;
        _jitter = jitter;
        _time = time;
        _logger = logger;
    }

    public IDisposable Subscribe(string schema, string table, IRealtimeSink sink)
    {
        var subscription = new Subscription(this, schema, table, sink);
        Session? session;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _subscriptions.Add(subscription);
            _idle?.Dispose();
            _idle = null;
            session = _session;
            if (_running is null)
            {
                _running = new CancellationTokenSource();
                var cancellation = _running;
                _ = Task.Run(() => RunAsync(cancellation.Token), CancellationToken.None);
            }
        }

        session?.Join(subscription);
        return subscription;
    }

    /// <summary>
    /// Hands the server a refreshed token. For another user the socket is replaced, so nothing the old user's
    /// subscriptions still deliver is accepted.
    /// </summary>
    public void UseToken(SupabaseToken token, bool isSameUser)
    {
        Session? session;
        lock (_gate)
        {
            _latest = token;
            session = _session;
            if (!isSameUser)
            {
                _session = null;
            }
        }

        if (isSameUser)
        {
            session?.PushToken(token);
        }
        else
        {
            session?.Abandon();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? running;
        lock (_gate)
        {
            _disposed = true;
            running = _running;
            _running = null;
            _idle?.Dispose();
            _subscriptions.Clear();
        }

        running?.Cancel();
    }

    private void Remove(Subscription subscription)
    {
        Session? session;
        lock (_gate)
        {
            if (!_subscriptions.Remove(subscription))
            {
                return;
            }

            session = _session;
            if (_subscriptions.Count == 0 && !_disposed)
            {
                // Moving between pages ends one page's subscriptions just before the next page's begin.
                _idle?.Dispose();
                _idle = _time.CreateTimer(static state => ((RealtimeConnection)state!).CloseIfIdle(), this, IdleTimeout, Timeout.InfiniteTimeSpan);
            }
        }

        session?.Leave(subscription);
    }

    private void CloseIfIdle()
    {
        CancellationTokenSource? running;
        lock (_gate)
        {
            if (_subscriptions.Count > 0)
            {
                return;
            }

            running = _running;
            _running = null;
            _session = null;
        }

        running?.Cancel();
    }

    private TimeSpan Backoff(int failures) =>
        TimeSpan.FromSeconds(BackoffSeconds[Math.Min(failures, BackoffSeconds.Length - 1)] * (0.5 + (_jitter() / 2)));

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            Session? session = null;
            try
            {
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var limit = _time.CreateTimer(static state => TryCancel((CancellationTokenSource)state!), opening, ReplyTimeout, Timeout.InfiniteTimeSpan);
                var token = await _getToken(opening.Token).ConfigureAwait(false);
                var socket = await _connect(_endpoint(), opening.Token).ConfigureAwait(false);
                Subscription[] subscriptions;
                lock (_gate)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        socket.Dispose();
                        return;
                    }

                    // The user may have changed while the socket opened.
                    session = new Session(this, socket, _latest ?? token);
                    _session = session;
                    subscriptions = [.. _subscriptions];
                }

                foreach (var subscription in subscriptions)
                {
                    session.Join(subscription);
                }

                await session.RunAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Whatever ended the connection, the answer is to connect again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (session is not { IsAbandoned: true } && !_outageLogged)
                {
                    _outageLogged = true;
                    LogLost(ex);
                }
            }
            finally
            {
                session?.Dispose();
            }

            Subscription[] affected;
            lock (_gate)
            {
                if (ReferenceEquals(_session, session))
                {
                    _session = null;
                }

                affected = [.. _subscriptions];
            }

            if (session is not null)
            {
                foreach (var subscription in affected)
                {
                    subscription.Sink.OnDown();
                }
            }

            if (session is { IsAbandoned: true })
            {
                failures = 0;
                continue;
            }

            failures = session is { WasLive: true } ? 0 : failures;
            try
            {
                await Task.Delay(Backoff(failures++), _time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void LogLost(Exception error) => SupabaseLog.ConnectionLost(_logger, error);

    private static void TryCancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal sealed class Subscription(RealtimeConnection owner, string schema, string table, IRealtimeSink sink) : IDisposable
    {
        public string Schema => schema;

        public string Table => table;

        public IRealtimeSink Sink => sink;

        public bool IsRefused { get; set; }

        public void Dispose() => owner.Remove(this);
    }

    /// <summary>One attempt to join a subscription's channel. Each has a topic of its own, so late messages for an old one match nothing.</summary>
    private sealed class ChannelJoin(Subscription subscription, string joinRef)
    {
        public Subscription Subscription => subscription;

        public string Ref => joinRef;

        public string Topic { get; } = "realtime:liveset-" + Guid.NewGuid().ToString("N");

        public bool IsReplied { get; set; }

        public bool IsLive { get; set; }

        public List<long> Ids { get; } = [];

        public ITimer? Deadline { get; set; }
    }

    /// <summary>One open socket.</summary>
    private sealed class Session(RealtimeConnection owner, WebSocket socket, SupabaseToken token) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Dictionary<string, ChannelJoin> _joins = new(StringComparer.Ordinal);
        private readonly Dictionary<Subscription, int> _failures = [];
        private readonly CancellationTokenSource _closed = new();
        private SupabaseToken _token = token;
        private string? _heartbeat;
        private long _ref;
        private bool _isClosed;

        public bool IsAbandoned { get; private set; }

        public bool WasLive { get; private set; }

        public void Abandon()
        {
            IsAbandoned = true;
            TryCancel(_closed);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _isClosed = true;
                foreach (var join in _joins.Values)
                {
                    join.Deadline?.Dispose();
                }

                _joins.Clear();
            }

            TryCancel(_closed);
            _outgoing.Writer.TryComplete();
            socket.Dispose();
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
            Task[] loops = [ReceiveAsync(linked.Token), SendAsync(linked.Token), HeartbeatAsync(linked.Token)];
            try
            {
                var first = await Task.WhenAny(loops).ConfigureAwait(false);
                await first.ConfigureAwait(false);
            }
            finally
            {
                TryCancel(_closed);
                foreach (var loop in loops)
                {
                    try
                    {
                        await loop.ConfigureAwait(false);
                    }
#pragma warning disable CA1031 // The first failure is the one that counts.
                    catch (Exception)
#pragma warning restore CA1031
                    {
                    }
                }
            }
        }

        public void Join(Subscription subscription)
        {
            ChannelJoin join;
            lock (_gate)
            {
                if (_isClosed || subscription.IsRefused || _joins.Values.Any(j => ReferenceEquals(j.Subscription, subscription)))
                {
                    return;
                }

                join = new ChannelJoin(subscription, NextRef());
                _joins.Add(join.Topic, join);
                join.Deadline = owner._time.CreateTimer(_ => Retry(join), null, ReplyTimeout, Timeout.InfiniteTimeSpan);
                Post(join.Topic, "phx_join", join.Ref, join.Ref, writer =>
                {
                    writer.WriteStartObject("config");
                    writer.WriteStartObject("broadcast");
                    writer.WriteBoolean("ack", false);
                    writer.WriteBoolean("self", false);
                    writer.WriteEndObject();
                    writer.WriteStartObject("presence");
                    writer.WriteBoolean("enabled", false);
                    writer.WriteEndObject();
                    writer.WriteStartArray("postgres_changes");
                    writer.WriteStartObject();
                    writer.WriteString("event", "*");
                    writer.WriteString("schema", subscription.Schema);
                    writer.WriteString("table", subscription.Table);
                    writer.WriteEndObject();
                    writer.WriteEndArray();
                    writer.WriteBoolean("private", false);
                    writer.WriteEndObject();
                    if (_token.Value is { } value)
                    {
                        writer.WriteString("access_token", value);
                    }
                });
            }
        }

        public void Leave(Subscription subscription)
        {
            lock (_gate)
            {
                if (_joins.Values.FirstOrDefault(j => ReferenceEquals(j.Subscription, subscription)) is { } join)
                {
                    Drop(join);
                }
            }
        }

        public void PushToken(SupabaseToken token)
        {
            lock (_gate)
            {
                if (string.Equals(_token.Value, token.Value, StringComparison.Ordinal))
                {
                    return;
                }

                _token = token;
                if (token.Value is not { } value)
                {
                    return;
                }

                foreach (var join in _joins.Values)
                {
                    Post(join.Topic, "access_token", join.Ref, NextRef(), writer => writer.WriteString("access_token", value));
                }
            }
        }

        private void Drop(ChannelJoin join)
        {
            join.Deadline?.Dispose();
            if (_joins.Remove(join.Topic))
            {
                Post(join.Topic, "phx_leave", join.Ref, NextRef(), static _ => { });
            }
        }

        /// <summary>Leaves a channel that failed and joins again after a while.</summary>
        private void Retry(ChannelJoin join)
        {
            int failures;
            lock (_gate)
            {
                if (_isClosed || !_joins.ContainsKey(join.Topic))
                {
                    return;
                }

                Drop(join);
                failures = join.IsLive ? 0 : _failures.GetValueOrDefault(join.Subscription);
                _failures[join.Subscription] = failures + 1;
            }

            join.Subscription.Sink.OnDown();
            _ = RejoinAsync(join.Subscription, failures);
        }

        private async Task RejoinAsync(Subscription subscription, int failures)
        {
            try
            {
                await Task.Delay(owner.Backoff(failures), owner._time, _closed.Token).ConfigureAwait(false);

                // The old token may be why the channel closed.
                await owner._getToken(_closed.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
#pragma warning disable CA1031 // The app's token provider failed; the server decides what the last token is worth.
            catch (Exception)
#pragma warning restore CA1031
            {
            }

            bool isWanted;
            lock (owner._gate)
            {
                isWanted = owner._subscriptions.Contains(subscription);
            }

            if (isWanted)
            {
                Join(subscription);
            }
        }

        private void Refuse(ChannelJoin join, SupabaseException error)
        {
            lock (_gate)
            {
                Drop(join);
                join.Subscription.IsRefused = true;
            }

            join.Subscription.Sink.OnRefused(error);
        }

        private string NextRef() => (++_ref).ToString(System.Globalization.CultureInfo.InvariantCulture);

        private void Post(string topic, string name, string? joinRef, string reference, Action<Utf8JsonWriter> writePayload)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("topic", topic);
                writer.WriteString("event", name);
                writer.WriteStartObject("payload");
                writePayload(writer);
                writer.WriteEndObject();
                writer.WriteString("ref", reference);
                if (joinRef is not null)
                {
                    writer.WriteString("join_ref", joinRef);
                }

                writer.WriteEndObject();
            }

            _outgoing.Writer.TryWrite(buffer.WrittenSpan.ToArray());
        }

        private async Task SendAsync(CancellationToken cancellationToken)
        {
            await foreach (var message in _outgoing.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task HeartbeatAsync(CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(HeartbeatInterval, owner._time);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (_heartbeat is not null)
                    {
                        throw new SupabaseException("Supabase Realtime stopped answering.");
                    }

                    _heartbeat = NextRef();
                    Post("phoenix", "heartbeat", null, _heartbeat, static _ => { });
                }

                try
                {
                    // Pushes the token to the channels if the app has a new one.
                    await owner._getToken(cancellationToken).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // The app's token provider failed; ask again with the next heartbeat.
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                }
            }
        }

        private async Task ReceiveAsync(CancellationToken cancellationToken)
        {
            var buffer = new ArrayBufferWriter<byte>(16 * 1024);
            while (true)
            {
                buffer.ResetWrittenCount();
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.GetMemory(8 * 1024), cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        throw new SupabaseException("Supabase Realtime closed the connection.");
                    }

                    buffer.Advance(result.Count);
                    if (buffer.WrittenCount > MaxMessageBytes)
                    {
                        throw new SupabaseException("Supabase Realtime sent a message that is too large.");
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    using var message = JsonDocument.Parse(buffer.WrittenMemory);
                    cancellationToken.ThrowIfCancellationRequested();
                    Handle(message.RootElement);
                }
            }
        }

        private void Handle(JsonElement message)
        {
            var topic = Text(message, "topic");
            var name = Text(message, "event");
            var reference = Text(message, "ref");
            if (topic is null || name is null || !message.TryGetProperty("payload", out var payload))
            {
                return;
            }

            ChannelJoin? join;
            lock (_gate)
            {
                if (reference is not null && reference == _heartbeat)
                {
                    _heartbeat = null;
                    return;
                }

                if (!_joins.TryGetValue(topic, out join))
                {
                    return;
                }
            }

            switch (name)
            {
                case "phx_reply" when reference == join.Ref:
                    HandleJoinReply(join, payload);
                    break;
                case "system":
                    HandleSystem(join, payload);
                    break;
                case "postgres_changes":
                    HandleChange(join, payload);
                    break;
                case "phx_error" or "phx_close":
                    Retry(join);
                    break;
            }
        }

        private void HandleJoinReply(ChannelJoin join, JsonElement payload)
        {
            payload.TryGetProperty("response", out var response);
            if (Text(payload, "status") == "ok")
            {
                join.IsReplied = true;
                if (response.ValueKind == JsonValueKind.Object
                    && response.TryGetProperty("postgres_changes", out var changes)
                    && changes.ValueKind == JsonValueKind.Array)
                {
                    foreach (var change in changes.EnumerateArray())
                    {
                        if (change.TryGetProperty("id", out var id) && id.TryGetInt64(out var value))
                        {
                            join.Ids.Add(value);
                        }
                    }
                }

                // The server subscribes after it replies, and says so in a system message.
                join.Deadline?.Change(ConfirmTimeout, Timeout.InfiniteTimeSpan);
                return;
            }

            var reason = Text(response, "reason") ?? "unknown reason";
            if (IsHopeless(reason))
            {
                Refuse(join, new SupabaseException($"Supabase Realtime refused the subscription to {Name(join)}: {reason}"));
            }
            else
            {
                Retry(join);
            }
        }

        private void HandleSystem(ChannelJoin join, JsonElement payload)
        {
            if (Text(payload, "extension") != "postgres_changes")
            {
                // An error here is followed by phx_close, which joins again.
                return;
            }

            if (Text(payload, "status") == "ok")
            {
                join.Deadline?.Dispose();
                join.IsLive = true;
                WasLive = true;
                owner._outageLogged = false;
                lock (_gate)
                {
                    _failures.Remove(join.Subscription);
                }

                join.Subscription.Sink.OnLive();
                return;
            }

            // The server retries its other errors itself, but not a table it can't find in the publication.
            var text = Text(payload, "message") ?? string.Empty;
            if (text.StartsWith("Unable to subscribe to changes with given parameters", StringComparison.Ordinal))
            {
                Refuse(join, new SupabaseException(
                    $"Supabase Realtime can't report changes to {Name(join)}. Add the table to the publication: " +
                    $"alter publication supabase_realtime add table {join.Subscription.Schema}.{join.Subscription.Table}; " +
                    "and check that the user's role may select from it. The server said: " + text));
            }
        }

        private void HandleChange(ChannelJoin join, JsonElement payload)
        {
            if (!payload.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (payload.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array && join.IsReplied)
            {
                var isOurs = false;
                foreach (var id in ids.EnumerateArray())
                {
                    isOurs |= id.TryGetInt64(out var value) && join.Ids.Contains(value);
                }

                if (!isOurs)
                {
                    // The server and this client disagree about what the channel is subscribed to.
                    Retry(join);
                    return;
                }
            }

            join.Subscription.Sink.OnChange(data);
        }

        private static string Name(ChannelJoin join) => $"{join.Subscription.Schema}.{join.Subscription.Table}";

        // The code in front of the reason. Everything else (rate limits, a restart, an expired token) can pass.
        private static bool IsHopeless(string reason) =>
            reason.StartsWith("Unauthorized", StringComparison.Ordinal)
            || reason.StartsWith("MalformedJWT", StringComparison.Ordinal)
            || reason.StartsWith("JwtSignatureError", StringComparison.Ordinal)
            || reason.StartsWith("TenantNotFound", StringComparison.Ordinal)
            || reason.StartsWith("PrivateOnly", StringComparison.Ordinal)
            || reason.StartsWith("RealtimeDisabled", StringComparison.Ordinal);

        private static string? Text(JsonElement json, string name) =>
            json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }
}
