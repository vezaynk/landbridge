using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.ServerSentEvents;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ElectricSql;

public interface IElectricClient : IDisposable
{
    IObservable<ImmutableDictionary<TKey, TRow>> Shape<TRow, TKey>(
        ShapeDefinition shape,
        Func<TRow, TKey> keySelector,
        JsonTypeInfo<TRow> typeInfo)
        where TKey : notnull;
}

public sealed class ElectricClient : IElectricClient
{
    private readonly HttpClient _http;
    private readonly ElectricOptions _options;
    private readonly ILogger<ElectricClient> _logger;
    private readonly ConcurrentDictionary<(ShapeDefinition Shape, Type RowType, Type KeyType), object> _streams = new();
    private bool _disposed;

    public ElectricClient(HttpClient http, ElectricOptions? options = null, ILogger<ElectricClient>? logger = null)
    {
        _http = http;
        _options = options ?? new ElectricOptions();
        _logger = logger ?? NullLogger<ElectricClient>.Instance;
    }

    public IObservable<ImmutableDictionary<TKey, TRow>> Shape<TRow, TKey>(
        ShapeDefinition shape,
        Func<TRow, TKey> keySelector,
        JsonTypeInfo<TRow> typeInfo)
        where TKey : notnull
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var cacheKey = (shape, typeof(TRow), typeof(TKey));
        var boxed = _streams.GetOrAdd(cacheKey, _ => CreateSharedShapeStream(shape, keySelector, typeInfo));
        return (IObservable<ImmutableDictionary<TKey, TRow>>)boxed;
    }

    private IObservable<ImmutableDictionary<TKey, TRow>> CreateSharedShapeStream<TRow, TKey>(
        ShapeDefinition shape,
        Func<TRow, TKey> keySelector,
        JsonTypeInfo<TRow> typeInfo)
        where TKey : notnull
    {
        var raw = Observable.Create<ImmutableDictionary<TKey, TRow>>((observer, ct) =>
            RunShapeLoopAsync(shape, keySelector, typeInfo, observer, ct));

        if (_options.IdleLinger <= TimeSpan.Zero)
        {
            return raw.Replay(1).RefCount();
        }

        return raw.Replay(1).RefCount(_options.IdleLinger);
    }

    private async Task RunShapeLoopAsync<TRow, TKey>(
        ShapeDefinition shape,
        Func<TRow, TKey> keySelector,
        JsonTypeInfo<TRow> typeInfo,
        IObserver<ImmutableDictionary<TKey, TRow>> observer,
        CancellationToken ct)
        where TKey : notnull
    {
        var accumulator = new ShapeAccumulator<TRow, TKey>(keySelector, typeInfo);
        string offset = "-1";
        string? handle = null;
        bool caughtUp = false;
        int consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!caughtUp)
                {
                    var uri = BuildShapeUri(shape, offset, handle, live: false, sse: false);
                    using var req = CreateRequest(uri);
                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                    if (resp.StatusCode == HttpStatusCode.Conflict)
                    {
                        accumulator.Clear();
                        offset = "-1";
                        handle = null;
                        caughtUp = false;
                        continue;
                    }

                    resp.EnsureSuccessStatusCode();

                    if (TryGetHeader(resp, "electric-handle", out var newHandle))
                    {
                        handle = newHandle;
                    }

                    if (TryGetHeader(resp, "electric-offset", out var newOffset))
                    {
                        offset = newOffset;
                    }

                    await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);

                    var signal = ProcessElement(doc.RootElement, accumulator, ref offset);
                    if (signal == ControlSignal.MustRefetch)
                    {
                        accumulator.Clear();
                        offset = "-1";
                        handle = null;
                        caughtUp = false;
                        continue;
                    }

                    bool headerUpToDate = resp.Headers.Contains("electric-up-to-date");
                    if (signal == ControlSignal.UpToDate || headerUpToDate)
                    {
                        caughtUp = true;
                        observer.OnNext(accumulator.Snapshot());
                    }

                    consecutiveFailures = 0;
                }
                else
                {
                    var uri = BuildShapeUri(shape, offset, handle, live: true, sse: true);
                    using var req = CreateRequest(uri);
                    req.Headers.Accept.ParseAdd("text/event-stream");

                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                    if (resp.StatusCode == HttpStatusCode.Conflict)
                    {
                        accumulator.Clear();
                        offset = "-1";
                        handle = null;
                        caughtUp = false;
                        continue;
                    }

                    resp.EnsureSuccessStatusCode();

                    if (TryGetHeader(resp, "electric-handle", out var newHandle))
                    {
                        handle = newHandle;
                    }

                    if (TryGetHeader(resp, "electric-offset", out var newOffset))
                    {
                        offset = newOffset;
                    }

                    consecutiveFailures = 0;

                    var mediaType = resp.Content.Headers.ContentType?.MediaType;
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                    if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                    {
                        var parser = SseParser.Create(stream);
                        bool needsRefetch = false;
                        await foreach (var item in parser.EnumerateAsync(ct).ConfigureAwait(false))
                        {
                            if (string.IsNullOrWhiteSpace(item.Data))
                            {
                                continue;
                            }

                            using var doc = JsonDocument.Parse(item.Data);
                            var signal = ProcessElement(doc.RootElement, accumulator, ref offset);
                            if (signal == ControlSignal.MustRefetch)
                            {
                                needsRefetch = true;
                                break;
                            }

                            if (signal == ControlSignal.UpToDate)
                            {
                                observer.OnNext(accumulator.Snapshot());
                            }
                        }

                        if (needsRefetch)
                        {
                            accumulator.Clear();
                            offset = "-1";
                            handle = null;
                            caughtUp = false;
                        }
                    }
                    else
                    {
                        // Fallback if server returned a JSON array batch instead of SSE.
                        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                        var signal = ProcessElement(doc.RootElement, accumulator, ref offset);
                        if (signal == ControlSignal.MustRefetch)
                        {
                            accumulator.Clear();
                            offset = "-1";
                            handle = null;
                            caughtUp = false;
                        }
                        else if (signal == ControlSignal.UpToDate)
                        {
                            observer.OnNext(accumulator.Snapshot());
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                var delayMs = Math.Min(
                    _options.ReconnectMaxDelay.TotalMilliseconds,
                    _options.ReconnectBaseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(consecutiveFailures - 1, 6)));
                _logger.LogWarning(ex, "Electric shape stream error on table {Table}; retrying in {DelayMs}ms", shape.Table, (int)delayMs);
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
            }
        }
    }

    private HttpRequestMessage CreateRequest(Uri uri)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrEmpty(_options.Secret))
        {
            req.Headers.TryAddWithoutValidation("electric-secret", _options.Secret);
        }

        return req;
    }

    private Uri BuildShapeUri(ShapeDefinition shape, string offset, string? handle, bool live, bool sse)
    {
        var sb = new StringBuilder();
        sb.Append("v1/shape?table=").Append(Uri.EscapeDataString(shape.Table));
        sb.Append("&offset=").Append(Uri.EscapeDataString(offset));

        if (!string.IsNullOrEmpty(handle) && offset != "-1")
        {
            sb.Append("&handle=").Append(Uri.EscapeDataString(handle));
        }

        if (!string.IsNullOrEmpty(shape.Where))
        {
            sb.Append("&where=").Append(Uri.EscapeDataString(shape.Where));
        }

        if (!string.IsNullOrEmpty(shape.Columns))
        {
            sb.Append("&columns=").Append(Uri.EscapeDataString(shape.Columns));
        }

        if (live)
        {
            sb.Append("&live=true");
            if (sse)
            {
                sb.Append("&live_sse=true");
            }
        }

        var baseStr = _options.BaseUri.AbsoluteUri;
        if (!baseStr.EndsWith('/'))
        {
            baseStr += "/";
        }

        return new Uri(new Uri(baseStr), sb.ToString());
    }

    private static bool TryGetHeader(HttpResponseMessage resp, string name, out string value)
    {
        if (resp.Headers.TryGetValues(name, out var values))
        {
            var first = values.FirstOrDefault();
            if (!string.IsNullOrEmpty(first))
            {
                value = first;
                return true;
            }
        }

        value = "";
        return false;
    }

    private enum ControlSignal
    {
        None,
        UpToDate,
        MustRefetch,
    }

    private static ControlSignal ProcessElement<TRow, TKey>(
        JsonElement element,
        ShapeAccumulator<TRow, TKey> accumulator,
        ref string offset)
        where TKey : notnull
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            var signal = ControlSignal.None;
            foreach (var item in element.EnumerateArray())
            {
                var itemSignal = ProcessSingleMessage(item, accumulator, ref offset);
                if (itemSignal == ControlSignal.MustRefetch)
                {
                    return ControlSignal.MustRefetch;
                }

                if (itemSignal == ControlSignal.UpToDate)
                {
                    signal = ControlSignal.UpToDate;
                }
            }

            return signal;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            return ProcessSingleMessage(element, accumulator, ref offset);
        }

        return ControlSignal.None;
    }

    private static ControlSignal ProcessSingleMessage<TRow, TKey>(
        JsonElement msg,
        ShapeAccumulator<TRow, TKey> accumulator,
        ref string offset)
        where TKey : notnull
    {
        if (msg.TryGetProperty("offset", out var offsetProp) && offsetProp.ValueKind == JsonValueKind.String)
        {
            var str = offsetProp.GetString();
            if (!string.IsNullOrEmpty(str))
            {
                offset = str;
            }
        }

        if (!msg.TryGetProperty("headers", out var headers) || headers.ValueKind != JsonValueKind.Object)
        {
            return ControlSignal.None;
        }

        if (headers.TryGetProperty("control", out var controlProp) && controlProp.ValueKind == JsonValueKind.String)
        {
            return controlProp.GetString() switch
            {
                "up-to-date" => ControlSignal.UpToDate,
                "must-refetch" => ControlSignal.MustRefetch,
                _ => ControlSignal.None,
            };
        }

        if (headers.TryGetProperty("operation", out var opProp) && opProp.ValueKind == JsonValueKind.String)
        {
            var op = opProp.GetString();
            var electricKey = msg.TryGetProperty("key", out var kProp) && kProp.ValueKind == JsonValueKind.String
                ? kProp.GetString() ?? ""
                : "";

            switch (op)
            {
                case "insert":
                    if (msg.TryGetProperty("value", out var insVal) && insVal.ValueKind == JsonValueKind.Object)
                    {
                        accumulator.ApplyInsert(electricKey, insVal);
                    }
                    break;

                case "update":
                    if (msg.TryGetProperty("value", out var updVal) && updVal.ValueKind == JsonValueKind.Object)
                    {
                        accumulator.ApplyUpdate(electricKey, updVal);
                    }
                    break;

                case "delete":
                    msg.TryGetProperty("value", out var delVal);
                    accumulator.ApplyDelete(electricKey, delVal);
                    break;
            }
        }

        return ControlSignal.None;
    }

    public void Dispose()
    {
        _disposed = true;
        _streams.Clear();
    }
}

internal sealed class ShapeAccumulator<TRow, TKey>
    where TKey : notnull
{
    private readonly Func<TRow, TKey> _keySelector;
    private readonly JsonTypeInfo<TRow> _typeInfo;
    private readonly Dictionary<string, (TKey DomainKey, Dictionary<string, string> RawProps)> _byElectricKey = new(StringComparer.Ordinal);
    private readonly ImmutableDictionary<TKey, TRow>.Builder _rows = ImmutableDictionary.CreateBuilder<TKey, TRow>();
    private readonly ArrayBufferWriter<byte> _jsonScratch = new(1024);

    public ShapeAccumulator(Func<TRow, TKey> keySelector, JsonTypeInfo<TRow> typeInfo)
    {
        _keySelector = keySelector;
        _typeInfo = typeInfo;
    }

    public void Clear()
    {
        _byElectricKey.Clear();
        _rows.Clear();
    }

    public ImmutableDictionary<TKey, TRow> Snapshot() => _rows.ToImmutable();

    public void ApplyInsert(string electricKey, JsonElement valueObj)
    {
        var props = ExtractRawProps(valueObj);
        var row = JsonSerializer.Deserialize(valueObj, _typeInfo)
            ?? throw new InvalidOperationException($"Deserialized null {typeof(TRow).Name} from Electric insert.");
        var domainKey = _keySelector(row);

        if (!string.IsNullOrEmpty(electricKey))
        {
            if (_byElectricKey.TryGetValue(electricKey, out var existing) && !EqualityComparer<TKey>.Default.Equals(existing.DomainKey, domainKey))
            {
                _rows.Remove(existing.DomainKey);
            }

            _byElectricKey[electricKey] = (domainKey, props);
        }

        _rows[domainKey] = row;
    }

    public void ApplyUpdate(string electricKey, JsonElement deltaObj)
    {
        if (!string.IsNullOrEmpty(electricKey) && _byElectricKey.TryGetValue(electricKey, out var existing))
        {
            foreach (var prop in deltaObj.EnumerateObject())
            {
                existing.RawProps[prop.Name] = prop.Value.GetRawText();
            }

            var mergedRow = DeserializeMerged(existing.RawProps);
            var newDomainKey = _keySelector(mergedRow);

            if (!EqualityComparer<TKey>.Default.Equals(existing.DomainKey, newDomainKey))
            {
                _rows.Remove(existing.DomainKey);
            }

            _byElectricKey[electricKey] = (newDomainKey, existing.RawProps);
            _rows[newDomainKey] = mergedRow;
        }
        else
        {
            // Row moved into a WHERE-filtered shape via UPDATE.
            ApplyInsert(electricKey, deltaObj);
        }
    }

    public void ApplyDelete(string electricKey, JsonElement valueObj)
    {
        if (!string.IsNullOrEmpty(electricKey) && _byElectricKey.Remove(electricKey, out var existing))
        {
            _rows.Remove(existing.DomainKey);
            return;
        }

        if (valueObj.ValueKind == JsonValueKind.Object)
        {
            var row = JsonSerializer.Deserialize(valueObj, _typeInfo);
            if (row is not null)
            {
                _rows.Remove(_keySelector(row));
            }
        }
    }

    private static Dictionary<string, string> ExtractRawProps(JsonElement obj)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.GetRawText();
        }

        return dict;
    }

    private TRow DeserializeMerged(Dictionary<string, string> rawProps)
    {
        _jsonScratch.Clear();
        using (var writer = new Utf8JsonWriter(_jsonScratch))
        {
            writer.WriteStartObject();
            foreach (var (name, rawJson) in rawProps)
            {
                writer.WritePropertyName(name);
                writer.WriteRawValue(rawJson, skipInputValidation: true);
            }

            writer.WriteEndObject();
        }

        return JsonSerializer.Deserialize(_jsonScratch.WrittenSpan, _typeInfo)
            ?? throw new InvalidOperationException($"Deserialized null {typeof(TRow).Name} from merged Electric update.");
    }
}
