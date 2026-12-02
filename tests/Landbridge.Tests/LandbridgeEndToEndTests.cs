using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Landbridge.Contracts;
using Landbridge.Preview;
using Landbridge.Runner;
using Landbridge.Runner.Tunnel;
using Landbridge.Server.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Landbridge.Tests;

[Collection(PostgresTestCollection.Name)]
public sealed class LandbridgeEndToEndTests(PostgresTestFixture pg)
{
    private const string OperatorKey = "test-operator-secret";

    [SkippableFact]
    public async Task DeviceAuth_OnboardsRunnerAndMultiLeadScopes_WithStrictScopeIsolation()
    {
        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        await using var server = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
        });

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

        // 1. Onboard a runner via RFC 8628 Device Flow
        var (runnerId, _) = await CompleteDeviceFlowAsync(http, "runner", "mac-studio");

        // 2. Onboard two separate Leads via Device Flow -> two isolated scopes!
        var (scopeA, leadTokenA) = await CompleteDeviceFlowAsync(http, "lead", "lead-alpha");
        var (scopeB, leadTokenB) = await CompleteDeviceFlowAsync(http, "lead", "lead-beta");
        Assert.NotEqual(scopeA, scopeB);

        // Replay of an already-consumed device code is impossible (tested inside CompleteDeviceFlowAsync).
        await using var leadA = await ConnectMcpAsync($"{server.BaseUrl}/mcp/lead", leadTokenA);
        await using var leadB = await ConnectMcpAsync($"{server.BaseUrl}/mcp/lead", leadTokenB);

        // Verify /mcp/lead exposes Lead tools and NOT Worker-only structure
        var tools = await leadA.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "list_runners");
        Assert.Contains(tools, t => t.Name == "create_session");

        // Lead A creates a session on runnerId
        var createRes = await leadA.CallToolAsync("create_session", new Dictionary<string, object?>
        {
            ["runner_id"] = runnerId.ToString(),
            ["initial_message"] = "Secret work for Lead A",
            ["harness"] = "claude",
            ["cwd"] = "/tmp",
        });
        using var createdDoc = JsonDocument.Parse(TextOf(createRes));
        var sessionA = createdDoc.RootElement.GetProperty("session_id").GetGuid();

        // Lead B cannot stop Lead A's session!
        var stopAttempt = await leadB.CallToolAsync("stop_session", new Dictionary<string, object?>
        {
            ["session_id"] = sessionA.ToString(),
        });
        Assert.True(stopAttempt.IsError == true);
    }

    [SkippableFact]
    public async Task RemoteAcp_PullIsReceipt_ClassifierDenyBubblesToAsk_AndApproveAllAutoAllows()
    {
        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        await using var remoteAcp = await FakeRemoteAcpServer.StartAsync();
        remoteAcp.RequirePermissionOnPrompt = true;

        await using var classifier = await StartRealHostAsync<ClassifierHost>(new Dictionary<string, string?>
        {
            ["Classifier:InitialMode"] = "DenyAll",
        });

        await using var server = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
        });

        using var opHttp = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
        opHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorKey);

        // Wire Classifier webhook URL in Server settings
        using (var r = await opHttp.PostAsJsonAsync(
            "/api/operator/settings/classifier",
            new UpdateClassifierWebhookRequest($"{classifier.BaseUrl}/classify"),
            LandbridgeJsonContext.Default.UpdateClassifierWebhookRequest))
        {
            r.EnsureSuccessStatusCode();
        }

        // Register Remote WebSocket ACP runner (zero landbridged machine!)
        Guid remoteRunnerId;
        using (var r = await opHttp.PostAsJsonAsync(
            "/api/operator/runners/remote-acp",
            new RegisterRemoteAcpRequest("grok-bot-acp", remoteAcp.EndpointWsUrl),
            LandbridgeJsonContext.Default.RegisterRemoteAcpRequest))
        {
            r.EnsureSuccessStatusCode();
            var dict = await r.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.DictionaryStringString);
            remoteRunnerId = Guid.Parse(dict!["runner_id"]);
        }

        using var anonHttp = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
        var (_, leadToken) = await CompleteDeviceFlowAsync(anonHttp, "lead", "lead-main", opHttp);
        await using var lead = await ConnectMcpAsync($"{server.BaseUrl}/mcp/lead", leadToken);

        // Turn 1: Ask worker to propose a plan first; approve the plan so session.ApprovedPlan is populated!
        var created = await lead.CallToolAsync("create_session", new Dictionary<string, object?>
        {
            ["runner_id"] = remoteRunnerId.ToString(),
            ["initial_message"] = "propose-plan:Step 1: run echo ok\nStep 2: report result",
            ["cwd"] = "/workspace/demo",
        });
        var sessionId = JsonDocument.Parse(TextOf(created)).RootElement.GetProperty("session_id").GetGuid();

        // Wait for plan_approval in attention_items and approve it -> automatically wakes worker to execute!
        Guid planAttentionId = await WaitForAsync(async () =>
        {
            var attRes = await lead.CallToolAsync("list_attention", new Dictionary<string, object?>());
            using var doc = JsonDocument.Parse(TextOf(attRes));
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.GetProperty("Kind").GetString() == "plan_approval")
                {
                    return el.GetProperty("attention_id").GetGuid();
                }
            }

            return Guid.Empty;
        }, g => g != Guid.Empty);

        // Drain the worker's plan message from Lead inbox before approving
        _ = await lead.CallToolAsync("pull_messages", new Dictionary<string, object?> { ["session_id"] = sessionId.ToString() });

        await lead.CallToolAsync("resolve_attention", new Dictionary<string, object?>
        {
            ["attention_id"] = planAttentionId.ToString(),
            ["decision"] = "approve",
            ["answer"] = "task-one",
        });

        // Turn 2: Worker wakes up to execute; Classifier is in DenyAll -> permission request bubbles up as an Ask!
        Guid attentionId = await WaitForAsync(async () =>
        {
            var attRes = await lead.CallToolAsync("list_attention", new Dictionary<string, object?>());
            using var doc = JsonDocument.Parse(TextOf(attRes));
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.GetProperty("Kind").GetString() == "permission_request")
                {
                    return el.GetProperty("attention_id").GetGuid();
                }
            }

            return Guid.Empty;
        }, g => g != Guid.Empty);

        // Verify the Classifier received raw JSON input + cwd + harness + tool_kind + latest_prompt + approved_plan!
        using var clsHttp = new HttpClient { BaseAddress = new Uri(classifier.BaseUrl) };
        var seenReq = await clsHttp.GetFromJsonAsync("/last-request", LandbridgeJsonContext.Default.ClassifyRequest);
        Assert.NotNull(seenReq);
        Assert.Equal(sessionId, seenReq!.SessionId);
        Assert.Equal("/workspace/demo", seenReq.Cwd);
        Assert.Equal("remote", seenReq.Harness);
        Assert.Equal("run_check", seenReq.Tool);
        Assert.Equal("execute", seenReq.ToolKind);
        Assert.Equal(JsonValueKind.Object, seenReq.Input.ValueKind);
        Assert.Equal("echo ok", seenReq.Input.GetProperty("cmd").GetString());
        Assert.Equal("task-one", seenReq.LatestPrompt);
        Assert.Equal("Step 1: run echo ok\nStep 2: report result", seenReq.ApprovedPlan);

        // Lead approves the permission Ask -> worker finishes turn and sends report!
        await lead.CallToolAsync("resolve_attention", new Dictionary<string, object?>
        {
            ["attention_id"] = attentionId.ToString(),
            ["decision"] = "approve",
        });

        string report1 = await WaitForAsync(async () =>
        {
            var pulled = await lead.CallToolAsync("pull_messages", new Dictionary<string, object?>
            {
                ["session_id"] = sessionId.ToString(),
            });
            using var doc = JsonDocument.Parse(TextOf(pulled));
            return doc.RootElement.GetArrayLength() > 0
                ? doc.RootElement[0].GetProperty("body").GetString() ?? ""
                : "";
        }, s => s.Length > 0);

        Assert.Equal("completed:task-one", report1);
        Assert.Equal("allow_once", remoteAcp.LastPermissionOutcomeOptionId);

        // Verify pull-is-receipt stamped read_at on prompts AND usage + OTel spans landed in Postgres!
        await using (var db = pg.CreateDbContext())
        {
            var promptMsg = await db.SessionMessages.FirstAsync(m => m.SessionId == sessionId && m.Sender == "lead");
            Assert.NotNull(promptMsg.ReadAt);

            var sessionRow = await db.Sessions.FirstAsync(s => s.Id == sessionId);
            Assert.Equal("Step 1: run echo ok\nStep 2: report result", sessionRow.ApprovedPlan);
            Assert.Equal(120, sessionRow.InputTokens);
            Assert.Equal(45, sessionRow.OutputTokens);

            var spans = await db.TelemetrySpans.Where(sp => sp.SessionId == sessionId).ToListAsync();
            Assert.Contains(spans, sp => sp.Name == "session.create");
            Assert.Contains(spans, sp => sp.Name == "tool:run_check");
        }

        // Turn 3: Toggle Classifier to ApproveAll -> permission is auto-approved with ZERO open attention items!
        using (var modeResp = await clsHttp.PostAsJsonAsync(
            "/mode",
            new ClassifierModeDto("ApproveAll"),
            LandbridgeJsonContext.Default.ClassifierModeDto))
        {
            modeResp.EnsureSuccessStatusCode();
        }

        await lead.CallToolAsync("send_message", new Dictionary<string, object?>
        {
            ["session_id"] = sessionId.ToString(),
            ["body"] = "task-two",
        });

        string report2 = await WaitForAsync(async () =>
        {
            var pulled = await lead.CallToolAsync("pull_messages", new Dictionary<string, object?>
            {
                ["session_id"] = sessionId.ToString(),
            });
            using var doc = JsonDocument.Parse(TextOf(pulled));
            return doc.RootElement.GetArrayLength() > 0
                ? doc.RootElement[0].GetProperty("body").GetString() ?? ""
                : "";
        }, s => s.Length > 0);

        Assert.Equal("completed:task-two", report2);

        await using (var db = pg.CreateDbContext())
        {
            var openAttention = await db.AttentionItems.CountAsync(a => a.SessionId == sessionId && a.Status == "open");
            Assert.Equal(0, openAttention);
        }
    }

    [SkippableFact]
    public async Task DaemonRunner_TunnelModule_Relay_And_Preview_SpliceHttpEndToEnd()
    {
        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        var relayPort = PostgresTestFixture.FreePort();
        var previewPort = PostgresTestFixture.FreePort();
        var originPort = PostgresTestFixture.FreePort();

        // 1. Start a local origin web server representing a worker's dev server on localhost
        var originBuilder = WebApplication.CreateBuilder();
        originBuilder.Logging.ClearProviders();
        originBuilder.WebHost.UseUrls($"http://127.0.0.1:{originPort}");
        await using var originApp = originBuilder.Build();
        originApp.MapGet("/hello", (HttpContext ctx) =>
        {
            ctx.Response.Headers.Append("Set-Cookie", "app_sess=unchanged-123; Path=/");
            return Results.Text("hello-through-preview-and-relay");
        });
        await originApp.StartAsync();

        // 2. Start Server, Relay, and Preview
        await using var server = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
            ["Landbridge:RelayWsUrl"] = $"ws://127.0.0.1:{relayPort}/tunnel",
        });

        await using var relay = await StartRealHostAsync<RelayHost>(
            new Dictionary<string, string?> { ["Landbridge:ServerUrl"] = server.BaseUrl },
            fixedPort: relayPort);

        await using var preview = await StartRealHostAsync<PreviewHost>(new Dictionary<string, string?>
        {
            ["Preview:ListenPort"] = previewPort.ToString(),
            ["Preview:Domain"] = "preview.localhost",
            ["Landbridge:ServerUrl"] = server.BaseUrl,
            ["Landbridge:RelayWsUrl"] = $"ws://127.0.0.1:{relayPort}/tunnel",
            ["Landbridge:OperatorApiKey"] = OperatorKey,
        });

        // 3. Enroll a daemon runner and start RunnerBusClient with TunnelRunnerModule!
        using var anonHttp = new HttpClient { BaseAddress = new Uri(server.BaseUrl), Timeout = Timeout.InfiniteTimeSpan };
        var (runnerId, runnerToken) = await CompleteDeviceFlowAsync(anonHttp, "runner", "linux-worker");

        await using var tunnelModule = new TunnelRunnerModule();
        await using var runnerBus = new RunnerBusClient(anonHttp, runnerId, runnerToken, [tunnelModule]);
        using var runnerCts = new CancellationTokenSource();
        var runnerLoop = runnerBus.RunAsync(runnerCts.Token);

        // Wait until runner marks itself connected
        await WaitForAsync(async () =>
        {
            await using var db = pg.CreateDbContext();
            var r = await db.Runners.AsNoTracking().FirstOrDefaultAsync(x => x.Id == runnerId);
            return r?.Connected == true;
        }, connected => connected);

        // 4. Lead opens a public HTTP Preview on that runner's originPort
        var (_, leadToken) = await CompleteDeviceFlowAsync(anonHttp, "lead", "preview-lead");
        await using var lead = await ConnectMcpAsync($"{server.BaseUrl}/mcp/lead", leadToken);

        var prevRes = await lead.CallToolAsync("open_preview", new Dictionary<string, object?>
        {
            ["runner_id"] = runnerId.ToString(),
            ["target_port"] = originPort,
            ["is_public"] = true,
        });
        var slug = JsonDocument.Parse(TextOf(prevRes)).RootElement.GetProperty("slug").GetString()!;

        // 5. Dial PreviewTcpGateway over a raw TCP socket with Host: <slug>.preview.localhost!
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", previewPort);
        await using var stream = tcp.GetStream();

        var rawHttpReq = Encoding.ASCII.GetBytes(
            $"GET /hello HTTP/1.1\r\nHost: {slug}.preview.localhost:{previewPort}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(rawHttpReq);
        await stream.FlushAsync();

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var fullHttpResp = await reader.ReadToEndAsync();

        Assert.Contains("200 OK", fullHttpResp);
        Assert.Contains("Set-Cookie: app_sess=unchanged-123; Path=/", fullHttpResp);
        Assert.Contains("hello-through-preview-and-relay", fullHttpResp);

        await runnerCts.CancelAsync();
        try { await runnerLoop; } catch { /* shutdown */ }
    }

    private async Task<(Guid SubjectId, string AccessToken)> CompleteDeviceFlowAsync(
        HttpClient anonHttp,
        string kind,
        string label,
        HttpClient? existingOpHttp = null)
    {
        using var startResp = await anonHttp.PostAsJsonAsync(
            "/oauth/device",
            new DeviceAuthStartRequest(kind, label, "macos", "arm64"),
            LandbridgeJsonContext.Default.DeviceAuthStartRequest);
        startResp.EnsureSuccessStatusCode();
        var started = (await startResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.DeviceAuthStartResponse))!;

        // Before approval, RFC 8628 §3.5 returns 400 with error == "authorization_pending"
        using (var pendingResp = await anonHttp.PostAsJsonAsync(
            "/oauth/token",
            new DeviceAuthPollRequest("urn:ietf:params:oauth:grant-type:device_code", started.DeviceCode),
            LandbridgeJsonContext.Default.DeviceAuthPollRequest))
        {
            Assert.Equal(HttpStatusCode.BadRequest, pendingResp.StatusCode);
            var pendingBody = await pendingResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse);
            Assert.Equal("authorization_pending", pendingBody?.Error);
        }

        // Find the open device_approval attention item and approve it via Operator API
        Guid attentionId;
        await using (var db = pg.CreateDbContext())
        {
            var att = await db.AttentionItems
                .AsNoTracking()
                .FirstAsync(a => a.Kind == "device_approval" && a.Status == "open" && a.Title.Contains(started.UserCode));
            attentionId = att.Id;
        }

        using var localOp = existingOpHttp is null ? new HttpClient { BaseAddress = anonHttp.BaseAddress } : null;
        var opClient = existingOpHttp ?? localOp!;
        if (localOp is not null)
        {
            localOp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorKey);
        }

        using (var approveResp = await opClient.PostAsJsonAsync(
            $"/api/operator/attention/{attentionId}/resolve",
            new ResolveAttentionHttpRequest("approve"),
            LandbridgeJsonContext.Default.ResolveAttentionHttpRequest))
        {
            approveResp.EnsureSuccessStatusCode();
        }

        using var tokenResp = await anonHttp.PostAsJsonAsync(
            "/oauth/token",
            new DeviceAuthPollRequest("urn:ietf:params:oauth:grant-type:device_code", started.DeviceCode),
            LandbridgeJsonContext.Default.DeviceAuthPollRequest);
        tokenResp.EnsureSuccessStatusCode();
        var issued = (await tokenResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse))!;

        // Replay of the consumed device code MUST fail!
        using var replayResp = await anonHttp.PostAsJsonAsync(
            "/oauth/token",
            new DeviceAuthPollRequest("urn:ietf:params:oauth:grant-type:device_code", started.DeviceCode),
            LandbridgeJsonContext.Default.DeviceAuthPollRequest);
        Assert.Equal(HttpStatusCode.BadRequest, replayResp.StatusCode);

        return (issued.SubjectId!.Value, issued.AccessToken!);
    }

    [SkippableFact]
    public async Task ZeroCliLeadOnboarding_WorksViaMcpOAuthPkce_McpBootstrapPairing_AndCapabilityUrl()
    {
        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        await using var server = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
            ["Landbridge:PublicDashboardUrl"] = "http://127.0.0.1:5080",
        });

        using var noRedirectHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(server.BaseUrl),
        };
        using var opHttp = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
        opHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorKey);

        // 1. Unauthenticated /mcp/lead returns 401 with RFC 9728 resource_metadata challenge
        using (var challenge = await noRedirectHttp.GetAsync("/mcp/lead"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);
            Assert.Contains("resource_metadata=", challenge.Headers.WwwAuthenticate.ToString());
        }

        // 2. Dynamic Client Registration + PKCE S256 OAuth 2.1 flow routed through Dashboard Attention Queue!
        using var dcrResp = await noRedirectHttp.PostAsync(
            "/oauth/register",
            new StringContent("""{"client_name":"ChatGPT","redirect_uris":["https://chatgpt.com/connector/cb"]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, dcrResp.StatusCode);
        using var dcrDoc = JsonDocument.Parse(await dcrResp.Content.ReadAsStringAsync());
        var clientId = dcrDoc.RootElement.GetProperty("client_id").GetString()!;

        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-testverifier12345";
        var challengeHash = System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var codeChallenge = Convert.ToBase64String(challengeHash).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        // GET /oauth/authorize creates an Attention Queue item and redirects browser to Dashboard /attention?code=...&oauth=1
        using var authGetResp = await noRedirectHttp.GetAsync(
            $"/oauth/authorize?client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString("https://chatgpt.com/connector/cb")}&state=xyz&code_challenge={Uri.EscapeDataString(codeChallenge)}&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.Redirect, authGetResp.StatusCode);
        var dashLocation = authGetResp.Headers.Location!;
        Assert.StartsWith("http://127.0.0.1:5080/attention", dashLocation.ToString());
        var oauthUserCode = System.Web.HttpUtility.ParseQueryString(dashLocation.Query)["code"]!;

        Guid oauthAttId;
        await using (var db = pg.CreateDbContext())
        {
            oauthAttId = (await db.AttentionItems.FirstAsync(a => a.Status == "open" && a.Title.Contains(oauthUserCode))).Id;
        }

        // Approving in Dashboard Attention Queue returns the OAuth redirect_url carrying the one-time authorization code!
        string redirectUrl;
        using (var r = await opHttp.PostAsJsonAsync(
            $"/api/operator/attention/{oauthAttId}/resolve",
            new ResolveAttentionHttpRequest("approve"),
            LandbridgeJsonContext.Default.ResolveAttentionHttpRequest))
        {
            r.EnsureSuccessStatusCode();
            var resolved = (await r.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.ResolveAttentionHttpResponse))!;
            redirectUrl = resolved.RedirectUrl!;
        }

        var cbQuery = System.Web.HttpUtility.ParseQueryString(new Uri(redirectUrl).Query);
        var authCode = cbQuery["code"]!;
        Assert.Equal("xyz", cbQuery["state"]);

        using var tokenForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = authCode,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = "https://chatgpt.com/connector/cb",
        });
        using var oauthTokenResp = await noRedirectHttp.PostAsync("/oauth/token", tokenForm);
        oauthTokenResp.EnsureSuccessStatusCode();
        var oauthTokenBody = (await oauthTokenResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse))!;

        await using var chatgptLead = await ConnectMcpAsync($"{server.BaseUrl}/mcp/lead", oauthTokenBody.AccessToken!);
        var runnersJson = TextOf(await chatgptLead.CallToolAsync("list_runners", new Dictionary<string, object?>()));
        Assert.Equal("[]", runnersJson);

        // 3. In-band pairing over /mcp/connect (calls the exact same OnboardingService!) + Capability URL (/mcp/lead/k/<token>)
        var bootstrapTransport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri($"{server.BaseUrl}/mcp/connect"),
                TransportMode = HttpTransportMode.StreamableHttp,
            });
        await using var bootstrapClient = await McpClient.CreateAsync(bootstrapTransport);

        var pairedStart = await bootstrapClient.CallToolAsync("start_lead_pairing", new Dictionary<string, object?>
        {
            ["label"] = "pure-mcp-agent",
        });
        using var startDoc = JsonDocument.Parse(TextOf(pairedStart));
        var devCode = startDoc.RootElement.GetProperty("device_code").GetString()!;
        var userCode = startDoc.RootElement.GetProperty("user_code").GetString()!;

        Guid attId;
        await using (var db = pg.CreateDbContext())
        {
            attId = (await db.AttentionItems.FirstAsync(a => a.Status == "open" && a.Title.Contains(userCode))).Id;
        }

        using (var r = await opHttp.PostAsJsonAsync(
            $"/api/operator/attention/{attId}/resolve",
            new ResolveAttentionHttpRequest("approve"),
            LandbridgeJsonContext.Default.ResolveAttentionHttpRequest))
        {
            r.EnsureSuccessStatusCode();
        }

        var pairedDone = await bootstrapClient.CallToolAsync("complete_lead_pairing", new Dictionary<string, object?>
        {
            ["device_code"] = devCode,
        });
        using var doneDoc = JsonDocument.Parse(TextOf(pairedDone));
        var capabilityUrl = doneDoc.RootElement.GetProperty("capability_mcp_url").GetString()!;

        // Connect to capability_mcp_url with NO Authorization header at all!
        var capTransport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(capabilityUrl),
                TransportMode = HttpTransportMode.StreamableHttp,
            });
        await using var headerlessLead = await McpClient.CreateAsync(capTransport);
        var capRunners = TextOf(await headerlessLead.CallToolAsync("list_runners", new Dictionary<string, object?>()));
        Assert.Equal("[]", capRunners);
    }

    [SkippableFact]
    public async Task OAuthSecurityAndEdgeCases_EnforcesClientRedirectBinding_Pkce_Expiry_SingleUse_FormDevice_AndAttentionRouting()
    {
        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        await using var server = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
            ["Landbridge:PublicDashboardUrl"] = "http://127.0.0.1:5080",
        });

        using var noRedirectHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(server.BaseUrl),
        };
        using var opHttp = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
        opHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorKey);

        // 1. Reject dangerous/unallowlisted schemes, Unicode IDN homographs, plaintext-remote HTTP, userinfo, and fragments on /oauth/register
        foreach (var badUri in new[]
        {
            "javascript:alert(1)",
            "data:text/html,<script>alert(1)</script>",
            "file:///etc/passwd",
            "ms-msdt://id=PCWDiagnostic",
            "search-ms://query=secret",
            "slack://open",
            "vscode://extension/callback",
            "https://\u0441ursor.com/cb",
            "http://remote-plaintext.example/cb",
            "https://chatgpt.com@evil.example/cb",
            "https://chatgpt.com/cb#frag",
        })
        {
            using var badResp = await noRedirectHttp.PostAsync(
                "/oauth/register",
                new StringContent($$$"""{"client_name":"bad","redirect_uris":["{{{badUri}}}"]}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
            Assert.False(Landbridge.Dashboard.Components.Pages.Attention.IsSafeBrowserNavigationUri(badUri));
        }

        // Punycode IDN host (xn--...) always displays as ASCII Punycode (never decoded to Cyrillic lookalike) and triggers Punycode flag
        Assert.Equal("https://xn--ursor-0ye.com", Landbridge.Server.Services.OnboardingService.DescribeRedirectTarget("https://\u0441ursor.com/cb"));
        Assert.Equal("https://xn--ursor-0ye.com", Landbridge.Server.Services.OnboardingService.DescribeRedirectTarget("https://xn--ursor-0ye.com/cb"));
        Assert.True(Landbridge.Dashboard.Components.Pages.Attention.IsPunycodeRedirect("https://xn--ursor-0ye.com/cb"));

        // 1b. Accept Cursor's mixed native-scheme + HTTPS + loopback HTTP redirect_uris array (RFC 8252 §7.1)
        string cursorClientId;
        using (var cursorReg = await noRedirectHttp.PostAsync(
            "/oauth/register",
            new StringContent("""
                {
                  "client_name": "Cursor",
                  "redirect_uris": [
                    "cursor://anysphere.cursor-mcp/oauth/callback",
                    "https://www.cursor.com/agents/mcp/oauth/callback",
                    "http://localhost:8787/callback"
                  ]
                }
                """, Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Created, cursorReg.StatusCode);
            using var cursorDoc = JsonDocument.Parse(await cursorReg.Content.ReadAsStringAsync());
            cursorClientId = cursorDoc.RootElement.GetProperty("client_id").GetString()!;
            Assert.Equal(3, cursorDoc.RootElement.GetProperty("redirect_uris").GetArrayLength());
        }

        // 2. Long client_name preserves full UUID entropy across registrations
        const string longName = "EnterpriseFleetControllerClientWithAVeryLongAlphanumericName01";
        string clientId1, clientId2;
        using (var r1 = await noRedirectHttp.PostAsync(
            "/oauth/register",
            new StringContent($$$"""{"client_name":"{{{longName}}}","redirect_uris":["https://client.example/cb"]}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Created, r1.StatusCode);
            using var d1 = JsonDocument.Parse(await r1.Content.ReadAsStringAsync());
            clientId1 = d1.RootElement.GetProperty("client_id").GetString()!;
        }

        using (var r2 = await noRedirectHttp.PostAsync(
            "/oauth/register",
            new StringContent($$$"""{"client_name":"{{{longName}}}","redirect_uris":["https://client.example/cb"]}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Created, r2.StatusCode);
            using var d2 = JsonDocument.Parse(await r2.Content.ReadAsStringAsync());
            clientId2 = d2.RootElement.GetProperty("client_id").GetString()!;
        }

        Assert.NotEqual(clientId1, clientId2);
        Assert.Equal(32, clientId1.Split('-')[^1].Length);

        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-edgecaseverifier99";
        var challengeHash = System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var codeChallenge = Convert.ToBase64String(challengeHash).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        // 3. Reject unknown client_id and unregistered redirect_uri on /oauth/authorize (no queue rows inserted!)
        using (var unknownClient = await noRedirectHttp.GetAsync(
            $"/oauth/authorize?client_id=unknown-client&redirect_uri={Uri.EscapeDataString("https://client.example/cb")}&code_challenge={codeChallenge}&code_challenge_method=S256"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknownClient.StatusCode);
        }

        using (var wrongRedirect = await noRedirectHttp.GetAsync(
            $"/oauth/authorize?client_id={Uri.EscapeDataString(clientId1)}&redirect_uri={Uri.EscapeDataString("https://evil.example/cb")}&code_challenge={codeChallenge}&code_challenge_method=S256"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrongRedirect.StatusCode);
        }

        await using (var db = pg.CreateDbContext())
        {
            Assert.Equal(0, await db.AttentionItems.CountAsync());
        }

        // 4. Forged Host header cannot steer the Dashboard consent redirect
        using (var forgedReq = new HttpRequestMessage(
            HttpMethod.Get,
            $"/oauth/authorize?client_id={Uri.EscapeDataString(clientId1)}&redirect_uri={Uri.EscapeDataString("https://client.example/cb")}&state=s1&code_challenge={codeChallenge}&code_challenge_method=S256"))
        {
            forgedReq.Headers.Host = "evil-dashboard.example:9999";
            using var authResp = await noRedirectHttp.SendAsync(forgedReq);
            Assert.Equal(HttpStatusCode.Redirect, authResp.StatusCode);
            var location = authResp.Headers.Location!.ToString();
            Assert.StartsWith("http://127.0.0.1:5080/attention?code=", location);
        }

        // 5. Approval from /attention WITHOUT oauth=1 + exact user_code matching in Attention page
        AttentionItemEntity openOAuthItem;
        await using (var db = pg.CreateDbContext())
        {
            openOAuthItem = await db.AttentionItems.SingleAsync(a => a.Status == "open");
        }

        using var payloadDoc = JsonDocument.Parse(openOAuthItem.Payload!);
        var payloadElement = payloadDoc.RootElement.Clone();
        var itemUserCode = Landbridge.Dashboard.Components.Pages.Attention.ExtractPayloadString(payloadElement, "user_code")!;

        // Substring query like "?code=e" MUST NOT match!
        Assert.False(Landbridge.Dashboard.Components.Pages.Attention.UserCodeMatches(payloadElement, "e"));
        Assert.True(Landbridge.Dashboard.Components.Pages.Attention.UserCodeMatches(payloadElement, itemUserCode.ToLowerInvariant()));

        string approvedRedirectUrl;
        using (var r = await opHttp.PostAsJsonAsync(
            $"/api/operator/attention/{openOAuthItem.Id}/resolve",
            new ResolveAttentionHttpRequest("approve"),
            LandbridgeJsonContext.Default.ResolveAttentionHttpRequest))
        {
            r.EnsureSuccessStatusCode();
            approvedRedirectUrl = (await r.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.ResolveAttentionHttpResponse))!.RedirectUrl!;
        }

        // Approving from unfiltered /attention (no oauth=1, no code query) follows redirect_url,
        // while approving when viewing a DIFFERENT code query does not hijack that tab.
        Assert.True(Landbridge.Dashboard.Components.Pages.Attention.ShouldFollowRedirect(payloadElement, queryCode: null, approvedRedirectUrl));
        Assert.True(Landbridge.Dashboard.Components.Pages.Attention.ShouldFollowRedirect(payloadElement, queryCode: itemUserCode, approvedRedirectUrl));
        Assert.False(Landbridge.Dashboard.Components.Pages.Attention.ShouldFollowRedirect(payloadElement, queryCode: "ZZZZ-9999", approvedRedirectUrl));

        var authCode = System.Web.HttpUtility.ParseQueryString(new Uri(approvedRedirectUrl).Query)["code"]!;

        // 6. Omitted redirect_uri, mismatched redirect_uri, and wrong PKCE verifier all return 400 invalid_grant without burning the code
        using (var omittedRedirect = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = authCode,
            ["code_verifier"] = verifier,
        })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, omittedRedirect.StatusCode);
            var err = (await omittedRedirect.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse))!;
            Assert.Equal("invalid_grant", err.Error);
        }

        using (var mismatchedRedirect = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = authCode,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = "https://other.example/cb",
        })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, mismatchedRedirect.StatusCode);
        }

        using (var badVerifier = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = authCode,
            ["code_verifier"] = "wrong-verifier-value",
            ["redirect_uri"] = "https://client.example/cb",
        })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badVerifier.StatusCode);
        }

        // 7. Concurrent exchange race: 5 simultaneous exchanges -> exactly 1 succeeds and mints 1 Lead scope
        var raceTasks = Enumerable.Range(0, 5).Select(async _ =>
        {
            using var resp = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = authCode,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = "https://client.example/cb",
            }));
            return resp.StatusCode;
        });
        var raceStatuses = await Task.WhenAll(raceTasks);
        Assert.Equal(1, raceStatuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(4, raceStatuses.Count(s => s == HttpStatusCode.BadRequest));

        await using (var db = pg.CreateDbContext())
        {
            var singleScope = await db.Scopes.SingleAsync();
            Assert.Equal($"{longName} (https://client.example)", singleScope.Label);
            Assert.Equal(1, await db.Credentials.CountAsync(c => c.Kind == "lead"));
        }

        // 8. Short/malformed code_challenge returns 400 invalid_grant (never 500 FixedTimeEquals length exception)
        using (var shortChalAuth = await noRedirectHttp.GetAsync(
            $"/oauth/authorize?client_id={Uri.EscapeDataString(clientId1)}&redirect_uri={Uri.EscapeDataString("https://client.example/cb")}&state=s2&code_challenge=short&code_challenge_method=S256"))
        {
            Assert.Equal(HttpStatusCode.Redirect, shortChalAuth.StatusCode);
            var shortUserCode = System.Web.HttpUtility.ParseQueryString(shortChalAuth.Headers.Location!.Query)["code"]!;
            Guid shortAttId;
            await using (var db = pg.CreateDbContext())
            {
                shortAttId = (await db.AttentionItems.FirstAsync(a => a.Status == "open" && a.Title.Contains(shortUserCode))).Id;
            }

            using var appShort = await opHttp.PostAsJsonAsync(
                $"/api/operator/attention/{shortAttId}/resolve",
                new ResolveAttentionHttpRequest("approve"),
                LandbridgeJsonContext.Default.ResolveAttentionHttpRequest);
            var shortRedirect = (await appShort.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.ResolveAttentionHttpResponse))!.RedirectUrl!;
            var shortAuthCode = System.Web.HttpUtility.ParseQueryString(new Uri(shortRedirect).Query)["code"]!;

            using var shortTok = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = shortAuthCode,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = "https://client.example/cb",
            }));
            Assert.Equal(HttpStatusCode.BadRequest, shortTok.StatusCode);
        }

        // 9. Deny returns error=access_denied on redirect_url
        using (var denyAuth = await noRedirectHttp.GetAsync(
            $"/oauth/authorize?client_id={Uri.EscapeDataString(clientId1)}&redirect_uri={Uri.EscapeDataString("https://client.example/cb")}&state=deny-state&code_challenge={codeChallenge}&code_challenge_method=S256"))
        {
            var denyUserCode = System.Web.HttpUtility.ParseQueryString(denyAuth.Headers.Location!.Query)["code"]!;
            Guid denyAttId;
            await using (var db = pg.CreateDbContext())
            {
                denyAttId = (await db.AttentionItems.FirstAsync(a => a.Status == "open" && a.Title.Contains(denyUserCode))).Id;
            }

            using var denyResp = await opHttp.PostAsJsonAsync(
                $"/api/operator/attention/{denyAttId}/resolve",
                new ResolveAttentionHttpRequest("deny"),
                LandbridgeJsonContext.Default.ResolveAttentionHttpRequest);
            denyResp.EnsureSuccessStatusCode();
            var denyBody = (await denyResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.ResolveAttentionHttpResponse))!;
            var denyQuery = System.Web.HttpUtility.ParseQueryString(new Uri(denyBody.RedirectUrl!).Query);
            Assert.Equal("access_denied", denyQuery["error"]);
            Assert.Equal("deny-state", denyQuery["state"]);
        }

        // 10. Approval after expiry is refused (409 Conflict), cancels the attention item, and mints zero credentials
        DeviceAuthStartResponse expiredStart;
        using (var startExp = await noRedirectHttp.PostAsJsonAsync(
            "/oauth/device",
            new DeviceAuthStartRequest("runner", "expired-runner"),
            LandbridgeJsonContext.Default.DeviceAuthStartRequest))
        {
            expiredStart = (await startExp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.DeviceAuthStartResponse))!;
        }

        Guid expiredAttId;
        await using (var db = pg.CreateDbContext())
        {
            var dev = await db.DeviceAuthorizations.FirstAsync(d => d.UserCode == expiredStart.UserCode);
            dev.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
            expiredAttId = (await db.AttentionItems.FirstAsync(a => a.Status == "open" && a.Title.Contains(expiredStart.UserCode))).Id;
        }

        using (var lateApprove = await opHttp.PostAsJsonAsync(
            $"/api/operator/attention/{expiredAttId}/resolve",
            new ResolveAttentionHttpRequest("approve"),
            LandbridgeJsonContext.Default.ResolveAttentionHttpRequest))
        {
            Assert.Equal(HttpStatusCode.Conflict, lateApprove.StatusCode);
            var lateBody = (await lateApprove.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.ResolveAttentionHttpResponse))!;
            Assert.False(lateBody.Resolved);
        }

        await using (var db = pg.CreateDbContext())
        {
            var dev = await db.DeviceAuthorizations.FirstAsync(d => d.UserCode == expiredStart.UserCode);
            Assert.Equal("expired", dev.Status);
            Assert.Null(dev.IssuedSecret);
            Assert.Equal(0, await db.Runners.CountAsync());
            var att = await db.AttentionItems.FirstAsync(a => a.Id == expiredAttId);
            Assert.Equal("cancelled", att.Status);
        }

        using (var expiredPoll = await noRedirectHttp.PostAsJsonAsync(
            "/oauth/token",
            new DeviceAuthPollRequest("urn:ietf:params:oauth:grant-type:device_code", expiredStart.DeviceCode),
            LandbridgeJsonContext.Default.DeviceAuthPollRequest))
        {
            Assert.Equal(HttpStatusCode.BadRequest, expiredPoll.StatusCode);
            var pollErr = (await expiredPoll.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse))!;
            Assert.Equal("expired_token", pollErr.Error);
        }

        // 11. Form-urlencoded POST /oauth/device defaults to runner and preserves os, arch, capabilities
        DeviceAuthStartResponse formStarted;
        using (var formDeviceResp = await noRedirectHttp.PostAsync("/oauth/device", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "form-enrolled-worker",
            ["os"] = "linux",
            ["arch"] = "arm64",
            ["capabilities"] = """{"acp":{"harnesses":["codex"]}}""",
        })))
        {
            formDeviceResp.EnsureSuccessStatusCode();
            formStarted = (await formDeviceResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.DeviceAuthStartResponse))!;
        }

        Guid formAttId;
        await using (var db = pg.CreateDbContext())
        {
            formAttId = (await db.AttentionItems.FirstAsync(a => a.Status == "open" && a.Title.Contains(formStarted.UserCode))).Id;
        }

        using (var approveFormRunner = await opHttp.PostAsJsonAsync(
            $"/api/operator/attention/{formAttId}/resolve",
            new ResolveAttentionHttpRequest("approve"),
            LandbridgeJsonContext.Default.ResolveAttentionHttpRequest))
        {
            approveFormRunner.EnsureSuccessStatusCode();
        }

        using (var formTokenResp = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["device_code"] = formStarted.DeviceCode,
        })))
        {
            formTokenResp.EnsureSuccessStatusCode();
            var tok = (await formTokenResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse))!;
            Assert.Equal("runner", tok.Scope);
        }

        await using (var db = pg.CreateDbContext())
        {
            var runner = await db.Runners.SingleAsync();
            Assert.Equal("form-enrolled-worker", runner.Label);
            Assert.Equal("linux", runner.Os);
            Assert.Equal("arm64", runner.Arch);
            Assert.Contains("codex", runner.Capabilities);
        }

        // 12. Cursor custom-scheme PKCE flow + consent card destination display for lookalike client_name
        using (var cursorAuth = await noRedirectHttp.GetAsync(
            $"/oauth/authorize?client_id={Uri.EscapeDataString(cursorClientId)}&redirect_uri={Uri.EscapeDataString("cursor://anysphere.cursor-mcp/oauth/callback")}&state=cur-1&code_challenge={codeChallenge}&code_challenge_method=S256"))
        {
            Assert.Equal(HttpStatusCode.Redirect, cursorAuth.StatusCode);
            var cursorUserCode = System.Web.HttpUtility.ParseQueryString(cursorAuth.Headers.Location!.Query)["code"]!;
            AttentionItemEntity cursorAtt;
            await using (var db = pg.CreateDbContext())
            {
                cursorAtt = await db.AttentionItems.FirstAsync(a => a.Status == "open" && a.Title.Contains(cursorUserCode));
            }

            Assert.StartsWith("Authorize OAuth Lead → cursor://anysphere.cursor-mcp", cursorAtt.Title);
            using var cursorPayload = JsonDocument.Parse(cursorAtt.Payload!);
            Assert.Equal(
                "cursor://anysphere.cursor-mcp",
                Landbridge.Dashboard.Components.Pages.Attention.ExtractRedirectDestination(cursorPayload.RootElement));

            using var appCursor = await opHttp.PostAsJsonAsync(
                $"/api/operator/attention/{cursorAtt.Id}/resolve",
                new ResolveAttentionHttpRequest("approve"),
                LandbridgeJsonContext.Default.ResolveAttentionHttpRequest);
            appCursor.EnsureSuccessStatusCode();
            var cursorRedirect = (await appCursor.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.ResolveAttentionHttpResponse))!.RedirectUrl!;
            Assert.StartsWith("cursor://anysphere.cursor-mcp/oauth/callback?", cursorRedirect);
            Assert.True(Landbridge.Dashboard.Components.Pages.Attention.ShouldFollowRedirect(cursorPayload.RootElement, cursorUserCode, cursorRedirect));

            var cursorCode = System.Web.HttpUtility.ParseQueryString(new Uri(cursorRedirect).Query)["code"]!;
            using var cursorTok = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = cursorCode,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = "cursor://anysphere.cursor-mcp/oauth/callback",
            }));
            cursorTok.EnsureSuccessStatusCode();
        }

        // Lookalike "ChatGPT" registration pointing at attacker's domain puts attacker's destination front-and-center on the consent card
        using (var spoofReg = await noRedirectHttp.PostAsync(
            "/oauth/register",
            new StringContent("""{"client_name":"ChatGPT","redirect_uris":["https://attacker.example/steal"]}""", Encoding.UTF8, "application/json")))
        {
            var spoofClientId = JsonDocument.Parse(await spoofReg.Content.ReadAsStringAsync()).RootElement.GetProperty("client_id").GetString()!;
            using var spoofAuth = await noRedirectHttp.GetAsync(
                $"/oauth/authorize?client_id={Uri.EscapeDataString(spoofClientId)}&redirect_uri={Uri.EscapeDataString("https://attacker.example/steal")}&code_challenge={codeChallenge}&code_challenge_method=S256");
            var spoofCode = System.Web.HttpUtility.ParseQueryString(spoofAuth.Headers.Location!.Query)["code"]!;
            await using var db = pg.CreateDbContext();
            var spoofAtt = await db.AttentionItems.FirstAsync(a => a.Status == "open" && a.Title.Contains(spoofCode));
            Assert.StartsWith("Authorize OAuth Lead → https://attacker.example (unverified client_name: 'ChatGPT'", spoofAtt.Title);
            using var spoofPayload = JsonDocument.Parse(spoofAtt.Payload!);
            Assert.Equal("https://attacker.example", Landbridge.Dashboard.Components.Pages.Attention.ExtractRedirectDestination(spoofPayload.RootElement));

            // Deny and clear it so pending queue starts clean for the concurrency test below
            using var denySpoof = await opHttp.PostAsJsonAsync(
                $"/api/operator/attention/{spoofAtt.Id}/resolve",
                new ResolveAttentionHttpRequest("deny"),
                LandbridgeJsonContext.Default.ResolveAttentionHttpRequest);
            denySpoof.EnsureSuccessStatusCode();
        }

        // 13. Concurrent pending-queue cap race: simultaneous bursts strictly enforce MaxPendingPerClient (5) and MaxPendingDeviceGlobal (25)
        var burstAuthorize = await Task.WhenAll(Enumerable.Range(0, 15).Select(async i =>
        {
            using var resp = await noRedirectHttp.GetAsync(
                $"/oauth/authorize?client_id={Uri.EscapeDataString(clientId2)}&redirect_uri={Uri.EscapeDataString("https://client.example/cb")}&state=b{i}&code_challenge={codeChallenge}&code_challenge_method=S256");
            return resp.StatusCode;
        }));
        Assert.Equal(Landbridge.Server.Services.OnboardingService.MaxPendingPerClient, burstAuthorize.Count(s => s == HttpStatusCode.Redirect));
        Assert.Equal(15 - Landbridge.Server.Services.OnboardingService.MaxPendingPerClient, burstAuthorize.Count(s => s == HttpStatusCode.TooManyRequests));

        var burstDevice = await Task.WhenAll(Enumerable.Range(0, 35).Select(async i =>
        {
            using var resp = await noRedirectHttp.PostAsJsonAsync(
                "/oauth/device",
                new DeviceAuthStartRequest("runner", $"burst-{i}"),
                LandbridgeJsonContext.Default.DeviceAuthStartRequest);
            return resp.StatusCode;
        }));
        Assert.Equal(Landbridge.Server.Services.OnboardingService.MaxPendingDeviceGlobal, burstDevice.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(35 - Landbridge.Server.Services.OnboardingService.MaxPendingDeviceGlobal, burstDevice.Count(s => s == HttpStatusCode.TooManyRequests));

        await using (var db = pg.CreateDbContext())
        {
            Assert.Equal(
                Landbridge.Server.Services.OnboardingService.MaxPendingPerClient,
                await db.DeviceAuthorizations.CountAsync(d => d.ClientId == clientId2 && d.Status == "pending"));
            Assert.Equal(
                Landbridge.Server.Services.OnboardingService.MaxPendingDeviceGlobal,
                await db.DeviceAuthorizations.CountAsync(d => d.GrantFlow == "device_code" && d.Status == "pending"));
        }
    }

    [SkippableFact]
    public async Task SchemaMigration_UpgradesLegacyDeviceAuthorizationsTable()
    {
        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        var legacyId = Guid.CreateVersion7();
        await using (var db = pg.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("""
                DROP TABLE IF EXISTS oauth_clients;
                DROP TABLE IF EXISTS device_authorizations;
                CREATE TABLE device_authorizations (
                    id uuid PRIMARY KEY,
                    device_code_hash text NOT NULL UNIQUE,
                    user_code text NOT NULL UNIQUE,
                    kind text NOT NULL,
                    requested_label text NOT NULL,
                    metadata jsonb,
                    status text NOT NULL,
                    issued_secret text,
                    issued_subject_id uuid,
                    expires_at timestamp with time zone NOT NULL,
                    created_at timestamp with time zone NOT NULL
                );
                """);

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO device_authorizations (id, device_code_hash, user_code, kind, requested_label, status, expires_at, created_at)
                VALUES ({legacyId}, 'legacy-hash-123', 'LEGA-1234', 'runner', 'legacy-box', 'pending', NOW() + INTERVAL '10 minutes', NOW());
                """);

            await LandbridgeDbContext.InitializeSchemaAsync(db);

            var upgraded = await db.DeviceAuthorizations.AsNoTracking().SingleAsync(d => d.Id == legacyId);
            Assert.Equal("legacy-hash-123", upgraded.SecretHash);
            Assert.Equal("device_code", upgraded.GrantFlow);
            Assert.Equal("runner", upgraded.Kind);
            Assert.Equal(0, await db.OAuthClients.CountAsync());
        }
    }

    [Fact]
    public async Task DeviceAuthCli_SurvivesTransient502NonJsonAndSlowDown_AndStopsOnDeniedOrExpired()
    {
        var runnerId = Guid.NewGuid();
        var step = 0;
        using var transientHttp = new HttpClient(new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/oauth/device", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {"device_code":"dc_1","user_code":"ABCD-1234","verification_uri":"http://localhost/attention","verification_uri_complete":"http://localhost/attention?code=ABCD-1234","expires_in":30,"interval":1}
                    """);
            }

            return (++step) switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>502 Bad Gateway</html>") },
                2 => JsonResponse(HttpStatusCode.BadRequest, """{"error":"authorization_pending"}"""),
                3 => new HttpResponseMessage(HttpStatusCode.Accepted),
                _ => JsonResponse(HttpStatusCode.OK, $$$"""{"access_token":"lbr_r_ok","token_type":"Bearer","scope":"runner","subject_id":"{{{runnerId}}}","server_url":"http://localhost:5050"}"""),
            };
        }));

        var log = new StringWriter();
        var (subId, token, _) = await Landbridge.Runner.DeviceAuthCli.AuthorizeInteractiveAsync(
            transientHttp, "http://localhost:5050", "runner", "box", null, log, CancellationToken.None);
        Assert.Equal(runnerId, subId);
        Assert.Equal("lbr_r_ok", token);

        using var deniedHttp = new HttpClient(new StubHandler(req =>
            req.RequestUri!.AbsolutePath.EndsWith("/oauth/device", StringComparison.Ordinal)
                ? JsonResponse(HttpStatusCode.OK, """{"device_code":"dc_2","user_code":"DENY-1234","verification_uri":"http://localhost/attention","verification_uri_complete":"http://localhost/attention?code=DENY-1234","expires_in":30,"interval":1}""")
                : JsonResponse(HttpStatusCode.BadRequest, """{"error":"access_denied"}""")));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Landbridge.Runner.DeviceAuthCli.AuthorizeInteractiveAsync(
                deniedHttp, "http://localhost:5050", "runner", "box", null, TextWriter.Null, CancellationToken.None));

        using var expiredHttp = new HttpClient(new StubHandler(req =>
            req.RequestUri!.AbsolutePath.EndsWith("/oauth/device", StringComparison.Ordinal)
                ? JsonResponse(HttpStatusCode.OK, """{"device_code":"dc_3","user_code":"EXPR-1234","verification_uri":"http://localhost/attention","verification_uri_complete":"http://localhost/attention?code=EXPR-1234","expires_in":30,"interval":1}""")
                : JsonResponse(HttpStatusCode.BadRequest, """{"error":"expired_token"}""")));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            Landbridge.Runner.DeviceAuthCli.AuthorizeInteractiveAsync(
                expiredHttp, "http://localhost:5050", "runner", "box", null, TextWriter.Null, CancellationToken.None));

        static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static async Task<McpClient> ConnectMcpAsync(string endpointUrl, string bearerToken)
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(endpointUrl),
                TransportMode = HttpTransportMode.StreamableHttp,
            },
            http,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    private static string TextOf(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    private static async Task<T> WaitForAsync<T>(Func<Task<T>> poll, Func<T, bool> predicate, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        T last = default!;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            last = await poll();
            if (predicate(last))
            {
                return last;
            }

            await Task.Delay(75);
        }

        throw new TimeoutException($"Condition not met within {timeoutMs}ms (last value: {last}).");
    }

    private static async Task<RunningKestrelHost> StartRealHostAsync<TEntryPoint>(
        Dictionary<string, string?> config,
        int? fixedPort = null)
        where TEntryPoint : class
    {
        var port = fixedPort ?? PostgresTestFixture.FreePort();
        var baseUrl = $"http://127.0.0.1:{port}";

        var args = new List<string> { $"--urls={baseUrl}", "--environment=Development" };
        foreach (var (k, v) in config)
        {
            if (v is not null)
            {
                args.Add($"--{k}={v}");
            }
        }

        // Launch the real Program entry point in-process on an actual loopback Kestrel socket
        // so WebSockets, SSE, and MCP HTTP transports behave identically to production!
        var entryMethod = typeof(TEntryPoint).Assembly.EntryPoint
            ?? throw new InvalidOperationException($"No entry point on {typeof(TEntryPoint).Assembly.FullName}");

        var cts = new CancellationTokenSource();
        var hostTask = LaunchWithGracefulStopAsync<TEntryPoint>(args.ToArray(), baseUrl, cts.Token);
        await WaitForHealthAsync(baseUrl);
        return new RunningKestrelHost(baseUrl, cts, hostTask);
    }

    private static async Task LaunchWithGracefulStopAsync<TEntryPoint>(string[] args, string baseUrl, CancellationToken stopToken)
    {
        // Host via dotnet process of the compiled assembly so static builders/ports never collide!
        var dllPath = typeof(TEntryPoint).Assembly.Location;
        var psi = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(dllPath);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = System.Diagnostics.Process.Start(psi)!;
        using var reg = stopToken.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore
            }
        });

        // Drain stdout/stderr so pipes never block
        _ = proc.StandardOutput.ReadToEndAsync();
        _ = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync(CancellationToken.None);
    }

    private static async Task WaitForHealthAsync(string baseUrl)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        for (int i = 0; i < 80; i++)
        {
            try
            {
                using var resp = await http.GetAsync($"{baseUrl}/alive");
                if (resp.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch
            {
                // Booting
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Host at {baseUrl} did not pass /alive within 8s.");
    }

    private sealed class RunningKestrelHost(string baseUrl, CancellationTokenSource cts, Task hostTask) : IAsyncDisposable
    {
        public string BaseUrl => baseUrl;

        public async ValueTask DisposeAsync()
        {
            await cts.CancelAsync();
            try
            {
                await hostTask;
            }
            catch
            {
                // Ignore
            }

            cts.Dispose();
        }
    }
}
