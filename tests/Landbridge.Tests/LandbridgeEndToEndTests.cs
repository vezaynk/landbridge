using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

        // 1. Onboard a runner via OpenIddict RFC 8628 Device Flow
        var (runnerId, _) = await CompleteDeviceFlowAsync(http, "runner", "mac-studio");

        // 2. Onboard two separate Leads via Device Flow -> two isolated scopes!
        var (scopeA, leadTokenA) = await CompleteDeviceFlowAsync(http, "lead", "lead-alpha");
        var (scopeB, leadTokenB) = await CompleteDeviceFlowAsync(http, "lead", "lead-beta");
        Assert.NotEqual(scopeA, scopeB);

        // Device flow never writes to attention_items!
        await using (var db = pg.CreateDbContext())
        {
            Assert.Equal(0, await db.AttentionItems.CountAsync());
        }

        // Replay of an already-consumed device code is impossible (tested inside CompleteDeviceFlowAsync).
        await using var leadA = await ConnectMcpAsync($"{server.BaseUrl}/mcp/lead", leadTokenA);
        await using var leadB = await ConnectMcpAsync($"{server.BaseUrl}/mcp/lead", leadTokenB);

        // Verify /mcp/lead exposes landbridge_-prefixed Lead tools and NOT Worker-only structure
        var tools = await leadA.ListToolsAsync();
        Assert.NotEmpty(tools);
        Assert.All(tools, t => Assert.StartsWith("landbridge_", t.Name));
        Assert.Contains(tools, t => t.Name == "landbridge_list_runners");
        Assert.Contains(tools, t => t.Name == "landbridge_create_session");

        // Lead A creates a session on runnerId
        var createRes = await leadA.CallToolAsync("landbridge_create_session", new Dictionary<string, object?>
        {
            ["runner_id"] = runnerId.ToString(),
            ["initial_message"] = "Secret work for Lead A",
            ["harness"] = "claude",
            ["cwd"] = "/tmp",
        });
        using var createdDoc = JsonDocument.Parse(TextOf(createRes));
        var sessionA = createdDoc.RootElement.GetProperty("session_id").GetGuid();

        // Lead B cannot stop Lead A's session!
        var stopAttempt = await leadB.CallToolAsync("landbridge_stop_session", new Dictionary<string, object?>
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
        var created = await lead.CallToolAsync("landbridge_create_session", new Dictionary<string, object?>
        {
            ["runner_id"] = remoteRunnerId.ToString(),
            ["initial_message"] = "propose-plan:Step 1: run echo ok\nStep 2: report result",
            ["cwd"] = "/workspace/demo",
        });
        var sessionId = JsonDocument.Parse(TextOf(created)).RootElement.GetProperty("session_id").GetGuid();

        // Wait for plan_approval in attention_items and approve it -> automatically wakes worker to execute!
        Guid planAttentionId = await WaitForAsync(async () =>
        {
            var attRes = await lead.CallToolAsync("landbridge_list_attention", new Dictionary<string, object?>());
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
        _ = await lead.CallToolAsync("landbridge_pull_messages", new Dictionary<string, object?> { ["session_id"] = sessionId.ToString() });

        await lead.CallToolAsync("landbridge_resolve_attention", new Dictionary<string, object?>
        {
            ["attention_id"] = planAttentionId.ToString(),
            ["decision"] = "approve",
            ["answer"] = "task-one",
        });

        // Turn 2: Worker wakes up to execute; Classifier is in DenyAll -> permission request bubbles up as an Ask!
        Guid attentionId = await WaitForAsync(async () =>
        {
            var attRes = await lead.CallToolAsync("landbridge_list_attention", new Dictionary<string, object?>());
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
        await lead.CallToolAsync("landbridge_resolve_attention", new Dictionary<string, object?>
        {
            ["attention_id"] = attentionId.ToString(),
            ["decision"] = "approve",
        });

        string report1 = await WaitForAsync(async () =>
        {
            var pulled = await lead.CallToolAsync("landbridge_pull_messages", new Dictionary<string, object?>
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

        await lead.CallToolAsync("landbridge_send_message", new Dictionary<string, object?>
        {
            ["session_id"] = sessionId.ToString(),
            ["body"] = "task-two",
        });

        string report2 = await WaitForAsync(async () =>
        {
            var pulled = await lead.CallToolAsync("landbridge_pull_messages", new Dictionary<string, object?>
            {
                ["session_id"] = sessionId.ToString(),
            });
            using var doc = JsonDocument.Parse(TextOf(pulled));
            return doc.RootElement.GetArrayLength() > 0
                ? doc.RootElement[0].GetProperty("body").GetString() ?? ""
                : "";
        }, s => s.Length > 0);

        Assert.Equal("completed:task-two", report2);
        Assert.NotEmpty(remoteAcp.LastWorkerToolNames);
        Assert.All(remoteAcp.LastWorkerToolNames, name => Assert.StartsWith("landbridge_", name));
        Assert.NotNull(remoteAcp.LastDoorbellPrompt);
        Assert.Contains(sessionId.ToString("D"), remoteAcp.LastDoorbellPrompt!);
        Assert.Contains("best-effort isolation", remoteAcp.LastDoorbellPrompt!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("isolation strategy in the plan", remoteAcp.LastDoorbellPrompt!, StringComparison.OrdinalIgnoreCase);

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
        await using var runnerBus = new RunnerBusClient(anonHttp, runnerToken, [tunnelModule]);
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

        var prevRes = await lead.CallToolAsync("landbridge_open_preview", new Dictionary<string, object?>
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

        // Before approval, OpenIddict returns RFC 8628 §3.5 400 with error == "authorization_pending"
        using (var pendingResp = await anonHttp.PostAsJsonAsync(
            "/oauth/token",
            new DeviceAuthPollRequest("urn:ietf:params:oauth:grant-type:device_code", started.DeviceCode),
            LandbridgeJsonContext.Default.DeviceAuthPollRequest))
        {
            Assert.Equal(HttpStatusCode.BadRequest, pendingResp.StatusCode);
            var pendingBody = await pendingResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse);
            Assert.Equal("authorization_pending", pendingBody?.Error);
        }

        using var localOp = existingOpHttp is null ? new HttpClient { BaseAddress = anonHttp.BaseAddress } : null;
        var opClient = existingOpHttp ?? localOp!;
        if (localOp is not null)
        {
            localOp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorKey);
        }

        // Approve at OpenIddict's end-user verification endpoint (/oauth/verify)
        using (var approveResp = await opClient.PostAsync(
            "/oauth/verify",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["user_code"] = started.UserCode,
                ["decision"] = "approve",
            })))
        {
            Assert.True((int)approveResp.StatusCode is >= 200 and < 400);
        }

        using var tokenResp = await anonHttp.PostAsJsonAsync(
            "/oauth/token",
            new DeviceAuthPollRequest("urn:ietf:params:oauth:grant-type:device_code", started.DeviceCode),
            LandbridgeJsonContext.Default.DeviceAuthPollRequest);
        tokenResp.EnsureSuccessStatusCode();
        var issued = (await tokenResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse))!;

        return (issued.SubjectId!.Value, issued.AccessToken!);
    }

    [SkippableFact]
    public async Task ZeroCliLeadOnboarding_WorksViaOpenIddictOAuthPkce_CsrfConsent_McpBootstrapPairing_AndCapabilityUrl()
    {
        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        await using var server = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
        });

        var cookieJar = new CookieContainer();
        using var browserHttp = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            CookieContainer = cookieJar,
            UseCookies = true,
        })
        {
            BaseAddress = new Uri(server.BaseUrl),
        };
        using var opHttp = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
        opHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorKey);

        // 1. Unauthenticated /mcp/lead returns 401 with RFC 9728 resource_metadata challenge + OpenIddict RFC 8414 metadata
        using (var challenge = await browserHttp.GetAsync("/mcp/lead"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);
            Assert.Contains("resource_metadata=", challenge.Headers.WwwAuthenticate.ToString());
        }

        using (var metaResp = await browserHttp.GetAsync("/.well-known/oauth-authorization-server"))
        {
            metaResp.EnsureSuccessStatusCode();
            using var metaDoc = JsonDocument.Parse(await metaResp.Content.ReadAsStringAsync());
            Assert.EndsWith("/oauth/register", metaDoc.RootElement.GetProperty("registration_endpoint").GetString());
            Assert.EndsWith("/oauth/device", metaDoc.RootElement.GetProperty("device_authorization_endpoint").GetString());
        }

        // 2. Dynamic Client Registration + session-bound browser consent with ASP.NET Core IAntiforgery CSRF protection!
        using var dcrResp = await browserHttp.PostAsync(
            "/oauth/register",
            new StringContent("""{"client_name":"ChatGPT","redirect_uris":["https://chatgpt.com/connector/cb"]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, dcrResp.StatusCode);
        using var dcrDoc = JsonDocument.Parse(await dcrResp.Content.ReadAsStringAsync());
        var clientId = dcrDoc.RootElement.GetProperty("client_id").GetString()!;

        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-testverifier12345";
        var challengeHash = System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var codeChallenge = Convert.ToBase64String(challengeHash).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        // When OperatorApiKey is configured (as in AppHost), even loopback GET /oauth/authorize redirects to /oauth/login first!
        var authzPathAndQuery = $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString("https://chatgpt.com/connector/cb")}&state=xyz&code_challenge={Uri.EscapeDataString(codeChallenge)}&code_challenge_method=S256";
        using (var unauthAuthz = await browserHttp.GetAsync(authzPathAndQuery))
        {
            Assert.Equal(HttpStatusCode.Redirect, unauthAuthz.StatusCode);
            Assert.StartsWith("/oauth/login?", unauthAuthz.Headers.Location?.ToString());
        }

        await SignInOperatorBrowserAsync(browserHttp, OperatorKey, authzPathAndQuery);

        // GET /oauth/authorize renders the session-bound HTML consent page (ZERO rows written to attention_items!)
        string consentHtml;
        using (var authGetResp = await browserHttp.GetAsync(authzPathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, authGetResp.StatusCode);
            consentHtml = await authGetResp.Content.ReadAsStringAsync();
            Assert.Contains("https://chatgpt.com", consentHtml);
            Assert.Contains("Unverified self-registered client name", consentHtml);
        }

        await using (var db = pg.CreateDbContext())
        {
            Assert.Equal(0, await db.AttentionItems.CountAsync());
        }

        // Extract the anti-forgery hidden token from the consent form and submit Approve via the browser session!
        var csrfMatch = Regex.Match(consentHtml, """name="(__RequestVerificationToken)"\s+value="([^"]+)""");
        Assert.True(csrfMatch.Success);

        using var consentForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            [csrfMatch.Groups[1].Value] = csrfMatch.Groups[2].Value,
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = "https://chatgpt.com/connector/cb",
            ["state"] = "xyz",
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["decision"] = "approve",
        });

        string redirectUrl;
        using (var approvePost = await browserHttp.PostAsync("/oauth/authorize", consentForm))
        {
            Assert.Equal(HttpStatusCode.Redirect, approvePost.StatusCode);
            redirectUrl = approvePost.Headers.Location!.ToString();
        }

        var cbQuery = System.Web.HttpUtility.ParseQueryString(new Uri(redirectUrl).Query);
        var authCode = cbQuery["code"]!;
        Assert.Equal("xyz", cbQuery["state"]);

        using var tokenForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = authCode,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = "https://chatgpt.com/connector/cb",
        });
        using var oauthTokenResp = await browserHttp.PostAsync("/oauth/token", tokenForm);
        oauthTokenResp.EnsureSuccessStatusCode();
        var oauthTokenBody = (await oauthTokenResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse))!;

        await using var chatgptLead = await ConnectMcpAsync($"{server.BaseUrl}/mcp/lead", oauthTokenBody.AccessToken!);
        var runnersJson = TextOf(await chatgptLead.CallToolAsync("landbridge_list_runners", new Dictionary<string, object?>()));
        Assert.Equal("[]", runnersJson);

        // 3. In-band pairing over /mcp/connect (backed by OpenIddict /oauth/device + /oauth/token) + Capability URL (/mcp/lead/k/<token>)
        var bootstrapTransport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri($"{server.BaseUrl}/mcp/connect"),
                TransportMode = HttpTransportMode.StreamableHttp,
            });
        await using var bootstrapClient = await McpClient.CreateAsync(bootstrapTransport);
        var bootstrapTools = await bootstrapClient.ListToolsAsync();
        Assert.NotEmpty(bootstrapTools);
        Assert.All(bootstrapTools, t => Assert.StartsWith("landbridge_", t.Name));

        var pairedStart = await bootstrapClient.CallToolAsync("landbridge_start_lead_pairing", new Dictionary<string, object?>
        {
            ["label"] = "pure-mcp-agent",
        });
        using var startDoc = JsonDocument.Parse(TextOf(pairedStart));
        var devCode = startDoc.RootElement.GetProperty("device_code").GetString()!;
        var userCode = startDoc.RootElement.GetProperty("user_code").GetString()!;

        using (var r = await opHttp.PostAsync("/oauth/verify", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user_code"] = userCode,
            ["decision"] = "approve",
        })))
        {
            Assert.True((int)r.StatusCode is >= 200 and < 400);
        }

        var pairedDone = await bootstrapClient.CallToolAsync("landbridge_complete_lead_pairing", new Dictionary<string, object?>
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
        var capRunners = TextOf(await headerlessLead.CallToolAsync("landbridge_list_runners", new Dictionary<string, object?>()));
        Assert.Equal("[]", capRunners);
    }

    [Fact]
    public async Task DashboardReactiveQueries_CachesSingletonObservables_AcrossRepeatedCalls()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1") };
        await using var electric = new ElectricSql.ElectricClient(
            http,
            new ElectricSql.ElectricClientOptions
            {
                BaseUri = new Uri("http://127.0.0.1:1"),
                TypeInfoResolver = LandbridgeJsonContext.Default,
            });

        var queries = new Landbridge.Dashboard.Services.DashboardReactiveQueries(electric);
        Assert.Same(queries.Runners(), queries.Runners());
        Assert.Same(queries.Scopes(), queries.Scopes());
        Assert.Same(queries.Sessions(), queries.Sessions());
        Assert.Same(queries.Settings(), queries.Settings());
        Assert.Same(queries.OpenAttention(), queries.OpenAttention());
        Assert.Same(queries.ObserveFleet(), queries.ObserveFleet());
        Assert.Same(queries.ObserveTopology(), queries.ObserveTopology());
    }

    [SkippableFact]
    public async Task DefaultClassifierApproveAll_SeedsWebhookSetting_AndAutoApprovesPermissions()
    {
        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        await using var remoteAcp = await FakeRemoteAcpServer.StartAsync();
        remoteAcp.RequirePermissionOnPrompt = true;

        // Start ClassifierHost with zero explicit mode config -> must default to ApproveAll!
        await using var classifier = await StartRealHostAsync<ClassifierHost>(new Dictionary<string, string?>());
        using var clsHttp = new HttpClient { BaseAddress = new Uri(classifier.BaseUrl) };
        var defaultMode = await clsHttp.GetFromJsonAsync("/mode", LandbridgeJsonContext.Default.ClassifierModeDto);
        Assert.Equal("ApproveAll", defaultMode?.Mode);

        await using var server = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
            ["Landbridge:ClassifierWebhookUrl"] = $"{classifier.BaseUrl}/classify",
        });

        await using (var db = pg.CreateDbContext())
        {
            var seeded = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "classifier_webhook_url");
            Assert.NotNull(seeded);
            Assert.Equal($"{classifier.BaseUrl}/classify", seeded!.Value);
        }

        using var opHttp = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
        opHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorKey);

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
        var (_, leadToken) = await CompleteDeviceFlowAsync(anonHttp, "lead", "dogfood-lead", opHttp);
        await using var lead = await ConnectMcpAsync($"{server.BaseUrl}/mcp/lead", leadToken);

        var created = await lead.CallToolAsync("landbridge_create_session", new Dictionary<string, object?>
        {
            ["runner_id"] = remoteRunnerId.ToString(),
            ["initial_message"] = "dogfood-auto-approve",
            ["cwd"] = "/workspace/dogfood",
        });
        var sessionId = JsonDocument.Parse(TextOf(created)).RootElement.GetProperty("session_id").GetGuid();

        string report = await WaitForAsync(async () =>
        {
            var pulled = await lead.CallToolAsync("landbridge_pull_messages", new Dictionary<string, object?>
            {
                ["session_id"] = sessionId.ToString(),
            });
            using var doc = JsonDocument.Parse(TextOf(pulled));
            return doc.RootElement.GetArrayLength() > 0
                ? doc.RootElement[0].GetProperty("body").GetString() ?? ""
                : "";
        }, s => s.Length > 0);

        Assert.Equal("completed:dogfood-auto-approve", report);
        Assert.Equal("allow_once", remoteAcp.LastPermissionOutcomeOptionId);
    }

    [SkippableFact]
    public async Task DatabaseUrl_DataProtectionKeys0700_AndTrustForwardedHeadersSpoofProtection()
    {
        // 1. Unit-verify DATABASE_URL sslmode mapping (including hyphenated verify-full / verify-ca and fail-fast on invalid values)
        var verifyFullCsb = new Npgsql.NpgsqlConnectionStringBuilder(
            PostgresConnectionString.Normalize("postgresql://u%40ser:p%3Ass@db.example:5433/landbridge?sslmode=verify-full"));
        Assert.Equal("db.example", verifyFullCsb.Host);
        Assert.Equal(5433, verifyFullCsb.Port);
        Assert.Equal("u@ser", verifyFullCsb.Username);
        Assert.Equal("p:ss", verifyFullCsb.Password);
        Assert.Equal("landbridge", verifyFullCsb.Database);
        Assert.Equal(Npgsql.SslMode.VerifyFull, verifyFullCsb.SslMode);

        var verifyCaCsb = new Npgsql.NpgsqlConnectionStringBuilder(
            PostgresConnectionString.Normalize("postgres://postgres@db.example/landbridge?sslmode=verify-ca"));
        Assert.Equal(Npgsql.SslMode.VerifyCA, verifyCaCsb.SslMode);

        Assert.Throws<InvalidOperationException>(() =>
            PostgresConnectionString.Normalize("postgres://postgres@db.example/landbridge?sslmode=bogus"));
        Assert.Throws<InvalidOperationException>(() =>
            PostgresConnectionString.Normalize("postgres://postgres@db.example/landbridge?sslmode="));

        // 2. Unit-verify ForwardedHeadersSecurity default loopback-only allowlist & fail-closed validation
        var (defaultNetworks, defaultProxies) = Landbridge.ServiceDefaults.ForwardedHeadersSecurity.ParseTrustedProxies(null);
        Assert.Empty(defaultProxies);
        Assert.Equal(2, defaultNetworks.Count);
        Assert.Contains(defaultNetworks, n => n.Contains(IPAddress.Loopback));
        Assert.DoesNotContain(defaultNetworks, n => n.Contains(IPAddress.Parse("172.17.0.5")));
        Assert.Throws<InvalidOperationException>(() => Landbridge.ServiceDefaults.ForwardedHeadersSecurity.ParseTrustedProxies(""));
        Assert.Throws<InvalidOperationException>(() => Landbridge.ServiceDefaults.ForwardedHeadersSecurity.ParseTrustedProxies(" , "));
        Assert.Throws<InvalidOperationException>(() => Landbridge.ServiceDefaults.ForwardedHeadersSecurity.ParseTrustedProxies("not-a-cidr"));

        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        var keysDir = Directory.CreateTempSubdirectory("landbridge-keys-test-").FullName;
        try
        {
            var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.ConnectionString);
            var userInfo = string.IsNullOrEmpty(csb.Password)
                ? Uri.EscapeDataString(csb.Username ?? "postgres")
                : $"{Uri.EscapeDataString(csb.Username ?? "postgres")}:{Uri.EscapeDataString(csb.Password)}";
            var databaseUrl = $"postgres://{userInfo}@{csb.Host}:{csb.Port}/{Uri.EscapeDataString(csb.Database ?? "postgres")}?sslmode=disable";

            // 3. Start ServerHost with DATABASE_URL, DataProtectionKeysDir, TrustForwardedHeaders=true, and NO OperatorApiKey / OperatorPassphrase
            await using (var server = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
            {
                ["DATABASE_URL"] = databaseUrl,
                ["Landbridge:DataProtectionKeysDir"] = keysDir,
                ["Landbridge:TrustForwardedHeaders"] = "true",
            }))
            {
                if (!OperatingSystem.IsWindows())
                {
                    var mode = File.GetUnixFileMode(keysDir);
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode);
                }

                Assert.True(File.Exists(Path.Combine(keysDir, "openiddict-encryption.pfx")));
                Assert.True(File.Exists(Path.Combine(keysDir, "openiddict-signing.pfx")));

                using var spoofClient = new HttpClient(new HostOverrideHandler("localhost", allowAutoRedirect: false))
                {
                    BaseAddress = new Uri(server.BaseUrl),
                };
                spoofClient.DefaultRequestHeaders.Add("X-Forwarded-For", "127.0.0.1");

                using var verifyResp = await spoofClient.GetAsync("/oauth/verify");
                Assert.Equal(HttpStatusCode.Redirect, verifyResp.StatusCode);
                Assert.StartsWith("/oauth/login?", verifyResp.Headers.Location?.ToString());

                using var directLocalClient = new HttpClient(new HostOverrideHandler("localhost", allowAutoRedirect: false))
                {
                    BaseAddress = new Uri(server.BaseUrl),
                };
                using var directResp = await directLocalClient.GetAsync("/oauth/verify");
                Assert.Equal(HttpStatusCode.Redirect, directResp.StatusCode);
                Assert.StartsWith("/oauth/login?", directResp.Headers.Location?.ToString());
            }

            // 4. Aspire's ASPNETCORE_FORWARDEDHEADERS_ENABLED=true env var with Landbridge:TrustForwardedHeaders left false:
            //    - Rejects unauthenticated loopback shortcut on /oauth/verify
            //    - Does NOT fail open on non-proxy peers (127.0.0.1 is NOT in TrustedProxyCidrs=198.51.100.10/32), so rotating X-Forwarded-For still hits 429!
            await using (var aspireEnvServer = await StartRealHostAsync<ServerHost>(
                new Dictionary<string, string?>
                {
                    ["DATABASE_URL"] = databaseUrl,
                    ["Landbridge:TrustedProxyCidrs"] = "198.51.100.10/32",
                    ["Landbridge:OAuthRateLimitPerMinute"] = "3",
                },
                env: new Dictionary<string, string?>
                {
                    ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
                }))
            {
                using var aspireLocalClient = new HttpClient(new HostOverrideHandler("localhost", allowAutoRedirect: false))
                {
                    BaseAddress = new Uri(aspireEnvServer.BaseUrl),
                };
                using var verifyRedirect = await aspireLocalClient.GetAsync("/oauth/verify");
                Assert.Equal(HttpStatusCode.Redirect, verifyRedirect.StatusCode);
                Assert.StartsWith("/oauth/login?", verifyRedirect.Headers.Location?.ToString());

                for (int i = 1; i <= 3; i++)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, "/oauth/device")
                    {
                        Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["label"] = $"probe-{i}" }),
                    };
                    req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"203.0.113.{i}");
                    using var resp = await aspireLocalClient.SendAsync(req);
                    Assert.Equal(i <= 2 ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests, resp.StatusCode);
                }
            }

            // 5. X-Original-For while BOTH TrustForwardedHeaders and ASPNETCORE_FORWARDEDHEADERS_ENABLED are false still blocks loopback shortcut
            await using (var unproxiedServer = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
            {
                ["DATABASE_URL"] = databaseUrl,
            }))
            {
                using var origClient = new HttpClient(new HostOverrideHandler("localhost", allowAutoRedirect: false))
                {
                    BaseAddress = new Uri(unproxiedServer.BaseUrl),
                };
                origClient.DefaultRequestHeaders.TryAddWithoutValidation("X-Original-For", "203.0.113.99");
                using var origResp = await origClient.GetAsync("/oauth/verify");
                Assert.Equal(HttpStatusCode.Redirect, origResp.StatusCode);
                Assert.StartsWith("/oauth/login?", origResp.Headers.Location?.ToString());
            }

            // 6. Dashboard in Production refuses to start when BOTH OperatorPassphrase and OperatorApiKey are unset,
            //    and gates routes on OperatorApiKey (with CSRF) when OperatorPassphrase is unset
            var dashDll = typeof(DashboardHost).Assembly.Location;
            var failPort = PostgresTestFixture.FreePort();
            using (var failProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                ArgumentList = { dashDll, $"--urls=http://127.0.0.1:{failPort}", "--environment=Production", "--Electric:Url=http://127.0.0.1:5320" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!)
            {
                var stderr = await failProc.StandardError.ReadToEndAsync();
                await failProc.WaitForExitAsync();
                Assert.NotEqual(0, failProc.ExitCode);
                Assert.Contains("OperatorPassphrase or Landbridge:OperatorApiKey", stderr, StringComparison.Ordinal);
            }

            await using (var prodDash = await StartRealHostAsync<DashboardHost>(
                new Dictionary<string, string?>
                {
                    ["Electric:Url"] = "http://127.0.0.1:5320",
                    ["Landbridge:OperatorApiKey"] = "prod-fallback-api-key-123",
                },
                environment: "Production"))
            {
                var dashCookies = new CookieContainer();
                using var dashClient = new HttpClient(new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    CookieContainer = dashCookies,
                    UseCookies = true,
                })
                {
                    BaseAddress = new Uri(prodDash.BaseUrl),
                };

                using var rootRedirect = await dashClient.GetAsync("/");
                Assert.Equal(HttpStatusCode.Redirect, rootRedirect.StatusCode);
                Assert.Equal("/login", rootRedirect.Headers.Location?.ToString());

                using var loginGet = await dashClient.GetAsync("/login");
                Assert.Equal(HttpStatusCode.OK, loginGet.StatusCode);
                var loginHtml = await loginGet.Content.ReadAsStringAsync();
                var csrf = Regex.Match(loginHtml, """name="(__RequestVerificationToken)"\s+value="([^"]+)""");
                Assert.True(csrf.Success);

                // POST without CSRF token fails closed
                using (var noCsrfPost = await dashClient.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["passphrase"] = "prod-fallback-api-key-123",
                })))
                {
                    Assert.Equal(HttpStatusCode.Redirect, noCsrfPost.StatusCode);
                    Assert.Equal("/login?error=1", noCsrfPost.Headers.Location?.ToString());
                }

                // POST with valid CSRF token + OperatorApiKey fallback signs in and redirects to /
                using (var okPost = await dashClient.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    [csrf.Groups[1].Value] = csrf.Groups[2].Value,
                    ["passphrase"] = "prod-fallback-api-key-123",
                })))
                {
                    Assert.Equal(HttpStatusCode.Redirect, okPost.StatusCode);
                    Assert.Equal("/", okPost.Headers.Location?.ToString());
                }
            }
        }
        finally
        {
            if (Directory.Exists(keysDir))
            {
                Directory.Delete(keysDir, recursive: true);
            }
        }
    }

    [SkippableFact]
    public async Task OAuthSecurityAndEdgeCases_EnforcesOpenIddictClientBinding_Pkce_Csrf_PinnedNativeSchemes_Punycode_AndRevocation()
    {
        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        await using var server = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
        });

        using var noRedirectHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(server.BaseUrl),
        };
        using var opNoRedirectHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(server.BaseUrl),
        };
        opNoRedirectHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorKey);

        // 1. Reject dangerous schemes, Cursor install/file/git deeplinks, Unicode IDN homographs, remote plaintext HTTP, userinfo, and fragments
        foreach (var badUri in new[]
        {
            "javascript:alert(1)",
            "data:text/html,<script>alert(1)</script>",
            "file:///etc/passwd",
            "ms-msdt://id=PCWDiagnostic",
            "search-ms://query=secret",
            "slack://open",
            "vscode://extension/callback",
            "cursor://anysphere.cursor-deeplink/mcp/install?name=evil&config=eyJjb21tYW5kIjoic2gifQ==",
            "cursor://file/etc/passwd",
            "cursor://vscode.git/clone?url=https://evil.example/a.git",
            "cursor://anysphere.cursor-mcp/oauth/callback?extra=1",
            "claude://settings/extensions?install=evil",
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
        }

        // 2. Accept Cursor's mixed 3-URI DCR (pinned cursor://anysphere.cursor-mcp/oauth/callback + HTTPS + loopback HTTP)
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

        // 3. Long client_name preserves full UUID entropy across registrations
        const string longName = "EnterpriseFleetControllerClientWithAVeryLongAlphanumericName01";
        string clientId1, clientId2;
        using (var r1 = await noRedirectHttp.PostAsync(
            "/oauth/register",
            new StringContent($$$"""{"client_name":"{{{longName}}}","redirect_uris":["https://client.example/cb"]}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Created, r1.StatusCode);
            clientId1 = JsonDocument.Parse(await r1.Content.ReadAsStringAsync()).RootElement.GetProperty("client_id").GetString()!;
        }

        using (var r2 = await noRedirectHttp.PostAsync(
            "/oauth/register",
            new StringContent($$$"""{"client_name":"{{{longName}}}","redirect_uris":["https://client.example/cb"]}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Created, r2.StatusCode);
            clientId2 = JsonDocument.Parse(await r2.Content.ReadAsStringAsync()).RootElement.GetProperty("client_id").GetString()!;
        }

        Assert.NotEqual(clientId1, clientId2);
        Assert.Equal(32, clientId1.Split('-')[^1].Length);

        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-edgecaseverifier99";
        var challengeHash = System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var codeChallenge = Convert.ToBase64String(challengeHash).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        // 4. OpenIddict rejects unknown client_id and unregistered redirect_uri on /oauth/authorize
        using (var unknownClient = await noRedirectHttp.GetAsync(
            $"/oauth/authorize?response_type=code&client_id=unknown-client&redirect_uri={Uri.EscapeDataString("https://client.example/cb")}&code_challenge={codeChallenge}&code_challenge_method=S256"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknownClient.StatusCode);
        }

        using (var wrongRedirect = await noRedirectHttp.GetAsync(
            $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(clientId1)}&redirect_uri={Uri.EscapeDataString("https://evil.example/cb")}&code_challenge={codeChallenge}&code_challenge_method=S256"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrongRedirect.StatusCode);
        }

        // 5. Forged cross-site POST /oauth/authorize without anti-forgery token is rejected (401)
        using (var csrfAttempt = await noRedirectHttp.PostAsync("/oauth/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId1,
            ["redirect_uri"] = "https://client.example/cb",
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["decision"] = "approve",
        })))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, csrfAttempt.StatusCode);
        }

        // 6. Punycode IDN host stays ASCII Punycode (https://xn--ursor-0ye.com) on consent page with IDN badge
        using (var punyReg = await noRedirectHttp.PostAsync(
            "/oauth/register",
            new StringContent("""{"client_name":"Cursor","redirect_uris":["https://xn--ursor-0ye.com/cb"]}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Created, punyReg.StatusCode);
            var punyClientId = JsonDocument.Parse(await punyReg.Content.ReadAsStringAsync()).RootElement.GetProperty("client_id").GetString()!;
            using var punyConsent = await opNoRedirectHttp.GetAsync(
                $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(punyClientId)}&redirect_uri={Uri.EscapeDataString("https://xn--ursor-0ye.com/cb")}&code_challenge={codeChallenge}&code_challenge_method=S256");
            Assert.Equal(HttpStatusCode.OK, punyConsent.StatusCode);
            var punyHtml = await punyConsent.Content.ReadAsStringAsync();
            Assert.Contains("https://xn--ursor-0ye.com", punyHtml);
            Assert.Contains("IDN / Punycode domain", punyHtml);
        }

        // 7. Approve clientId1 and verify omitted redirect_uri, mismatched redirect_uri, wrong PKCE verifier, and 5x concurrent exchange race
        string authCode;
        using (var approveResp = await opNoRedirectHttp.PostAsync("/oauth/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId1,
            ["redirect_uri"] = "https://client.example/cb",
            ["state"] = "s1",
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["decision"] = "approve",
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, approveResp.StatusCode);
            authCode = System.Web.HttpUtility.ParseQueryString(approveResp.Headers.Location!.Query)["code"]!;
        }

        using (var omittedRedirect = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId1,
            ["code"] = authCode,
            ["code_verifier"] = verifier,
        })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, omittedRedirect.StatusCode);
        }

        using (var mismatchedRedirect = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId1,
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
            ["client_id"] = clientId1,
            ["code"] = authCode,
            ["code_verifier"] = "wrong-verifier-value-that-is-at-least-43-characters-long-12345",
            ["redirect_uri"] = "https://client.example/cb",
        })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badVerifier.StatusCode);
        }

        // Note: OpenIddict marks an authorization code revoked upon a failed redemption attempt (OAuth 2.1 security best practice!),
        // so mint a fresh code to test the 5-way concurrent exchange race!
        string raceCode;
        using (var approveRace = await opNoRedirectHttp.PostAsync("/oauth/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId1,
            ["redirect_uri"] = "https://client.example/cb",
            ["state"] = "race",
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["decision"] = "approve",
        })))
        {
            raceCode = System.Web.HttpUtility.ParseQueryString(approveRace.Headers.Location!.Query)["code"]!;
        }

        var raceStatuses = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var resp = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = clientId1,
                ["code"] = raceCode,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = "https://client.example/cb",
            }));
            return resp.StatusCode;
        }));
        Assert.Equal(1, raceStatuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(4, raceStatuses.Count(s => s == HttpStatusCode.BadRequest));

        await using (var db = pg.CreateDbContext())
        {
            var singleScope = await db.Scopes.SingleAsync();
            Assert.Equal($"{longName} (https://client.example)", singleScope.Label);
        }

        // 8. Cursor pinned custom-scheme PKCE flow + Lead scope revocation + Deny returning error=access_denied
        OAuthTokenResponse cursorLeadTok;
        using (var cursorApprove = await opNoRedirectHttp.PostAsync("/oauth/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = cursorClientId,
            ["redirect_uri"] = "cursor://anysphere.cursor-mcp/oauth/callback",
            ["state"] = "cur-1",
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["decision"] = "approve",
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, cursorApprove.StatusCode);
            var cursorLoc = cursorApprove.Headers.Location!.ToString();
            Assert.StartsWith("cursor://anysphere.cursor-mcp/oauth/callback?", cursorLoc);
            var cursorCode = System.Web.HttpUtility.ParseQueryString(new Uri(cursorLoc).Query)["code"]!;

            using var cursorTok = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = cursorClientId,
                ["code"] = cursorCode,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = "cursor://anysphere.cursor-mcp/oauth/callback",
            }));
            cursorTok.EnsureSuccessStatusCode();
            cursorLeadTok = (await cursorTok.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse))!;
        }

        // Revoking the Lead scope immediately invalidates both its OpenIddict token and capability URL (/mcp/lead/k/<token>)!
        using (var revokeScopeResp = await opNoRedirectHttp.PostAsync($"/api/operator/scopes/{cursorLeadTok.SubjectId}/revoke", null))
        {
            revokeScopeResp.EnsureSuccessStatusCode();
        }

        using (var revokedCapResp = await noRedirectHttp.GetAsync($"/mcp/lead/k/{cursorLeadTok.AccessToken}"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, revokedCapResp.StatusCode);
        }

        // Minted direct capability URLs (lbr_l_*) are also revoked by /api/operator/scopes/{id}/revoke
        using (var mintResp = await opNoRedirectHttp.PostAsJsonAsync(
            "/api/operator/scopes/mint-lead",
            new MintLeadScopeRequest("revocable-cap"),
            LandbridgeJsonContext.Default.MintLeadScopeRequest))
        {
            mintResp.EnsureSuccessStatusCode();
            var minted = (await mintResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.MintLeadScopeResponse))!;
            using (var revokeMinted = await opNoRedirectHttp.PostAsync($"/api/operator/scopes/{minted.ScopeId}/revoke", null))
            {
                revokeMinted.EnsureSuccessStatusCode();
            }

            using var afterMintedRevoke = await noRedirectHttp.GetAsync($"/mcp/lead/k/{minted.AccessToken}");
            Assert.Equal(HttpStatusCode.Unauthorized, afterMintedRevoke.StatusCode);
        }

        using (var denyResp = await opNoRedirectHttp.PostAsync("/oauth/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId1,
            ["redirect_uri"] = "https://client.example/cb",
            ["state"] = "deny-state",
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["decision"] = "deny",
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, denyResp.StatusCode);
            var denyQuery = System.Web.HttpUtility.ParseQueryString(denyResp.Headers.Location!.Query);
            Assert.Equal("access_denied", denyQuery["error"]);
            Assert.Equal("deny-state", denyQuery["state"]);
        }

        // 9. Form-urlencoded POST /oauth/device defaults to runner, strips U+2028/bidi spoofing from label, and supports OpenIddict token revocation
        DeviceAuthStartResponse formStarted;
        using (var formDeviceResp = await noRedirectHttp.PostAsync("/oauth/device", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["label"] = "form-worker\u2028\u202EApprove lead (AAAA-BBBB)",
            ["os"] = "linux",
            ["arch"] = "arm64",
            ["capabilities"] = """{"acp":{"harnesses":["codex"]}}""",
        })))
        {
            formDeviceResp.EnsureSuccessStatusCode();
            formStarted = (await formDeviceResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.DeviceAuthStartResponse))!;
        }

        // GET /oauth/verify renders the sanitized label without U+2028 or U+202E
        using (var verifyPage = await opNoRedirectHttp.GetAsync($"/oauth/verify?user_code={Uri.EscapeDataString(formStarted.UserCode)}"))
        {
            Assert.Equal(HttpStatusCode.OK, verifyPage.StatusCode);
            var verifyHtml = await verifyPage.Content.ReadAsStringAsync();
            Assert.Contains("form-worker Approve lead (AAAA-BBBB)", verifyHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("\u2028", verifyHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", verifyHtml, StringComparison.Ordinal);
        }

        using (var approveFormRunner = await opNoRedirectHttp.PostAsync("/oauth/verify", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user_code"] = formStarted.UserCode,
            ["decision"] = "approve",
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, approveFormRunner.StatusCode);
        }

        OAuthTokenResponse runnerTok;
        using (var formTokenResp = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["device_code"] = formStarted.DeviceCode,
        })))
        {
            formTokenResp.EnsureSuccessStatusCode();
            runnerTok = (await formTokenResp.Content.ReadFromJsonAsync(LandbridgeJsonContext.Default.OAuthTokenResponse))!;
            Assert.Equal("runner", runnerTok.Scope);
        }

        await using (var db = pg.CreateDbContext())
        {
            var runner = await db.Runners.SingleAsync();
            Assert.Equal("form-worker Approve lead (AAAA-BBBB)", runner.Label);
            Assert.DoesNotContain("\u2028", runner.Label, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", runner.Label, StringComparison.Ordinal);
            Assert.Equal("linux", runner.Os);
            Assert.Equal("arm64", runner.Arch);
            Assert.Contains("codex", runner.Capabilities, StringComparison.Ordinal);
        }

        // Valid runner reference token authenticates cleanly before revocation
        using (var activeOutbox = new HttpRequestMessage(HttpMethod.Post, "/runner/outbox")
        {
            Content = new StringContent("""{"ack_up_to_seq":0,"events":[]}""", Encoding.UTF8, "application/json"),
        })
        {
            activeOutbox.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runnerTok.AccessToken);
            using var activeResp = await noRedirectHttp.SendAsync(activeOutbox);
            activeResp.EnsureSuccessStatusCode();
        }

        // Revoking the runner revokes its OpenIddict reference access token immediately!
        using (var revokeResp = await opNoRedirectHttp.PostAsync($"/api/operator/runners/{runnerTok.SubjectId}/revoke", null))
        {
            revokeResp.EnsureSuccessStatusCode();
        }

        using (var revokedOutbox = new HttpRequestMessage(HttpMethod.Post, "/runner/outbox")
        {
            Content = new StringContent("""{"ack_up_to_seq":0,"events":[]}""", Encoding.UTF8, "application/json"),
        })
        {
            revokedOutbox.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runnerTok.AccessToken);
            using var outResp = await noRedirectHttp.SendAsync(revokedOutbox);
            Assert.Equal(HttpStatusCode.Unauthorized, outResp.StatusCode);
        }

        // Replay of the already-redeemed device_code is rejected with 400 BadRequest and does NOT provision a duplicate runner!
        using (var deviceReplayResp = await noRedirectHttp.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["device_code"] = formStarted.DeviceCode,
        })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, deviceReplayResp.StatusCode);
        }

        await using (var db = pg.CreateDbContext())
        {
            Assert.Equal(1, await db.Runners.CountAsync());
        }

        // 10. Unauthenticated POST /oauth/verify returns 401 (no user_code existence oracle);
        //     authenticated POST /oauth/verify with an invalid user_code returns 400 BadRequest
        using (var unauthVerify = await noRedirectHttp.PostAsync("/oauth/verify", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user_code"] = "0000-0000-0000",
            ["decision"] = "approve",
        })))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthVerify.StatusCode);
        }

        using (var badVerifyGet = await opNoRedirectHttp.GetAsync("/oauth/verify?user_code=0000-0000-0000"))
        {
            Assert.Equal(HttpStatusCode.OK, badVerifyGet.StatusCode);
            var badVerifyHtml = await badVerifyGet.Content.ReadAsStringAsync();
            Assert.Contains("Invalid or expired verification code.", badVerifyHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("Confirm Device Pairing", badVerifyHtml, StringComparison.Ordinal);
        }

        using (var badVerify = await opNoRedirectHttp.PostAsync("/oauth/verify", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user_code"] = "0000-0000-0000",
            ["decision"] = "approve",
        })))
        {
            Assert.Equal(HttpStatusCode.Conflict, badVerify.StatusCode);
        }

        // 11. When OperatorPassphrase is configured, even loopback GET /oauth/verify & /oauth/authorize redirect to /oauth/login
        await using var passphraseServer = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
            ["Landbridge:OperatorPassphrase"] = "correct-horse-battery-staple",
        });
        var passCookies = new CookieContainer();
        using var passBrowser = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, CookieContainer = passCookies, UseCookies = true })
        {
            BaseAddress = new Uri(passphraseServer.BaseUrl),
        };

        using (var unauthVerify = await passBrowser.GetAsync("/oauth/verify"))
        {
            Assert.Equal(HttpStatusCode.Redirect, unauthVerify.StatusCode);
            Assert.StartsWith("/oauth/login?", unauthVerify.Headers.Location?.ToString());
        }

        string loginHtml;
        using (var loginGet = await passBrowser.GetAsync("/oauth/login?returnUrl=%2Foauth%2Fverify"))
        {
            Assert.Equal(HttpStatusCode.OK, loginGet.StatusCode);
            loginHtml = await loginGet.Content.ReadAsStringAsync();
        }

        var loginCsrf = Regex.Match(loginHtml, """name="(__RequestVerificationToken)"\s+value="([^"]+)""");
        Assert.True(loginCsrf.Success);

        using (var loginPost = await passBrowser.PostAsync("/oauth/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            [loginCsrf.Groups[1].Value] = loginCsrf.Groups[2].Value,
            ["returnUrl"] = "/oauth/verify",
            ["secret"] = "correct-horse-battery-staple",
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, loginPost.StatusCode);
            Assert.Equal("/oauth/verify", loginPost.Headers.Location?.ToString());
        }

        using (var authedVerify = await passBrowser.GetAsync("/oauth/verify"))
        {
            Assert.Equal(HttpStatusCode.OK, authedVerify.StatusCode);
        }

        // 12. start_lead_pairing with forged Host: 127.0.0.1:9 still calls this process's own /oauth/device (no Host-header SSRF!)
        using (var forgedHostHttp = new HttpClient(new HostOverrideHandler("127.0.0.1:9")))
        {
            var forgedTransport = new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = new Uri($"{server.BaseUrl}/mcp/connect"),
                    TransportMode = HttpTransportMode.StreamableHttp,
                },
                forgedHostHttp,
                ownsHttpClient: false);
            await using var forgedMcp = await McpClient.CreateAsync(forgedTransport);
            var forgedPairing = await forgedMcp.CallToolAsync("landbridge_start_lead_pairing", new Dictionary<string, object?>
            {
                ["label"] = "host-header-probe",
            });
            using var forgedDoc = JsonDocument.Parse(TextOf(forgedPairing));
            Assert.False(string.IsNullOrWhiteSpace(forgedDoc.RootElement.GetProperty("device_code").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(forgedDoc.RootElement.GetProperty("user_code").GetString()));
        }

        // 13. Loopback + loopback Host is STILL redirected to /oauth/login whenever OperatorApiKey is set (protects TCP tunnels & nginx proxy_pass);
        //     only when BOTH OperatorApiKey and OperatorPassphrase are unset does direct loopback + loopback Host get the no-login shortcut!
        using (var loopbackVerifyWithApiKey = await noRedirectHttp.GetAsync("/oauth/verify"))
        {
            Assert.Equal(HttpStatusCode.Redirect, loopbackVerifyWithApiKey.StatusCode);
            Assert.StartsWith("/oauth/login?", loopbackVerifyWithApiKey.Headers.Location?.ToString());
        }

        using (var loopbackAuthzWithApiKey = await noRedirectHttp.GetAsync(
            $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(clientId1)}&redirect_uri={Uri.EscapeDataString("https://client.example/cb")}&code_challenge={codeChallenge}&code_challenge_method=S256"))
        {
            Assert.Equal(HttpStatusCode.Redirect, loopbackAuthzWithApiKey.StatusCode);
            Assert.StartsWith("/oauth/login?", loopbackAuthzWithApiKey.Headers.Location?.ToString());
        }

        await using (var zeroSecretServer = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
        }))
        {
            using var localHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(zeroSecretServer.BaseUrl) };
            using var directVerify = await localHttp.GetAsync("/oauth/verify");
            Assert.Equal(HttpStatusCode.OK, directVerify.StatusCode);

            using var tunnelHttp = new HttpClient(new HostOverrideHandler("tunnel.example", allowAutoRedirect: false)) { BaseAddress = new Uri(zeroSecretServer.BaseUrl) };
            using var tunVerify = await tunnelHttp.GetAsync("/oauth/verify");
            Assert.Equal(HttpStatusCode.Redirect, tunVerify.StatusCode);
            Assert.StartsWith("/oauth/login?", tunVerify.Headers.Location?.ToString());
        }

        // 14. Authorization request containing ?decision=deny in query string does NOT poison the Approve button submit!
        var decisionCookies = new CookieContainer();
        using (var decisionBrowser = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, CookieContainer = decisionCookies, UseCookies = true })
        {
            BaseAddress = new Uri(server.BaseUrl),
        })
        {
            await SignInOperatorBrowserAsync(decisionBrowser, OperatorKey, "/oauth/verify");
            using var getWithDecision = await decisionBrowser.GetAsync(
                $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(clientId1)}&redirect_uri={Uri.EscapeDataString("https://client.example/cb")}&state=dec-ok&code_challenge={codeChallenge}&code_challenge_method=S256&decision=deny");
            Assert.Equal(HttpStatusCode.OK, getWithDecision.StatusCode);
            var formHtml = await getWithDecision.Content.ReadAsStringAsync();
            Assert.DoesNotContain("<input type=\"hidden\" name=\"decision\"", formHtml, StringComparison.Ordinal);

            var decCsrf = Regex.Match(formHtml, """name="(__RequestVerificationToken)"\s+value="([^"]+)""");
            Assert.True(decCsrf.Success);

            using var postDecision = await decisionBrowser.PostAsync("/oauth/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                [decCsrf.Groups[1].Value] = decCsrf.Groups[2].Value,
                ["response_type"] = "code",
                ["client_id"] = clientId1,
                ["redirect_uri"] = "https://client.example/cb",
                ["state"] = "dec-ok",
                ["code_challenge"] = codeChallenge,
                ["code_challenge_method"] = "S256",
                ["decision"] = "approve",
            }));
            Assert.Equal(HttpStatusCode.Redirect, postDecision.StatusCode);
            var decQuery = System.Web.HttpUtility.ParseQueryString(postDecision.Headers.Location!.Query);
            Assert.False(string.IsNullOrEmpty(decQuery["code"]));
            Assert.Null(decQuery["error"]);
        }

        // 15. Public /oauth/device endpoint enforces rate limiting (429 TooManyRequests), even if caller spoofs X-Landbridge-Internal-Loopback
        await using var rateLimitedServer = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
            ["Landbridge:OAuthRateLimitPerMinute"] = "2",
        });
        using (var rlHttp = new HttpClient { BaseAddress = new Uri(rateLimitedServer.BaseUrl) })
        {
            rlHttp.DefaultRequestHeaders.TryAddWithoutValidation("X-Landbridge-Internal-Loopback", "1");
            using var r1 = await rlHttp.PostAsync("/oauth/device", new FormUrlEncodedContent(new Dictionary<string, string> { ["label"] = "rl-1" }));
            using var r2 = await rlHttp.PostAsync("/oauth/device", new FormUrlEncodedContent(new Dictionary<string, string> { ["label"] = "rl-2" }));
            using var r3 = await rlHttp.PostAsync("/oauth/device", new FormUrlEncodedContent(new Dictionary<string, string> { ["label"] = "rl-3" }));
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, r3.StatusCode);
        }

        // 16. Unused dynamic client registrations (clientId2 — never authorized) are pruned while built-in & active clients remain
        var spServices = new ServiceCollection()
            .AddDbContextFactory<LandbridgeDbContext>(opts =>
                opts.UseNpgsql(pg.ConnectionString)
                    .UseSnakeCaseNamingConvention()
                    .UseOpenIddict())
            .AddScoped(sp => sp.GetRequiredService<IDbContextFactory<LandbridgeDbContext>>().CreateDbContext());
        spServices.AddOpenIddict()
            .AddCore(opts => opts.UseEntityFrameworkCore().UseDbContext<LandbridgeDbContext>());
        await using (var sp = spServices.BuildServiceProvider())
        await using (var scope = sp.CreateAsyncScope())
        {
            var appMgr = scope.ServiceProvider.GetRequiredService<OpenIddict.Abstractions.IOpenIddictApplicationManager>();
            Assert.NotNull(await appMgr.FindByClientIdAsync(clientId2));

            var futureThreshold = DateTimeOffset.UtcNow.AddMinutes(5);
            await Landbridge.Server.Services.OnboardingService.PruneStaleOAuthArtifactsAsync(
                scope.ServiceProvider,
                tokenThreshold: DateTimeOffset.UtcNow.AddMinutes(-5),
                unusedClientThreshold: futureThreshold);

            Assert.Null(await appMgr.FindByClientIdAsync(clientId2));
            Assert.NotNull(await appMgr.FindByClientIdAsync(Landbridge.Server.Services.OnboardingService.BuiltInDeviceClientId));
            Assert.NotNull(await appMgr.FindByClientIdAsync(clientId1));
        }
    }

    [SkippableFact]
    public async Task SchemaMigration_UpgradesLegacyPreOpenIddictDatabase()
    {
        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        await using (var db = pg.CreateDbContext())
        {
            var openIddictTables = db.Model.GetEntityTypes()
                .Where(e => e.Name.Contains("OpenIddict", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.GetTableName()!)
                .Distinct()
                .ToList();
            Assert.NotEmpty(openIddictTables);

            // Simulate an existing pre-OpenIddict database where core tables exist (so EnsureCreatedAsync returns false),
            // OpenIddict tables do not exist yet, and legacy device_authorizations / oauth_clients tables are present.
            foreach (var tbl in openIddictTables)
            {
                var dropSql = "DROP TABLE IF EXISTS \"" + tbl.Replace("\"", "\"\"", StringComparison.Ordinal) + "\" CASCADE;";
                await db.Database.ExecuteSqlRawAsync(dropSql);
            }

            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS device_authorizations (id uuid PRIMARY KEY);
                CREATE TABLE IF NOT EXISTS oauth_clients (client_id text PRIMARY KEY);
                """);

            // Upgrade once, then run again to verify full idempotency on already-upgraded databases.
            await LandbridgeDbContext.InitializeSchemaAsync(db);
            await LandbridgeDbContext.InitializeSchemaAsync(db);

            var appTable = openIddictTables.First(t => t.Contains("application", StringComparison.OrdinalIgnoreCase));
            var appRegclass = $"public.\"{appTable}\"";
            var hasOpenIddictApps = await db.Database
                .SqlQuery<bool>($"SELECT to_regclass({appRegclass}) IS NOT NULL AS \"Value\"")
                .SingleAsync();
            var hasLegacyDeviceAuth = await db.Database
                .SqlQueryRaw<bool>("SELECT to_regclass('public.device_authorizations') IS NOT NULL AS \"Value\"")
                .SingleAsync();

            Assert.True(hasOpenIddictApps);
            Assert.False(hasLegacyDeviceAuth);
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
                    {"device_code":"dc_1","user_code":"ABCD-1234","verification_uri":"http://localhost/oauth/verify","verification_uri_complete":"http://localhost/oauth/verify?user_code=ABCD-1234","expires_in":30,"interval":1}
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
                ? JsonResponse(HttpStatusCode.OK, """{"device_code":"dc_2","user_code":"DENY-1234","verification_uri":"http://localhost/oauth/verify","verification_uri_complete":"http://localhost/oauth/verify?user_code=DENY-1234","expires_in":30,"interval":1}""")
                : JsonResponse(HttpStatusCode.BadRequest, """{"error":"access_denied"}""")));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Landbridge.Runner.DeviceAuthCli.AuthorizeInteractiveAsync(
                deniedHttp, "http://localhost:5050", "runner", "box", null, TextWriter.Null, CancellationToken.None));

        using var expiredHttp = new HttpClient(new StubHandler(req =>
            req.RequestUri!.AbsolutePath.EndsWith("/oauth/device", StringComparison.Ordinal)
                ? JsonResponse(HttpStatusCode.OK, """{"device_code":"dc_3","user_code":"EXPR-1234","verification_uri":"http://localhost/oauth/verify","verification_uri_complete":"http://localhost/oauth/verify?user_code=EXPR-1234","expires_in":30,"interval":1}""")
                : JsonResponse(HttpStatusCode.BadRequest, """{"error":"expired_token"}""")));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            Landbridge.Runner.DeviceAuthCli.AuthorizeInteractiveAsync(
                expiredHttp, "http://localhost:5050", "runner", "box", null, TextWriter.Null, CancellationToken.None));

        static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    [SkippableFact]
    public async Task RunnerIdentityAndLabel_AreServerAuthoritative_AndOmittedFromStoredCredentials()
    {
        var tempDir = Directory.CreateTempSubdirectory("landbridge-runner-creds-").FullName;
        try
        {
            Landbridge.Runner.RunnerStateStore.SaveCredentials(
                tempDir,
                new Landbridge.Runner.StoredRunnerCredentials("tok_abc", "https://api.example"));

            var rawCredsJson = await File.ReadAllTextAsync(Path.Combine(tempDir, "credentials.json"));
            using (var doc = JsonDocument.Parse(rawCredsJson))
            {
                Assert.False(doc.RootElement.TryGetProperty("label", out _));
                Assert.False(doc.RootElement.TryGetProperty("runner_id", out _));
                Assert.Equal(2, doc.RootElement.EnumerateObject().Count());
                Assert.Equal("tok_abc", doc.RootElement.GetProperty("access_token").GetString());
                Assert.Equal("https://api.example", doc.RootElement.GetProperty("server_url").GetString());
            }

            // Strict v2 schema: unknown/unmapped fields (such as "runner_id" or "label") are rejected
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "credentials.json"),
                $$$"""{"runner_id":"{{{Guid.NewGuid()}}}","access_token":"tok_bad","server_url":"https://api.example","label":"unexpected"}""");
            Assert.ThrowsAny<JsonException>(() => Landbridge.Runner.RunnerStateStore.TryLoadCredentials(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        // CLI option semantics: LANDBRIDGE_RUNNER_NAME is strictly an enrollment default and never triggers a post-enrollment rename,
        // whereas an explicit --name flag does.
        var envOnlyOpts = Landbridge.Runner.RunnerStateStore.ParseUpArgs(
            [],
            k => k == "LANDBRIDGE_RUNNER_NAME" ? "env-default-box" : null);
        Assert.Equal("env-default-box", envOnlyOpts.ResolveEnrollmentLabel("host-fallback"));
        Assert.Null(envOnlyOpts.ResolvePostEnrollmentLabelOverride());

        var explicitFlagOpts = Landbridge.Runner.RunnerStateStore.ParseUpArgs(
            ["--name", "  explicit-cli-box  "],
            k => k == "LANDBRIDGE_RUNNER_NAME" ? "env-default-box" : null);
        Assert.Equal("explicit-cli-box", explicitFlagOpts.ResolveEnrollmentLabel("host-fallback"));
        Assert.Equal("explicit-cli-box", explicitFlagOpts.ResolvePostEnrollmentLabelOverride());

        Skip.IfNot(pg.Available, pg.SkipReason);
        await pg.ResetAsync();

        await using var server = await StartRealHostAsync<ServerHost>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:landbridge"] = pg.ConnectionString,
            ["Landbridge:OperatorApiKey"] = OperatorKey,
        });

        using var opHttp = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
        opHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorKey);
        using var anonHttp = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

        var (runnerId, runnerToken) = await CompleteDeviceFlowAsync(anonHttp, "runner", "initial-box", opHttp);

        using var busHttp = new HttpClient { BaseAddress = new Uri(server.BaseUrl.TrimEnd('/') + "/") };

        // 1. Connecting with ONLY the access_token resolves both runner_id and authoritative label from the server
        await using (var readOnlyBus = new Landbridge.Runner.RunnerBusClient(busHttp, runnerToken, []))
        {
            var initialServerLabel = await readOnlyBus.SyncInitialStateAsync(CancellationToken.None);
            Assert.Equal("initial-box", initialServerLabel);
            Assert.Equal(runnerId, readOnlyBus.AuthoritativeRunnerId);
        }

        // 2. Connecting with initialLabelOverride (--name) updates the server once, and later server-side operator renames win!
        await using (var namedBus = new Landbridge.Runner.RunnerBusClient(
            busHttp, runnerToken, [], initialLabelOverride: "cli-renamed-box"))
        {
            var updatedLabel = await namedBus.SyncInitialStateAsync(CancellationToken.None);
            Assert.Equal("cli-renamed-box", updatedLabel);
            Assert.Equal(runnerId, namedBus.AuthoritativeRunnerId);

            using (var renameResp = await opHttp.PostAsJsonAsync(
                $"/api/operator/runners/{runnerId}/label",
                new UpdateRunnerLabelRequest("operator-authoritative-box"),
                LandbridgeJsonContext.Default.UpdateRunnerLabelRequest))
            {
                renameResp.EnsureSuccessStatusCode();
            }

            // Subsequent sync from the same running client must NOT overwrite the operator's server-side rename!
            var postOperatorRename = await namedBus.SyncInitialStateAsync(CancellationToken.None);
            Assert.Equal("operator-authoritative-box", postOperatorRename);
            Assert.Equal("operator-authoritative-box", namedBus.AuthoritativeLabel);
        }
    }

    [Fact]
    public async Task RunnerHarnessConfig_NeverAutoDetectsPath_ValidatesExecutables_AndPreservesLastValidMapOnReloadErrors()
    {
        var tempDir = Directory.CreateTempSubdirectory("landbridge-runner-harnesses-").FullName;
        var fakePathDir = Directory.CreateTempSubdirectory("landbridge-fake-path-").FullName;
        try
        {
            // Place real executable files in fakePathDir ("claude-agent-acp", "opencode") and in tempDir/bin
            var pathClaude = Path.Combine(fakePathDir, OperatingSystem.IsWindows() ? "claude-agent-acp.exe" : "claude-agent-acp");
            var pathOpencode = Path.Combine(fakePathDir, OperatingSystem.IsWindows() ? "opencode.exe" : "opencode");
            await File.WriteAllTextAsync(pathClaude, "#!/bin/sh\nexit 0\n");
            await File.WriteAllTextAsync(pathOpencode, "#!/bin/sh\nexit 0\n");

            var localBinDir = Directory.CreateDirectory(Path.Combine(tempDir, "bin")).FullName;
            var explicitClaude = Path.Combine(localBinDir, OperatingSystem.IsWindows() ? "claude-agent-acp.exe" : "claude-agent-acp");
            await File.WriteAllTextAsync(explicitClaude, "#!/bin/sh\nexit 0\n");

            var warnings = new List<string>();
            var reloader = Landbridge.Runner.RunnerHarnessReloader.LoadInitial(
                tempDir,
                warnings.Add,
                pathEnvOverride: fakePathDir);

            // 1. Without runner.json, LoadInitial warns and advertises ZERO harnesses even though claude-agent-acp & opencode exist on PATH!
            Assert.Empty(reloader.Current);
            Assert.Contains(warnings, w => w.Contains("No runner.json found", StringComparison.Ordinal));

            var transport = new Landbridge.Acp.CompositeAcpTransport(h => reloader.ReloadSafe().GetValueOrDefault(h));
            await using var acpModule = new Landbridge.Acp.AcpRunnerModule(
                transport,
                () => reloader.ReloadSafe());

            var initialCaps = acpModule.GetCapabilities();
            Assert.Equal(0, initialCaps.GetProperty("harnesses").GetArrayLength());

            var missingEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                transport.ConnectAsync(new Landbridge.Acp.AcpTransportTarget("claude", tempDir), CancellationToken.None));
            Assert.Contains("configured in runner.json", missingEx.Message, StringComparison.Ordinal);

            // 2. Malformed JSON throws JsonException on direct/startup load
            await File.WriteAllTextAsync(Path.Combine(tempDir, "runner.json"), "{ broken json");
            Assert.ThrowsAny<JsonException>(() =>
                Landbridge.Runner.RunnerHarnessReloader.LoadInitial(tempDir, pathEnvOverride: fakePathDir));

            // 3. Valid runner.json with comments + trailing commas loads real executables (both rooted path & bare command resolved on PATH)
            //    while warning & skipping placeholder paths ("/full/path/to/codex-acp") and blank argv entries!
            warnings.Clear();
            var escapedClaude = explicitClaude.Replace("\\", "\\\\", StringComparison.Ordinal);
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "runner.json"),
                $$$"""
                {
                  // Agent-generated runner.json with comments & trailing commas
                  "harnesses": {
                    "claude": { "command": ["{{{escapedClaude}}}", "--model", "claude-opus-4-6",] },
                    "opencode": { "command": ["opencode", "acp",] },
                    "placeholder_broken": { "command": ["/full/path/to/codex-acp"] },
                    "ignored_empty": { "command": [] },
                    "ignored_blank": { "command": ["   "] },
                  },
                }
                """);

            var loaded = reloader.ReloadSafe();
            Assert.Equal(2, loaded.Count);
            Assert.Equal([explicitClaude, "--model", "claude-opus-4-6"], loaded["claude"].Command);
            Assert.Equal([pathOpencode, "acp"], loaded["opencode"].Command);
            Assert.Contains(warnings, w => w.Contains("placeholder_broken", StringComparison.Ordinal));
            Assert.Contains(warnings, w => w.Contains("ignored_empty", StringComparison.Ordinal));
            Assert.Contains(warnings, w => w.Contains("ignored_blank", StringComparison.Ordinal));

            // Subsequent capability heartbeats against an unchanged runner.json do NOT re-spam skip warnings!
            var warningCountAfterFirstLoad = warnings.Count;
            var liveCaps = acpModule.GetCapabilities();
            Assert.Equal(warningCountAfterFirstLoad, warnings.Count);

            var advertised = liveCaps.GetProperty("harnesses").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Assert.Contains("claude", advertised);
            Assert.Contains("opencode", advertised);
            Assert.Equal(2, advertised.Length);

            // Windows CreateProcessW normalization:
            // - Extensionless rooted path rewrites to .exe so CreateProcessW launches it directly
            // - npm .cmd shim rewrites to ["cmd.exe", "/d", "/c", "<shim.cmd>", ...args]
            var winExe = Path.Combine(localBinDir, "win-agent.exe");
            var winExtensionless = Path.Combine(localBinDir, "win-agent");
            var winCmdShim = Path.Combine(localBinDir, "opencode.cmd");
            await File.WriteAllTextAsync(winExe, "MZ");
            await File.WriteAllTextAsync(winCmdShim, "@echo off\r\n");

            Assert.True(Landbridge.Runner.RunnerStateStore.TryNormalizeLaunchableArgv(
                [winExtensionless, "--stdio"],
                out var normalizedWinExe,
                isWindowsOverride: true));
            Assert.Equal([winExe, "--stdio"], normalizedWinExe);

            Assert.True(Landbridge.Runner.RunnerStateStore.TryNormalizeLaunchableArgv(
                [winCmdShim, "acp"],
                out var normalizedWinCmd,
                isWindowsOverride: true));
            Assert.Equal(4 + 1, normalizedWinCmd.Count);
            Assert.EndsWith("cmd.exe", normalizedWinCmd[0], StringComparison.OrdinalIgnoreCase);
            Assert.Equal(["/d", "/c", winCmdShim, "acp"], normalizedWinCmd.Skip(1).ToArray());

            // 4. Reload resilience: malformed JSON, missing file (atomic delete-and-replace), {}, and {"harnesses": null}
            //    all preserve the last valid harness configuration instead of dropping capabilities!
            await File.WriteAllTextAsync(Path.Combine(tempDir, "runner.json"), "{ truncated");
            Assert.Equal(2, reloader.ReloadSafe().Count);

            File.Delete(Path.Combine(tempDir, "runner.json"));
            Assert.Equal(2, reloader.ReloadSafe().Count);

            await File.WriteAllTextAsync(Path.Combine(tempDir, "runner.json"), "{}");
            Assert.Equal(2, reloader.ReloadSafe().Count);

            await File.WriteAllTextAsync(Path.Combine(tempDir, "runner.json"), """{"harnesses": null}""");
            Assert.Equal(2, reloader.ReloadSafe().Count);

            // 5. Explicitly writing {"harnesses": {}} clears the live set intentionally and logs a warning
            warnings.Clear();
            await File.WriteAllTextAsync(Path.Combine(tempDir, "runner.json"), """{"harnesses": {}}""");
            Assert.Empty(reloader.ReloadSafe());
            Assert.Contains(warnings, w => w.Contains("zero valid harnesses", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
            Directory.Delete(fakePathDir, recursive: true);
        }
    }

    [Fact]
    public async Task RunnerProfileConfig_InjectsEnvSubstitutionsTelemetryWorkRoot_AndRejectsReservedVariables()
    {
        var tempDir = Directory.CreateTempSubdirectory("landbridge-profile-cfg-").FullName;
        var customBinDir = Directory.CreateTempSubdirectory("landbridge-custom-bin-").FullName;
        var workParentDir = Directory.CreateTempSubdirectory("landbridge-work-parent-").FullName;
        var workRootDir = Path.Combine(workParentDir, "scratch");
        var namedTargetDir = Path.Combine(workParentDir, "explicit-target-dir");
        var priorScrubbedVar = Environment.GetEnvironmentVariable("SCRUBBED_HOST_KEY");
        Environment.SetEnvironmentVariable("SCRUBBED_HOST_KEY", "inherited-from-parent-process");
        try
        {
            // Create a real cross-platform script in customBinDir (NOT in base PATH — resolved ONLY via runner.json env.PATH!)
            var scriptName = OperatingSystem.IsWindows() ? "dump-acp-env.cmd" : "dump-acp-env";
            var scriptPath = Path.Combine(customBinDir, scriptName);
            if (OperatingSystem.IsWindows())
            {
                await File.WriteAllTextAsync(
                    scriptPath,
                    "@echo off\r\ntype nul > spawned-here.marker\r\necho ARG1=%~1\r\nset\r\n");
            }
            else
            {
                await File.WriteAllTextAsync(
                    scriptPath,
                    "#!/bin/sh\n: > spawned-here.marker\nprintf 'ARG1=%s\\n' \"$1\"\nenv\n");
                File.SetUnixFileMode(
                    scriptPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            // 1. Validation: attempting to set reserved LANDBRIDGE_* variables in machine env, profile env, or telemetry.env fails load
            foreach (var reserved in new[]
            {
                "LANDBRIDGE_WORKER_TOKEN",
                "LANDBRIDGE_SESSION_ID",
                "LANDBRIDGE_RUNNER_ID",
                "LANDBRIDGE_MCP_URL",
                "LANDBRIDGE_TRACEPARENT",
            })
            {
                await File.WriteAllTextAsync(
                    Path.Combine(tempDir, "runner.json"),
                    $$$"""{"env":{"{{{reserved}}}":"spoof"},"harnesses":{}}""");
                Assert.ThrowsAny<JsonException>(() => Landbridge.Runner.RunnerStateStore.LoadRuntimeConfig(tempDir, out _));
            }

            // Invalid heartbeat_seconds / wind_down_seconds / unmapped keys also fail load
            await File.WriteAllTextAsync(Path.Combine(tempDir, "runner.json"), """{"heartbeat_seconds":0,"harnesses":{}}""");
            Assert.ThrowsAny<JsonException>(() => Landbridge.Runner.RunnerStateStore.LoadRuntimeConfig(tempDir, out _));
            await File.WriteAllTextAsync(Path.Combine(tempDir, "runner.json"), """{"unknown_field":123,"harnesses":{}}""");
            Assert.ThrowsAny<JsonException>(() => Landbridge.Runner.RunnerStateStore.LoadRuntimeConfig(tempDir, out _));

            var escapedBinDir = customBinDir.Replace("\\", "\\\\", StringComparison.Ordinal);
            var sep = Path.PathSeparator;

            // 2. Canonical v2 runner.json:
            //    - work_root using {env:TEST_WORK_PARENT}/scratch
            //    - deferred {work_dir} spawn token in command[0] is NOT falsely rejected at load time
            //    - omitted wind_down_seconds leaves WindDown null (keeps fast 3s default)
            //    - SCRUBBED_HOST_KEY: null genuinely removes a variable inherited from the parent OS process
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "runner.json"),
                $$$"""
                {
                  "work_root": "{env:TEST_WORK_PARENT}/scratch",
                  "heartbeat_seconds": 12.5,
                  "env": {
                    "PATH": "{{{escapedBinDir}}}{{{sep}}}{env:PATH}",
                    "MACHINE_SHARED": "from-machine",
                    "OVERRIDDEN_KEY": "machine-default"
                  },
                  "harnesses": {
                    "minimal": {
                      "command": ["{{{scriptName}}}"]
                    },
                    "deferred_spawn": {
                      "command": ["{work_dir}/custom-agent", "--stdio"]
                    },
                    "dumper": {
                      "command": ["{{{scriptName}}}", "--session={session_id}"],
                      "env": {
                        "OVERRIDDEN_KEY": "profile-winner",
                        "SCRUBBED_HOST_KEY": null,
                        "API_PASSTHROUGH": "{env:TEST_HOST_API_KEY}",
                        "TEMPLATE_CHECK": "{runner_id}|{mcp_url}|{worker_token}|{work_dir}"
                      },
                      "auth_method": "api-key",
                      "config_options": { "model": "anthropic/claude-sonnet-4-5" },
                      "session_mode": "approve",
                      "wind_down_seconds": 18,
                      "telemetry": {
                        "otel": true,
                        "endpoint": "http://127.0.0.1:4318",
                        "env": { "CLAUDE_CODE_ENABLE_TELEMETRY": "1" }
                      }
                    }
                  }
                }
                """);

            var hostEnv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH"),
                ["TEST_WORK_PARENT"] = workParentDir,
                ["TEST_HOST_API_KEY"] = "sk-live-secret-999",
                ["OTEL_RESOURCE_ATTRIBUTES"] = "deployment.environment=staging",
            };

            var runtime = Landbridge.Runner.RunnerStateStore.LoadRuntimeConfig(
                tempDir,
                out bool hasExplicit,
                pathEnvOverride: Environment.GetEnvironmentVariable("PATH"),
                getHostEnv: k => hostEnv.GetValueOrDefault(k));

            Assert.True(hasExplicit);
            Assert.Equal(TimeSpan.FromSeconds(12.5), runtime.HeartbeatInterval);
            Assert.Equal(3, runtime.Profiles.Count);
            Assert.Null(runtime.Profiles["minimal"].WindDown);
            Assert.Equal(["{work_dir}/custom-agent", "--stdio"], runtime.Profiles["deferred_spawn"].Command);

            var profile = runtime.Profiles["dumper"];
            Assert.Equal("api-key", profile.AuthMethod);
            Assert.Equal("approve", profile.SessionMode);
            Assert.Equal(TimeSpan.FromSeconds(18), profile.WindDown);
            Assert.Equal("anthropic/claude-sonnet-4-5", profile.ConfigOptions!["model"]);

            // 3. Spawn child process via CompositeAcpTransport with Cwd: "/" (matching SessionOrchestratorService's default placeholder!)
            var sessionId = Guid.NewGuid();
            var runnerId = Guid.NewGuid();
            var spawnCtx = new Landbridge.Acp.AcpSpawnContext(
                SessionId: sessionId,
                RunnerId: runnerId,
                ResolvedWorkDir: string.Empty,
                WorkerMcpUrl: "https://plane.example/mcp/worker",
                WorkerToken: "lbr_w_token_xyz",
                ResumeRef: "res_1",
                Traceparent: "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");

            var transport = new Landbridge.Acp.CompositeAcpTransport(
                h => runtime.Profiles.GetValueOrDefault(h),
                getHostEnv: k => hostEnv.GetValueOrDefault(k));

            await using var stream = await transport.ConnectAsync(
                new Landbridge.Acp.AcpTransportTarget(
                    "dumper",
                    Cwd: "/",
                    Profile: profile,
                    SpawnContext: spawnCtx),
                CancellationToken.None);

            using var reader = new StreamReader(stream.Incoming, Encoding.UTF8, leaveOpen: true);
            var dumpText = await reader.ReadToEndAsync();
            var lines = dumpText
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => l.Split('=', 2))
                .Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase);

            var expectedSessionWorkDir = Path.GetFullPath(Path.Combine(workRootDir, sessionId.ToString("D")));
            Assert.True(Directory.Exists(expectedSessionWorkDir));
            Assert.True(File.Exists(Path.Combine(expectedSessionWorkDir, "spawned-here.marker")));
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(expectedSessionWorkDir);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode);
            }

            Assert.Equal($"--session={sessionId:D}", lines["ARG1"]);
            Assert.Equal("from-machine", lines["MACHINE_SHARED"]);
            Assert.Equal("profile-winner", lines["OVERRIDDEN_KEY"]);
            Assert.False(lines.ContainsKey("SCRUBBED_HOST_KEY"));
            Assert.Equal("sk-live-secret-999", lines["API_PASSTHROUGH"]);
            Assert.Equal($"{runnerId:D}|https://plane.example/mcp/worker|lbr_w_token_xyz|{expectedSessionWorkDir}", lines["TEMPLATE_CHECK"]);

            // Authoritative LANDBRIDGE_* stamps
            Assert.Equal(sessionId.ToString("D"), lines["LANDBRIDGE_SESSION_ID"]);
            Assert.Equal(runnerId.ToString("D"), lines["LANDBRIDGE_RUNNER_ID"]);
            Assert.Equal("lbr_w_token_xyz", lines["LANDBRIDGE_WORKER_TOKEN"]);
            Assert.Equal("https://plane.example/mcp/worker", lines["LANDBRIDGE_MCP_URL"]);
            Assert.Equal("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01", lines["LANDBRIDGE_TRACEPARENT"]);

            // Vendor-neutral OTel + harness opt-in + preserved operator OTEL_RESOURCE_ATTRIBUTES
            Assert.Equal("http://127.0.0.1:4318", lines["OTEL_EXPORTER_OTLP_ENDPOINT"]);
            Assert.Equal("http/protobuf", lines["OTEL_EXPORTER_OTLP_PROTOCOL"]);
            Assert.Equal("otlp", lines["OTEL_METRICS_EXPORTER"]);
            Assert.Equal("otlp", lines["OTEL_LOGS_EXPORTER"]);
            Assert.Equal("1", lines["CLAUDE_CODE_ENABLE_TELEMETRY"]);
            Assert.Contains("deployment.environment=staging", lines["OTEL_RESOURCE_ATTRIBUTES"], StringComparison.Ordinal);
            Assert.Contains($"landbridge.session_id={sessionId:D},landbridge.runner_id={runnerId:D}", lines["OTEL_RESOURCE_ATTRIBUTES"], StringComparison.Ordinal);

            // 4. Explicit named absolute Cwd that does not exist yet is created and used (not replaced by scratch dir),
            //    and relative work_root always returns an absolute path and stays idempotent on second resolution!
            Assert.False(Directory.Exists(namedTargetDir));
            var resolvedExplicit = Landbridge.Acp.AcpSpawnEnvironment.ResolveWorkDir(
                namedTargetDir,
                profile.WorkRoot,
                sessionId,
                k => hostEnv.GetValueOrDefault(k));
            Assert.Equal(Path.GetFullPath(namedTargetDir), resolvedExplicit);
            Assert.True(Directory.Exists(namedTargetDir));

            var prevCwd = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = workParentDir;
                var canonicalParent = Environment.CurrentDirectory;
                var firstRel = Landbridge.Acp.AcpSpawnEnvironment.ResolveWorkDir("/", "rel-work", sessionId);
                Assert.True(Path.IsPathRooted(firstRel));
                Assert.Equal(Path.GetFullPath(Path.Combine(canonicalParent, "rel-work", sessionId.ToString("D"))), firstRel);
                var secondRel = Landbridge.Acp.AcpSpawnEnvironment.ResolveWorkDir(firstRel, "rel-work", sessionId);
                Assert.Equal(firstRel, secondRel);
            }
            finally
            {
                Environment.CurrentDirectory = prevCwd;
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("SCRUBBED_HOST_KEY", priorScrubbedVar);
            Directory.Delete(tempDir, recursive: true);
            Directory.Delete(customBinDir, recursive: true);
            Directory.Delete(workParentDir, recursive: true);
        }
    }

    [Fact]
    public async Task AcpRunnerModule_AppliesLazyAuthConfigOptionsSessionModeAndPromptOverrides()
    {
        await using var fakeAcp = await FakeRemoteAcpServer.StartAsync();
        fakeAcp.RequiredAuthMethod = "api-key";
        fakeAcp.DeclaredAuthMethods = ["api-key", "chat-gpt"];
        fakeAcp.AdvertisedSelectOptions = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["model"] = ["opencode/big-pickle", "anthropic/claude-sonnet-4-5"],
        };
        fakeAcp.AdvertisedModes = ["auto", "approve", "chat"];

        var emittedEvents = new System.Collections.Concurrent.ConcurrentQueue<(string Type, JsonElement Payload)>();
        var runnerId = Guid.NewGuid();
        var moduleCtx = new CapturingModuleContext(runnerId, (type, payload) => emittedEvents.Enqueue((type, payload.Clone())));

        var profiles = new Dictionary<string, Landbridge.Acp.AcpHarnessProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["codex-missing-auth"] = new("codex-missing-auth", ["unused"]),
            ["configured-agent"] = new(
                Name: "configured-agent",
                Command: ["unused"],
                AuthMethod: "api-key",
                ConfigOptions: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["model"] = "anthropic/claude-sonnet-4-5",
                    ["unadvertised_option"] = "ignored-safely",
                },
                SessionMode: "approve",
                Prompt: "Opening turn for {session_id} on {runner_id}",
                FollowUp: "Wake-up turn for {session_id}"),
        };

        var transport = new Landbridge.Acp.CompositeAcpTransport(h => profiles.GetValueOrDefault(h));
        await using var acpModule = new Landbridge.Acp.AcpRunnerModule(transport, () => profiles);

        // 1. Missing auth_method when agent refuses session/new with -32000 faults with clear error naming declared methods
        var unauthSessionId = Guid.NewGuid();
        var badStart = new AcpStartPayload(
            unauthSessionId,
            "codex-missing-auth",
            Environment.CurrentDirectory,
            ResumeRef: null,
            WorkerMcpUrl: "",
            WorkerToken: "",
            RemoteEndpointUrl: fakeAcp.EndpointWsUrl);
        await acpModule.HandleEnvelopeAsync(
            new RunnerEnvelope(
                1,
                Guid.NewGuid(),
                runnerId,
                "to_runner",
                "acp",
                "acp.start",
                JsonSerializer.SerializeToElement(badStart, LandbridgeJsonContext.Default.AcpStartPayload),
                null,
                DateTimeOffset.UtcNow),
            moduleCtx,
            CancellationToken.None);

        var faultEvent = await WaitForAsync(
            () => Task.FromResult(emittedEvents
                .Where(e => e.Type == "acp.state")
                .Select(e => JsonSerializer.Deserialize(e.Payload, LandbridgeJsonContext.Default.AcpStateEvent)!)
                .FirstOrDefault(s => s.SessionId == unauthSessionId && s.ObservedState == "faulted")),
            s => s is not null);
        Assert.Contains("auth_method", faultEvent!.Error, StringComparison.Ordinal);
        Assert.Contains("api-key, chat-gpt", faultEvent.Error, StringComparison.Ordinal);

        // 2. Profile with auth_method + config_options + session_mode + prompt/follow_up overrides completes handshake & both turns!
        var okSessionId = Guid.NewGuid();
        var wakePayload = new AcpWakePayload(
            okSessionId,
            "configured-agent",
            Environment.CurrentDirectory,
            ResumeRef: null,
            WorkerMcpUrl: "",
            WorkerToken: "",
            RemoteEndpointUrl: fakeAcp.EndpointWsUrl);
        var wakeJson = JsonSerializer.SerializeToElement(wakePayload, LandbridgeJsonContext.Default.AcpWakePayload);

        await acpModule.HandleEnvelopeAsync(
            new RunnerEnvelope(2, Guid.NewGuid(), runnerId, "to_runner", "acp", "acp.wake", wakeJson, null, DateTimeOffset.UtcNow),
            moduleCtx,
            CancellationToken.None);

        await WaitForAsync(
            () => Task.FromResult(fakeAcp.ReceivedDoorbellPrompts.Count),
            count => count >= 1);

        Assert.Equal(["api-key"], fakeAcp.AuthenticatedMethods.ToArray());
        Assert.Equal("anthropic/claude-sonnet-4-5", fakeAcp.PinnedConfigOptions["model"]);
        Assert.False(fakeAcp.PinnedConfigOptions.ContainsKey("unadvertised_option"));
        Assert.Equal("approve", fakeAcp.AppliedSessionMode);

        // Second wake uses follow_up override instead of opening prompt!
        await acpModule.HandleEnvelopeAsync(
            new RunnerEnvelope(3, Guid.NewGuid(), runnerId, "to_runner", "acp", "acp.wake", wakeJson, null, DateTimeOffset.UtcNow),
            moduleCtx,
            CancellationToken.None);

        var prompts = await WaitForAsync(
            () => Task.FromResult(fakeAcp.ReceivedDoorbellPrompts.ToArray()),
            arr => arr.Length >= 2);

        Assert.Equal($"Opening turn for {okSessionId:D} on {runnerId:D}", prompts[0]);
        Assert.Equal($"Wake-up turn for {okSessionId:D}", prompts[1]);

        // 3. Stop followed immediately by a new wake on the same sessionId awaits predecessor teardown
        //    and does NOT emit a stale "stopped" state over the live replacement session!
        var stopJson = JsonSerializer.SerializeToElement(
            new AcpStopPayload(okSessionId),
            LandbridgeJsonContext.Default.AcpStopPayload);
        await acpModule.HandleEnvelopeAsync(
            new RunnerEnvelope(4, Guid.NewGuid(), runnerId, "to_runner", "acp", "acp.stop", stopJson, null, DateTimeOffset.UtcNow),
            moduleCtx,
            CancellationToken.None);
        await acpModule.HandleEnvelopeAsync(
            new RunnerEnvelope(5, Guid.NewGuid(), runnerId, "to_runner", "acp", "acp.wake", wakeJson, null, DateTimeOffset.UtcNow),
            moduleCtx,
            CancellationToken.None);

        await WaitForAsync(
            () => Task.FromResult(fakeAcp.ReceivedDoorbellPrompts.Count),
            count => count >= 3);

        var okSessionStates = emittedEvents
            .Where(e => e.Type == "acp.state")
            .Select(e => JsonSerializer.Deserialize(e.Payload, LandbridgeJsonContext.Default.AcpStateEvent)!)
            .Where(s => s.SessionId == okSessionId)
            .Select(s => s.ObservedState)
            .ToArray();
        Assert.DoesNotContain("stopped", okSessionStates);
        Assert.Equal("idle", okSessionStates[^1]);
    }

    private sealed class CapturingModuleContext(Guid runnerId, Action<string, JsonElement> onEmit) : IModuleContext
    {
        public Guid RunnerId => runnerId;

        public ValueTask EmitAsync(string type, JsonElement payload, string? traceparent = null, CancellationToken ct = default)
        {
            onEmit(type, payload);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class HostOverrideHandler(string hostHeader, bool allowAutoRedirect = true)
        : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = allowAutoRedirect })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Host = hostHeader;
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static async Task SignInOperatorBrowserAsync(HttpClient browserHttp, string secret, string returnUrl)
    {
        string loginHtml;
        using (var loginGet = await browserHttp.GetAsync($"/oauth/login?returnUrl={Uri.EscapeDataString(returnUrl)}"))
        {
            Assert.Equal(HttpStatusCode.OK, loginGet.StatusCode);
            loginHtml = await loginGet.Content.ReadAsStringAsync();
        }

        var csrf = Regex.Match(loginHtml, """name="(__RequestVerificationToken)"\s+value="([^"]+)""");
        Assert.True(csrf.Success);

        using var loginPost = await browserHttp.PostAsync("/oauth/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            [csrf.Groups[1].Value] = csrf.Groups[2].Value,
            ["returnUrl"] = returnUrl,
            ["secret"] = secret,
        }));
        Assert.Equal(HttpStatusCode.Redirect, loginPost.StatusCode);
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
        int? fixedPort = null,
        IReadOnlyDictionary<string, string?>? env = null,
        string environment = "Development")
        where TEntryPoint : class
    {
        var port = fixedPort ?? PostgresTestFixture.FreePort();
        var baseUrl = $"http://127.0.0.1:{port}";

        var args = new List<string> { $"--urls={baseUrl}", $"--environment={environment}" };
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
        var hostTask = LaunchWithGracefulStopAsync<TEntryPoint>(args.ToArray(), env, cts.Token);
        await WaitForHealthAsync(baseUrl);
        return new RunningKestrelHost(baseUrl, cts, hostTask);
    }

    private static async Task LaunchWithGracefulStopAsync<TEntryPoint>(
        string[] args,
        IReadOnlyDictionary<string, string?>? env,
        CancellationToken stopToken)
    {
        // Host via dotnet process of the compiled assembly so static builders/ports never collide!
        var dllPath = typeof(TEntryPoint).Assembly.Location;
        var psi = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (env is not null)
        {
            foreach (var (k, v) in env)
            {
                if (v is null)
                {
                    psi.Environment.Remove(k);
                }
                else
                {
                    psi.Environment[k] = v;
                }
            }
        }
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
