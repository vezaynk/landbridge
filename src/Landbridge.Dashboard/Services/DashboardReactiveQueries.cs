using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Text.Json;
using ElectricSql;
using Landbridge.Contracts;

namespace Landbridge.Dashboard.Services;

public sealed record TopologyEdgeView(
    string SourceNode,
    string TargetNode,
    int SpanCount,
    DateTimeOffset LastSeenAt);

public sealed record TopologySnapshot(
    IReadOnlyList<ScopeShapeRow> Scopes,
    IReadOnlyList<RunnerShapeRow> Runners,
    IReadOnlyList<SessionShapeRow> Sessions,
    IReadOnlyList<PreviewShapeRow> Previews,
    IReadOnlyList<TunnelShapeRow> Tunnels,
    IReadOnlyList<TopologyEdgeView> ActiveEdges,
    int OpenAttentionCount);

public sealed record RunnerFleetCard(
    RunnerShapeRow Runner,
    IReadOnlyList<SessionShapeRow> ActiveSessions,
    IReadOnlyList<string> Harnesses,
    bool SupportsTunnels);

public sealed record SessionDetailSnapshot(
    SessionShapeRow? Session,
    RunnerShapeRow? Runner,
    ScopeShapeRow? Scope,
    IReadOnlyList<SessionMessageShapeRow> Messages,
    IReadOnlyList<TelemetrySpanShapeRow> Spans,
    IReadOnlyList<PreviewShapeRow> Previews,
    IReadOnlyList<TunnelShapeRow> Tunnels);

public sealed class DashboardReactiveQueries(IElectricClient electric)
{
    public IObservable<ImmutableDictionary<Guid, RunnerShapeRow>> Runners() =>
        electric.Shape(new ShapeDefinition("runners"), r => r.Id, LandbridgeJsonContext.Default.RunnerShapeRow);

    public IObservable<ImmutableDictionary<Guid, ScopeShapeRow>> Scopes() =>
        electric.Shape(new ShapeDefinition("scopes"), s => s.Id, LandbridgeJsonContext.Default.ScopeShapeRow);

    public IObservable<ImmutableDictionary<Guid, SessionShapeRow>> Sessions() =>
        electric.Shape(new ShapeDefinition("sessions"), s => s.Id, LandbridgeJsonContext.Default.SessionShapeRow);

    public IObservable<IReadOnlyList<AttentionItemShapeRow>> OpenAttention() =>
        electric.Shape(
                new ShapeDefinition("attention_items", Where: "status = 'open'"),
                a => a.Id,
                LandbridgeJsonContext.Default.AttentionItemShapeRow)
            .Select(dict => (IReadOnlyList<AttentionItemShapeRow>)dict.Values
                .OrderByDescending(a => a.CreatedAt)
                .ToList());

    public IObservable<ImmutableDictionary<string, SystemSettingShapeRow>> Settings() =>
        electric.Shape(
            new ShapeDefinition("system_settings"),
            s => s.Key,
            LandbridgeJsonContext.Default.SystemSettingShapeRow);

    public IObservable<IReadOnlyList<RunnerFleetCard>> ObserveFleet() =>
        Runners().CombineLatest(
            Sessions(),
            (runners, sessions) => (IReadOnlyList<RunnerFleetCard>)runners.Values
                .OrderBy(r => r.Label)
                .Select(r =>
                {
                    var active = sessions.Values
                        .Where(s => s.RunnerId == r.Id && s.DesiredState == "running")
                        .OrderByDescending(s => s.CreatedAt)
                        .ToList();
                    var (harnesses, supportsTunnels) = ParseCapabilities(r.Capabilities);
                    return new RunnerFleetCard(r, active, harnesses, supportsTunnels);
                })
                .ToList());

    public IObservable<TopologySnapshot> ObserveTopology() =>
        Observable.CombineLatest(
            Scopes(),
            Runners(),
            Sessions(),
            electric.Shape(new ShapeDefinition("previews", Where: "status = 'open'"), p => p.Id, LandbridgeJsonContext.Default.PreviewShapeRow),
            electric.Shape(new ShapeDefinition("tunnels", Where: "status = 'open'"), t => t.Id, LandbridgeJsonContext.Default.TunnelShapeRow),
            electric.Shape(new ShapeDefinition("telemetry_spans"), sp => sp.SpanId, LandbridgeJsonContext.Default.TelemetrySpanShapeRow),
            OpenAttention(),
            (scopes, runners, sessions, previews, tunnels, spans, attention) =>
            {
                var cutoff = DateTimeOffset.UtcNow.AddMinutes(-15);
                var edges = spans.Values
                    .Where(s => s.StartTime >= cutoff && !string.IsNullOrEmpty(s.SourceNode) && !string.IsNullOrEmpty(s.TargetNode))
                    .GroupBy(s => (Source: s.SourceNode!, Target: s.TargetNode!))
                    .Select(g => new TopologyEdgeView(g.Key.Source, g.Key.Target, g.Count(), g.Max(x => x.StartTime)))
                    .ToList();

                return new TopologySnapshot(
                    scopes.Values.Where(s => s.ArchivedAt == null).OrderBy(s => s.Label).ToList(),
                    runners.Values.OrderBy(r => r.Label).ToList(),
                    sessions.Values.OrderByDescending(s => s.CreatedAt).ToList(),
                    previews.Values.ToList(),
                    tunnels.Values.ToList(),
                    edges,
                    attention.Count);
            });

    public IObservable<SessionDetailSnapshot> ObserveSessionDetail(Guid sessionId) =>
        Observable.CombineLatest(
            Sessions(),
            Runners(),
            Scopes(),
            electric.Shape(
                new ShapeDefinition("session_messages", Where: $"session_id = '{sessionId}'"),
                m => m.Id,
                LandbridgeJsonContext.Default.SessionMessageShapeRow),
            electric.Shape(
                new ShapeDefinition("telemetry_spans", Where: $"session_id = '{sessionId}'"),
                sp => sp.SpanId,
                LandbridgeJsonContext.Default.TelemetrySpanShapeRow),
            electric.Shape(
                new ShapeDefinition("previews", Where: $"session_id = '{sessionId}'"),
                p => p.Id,
                LandbridgeJsonContext.Default.PreviewShapeRow),
            electric.Shape(
                new ShapeDefinition("tunnels", Where: $"session_id = '{sessionId}'"),
                t => t.Id,
                LandbridgeJsonContext.Default.TunnelShapeRow),
            (sessions, runners, scopes, messages, spans, previews, tunnels) =>
            {
                sessions.TryGetValue(sessionId, out var session);
                RunnerShapeRow? runner = null;
                ScopeShapeRow? scope = null;
                if (session is not null)
                {
                    runners.TryGetValue(session.RunnerId, out runner);
                    scopes.TryGetValue(session.ScopeId, out scope);
                }

                return new SessionDetailSnapshot(
                    session,
                    runner,
                    scope,
                    messages.Values.OrderBy(m => m.Seq).ToList(),
                    spans.Values.OrderBy(s => s.StartTime).ToList(),
                    previews.Values.Where(p => p.Status == "open").ToList(),
                    tunnels.Values.Where(t => t.Status == "open").ToList());
            });

    private static (IReadOnlyList<string> Harnesses, bool SupportsTunnels) ParseCapabilities(JsonElement? raw)
    {
        if (raw is null)
        {
            return ([], false);
        }

        try
        {
            JsonElement root = raw.Value;
            if (root.ValueKind == JsonValueKind.String && root.GetString() is { } jsonStr)
            {
                using var parsed = JsonDocument.Parse(jsonStr);
                return ExtractCaps(parsed.RootElement);
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                return ExtractCaps(root);
            }
        }
        catch
        {
            // Ignore malformed capabilities
        }

        return ([], false);
    }

    private static (IReadOnlyList<string> Harnesses, bool SupportsTunnels) ExtractCaps(JsonElement obj)
    {
        var list = new List<string>();
        bool tunnels = obj.TryGetProperty("tunnel", out _);
        if (obj.TryGetProperty("acp", out var acp) && acp.ValueKind == JsonValueKind.Object &&
            acp.TryGetProperty("harnesses", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in hArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                {
                    list.Add(s);
                }
            }
        }

        return (list, tunnels);
    }
}
