using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Landbridge.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Landbridge.Runner;

public sealed class RunnerBusClient : IAsyncDisposable
{
    public static readonly ActivitySource ActivitySource = new("Landbridge.Runner");

    private readonly HttpClient _http;
    private readonly string _accessToken;
    private readonly Dictionary<string, IRunnerModule> _modules;
    private readonly ILogger<RunnerBusClient> _logger;
    private readonly Func<TimeSpan> _resolveHeartbeatInterval;
    private readonly Channel<RunnerOutboundEvent> _outbound = Channel.CreateUnbounded<RunnerOutboundEvent>();
    private string? _pendingLabelUpdate;
    private string? _authoritativeLabel;
    private string? _authoritativeRunnerId;
    private long _ackedSeq;

    public RunnerBusClient(
        HttpClient http,
        string accessToken,
        IEnumerable<IRunnerModule> modules,
        ILogger<RunnerBusClient>? logger = null,
        string? initialLabelOverride = null,
        Func<TimeSpan>? resolveHeartbeatInterval = null)
    {
        _http = http;
        _accessToken = accessToken;
        _modules = modules.ToDictionary(m => m.ModuleName, StringComparer.OrdinalIgnoreCase);
        _logger = logger ?? NullLogger<RunnerBusClient>.Instance;
        _pendingLabelUpdate = string.IsNullOrWhiteSpace(initialLabelOverride) ? null : initialLabelOverride.Trim();
        _resolveHeartbeatInterval = resolveHeartbeatInterval ?? (() => RunnerRuntimeConfig.DefaultHeartbeatInterval);
    }

    public Guid? AuthoritativeRunnerId =>
        Guid.TryParse(Volatile.Read(ref _authoritativeRunnerId), out var id) ? id : null;

    public string? AuthoritativeLabel => Volatile.Read(ref _authoritativeLabel);

    public Dictionary<string, JsonElement> CollectCapabilities()
    {
        var dict = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, mod) in _modules)
        {
            dict[name] = mod.GetCapabilities();
        }

        return dict;
    }

    public async Task<string?> SyncInitialStateAsync(CancellationToken ct)
    {
        await PostOutboxBatchAsync([], includeCapabilities: true, ct);
        return AuthoritativeLabel;
    }

    public async Task RunAsync(CancellationToken ct, bool skipInitialSync = false)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;

        // Immediately send initial capability heartbeat so Fleet UI shows capabilities right away.
        if (!skipInitialSync)
        {
            await PostOutboxBatchAsync([], includeCapabilities: true, token);
        }

        var flushLoop = FlushOutboxLoopAsync(token);
        var inboxLoop = ReadInboxLoopAsync(token);

        await Task.WhenAny(flushLoop, inboxLoop);
        await linked.CancelAsync();
        try
        {
            await Task.WhenAll(flushLoop, inboxLoop);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private async Task ReadInboxLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cursor = Interlocked.Read(ref _ackedSeq);
                using var req = new HttpRequestMessage(HttpMethod.Get, $"runner/inbox?after_seq={cursor}");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
                req.Headers.Accept.ParseAdd("text/event-stream");

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                var parser = SseParser.Create(stream);

                await foreach (var item in parser.EnumerateAsync(ct))
                {
                    if (string.IsNullOrWhiteSpace(item.Data))
                    {
                        continue;
                    }

                    var envelope = JsonSerializer.Deserialize(item.Data, LandbridgeJsonContext.Default.RunnerEnvelope);
                    if (envelope is null)
                    {
                        continue;
                    }

                    await DispatchEnvelopeToModuleAsync(envelope, ct);
                    Interlocked.Exchange(ref _ackedSeq, Math.Max(Interlocked.Read(ref _ackedSeq), envelope.Seq));

                    // Trigger outbox ack promptly
                    await PostOutboxBatchAsync([], includeCapabilities: false, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Runner inbox stream disconnected; reconnecting in 1s");
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    private async Task DispatchEnvelopeToModuleAsync(RunnerEnvelope envelope, CancellationToken ct)
    {
        var resolvedRunnerId = AuthoritativeRunnerId ?? envelope.RunnerId;
        if (resolvedRunnerId != Guid.Empty)
        {
            Volatile.Write(ref _authoritativeRunnerId, resolvedRunnerId.ToString());
        }

        ActivityContext parentCtx = default;
        if (!string.IsNullOrEmpty(envelope.Traceparent))
        {
            ActivityContext.TryParse(envelope.Traceparent, null, out parentCtx);
        }

        using var activity = ActivitySource.StartActivity(
            $"runner.handle.{envelope.Type}",
            ActivityKind.Consumer,
            parentCtx);
        activity?.SetTag("landbridge.runner_id", resolvedRunnerId.ToString());
        activity?.SetTag("landbridge.source_node", "server");
        activity?.SetTag("landbridge.target_node", $"runner:{resolvedRunnerId}");
        if (envelope.Payload.ValueKind == JsonValueKind.Object &&
            envelope.Payload.TryGetProperty("session_id", out var sidProp) &&
            sidProp.ValueKind == JsonValueKind.String)
        {
            activity?.SetTag("landbridge.session_id", sidProp.GetString());
        }

        if (!_modules.TryGetValue(envelope.Module, out var module))
        {
            _logger.LogWarning("Runner {RunnerId} has no module '{Module}' for envelope {Seq}", resolvedRunnerId, envelope.Module, envelope.Seq);
            return;
        }

        var ctx = new RunnerModuleContext(resolvedRunnerId, module.ModuleName, _outbound.Writer);
        await module.HandleEnvelopeAsync(envelope, ctx, ct);

        if (activity is not null)
        {
            activity.Stop();
            _ = ShipSpanBestEffortAsync(activity);
        }
    }

    private async Task FlushOutboxLoopAsync(CancellationToken ct)
    {
        var buffer = new List<RunnerOutboundEvent>(32);
        var currentInterval = NormalizeHeartbeatInterval(_resolveHeartbeatInterval());
        var heartbeatTimer = new PeriodicTimer(currentInterval);
        try
        {
            var waitRead = _outbound.Reader.WaitToReadAsync(ct).AsTask();
            var waitTick = heartbeatTimer.WaitForNextTickAsync(ct).AsTask();

            while (!ct.IsCancellationRequested)
            {
                var finished = await Task.WhenAny(waitRead, waitTick);
                bool includeCaps = finished == waitTick;

                if (finished == waitTick)
                {
                    var desired = NormalizeHeartbeatInterval(_resolveHeartbeatInterval());
                    if (desired != currentInterval)
                    {
                        heartbeatTimer.Dispose();
                        currentInterval = desired;
                        heartbeatTimer = new PeriodicTimer(currentInterval);
                    }

                    waitTick = heartbeatTimer.WaitForNextTickAsync(ct).AsTask();
                }

                buffer.Clear();
                while (buffer.Count < 32 && _outbound.Reader.TryRead(out var ev))
                {
                    buffer.Add(ev);
                }

                if (finished == waitRead)
                {
                    waitRead = _outbound.Reader.WaitToReadAsync(ct).AsTask();
                }

                if (buffer.Count > 0 || includeCaps)
                {
                    try
                    {
                        await PostOutboxBatchAsync(buffer, includeCaps, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Failed to flush outbox batch ({Count} events)", buffer.Count);
                        foreach (var ev in buffer)
                        {
                            _outbound.Writer.TryWrite(ev);
                        }

                        await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    }
                }
            }
        }
        finally
        {
            heartbeatTimer.Dispose();
        }
    }

    private static TimeSpan NormalizeHeartbeatInterval(TimeSpan interval) =>
        interval > TimeSpan.Zero ? interval : RunnerRuntimeConfig.DefaultHeartbeatInterval;

    private async Task PostOutboxBatchAsync(IReadOnlyList<RunnerOutboundEvent> events, bool includeCapabilities, CancellationToken ct)
    {
        var labelOverride = includeCapabilities ? Volatile.Read(ref _pendingLabelUpdate) : null;
        var batch = new RunnerOutboxBatch(
            AckUpToSeq: Interlocked.Read(ref _ackedSeq),
            Os: includeCapabilities ? RunnerStateStore.CurrentOsString() : null,
            Arch: includeCapabilities ? RunnerStateStore.CurrentArchString() : null,
            Capabilities: includeCapabilities ? CollectCapabilities() : null,
            Events: events,
            Label: labelOverride);

        using var req = new HttpRequestMessage(HttpMethod.Post, "runner/outbox")
        {
            Content = JsonContent.Create(batch, LandbridgeJsonContext.Default.RunnerOutboxBatch),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        if (resp.Content.Headers.ContentLength is null or > 0)
        {
            try
            {
                var outboxResp = await resp.Content.ReadFromJsonAsync(
                    LandbridgeJsonContext.Default.RunnerOutboxResponse, ct);
                if (outboxResp is not null)
                {
                    if (outboxResp.RunnerId is { } rid && rid != Guid.Empty)
                    {
                        Volatile.Write(ref _authoritativeRunnerId, rid.ToString());
                    }

                    if (!string.IsNullOrEmpty(outboxResp.Label))
                    {
                        Volatile.Write(ref _authoritativeLabel, outboxResp.Label);
                        if (labelOverride is not null)
                        {
                            Interlocked.CompareExchange(ref _pendingLabelUpdate, null, labelOverride);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore empty or legacy responses; retain _pendingLabelUpdate so next capability post retries
            }
        }
    }

    private async Task ShipSpanBestEffortAsync(Activity activity)
    {
        try
        {
            long startNano = new DateTimeOffset(activity.StartTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000L;
            long endNano = startNano + (long)(activity.Duration.TotalMilliseconds * 1_000_000.0);

            using var ms = new MemoryStream();
            await using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WritePropertyName("resourceSpans");
                w.WriteStartArray();
                w.WriteStartObject();
                w.WritePropertyName("resource");
                w.WriteStartObject();
                w.WritePropertyName("attributes");
                w.WriteStartArray();
                WriteOtlpAttr(w, "service.name", "landbridged");
                w.WriteEndArray();
                w.WriteEndObject();

                w.WritePropertyName("scopeSpans");
                w.WriteStartArray();
                w.WriteStartObject();
                w.WritePropertyName("spans");
                w.WriteStartArray();
                w.WriteStartObject();
                w.WriteString("traceId", activity.TraceId.ToHexString());
                w.WriteString("spanId", activity.SpanId.ToHexString());
                if (activity.ParentSpanId != default)
                {
                    w.WriteString("parentSpanId", activity.ParentSpanId.ToHexString());
                }

                w.WriteString("name", activity.DisplayName);
                w.WriteString("kind", activity.Kind.ToString());
                w.WriteNumber("startTimeUnixNano", startNano);
                w.WriteNumber("endTimeUnixNano", endNano);
                w.WritePropertyName("attributes");
                w.WriteStartArray();
                foreach (var (k, v) in activity.TagObjects)
                {
                    if (v is not null)
                    {
                        WriteOtlpAttr(w, k, v.ToString() ?? "");
                    }
                }

                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteEndObject();
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, "otlp/v1/traces")
            {
                Content = new ByteArrayContent(ms.ToArray()),
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            using var _ = await _http.SendAsync(req);
        }
        catch
        {
            // Telemetry shipping never disrupts runner execution
        }
    }

    private static void WriteOtlpAttr(Utf8JsonWriter w, string key, string value)
    {
        w.WriteStartObject();
        w.WriteString("key", key);
        w.WritePropertyName("value");
        w.WriteStartObject();
        w.WriteString("stringValue", value);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    public async ValueTask DisposeAsync()
    {
        _outbound.Writer.TryComplete();
        foreach (var (_, mod) in _modules)
        {
            await mod.DisposeAsync();
        }
    }

    private sealed class RunnerModuleContext(
        Guid runnerId,
        string moduleName,
        ChannelWriter<RunnerOutboundEvent> writer) : IModuleContext
    {
        public Guid RunnerId => runnerId;

        public ValueTask EmitAsync(string type, JsonElement payload, string? traceparent = null, CancellationToken ct = default)
        {
            var ev = new RunnerOutboundEvent(Guid.CreateVersion7(), moduleName, type, payload.Clone(), traceparent);
            writer.TryWrite(ev);
            return ValueTask.CompletedTask;
        }
    }
}
