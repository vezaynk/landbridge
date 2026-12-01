using System.Text.Json;
using System.Text.Json.Serialization;

namespace Landbridge.Contracts;

public sealed record RunnerShapeRow(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("os")] string? Os,
    [property: JsonPropertyName("arch")] string? Arch,
    [property: JsonPropertyName("endpoint_url")] string? EndpointUrl,
    [property: JsonPropertyName("connected")] bool Connected,
    [property: JsonPropertyName("last_seen_at")] DateTimeOffset? LastSeenAt,
    [property: JsonPropertyName("capabilities")] JsonElement? Capabilities,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

public sealed record ScopeShapeRow(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("classifier_webhook_url")] string? ClassifierWebhookUrl,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("archived_at")] DateTimeOffset? ArchivedAt);

public sealed record SessionShapeRow(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("scope_id")] Guid ScopeId,
    [property: JsonPropertyName("runner_id")] Guid RunnerId,
    [property: JsonPropertyName("parent_session_id")] Guid? ParentSessionId,
    [property: JsonPropertyName("harness")] string Harness,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("label")] string? Label,
    [property: JsonPropertyName("desired_state")] string DesiredState,
    [property: JsonPropertyName("observed_state")] string ObservedState,
    [property: JsonPropertyName("harness_session_ref")] string? HarnessSessionRef,
    [property: JsonPropertyName("approved_plan")] string? ApprovedPlan,
    [property: JsonPropertyName("approved_plan_at")] DateTimeOffset? ApprovedPlanAt,
    [property: JsonPropertyName("input_tokens")] long InputTokens,
    [property: JsonPropertyName("output_tokens")] long OutputTokens,
    [property: JsonPropertyName("cost_usd")] decimal? CostUsd,
    [property: JsonPropertyName("error_detail")] string? ErrorDetail,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt);

public sealed record SessionMessageShapeRow(
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("session_id")] Guid SessionId,
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("structured")] JsonElement? Structured,
    [property: JsonPropertyName("traceparent")] string? Traceparent,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("read_at")] DateTimeOffset? ReadAt);

public sealed record AttentionItemShapeRow(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("scope_id")] Guid? ScopeId,
    [property: JsonPropertyName("runner_id")] Guid? RunnerId,
    [property: JsonPropertyName("session_id")] Guid? SessionId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("payload")] JsonElement? Payload,
    [property: JsonPropertyName("resolution")] JsonElement? Resolution,
    [property: JsonPropertyName("traceparent")] string? Traceparent,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("resolved_at")] DateTimeOffset? ResolvedAt);

public sealed record PreviewShapeRow(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("scope_id")] Guid ScopeId,
    [property: JsonPropertyName("runner_id")] Guid RunnerId,
    [property: JsonPropertyName("session_id")] Guid? SessionId,
    [property: JsonPropertyName("target_port")] int TargetPort,
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("is_public")] bool IsPublic,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("closed_at")] DateTimeOffset? ClosedAt);

public sealed record TunnelShapeRow(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("scope_id")] Guid ScopeId,
    [property: JsonPropertyName("runner_id")] Guid RunnerId,
    [property: JsonPropertyName("session_id")] Guid? SessionId,
    [property: JsonPropertyName("preview_id")] Guid? PreviewId,
    [property: JsonPropertyName("target_port")] int TargetPort,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("closed_at")] DateTimeOffset? ClosedAt);

public sealed record TelemetrySpanShapeRow(
    [property: JsonPropertyName("span_id")] string SpanId,
    [property: JsonPropertyName("trace_id")] string TraceId,
    [property: JsonPropertyName("parent_span_id")] string? ParentSpanId,
    [property: JsonPropertyName("scope_id")] Guid? ScopeId,
    [property: JsonPropertyName("runner_id")] Guid? RunnerId,
    [property: JsonPropertyName("session_id")] Guid? SessionId,
    [property: JsonPropertyName("service_name")] string ServiceName,
    [property: JsonPropertyName("source_node")] string? SourceNode,
    [property: JsonPropertyName("target_node")] string? TargetNode,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("start_time")] DateTimeOffset StartTime,
    [property: JsonPropertyName("duration_ms")] double DurationMs,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("attributes")] JsonElement? Attributes);

public sealed record SystemSettingShapeRow(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("value")] string? Value,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt);
