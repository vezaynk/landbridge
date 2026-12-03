using System.Buffers;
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
    public static string BuildDoorbellPrompt(Guid isolationKey) =>
        "You have unread message(s) waiting in Landbridge. Call `landbridge_pull_messages` now to read them. " +
        "Plan for a best-effort isolation for your work (for example a dedicated git worktree, branch, temp directory, or port namespace), " +
        "and include your isolation strategy in the plan so the Lead is aware. " +
        $"Use this uuid {isolationKey:D} as an isolation key from which you can derive unique naming that will not conflict with other workers. " +
        "Carry out the work and call `landbridge_send_message` to report results, plans, or questions.";

    private readonly IAcpTransport _transport;
    private readonly Func<IReadOnlyList<string>> _resolveAdvertisedHarnesses;
    private readonly Func<string, AcpHarnessProfile?>? _resolveProfile;
    private readonly ILogger<AcpRunnerModule> _logger;
    private readonly ConcurrentDictionary<Guid, ManagedSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, Task> _stoppingTasks = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<AcpPermissionVerdictPayload>> _permissionWaiters = new();

    public AcpRunnerModule(
        IAcpTransport transport,
        Func<IReadOnlyDictionary<string, AcpHarnessProfile>> resolveProfiles,
        ILogger<AcpRunnerModule>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(resolveProfiles);
        _transport = transport;
        _resolveAdvertisedHarnesses = () => resolveProfiles().Keys.ToList();
        _resolveProfile = harness => resolveProfiles().GetValueOrDefault(harness);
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
                    if (stop is not null && _sessions.TryRemove(stop.SessionId, out var session))
                    {
                        var priorStop = _stoppingTasks.TryGetValue(stop.SessionId, out var existingStop)
                            ? existingStop
                            : Task.CompletedTask;
                        var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _stoppingTasks[stop.SessionId] = stopGate.Task;
                        _ = StopAndEmitInBackgroundAsync(
                            priorStop,
                            stopGate,
                            context,
                            stop.SessionId,
                            session,
                            envelope.Traceparent);
                    }
                    break;
                }
        }
    }

    private async Task StopAndEmitInBackgroundAsync(
        Task priorStop,
        TaskCompletionSource stopGate,
        IModuleContext context,
        Guid sessionId,
        ManagedSession session,
        string? traceparent)
    {
        try
        {
            await priorStop;
            await session.StopAndDisposeAsync();

            if (!_sessions.TryGetValue(sessionId, out var successor) || successor.IsDead)
            {
                await EmitStateAsync(context, sessionId, "stopped", null, null, traceparent);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error while stopping ACP session {SessionId}", sessionId);
        }
        finally
        {
            ((ICollection<KeyValuePair<Guid, Task>>)_stoppingTasks)
                .Remove(new KeyValuePair<Guid, Task>(sessionId, stopGate.Task));
            stopGate.TrySetResult();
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

        _stoppingTasks.TryGetValue(sessionId, out var inFlightStop);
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
            traceparent,
            inFlightStop);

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

        var shutdownTasks = new List<Task>(_stoppingTasks.Values);
        foreach (var (id, session) in _sessions)
        {
            if (_sessions.TryRemove(id, out _))
            {
                shutdownTasks.Add(session.StopAndDisposeAsync());
            }
        }

        if (shutdownTasks.Count > 0)
        {
            await Task.WhenAll(shutdownTasks);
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
        private readonly Task? _priorStopTask;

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
            string? initialTraceparent,
            Task? priorStopTask)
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
            _priorStopTask = priorStopTask;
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
                if (_priorStopTask is not null)
                {
                    await _priorStopTask.WaitAsync(ct);
                }

                var profile = _owner._resolveProfile?.Invoke(_harness);
                var isRemoteWs = !string.IsNullOrWhiteSpace(_remoteEndpointUrl) ||
                    _harness.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
                    _harness.StartsWith("wss://", StringComparison.OrdinalIgnoreCase);

                var effectiveCwd = isRemoteWs
                    ? _cwd
                    : AcpSpawnEnvironment.ResolveWorkDir(_cwd, profile?.WorkRoot, _sessionId);

                var spawnContext = new AcpSpawnContext(
                    _sessionId,
                    _context.RunnerId,
                    effectiveCwd,
                    _workerMcpUrl,
                    Volatile.Read(ref _workerToken),
                    _resumeRef,
                    _initialTraceparent);

                var target = new AcpTransportTarget(
                    _harness,
                    effectiveCwd,
                    WebSocketUrl: _remoteEndpointUrl,
                    AuthHeader: _remoteAuthHeader,
                    Profile: profile,
                    SpawnContext: spawnContext);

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

                var declaredAuthMethods = ReadDeclaredAuthMethods(init);
                var mcpServers = BuildMcpServers();
                var canResume = !string.IsNullOrEmpty(_resumeRef) && init.AgentCapabilities?.LoadSession == true;

                (string SessionId, SessionConfigOption[]? ConfigOptions, SessionModeState? Modes) opened;
                try
                {
                    opened = await OpenOrLoadSessionAsync(connection, effectiveCwd, mcpServers, canResume, ct);
                }
                catch (AcpException ex) when (ex.IsAuthRequired)
                {
                    await AuthenticateAgentAsync(connection, profile?.AuthMethod, declaredAuthMethods, ex, ct);
                    opened = await OpenOrLoadSessionAsync(connection, effectiveCwd, mcpServers, canResume, ct);
                }

                _acpSessionId = opened.SessionId;
                await MaybeApplyConfigOptionsAsync(connection, _acpSessionId, opened.ConfigOptions, profile?.ConfigOptions, ct);
                await MaybeSetSessionModeAsync(connection, _acpSessionId, opened.Modes, profile?.SessionMode, ct);

                await EmitStateAsync(_context, _sessionId, "idle", _acpSessionId, null, _initialTraceparent);

                int turnsSent = 0;
                await foreach (var wakeTraceparent in _wakeQueue.Reader.ReadAllAsync(ct))
                {
                    await EmitStateAsync(_context, _sessionId, "busy", _acpSessionId, null, wakeTraceparent);

                    var turnContext = spawnContext with
                    {
                        WorkerToken = Volatile.Read(ref _workerToken),
                        Traceparent = wakeTraceparent,
                    };
                    var isInitialColdTurn = turnsSent == 0 && !canResume;
                    var doorbellText = SelectDoorbellPrompt(profile, turnContext, isInitialColdTurn);
                    turnsSent++;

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

        private string SelectDoorbellPrompt(AcpHarnessProfile? profile, AcpSpawnContext context, bool isInitialColdTurn)
        {
            if (isInitialColdTurn && !string.IsNullOrWhiteSpace(profile?.Prompt))
            {
                return AcpSpawnEnvironment.Substitute(profile.Prompt, context);
            }

            if (!isInitialColdTurn && !string.IsNullOrWhiteSpace(profile?.FollowUp))
            {
                return AcpSpawnEnvironment.Substitute(profile.FollowUp, context);
            }

            if (!string.IsNullOrWhiteSpace(profile?.Prompt))
            {
                return AcpSpawnEnvironment.Substitute(profile.Prompt, context);
            }

            return BuildDoorbellPrompt(_sessionId);
        }

        private async Task<(string SessionId, SessionConfigOption[]? ConfigOptions, SessionModeState? Modes)> OpenOrLoadSessionAsync(
            AgentConnection connection,
            string cwd,
            McpServer[] mcpServers,
            bool resume,
            CancellationToken ct)
        {
            if (resume)
            {
                var loaded = await connection.SessionLoadAsync(
                    new LoadSessionRequest
                    {
                        SessionId = new SessionId(_resumeRef!),
                        Cwd = cwd,
                        McpServers = mcpServers,
                    },
                    ct);
                return (_resumeRef!, loaded.ConfigOptions, loaded.Modes);
            }

            var created = await connection.SessionNewAsync(
                new NewSessionRequest
                {
                    Cwd = cwd,
                    McpServers = mcpServers,
                },
                ct);
            return (created.SessionId.Value, created.ConfigOptions, created.Modes);
        }

        private async Task AuthenticateAgentAsync(
            AgentConnection connection,
            string? configuredMethod,
            IReadOnlyList<string> declaredMethods,
            AcpException refusal,
            CancellationToken ct)
        {
            var offered = declaredMethods.Count == 0 ? "(none)" : string.Join(", ", declaredMethods);
            if (string.IsNullOrWhiteSpace(configuredMethod))
            {
                throw new InvalidOperationException(
                    $"ACP harness '{_harness}' requires authentication ({refusal.Message}), but no 'auth_method' is configured in runner.json. Declared methods: {offered}.");
            }

            try
            {
                await connection.AuthenticateAsync(
                    new AuthenticateRequest { MethodId = new AuthMethodId(configuredMethod.Trim()) },
                    ct);
            }
            catch (AcpException ex)
            {
                throw new InvalidOperationException(
                    $"ACP harness '{_harness}' refused authenticate method '{configuredMethod}' ({ex.Message}). Declared methods: {offered}.",
                    ex);
            }
        }

        private static List<string> ReadDeclaredAuthMethods(InitializeResponse init)
        {
            var list = new List<string>();
            if (init.AuthMethods is not { Length: > 0 } methods)
            {
                return list;
            }

            foreach (var method in methods)
            {
                var id = method switch
                {
                    AuthMethodTerminal terminal => terminal.Id.Value,
                    AuthMethodUnknown unknown when unknown.Raw.TryGetProperty("id", out var rawId) &&
                        rawId.ValueKind == JsonValueKind.String => rawId.GetString(),
                    _ => null,
                };

                if (!string.IsNullOrWhiteSpace(id))
                {
                    list.Add(id);
                }
            }

            return list;
        }

        private static async Task MaybeApplyConfigOptionsAsync(
            AgentConnection connection,
            string sessionId,
            SessionConfigOption[]? advertisedOptions,
            IReadOnlyDictionary<string, string>? requestedOptions,
            CancellationToken ct)
        {
            if (requestedOptions is not { Count: > 0 })
            {
                return;
            }

            var currentOptions = advertisedOptions;
            foreach (var (configId, value) in requestedOptions)
            {
                if (string.IsNullOrWhiteSpace(configId) || string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                if (!AdvertisesSelectValue(currentOptions, configId, value))
                {
                    continue;
                }

                using var doc = BuildConfigOptionParams(sessionId, configId, value);
                var updated = await connection.SessionSetConfigOptionAsync(
                    new SetSessionConfigOptionRequestUnknown
                    {
                        SessionId = new SessionId(sessionId),
                        ConfigId = new SessionConfigId(configId),
                        Kind = string.Empty,
                        Raw = doc.RootElement.Clone(),
                    },
                    ct);
                currentOptions = updated.ConfigOptions;
            }
        }

        private static JsonDocument BuildConfigOptionParams(string sessionId, string configId, string value)
        {
            var buffer = new ArrayBufferWriter<byte>(128);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("sessionId", sessionId);
                writer.WriteString("configId", configId);
                writer.WriteString("value", value);
                writer.WriteEndObject();
            }

            return JsonDocument.Parse(buffer.WrittenMemory);
        }

        private static bool AdvertisesSelectValue(SessionConfigOption[]? options, string configId, string value)
        {
            if (options is null)
            {
                return false;
            }

            foreach (var opt in options)
            {
                if (opt is not SessionConfigOptionSelect select || select.Id.Value != configId)
                {
                    continue;
                }

                if (!select.Value.Options.TryGetSessionConfigSelectOptionArray(out var choices))
                {
                    return false;
                }

                foreach (var choice in choices)
                {
                    if (choice.Value.Value == value)
                    {
                        return true;
                    }
                }

                return false;
            }

            return false;
        }

        private static async Task MaybeSetSessionModeAsync(
            AgentConnection connection,
            string sessionId,
            SessionModeState? modes,
            string? requestedMode,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(requestedMode) || modes is null)
            {
                return;
            }

            var trimmed = requestedMode.Trim();
            bool advertised = false;
            foreach (var available in modes.AvailableModes)
            {
                if (available.Id.Value == trimmed)
                {
                    advertised = true;
                    break;
                }
            }

            if (!advertised)
            {
                return;
            }

            await connection.SessionSetModeAsync(
                new SetSessionModeRequest
                {
                    SessionId = new SessionId(sessionId),
                    ModeId = new SessionModeId(trimmed),
                },
                ct);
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
