namespace Landbridge.Server.Data;

public sealed class CredentialEntity
{
    public Guid Id { get; set; }
    public required string Kind { get; set; } // operator | lead | runner | worker | remote_acp_secret
    public required string TokenHash { get; set; }
    public string? EncryptedSecret { get; set; } // Used only for outbound remote_acp auth header
    public Guid? SubjectId { get; set; }
    public required string Label { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class DeviceAuthorizationEntity
{
    public Guid Id { get; set; }
    public required string SecretHash { get; set; }
    public required string UserCode { get; set; }
    public required string GrantFlow { get; set; } // device_code | authorization_code
    public required string Kind { get; set; } // runner | lead
    public required string RequestedLabel { get; set; }
    public string? Metadata { get; set; } // jsonb
    public string? ClientId { get; set; }
    public string? RedirectUri { get; set; }
    public string? State { get; set; }
    public string? CodeChallenge { get; set; }
    public required string Status { get; set; } // pending | approved | denied | consumed
    public string? IssuedSecret { get; set; } // ephemeral secret until consumed once, then wiped
    public Guid? IssuedSubjectId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class RunnerEntity
{
    public Guid Id { get; set; }
    public required string Kind { get; set; } // daemon | remote_acp
    public required string Label { get; set; }
    public string? Os { get; set; }
    public string? Arch { get; set; }
    public string? EndpointUrl { get; set; }
    public bool Connected { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public string? Capabilities { get; set; } // jsonb
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ScopeEntity
{
    public Guid Id { get; set; }
    public required string Label { get; set; }
    public string? ClassifierWebhookUrl { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

public sealed class RunnerEnvelopeEntity
{
    public long Seq { get; set; }
    public Guid Id { get; set; }
    public Guid RunnerId { get; set; }
    public required string Direction { get; set; } // to_runner | from_runner
    public required string Module { get; set; } // acp | tunnel
    public required string Type { get; set; }
    public required string Payload { get; set; } // jsonb
    public string? Traceparent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? AckedAt { get; set; }
}

public sealed class SessionEntity
{
    public Guid Id { get; set; }
    public Guid ScopeId { get; set; }
    public Guid RunnerId { get; set; }
    public Guid? ParentSessionId { get; set; }
    public required string Harness { get; set; }
    public required string Cwd { get; set; }
    public string? Label { get; set; }
    public required string DesiredState { get; set; } // running | stopped
    public required string ObservedState { get; set; } // starting | idle | busy | waiting_permission | stopped | faulted
    public string? HarnessSessionRef { get; set; }
    public string? ApprovedPlan { get; set; }
    public DateTimeOffset? ApprovedPlanAt { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal? CostUsd { get; set; }
    public string? ErrorDetail { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SessionMessageEntity
{
    public long Seq { get; set; }
    public Guid Id { get; set; }
    public Guid SessionId { get; set; }
    public required string Sender { get; set; } // lead | worker | human
    public required string Kind { get; set; } // prompt | report | plan | question | answer
    public required string Body { get; set; }
    public string? Structured { get; set; } // jsonb
    public string? Traceparent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}

public sealed class AttentionItemEntity
{
    public Guid Id { get; set; }
    public Guid? ScopeId { get; set; }
    public Guid? RunnerId { get; set; }
    public Guid? SessionId { get; set; }
    public required string Kind { get; set; } // device_approval | permission_request | worker_question | session_fault
    public required string Status { get; set; } // open | resolved | cancelled
    public required string Title { get; set; }
    public string? Payload { get; set; } // jsonb
    public string? Resolution { get; set; } // jsonb
    public string? Traceparent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}

public sealed class PreviewEntity
{
    public Guid Id { get; set; }
    public Guid ScopeId { get; set; }
    public Guid RunnerId { get; set; }
    public Guid? SessionId { get; set; }
    public int TargetPort { get; set; }
    public required string Slug { get; set; }
    public bool IsPublic { get; set; }
    public required string Status { get; set; } // open | closed
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

public sealed class TunnelEntity
{
    public Guid Id { get; set; }
    public Guid ScopeId { get; set; }
    public Guid RunnerId { get; set; }
    public Guid? SessionId { get; set; }
    public Guid? PreviewId { get; set; }
    public int TargetPort { get; set; }
    public required string GrantHash { get; set; }
    public required string Status { get; set; } // open | closed
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

public sealed class TelemetrySpanEntity
{
    public required string SpanId { get; set; }
    public required string TraceId { get; set; }
    public string? ParentSpanId { get; set; }
    public Guid? ScopeId { get; set; }
    public Guid? RunnerId { get; set; }
    public Guid? SessionId { get; set; }
    public required string ServiceName { get; set; }
    public string? SourceNode { get; set; }
    public string? TargetNode { get; set; }
    public required string Name { get; set; }
    public required string Kind { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public double DurationMs { get; set; }
    public required string Status { get; set; }
    public string? Attributes { get; set; } // jsonb
}

public sealed class SystemSettingEntity
{
    public required string Key { get; set; }
    public string? Value { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class OAuthClientEntity
{
    public required string ClientId { get; set; }
    public required string ClientName { get; set; }
    public required string RedirectUris { get; set; } // jsonb array of strings
    public DateTimeOffset CreatedAt { get; set; }
}

