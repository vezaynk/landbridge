using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Landbridge.Tests;

/// <summary>
/// Real Kestrel WebSocket server speaking ACP v1 (1 JSON-RPC message per text frame),
/// supporting multiple concurrent WebSocket sessions just like grok-bot-acp.
/// </summary>
public sealed class FakeRemoteAcpServer : IAsyncDisposable
{
    private readonly ConcurrentQueue<string> _doorbellPrompts = new();
    private WebApplication? _app;

    public bool RequirePermissionOnPrompt { get; set; }
    public string? RequiredAuthMethod { get; set; }
    public IReadOnlyList<string> DeclaredAuthMethods { get; set; } = [];
    public Dictionary<string, string[]>? AdvertisedSelectOptions { get; set; }
    public string[]? AdvertisedModes { get; set; }
    public ConcurrentQueue<string> AuthenticatedMethods { get; } = new();
    public ConcurrentDictionary<string, string> PinnedConfigOptions { get; } = new(StringComparer.Ordinal);
    public string? AppliedSessionMode { get; private set; }
    public ConcurrentQueue<string> ReceivedDoorbellPrompts { get; } = new();
    public string? LastPermissionOutcomeOptionId { get; private set; }
    public string? LastDoorbellPrompt { get; private set; }
    public IReadOnlyList<string> DoorbellPrompts => _doorbellPrompts.ToArray();
    public IReadOnlyList<string> LastWorkerToolNames { get; private set; } = [];
    public string EndpointWsUrl { get; private set; } = "";

    public static async Task<FakeRemoteAcpServer> StartAsync()
    {
        var srv = new FakeRemoteAcpServer();
        var port = PostgresTestFixture.FreePort();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

        var app = builder.Build();
        app.UseWebSockets();
        app.Map("/acp", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await srv.HandleSessionSocketAsync(ws, ctx.RequestAborted);
        });

        await app.StartAsync();
        srv._app = app;
        srv.EndpointWsUrl = $"ws://127.0.0.1:{port}/acp";
        return srv;
    }

    private async Task HandleSessionSocketAsync(WebSocket ws, CancellationToken ct)
    {
        string? workerMcpUrl = null;
        string? workerAuthHeader = null;
        bool socketAuthenticated = false;
        var sessionId = $"acp-sess-{Guid.NewGuid():N}"[..16];

        object[]? BuildConfigOptionsPayload() =>
            AdvertisedSelectOptions is null
                ? null
                : AdvertisedSelectOptions.Select(kv => (object)new
                {
                    id = kv.Key,
                    name = kv.Key,
                    type = "select",
                    currentValue = PinnedConfigOptions.GetValueOrDefault(kv.Key, kv.Value[0]),
                    options = kv.Value.Select(v => new { value = v, name = v }).ToArray(),
                }).ToArray();

        object? BuildModesPayload() =>
            AdvertisedModes is not { Length: > 0 }
                ? null
                : new
                {
                    currentModeId = AppliedSessionMode ?? AdvertisedModes[0],
                    availableModes = AdvertisedModes.Select(m => new { id = m, name = m }).ToArray(),
                };
        var pendingRpcReplies = new ConcurrentDictionary<string, TaskCompletionSource<JsonElement>>();
        var sendLock = new SemaphoreSlim(1, 1);
        int nextServerReqId = 100;

        async Task SendJsonAsync(object obj)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(obj);
            await sendLock.WaitAsync(ct);
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
                }
            }
            finally
            {
                sendLock.Release();
            }
        }

        var scratch = new byte[16 * 1024];
        var frame = new ArrayBufferWriter<byte>(16 * 1024);

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            frame.Clear();
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(scratch, ct);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                if (res.MessageType == WebSocketMessageType.Text)
                {
                    frame.Write(scratch.AsSpan(0, res.Count));
                }
            } while (!res.EndOfMessage);

            if (frame.WrittenCount == 0)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(frame.WrittenMemory);
            var root = doc.RootElement.Clone();

            // Check if this is a JSON-RPC response to our own session/request_permission call.
            if (!root.TryGetProperty("method", out var methodProp) && root.TryGetProperty("id", out var respIdProp))
            {
                var key = respIdProp.ToString();
                if (pendingRpcReplies.TryRemove(key, out var tcs) && root.TryGetProperty("result", out var resultEl))
                {
                    tcs.TrySetResult(resultEl);
                }

                continue;
            }

            var method = methodProp.GetString();
            var reqId = root.TryGetProperty("id", out var idEl) ? JsonSerializer.Deserialize<object>(idEl.GetRawText()) : null;
            root.TryGetProperty("params", out var @params);

            switch (method)
            {
                case "initialize":
                    await SendJsonAsync(new
                    {
                        jsonrpc = "2.0",
                        id = reqId,
                        result = new
                        {
                            protocolVersion = 1,
                            agentInfo = new { name = "fake-grok-bot-acp", version = "1.0.0" },
                            authMethods = DeclaredAuthMethods.Count > 0
                                ? DeclaredAuthMethods.Select(m => new { id = m, name = m }).ToArray()
                                : null,
                            agentCapabilities = new
                            {
                                loadSession = true,
                                mcpCapabilities = new { http = true },
                            },
                        },
                    });
                    break;

                case "authenticate":
                    {
                        var requestedMethod = @params.TryGetProperty("methodId", out var mid) ? mid.GetString() : null;
                        if (!string.IsNullOrEmpty(RequiredAuthMethod) && requestedMethod != RequiredAuthMethod)
                        {
                            await SendJsonAsync(new
                            {
                                jsonrpc = "2.0",
                                id = reqId,
                                error = new { code = -32602, message = $"Unsupported auth method '{requestedMethod}'" },
                            });
                            break;
                        }

                        socketAuthenticated = true;
                        if (!string.IsNullOrEmpty(requestedMethod))
                        {
                            AuthenticatedMethods.Enqueue(requestedMethod);
                        }

                        await SendJsonAsync(new
                        {
                            jsonrpc = "2.0",
                            id = reqId,
                            result = new { },
                        });
                        break;
                    }

                case "session/new":
                case "session/load":
                    if (!string.IsNullOrEmpty(RequiredAuthMethod) && !socketAuthenticated)
                    {
                        await SendJsonAsync(new
                        {
                            jsonrpc = "2.0",
                            id = reqId,
                            error = new { code = -32000, message = "Authentication required" },
                        });
                        break;
                    }

                    if (@params.TryGetProperty("mcpServers", out var servers) &&
                        servers.ValueKind == JsonValueKind.Array &&
                        servers.GetArrayLength() > 0)
                    {
                        var first = servers[0];
                        workerMcpUrl = first.GetProperty("url").GetString();
                        if (first.TryGetProperty("headers", out var hdrs) && hdrs.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var h in hdrs.EnumerateArray())
                            {
                                if (string.Equals(h.GetProperty("name").GetString(), "Authorization", StringComparison.OrdinalIgnoreCase))
                                {
                                    workerAuthHeader = h.GetProperty("value").GetString();
                                }
                            }
                        }
                    }

                    await SendJsonAsync(new
                    {
                        jsonrpc = "2.0",
                        id = reqId,
                        result = new
                        {
                            sessionId,
                            configOptions = BuildConfigOptionsPayload(),
                            modes = BuildModesPayload(),
                        },
                    });
                    break;

                case "session/set_config_option":
                    {
                        var cid = @params.GetProperty("configId").GetString()!;
                        var cval = @params.GetProperty("value").GetString()!;
                        PinnedConfigOptions[cid] = cval;
                        await SendJsonAsync(new
                        {
                            jsonrpc = "2.0",
                            id = reqId,
                            result = new { configOptions = BuildConfigOptionsPayload() ?? [] },
                        });
                        break;
                    }

                case "session/set_mode":
                    {
                        AppliedSessionMode = @params.GetProperty("modeId").GetString();
                        await SendJsonAsync(new
                        {
                            jsonrpc = "2.0",
                            id = reqId,
                            result = new { },
                        });
                        break;
                    }

                case "session/prompt":
                    if (@params.TryGetProperty("prompt", out var promptArr) &&
                        promptArr.ValueKind == JsonValueKind.Array &&
                        promptArr.GetArrayLength() > 0 &&
                        promptArr[0].TryGetProperty("text", out var promptTextEl))
                    {
                        var text = promptTextEl.GetString();
                        LastDoorbellPrompt = text;
                        if (text is not null)
                        {
                            _doorbellPrompts.Enqueue(text);
                        }

                        if (!string.IsNullOrEmpty(text))
                        {
                            ReceivedDoorbellPrompts.Enqueue(text);
                        }
                    }

                    // Run prompt handling concurrently so socket read loop can receive session/request_permission replies!
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            // 1. Pull unread messages from Worker MCP first (just like a real agent woken by the doorbell!)
                            McpClient? workerMcp = null;
                            HttpClient? http = null;
                            List<string> bodies = [];

                            if (!string.IsNullOrEmpty(workerMcpUrl) && !string.IsNullOrEmpty(workerAuthHeader))
                            {
                                http = new HttpClient();
                                http.DefaultRequestHeaders.Authorization = AuthenticationHeaderValue.Parse(workerAuthHeader);
                                var transport = new HttpClientTransport(
                                    new HttpClientTransportOptions
                                    {
                                        Endpoint = new Uri(workerMcpUrl),
                                        TransportMode = HttpTransportMode.StreamableHttp,
                                    },
                                    http);
                                workerMcp = await McpClient.CreateAsync(transport, cancellationToken: ct);
                                var workerTools = await workerMcp.ListToolsAsync(cancellationToken: ct);
                                LastWorkerToolNames = workerTools.Select(t => t.Name).ToArray();

                                var pulled = await workerMcp.CallToolAsync("landbridge_pull_messages", new Dictionary<string, object?>(), cancellationToken: ct);
                                var pulledJson = pulled.Content.OfType<TextContentBlock>().First().Text;
                                using var msgDoc = JsonDocument.Parse(pulledJson);
                                bodies = msgDoc.RootElement.EnumerateArray()
                                    .Select(m => m.GetProperty("body").GetString() ?? "")
                                    .ToList();
                            }

                            try
                            {
                                // If asked to propose a plan first, submit a plan and finish the turn without running tools yet.
                                if (workerMcp is not null && bodies.Any(b => b.StartsWith("propose-plan:", StringComparison.Ordinal)))
                                {
                                    var planText = bodies.First(b => b.StartsWith("propose-plan:", StringComparison.Ordinal))["propose-plan:".Length..];
                                    await workerMcp.CallToolAsync(
                                        "landbridge_send_message",
                                        new Dictionary<string, object?>
                                        {
                                            ["kind"] = "plan",
                                            ["body"] = planText,
                                        },
                                        cancellationToken: ct);

                                    await SendJsonAsync(new
                                    {
                                        jsonrpc = "2.0",
                                        id = reqId,
                                        result = new { stopReason = "end_turn" },
                                    });
                                    return;
                                }

                                // 2. Emit tool_call + request_permission + tool_call_update
                                var toolCallId = $"tc-{Guid.NewGuid():N}"[..10];
                                await SendJsonAsync(new
                                {
                                    jsonrpc = "2.0",
                                    method = "session/update",
                                    @params = new
                                    {
                                        sessionId,
                                        update = new
                                        {
                                            sessionUpdate = "tool_call",
                                            toolCallId,
                                            title = "run_check",
                                            kind = "execute",
                                            rawInput = new { cmd = "echo ok" },
                                        },
                                    },
                                });

                                if (RequirePermissionOnPrompt)
                                {
                                    var permRpcId = Interlocked.Increment(ref nextServerReqId).ToString();
                                    var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                                    pendingRpcReplies[permRpcId] = waiter;

                                    await SendJsonAsync(new
                                    {
                                        jsonrpc = "2.0",
                                        id = permRpcId,
                                        method = "session/request_permission",
                                        @params = new
                                        {
                                            sessionId,
                                            toolCall = new
                                            {
                                                toolCallId,
                                                title = "run_check",
                                                kind = "execute",
                                                rawInput = new { cmd = "echo ok" },
                                            },
                                            options = new object[]
                                            {
                                                new { optionId = "allow_once", name = "Allow once", kind = "allow_once" },
                                                new { optionId = "reject_once", name = "Reject", kind = "reject_once" },
                                            },
                                        },
                                    });

                                    var permResult = await waiter.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                                    if (permResult.TryGetProperty("outcome", out var outcome) &&
                                        outcome.TryGetProperty("optionId", out var optEl))
                                    {
                                        LastPermissionOutcomeOptionId = optEl.GetString();
                                    }
                                }

                                await Task.Delay(15, ct);
                                await SendJsonAsync(new
                                {
                                    jsonrpc = "2.0",
                                    method = "session/update",
                                    @params = new
                                    {
                                        sessionId,
                                        update = new
                                        {
                                            sessionUpdate = "tool_call_update",
                                            toolCallId,
                                            status = "completed",
                                        },
                                    },
                                });

                                if (workerMcp is not null)
                                {
                                    await workerMcp.CallToolAsync(
                                        "landbridge_send_message",
                                        new Dictionary<string, object?>
                                        {
                                            ["kind"] = "report",
                                            ["body"] = $"completed:{string.Join('+', bodies)}",
                                        },
                                        cancellationToken: ct);
                                }

                                await SendJsonAsync(new
                                {
                                    jsonrpc = "2.0",
                                    id = reqId,
                                    result = new
                                    {
                                        stopReason = "end_turn",
                                        usage = new { inputTokens = 120, outputTokens = 45 },
                                    },
                                });
                            }
                            finally
                            {
                                if (workerMcp is not null) await workerMcp.DisposeAsync();
                                http?.Dispose();
                            }
                        }
                        catch (Exception ex)
                        {
                            await SendJsonAsync(new
                            {
                                jsonrpc = "2.0",
                                id = reqId,
                                error = new { code = -32000, message = ex.Message },
                            });
                        }
                    }, ct);
                    break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
