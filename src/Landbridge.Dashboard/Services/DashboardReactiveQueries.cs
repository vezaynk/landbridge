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

public sealed class DashboardReactiveQueries
{
    private static readonly ShapeDefinition<RunnerShapeRow> RunnersShape = new("runners");
    private static readonly ShapeDefinition<ScopeShapeRow> ScopesShape = new("scopes");
    private static readonly ShapeDefinition<SessionShapeRow> SessionsShape = new("sessions");
    private static readonly ShapeDefinition<AttentionItemShapeRow> OpenAttentionShape =
        ShapeDefinition.ForTable<AttentionItemShapeRow>("attention_items", where: "status = 'open'");
    private static readonly ShapeDefinition<SystemSettingShapeRow> SettingsShape = new("system_settings");
    private static readonly ShapeDefinition<PreviewShapeRow> OpenPreviewsShape =
        ShapeDefinition.ForTable<PreviewShapeRow>("previews", where: "status = 'open'");
    private static readonly ShapeDefinition<TunnelShapeRow> OpenTunnelsShape =
        ShapeDefinition.ForTable<TunnelShapeRow>("tunnels", where: "status = 'open'");
    private static readonly ShapeDefinition<TelemetrySpanShapeRow> SpansShape = new("telemetry_spans");

    private readonly IElectricClient _electric;
    private readonly IObservable<ImmutableDictionary<Guid, RunnerShapeRow>> _runners;
    private readonly IObservable<ImmutableDictionary<Guid, ScopeShapeRow>> _scopes;
    private readonly IObservable<ImmutableDictionary<Guid, SessionShapeRow>> _sessions;
    private readonly IObservable<ImmutableDictionary<string, SystemSettingShapeRow>> _settings;
    private readonly IObservable<IReadOnlyList<AttentionItemShapeRow>> _openAttention;
    private readonly IObservable<IReadOnlyList<RunnerFleetCard>> _fleet;
    private readonly IObservable<TopologySnapshot> _topology;

    public DashboardReactiveQueries(IElectricClient electric)
    {
        _electric = electric;

        // Built once so components that render them keep a single subscription across re-renders. ObserveShape (not
        // GetShape) because these outlive idle eviction: each subscription looks up the current cached shape.
        _runners = electric.ObserveShape(RunnersShape).IndexBy(r => r.Id);
        _scopes = electric.ObserveShape(ScopesShape).IndexBy(s => s.Id);
        _sessions = electric.ObserveShape(SessionsShape).IndexBy(s => s.Id);
        _settings = electric.ObserveShape(SettingsShape).IndexBy(s => s.Key);

        _openAttention = electric.ObserveShape(OpenAttentionShape)
            .Rows()
            .Select(rows => (IReadOnlyList<AttentionItemShapeRow>)rows.OrderByDescending(a => a.CreatedAt).ToList());

        _fleet = _runners.CombineLatest(
            _sessions,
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

        _topology = Observable.CombineLatest(
            _scopes,
            _runners,
            _sessions,
            electric.ObserveShape(OpenPreviewsShape).Rows(),
            electric.ObserveShape(OpenTunnelsShape).Rows(),
            electric.ObserveShape(SpansShape).Rows(),
            _openAttention,
            (scopes, runners, sessions, previews, tunnels, spans, attention) =>
            {
                var cutoff = DateTimeOffset.UtcNow.AddMinutes(-15);
                var edges = spans
                    .Where(s => s.StartTime >= cutoff && !string.IsNullOrEmpty(s.SourceNode) && !string.IsNullOrEmpty(s.TargetNode))
                    .GroupBy(s => (Source: s.SourceNode!, Target: s.TargetNode!))
                    .Select(g => new TopologyEdgeView(g.Key.Source, g.Key.Target, g.Count(), g.Max(x => x.StartTime)))
                    .ToList();

                return new TopologySnapshot(
                    scopes.Values.Where(s => s.ArchivedAt == null).OrderBy(s => s.Label).ToList(),
                    runners.Values.OrderBy(r => r.Label).ToList(),
                    sessions.Values.OrderByDescending(s => s.CreatedAt).ToList(),
                    previews,
                    tunnels,
                    edges,
                    attention.Count);
            });
    }

    public IObservable<ImmutableDictionary<Guid, RunnerShapeRow>> Runners() => _runners;

    public IObservable<ImmutableDictionary<Guid, ScopeShapeRow>> Scopes() => _scopes;

    public IObservable<ImmutableDictionary<Guid, SessionShapeRow>> Sessions() => _sessions;

    public IObservable<IReadOnlyList<AttentionItemShapeRow>> OpenAttention() => _openAttention;

    public IObservable<ImmutableDictionary<string, SystemSettingShapeRow>> Settings() => _settings;

    public IObservable<IReadOnlyList<RunnerFleetCard>> ObserveFleet() => _fleet;

    public IObservable<TopologySnapshot> ObserveTopology() => _topology;

    /// <summary>Builds a new observable per call; render it with <c>Dependencies="@sessionId"</c>.</summary>
    public IObservable<SessionDetailSnapshot> ObserveSessionDetail(Guid sessionId)
    {
        ShapeDefinition<TRow> ForSession<TRow>(string table) =>
            ShapeDefinition.ForTable<TRow>(table, where: "session_id = $1", whereParams: [sessionId.ToString()]);

        return Observable.CombineLatest(
            Sessions(),
            Runners(),
            Scopes(),
            _electric.ObserveShape(ForSession<SessionMessageShapeRow>("session_messages")).Rows(),
            _electric.ObserveShape(ForSession<TelemetrySpanShapeRow>("telemetry_spans")).Rows(),
            _electric.ObserveShape(ForSession<PreviewShapeRow>("previews")).Rows(),
            _electric.ObserveShape(ForSession<TunnelShapeRow>("tunnels")).Rows(),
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
                    messages.OrderBy(m => m.Seq).ToList(),
                    spans.OrderBy(s => s.StartTime).ToList(),
                    previews.Where(p => p.Status == "open").ToList(),
                    tunnels.Where(t => t.Status == "open").ToList());
            });
    }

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
