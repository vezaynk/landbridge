using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AcpKit;
using AcpKit.Protocol.V1;
using Landbridge.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Landbridge.Acp;

public sealed class AcpRunnerModule : IRunnerModule
{
    public static string BuildDoorbellPrompt(Guid isolationKey, bool isInitialWake = true) =>
        isInitialWake
            ? "You have unread message(s) waiting in Landbridge. Call `landbridge_pull_messages` now to read them. " +
              "Plan for a best-effort isolation for your work (for example a dedicated git worktree path, temp directory, or port range derived from your isolation key while leaving any shared checkout untouched), " +
              "establish that isolation once and reuse it on later turns, and include your isolation strategy when you first propose a plan so the Lead is aware. " +
              $"Use this uuid {isolationKey:D} as an isolation key from which you can derive unique naming that will not conflict with other workers. " +
              "Carry out the work and call `landbridge_send_message` to report results, plans, or questions."
            : "You have unread message(s) waiting in Landbridge. Call `landbridge_pull_messages` now to read them. " +
              $"Reuse any isolation already in place for isolation key {isolationKey:D} (or derive a dedicated git worktree path, temp directory, or port range from {isolationKey:D} if needed while leaving any shared checkout untouched). " +
              "Carry out the work without re-submitting an already-approved plan unless asked, and call `landbridge_send_message` to report results or questions.";

    private readonly IAcpTransport _transport;
    private readonly Func<IReadOnlyList<string>> _resolveAdvertisedHarnesses;
    private readonly ILogger<AcpRunnerModule> _logger;
    private readonly ConcurrentDictionary<Guid, ManagedSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, byte> _initializedDoorbellSessions = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<AcpPermissionVerdictPayload>> _permissionWaiters = new();

    public AcpRunnerModule(
        IAcpTransport transport,
        IEnumerable<string>? advertisedHarnesses = null,
        ILogger<AcpRunnerModule>? logger = null)
    {
        _transport = transport;
        var snapshot = advertisedHarnesses?.ToList() ?? [];
        _resolveAdvertisedHarnesses = () => snapshot;
        _logger = logger ?? NullLogger<AcpRunnerModule>.Instance;
    }

    public AcpRunnerModule(
        IAcpTransport transport,
        Func<IEnumerable<string>> resolveAdvertisedHarnesses,
        ILogger<AcpRunnerModule>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(resolveAdvertisedHarnesses);
        _transport = transport;
        _resolveAdvertisedHarnesses = () => resolveAdvertisedHarnesses().ToList();
        _logger = logger ?? NullLogger<AcpRunnerModule>.Instance;
    }

    public string ModuleName => "acp";

    public JsonElement GetCapabilities()
    {
        var harnesses = _resolveAdvertisedHarnesses().ToList();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("harnesses");
            JsonSerializer.Serialize(writer, harnesses, LandbridgeJsonContext.Default.ListString);
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(stream.ToArray());
        return doc.RootElement.Clone();
    }

    public async Task HandleEnvelopeAsync(RunnerEnvelope envelope, IModuleContext context, CancellationToken ct)
    {
        switch (envelope.Type)
        {
            case "acp.start":
                {
                    var payload = JsonSerializer.Deserialize(envelope.Payload, LandbridgeJsonContext.Default.AcpStartPayload);
                    if (payload is not null)
                    {
                        await EnsureSessionAsync(
                            payload.SessionId,
                            payload.Harness,
                            payload.Cwd,
                            payload.ResumeRef,
                            payload.WorkerMcpUrl,
                            payload.WorkerToken,
                            payload.RemoteEndpointUrl,
                            payload.RemoteAuthHeader,
                            envelope.Traceparent,
                            context);
                    }
                    break;
                }

            case "acp.wake":
                {
                    var payload = JsonSerializer.Deserialize(envelope.Payload, LandbridgeJsonContext.Default.AcpWakePayload);
                    if (payload is not null)
                    {
                        var managed = await EnsureSessionAsync(
                            payload.SessionId,
                            payload.Harness,
                            payload.Cwd,
                            payload.ResumeRef,
                            payload.WorkerMcpUrl,
                            payload.WorkerToken,
                            payload.RemoteEndpointUrl,
                            payload.RemoteAuthHeader,
                            envelope.Traceparent,
                            context);

                        managed.UpdateWorkerToken(payload.WorkerToken);
                        managed.QueueWake(envelope.Traceparent);
                    }
                    break;
                }

            case "acp.permission_verdict":
                {
                    var verdict = JsonSerializer.Deserialize(envelope.Payload, LandbridgeJsonContext.Default.AcpPermissionVerdictPayload);
                    if (verdict is not null && _permissionWaiters.TryRemove(verdict.RequestId, out var waiter))
                    {
                        waiter.TrySetResult(verdict);
                    }
                    break;
                }

            case "acp.stop":
                {
                    var stop = JsonSerializer.Deserialize(envelope.Payload, LandbridgeJsonContext.Default.AcpStopPayload);
                    if (stop is not null)
                    {
                        _initializedDoorbellSessions.TryRemove(stop.SessionId, out _);
                        if (_sessions.TryRemove(stop.SessionId, out var session))
                        {
                            await session.StopAndDisposeAsync();
                            await EmitStateAsync(context, stop.SessionId, "stopped", null, null, envelope.Traceparent);
                        }
                    }
                    break;
                }
        }
    }

    private Task<ManagedSession> EnsureSessionAsync(
        Guid sessionId,
        string harness,
        string cwd,
        string? resumeRef,
        string workerMcpUrl,
        string workerToken,
        string? remoteEndpointUrl,
        string? remoteAuthHeader,
        string? traceparent,
        IModuleContext context)
    {
        if (_sessions.TryGetValue(sessionId, out var existing) && !existing.IsDead)
        {
            return Task.FromResult(existing);
        }

        var created = new ManagedSession(
            this,
            context,
            sessionId,
            harness,
            cwd,
            resumeRef,
            workerMcpUrl,
            workerToken,
            remoteEndpointUrl,
            remoteAuthHeader,
            traceparent);

        _sessions[sessionId] = created;
        created.Start();
        return Task.FromResult(created);
    }

    private static ValueTask EmitStateAsync(
        IModuleContext context,
        Guid sessionId,
        string observedState,
        string? harnessRef,
        string? error,
        string? traceparent)
    {
        var ev = new AcpStateEvent(sessionId, observedState, harnessRef, error);
        return context.EmitAsync(
            "acp.state",
            JsonSerializer.SerializeToElement(ev, LandbridgeJsonContext.Default.AcpStateEvent),
            traceparent);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (_, waiter) in _permissionWaiters)
        {
            waiter.TrySetCanceled();
        }

        _permissionWaiters.Clear();

        foreach (var (id, session) in _sessions)
        {
            if (_sessions.TryRemove(id, out _))
            {
                await session.StopAndDisposeAsync();
            }
        }
    }

    private sealed class ManagedSession : IAcpClient
    {
        private readonly AcpRunnerModule _owner;
        private readonly IModuleContext _context;
        private readonly Guid _sessionId;
        private readonly string _harness;
        private readonly string _cwd;
        private readonly string? _resumeRef;
        private readonly string _workerMcpUrl;
        private string _workerToken;
        private readonly string? _remoteEndpointUrl;
        private readonly string? _remoteAuthHeader;
        private readonly string? _initialTraceparent;

        private readonly Channel<string?> _wakeQueue = Channel.CreateUnbounded<string?>();
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<string, (Stopwatch Timer, string Title, string? ToolKind, JsonElement Input)> _activeTools = new();

        private IAcpSessionStream? _stream;
        private AgentConnection? _connection;
        private string? _acpSessionId;
        private Task? _runTask;
        private long _inputTokens;
        private long _outputTokens;
        private decimal? _costUsd;

        public ManagedSession(
            AcpRunnerModule owner,
            IModuleContext context,
            Guid sessionId,
            string harness,
            string cwd,
            string? resumeRef,
            string workerMcpUrl,
            string workerToken,
            string? remoteEndpointUrl,
            string? remoteAuthHeader,
            string? initialTraceparent)
        {
            _owner = owner;
            _context = context;
            _sessionId = sessionId;
            _harness = harness;
            _cwd = cwd;
            _resumeRef = resumeRef;
            _workerMcpUrl = workerMcpUrl;
            _workerToken = workerToken;
            _remoteEndpointUrl = remoteEndpointUrl;
            _remoteAuthHeader = remoteAuthHeader;
            _initialTraceparent = initialTraceparent;
        }

        public bool IsDead { get; private set; }

        public void UpdateWorkerToken(string token) => Volatile.Write(ref _workerToken, token);

        public void Start()
        {
            _runTask = Task.Run(() => RunLoopAsync(_cts.Token));
        }

        public void QueueWake(string? traceparent)
        {
            _wakeQueue.Writer.TryWrite(traceparent);
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            try
            {
                var target = new AcpTransportTarget(
                    _harness,
                    _cwd,
                    WebSocketUrl: _remoteEndpointUrl,
                    AuthHeader: _remoteAuthHeader);

                _stream = await _owner._transport.ConnectAsync(target, ct);
                await using var connection = AgentConnection.Create(
                    _stream.Incoming,
                    _stream.Outgoing,
                    this,
                    onUnknownNotification: OnUnknownNotificationAsync,
                    onInboundFrame: OnInboundFrame);
                _connection = connection;

                var pumpTask = connection.RunAsync(ct);

                var init = await connection.InitializeAsync(
                    new InitializeRequest
                    {
                        ProtocolVersion = new ProtocolVersion(1),
                        ClientCapabilities = new ClientCapabilities
                        {
                            Fs = new FileSystemCapabilities { ReadTextFile = false, WriteTextFile = false },
                            Terminal = false,
                        },
                        ClientInfo = new Implementation
                        {
                            Name = "landbridge",
                            Title = "Landbridge v2",
                            Version = "2.0.0",
                        },
                    },
                    ct);

                var mcpServers = BuildMcpServers();
                if (!string.IsNullOrEmpty(_resumeRef) && init.AgentCapabilities?.LoadSession == true)
                {
                    await connection.SessionLoadAsync(
                        new LoadSessionRequest
                        {
                            SessionId = new SessionId(_resumeRef),
                            Cwd = _cwd,
                            McpServers = mcpServers,
                        },
                        ct);
                    _acpSessionId = _resumeRef;
                }
                else
                {
                    var created = await connection.SessionNewAsync(
                        new NewSessionRequest
                        {
                            Cwd = _cwd,
                            McpServers = mcpServers,
                        },
                        ct);
                    _acpSessionId = created.SessionId.Value;
                }

                if (!string.IsNullOrEmpty(_resumeRef))
                {
                    _owner._initializedDoorbellSessions.TryAdd(_sessionId, 0);
                }

                await EmitStateAsync(_context, _sessionId, "idle", _acpSessionId, null, _initialTraceparent);

                await foreach (var wakeTraceparent in _wakeQueue.Reader.ReadAllAsync(ct))
                {
                    await EmitStateAsync(_context, _sessionId, "busy", _acpSessionId, null, wakeTraceparent);

                    bool isInitialWake = _owner._initializedDoorbellSessions.TryAdd(_sessionId, 0);
                    var doorbellText = BuildDoorbellPrompt(_sessionId, isInitialWake);
                    var promptReq = new PromptRequest
                    {
                        SessionId = new SessionId(_acpSessionId),
                        Prompt = [new ContentBlockText { Value = new TextContent { Text = doorbellText } }],
                    };
                    var payload = AcpPayload.Serialize(promptReq, AcpJsonContext.Default.PromptRequest);
                    using var promptResult = await connection.Peer.SendRawRequestAsync(AcpMethods.SessionPrompt, payload, ct);

                    AccumulatePromptUsage(promptResult.RootElement);
                    await EmitUsageIfAnyAsync(wakeTraceparent);
                    await EmitStateAsync(_context, _sessionId, "idle", _acpSessionId, null, wakeTraceparent);
                }

                await pumpTask;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Clean stop
            }
            catch (Exception ex)
            {
                _owner._logger.LogError(ex, "ACP session {SessionId} faulted", _sessionId);
                await EmitStateAsync(_context, _sessionId, "faulted", _acpSessionId, ex.Message, _initialTraceparent);
            }
            finally
            {
                IsDead = true;
                if (_stream is not null)
                {
                    await _stream.DisposeAsync();
                }
            }
        }

        private McpServer[] BuildMcpServers()
        {
            var token = Volatile.Read(ref _workerToken);
            return
            [
                new McpServerHttp
                {
                    Name = "landbridge",
                    Url = _workerMcpUrl,
                    Headers = [new HttpHeader { Name = "Authorization", Value = $"Bearer {token}" }],
                },
            ];
        }

        private void AccumulatePromptUsage(JsonElement root)
        {
            if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (usage.TryGetProperty("inputTokens", out var inp) && inp.TryGetInt64(out var inVal) && inVal > 0)
            {
                Interlocked.Add(ref _inputTokens, inVal);
            }

            if (usage.TryGetProperty("outputTokens", out var outp) && outp.TryGetInt64(out var outVal) && outVal > 0)
            {
                Interlocked.Add(ref _outputTokens, outVal);
            }
        }

        private async ValueTask EmitUsageIfAnyAsync(string? traceparent)
        {
            var inp = Interlocked.Read(ref _inputTokens);
            var outp = Interlocked.Read(ref _outputTokens);
            if (inp == 0 && outp == 0 && _costUsd is null)
            {
                return;
            }

            var ev = new AcpUsageEvent(_sessionId, inp, outp, _costUsd);
            await _context.EmitAsync(
                "acp.usage",
                JsonSerializer.SerializeToElement(ev, LandbridgeJsonContext.Default.AcpUsageEvent),
                traceparent);
        }

        private void OnInboundFrame(ReadOnlyMemory<byte> frame)
        {
            if (frame.Length == 0 || frame.Span[0] != (byte)'{')
            {
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(frame);
                var root = doc.RootElement;
                if (!root.TryGetProperty("method", out var m) || m.GetString() != "session/update")
                {
                    return;
                }

                if (!root.TryGetProperty("params", out var p) || !p.TryGetProperty("update", out var u))
                {
                    return;
                }

                var kind = u.TryGetProperty("sessionUpdate", out var su) ? su.GetString() : null;
                if (kind is not ("tool_call" or "tool_call_update"))
                {
                    return;
                }

                var id = u.TryGetProperty("toolCallId", out var tid) ? tid.GetString() : null;
                if (string.IsNullOrEmpty(id))
                {
                    return;
                }

                var toolKind = u.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String
                    ? kEl.GetString()
                    : null;
                var explicitTitle = u.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString()
                    : toolKind;
                JsonElement? rawInput = u.TryGetProperty("rawInput", out var ri) && ri.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                    ? ri.Clone()
                    : null;
                var status = u.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;

                if (kind == "tool_call")
                {
                    using var emptyDoc = JsonDocument.Parse("{}");
                    _activeTools[id] = (Stopwatch.StartNew(), explicitTitle ?? "tool", toolKind, rawInput ?? emptyDoc.RootElement.Clone());
                }
                else if (_activeTools.TryGetValue(id, out var tracked))
                {
                    var mergedTitle = !string.IsNullOrEmpty(explicitTitle) ? explicitTitle : tracked.Title;
                    var mergedKind = !string.IsNullOrEmpty(toolKind) ? toolKind : tracked.ToolKind;
                    var mergedInput = rawInput ?? tracked.Input;
                    _activeTools[id] = (tracked.Timer, mergedTitle, mergedKind, mergedInput);

                    if (status is "completed" or "failed")
                    {
                        _activeTools.TryRemove(id, out _);
                        var spanEv = new AcpToolSpanEvent(
                            _sessionId,
                            id,
                            mergedTitle,
                            status,
                            mergedInput.GetRawText(),
                            tracked.Timer.Elapsed.TotalMilliseconds);
                        _ = _context.EmitAsync(
                            "acp.tool_span",
                            JsonSerializer.SerializeToElement(spanEv, LandbridgeJsonContext.Default.AcpToolSpanEvent),
                            _initialTraceparent);
                    }
                }
            }
            catch
            {
                // Telemetry frame inspection never disrupts protocol flow
            }
        }

        private ValueTask OnUnknownNotificationAsync(string method, JsonElement parameters, CancellationToken ct) =>
            ValueTask.CompletedTask;

        public async Task<RequestPermissionResponse> SessionRequestPermissionAsync(
            RequestPermissionRequest request,
            CancellationToken cancellationToken)
        {
            var requestId = Guid.CreateVersion7();
            var waiter = new TaskCompletionSource<AcpPermissionVerdictPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _owner._permissionWaiters[requestId] = waiter;

            try
            {
                var toolCallId = request.ToolCall.ToolCallId.Value;
                string title = request.ToolCall.Title ?? "tool";
                string? toolKind = request.ToolCall.Kind?.Value;
                using var emptyDoc = JsonDocument.Parse("{}");
                JsonElement input = request.ToolCall.RawInput is { } ri && ri.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                    ? ri.Clone()
                    : emptyDoc.RootElement.Clone();

                if (_activeTools.TryGetValue(toolCallId, out var tracked))
                {
                    if (string.IsNullOrEmpty(request.ToolCall.Title))
                    {
                        title = tracked.Title;
                    }

                    if (string.IsNullOrEmpty(toolKind))
                    {
                        toolKind = tracked.ToolKind;
                    }

                    if (input.ValueKind == JsonValueKind.Object && !input.EnumerateObject().Any())
                    {
                        input = tracked.Input;
                    }
                }

                var options = request.Options
                    .Select(o => new AcpPermissionOptionDto(o.OptionId.Value, o.Name, o.Kind.ToString()))
                    .ToList();

                var ev = new AcpPermissionRequestEvent(_sessionId, requestId, title, toolKind, input, options);
                await _context.EmitAsync(
                    "acp.permission_request",
                    JsonSerializer.SerializeToElement(ev, LandbridgeJsonContext.Default.AcpPermissionRequestEvent),
                    _initialTraceparent,
                    cancellationToken);

                using var reg = cancellationToken.Register(() => waiter.TrySetCanceled(cancellationToken));
                var verdict = await waiter.Task;

                if (verdict.Cancelled || string.IsNullOrEmpty(verdict.OptionId))
                {
                    return new RequestPermissionResponse { Outcome = new RequestPermissionOutcomeCancelled() };
                }

                return new RequestPermissionResponse
                {
                    Outcome = new RequestPermissionOutcomeSelected
                    {
                        Value = new SelectedPermissionOutcome { OptionId = new PermissionOptionId(verdict.OptionId) },
                    },
                };
            }
            finally
            {
                _owner._permissionWaiters.TryRemove(requestId, out _);
            }
        }

        public Task SessionUpdateAsync(SessionNotification request, CancellationToken cancellationToken)
        {
            if (request.Update is SessionUpdateUsageUpdate usageUpdate && usageUpdate.Value.Cost is { } cost)
            {
                _costUsd = Convert.ToDecimal(cost.Amount);
            }

            return Task.CompletedTask;
        }

        public Task<WriteTextFileResponse> FsWriteTextFileAsync(WriteTextFileRequest request, CancellationToken cancellationToken) =>
            Task.FromException<WriteTextFileResponse>(new AcpException(-32601, "fs/write_text_file is unsupported"));

        public Task<ReadTextFileResponse> FsReadTextFileAsync(ReadTextFileRequest request, CancellationToken cancellationToken) =>
            Task.FromException<ReadTextFileResponse>(new AcpException(-32601, "fs/read_text_file is unsupported"));

        public Task<CreateTerminalResponse> TerminalCreateAsync(CreateTerminalRequest request, CancellationToken cancellationToken) =>
            Task.FromException<CreateTerminalResponse>(new AcpException(-32601, "terminal/create is unsupported"));

        public Task<TerminalOutputResponse> TerminalOutputAsync(TerminalOutputRequest request, CancellationToken cancellationToken) =>
            Task.FromException<TerminalOutputResponse>(new AcpException(-32601, "terminal/output is unsupported"));

        public Task<ReleaseTerminalResponse> TerminalReleaseAsync(ReleaseTerminalRequest request, CancellationToken cancellationToken) =>
            Task.FromException<ReleaseTerminalResponse>(new AcpException(-32601, "terminal/release is unsupported"));

        public Task<WaitForTerminalExitResponse> TerminalWaitForExitAsync(WaitForTerminalExitRequest request, CancellationToken cancellationToken) =>
            Task.FromException<WaitForTerminalExitResponse>(new AcpException(-32601, "terminal/wait_for_exit is unsupported"));

        public Task<KillTerminalResponse> TerminalKillAsync(KillTerminalRequest request, CancellationToken cancellationToken) =>
            Task.FromException<KillTerminalResponse>(new AcpException(-32601, "terminal/kill is unsupported"));

        public Task<CreateElicitationResponse> ElicitationCreateAsync(CreateElicitationRequest request, CancellationToken cancellationToken) =>
            Task.FromException<CreateElicitationResponse>(new AcpException(-32601, "elicitation/create is unsupported"));

        public Task ElicitationCompleteAsync(CompleteElicitationNotification request, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public async Task StopAndDisposeAsync()
        {
            _wakeQueue.Writer.TryComplete();
            try
            {
                if (_connection is not null && !string.IsNullOrEmpty(_acpSessionId))
                {
                    using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await _connection.SessionCancelAsync(
                        new CancelNotification { SessionId = new SessionId(_acpSessionId) },
                        cancelCts.Token);
                }
            }
            catch
            {
                // Ignore if already exited
            }

            await _cts.CancelAsync();
            if (_runTask is not null)
            {
                try
                {
                    await _runTask;
                }
                catch
                {
                    // Ignore
                }
            }

            _cts.Dispose();
        }
    }
}
