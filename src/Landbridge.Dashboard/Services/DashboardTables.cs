using System.Text.Json;
using ElectricSql;
using Landbridge.Contracts;
using LiveSet;
using LiveSet.Blazor;
using LiveSet.ElectricSql;

namespace Landbridge.Dashboard.Services;

public sealed record SessionHeaderView(
    SessionShapeRow Session,
    string? RunnerLabel);

public readonly record struct RunningSessionRef(
    Guid Id,
    Guid RunnerId);

public readonly record struct TopologyRunnerSummary(
    Guid Id,
    string Label,
    bool Connected);

public readonly record struct TopologySessionItem(
    Guid Id,
    Guid ScopeId,
    Guid RunnerId,
    string? RunnerLabel,
    string DisplayName,
    string DesiredState,
    string ObservedState,
    DateTimeOffset CreatedAt);

public readonly record struct SpanEdgeSample(
    string SpanId,
    string SourceNode,
    string TargetNode,
    DateTimeOffset StartTime);

public readonly record struct TopologyEdgeView(
    string SourceNode,
    string TargetNode,
    int SpanCount,
    DateTimeOffset LastSeenAt);

public sealed class RunnerFleetItem(
    RunnerShapeRow runner,
    IReadOnlyList<string> harnesses,
    bool supportsTunnels) : IEquatable<RunnerFleetItem>
{
    public static readonly LiveOrder<RunnerFleetItem> ByLabelOrder =
        LiveOrder.By(static (RunnerFleetItem item) => item.Runner.Label, StringComparer.Ordinal)
            .ThenBy(static item => item.Runner.Id);

    public RunnerShapeRow Runner { get; } = runner;

    public IReadOnlyList<string> Harnesses { get; } = harnesses;

    public bool SupportsTunnels { get; } = supportsTunnels;

    public static RunnerFleetItem FromRow(RunnerShapeRow row)
    {
        var (harnesses, supportsTunnels) = DashboardCapabilities.Parse(row.Capabilities);
        return new RunnerFleetItem(row, harnesses, supportsTunnels);
    }

    public bool Equals(RunnerFleetItem? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        var a = Runner;
        var b = other.Runner;
        return a.Id == b.Id
            && a.Connected == b.Connected
            && SupportsTunnels == other.SupportsTunnels
            && string.Equals(a.Kind, b.Kind, StringComparison.Ordinal)
            && string.Equals(a.Label, b.Label, StringComparison.Ordinal)
            && string.Equals(a.Os, b.Os, StringComparison.Ordinal)
            && string.Equals(a.Arch, b.Arch, StringComparison.Ordinal)
            && string.Equals(a.EndpointUrl, b.EndpointUrl, StringComparison.Ordinal)
            && Harnesses.SequenceEqual(other.Harnesses, StringComparer.Ordinal);
    }

    public override bool Equals(object? obj) => Equals(obj as RunnerFleetItem);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Runner.Id);
        hash.Add(Runner.Kind, StringComparer.Ordinal);
        hash.Add(Runner.Label, StringComparer.Ordinal);
        hash.Add(Runner.Os, StringComparer.Ordinal);
        hash.Add(Runner.Arch, StringComparer.Ordinal);
        hash.Add(Runner.EndpointUrl, StringComparer.Ordinal);
        hash.Add(Runner.Connected);
        hash.Add(SupportsTunnels);
        foreach (var harness in Harnesses)
        {
            hash.Add(harness, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }
}

public static class DashboardCapabilities
{
    public static (IReadOnlyList<string> Harnesses, bool SupportsTunnels) Parse(JsonElement? raw)
    {
        if (raw is null)
        {
            return ([], false);
        }

        try
        {
            var root = raw.Value;
            if (root.ValueKind == JsonValueKind.String && root.GetString() is { } jsonStr)
            {
                using var parsed = JsonDocument.Parse(jsonStr);
                return Extract(parsed.RootElement);
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                return Extract(root);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed capabilities payloads.
        }

        return ([], false);
    }

    private static (IReadOnlyList<string> Harnesses, bool SupportsTunnels) Extract(JsonElement obj)
    {
        var list = new List<string>();
        var tunnels = obj.TryGetProperty("tunnel", out _);
        if (obj.TryGetProperty("acp", out var acp) && acp.ValueKind == JsonValueKind.Object &&
            acp.TryGetProperty("harnesses", out var harnesses) && harnesses.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in harnesses.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name)
                {
                    list.Add(name);
                }
            }
        }

        return (list, tunnels);
    }
}

public static class DashboardTopology
{
    public static IReadOnlyList<TopologyEdgeView> BuildActiveEdges(IReadOnlyList<SpanEdgeSample> spans, DateTimeOffset cutoff)
    {
        if (spans.Count == 0)
        {
            return [];
        }

        Dictionary<(string Source, string Target), (int Count, DateTimeOffset LastSeen)>? aggregates = null;
        foreach (var span in spans)
        {
            if (span.StartTime < cutoff)
            {
                continue;
            }

            var key = (span.SourceNode, span.TargetNode);
            aggregates ??= [];
            if (aggregates.TryGetValue(key, out var current))
            {
                aggregates[key] = (current.Count + 1, span.StartTime > current.LastSeen ? span.StartTime : current.LastSeen);
            }
            else
            {
                aggregates[key] = (1, span.StartTime);
            }
        }

        if (aggregates is null)
        {
            return [];
        }

        var list = new List<TopologyEdgeView>(aggregates.Count);
        foreach (var ((source, target), (count, lastSeen)) in aggregates)
        {
            list.Add(new TopologyEdgeView(source, target, count, lastSeen));
        }

        list.Sort(static (a, b) => b.LastSeenAt.CompareTo(a.LastSeenAt));
        return list;
    }
}

public sealed class DashboardDb(
    ILiveTable<RunnerShapeRow, Guid> runners,
    ILiveTable<ScopeShapeRow, Guid> scopes,
    ILiveTable<SessionShapeRow, Guid> sessions,
    ILiveTable<SessionMessageShapeRow, Guid> messages,
    ILiveTable<AttentionItemShapeRow, Guid> attentionItems,
    ILiveTable<PreviewShapeRow, Guid> openPreviews,
    ILiveTable<TunnelShapeRow, Guid> openTunnels,
    ILiveTable<TelemetrySpanShapeRow, string> spans,
    ILiveTable<SystemSettingShapeRow, string> systemSettings)
{
    public ILiveTable<RunnerShapeRow, Guid> Runners { get; } = runners;

    public ILiveTable<ScopeShapeRow, Guid> Scopes { get; } = scopes;

    public ILiveTable<SessionShapeRow, Guid> Sessions { get; } = sessions;

    public ILiveTable<SessionMessageShapeRow, Guid> Messages { get; } = messages;

    public ILiveTable<AttentionItemShapeRow, Guid> AttentionItems { get; } = attentionItems;

    public ILiveTable<PreviewShapeRow, Guid> OpenPreviews { get; } = openPreviews;

    public ILiveTable<TunnelShapeRow, Guid> OpenTunnels { get; } = openTunnels;

    public ILiveTable<TelemetrySpanShapeRow, string> Spans { get; } = spans;

    public ILiveTable<SystemSettingShapeRow, string> SystemSettings { get; } = systemSettings;
}

public static class DashboardTables
{
    public const string ClassifierWebhookSettingKey = "classifier_webhook_url";

    public static readonly LiveIndex<SessionShapeRow, Guid> SessionsById = new(static s => s.Id);
    public static readonly LiveIndex<SessionMessageShapeRow, Guid> MessagesBySession = new(static m => m.SessionId);
    public static readonly LiveIndex<TelemetrySpanShapeRow, Guid?> SpansBySession = new(static s => s.SessionId);

    public static LiveSetBuilder AddDashboardLiveSet(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<DashboardDb>();

        return services.AddLiveSet()
            .AddBlazor()
            .AddTable<RunnerShapeRow, Guid>(static r => r.Id, static t => t
                .Electric("runners")
                .OnUpdate(PersistRunnerUpdateAsync))
            .AddTable<ScopeShapeRow, Guid>(static s => s.Id, static t => t
                .Electric("scopes")
                .OnUpdate(PersistScopeUpdateAsync))
            .AddTable<SessionShapeRow, Guid>(static s => s.Id, static t => t
                .Electric("sessions")
                .OnUpdate(PersistSessionUpdateAsync))
            .AddTable<SessionMessageShapeRow, Guid>(static m => m.Id, static t => t
                .Electric("session_messages"))
            .AddTable<AttentionItemShapeRow, Guid>(static a => a.Id, static t => t
                .Electric("attention_items", where: "status = 'open'"))
            .AddTable<PreviewShapeRow, Guid>(static p => p.Id, static t => t
                .Electric("previews", where: "status = 'open'"))
            .AddTable<TunnelShapeRow, Guid>(static t => t.Id, static t => t
                .Electric("tunnels", where: "status = 'open'"))
            .AddTable<TelemetrySpanShapeRow, string>(static s => s.SpanId, static t => t
                .Electric("telemetry_spans"))
            .AddTable<SystemSettingShapeRow, string>(static s => s.Key, static t => t
                .Electric("system_settings")
                .OnInsert(PersistSettingAsync)
                .OnUpdate(PersistSettingAsync));
    }

    private static async Task<ulong?> PersistRunnerUpdateAsync(MutationContext<RunnerShapeRow, Guid> ctx)
    {
        var api = ctx.Services.GetRequiredService<ServerApiClient>();
        var original = ctx.Original;
        var modified = ctx.Modified;
        ulong? txid = null;

        if (original is not null && modified is not null && !string.Equals(original.Label, modified.Label, StringComparison.Ordinal))
        {
            txid = await api.UpdateRunnerLabelAsync(ctx.Key, modified.Label, ctx.CancellationToken);
        }

        if (original is { Connected: true } && modified is { Connected: false })
        {
            txid = await api.RevokeRunnerAsync(ctx.Key, ctx.CancellationToken) ?? txid;
        }

        return txid;
    }

    private static async Task<ulong?> PersistScopeUpdateAsync(MutationContext<ScopeShapeRow, Guid> ctx) =>
        ctx.Modified is { ArchivedAt: not null }
            ? await ctx.Services.GetRequiredService<ServerApiClient>().RevokeScopeAsync(ctx.Key, ctx.CancellationToken)
            : null;

    private static async Task<ulong?> PersistSessionUpdateAsync(MutationContext<SessionShapeRow, Guid> ctx) =>
        ctx.Modified is { DesiredState: "stopped" }
            ? await ctx.Services.GetRequiredService<ServerApiClient>().StopSessionAsync(ctx.Key, ctx.CancellationToken)
            : null;

    private static async Task<ulong?> PersistSettingAsync(MutationContext<SystemSettingShapeRow, string> ctx)
    {
        if (!string.Equals(ctx.Key, ClassifierWebhookSettingKey, StringComparison.Ordinal))
        {
            throw new NotSupportedException($"Unsupported system setting mutation key '{ctx.Key}'.");
        }

        var api = ctx.Services.GetRequiredService<ServerApiClient>();
        return await api.UpdateClassifierWebhookAsync(ctx.Modified?.Value, ct: ctx.CancellationToken);
    }
}
