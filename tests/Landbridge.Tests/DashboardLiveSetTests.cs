using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using ElectricSql;
using Landbridge.Contracts;
using Landbridge.Dashboard.Components.Pages;
using Landbridge.Dashboard.Components.Shared;
using Landbridge.Dashboard.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Landbridge.Tests;

public sealed class DashboardLiveSetTests : IAsyncDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly FakeElectricShapeHandler _electricHandler = new();
    private readonly FakeOperatorApiHandler _apiHandler = new();
    private readonly ElectricClient _electricClient;

    public DashboardLiveSetTests()
    {
        var electricHttp = new HttpClient(_electricHandler)
        {
            BaseAddress = new Uri("http://electric.test"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _electricClient = new ElectricClient(
            electricHttp,
            new ElectricClientOptions
            {
                BaseUri = new Uri("http://electric.test"),
                TypeInfoResolver = LandbridgeJsonContext.Default,
            });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Landbridge:OperatorApiKey"] = "test-key",
                ["Landbridge:PublicServerUrl"] = "https://landbridge.example",
            })
            .Build();

        var apiHttp = new HttpClient(_apiHandler) { BaseAddress = new Uri("http://server.test") };
        _ctx.Services.AddSingleton<IConfiguration>(config);
        _ctx.Services.AddSingleton<IElectricClient>(_electricClient);
        _ctx.Services.AddSingleton(new ServerApiClient(apiHttp, config));
        _ctx.Services.AddDashboardLiveSet();
    }

    [Fact]
    public async Task Topology_AttentionBadge_AndOptimisticScopeRevoke_HandOffAcrossTxIdFence()
    {
        var now = DateTimeOffset.UtcNow;
        var scopeId = Guid.NewGuid();
        var runnerId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var attId = Guid.NewGuid();
        var previewId = Guid.NewGuid();
        var tunnelId = Guid.NewGuid();

        _electricHandler.SeedTable("scopes", [new ScopeShapeRow(scopeId, "prod-lead", null, now, null)], LandbridgeJsonContext.Default.ScopeShapeRow);
        _electricHandler.SeedTable("runners", [new RunnerShapeRow(runnerId, "daemon", "mac-worker", "osx", "arm64", null, true, now, null, now)], LandbridgeJsonContext.Default.RunnerShapeRow);
        _electricHandler.SeedTable("sessions", [new SessionShapeRow(sessionId, scopeId, runnerId, null, "claude", "/repo", "fix-bug", "running", "busy", null, null, null, 10, 20, null, null, now, now)], LandbridgeJsonContext.Default.SessionShapeRow);
        _electricHandler.SeedTable("attention_items", [new AttentionItemShapeRow(attId, scopeId, runnerId, sessionId, "permission_request", "open", "Allow bash", null, null, null, now, null)], LandbridgeJsonContext.Default.AttentionItemShapeRow);
        _electricHandler.SeedTable("telemetry_spans", [new TelemetrySpanShapeRow("sp1", "tr1", null, scopeId, runnerId, sessionId, "server", "lead:prod", "session:fix", "prompt", "Server", now.AddMinutes(-1), 25, "Ok", null)], LandbridgeJsonContext.Default.TelemetrySpanShapeRow);
        _electricHandler.SeedTable("previews", [new PreviewShapeRow(previewId, scopeId, runnerId, sessionId, 3000, "demo-app", true, "open", now, null)], LandbridgeJsonContext.Default.PreviewShapeRow);
        _electricHandler.SeedTable("tunnels", [new TunnelShapeRow(tunnelId, scopeId, runnerId, sessionId, previewId, 8080, "open", now, null)], LandbridgeJsonContext.Default.TunnelShapeRow);

        var badge = _ctx.Render<AttentionBadge>();
        badge.WaitForAssertion(() => Assert.Contains(">1</span>", badge.Markup), TimeSpan.FromSeconds(5));

        var cut = _ctx.Render<Topology>();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Scope: prod-lead", cut.Markup);
            Assert.Contains("mac-worker", cut.Markup);
            Assert.Contains("fix-bug", cut.Markup);
            Assert.Contains("lead:prod → session:fix", cut.Markup);
            Assert.Contains("preview:demo-app → port 3000", cut.Markup);
        }, TimeSpan.FromSeconds(5));

        // Optimistic scope revocation hides the scope immediately while awaiting txid 101 from Electric.
        _apiHandler.NextTxId = 101;
        cut.Find("button.danger").Click();
        Assert.DoesNotContain("Scope: prod-lead", cut.Markup);

        var db = _ctx.Services.GetRequiredService<DashboardDb>();
        Assert.Equal(1, db.Scopes.PendingCount);

        // Deliver the Postgres commit with txid 101 -> fence resolves and pending count drops to 0 cleanly.
        _electricHandler.PushUpsert(
            "scopes",
            new ScopeShapeRow(scopeId, "prod-lead", null, now, now),
            LandbridgeJsonContext.Default.ScopeShapeRow,
            txid: 101);

        await WaitForConditionAsync(() => db.Scopes.PendingCount == 0);
        Assert.DoesNotContain("Scope: prod-lead", cut.Markup);
        Assert.Contains($"/api/operator/scopes/{scopeId}/revoke", _apiHandler.Requests);
    }

    [Fact]
    public async Task Runners_SuppressesHeartbeatRenders_AndOptimisticallyRevokesRunner()
    {
        var now = DateTimeOffset.UtcNow;
        var runnerId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        using var capsDoc = JsonDocument.Parse("""{"acp":{"harnesses":["claude","codex"]},"tunnel":{}}""");
        var caps = capsDoc.RootElement.Clone();

        _electricHandler.SeedTable("runners", [new RunnerShapeRow(runnerId, "daemon", "alpha-box", "linux", "x64", null, true, now, caps, now)], LandbridgeJsonContext.Default.RunnerShapeRow);
        _electricHandler.SeedTable("sessions", [new SessionShapeRow(sessionId, Guid.NewGuid(), runnerId, null, "claude", "/src", "work", "running", "busy", null, null, null, 1, 2, null, null, now, now)], LandbridgeJsonContext.Default.SessionShapeRow);

        var cut = _ctx.Render<Runners>();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("alpha-box", cut.Markup);
            Assert.Contains("online", cut.Markup);
            Assert.Contains("claude", cut.Markup);
            Assert.Contains("codex", cut.Markup);
            Assert.Contains("tunnel", cut.Markup);
            Assert.Contains("Active sessions: <strong>1</strong>", cut.Markup);
        }, TimeSpan.FromSeconds(5));

        var rendersBeforeHeartbeat = cut.RenderCount;

        // Heartbeat updating only LastSeenAt (and token count updates on running session) must NOT re-render /runners!
        _electricHandler.PushUpsert(
            "runners",
            new RunnerShapeRow(runnerId, "daemon", "alpha-box", "linux", "x64", null, true, now.AddSeconds(30), caps, now),
            LandbridgeJsonContext.Default.RunnerShapeRow,
            txid: 200);
        _electricHandler.PushUpsert(
            "sessions",
            new SessionShapeRow(sessionId, Guid.NewGuid(), runnerId, null, "claude", "/src", "work", "running", "busy", null, null, null, 500, 900, 0.05m, null, now, now.AddSeconds(30)),
            LandbridgeJsonContext.Default.SessionShapeRow,
            txid: 201);

        await Task.Delay(80);
        Assert.Equal(rendersBeforeHeartbeat, cut.RenderCount);

        // Clicking Revoke flips online -> offline optimistically and settles when txid 202 arrives.
        _apiHandler.NextTxId = 202;
        cut.Find("button.danger").Click();
        Assert.Contains("offline", cut.Markup);

        var db = _ctx.Services.GetRequiredService<DashboardDb>();
        Assert.Equal(1, db.Runners.PendingCount);

        _electricHandler.PushUpsert(
            "runners",
            new RunnerShapeRow(runnerId, "daemon", "alpha-box", "linux", "x64", null, false, now.AddSeconds(31), caps, now),
            LandbridgeJsonContext.Default.RunnerShapeRow,
            txid: 202);

        await WaitForConditionAsync(() => db.Runners.PendingCount == 0);
        Assert.Contains("offline", cut.Markup);
    }

    [Fact]
    public async Task SessionDetail_SwitchesLiveIndexesAcrossRouteParameters_AndOptimisticallyStopsSession()
    {
        var now = DateTimeOffset.UtcNow;
        var runnerId = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();

        _electricHandler.SeedTable("runners", [new RunnerShapeRow(runnerId, "daemon", "studio-node", "osx", "arm64", null, true, now, null, now)], LandbridgeJsonContext.Default.RunnerShapeRow);
        _electricHandler.SeedTable(
            "sessions",
            [
                new SessionShapeRow(s1, Guid.NewGuid(), runnerId, null, "claude", "/one", "session-one", "running", "busy", null, "1. Ship it", now, 100, 50, 0.0123m, null, now, now),
                new SessionShapeRow(s2, Guid.NewGuid(), runnerId, null, "codex", "/two", "session-two", "running", "idle", null, null, null, 10, 5, null, null, now, now),
            ],
            LandbridgeJsonContext.Default.SessionShapeRow);
        _electricHandler.SeedTable(
            "session_messages",
            [
                new SessionMessageShapeRow(1, Guid.NewGuid(), s1, "lead", "prompt", "hello session one", null, null, now, now),
                new SessionMessageShapeRow(2, Guid.NewGuid(), s2, "worker", "report", "done session two", null, null, now, null),
            ],
            LandbridgeJsonContext.Default.SessionMessageShapeRow);
        _electricHandler.SeedTable(
            "telemetry_spans",
            [
                new TelemetrySpanShapeRow("span-a", "tr-a", null, null, runnerId, s1, "acp", "a", "b", "tool:bash", "Internal", now, 42, "Ok", null),
            ],
            LandbridgeJsonContext.Default.TelemetrySpanShapeRow);

        var cut = _ctx.Render<SessionDetail>(p => p.Add(x => x.Id, s1));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("session-one", cut.Markup);
            Assert.Contains("studio-node", cut.Markup);
            Assert.Contains("hello session one", cut.Markup);
            Assert.DoesNotContain("done session two", cut.Markup);
            Assert.Contains("tool:bash", cut.Markup);
        }, TimeSpan.FromSeconds(5));

        // Switching route parameter Id switches LiveIndex groups immediately with zero loading flash.
        cut.Render(p => p.Add(x => x.Id, s2));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("session-two", cut.Markup);
            Assert.Contains("done session two", cut.Markup);
            Assert.DoesNotContain("hello session one", cut.Markup);
            Assert.DoesNotContain("Syncing…", cut.Markup);
        }, TimeSpan.FromSeconds(5));

        // Stop session optimistically hides Stop button and flips state to stopped, then settles on txid 303.
        _apiHandler.NextTxId = 303;
        cut.Find("button.danger").Click();
        Assert.DoesNotContain("Stop Session", cut.Markup);

        var db = _ctx.Services.GetRequiredService<DashboardDb>();
        Assert.Equal(1, db.Sessions.PendingCount);

        _electricHandler.PushUpsert(
            "sessions",
            new SessionShapeRow(s2, Guid.NewGuid(), runnerId, null, "codex", "/two", "session-two", "stopped", "stopped", null, null, null, 10, 5, null, null, now, now.AddSeconds(1)),
            LandbridgeJsonContext.Default.SessionShapeRow,
            txid: 303);

        await WaitForConditionAsync(() => db.Sessions.PendingCount == 0);
    }

    [Fact]
    public async Task Settings_And_Attention_RenderAndRollBackFailedMutationCleanly()
    {
        var now = DateTimeOffset.UtcNow;
        var attId = Guid.NewGuid();
        _electricHandler.SeedTable("system_settings", [], LandbridgeJsonContext.Default.SystemSettingShapeRow);
        _electricHandler.SeedTable("attention_items", [new AttentionItemShapeRow(attId, null, null, null, "worker_question", "open", "Which branch?", null, null, null, now, null)], LandbridgeJsonContext.Default.AttentionItemShapeRow);

        var settingsCut = _ctx.Render<Settings>();
        settingsCut.WaitForAssertion(() => Assert.Contains("(unset — always Ask)", settingsCut.Markup), TimeSpan.FromSeconds(5));

        // Optimistic insert of webhook setting + txid 404 handoff.
        _apiHandler.NextTxId = 404;
        settingsCut.Find("input").Change("http://classifier:5310/classify");
        settingsCut.Find("button.primary").Click();
        Assert.Contains("http://classifier:5310/classify", settingsCut.Markup);

        _electricHandler.PushUpsert(
            "system_settings",
            new SystemSettingShapeRow(DashboardTables.ClassifierWebhookSettingKey, "http://classifier:5310/classify", now),
            LandbridgeJsonContext.Default.SystemSettingShapeRow,
            txid: 404);

        var db = _ctx.Services.GetRequiredService<DashboardDb>();
        await WaitForConditionAsync(() => db.SystemSettings.PendingCount == 0);

        // Failing API call rolls back optimistic clear and surfaces MutationError.
        _apiHandler.FailNextWith = HttpStatusCode.InternalServerError;
        settingsCut.FindAll("button")[1].Click(); // Clear
        settingsCut.WaitForAssertion(() =>
        {
            Assert.Contains("http://classifier:5310/classify", settingsCut.Markup);
            Assert.Contains("Action failed:", settingsCut.Markup);
        }, TimeSpan.FromSeconds(5));

        var attentionCut = _ctx.Render<Attention>();
        attentionCut.WaitForAssertion(() => Assert.Contains("Which branch?", attentionCut.Markup), TimeSpan.FromSeconds(5));
    }

    public async ValueTask DisposeAsync()
    {
        await _ctx.DisposeAsync();
        await _electricClient.DisposeAsync();
        _electricHandler.Dispose();
        _apiHandler.Dispose();
    }

    private static async Task WaitForConditionAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(15);
        }

        Assert.True(condition());
    }

    private sealed class FakeOperatorApiHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();

        public ulong? NextTxId { get; set; }

        public HttpStatusCode? FailNextWith { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri?.PathAndQuery ?? "");
            if (FailNextWith is { } status)
            {
                FailNextWith = null;
                return Task.FromResult(new HttpResponseMessage(status));
            }

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            if (NextTxId is { } txid)
            {
                resp.Headers.Add(ServerApiClient.TxIdHeaderName, txid.ToString(CultureInfo.InvariantCulture));
            }

            return Task.FromResult(resp);
        }
    }

    private sealed class FakeElectricShapeHandler : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, TableFeed> _tables = new(StringComparer.Ordinal);

        public void SeedTable<TRow>(string table, IEnumerable<TRow> rows, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRow> typeInfo)
        {
            var feed = _tables.GetOrAdd(table, static t => new TableFeed(t));
            feed.SetInitial(rows, typeInfo);
        }

        public void PushUpsert<TRow>(string table, TRow row, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRow> typeInfo, ulong txid)
        {
            var feed = _tables.GetOrAdd(table, static t => new TableFeed(t));
            feed.PushUpsert(row, typeInfo, txid);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri?.Query ?? "");
            var table = query["table"] ?? throw new InvalidOperationException("Missing table query parameter.");
            var offset = query["offset"] ?? "-1";
            var isLive = string.Equals(query["live"], "true", StringComparison.OrdinalIgnoreCase);

            var feed = _tables.GetOrAdd(table, static t => new TableFeed(t));
            var (body, nextOffset) = isLive
                ? await feed.WaitNextAsync(offset, cancellationToken)
                : feed.GetInitialSnapshot();

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            response.Headers.Add("electric-handle", $"h-{table}");
            response.Headers.Add("electric-offset", nextOffset);
            response.Headers.Add("electric-schema", "{}");
            if (!isLive)
            {
                response.Headers.Add("electric-up-to-date", "");
            }
            else
            {
                response.Headers.Add("electric-cursor", "c1");
            }

            return response;
        }

        private sealed class TableFeed(string tableName)
        {
            private readonly Lock _gate = new();
            private readonly HashSet<string> _knownKeys = new(StringComparer.Ordinal);
            private readonly List<(string Offset, string Json)> _log = [];
            private List<TaskCompletionSource> _waiters = [];
            private string _initialBody = """[{"headers":{"control":"up-to-date"}}]""";
            private int _seq;

            public void SetInitial<TRow>(IEnumerable<TRow> rows, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRow> typeInfo)
            {
                lock (_gate)
                {
                    _knownKeys.Clear();
                    var items = new List<string>();
                    var idx = 0;
                    foreach (var row in rows)
                    {
                        var valJson = JsonSerializer.Serialize(row, typeInfo);
                        var key = ExtractKey(valJson, idx++);
                        _knownKeys.Add(key);
                        items.Add($$$"""{"key":"{{{tableName}}}/{{{key}}}","headers":{"operation":"insert"},"value":{{{valJson}}}}""");
                    }

                    items.Add("""{"headers":{"control":"up-to-date"}}""");
                    _initialBody = "[" + string.Join(",", items) + "]";
                }
            }

            public void PushUpsert<TRow>(TRow row, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRow> typeInfo, ulong txid)
            {
                List<TaskCompletionSource> toWake;
                lock (_gate)
                {
                    var n = ++_seq;
                    var offset = $"0_{n}";
                    var valJson = JsonSerializer.Serialize(row, typeInfo);
                    var key = ExtractKey(valJson, n);
                    var op = _knownKeys.Add(key) ? "insert" : "update";
                    var json = $$$"""[{"key":"{{{tableName}}}/{{{key}}}","headers":{"operation":"{{{op}}}","txids":[{{{txid}}}]},"value":{{{valJson}}}},{"headers":{"control":"up-to-date"}}]""";
                    _log.Add((offset, json));
                    toWake = _waiters;
                    _waiters = [];
                }

                foreach (var tcs in toWake)
                {
                    tcs.TrySetResult();
                }
            }

            public (string Body, string Offset) GetInitialSnapshot()
            {
                lock (_gate)
                {
                    var offset = _log.Count == 0 ? "0_0" : _log[^1].Offset;
                    return (_initialBody, offset);
                }
            }

            public async Task<(string Body, string Offset)> WaitNextAsync(string afterOffset, CancellationToken ct)
            {
                while (true)
                {
                    TaskCompletionSource waiter;
                    lock (_gate)
                    {
                        var idx = afterOffset == "0_0"
                            ? 0
                            : _log.FindIndex(e => e.Offset == afterOffset) + 1;
                        if (idx >= 0 && idx < _log.Count)
                        {
                            return (_log[idx].Json, _log[idx].Offset);
                        }

                        waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _waiters.Add(waiter);
                    }

                    await waiter.Task.WaitAsync(ct);
                }
            }

            private static string ExtractKey(string json, int fallback)
            {
                using var doc = JsonDocument.Parse(json);
                foreach (var propName in new[] { "id", "key", "span_id" })
                {
                    if (doc.RootElement.TryGetProperty(propName, out var prop))
                    {
                        return prop.GetString() ?? prop.GetRawText();
                    }
                }

                return fallback.ToString(CultureInfo.InvariantCulture);
            }
        }
    }
}
