using System.Text.Json;
using Landbridge.Server.Auth;
using Landbridge.Server.Services;

namespace Landbridge.Server.Endpoints;

public static class OtlpTraceEndpoints
{
    public static void MapOtlpTraceEndpoints(this IEndpointRouteBuilder app)
    {
        // Supports standard OTLP/JSON (resourceSpans[].scopeSpans[].spans[]) and compact JSON span batches.
        app.MapPost("/otlp/v1/traces", async (
            HttpContext http,
            CredentialService credentials,
            TelemetrySpanIngestor ingestor,
            CancellationToken ct) =>
        {
            var runnerPrincipal = await credentials.ValidateBearerAsync(http, "runner", ct);
            var opPrincipal = runnerPrincipal is null ? await credentials.ValidateBearerAsync(http, "operator", ct) : null;
            if (runnerPrincipal is null && opPrincipal is null)
            {
                return Results.Unauthorized();
            }

            using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;

            if (root.TryGetProperty("resourceSpans", out var resourceSpans) && resourceSpans.ValueKind == JsonValueKind.Array)
            {
                foreach (var rs in resourceSpans.EnumerateArray())
                {
                    string serviceName = ExtractResourceServiceName(rs) ?? "landbridged";
                    if (!rs.TryGetProperty("scopeSpans", out var scopeSpans) || scopeSpans.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var ss in scopeSpans.EnumerateArray())
                    {
                        if (!ss.TryGetProperty("spans", out var spans) || spans.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var sp in spans.EnumerateArray())
                        {
                            if (TryParseOtlpSpan(sp, serviceName, runnerPrincipal?.SubjectId, out var item))
                            {
                                ingestor.Enqueue(item);
                            }
                        }
                    }
                }
            }

            return Results.Ok();
        });
    }

    private static string? ExtractResourceServiceName(JsonElement rs)
    {
        if (!rs.TryGetProperty("resource", out var res) || !res.TryGetProperty("attributes", out var attrs) || attrs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var attr in attrs.EnumerateArray())
        {
            if (attr.TryGetProperty("key", out var k) && k.GetString() == "service.name" &&
                attr.TryGetProperty("value", out var v) && v.TryGetProperty("stringValue", out var sv))
            {
                return sv.GetString();
            }
        }

        return null;
    }

    private static bool TryParseOtlpSpan(JsonElement sp, string serviceName, Guid? authenticatedRunnerId, out SpanIngestItem item)
    {
        item = default!;
        var spanId = sp.TryGetProperty("spanId", out var sid) ? sid.GetString() : null;
        var traceId = sp.TryGetProperty("traceId", out var tid) ? tid.GetString() : null;
        if (string.IsNullOrEmpty(spanId) || string.IsNullOrEmpty(traceId))
        {
            return false;
        }

        var parentSpanId = sp.TryGetProperty("parentSpanId", out var pid) && !string.IsNullOrEmpty(pid.GetString())
            ? pid.GetString()
            : null;
        var name = sp.TryGetProperty("name", out var n) ? n.GetString() ?? "span" : "span";
        var kind = sp.TryGetProperty("kind", out var k) ? k.ToString() : "Internal";

        long startNano = ReadNano(sp, "startTimeUnixNano");
        long endNano = ReadNano(sp, "endTimeUnixNano");
        var startTime = startNano > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(startNano / 1_000_000)
            : DateTimeOffset.UtcNow;
        double durationMs = endNano > startNano ? (endNano - startNano) / 1_000_000.0 : 0.0;

        string status = "Ok";
        if (sp.TryGetProperty("status", out var st) && st.TryGetProperty("code", out var code))
        {
            var codeStr = code.ToString();
            if (codeStr is "2" or "STATUS_CODE_ERROR" or "Error")
            {
                status = "Error";
            }
        }

        var attrMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (sp.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in attrs.EnumerateArray())
            {
                if (!a.TryGetProperty("key", out var keyEl) || keyEl.GetString() is not { } key)
                {
                    continue;
                }

                if (a.TryGetProperty("value", out var valEl))
                {
                    if (valEl.TryGetProperty("stringValue", out var sv) && sv.GetString() is { } sVal)
                    {
                        attrMap[key] = sVal;
                    }
                    else
                    {
                        attrMap[key] = valEl.GetRawText();
                    }
                }
            }
        }

        Guid? scopeId = attrMap.TryGetValue("landbridge.scope_id", out var scStr) && Guid.TryParse(scStr, out var scG) ? scG : null;
        Guid? runnerId = authenticatedRunnerId ?? (attrMap.TryGetValue("landbridge.runner_id", out var rStr) && Guid.TryParse(rStr, out var rG) ? rG : null);
        Guid? sessionId = attrMap.TryGetValue("landbridge.session_id", out var seStr) && Guid.TryParse(seStr, out var seG) ? seG : null;
        attrMap.TryGetValue("landbridge.source_node", out var srcNode);
        attrMap.TryGetValue("landbridge.target_node", out var tgtNode);

        item = new SpanIngestItem(
            spanId,
            traceId,
            parentSpanId,
            scopeId,
            runnerId,
            sessionId,
            serviceName,
            srcNode,
            tgtNode,
            name,
            kind,
            startTime,
            durationMs,
            status,
            JsonSerializer.Serialize(attrMap));
        return true;
    }

    private static long ReadNano(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el))
        {
            return 0;
        }

        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out var parsed))
        {
            return parsed;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var num))
        {
            return num;
        }

        return 0;
    }
}
