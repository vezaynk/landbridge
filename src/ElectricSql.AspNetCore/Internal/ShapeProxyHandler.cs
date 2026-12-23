using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using ElectricSql.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ElectricSql.AspNetCore.Internal;

/// <summary>The request pipeline of a <c>MapElectricShapes</c> endpoint (spec §4).</summary>
internal sealed class ShapeProxyHandler
{
    public const string NameRouteValue = "electricShapeName";

    private static readonly MediaTypeWithQualityHeaderValue EventStream = new("text/event-stream");

    private readonly IReadOnlyList<ShapeEntry> _entries;
    private readonly Dictionary<string, ShapeEntry> _byName;
    private readonly IServiceProvider _services;
    private readonly ILogger _logger;

    public ShapeProxyHandler(IReadOnlyList<ShapeEntry> entries, IServiceProvider services)
    {
        _entries = entries;
        _byName = entries.ToDictionary(e => e.Name, StringComparer.Ordinal);
        _services = services;
        _logger = services.GetService<ILoggerFactory>()?.CreateLogger(Log.Category) ?? NullLogger.Instance;
    }

    public async Task HandleAsync(HttpContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var options = _services.GetRequiredService<IOptions<ElectricShapeProxyOptions>>().Value;
        var query = RequestQuery.Parse(context.Request.QueryString.Value);
        var live = query.IsTrue("live");
        var sse = query.IsTrue("live_sse") || query.IsTrue("experimental_live_sse");
        string shapeName = "(none)";

        using var activity = ProxyTelemetry.Source.StartActivity("electric.proxy.shape");
        activity?.SetTag("electric.live", live);
        activity?.SetTag("electric.sse", sse);
        if (query.GetSingleOrNull("handle") is { } requestHandle)
        {
            activity?.SetTag("electric.handle", requestHandle);
        }

        var tracksLive = live || sse;
        if (tracksLive)
        {
            ProxyTelemetry.ActiveLiveRequests.Add(1);
        }

        try
        {
            if (query.HasMalformedEscape)
            {
                await RejectAsync(context, new ProxyRejection(400, "invalid-parameter", "A query parameter has a malformed percent-escape."), null).ConfigureAwait(false);
                return;
            }

            var selection = await SelectAsync(context, query, options).ConfigureAwait(false);
            if (selection.Entry is { } entry)
            {
                shapeName = entry.Name;
                activity?.SetTag("electric.shape.name", shapeName);
                await ProxyAsync(context, query, options, entry, selection.Definition!, sse).ConfigureAwait(false);
            }
            else
            {
                var rejection = selection.Rejection!.Value;
                await RejectAsync(context, rejection, selection.Name).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            Log.ClientDisconnected(_logger, shapeName);
        }
        finally
        {
            if (tracksLive)
            {
                ProxyTelemetry.ActiveLiveRequests.Add(-1);
            }

            var status = context.Response.StatusCode;
            var elapsed = Stopwatch.GetElapsedTime(started);
            var shapeTag = new KeyValuePair<string, object?>("shape", shapeName);
            var statusTag = new KeyValuePair<string, object?>("status", status);
            ProxyTelemetry.Requests.Add(1, shapeTag, statusTag, new KeyValuePair<string, object?>("live", tracksLive));
            ProxyTelemetry.Duration.Record(elapsed.TotalSeconds, shapeTag, statusTag);
            Log.RequestCompleted(_logger, shapeName, tracksLive, status, elapsed.TotalMilliseconds);
        }
    }

    private readonly record struct Selection(ShapeEntry? Entry, ShapeStreamOptions? Definition, ProxyRejection? Rejection, string? Name);

    private static Selection Rejected(int status, string type, string title, string? name = null) =>
        new(null, null, new ProxyRejection(status, type, title), name);

    /// <summary>Step 1-2 and 4: find the entry, build its definition, check the browser's definition (spec §3.4, §6.2).</summary>
    private async ValueTask<Selection> SelectAsync(HttpContext context, RequestQuery query, ElectricShapeProxyOptions options)
    {
        var reject = options.DefinitionMismatch == ShapeDefinitionMismatch.Reject;
        List<ShapeEntry> candidates;
        if (context.Request.RouteValues.TryGetValue(NameRouteValue, out var routeName) && routeName is string name)
        {
            if (!_byName.TryGetValue(name, out var named))
            {
                return Rejected(403, "unknown-shape", "This shape is not available.");
            }

            candidates = [named];
        }
        else
        {
            if (!query.TryGetSingle("table", out var table, out _) || table.Length == 0)
            {
                return Rejected(403, "unknown-shape", "This shape is not available.");
            }

            // Entries declare their table, so factories for other tables never run and can't affect the answer.
            candidates = [.. _entries.Where(e => string.Equals(e.Table, table, StringComparison.Ordinal))];
            if (candidates.Count == 0)
            {
                return Rejected(403, "unknown-shape", "This shape is not available.");
            }

            if (!reject && candidates.Count > 1)
            {
                return Rejected(403, "ambiguous-shape", "Several shapes use this table; address one by name in the path.");
            }
        }

        ShapeEntry? matched = null;
        ShapeStreamOptions? matchedDefinition = null;
        var matchedExactly = false;
        ShapeEntry? mismatched = null;
        IReadOnlyList<string>? mismatchKeys = null;
        ShapeEntry? deniedEntry = null;
        var failed = false;
        foreach (var entry in candidates)
        {
            ShapeStreamOptions? definition;
            try
            {
                definition = await entry.ResolveAsync(context).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                deniedEntry ??= entry;
                continue;
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // A failing app factory becomes a 500 without detail.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Log.FactoryFailed(_logger, entry.Name, ex);
                failed = true;
                continue;
            }

            var error = definition is null
                ? "the factory returned no definition."
                : ShapeEntry.GetDefinitionError(definition, entry.Options)
                    ?? (string.Equals(definition.Table, entry.Table, StringComparison.Ordinal)
                        ? null
                        : "the definition's Table is not the table the shape was added with.");
            if (error is not null)
            {
                Log.InvalidDefinition(_logger, entry.Name, error);
                failed = true;
                continue;
            }

            // An entry that allows subsets also serves the changes-only log of its shape, which on-demand and progressive
            // tables stream beside their subsets: the same rows, minus the initial ones. Never the other way round.
            var narrowed = entry.Options.Subsets is not null
                && definition!.Log == LogMode.Full
                && string.Equals(query.GetSingleOrNull("log"), "changes_only", StringComparison.Ordinal);
            if (narrowed)
            {
                definition = definition! with { Log = LogMode.ChangesOnly };
            }

            if (reject)
            {
                var diff = await DiffAsync(query, definition!, context.RequestAborted).ConfigureAwait(false);
                if (diff.Count > 0)
                {
                    mismatched ??= entry;
                    mismatchKeys ??= diff;
                    continue;
                }
            }

            // An entry declared changes-only wins over one that was narrowed to it: its subset policy is the specific one.
            if (matched is null || (!matchedExactly && !narrowed))
            {
                matched = entry;
                matchedDefinition = definition;
                matchedExactly = !narrowed;
            }
        }

        if (matched is not null)
        {
            return new Selection(matched, matchedDefinition, null, matched.Name);
        }

        // No candidate equalled the request, and one failed to build: that failure may be the shape that would have
        // matched, so answer 500 (the client retries) rather than a 403 that sticks.
        if (failed)
        {
            return Rejected(500, "shape-unavailable", "The shape could not be built.");
        }

        if (mismatched is not null)
        {
            Log.DefinitionMismatch(_logger, mismatched.Name, string.Join(", ", mismatchKeys!));
            return Rejected(403, "shape-definition-mismatch", "The requested shape does not match the server's definition.", mismatched.Name);
        }

        return deniedEntry is not null
            ? Rejected(403, "shape-denied", "This shape is not available.", deniedEntry.Name)
            : Rejected(403, "unknown-shape", "This shape is not available.");
    }

    /// <summary>The definition keys whose browser value differs from the server's (absent equals absent).</summary>
    private static async ValueTask<List<string>> DiffAsync(RequestQuery query, ShapeStreamOptions definition, CancellationToken ct)
    {
        var server = new SortedDictionary<string, string>(StringComparer.Ordinal);
        ShapeRequestBuilder.AddDefinition(server, definition);
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        if (definition.Params is { } custom)
        {
            await ShapeRequestBuilder.ResolveIntoAsync(custom, server, ct).ConfigureAwait(false);
            keys.UnionWith(custom.Keys);
        }

        ShapeRequestBuilder.AddLog(server, definition);
        keys.UnionWith(server.Keys);
        keys.UnionWith(query.Keys.Where(IsDefinitionKey));

        var diff = new List<string>();
        foreach (var key in keys)
        {
            var hasServer = server.TryGetValue(key, out var serverValue);
            var hasBrowser = query.Contains(key);
            if (hasServer != hasBrowser
                || (hasServer && !(query.TryGetSingle(key, out var browserValue, out _) && string.Equals(browserValue, serverValue, StringComparison.Ordinal))))
            {
                diff.Add(key);
            }
        }

        return diff;
    }

    private static bool IsDefinitionKey(string key) =>
        key is "table" or "where" or "columns" or "replica" or "log" || key.StartsWith("params[", StringComparison.Ordinal);

    private async Task RejectAsync(HttpContext context, ProxyRejection rejection, string? shape)
    {
        if (rejection.Status != 500)
        {
            Log.Denied(_logger, rejection.Type, shape);
        }

        await ResponseHeaders.WriteProblemAsync(context.Response, rejection.Status, rejection.Type, rejection.Title).ConfigureAwait(false);
    }

    /// <summary>Steps 3 and 5-8: build the upstream request, send it, and stream the response.</summary>
    private async Task ProxyAsync(
        HttpContext context,
        RequestQuery query,
        ElectricShapeProxyOptions options,
        ShapeEntry entry,
        ShapeStreamOptions definition,
        bool sse)
    {
        var ct = context.RequestAborted;
        var isPost = HttpMethods.IsPost(context.Request.Method);
        var policy = entry.Options.Subsets;
        if ((isPost || query.SubsetKeys.Any()) && policy is null)
        {
            await RejectAsync(context, SubsetValidator.NotAllowed, entry.Name).ConfigureAwait(false);
            return;
        }

        if (isPost && !policy!.AllowPost)
        {
            await RejectAsync(context, new ProxyRejection(405, "method-not-allowed", "This shape does not allow POST subset snapshots."), entry.Name).ConfigureAwait(false);
            return;
        }

        var upstream = options.Upstream ?? _services.GetRequiredService<IOptions<ElectricClientOptions>>().Value;
        if (ElectricClientOptions.GetValidationError(upstream) is { } upstreamError)
        {
            Log.InvalidUpstream(_logger, upstreamError);
            await ResponseHeaders.WriteProblemAsync(context.Response, 500, "shape-unavailable", "The shape could not be built.").ConfigureAwait(false);
            return;
        }

        // Step 3: the server's query, built exactly as ShapeStream builds it.
        var baseUrl = upstream.ShapeUrl;
        var upstreamQuery = ShapeRequestBuilder.CreateQuery(baseUrl);
        ShapeRequestBuilder.AddDefinition(upstreamQuery, definition);
        await ShapeRequestBuilder.ResolveIntoAsync(Merge(upstream.Params, definition.Params, StringComparer.Ordinal), upstreamQuery, ct).ConfigureAwait(false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await ShapeRequestBuilder.ResolveIntoAsync(Merge(upstream.Headers, definition.Headers, StringComparer.OrdinalIgnoreCase), headers, ct).ConfigureAwait(false);
        ShapeRequestBuilder.AddSecret(upstreamQuery, headers, upstream, canSendHeaders: true);
        ShapeRequestBuilder.AddLog(upstreamQuery, definition);

        // Step 5: protocol positions and (if allowed) subset parameters from the browser; everything else is dropped.
        if (query.CopyProtocolParameters(upstreamQuery, options.MaxProtocolValueLength) is { } invalid)
        {
            await RejectAsync(context, new ProxyRejection(400, "invalid-parameter", invalid), entry.Name).ConfigureAwait(false);
            return;
        }

        byte[]? body = null;
        if (policy is not null)
        {
            if (SubsetValidator.ValidateQuery(query, policy, upstreamQuery) is { } subsetRejection)
            {
                await RejectAsync(context, subsetRejection, entry.Name).ConfigureAwait(false);
                return;
            }

            if (isPost)
            {
                (body, var bodyRejection) = await SubsetValidator.ValidateBodyAsync(context.Request.Body, context.Request.ContentType, policy, ct).ConfigureAwait(false);
                if (bodyRejection is { } rejected)
                {
                    await RejectAsync(context, rejected, entry.Name).ConfigureAwait(false);
                    return;
                }
            }
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            var custom = definition.Params?.Keys ?? [];
            foreach (var key in query.Keys)
            {
                if (!IsDefinitionKey(key) && !RequestQuery.ProtocolParameters.Contains(key) && !custom.Contains(key)
                    && !key.StartsWith("subset__", StringComparison.Ordinal))
                {
                    Log.DroppedParameter(_logger, key);
                }
            }
        }

        // Step 6: send.
        var url = new UriBuilder(baseUrl) { Query = ElectricSql.Internal.QueryString.Build(upstreamQuery) }.Uri;
        var http = _services.GetRequiredService<IHttpClientFactory>().CreateClient(options.HttpClientName);
        using var message = new HttpRequestMessage(isPost ? HttpMethod.Post : HttpMethod.Get, url)
        {
            Version = http.DefaultRequestVersion,
            VersionPolicy = http.DefaultVersionPolicy,
        };
        foreach (var (name, value) in headers)
        {
            message.Headers.TryAddWithoutValidation(name, value);
        }

        if (context.Request.Headers.IfNoneMatch is { Count: > 0 } ifNoneMatch)
        {
            message.Headers.TryAddWithoutValidation("If-None-Match", (IEnumerable<string>)ifNoneMatch!);
        }

        if (context.Request.Headers.AcceptEncoding is { Count: > 0 } acceptEncoding)
        {
            message.Headers.TryAddWithoutValidation("Accept-Encoding", (IEnumerable<string>)acceptEncoding!);
        }

        if (sse)
        {
            message.Headers.Accept.Add(EventStream);
        }

        if (body is not null)
        {
            message.Content = new ByteArrayContent(body);
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        var path = url.GetLeftPart(UriPartial.Path);
        Log.UpstreamRequest(_logger, entry.Name, ElectricSql.Internal.QueryString.Redact(url));
        using var upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        upstreamCts.CancelAfter(options.UpstreamResponseTimeout);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, upstreamCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log.UpstreamTimedOut(_logger, entry.Name, path, options.UpstreamResponseTimeout);
            await ResponseHeaders.WriteProblemAsync(context.Response, 504, "upstream-timeout", "Electric did not respond in time.").ConfigureAwait(false);
            return;
        }
        catch (HttpRequestException ex)
        {
            Log.UpstreamFailed(_logger, entry.Name, path, ex);
            await ResponseHeaders.WriteProblemAsync(context.Response, 502, "upstream-unavailable", "Electric is unavailable.").ConfigureAwait(false);
            return;
        }

        using (response)
        {
            // Step 7: status and headers.
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Log.UpstreamRejected(_logger, (int)response.StatusCode, entry.Name, path);
                await ResponseHeaders.WriteProblemAsync(context.Response, 502, "upstream-rejected", "Electric rejected the server's credentials.").ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = (int)response.StatusCode;
            ResponseHeaders.Copy(response, context.Response, options.Vary);
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                context.Response.Headers["X-Accel-Buffering"] = "no";
            }

            // Step 8: stream, flushing every read, with an idle limit.
            await StreamBodyAsync(context, response, upstreamCts, options.UpstreamIdleTimeout, entry.Name, path).ConfigureAwait(false);
        }
    }

    private async Task StreamBodyAsync(
        HttpContext context,
        HttpResponseMessage response,
        CancellationTokenSource upstreamCts,
        TimeSpan idleTimeout,
        string shape,
        string path)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            upstreamCts.CancelAfter(idleTimeout);
            await using var body = await response.Content.ReadAsStreamAsync(upstreamCts.Token).ConfigureAwait(false);
            await context.Response.StartAsync(context.RequestAborted).ConfigureAwait(false);
            while (true)
            {
                upstreamCts.CancelAfter(idleTimeout);
                var read = await body.ReadAsync(buffer, upstreamCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            Log.ClientDisconnected(_logger, shape);
        }
        catch (OperationCanceledException)
        {
            Log.StreamAborted(_logger, shape, path, "no data within the idle timeout");
            context.Abort();
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            Log.StreamAborted(_logger, shape, path, ex.GetType().Name);
            context.Abort();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static Dictionary<string, RequestValue> Merge(
        IEnumerable<KeyValuePair<string, RequestValue>>? clientLevel,
        IEnumerable<KeyValuePair<string, RequestValue>>? streamLevel,
        StringComparer comparer)
    {
        var merged = new Dictionary<string, RequestValue>(comparer);
        foreach (var source in new[] { clientLevel, streamLevel })
        {
            if (source is null)
            {
                continue;
            }

            foreach (var (key, value) in source)
            {
                merged[key] = value;
            }
        }

        return merged;
    }
}
