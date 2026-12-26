using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using ElectricSql.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ElectricSql.AspNetCore.Tests;

public sealed class ShapeProxyTests
{
    private static readonly System.Text.Json.Serialization.Metadata.JsonTypeInfo<FakeRunnerRow> RunnerInfo = TestElectricJsonContext.Default.FakeRunnerRow;

    private static ShapeDefinition<FakeRunnerRow> Runners(string user) =>
        ShapeDefinition.ForTable("runners", "label = $1", [user], RunnerInfo);

    private static ShapeDefinition<FakeRunnerRow> IdleRunners(string user) =>
        ShapeDefinition.ForTable("runners", "label = $1 AND status = 'idle'", [user], RunnerInfo);

    private static readonly ShapeDefinition<FakeSessionRow> Sessions =
        ShapeDefinition.ForTable<FakeSessionRow>("sessions", typeInfo: TestElectricJsonContext.Default.FakeSessionRow);

    private static string UserId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();

    private static void PerUser(ElectricShapeAllowList shapes) => shapes
        .Add(Sessions)
        .Add("runners", user => Runners(UserId(user)));

    private static Dictionary<string, string> Without(Dictionary<string, string> query, params string[] keys) =>
        query.Where(kv => !keys.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);

    // ---- §5 compatibility: the proxy's upstream query equals the server-side client's ----

    public static TheoryData<int> Definitions => [0, 1, 2, 3, 4, 5, 6, 7];

    private static ShapeStreamOptions Definition(int index) => index switch
    {
        0 or 7 => new() { Table = "runners" },
        1 => new() { Table = "runners", Where = "label = $1 AND status = ANY($2)", WhereParams = ["alice", PgArray.Literal(["idle", "b,\"x\""])] },
        2 => new() { Table = "runners", Where = "activeCount > 1", Columns = ["id", "activeCount"], ColumnMapper = ColumnMapper.SnakeCamel },
        3 => new() { Table = "runners", Columns = ["id", "Order", "a\"b"] },
        4 => new() { Table = "runners", Replica = Replica.Full },
        5 => new() { Table = "runners", Log = LogMode.ChangesOnly },
        6 => new() { Table = "runners", Params = new Dictionary<string, RequestValue> { ["source_flag"] = "x", ["dynamic"] = RequestValue.From(() => "v") } },
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    [Theory]
    [MemberData(nameof(Definitions))]
    public async Task Proxy_builds_the_same_upstream_query_as_the_server_client(int index)
    {
        var definition = Definition(index);
        var clientParams = index == 7;
        await using var fixture = await ProxyFixture.StartAsync(
            shapes => shapes.Add("s", ShapeDefinition.Create(definition, RunnerInfo)),
            upstream: o =>
            {
                if (clientParams)
                {
                    o.Params["source_id"] = "cloud-source";
                }
            });

        await using (var server = fixture.ServerClient(o =>
        {
            if (clientParams)
            {
                o.Params["source_id"] = "cloud-source";
            }
        }))
        {
            await server.PreloadShapeAsync(definition, RunnerInfo).WaitAsync(TimeSpan.FromSeconds(10));
        }

        await using (var browser = fixture.BrowserClient())
        {
            await browser.PreloadShapeAsync(definition, RunnerInfo).WaitAsync(TimeSpan.FromSeconds(10));
        }

        var requests = fixture.UpstreamInitialRequests();
        Assert.Equal(2, requests.Count);
        Assert.Equal(Without(requests[0].Query, "cache-buster"), Without(requests[1].Query, "cache-buster"));
        Assert.Equal(ProxyFixture.Secret, requests[1]["secret"]);
    }

    [Fact]
    public async Task Secret_goes_in_the_configured_header_and_a_browser_secret_is_dropped()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser, upstream: o => o.SecretHeaderName = "X-Electric-Secret");
        using var browser = fixture.Browser();

        var response = await browser.GetAsync(ProxyFixture.Query(Sessions.Options, ("secret", "evil"), ("api_key", "k")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var upstream = Assert.Single(fixture.UpstreamInitialRequests());
        Assert.Null(upstream["secret"]);
        Assert.Null(upstream["api_key"]);
        Assert.Equal(ProxyFixture.Secret, upstream.Headers["X-Electric-Secret"]);
        Assert.DoesNotContain(fixture.Logs.Entries, e => e.Message.Contains(ProxyFixture.Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Resumes_a_server_side_seed_through_the_proxy()
    {
        var definition = Runners("alice");
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        ShapeSeed<FakeRunnerRow> seed;
        await using (var server = fixture.ServerClient())
        {
            var shape = await server.PreloadShapeAsync(definition.Options, RunnerInfo).WaitAsync(TimeSpan.FromSeconds(10));
            seed = shape.CreateSeed()!;
        }

        var direct = fixture.Electric.Requests.First();
        await using var browser = fixture.BrowserClient();
        using var shapeFromSeed = browser.GetShape(definition.Options, RunnerInfo, seed);
        using var subscription = shapeFromSeed.Subscribe(_ => { });
        await TestExtensions.WaitUntilAsync(() => fixture.Electric.Requests.Count(r => r["handle"] == "h1") >= 2);

        var resumed = fixture.Electric.Requests.Last(r => r["handle"] == "h1");
        Assert.Equal("0_0", resumed["offset"]);
        string[] protocol = ["offset", "handle", "live", "cursor", "cache-buster"];
        Assert.Equal(Without(direct.Query, protocol), Without(resumed.Query, protocol));
    }

    // ---- §3.4 selection ----

    [Fact]
    public async Task Unknown_or_missing_table_is_403()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        using var browser = fixture.Browser();

        var unknown = await browser.GetAsync(ProxyFixture.Query(new ShapeStreamOptions { Table = "secrets" }));
        var missing = await browser.GetAsync($"{ProxyFixture.Path}?offset=-1");
        var unknownName = await browser.GetAsync($"{ProxyFixture.Path}/secrets?offset=-1");

        Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, unknownName.StatusCode);
        Assert.Equal("application/problem+json", unknown.Content.Headers.ContentType?.MediaType);
        Assert.Contains("unknown-shape", await unknown.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(fixture.Electric.Requests);
    }

    [Fact]
    public async Task Two_shapes_on_one_table_are_told_apart_by_definition()
    {
        await using var fixture = await ProxyFixture.StartAsync(shapes => shapes
            .Add("runners", user => Runners(UserId(user)))
            .Add("idle-runners", "runners", user => IdleRunners(UserId(user))));
        using var browser = fixture.Browser("alice");

        var idle = await browser.GetAsync(ProxyFixture.Query(IdleRunners("alice").Options));
        var all = await browser.GetAsync(ProxyFixture.Query(Runners("alice").Options));

        Assert.Equal(HttpStatusCode.OK, idle.StatusCode);
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        var upstream = fixture.UpstreamInitialRequests();
        Assert.Equal("label = $1 AND status = 'idle'", upstream[0]["where"]);
        Assert.Equal("label = $1", upstream[1]["where"]);
    }

    [Fact]
    public async Task Another_users_params_are_rejected_and_logged_without_values()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        using var browser = fixture.Browser("alice");

        var response = await browser.GetAsync(ProxyFixture.Query(Runners("bob").Options));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("shape-definition-mismatch", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(fixture.Electric.Requests);
        var warning = Assert.Single(fixture.Logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("params[1]", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("bob", warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("where", "true")]
    [InlineData("columns", "\"id\"")]
    [InlineData("log", "changes_only")]
    [InlineData("replica", "full")]
    [InlineData("params[2]", "x")]
    public async Task Tampered_definition_parameters_are_rejected(string key, string value)
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        using var browser = fixture.Browser("alice");

        var response = await browser.GetAsync(ProxyFixture.Query(Runners("alice").Options, (key, value)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(fixture.Electric.Requests);
    }

    [Theory]
    [InlineData(ShapeDefinitionMismatch.Reject)]
    [InlineData(ShapeDefinitionMismatch.Ignore)]
    public async Task A_shape_that_allows_subsets_also_serves_its_changes_only_log(ShapeDefinitionMismatch mode)
    {
        await using var fixture = await ProxyFixture.StartAsync(
            shapes => shapes.Add(Sessions, o => o.Subsets = new()), proxy: o => o.DefinitionMismatch = mode);
        using var browser = fixture.Browser();

        foreach (var log in new[] { "changes_only", "full" })
        {
            var response = await browser.GetAsync(ProxyFixture.Query(Sessions.Options, ("log", log)));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(["changes_only", "full"], fixture.UpstreamInitialRequests().Select(r => r["log"]));
    }

    [Fact]
    public async Task A_changes_only_shape_never_serves_the_full_log()
    {
        await using var fixture = await ProxyFixture.StartAsync(shapes => shapes.Add(
            ShapeDefinition.Create(Sessions.Options with { Log = LogMode.ChangesOnly }, Sessions.TypeInfo), o => o.Subsets = new()));
        using var browser = fixture.Browser();

        var response = await browser.GetAsync(ProxyFixture.Query(Sessions.Options, ("log", "full")));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(fixture.Electric.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_shape_declared_changes_only_is_preferred_for_that_log(bool declaredFirst)
    {
        await using var fixture = await ProxyFixture.StartAsync(shapes =>
        {
            void Full() => shapes.Add("full", Sessions, o => o.Subsets = new());
            if (!declaredFirst) { Full(); }
            shapes.Add("changes", ShapeDefinition.Create(Sessions.Options with { Log = LogMode.ChangesOnly }, Sessions.TypeInfo), o => o.Subsets = new() { AllowWhere = false });
            if (declaredFirst) { Full(); }
        });
        using var browser = fixture.Browser();

        var response = await browser.GetAsync(ProxyFixture.Query(
            Sessions.Options, ("log", "changes_only"), ("subset__limit", "1"), ("subset__where", "true")));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode); // the changes-only entry's policy: no subset__where
    }

    [Fact]
    public async Task A_real_client_with_the_shared_definition_passes_the_check()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        await using var browser = fixture.BrowserClient("alice");

        await browser.PreloadShapeAsync(Runners("alice").Options, RunnerInfo).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("alice", Assert.Single(fixture.UpstreamInitialRequests())["params[1]"]);
    }

    [Fact]
    public async Task Ignore_mode_uses_the_servers_definition_and_selects_by_path()
    {
        await using var fixture = await ProxyFixture.StartAsync(
            shapes => shapes
                .Add("runners", user => Runners(UserId(user)))
                .Add("idle-runners", "runners", user => IdleRunners(UserId(user))),
            proxy: o => o.DefinitionMismatch = ShapeDefinitionMismatch.Ignore);
        using var browser = fixture.Browser("alice");

        var byPath = await browser.GetAsync($"{ProxyFixture.Path}/idle-runners?offset=-1&where=true&params%5B1%5D=bob");
        var ambiguous = await browser.GetAsync($"{ProxyFixture.Path}?table=runners&offset=-1");

        Assert.Equal(HttpStatusCode.OK, byPath.StatusCode);
        var upstream = Assert.Single(fixture.UpstreamInitialRequests());
        Assert.Equal("label = $1 AND status = 'idle'", upstream["where"]);
        Assert.Equal("alice", upstream["params[1]"]);
        Assert.Equal(HttpStatusCode.Forbidden, ambiguous.StatusCode);
        Assert.Contains("ambiguous-shape", await ambiguous.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ignore_mode_selects_the_only_entry_for_a_table()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser, proxy: o => o.DefinitionMismatch = ShapeDefinitionMismatch.Ignore);
        using var browser = fixture.Browser("alice");

        var response = await browser.GetAsync($"{ProxyFixture.Path}?table=runners&offset=-1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("alice", Assert.Single(fixture.UpstreamInitialRequests())["params[1]"]);
    }

    [Fact]
    public async Task Factory_denial_is_403_and_failure_is_500_without_detail()
    {
        await using var fixture = await ProxyFixture.StartAsync(shapes => shapes
            .Add("runners", user => Runners(UserId(user)))
            .Add("broken", "broken_table", ShapeFactoryThatThrows));
        using var anonymous = fixture.Browser(user: null);
        using var browser = fixture.Browser("alice");

        var denied = await anonymous.GetAsync($"{ProxyFixture.Path}/runners?offset=-1");
        var failed = await browser.GetAsync($"{ProxyFixture.Path}/broken?offset=-1");

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.DoesNotContain("database is down", await failed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains(fixture.Logs.Entries, e => e.Level == LogLevel.Error && e.Exception?.Message == "database is down");
    }

    // Cursor (PR #396, ShapeProxyHandler.cs:205): an exact match is served even if a sibling factory on the same table
    // throws or returns an invalid definition; when nothing matches and a candidate failed, the response stays 500 so
    // the client retries rather than sticking on a 403.
    [Fact]
    public async Task A_failing_sibling_keeps_an_exact_match_200_and_a_non_matching_request_500()
    {
        var calls = 0;
        await using var fixture = await ProxyFixture.StartAsync(shapes => shapes
            .Add("broken", "runners", user => { calls++; return ShapeFactoryThatThrows(user); })
            .Add("runners", user => Runners(UserId(user))));
        using var browser = fixture.Browser("alice");

        var exact = await browser.GetAsync(ProxyFixture.Query(Runners("alice").Options));
        var tampered = await browser.GetAsync(ProxyFixture.Query(Runners("bob").Options));

        Assert.Equal(HttpStatusCode.OK, exact.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, tampered.StatusCode);
        Assert.Equal(2, calls);
        var upstream = Assert.Single(fixture.Electric.Requests);
        Assert.Equal("label = $1", upstream["where"]);
        Assert.Equal("alice", upstream["params[1]"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_invalid_sibling_definition_keeps_an_exact_match_200_and_a_non_matching_request_500(bool wrongTable)
    {
        await using var fixture = await ProxyFixture.StartAsync(shapes => shapes
            .Add("invalid", "runners", _ => wrongTable
                ? ShapeDefinition.Create(new ShapeStreamOptions { Table = "sessions" }, RunnerInfo)
                : ShapeDefinition.Create(new ShapeStreamOptions { Table = "runners", Url = new Uri("http://evil.example/v1/shape") }, RunnerInfo))
            .Add("runners", user => Runners(UserId(user))));
        using var browser = fixture.Browser("alice");

        var exact = await browser.GetAsync(ProxyFixture.Query(Runners("alice").Options));
        var tampered = await browser.GetAsync(ProxyFixture.Query(Runners("bob").Options));

        Assert.Equal(HttpStatusCode.OK, exact.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, tampered.StatusCode);
        var upstream = Assert.Single(fixture.Electric.Requests);
        Assert.Equal("label = $1", upstream["where"]);
        Assert.Equal("alice", upstream["params[1]"]);
    }

    [Fact]
    public async Task A_failing_sibling_in_ignore_mode_still_makes_the_table_ambiguous()
    {
        await using var fixture = await ProxyFixture.StartAsync(
            shapes => shapes
                .Add("runners", user => Runners(UserId(user)))
                .Add("broken", "runners", ShapeFactoryThatThrows),
            proxy: o => o.DefinitionMismatch = ShapeDefinitionMismatch.Ignore);
        using var browser = fixture.Browser("alice");

        var response = await browser.GetAsync($"{ProxyFixture.Path}?table=runners&offset=-1");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("ambiguous-shape", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(fixture.Electric.Requests);
    }

    [Fact]
    public async Task A_failing_factory_for_another_table_never_runs()
    {
        var calls = 0;
        await using var fixture = await ProxyFixture.StartAsync(shapes => shapes
            .Add("runners", user => Runners(UserId(user)))
            .Add("secrets", user => { calls++; return ShapeFactoryThatThrows(user); }));
        using var browser = fixture.Browser("alice");
        using var anonymous = fixture.Browser(user: null);

        var served = await browser.GetAsync(ProxyFixture.Query(Runners("alice").Options));
        var tampered = await browser.GetAsync(ProxyFixture.Query(Runners("bob").Options));
        var denied = await anonymous.GetAsync(ProxyFixture.Query(Runners("alice").Options));
        var unknown = await browser.GetAsync($"{ProxyFixture.Path}?table=other&offset=-1");

        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, tampered.StatusCode);
        Assert.Contains("shape-definition-mismatch", await tampered.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("shape-denied", await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
        Assert.Contains("unknown-shape", await unknown.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task A_factory_returning_another_table_than_declared_is_a_500()
    {
        await using var fixture = await ProxyFixture.StartAsync(shapes => shapes.Add("sessions", user => Runners(UserId(user))));
        using var browser = fixture.Browser("alice");

        var response = await browser.GetAsync($"{ProxyFixture.Path}?table=sessions&offset=-1");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Empty(fixture.Electric.Requests);
    }

    private static ShapeDefinition<FakeRunnerRow> ShapeFactoryThatThrows(ClaimsPrincipal user) =>
        throw new InvalidOperationException("database is down");

    [Fact]
    public async Task Async_factory_gets_the_context_and_the_request_token()
    {
        CancellationToken seen = default;
        await using var fixture = await ProxyFixture.StartAsync(shapes => shapes.Add("runners", async (HttpContext context, CancellationToken ct) =>
        {
            seen = ct;
            await Task.Yield();
            return Runners(UserId(context.User));
        }));
        using var browser = fixture.Browser("alice");

        var response = await browser.GetAsync(ProxyFixture.Query(Runners("alice").Options));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(seen.CanBeCanceled);
    }

    [Fact]
    public async Task A_factory_returning_an_invalid_definition_is_500()
    {
        await using var fixture = await ProxyFixture.StartAsync(shapes => shapes.Add("runners",
            (ClaimsPrincipal _) => ShapeDefinition.Create(new ShapeStreamOptions { Table = "runners", Url = new Uri("http://elsewhere/v1/shape") }, RunnerInfo)));
        using var browser = fixture.Browser("alice");

        var response = await browser.GetAsync($"{ProxyFixture.Path}/runners?offset=-1");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Empty(fixture.Electric.Requests);
    }

    [Fact]
    public void Invalid_registrations_fail_at_mapping()
    {
        Assert.Throws<InvalidOperationException>(() => Map(s => s.Add(Sessions).Add(Sessions)));
        Assert.Throws<InvalidOperationException>(() => Map(s => s.Add(Sessions).Add("other", Sessions)));
        Assert.Throws<InvalidOperationException>(() => Map(s => s.Add("has space", Sessions)));
        Assert.Throws<InvalidOperationException>(() => Map(s => s.Add("x", ShapeDefinition.Create(new ShapeStreamOptions { Table = "t", Url = new Uri("http://e/v1/shape") }, RunnerInfo))));
        Assert.Throws<InvalidOperationException>(() => Map(s => s.Add("x", ShapeDefinition.Create(new ShapeStreamOptions { Table = "t", Columns = ["id"] }, RunnerInfo), o => o.Subsets = new())));
        Assert.Throws<InvalidOperationException>(() => Map(_ => { }));
    }

    private static void Map(Action<ElectricShapeAllowList> shapes)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddElectricSql(o => o.BaseUri = new Uri("http://localhost"));
        using var app = builder.Build();
        app.MapElectricShapes(ProxyFixture.Path, shapes);
    }

    // ---- §4 step 5: protocol parameters ----

    [Theory]
    [InlineData("offset", "1")]
    [InlineData("offset", "1_x")]
    [InlineData("offset", "_inf")]
    [InlineData("live", "yes")]
    [InlineData("live_sse", "1")]
    public async Task Invalid_protocol_values_are_400(string key, string value)
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        using var browser = fixture.Browser();

        var response = await browser.GetAsync(ProxyFixture.Query(Sessions.Options, (key, value)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fixture.Electric.Requests);
    }

    [Fact]
    public async Task Overlong_and_repeated_protocol_values_are_400()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        using var browser = fixture.Browser();

        var overlong = await browser.GetAsync(ProxyFixture.Query(Sessions.Options, ("handle", new string('h', 600))));
        var repeated = await browser.GetAsync(ProxyFixture.Query(Sessions.Options) + "&handle=a&handle=b");

        Assert.Equal(HttpStatusCode.BadRequest, overlong.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);
    }

    [Fact]
    public async Task Protocol_parameters_are_forwarded_verbatim_and_others_dropped()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        using var browser = fixture.Browser();

        await browser.GetAsync(ProxyFixture.Query(Sessions.Options,
            ("offset", "0_inf"), ("handle", "h-9"), ("cursor", "77"), ("expired_handle", "h-8"), ("cache-buster", "cb"), ("extra", "nope")));

        var upstream = Assert.Single(fixture.Electric.Requests);
        Assert.Equal("0_inf", upstream["offset"]);
        Assert.Equal("h-9", upstream["handle"]);
        Assert.Equal("77", upstream["cursor"]);
        Assert.Equal("h-8", upstream["expired_handle"]);
        Assert.Equal("cb", upstream["cache-buster"]);
        Assert.Null(upstream["extra"]);
        Assert.Contains(fixture.Logs.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("'extra'", StringComparison.Ordinal));
    }

    // ---- §6.3 subsets ----

    [Fact]
    public async Task Subsets_are_rejected_by_default()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        using var browser = fixture.Browser();

        var response = await browser.GetAsync(ProxyFixture.Query(Sessions.Options, ("subset__limit", "10")));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("subsets-not-allowed", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "subset__limit=10&subset__where=label%20%3D%20%241&subset__params=%7B%221%22%3A%22a%22%7D")]
    [InlineData(HttpStatusCode.BadRequest, "subset__where=true")]
    [InlineData(HttpStatusCode.BadRequest, "subset__limit=1001")]
    [InlineData(HttpStatusCode.BadRequest, "subset__limit=0")]
    [InlineData(HttpStatusCode.BadRequest, "subset__limit=10&subset__offset=-1")]
    [InlineData(HttpStatusCode.BadRequest, "subset__limit=10&subset__params=%5B1%5D")]
    [InlineData(HttpStatusCode.BadRequest, "subset__limit=10&subset__where_expr=%7Bnope")]
    [InlineData(HttpStatusCode.BadRequest, "subset__limit=10&subset__unknown=1")]
    [InlineData(HttpStatusCode.Forbidden, "subset__limit=10&subset__order_by=label")]
    public async Task Subset_parameters_follow_the_policy(HttpStatusCode expected, string subset)
    {
        await using var fixture = await ProxyFixture.StartAsync(shapes => shapes.Add(Sessions, o => o.Subsets = new ElectricSubsetPolicy { AllowOrderBy = false }));
        using var browser = fixture.Browser();

        var response = await browser.GetAsync(ProxyFixture.Query(Sessions.Options) + "&" + subset);

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var upstream = Assert.Single(fixture.Electric.Requests);
            Assert.Equal("10", upstream["subset__limit"]);
            Assert.Equal("label = $1", upstream["subset__where"]);
        }
    }

    [Fact]
    public async Task Post_subset_bodies_are_validated_and_reserialized()
    {
        HttpRequestSnapshot? seen = null;
        string? body = null;
        await using var fixture = await ProxyFixture.StartAsync(
            shapes => shapes
                .Add(Sessions, o => o.Subsets = new ElectricSubsetPolicy())
                .Add("runners", user => Runners(UserId(user))),
            electric: async (context, _) =>
            {
                body = await new StreamReader(context.Request.Body).ReadToEndAsync();
                seen = new HttpRequestSnapshot(context.Request.Method, [], []);
                await FakeElectric.WriteJsonAsync(context, """{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"1","xip_list":[]},"data":[]}""");
            });
        using var browser = fixture.Browser("alice");

        var ok = await browser.PostAsync(ProxyFixture.Query(Sessions.Options),
            new StringContent("""{"where":"title = $1","params":{"1":"a"},"limit":5,"order_by":"title"}""", Encoding.UTF8, "application/json"));
        var unknownField = await browser.PostAsync(ProxyFixture.Query(Sessions.Options),
            new StringContent("""{"limit":5,"columns":"secret"}""", Encoding.UTF8, "application/json"));
        var notJson = await browser.PostAsync(ProxyFixture.Query(Sessions.Options), new StringContent("limit=5", Encoding.UTF8, "text/plain"));
        var notAllowed = await browser.PostAsync(ProxyFixture.Query(Runners("alice").Options),
            new StringContent("""{"limit":5}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("POST", seen?.Method);
        var forwarded = JsonNode.Parse(body!)!.AsObject();
        Assert.Equal(5, (int)forwarded["limit"]!);
        Assert.Equal("title = $1", (string)forwarded["where"]!);
        Assert.Equal(HttpStatusCode.BadRequest, unknownField.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, notJson.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, notAllowed.StatusCode);
    }

    [Fact]
    public async Task A_real_client_fetches_a_subset_through_the_proxy()
    {
        await using var fixture = await ProxyFixture.StartAsync(
            shapes => shapes.Add(Sessions, o => o.Subsets = new ElectricSubsetPolicy()),
            electric: (context, _) => FakeElectric.WriteJsonAsync(context,
                """{"metadata":{"snapshot_mark":1,"database_lsn":"1","xmin":"1","xmax":"1","xip_list":[]},"data":[]}""",
                schema: """{"id":{"type":"uuid"},"runner_id":{"type":"uuid"},"title":{"type":"text"}}"""));
        await using var browser = fixture.BrowserClient();
        await using var stream = browser.CreateShapeStream(Sessions.Options);

        var get = await stream.FetchSnapshotAsync(new SubsetParams { Where = "title = $1", Params = ["a"], Limit = 3 });
        var post = await stream.FetchSnapshotAsync(new SubsetParams { Where = "title = $1", Params = ["a"], Limit = 3, Method = SubsetMethod.Post });

        Assert.Empty(get.Data);
        Assert.Empty(post.Data);
        Assert.Equal(["GET", "POST"], fixture.Electric.Requests.Select(r => r.Method));
    }

    // ---- §7 responses ----

    [Fact]
    public async Task Responses_are_private_and_filtered()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        using var browser = fixture.Browser();

        var response = await browser.GetAsync(ProxyFixture.Query(Sessions.Options));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cacheControl = response.Headers.CacheControl!;
        Assert.True(cacheControl.Private);
        Assert.False(cacheControl.Public);
        Assert.Null(cacheControl.SharedMaxAge);
        Assert.Equal(TimeSpan.FromSeconds(60), cacheControl.MaxAge);
        Assert.DoesNotContain("stale-while-revalidate", response.Headers.GetValues("Cache-Control").Single(), StringComparison.Ordinal);
        Assert.Equal(["Accept-Encoding", "Cookie", "Authorization"], response.Headers.Vary);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Equal("h1", response.Headers.GetValues("electric-handle").Single());
        Assert.Equal("\"h1:-1:0_0\"", response.Headers.ETag?.Tag);
    }

    [Fact]
    public async Task If_none_match_is_forwarded_and_304_passes_through()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser, electric: (context, _) =>
        {
            context.Response.StatusCode = context.Request.Headers.IfNoneMatch == "\"e1\"" ? 304 : 200;
            context.Response.Headers.ETag = "\"e1\"";
            return Task.CompletedTask;
        });
        using var browser = fixture.Browser();
        using var request = new HttpRequestMessage(HttpMethod.Get, ProxyFixture.Query(Sessions.Options));
        request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"e1\""));

        var response = await browser.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        Assert.Equal("\"e1\"", response.Headers.ETag?.Tag);

        // It would replace that of the stored response.
        Assert.Null(response.Headers.CacheControl);
        var full = await browser.GetAsync(ProxyFixture.Query(Sessions.Options));
        Assert.Equal("no-cache, private", full.Headers.CacheControl!.ToString());
    }

    [Theory]
    [InlineData(401, 502)]
    [InlineData(403, 502)]
    [InlineData(409, 409)]
    [InlineData(400, 400)]
    [InlineData(503, 503)]
    public async Task Upstream_statuses_are_mapped(int upstream, int expected)
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser, electric: async (context, _) =>
        {
            context.Response.StatusCode = upstream;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""[{"headers":{"control":"must-refetch"}}]""");
        });
        using var browser = fixture.Browser();

        var response = await browser.GetAsync(ProxyFixture.Query(Sessions.Options));

        Assert.Equal(expected, (int)response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        if (upstream == 409)
        {
            Assert.Contains("must-refetch", body, StringComparison.Ordinal);
        }

        if (expected == 502)
        {
            Assert.Contains(fixture.Logs.Entries, e => e.Level == LogLevel.Error);
        }
    }

    [Fact]
    public async Task Upstream_header_timeout_is_504()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser,
            proxy: o => o.UpstreamResponseTimeout = TimeSpan.FromMilliseconds(200),
            upstreamHandler: () => new NeverRespondingHandler());
        using var browser = fixture.Browser();

        var response = await browser.GetAsync(ProxyFixture.Query(Sessions.Options));

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Contains(fixture.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("did not respond", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Query_string_secret_and_where_values_are_never_logged_above_debug()
    {
        // The default: the secret goes upstream in the query string. Every category is captured, including
        // System.Net.Http.HttpClient.ElectricSql (.NET 10 redacts query strings by default).
        await using var fixture = await ProxyFixture.StartAsync(PerUser);
        using var browser = fixture.Browser("alice");

        var ok = await browser.GetAsync(ProxyFixture.Query(Runners("alice").Options));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(ProxyFixture.Secret, Assert.Single(fixture.UpstreamInitialRequests())["secret"]);

        Assert.DoesNotContain(fixture.Logs.Entries, e => e.Message.Contains(ProxyFixture.Secret, StringComparison.Ordinal));
        Assert.Contains(fixture.Logs.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("Sending shape 'runners'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upstream_failures_log_the_shape_and_path_without_where_or_params()
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser, upstreamHandler: () => new FailingHandler());
        using var browser = fixture.Browser("alice");

        var response = await browser.GetAsync(ProxyFixture.Query(Runners("alice").Options));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var error = Assert.Single(fixture.Logs.Entries, e => e.Level == LogLevel.Error && e.Category.StartsWith("ElectricSql", StringComparison.Ordinal));
        Assert.Contains("'runners'", error.Message, StringComparison.Ordinal);
        Assert.Contains("/v1/shape", error.Message, StringComparison.Ordinal);
        // ASP.NET Core's own request logging (Microsoft.AspNetCore.*) is the app's to configure; the proxy's and its
        // HttpClient's logs must not carry the browser's where or params values.
        Assert.DoesNotContain(fixture.Logs.Entries, e => e.Level >= LogLevel.Information
            && !e.Category.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
            && (e.Message.Contains("alice", StringComparison.Ordinal) || e.Message.Contains("label", StringComparison.Ordinal)));
        Assert.DoesNotContain(fixture.Logs.Entries, e => e.Message.Contains(ProxyFixture.Secret, StringComparison.Ordinal));
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }

    // Cursor (PR #396, RequestQuery.cs:47): a malformed percent-escape threw out of query parsing (an unhandled 500).
    [Theory]
    [InlineData("table=runners&offset=-1&where=%zz")]
    [InlineData("table=runners&offset=-1&x=%")]
    [InlineData("table=%E0%A4%A&offset=-1")]
    public async Task Malformed_percent_escapes_are_400(string query)
    {
        await using var fixture = await ProxyFixture.StartAsync(PerUser);

        var context = await fixture.SendRawAsync(ProxyFixture.Path, "?" + query);

        Assert.Equal(400, context.Response.StatusCode);
        Assert.Contains("invalid-parameter", await new StreamReader(context.Response.Body).ReadToEndAsync(), StringComparison.Ordinal);
        Assert.Empty(fixture.Electric.Requests);
    }

    /// <summary>Waits until cancelled, like a socket handler whose server never sends headers.</summary>
    private sealed class NeverRespondingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task Sse_events_stream_one_at_a_time_and_disconnect_cancels_upstream()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstreamAborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? accept = null;
        await using var fixture = await ProxyFixture.StartAsync(PerUser, electric: async (context, _) =>
        {
            accept = context.Request.Headers.Accept;
            context.RequestAborted.Register(() => upstreamAborted.TrySetResult());
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers["electric-handle"] = "h1";
            await context.Response.WriteAsync("data: {\"n\":1}\n\n");
            await context.Response.Body.FlushAsync();
            try
            {
                await release.Task.WaitAsync(context.RequestAborted);
                await context.Response.WriteAsync("data: {\"n\":2}\n\n");
                await FakeElectric.HangAsync(context);
            }
            catch (OperationCanceledException)
            {
            }
        });
        using var browser = fixture.Browser();
        using var request = new HttpRequestMessage(HttpMethod.Get,
            ProxyFixture.Query(Sessions.Options, ("offset", "0_0"), ("handle", "h1"), ("live", "true"), ("live_sse", "true")));

        var response = await browser.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var first = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var second = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("text/event-stream", accept);
        Assert.Equal("data: {\"n\":1}", first);
        Assert.Equal("data: {\"n\":2}", second);
        Assert.Equal("no", response.Headers.GetValues("X-Accel-Buffering").Single());

        response.Dispose();
        await upstreamAborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Requires_authorization_through_the_convention_builder()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication().AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, NoAuthHandler>("none", null);
        builder.Services.AddAuthorization();
        builder.Services.AddElectricSql(o => o.BaseUri = new Uri("http://localhost"));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapElectricShapes(ProxyFixture.Path, shapes => shapes.Add(Sessions)).RequireAuthorization();
        await app.StartAsync();
        using var client = app.GetTestClient();

        var byTable = await client.GetAsync(ProxyFixture.Query(Sessions.Options));
        var byName = await client.GetAsync($"{ProxyFixture.Path}/sessions?offset=-1");

        Assert.Equal(HttpStatusCode.Unauthorized, byTable.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, byName.StatusCode);
    }

    private sealed class NoAuthHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
    }
}
