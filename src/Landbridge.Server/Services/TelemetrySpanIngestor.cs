using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Landbridge.Contracts;
using Landbridge.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Landbridge.Server.Services;

public sealed record SpanIngestItem(
    string SpanId,
    string TraceId,
    string? ParentSpanId,
    Guid? ScopeId,
    Guid? RunnerId,
    Guid? SessionId,
    string ServiceName,
    string? SourceNode,
    string? TargetNode,
    string Name,
    string Kind,
    DateTimeOffset StartTime,
    double DurationMs,
    string Status,
    string? AttributesJson);

public sealed class TelemetrySpanIngestor : BackgroundService
{
    private readonly IDbContextFactory<LandbridgeDbContext> _dbFactory;
    private readonly ILogger<TelemetrySpanIngestor> _logger;
    private readonly Channel<SpanIngestItem> _channel = Channel.CreateBounded<SpanIngestItem>(
        new BoundedChannelOptions(4096) { FullMode = BoundedChannelFullMode.DropOldest });
    private ActivityListener? _listener;

    public TelemetrySpanIngestor(IDbContextFactory<LandbridgeDbContext> dbFactory, ILogger<TelemetrySpanIngestor> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public void Enqueue(SpanIngestItem item) => _channel.Writer.TryWrite(item);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Landbridge",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = OnActivityStopped,
        };
        ActivitySource.AddActivityListener(_listener);

        DateTimeOffset lastPrune = DateTimeOffset.MinValue;
        var batch = new List<SpanIngestItem>(64);

        try
        {
            while (await _channel.Reader.WaitToReadAsync(stoppingToken))
            {
                batch.Clear();
                while (batch.Count < 64 && _channel.Reader.TryRead(out var item))
                {
                    batch.Add(item);
                }

                if (batch.Count > 0)
                {
                    await FlushBatchAsync(batch, stoppingToken);
                }

                var now = DateTimeOffset.UtcNow;
                if (now - lastPrune > TimeSpan.FromHours(1))
                {
                    lastPrune = now;
                    await PruneOldSpansAsync(now.AddDays(-7), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        finally
        {
            _listener.Dispose();
        }
    }

    private void OnActivityStopped(Activity activity)
    {
        Guid? scopeId = TryTagGuid(activity, "landbridge.scope_id");
        Guid? runnerId = TryTagGuid(activity, "landbridge.runner_id");
        Guid? sessionId = TryTagGuid(activity, "landbridge.session_id");
        string? sourceNode = activity.GetTagItem("landbridge.source_node")?.ToString();
        string? targetNode = activity.GetTagItem("landbridge.target_node")?.ToString();

        var attrs = new Dictionary<string, string>();
        foreach (var (k, v) in activity.TagObjects)
        {
            if (v is not null)
            {
                attrs[k] = v.ToString() ?? "";
            }
        }

        Enqueue(new SpanIngestItem(
            SpanId: activity.SpanId.ToHexString(),
            TraceId: activity.TraceId.ToHexString(),
            ParentSpanId: activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString(),
            ScopeId: scopeId,
            RunnerId: runnerId,
            SessionId: sessionId,
            ServiceName: "landbridge-server",
            SourceNode: sourceNode,
            TargetNode: targetNode,
            Name: activity.DisplayName,
            Kind: activity.Kind.ToString(),
            StartTime: new DateTimeOffset(activity.StartTimeUtc, TimeSpan.Zero),
            DurationMs: activity.Duration.TotalMilliseconds,
            Status: activity.Status == ActivityStatusCode.Error ? "Error" : "Ok",
            AttributesJson: JsonSerializer.Serialize(attrs, LandbridgeJsonContext.Default.DictionaryStringString)));
    }

    private async Task FlushBatchAsync(List<SpanIngestItem> batch, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            foreach (var item in batch)
            {
                bool exists = await db.TelemetrySpans.AnyAsync(s => s.SpanId == item.SpanId, ct);
                if (exists)
                {
                    continue;
                }

                db.TelemetrySpans.Add(new TelemetrySpanEntity
                {
                    SpanId = item.SpanId,
                    TraceId = item.TraceId,
                    ParentSpanId = item.ParentSpanId,
                    ScopeId = item.ScopeId,
                    RunnerId = item.RunnerId,
                    SessionId = item.SessionId,
                    ServiceName = item.ServiceName,
                    SourceNode = item.SourceNode,
                    TargetNode = item.TargetNode,
                    Name = item.Name,
                    Kind = item.Kind,
                    StartTime = item.StartTime,
                    DurationMs = item.DurationMs,
                    Status = item.Status,
                    Attributes = item.AttributesJson,
                });
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to flush {Count} telemetry spans", batch.Count);
        }
    }

    private async Task PruneOldSpansAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await db.TelemetrySpans.Where(s => s.StartTime < cutoff).ExecuteDeleteAsync(ct);
        }
        catch
        {
            // Best-effort retention prune
        }
    }

    private static Guid? TryTagGuid(Activity activity, string key) =>
        Guid.TryParse(activity.GetTagItem(key)?.ToString(), out var g) ? g : null;
}
