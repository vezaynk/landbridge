using System.Text.Json;
using System.Text.Json.Serialization;

namespace Landbridge.Contracts;

// --- Runner Plugin Contract ---

public interface IModuleContext
{
    Guid RunnerId { get; }
    ValueTask EmitAsync(string type, JsonElement payload, string? traceparent = null, CancellationToken ct = default);
}

public interface IRunnerModule : IAsyncDisposable
{
    string ModuleName { get; }
    JsonElement GetCapabilities();
    Task HandleEnvelopeAsync(RunnerEnvelope envelope, IModuleContext context, CancellationToken ct);
}

// --- Runner Bus Envelopes ---

public sealed record RunnerEnvelope(
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("runner_id")] Guid RunnerId,
    [property: JsonPropertyName("direction")] string Direction,
    [property: JsonPropertyName("module")] string Module,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("payload")] JsonElement Payload,
    [property: JsonPropertyName("traceparent")] string? Traceparent,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

public sealed record RunnerOutboundEvent(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("module")] string Module,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("payload")] JsonElement Payload,
    [property: JsonPropertyName("traceparent")] string? Traceparent = null);

public sealed record RunnerOutboxBatch(
    [property: JsonPropertyName("ack_up_to_seq")] long AckUpToSeq,
    [property: JsonPropertyName("os")] string? Os,
    [property: JsonPropertyName("arch")] string? Arch,
    [property: JsonPropertyName("capabilities")] Dictionary<string, JsonElement>? Capabilities,
    [property: JsonPropertyName("events")] IReadOnlyList<RunnerOutboundEvent> Events,
    [property: JsonPropertyName("label")] string? Label = null);

public sealed record RunnerOutboxResponse(
    [property: JsonPropertyName("label")] string? Label,
    [property: JsonPropertyName("runner_id")] Guid? RunnerId = null);

// --- ACP Module Payloads ---

public sealed record AcpPermissionOptionDto(
    [property: JsonPropertyName("option_id")] string OptionId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind);

public sealed record AcpStartPayload(
    [property: JsonPropertyName("session_id")] Guid SessionId,
    [property: JsonPropertyName("harness")] string Harness,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("resume_ref")] string? ResumeRef,
    [property: JsonPropertyName("worker_mcp_url")] string WorkerMcpUrl,
    [property: JsonPropertyName("worker_token")] string WorkerToken,
    [property: JsonPropertyName("remote_endpoint_url")] string? RemoteEndpointUrl = null,
    [property: JsonPropertyName("remote_auth_header")] string? RemoteAuthHeader = null);

public sealed record AcpWakePayload(
    [property: JsonPropertyName("session_id")] Guid SessionId,
    [property: JsonPropertyName("harness")] string Harness,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("resume_ref")] string? ResumeRef,
    [property: JsonPropertyName("worker_mcp_url")] string WorkerMcpUrl,
    [property: JsonPropertyName("worker_token")] string WorkerToken,
    [property: JsonPropertyName("remote_endpoint_url")] string? RemoteEndpointUrl = null,
    [property: JsonPropertyName("remote_auth_header")] string? RemoteAuthHeader = null);

public sealed record AcpPermissionVerdictPayload(
    [property: JsonPropertyName("session_id")] Guid SessionId,
    [property: JsonPropertyName("request_id")] Guid RequestId,
    [property: JsonPropertyName("option_id")] string? OptionId,
    [property: JsonPropertyName("cancelled")] bool Cancelled = false);

public sealed record AcpStopPayload(
    [property: JsonPropertyName("session_id")] Guid SessionId);

public sealed record AcpStateEvent(
    [property: JsonPropertyName("session_id")] Guid SessionId,
    [property: JsonPropertyName("observed_state")] string ObservedState,
    [property: JsonPropertyName("harness_session_ref")] string? HarnessSessionRef = null,
    [property: JsonPropertyName("error")] string? Error = null);

public sealed record AcpPermissionRequestEvent(
    [property: JsonPropertyName("session_id")] Guid SessionId,
    [property: JsonPropertyName("request_id")] Guid RequestId,
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("tool_kind")] string? ToolKind,
    [property: JsonPropertyName("input")] JsonElement Input,
    [property: JsonPropertyName("options")] IReadOnlyList<AcpPermissionOptionDto> Options);

public sealed record AcpUsageEvent(
    [property: JsonPropertyName("session_id")] Guid SessionId,
    [property: JsonPropertyName("input_tokens")] long InputTokens,
    [property: JsonPropertyName("output_tokens")] long OutputTokens,
    [property: JsonPropertyName("cost_usd")] decimal? CostUsd);

public sealed record AcpToolSpanEvent(
    [property: JsonPropertyName("session_id")] Guid SessionId,
    [property: JsonPropertyName("tool_call_id")] string ToolCallId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("input_json")] string? InputJson,
    [property: JsonPropertyName("duration_ms")] double DurationMs);

// --- Tunnel Module Payloads ---

public sealed record TunnelOpenPayload(
    [property: JsonPropertyName("tunnel_id")] Guid TunnelId,
    [property: JsonPropertyName("relay_url")] string RelayUrl,
    [property: JsonPropertyName("grant_token")] string GrantToken,
    [property: JsonPropertyName("target_port")] int TargetPort);

public sealed record TunnelClosePayload(
    [property: JsonPropertyName("tunnel_id")] Guid TunnelId);

public sealed record TunnelStateEvent(
    [property: JsonPropertyName("tunnel_id")] Guid TunnelId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("error")] string? Error = null);

// --- RFC 8628 Device Authorization ---

public sealed record DeviceAuthStartRequest(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("os")] string? Os = null,
    [property: JsonPropertyName("arch")] string? Arch = null,
    [property: JsonPropertyName("capabilities")] JsonElement? Capabilities = null);

public sealed record DeviceAuthStartResponse(
    [property: JsonPropertyName("device_code")] string DeviceCode,
    [property: JsonPropertyName("user_code")] string UserCode,
    [property: JsonPropertyName("verification_uri")] string VerificationUri,
    [property: JsonPropertyName("verification_uri_complete")] string VerificationUriComplete,
    [property: JsonPropertyName("expires_in")] int ExpiresInSeconds,
    [property: JsonPropertyName("interval")] int IntervalSeconds);

public sealed record DeviceAuthPollRequest(
    [property: JsonPropertyName("grant_type")] string GrantType,
    [property: JsonPropertyName("device_code")] string DeviceCode);

public sealed record OAuthTokenResponse(
    [property: JsonPropertyName("access_token")] string? AccessToken = null,
    [property: JsonPropertyName("token_type")] string? TokenType = null,
    [property: JsonPropertyName("scope")] string? Scope = null,
    [property: JsonPropertyName("subject_id")] Guid? SubjectId = null,
    [property: JsonPropertyName("server_url")] string? ServerUrl = null,
    [property: JsonPropertyName("error")] string? Error = null);

public sealed record ResolveAttentionHttpResponse(
    [property: JsonPropertyName("resolved")] bool Resolved,
    [property: JsonPropertyName("redirect_url")] string? RedirectUrl = null);

// --- Classifier Webhook Contract ---

public sealed record ClassifyRequest(
    [property: JsonPropertyName("session_id")] Guid SessionId,
    [property: JsonPropertyName("scope_id")] Guid ScopeId,
    [property: JsonPropertyName("runner_id")] Guid RunnerId,
    [property: JsonPropertyName("harness")] string Harness,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("tool_kind")] string? ToolKind,
    [property: JsonPropertyName("input")] JsonElement Input,
    [property: JsonPropertyName("options")] IReadOnlyList<AcpPermissionOptionDto> Options,
    [property: JsonPropertyName("latest_prompt")] string? LatestPrompt,
    [property: JsonPropertyName("approved_plan")] string? ApprovedPlan);

public sealed record ClassifyResponse(
    [property: JsonPropertyName("approved")] bool Approved);

public sealed record ClassifierModeDto(
    [property: JsonPropertyName("mode")] string Mode);

// --- Relay & Preview Contracts ---

public static class RelayHeaders
{
    public const string TunnelId = "X-Landbridge-Tunnel-Id";
    public const string Grant = "X-Landbridge-Grant";
    public const string Role = "X-Landbridge-Role";
    public const string Producer = "producer";
    public const string Consumer = "consumer";
}

public sealed record RelayValidateRequest(
    [property: JsonPropertyName("tunnel_id")] Guid TunnelId,
    [property: JsonPropertyName("grant_token")] string GrantToken);

public sealed record RelayValidateResponse(
    [property: JsonPropertyName("valid")] bool Valid);

public sealed record PreviewConnectRequest(
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("cookie_token")] string? CookieToken = null);

public sealed record PreviewConnectResponse(
    [property: JsonPropertyName("found")] bool Found,
    [property: JsonPropertyName("authorized")] bool Authorized,
    [property: JsonPropertyName("tunnel_id")] Guid? TunnelId = null,
    [property: JsonPropertyName("grant_token")] string? GrantToken = null,
    [property: JsonPropertyName("relay_ws_url")] string? RelayWsUrl = null);

// --- Operator HTTP Mutation DTOs (Dashboard -> Server) ---

public sealed record ResolveAttentionHttpRequest(
    [property: JsonPropertyName("decision")] string Decision,
    [property: JsonPropertyName("option_id")] string? OptionId = null,
    [property: JsonPropertyName("answer")] string? Answer = null);

public sealed record RegisterRemoteAcpRequest(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("endpoint_url")] string EndpointUrl,
    [property: JsonPropertyName("auth_header")] string? AuthHeader = null);

public sealed record UpdateRunnerLabelRequest(
    [property: JsonPropertyName("label")] string Label);

public sealed record UpdateClassifierWebhookRequest(
    [property: JsonPropertyName("webhook_url")] string? WebhookUrl,
    [property: JsonPropertyName("scope_id")] Guid? ScopeId = null);

public sealed record OperatorSessionMessageRequest(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("body")] string Body);

public sealed record OpenTunnelHttpRequest(
    [property: JsonPropertyName("scope_id")] Guid ScopeId,
    [property: JsonPropertyName("runner_id")] Guid RunnerId,
    [property: JsonPropertyName("target_port")] int TargetPort,
    [property: JsonPropertyName("session_id")] Guid? SessionId = null);

public sealed record OpenTunnelHttpResponse(
    [property: JsonPropertyName("tunnel_id")] Guid TunnelId,
    [property: JsonPropertyName("grant_token")] string GrantToken,
    [property: JsonPropertyName("relay_ws_url")] string RelayWsUrl);

public sealed record MintLeadScopeRequest(
    [property: JsonPropertyName("label")] string Label);

public sealed record MintLeadScopeResponse(
    [property: JsonPropertyName("scope_id")] Guid ScopeId,
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("mcp_url")] string McpUrl,
    [property: JsonPropertyName("capability_mcp_url")] string CapabilityMcpUrl);

