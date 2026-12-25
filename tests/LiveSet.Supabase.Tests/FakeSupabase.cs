using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace LiveSet.Supabase.Tests;

/// <summary>One request as PostgREST got it.</summary>
internal sealed record FakeRequest(string Method, string Path, IReadOnlyDictionary<string, string> Query, string? Prefer, string? User, string? ApiKey, string? Bearer, JsonNode? Body)
{
    /// <summary>The path and query as sent, percent-encoded.</summary>
    public string Url { get; init; } = "";

    public string? Filter => Query.GetValueOrDefault("and");

    /// <summary>Whether it is a read by key, a page of the table, or something else is up to the filter.</summary>
    public bool IsRead => Method == "GET";

    public bool ReadsKeys => IsRead && Filter is { } filter && (filter.StartsWith("(id.eq.", StringComparison.Ordinal) || filter.StartsWith("(id.in.", StringComparison.Ordinal));
}

/// <summary>A request the test holds. The database is looked at when <see cref="Run"/> is called, and the answer sent by <see cref="Release"/>.</summary>
internal sealed class HeldRequest(FakeRequest request)
{
    private readonly TaskCompletionSource _run = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ran = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeRequest Request { get; private set; } = request;

    public Task Arrived => _arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

    internal Task RunAsync => _run.Task;

    internal Task ReleaseAsync => _release.Task;

    internal void Arrive(FakeRequest request)
    {
        Request = request;
        _arrived.TrySetResult();
    }

    internal void Ran() => _ran.TrySetResult();

    public async Task Run()
    {
        await Arrived;
        _run.TrySetResult();
        await _ran.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public async Task Release()
    {
        await Run();
        _release.TrySetResult();
    }
}

/// <summary>
/// PostgREST and Supabase Realtime in memory, over one database. Rows with an <c>owner</c> column are visible to that
/// user only. The test decides when requests run and when events are sent.
/// </summary>
internal sealed class FakeSupabase : HttpMessageHandler
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<JsonObject>> _tables = [];
    private readonly List<(Func<FakeRequest, bool> Match, HeldRequest Held)> _holds = [];
    private readonly List<FakeSocket> _sockets = [];
    private readonly Queue<(string Table, JsonObject Data)> _heldEvents = [];

    public ConcurrentQueue<FakeRequest> Requests { get; } = [];

    public int MaxRows { get; set; } = 1000;

    public bool CountsRows { get; set; } = true;

    /// <summary>The key columns of tables whose key is not <c>id</c>.</summary>
    public Dictionary<string, string[]> KeyColumns { get; } = [];

    /// <summary>What the planner expects a read to match. Reported when there are more matches than <see cref="MaxRows"/>.</summary>
    public int? EstimatedRows { get; set; }

    /// <summary>Keeps events back until <see cref="SendEvents"/>, as a slow replication poller would.</summary>
    public bool HoldEvents { get; set; }

    /// <summary>Whether a join is confirmed by itself.</summary>
    public bool ConfirmsJoins { get; set; } = true;

    public bool AnswersHeartbeats { get; set; } = true;

    public bool RefusesConnections { get; set; }

    public HashSet<string> Unpublished { get; } = [];

    /// <summary>Runs before a request; a result is sent instead of the real answer.</summary>
    public Func<FakeRequest, HttpResponseMessage?>? Intercept { get; set; }

    public int Connections { get; private set; }

    public IReadOnlyList<FakeSocket> OpenSockets
    {
        get
        {
            lock (_gate)
            {
                return [.. _sockets.Where(s => s.IsOpen)];
            }
        }
    }

    public FakeSocket Socket => OpenSockets.Single();

    // ---- database ---------------------------------------------------------------------------------------------------

    public void Set(string table, params ReadOnlySpan<JsonObject> rows)
    {
        lock (_gate)
        {
            foreach (var row in rows)
            {
                Table(table).Add(row);
            }
        }
    }

    public List<JsonObject> Read(string table, Func<JsonObject, bool> match)
    {
        lock (_gate)
        {
            return [.. Table(table).Where(match).Select(r => (JsonObject)r.DeepClone())];
        }
    }

    public JsonObject? Find(string table, int id)
    {
        lock (_gate)
        {
            return Table(table).Find(r => r["id"]!.GetValue<int>() == id);
        }
    }

    /// <summary>A commit by someone else.</summary>
    public void Insert(string table, JsonObject row, bool isReported = true)
    {
        lock (_gate)
        {
            Table(table).Add(row);
            if (isReported)
            {
                Report(table, "INSERT", row, null);
            }
        }
    }

    public void Update(string table, int id, Action<JsonObject> change, bool isReported = true)
    {
        lock (_gate)
        {
            var row = Table(table).Single(r => r["id"]!.GetValue<int>() == id);
            change(row);
            if (isReported)
            {
                Report(table, "UPDATE", row, new JsonObject { ["id"] = id });
            }
        }
    }

    public void Delete(string table, int id, bool isReported = true)
    {
        lock (_gate)
        {
            Table(table).RemoveAll(r => r["id"]!.GetValue<int>() == id);
            if (isReported)
            {
                Report(table, "DELETE", null, new JsonObject { ["id"] = id });
            }
        }
    }

    /// <summary>A change by someone else to the rows that match.</summary>
    public void Update(string table, Func<JsonObject, bool> match, Action<JsonObject> change)
    {
        lock (_gate)
        {
            foreach (var row in Table(table).Where(match))
            {
                var old = KeyOf(table, row);
                change(row);
                Report(table, "UPDATE", row, old);
            }
        }
    }

    /// <summary>A delete by someone else of the rows that match.</summary>
    public void Delete(string table, Func<JsonObject, bool> match)
    {
        lock (_gate)
        {
            foreach (var row in Table(table).Where(match).ToList())
            {
                Table(table).Remove(row);
                Report(table, "DELETE", null, KeyOf(table, row));
            }
        }
    }

    private JsonObject KeyOf(string table, JsonObject row) =>
        new(KeyColumns.GetValueOrDefault(table, ["id"]).Select(c => KeyValuePair.Create(c, row[c]?.DeepClone())));

    private List<JsonObject> Table(string name) => _tables.TryGetValue(name, out var rows) ? rows : _tables[name] = [];

    private static bool CanSee(JsonObject row, string? user) =>
        !row.TryGetPropertyValue("owner", out var owner) || owner is null || owner.GetValue<string>() == user;

    // ---- events -----------------------------------------------------------------------------------------------------

    private void Report(string table, string type, JsonObject? record, JsonObject? old)
    {
        var data = new JsonObject
        {
            ["schema"] = "public",
            ["table"] = table,
            ["commit_timestamp"] = "2026-01-01T00:00:00.000Z",
            ["type"] = type,
            ["columns"] = new JsonArray(),
            ["record"] = record?.DeepClone() ?? new JsonObject(),
            ["old_record"] = old,
            ["errors"] = null,
        };
        if (HoldEvents)
        {
            _heldEvents.Enqueue((table, data));
        }
        else
        {
            Send(table, data);
        }
    }

    public void SendEvents(int count = int.MaxValue)
    {
        lock (_gate)
        {
            while (count-- > 0 && _heldEvents.TryDequeue(out var held))
            {
                Send(held.Table, held.Data);
            }
        }
    }

    public void Send(string table, JsonObject data)
    {
        lock (_gate)
        {
            foreach (var socket in _sockets.Where(s => s.IsOpen))
            {
                foreach (var join in socket.Joins.Values.Where(j => j.IsConfirmed && j.Table == table))
                {
                    // Deletes aren't checked against the policies; a row the user can't see isn't mentioned at all.
                    if (data["type"]!.GetValue<string>() == "DELETE" || CanSee(data["record"]!.AsObject(), join.User))
                    {
                        socket.Push(join.Topic, "postgres_changes", new JsonObject { ["ids"] = new JsonArray(join.Id), ["data"] = data.DeepClone() });
                    }
                }
            }
        }
    }

    // ---- WebSocket --------------------------------------------------------------------------------------------------

    public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            Connections++;
            if (RefusesConnections)
            {
                throw new WebSocketException("The server is unavailable.");
            }

            var socket = new FakeSocket(this, uri);
            _sockets.Add(socket);
            return Task.FromResult<WebSocket>(socket);
        }
    }

    // ---- PostgREST --------------------------------------------------------------------------------------------------

    /// <summary>Holds the next request that matches.</summary>
    public HeldRequest Hold(Func<FakeRequest, bool> match)
    {
        var held = new HeldRequest(null!);
        lock (_gate)
        {
            _holds.Add((match, held));
        }

        return held;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var query = message.RequestUri!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        var body = message.Content is null ? null : await message.Content.ReadAsStringAsync(cancellationToken);
        var bearer = message.Headers.Authorization?.Parameter;
        var request = new FakeRequest(
            message.Method.Method,
            message.RequestUri.AbsolutePath["/rest/v1/".Length..],
            query,
            message.Headers.TryGetValues("Prefer", out var prefer) ? prefer.Single() : null,
            bearer is null or "legacy.anon.key" ? null : Jwt.User(bearer),
            message.Headers.TryGetValues("apikey", out var apiKey) ? apiKey.Single() : null,
            bearer,
            string.IsNullOrEmpty(body) ? null : JsonNode.Parse(body))
        {
            Url = message.RequestUri.PathAndQuery,
        };
        Requests.Enqueue(request);
        HeldRequest? held = null;
        lock (_gate)
        {
            var index = _holds.FindIndex(h => h.Match(request));
            if (index >= 0)
            {
                held = _holds[index].Held;
                _holds.RemoveAt(index);
            }
        }

        if (held is not null)
        {
            held.Arrive(request);
            await held.RunAsync.WaitAsync(cancellationToken);
        }

        HttpResponseMessage response;
        try
        {
            response = Intercept?.Invoke(request) ?? Execute(request);
        }
        catch (FormatException ex)
        {
            response = Error(HttpStatusCode.BadRequest, "PGRST100", ex.Message);
        }

        if (held is not null)
        {
            held.Ran();
            await held.ReleaseAsync.WaitAsync(cancellationToken);
        }

        return response;
    }

    private HttpResponseMessage Execute(FakeRequest request)
    {
        lock (_gate)
        {
            var rows = Table(request.Path);
            var filter = request.Filter is { } text ? FakeFilter.Parse(text) : _ => true;
            var matches = rows.Where(r => CanSee(r, request.User) && filter(r)).ToList();
            switch (request.Method)
            {
                case "GET":
                {
                    matches.Sort(FakeFilter.Order(request.Query["order"]));
                    var offset = int.Parse(request.Query.GetValueOrDefault("offset", "0"));
                    var limit = Math.Min(MaxRows, int.Parse(request.Query["limit"]));
                    int? total = !CountsRows || request.Prefer?.Contains("count=estimated") != true ? null
                        : matches.Count <= MaxRows ? matches.Count
                        : Math.Max(MaxRows + 1, EstimatedRows ?? matches.Count);
                    if (offset > total)
                    {
                        return Error(HttpStatusCode.RequestedRangeNotSatisfiable, "PGRST103", "Requested range not satisfiable");
                    }

                    var page = matches.Skip(offset).Take(limit).ToList();
                    var response = Json(HttpStatusCode.OK, page);
                    response.Content.Headers.TryAddWithoutValidation(
                        "Content-Range", (page.Count == 0 ? "*" : $"{offset}-{offset + page.Count - 1}") + "/" + (total?.ToString() ?? "*"));
                    return response;
                }

                case "POST":
                {
                    var added = (request.Body is JsonArray many ? many.Select(n => n!.AsObject()) : [request.Body!.AsObject()])
                        .Select(n => (JsonObject)n.DeepClone()).ToList();
                    if (request.Prefer?.Contains("resolution=merge-duplicates") == true)
                    {
                        return Upsert(request, rows, added);
                    }

                    foreach (var row in added)
                    {
                        if (rows.Exists(r => JsonNode.DeepEquals(KeyOf(request.Path, r), KeyOf(request.Path, row))))
                        {
                            return Error(HttpStatusCode.Conflict, "23505", "duplicate key value violates unique constraint \"todos_pkey\"");
                        }

                        FillDefaults(row);
                        rows.Add(row);
                        Report(request.Path, "INSERT", row, null);
                    }

                    return Json(HttpStatusCode.Created, added);
                }

                case "PATCH":
                {
                    foreach (var row in matches)
                    {
                        foreach (var (name, value) in request.Body!.AsObject())
                        {
                            row[name] = value?.DeepClone();
                        }

                        if (row["version"] is { } version)
                        {
                            row["version"] = version.GetValue<int>() + 1;
                        }

                        Report(request.Path, "UPDATE", row, KeyOf(request.Path, row));
                    }

                    return Json(HttpStatusCode.OK, matches);
                }

                case "DELETE":
                    foreach (var row in matches)
                    {
                        rows.Remove(row);
                        Report(request.Path, "DELETE", null, KeyOf(request.Path, row));
                    }

                    return Json(HttpStatusCode.OK, matches);
                default:
                    return Error(HttpStatusCode.MethodNotAllowed, "PGRST117", "Unsupported HTTP method");
            }
        }
    }

    /// <summary>INSERT ... ON CONFLICT (key) DO UPDATE SET each column that was sent.</summary>
    private HttpResponseMessage Upsert(FakeRequest request, List<JsonObject> rows, List<JsonObject> sent)
    {
        var target = request.Query["on_conflict"].Split(',').Select(c => c.Trim('"'));
        if (!target.SequenceEqual(KeyColumns.GetValueOrDefault(request.Path) ?? ["id"]))
        {
            return Error(HttpStatusCode.BadRequest, "42P10", "there is no unique or exclusion constraint matching the ON CONFLICT specification");
        }

        var saved = new List<JsonObject>();
        foreach (var row in sent)
        {
            if (rows.Find(r => JsonNode.DeepEquals(KeyOf(request.Path, r), KeyOf(request.Path, row))) is not { } existing)
            {
                FillDefaults(row);
                rows.Add(row);
                saved.Add(row);
                Report(request.Path, "INSERT", row, null);
                continue;
            }

            if (!CanSee(existing, request.User))
            {
                return Error(HttpStatusCode.Forbidden, "42501", "new row violates row-level security policy (USING expression)");
            }

            foreach (var (name, value) in row)
            {
                existing[name] = value?.DeepClone();
            }

            existing["version"] = existing["version"]!.GetValue<int>() + 1;
            saved.Add(existing);
            Report(request.Path, "UPDATE", existing, KeyOf(request.Path, existing));
        }

        return Json(HttpStatusCode.OK, saved);
    }

    private static void FillDefaults(JsonObject row)
    {
        foreach (var column in (string[])["title", "project_id", "done", "note", "version"])
        {
            row.TryAdd(column, column switch { "version" => 1, "project_id" => 0, "done" => false, _ => null });
        }
    }

    /// <summary>An answer with these rows.</summary>
    public static HttpResponseMessage Rows(IEnumerable<JsonObject> rows) => Json(HttpStatusCode.OK, rows);

    private static HttpResponseMessage Json(HttpStatusCode status, IEnumerable<JsonObject> rows) =>
        new(status) { Content = new StringContent(new JsonArray([.. rows.Select(r => r.DeepClone())]).ToJsonString(), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(HttpStatusCode status, string code, string message) =>
        new(status)
        {
            Content = new StringContent(
                new JsonObject { ["code"] = code, ["message"] = message, ["details"] = null, ["hint"] = null }.ToJsonString(), Encoding.UTF8, "application/json"),
        };

    // Shared by every HttpClient the factory makes.
    protected override void Dispose(bool disposing)
    {
    }
}

internal sealed class FakeJoin
{
    public required string Topic { get; init; }

    public required string Table { get; init; }

    public required string Ref { get; init; }

    public required int Id { get; init; }

    public string? User { get; set; }

    public bool IsConfirmed { get; set; }
}

/// <summary>The client's end of a socket whose server is <see cref="FakeSupabase"/>.</summary>
internal sealed class FakeSocket(FakeSupabase server, Uri uri) : WebSocket
{
    private static int s_ids;
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
    private WebSocketState _state = WebSocketState.Open;

    public Uri Uri => uri;

    public Dictionary<string, FakeJoin> Joins { get; } = [];

    /// <summary>Every message the client sent: event and payload.</summary>
    public ConcurrentQueue<(string Event, JsonObject Payload)> Received { get; } = [];

    public bool IsOpen => _state == WebSocketState.Open;

    public override WebSocketState State => _state;

    public override WebSocketCloseStatus? CloseStatus => null;

    public override string? CloseStatusDescription => null;

    public override string? SubProtocol => null;

    public void Push(string topic, string name, JsonNode payload, string? reference = null) =>
        _incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(
            new JsonObject { ["topic"] = topic, ["event"] = name, ["payload"] = payload, ["ref"] = reference, ["join_ref"] = null }.ToJsonString()));

    public void Confirm(string table)
    {
        foreach (var join in Joins.Values.Where(j => j.Table == table))
        {
            Confirm(join);
        }
    }

    private void Confirm(FakeJoin join)
    {
        join.IsConfirmed = true;
        Push(join.Topic, "system", new JsonObject { ["channel"] = join.Topic, ["extension"] = "postgres_changes", ["status"] = "ok", ["message"] = "Subscribed to PostgreSQL" });
    }

    /// <summary>The connection breaks.</summary>
    public void Drop()
    {
        _state = WebSocketState.Aborted;
        _incoming.Writer.TryComplete(new WebSocketException("The remote party closed the WebSocket connection without completing the close handshake."));
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        var message = JsonNode.Parse(buffer.AsSpan())!.AsObject();
        var topic = message["topic"]!.GetValue<string>();
        var name = message["event"]!.GetValue<string>();
        var payload = message["payload"]!.AsObject();
        var reference = message["ref"]!.GetValue<string>();
        lock (Joins)
        {
            switch (name)
            {
                case "heartbeat" when server.AnswersHeartbeats:
                    Push(topic, "phx_reply", new JsonObject { ["status"] = "ok", ["response"] = new JsonObject() }, reference);
                    break;
                case "phx_join":
                    var change = payload["config"]!["postgres_changes"]![0]!;
                    var join = new FakeJoin
                    {
                        Topic = topic,
                        Table = change["table"]!.GetValue<string>(),
                        Ref = reference,
                        Id = Interlocked.Increment(ref s_ids),
                        User = Jwt.User(payload["access_token"]?.GetValue<string>()),
                    };
                    Joins.Add(topic, join);
                    var config = (JsonObject)change.DeepClone();
                    config["id"] = join.Id;
                    Push(topic, "phx_reply", new JsonObject { ["status"] = "ok", ["response"] = new JsonObject { ["postgres_changes"] = new JsonArray(config) } }, reference);
                    if (server.Unpublished.Contains(join.Table))
                    {
                        Push(topic, "system", new JsonObject
                        {
                            ["extension"] = "postgres_changes",
                            ["status"] = "error",
                            ["message"] = "Unable to subscribe to changes with given parameters. Please check Realtime is enabled for the given connect parameters: [event: *]",
                        });
                    }
                    else if (server.ConfirmsJoins)
                    {
                        Confirm(join);
                    }

                    break;
                case "phx_leave":
                    Joins.Remove(topic);
                    break;
                case "access_token":
                    Joins[topic].User = Jwt.User(payload["access_token"]?.GetValue<string>());

                    // The server subscribes again with the new claims.
                    Confirm(Joins[topic]);
                    break;
            }
        }

        Received.Enqueue((name, payload));
        return Task.CompletedTask;
    }

    private byte[]? _rest;

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        var message = _rest ?? await _incoming.Reader.ReadAsync(cancellationToken);

        // In pieces, as a large message arrives.
        var count = Math.Min(Math.Min(buffer.Count, 300), message.Length);
        message.AsSpan(0, count).CopyTo(buffer);
        _rest = count < message.Length ? message[count..] : null;
        return new WebSocketReceiveResult(count, WebSocketMessageType.Text, _rest is null);
    }

    public override void Abort() => Drop();

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

    public override void Dispose()
    {
        _state = WebSocketState.Closed;
        _incoming.Writer.TryComplete();
    }
}

internal static class Jwt
{
    public static string For(string user, int version = 1, string extra = "")
    {
        static string Encode(string json) => System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
        return $"{Encode("""{"alg":"none"}""")}.{Encode($$"""{"sub":"{{user}}","role":"authenticated","exp":{{1_900_000_000 + version}}{{extra}}}""")}.sig";
    }

    public static string? User(string? token) =>
        token?.Split('.') is { Length: 3 } parts
            ? JsonNode.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]))!["sub"]!.GetValue<string>()
            : null;
}
