using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using LiveSet.Blazor.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Infrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LiveSet.Blazor.Tests;

/// <summary>Spec §4.4 identity, against a fake <see cref="AuthenticationStateProvider"/>.</summary>
public sealed class IdentityTests
{
    private static List<string?> Names(ILiveUser identity, out IDisposable subscription)
    {
        var names = new List<string?>();
        subscription = identity.User.Subscribe(u =>
        {
            lock (names)
            {
                names.Add(u.Identity?.Name);
            }
        });
        return names;
    }

    [Fact]
    public void DoesNotTouchTheProvider_UntilSubscribed_ThenReplaysAndFollowsChanges()
    {
        var provider = new ManualAuthStateProvider(Task.FromResult(ManualAuthStateProvider.State("alice")));
        using var identity = new AuthenticationStateLiveUser(provider);
        Assert.Equal(0, provider.GetCalls);

        var names = Names(identity, out var sub);
        Assert.Equal(["alice"], names);

        provider.SignIn("bob");
        provider.SignIn(null);
        Assert.Equal(["alice", "bob", null], names);

        // A late subscriber gets the current principal only.
        var late = Names(identity, out var lateSub);
        Assert.Equal([null], late);
        Assert.Equal(1, provider.GetCalls);
        sub.Dispose();
        lateSub.Dispose();
    }

    [Fact]
    public void PendingInitialState_DoesNotBlock_AndIsSupersededByANewerChange()
    {
        var initial = new TaskCompletionSource<AuthenticationState>();
        var provider = new ManualAuthStateProvider(initial.Task);
        using var identity = new AuthenticationStateLiveUser(provider);

        var names = Names(identity, out var sub);
        Assert.Empty(names); // nothing until resolved

        provider.SignIn("carol");
        initial.SetResult(ManualAuthStateProvider.State("stale"));

        Assert.Equal(["carol"], names);
        sub.Dispose();
    }

    [Fact]
    public void FailedState_IsSkipped()
    {
        var provider = new ManualAuthStateProvider(Task.FromException<AuthenticationState>(new InvalidOperationException("no state yet")));
        using var identity = new AuthenticationStateLiveUser(provider);
        var names = Names(identity, out var sub);
        Assert.Empty(names);

        provider.SignIn("dave");
        Assert.Equal(["dave"], names);
        sub.Dispose();
    }

    [Fact]
    public void NoProvider_IsAnonymous()
    {
        using var identity = new AuthenticationStateLiveUser(null);
        var names = Names(identity, out var sub);
        Assert.Equal([null], names);
        sub.Dispose();
    }

    [Fact]
    public void AddBlazor_ReplacesTheDefaultIdentity_WithAScopedAuthBackedOne()
    {
        var services = new ServiceCollection();
        services.AddScoped<ILiveUser>(_ => new AuthenticationStateLiveUser(null)); // stand-in AddBlazor must replace
        services.AddScoped<AuthenticationStateProvider>(_ => new ManualAuthStateProvider(Task.FromResult(ManualAuthStateProvider.State("erin"))));
        var builder = new LiveSetBuilder(services);
        builder.AddBlazor().AddBlazor(); // idempotent

        Assert.Single(services, d => d.ServiceType == typeof(ILiveUser));
        using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope1 = root.CreateScope();
        using var scope2 = root.CreateScope();
        var identity = scope1.ServiceProvider.GetRequiredService<ILiveUser>();
        Assert.IsType<AuthenticationStateLiveUser>(identity);
        Assert.Same(identity, scope1.ServiceProvider.GetRequiredService<ILiveUser>());
        Assert.NotSame(identity, scope2.ServiceProvider.GetRequiredService<ILiveUser>());

        var names = Names(identity, out var sub);
        Assert.Equal(["erin"], names);
        sub.Dispose();
    }

    [Fact]
    public async Task BunitAuthorization_FlowsThroughTheIdentity()
    {
        await using var ctx = new BunitContext();
        var auth = ctx.AddAuthorization();
        auth.SetAuthorized("frank");
        ctx.Services.AddScoped<ILiveUser>(sp => new AuthenticationStateLiveUser(sp.GetService<AuthenticationStateProvider>()));

        var identity = ctx.Services.GetRequiredService<ILiveUser>();
        var names = Names(identity, out var sub);
        Assert.Equal(["frank"], names);

        auth.SetNotAuthorized();
        Assert.Equal(["frank", null], names);
        sub.Dispose();
    }

    // Cursor (PR #394, AuthenticationStateLiveUser.cs:140): mutating claims on the cached ClaimsPrincipal instance
    // and raising AuthenticationStateChanged was ignored by ReferenceEquals(user, _current).
    [Fact]
    public void MutatedCachedPrincipalInstance_IsDeliveredOnAuthenticationStateChanged()
    {
        var identityClaim = new ClaimsIdentity([new Claim(ClaimTypes.Name, "grace")], "test");
        var principal = new ClaimsPrincipal(identityClaim);
        var state = Task.FromResult(new AuthenticationState(principal));
        var provider = new ManualAuthStateProvider(state);
        using var identity = new AuthenticationStateLiveUser(provider);

        var teams = new List<string?>();
        using var sub = identity.User.Subscribe(u => teams.Add(u.FindFirst("team")?.Value));
        Assert.Equal([null], teams);

        identityClaim.AddClaim(new Claim("team", "ops"));
        provider.Change(state);

        Assert.Equal([null, "ops"], teams);
    }
}

/// <summary>Spec §8.3 prerender seeding, against a stub table.</summary>
public sealed class SeedTests
{
    private static readonly string Key = LiveSeedState.DefaultKey<Row, int>();

    [Fact]
    public void Serializer_RoundTrips_RowsTokenAndSourceKey()
    {
        var seed = new LiveSeed<Row>("todos:alice", "h-1@0_5", [new("1", new Row(1, "a")), new("2", new Row(2, "b\"q", Done: true))]);

        var bytes = LiveSeedSerializer.Serialize(seed, TestJson.Default.Row);
        var back = LiveSeedSerializer.Deserialize(bytes, TestJson.Default.Row)!;

        Assert.Equal(seed.SourceKey, back.SourceKey);
        Assert.Equal(seed.ResumeToken, back.ResumeToken);
        Assert.Equal(seed.Rows, back.Rows);

        // PersistentComponentState wraps the payload in a JSON string.
        var wrapped = JsonSerializer.SerializeToUtf8Bytes(System.Text.Encoding.UTF8.GetString(bytes), TestJsonStrings.Default.String);
        Assert.Equal(seed.Rows, LiveSeedSerializer.Deserialize(wrapped, TestJson.Default.Row)!.Rows);

        var noToken = LiveSeedSerializer.Deserialize(LiveSeedSerializer.Serialize(seed with { ResumeToken = null }, TestJson.Default.Row), TestJson.Default.Row)!;
        Assert.Null(noToken.ResumeToken);
        Assert.Null(LiveSeedSerializer.Deserialize("""{"v":99,"source":"x","rows":[]}"""u8, TestJson.Default.Row));
        Assert.Throws<JsonException>(() => LiveSeedSerializer.Deserialize("""{"v":1,"rows":[{"id":"1"}]}"""u8, TestJson.Default.Row));
    }

    /// <summary>Prerenders with a synced table and returns the persisted payload.</summary>
    private static async Task<JsonElement> PrerenderAsync(FakeLiveTable<Row, int> table)
    {
        await using var ctx = new BunitContext();
        var state = ctx.AddBunitPersistentComponentState();
        Configure(ctx, table);

        var cut = ctx.Render<SeededPage>();
        Assert.True(cut.Instance.SeedingEnabled);
        Assert.Equal("ready:a,b", cut.Markup);

        state.TriggerOnPersisting();
        Assert.True(state.TryTake<JsonElement>(Key, out var payload));
        return payload;
    }

    private static void Configure(BunitContext ctx, FakeLiveTable<Row, int> table, bool persist = true)
    {
        ctx.Services.AddScoped<ILiveTable<Row, int>>(_ => table);
        var options = new LiveTableOptions<Row, int>(r => r.Id);
        if (persist)
        {
            options.PersistTypeInfo = TestJson.Default.Row;
        }

        ctx.Services.AddSingleton(options);
        new LiveSetBuilder(ctx.Services).AddBlazor();
    }

    private static FakeLiveTable<Row, int> SyncedTable(string sourceKey)
    {
        var table = new FakeLiveTable<Row, int>(r => r.Id, sourceKey);
        table.Upsert(new Row(1, "a"), new Row(2, "b"));
        table.SetSynced();
        return table;
    }

    [Fact]
    public async Task RoundTrip_WithMatchingSourceKey_SeedsBeforeTheFirstConnect()
    {
        using var server = SyncedTable("todos:alice");
        var payload = await PrerenderAsync(server);

        await using var ctx = new BunitContext();
        var state = ctx.AddBunitPersistentComponentState();
        using var client = new FakeLiveTable<Row, int>(r => r.Id, "todos:alice");
        Configure(ctx, client);
        state.Persist(Key, payload);

        var cut = ctx.Render<SeededPage>();

        // Rows show in the first interactive render, still loading until the source itself syncs.
        Assert.Equal("loading:a,b", cut.Markup);
        Assert.Equal(["seed:accepted", "connect"], client.Log);

        client.SetSynced();
        cut.WaitForAssertion(() => Assert.Equal("ready:a,b", cut.Markup));
    }

    [Theory]
    [InlineData("""{"v":"1","source":"todos:alice","rows":[]}""")]
    [InlineData("""{"v":1,"source":5,"rows":[]}""")]
    public async Task MalformedSeed_WithAWrongTokenType_IsIgnored(string json)
    {
        await using var ctx = new BunitContext();
        var state = ctx.AddBunitPersistentComponentState();
        using var client = new FakeLiveTable<Row, int>(r => r.Id, "todos:alice");
        Configure(ctx, client);
        state.Persist(Key, json); // stored like a real seed: the payload as a JSON string

        var cut = ctx.Render<SeededPage>();

        Assert.Equal("loading:", cut.Markup);
        Assert.Equal(["connect"], client.Log);
    }

    [Fact]
    public async Task RoundTrip_WithDifferentSourceKey_IsIgnored()
    {
        using var server = SyncedTable("todos:alice");
        var payload = await PrerenderAsync(server);

        await using var ctx = new BunitContext();
        var state = ctx.AddBunitPersistentComponentState();
        using var client = new FakeLiveTable<Row, int>(r => r.Id, "todos:bob");
        Configure(ctx, client);
        state.Persist(Key, payload);

        var cut = ctx.Render<SeededPage>();

        Assert.Equal("loading:", cut.Markup);
        Assert.Equal(["seed:rejected", "connect"], client.Log);
    }

    [Fact]
    public async Task NotSyncedTable_PersistsNothing_AndTablesWithoutAContractAreSkipped()
    {
        await using (var ctx = new BunitContext())
        {
            var state = ctx.AddBunitPersistentComponentState();
            using var table = new FakeLiveTable<Row, int>(r => r.Id);
            Configure(ctx, table);
            ctx.Render<SeededPage>();
            state.TriggerOnPersisting();
            Assert.False(state.TryTake<JsonElement>(Key, out _));
        }

        await using (var ctx = new BunitContext())
        {
            var state = ctx.AddBunitPersistentComponentState();
            using var table = SyncedTable("k");
            Configure(ctx, table, persist: false);
            var cut = ctx.Render<SeededPage>();
            Assert.False(cut.Instance.SeedingEnabled);
            state.TriggerOnPersisting();
            Assert.False(state.TryTake<JsonElement>(Key, out _));
        }
    }

    [Fact]
    public async Task SeveralComponents_RegisterATableOnce()
    {
        await using var ctx = new BunitContext();
        var state = ctx.AddBunitPersistentComponentState();
        using var table = SyncedTable("k");
        Configure(ctx, table);

        ctx.Render<SeededPage>();
        ctx.Render<SeededPage>(); // would throw on persist ("already persisted") if registered twice

        state.TriggerOnPersisting();
        Assert.True(state.TryTake<JsonElement>(Key, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MultiModeHost_ServerOnlyTableNeverLeaksIntoWebAssemblyHtml(bool autoSibling)
    {
        using var publicTable = SyncedTable("public:todos");
        using var secretTable = new FakeLiveTable<SecretRow, int>(r => r.Id, "server:secrets");
        secretTable.Upsert(new SecretRow(1, "TOP_SECRET_VALUE"));
        secretTable.SetSynced();

        var html = await RenderEndpointHtmlAsync<MixedTablesHostPage>(
            autoSibling ? "/mixed" : "/mixed-wasm",
            multiMode: true,
            publicTable,
            secretTable);

        Assert.Contains("Blazor-Server-Component-State:", html);
        var wasmPayload = DecodeWasmPersistedState(html);
        Assert.Contains("public:todos", wasmPayload);
        Assert.DoesNotContain("TOP_SECRET_VALUE", html);
        Assert.DoesNotContain("TOP_SECRET_VALUE", wasmPayload);
        Assert.DoesNotContain("server:secrets", wasmPayload);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MultiModeHost_AutoAndSiblingModeArmingSameTable_PrerenderWithoutDuplicateKeyCollision(bool serverSibling)
    {
        using var sharedTable = SyncedTable("shared:todos");
        var html = serverSibling
            ? await RenderEndpointHtmlAsync<ServerAndAutoSameTablePage>("/server-auto", multiMode: true, sharedTable)
            : await RenderEndpointHtmlAsync<WasmAndAutoSameTablePage>("/wasm-auto", multiMode: true, sharedTable);

        Assert.Contains("Blazor-Server-Component-State:", html);
        var wasmPayload = DecodeWasmPersistedState(html);
        Assert.Contains("shared:todos", wasmPayload);
    }

    [Fact]
    public async Task StaticComponent_ReportsFalseOnMultiModeHost_AndTrueOnSingleModeHost()
    {
        using var multiTable = SyncedTable("multi:todos");
        var multiHtml = await RenderEndpointHtmlAsync<StaticWithInteractiveFallbackPage>("/static-fallback", multiMode: true, multiTable);
        Assert.Contains("static-enabled:False", multiHtml);
        Assert.Contains("auto-enabled:True", multiHtml);
        Assert.Contains("multi:todos", DecodeWasmPersistedState(multiHtml));

        using var singleTable = SyncedTable("single:todos");
        var singleHtml = await RenderEndpointHtmlAsync<StaticOnlySeedPage>("/static-only", multiMode: false, singleTable);
        Assert.Contains("static-enabled:True", singleHtml);
        Assert.Contains("single:todos", DecodeWasmPersistedState(singleHtml));
    }

    // Cursor (PR #394, LiveSeedState.cs:111): LiveSeedState.Persist previously queued onto _directArmed with nothing
    // invoking Save, so non-LiveComponentBase callers never persisted during prerendering.
    [Fact]
    public async Task DirectPersist_FromNonLiveComponentBase_RoundTripsAndHonorsRelease()
    {
        JsonElement payload;
        await using (var prerender = new BunitContext())
        {
            var state = prerender.AddBunitPersistentComponentState();
            using var server = SyncedTable("direct:todos");
            Configure(prerender, server);

            var cut = prerender.Render<DirectSeededPage>();
            Assert.True(cut.Instance.SeedingEnabled);
            Assert.Equal("ready:a,b", cut.Markup);

            state.TriggerOnPersisting();
            Assert.True(state.TryTake<JsonElement>(Key, out payload));
        }

        await using (var interactive = new BunitContext())
        {
            var state = interactive.AddBunitPersistentComponentState();
            using var client = new FakeLiveTable<Row, int>(r => r.Id, "direct:todos");
            Configure(interactive, client);
            state.Persist(Key, payload);

            var cut = interactive.Render<DirectSeededPage>();
            Assert.Equal("loading:a,b", cut.Markup);
            Assert.Equal(["seed:accepted", "connect"], client.Log);
        }

        // Releasing a component before persistence runs disposes its callback so nothing is written.
        await using (var released = new BunitContext())
        {
            var state = released.AddBunitPersistentComponentState();
            using var server = SyncedTable("released:todos");
            Configure(released, server);

            var cut = released.Render<Toggle>(p => p
                .Add(t => t.Show, true)
                .AddChildContent<DirectSeededPage>());
            cut.Render(p => p.Add(t => t.Show, false));

            state.TriggerOnPersisting();
            Assert.False(state.TryTake<JsonElement>(Key, out _));
        }
    }

    [Fact]
    public async Task DirectPersist_OnMultiAndSingleModeHost_WorksForComponentBaseAndRawIComponent()
    {
        using var publicTable = SyncedTable("direct-public:todos");
        using var secretTable = new FakeLiveTable<SecretRow, int>(r => r.Id, "direct-server:secrets");
        secretTable.Upsert(new SecretRow(1, "DIRECT_TOP_SECRET"));
        secretTable.SetSynced();

        var multiHtml = await RenderEndpointHtmlAsync<DirectMixedHostPage>(
            "/direct-mixed",
            multiMode: true,
            publicTable,
            secretTable);

        Assert.Contains("cb-static:False", multiHtml);
        Assert.Contains("raw-static:False", multiHtml);
        Assert.Contains("cb-server:True", multiHtml);
        Assert.Contains("raw-auto:True", multiHtml);
        var wasmPayload = DecodeWasmPersistedState(multiHtml);
        Assert.Contains("direct-public:todos", wasmPayload);
        Assert.DoesNotContain("DIRECT_TOP_SECRET", multiHtml);
        Assert.DoesNotContain("DIRECT_TOP_SECRET", wasmPayload);
        Assert.DoesNotContain("direct-server:secrets", wasmPayload);

        using var singleTable = SyncedTable("direct-single:todos");
        var singleHtml = await RenderEndpointHtmlAsync<DirectSingleModePage>(
            "/direct-single",
            multiMode: false,
            singleTable);
        Assert.Contains("raw-static:True", singleHtml);
        Assert.Contains("direct-single:todos", DecodeWasmPersistedState(singleHtml));
    }

    [Fact]
    public async Task DirectPersist_ExplicitTypeInfoSucceedsAfterUnconfiguredAttempt()
    {
        await using var ctx = new BunitContext();
        var state = ctx.AddBunitPersistentComponentState();
        using var table = SyncedTable("explicit:todos");
        Configure(ctx, table, persist: false);

        var cut = ctx.Render<ExplicitContractProbe>();
        Assert.False(cut.Instance.WithoutContract);
        Assert.True(cut.Instance.WithContract);

        state.TriggerOnPersisting();
        Assert.True(state.TryTake<JsonElement>(Key, out _));
    }

    [Fact]
    public void SeedingApis_AreTrimAndAotClean_WithNoRequiresAttributes()
    {
        foreach (var type in new[] { typeof(LiveSeedState), typeof(LiveComponentBase) })
        {
            Assert.Null(type.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());
            Assert.Null(type.GetCustomAttribute<RequiresDynamicCodeAttribute>());

            foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                Assert.True(
                    member.GetCustomAttribute<RequiresUnreferencedCodeAttribute>() is null,
                    $"{type.Name}.{member.Name} must not carry [RequiresUnreferencedCode].");
                Assert.True(
                    member.GetCustomAttribute<RequiresDynamicCodeAttribute>() is null,
                    $"{type.Name}.{member.Name} must not carry [RequiresDynamicCode].");
            }
        }
    }

    [Fact]
    public async Task ReflectionDisabledByteFallback_InteroperatesWithJsonStringPersistence()
    {
        var seed = new LiveSeed<Row>("todos:alice", "h-1@0_5", [new("1", new Row(1, "alpha")), new("2", new Row(2, "beta\"quote", Done: true))]);
        var serialized = LiveSeedSerializer.Serialize(seed, TestJson.Default.Row);

        // 1. Written via PersistBytesWithoutReflection -> readable via standard PersistentComponentState.TryTakeFromJson<string>
        //    and via TryTakeWithoutReflection.
        var store = new InMemoryStateStore();
        var writerManager = new ComponentStatePersistenceManager(NullLogger<ComponentStatePersistenceManager>.Instance);
        writerManager.State.RegisterOnPersisting(() =>
        {
            LiveSeedState.PersistBytesWithoutReflection(writerManager.State, Key, serialized);
            return Task.CompletedTask;
        });
        await writerManager.PersistStateAsync(store, new StubRenderer());

        var jsonReaderManager = new ComponentStatePersistenceManager(NullLogger<ComponentStatePersistenceManager>.Instance);
        await jsonReaderManager.RestoreStateAsync(store);
        Assert.True(jsonReaderManager.State.TryTakeFromJson<string>(Key, out var asJsonString));
        var unwrappedFromJson = LiveSeedSerializer.Deserialize(System.Text.Encoding.UTF8.GetBytes(asJsonString!), TestJson.Default.Row)!;
        Assert.Equal(seed.SourceKey, unwrappedFromJson.SourceKey);
        Assert.Equal(seed.ResumeToken, unwrappedFromJson.ResumeToken);
        Assert.Equal(seed.Rows, unwrappedFromJson.Rows);

        // 2. Written via standard PersistentComponentState.PersistAsJson<string> (untrimmed SSR server) ->
        //    readable via TryTakeWithoutReflection (Blazor WASM with JsonSerializerIsReflectionEnabledByDefault=false or Native AOT).
        var serverStore = new InMemoryStateStore();
        var serverManager = new ComponentStatePersistenceManager(NullLogger<ComponentStatePersistenceManager>.Instance);
        serverManager.State.RegisterOnPersisting(() =>
        {
            serverManager.State.PersistAsJson(Key, System.Text.Encoding.UTF8.GetString(serialized));
            return Task.CompletedTask;
        });
        await serverManager.PersistStateAsync(serverStore, new StubRenderer());

        var reflectionFreeClient = new ComponentStatePersistenceManager(NullLogger<ComponentStatePersistenceManager>.Instance);
        await reflectionFreeClient.RestoreStateAsync(serverStore);
        Assert.False(LiveSeedState.TryTakeWithoutReflection(reflectionFreeClient.State, "missing", out _));
        Assert.True(LiveSeedState.TryTakeWithoutReflection(reflectionFreeClient.State, Key, out var rawPayload));
        var restoredWithoutReflection = LiveSeedSerializer.Deserialize(rawPayload, TestJson.Default.Row)!;
        Assert.Equal(seed.SourceKey, restoredWithoutReflection.SourceKey);
        Assert.Equal(seed.ResumeToken, restoredWithoutReflection.ResumeToken);
        Assert.Equal(seed.Rows, restoredWithoutReflection.Rows);
    }

    private sealed class InMemoryStateStore : IPersistentComponentStateStore
    {
        private readonly Dictionary<string, byte[]> _data = new(StringComparer.Ordinal);

        public Task<IDictionary<string, byte[]>> GetPersistedStateAsync() =>
            Task.FromResult<IDictionary<string, byte[]>>(new Dictionary<string, byte[]>(_data, StringComparer.Ordinal));

        public Task PersistStateAsync(IReadOnlyDictionary<string, byte[]> state)
        {
            foreach (var (k, v) in state)
            {
                _data[k] = v;
            }

            return Task.CompletedTask;
        }
    }

#pragma warning disable BL0006
    private sealed class StubRenderer()
        : Microsoft.AspNetCore.Components.RenderTree.Renderer(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        protected override void HandleException(Exception exception) => throw exception;

        protected override Task UpdateDisplayAsync(in Microsoft.AspNetCore.Components.RenderTree.RenderBatch renderBatch) => Task.CompletedTask;
    }
#pragma warning restore BL0006

    private static string DecodeWasmPersistedState(string html)
    {
        const string prefix = "<!--Blazor-WebAssembly-Component-State:";
        var start = html.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected {prefix} in HTML:\n{html}");
        start += prefix.Length;
        var end = html.IndexOf("-->", start, StringComparison.Ordinal);
        var b64 = html[start..end];
        var bytes = Convert.FromBase64String(b64);
        using var doc = JsonDocument.Parse(bytes);
        var sb = new System.Text.StringBuilder();
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            sb.Append(prop.Name).Append('=');
            sb.Append(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(prop.Value.GetString()!)));
            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static async Task<string> RenderEndpointHtmlAsync<TPage>(
        string route,
        bool multiMode,
        FakeLiveTable<Row, int> rowTable,
        FakeLiveTable<SecretRow, int>? secretTable = null)
        where TPage : Microsoft.AspNetCore.Components.IComponent
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var razor = builder.Services.AddRazorComponents();
        if (multiMode)
        {
            razor.AddInteractiveServerComponents();
        }

        razor.AddInteractiveWebAssemblyComponents();

        builder.Services.AddScoped<ILiveTable<Row, int>>(_ => rowTable);
        builder.Services.AddSingleton(new LiveTableOptions<Row, int>(r => r.Id) { PersistTypeInfo = TestJson.Default.Row });
        if (secretTable is not null)
        {
            builder.Services.AddScoped<ILiveTable<SecretRow, int>>(_ => secretTable);
            builder.Services.AddSingleton(new LiveTableOptions<SecretRow, int>(r => r.Id) { PersistTypeInfo = TestJson.Default.SecretRow });
        }

        new LiveSetBuilder(builder.Services).AddBlazor();

        await using var app = builder.Build();
        app.UseAntiforgery();
        var endpoints = app.MapRazorComponents<SeedEndpointApp>();
        if (multiMode)
        {
            endpoints.AddInteractiveServerRenderMode();
        }

        endpoints.AddInteractiveWebAssemblyRenderMode();

        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}:\n{body}");
        return body;
    }
}

public sealed class SeedEndpointApp : Microsoft.AspNetCore.Components.ComponentBase
{
    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.OpenComponent<Microsoft.AspNetCore.Components.Routing.Router>(0);
        builder.AddComponentParameter(1, nameof(Microsoft.AspNetCore.Components.Routing.Router.AppAssembly), typeof(SeedEndpointApp).Assembly);
        builder.AddComponentParameter(2, nameof(Microsoft.AspNetCore.Components.Routing.Router.Found), (Microsoft.AspNetCore.Components.RenderFragment<Microsoft.AspNetCore.Components.RouteData>)(routeData => b =>
        {
            b.OpenComponent<Microsoft.AspNetCore.Components.RouteView>(0);
            b.AddComponentParameter(1, nameof(Microsoft.AspNetCore.Components.RouteView.RouteData), routeData);
            b.CloseComponent();
        }));
        builder.CloseComponent();
    }
}

[Microsoft.AspNetCore.Components.RouteAttribute("/mixed")]
public sealed class MixedTablesHostPage : Microsoft.AspNetCore.Components.ComponentBase
{
    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.OpenComponent<ServerSecretChild>(0);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveServer);
        builder.CloseComponent();

        builder.OpenComponent<AutoRowChild>(1);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveAuto);
        builder.CloseComponent();
    }
}

[Microsoft.AspNetCore.Components.RouteAttribute("/mixed-wasm")]
public sealed class MixedServerAndWasmTablesPage : Microsoft.AspNetCore.Components.ComponentBase
{
    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.OpenComponent<ServerSecretChild>(0);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveServer);
        builder.CloseComponent();

        builder.OpenComponent<WasmRowChild>(1);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveWebAssembly);
        builder.CloseComponent();
    }
}

[Microsoft.AspNetCore.Components.RouteAttribute("/server-auto")]
public sealed class ServerAndAutoSameTablePage : Microsoft.AspNetCore.Components.ComponentBase
{
    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.OpenComponent<ServerRowChild>(0);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveServer);
        builder.CloseComponent();

        builder.OpenComponent<AutoRowChild>(1);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveAuto);
        builder.CloseComponent();
    }
}

[Microsoft.AspNetCore.Components.RouteAttribute("/wasm-auto")]
public sealed class WasmAndAutoSameTablePage : Microsoft.AspNetCore.Components.ComponentBase
{
    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.OpenComponent<AutoRowChild>(0);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveAuto);
        builder.CloseComponent();

        builder.OpenComponent<WasmRowChild>(1);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveWebAssembly);
        builder.CloseComponent();
    }
}

[Microsoft.AspNetCore.Components.RouteAttribute("/static-fallback")]
public sealed class StaticWithInteractiveFallbackPage : LiveComponentBase
{
    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    private bool _enabled;

    protected override void OnInitialized() => _enabled = UsePersistedTable(Table);

    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.AddContent(0, $"static-enabled:{_enabled};");
        builder.OpenComponent<AutoRowChild>(1);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveAuto);
        builder.CloseComponent();
    }
}

[Microsoft.AspNetCore.Components.RouteAttribute("/static-only")]
public sealed class StaticOnlySeedPage : LiveComponentBase
{
    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    private bool _enabled;

    protected override void OnInitialized() => _enabled = UsePersistedTable(Table);

    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder) =>
        builder.AddContent(0, $"static-enabled:{_enabled}");
}

public sealed class ServerSecretChild : LiveComponentBase
{
    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<SecretRow, int> Secrets { get; set; } = default!;

    protected override void OnInitialized() => UsePersistedTable(Secrets);
}

public sealed class ServerRowChild : LiveComponentBase
{
    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    protected override void OnInitialized() => UsePersistedTable(Table);
}

public sealed class WasmRowChild : LiveComponentBase
{
    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    protected override void OnInitialized() => UsePersistedTable(Table);
}

public sealed class AutoRowChild : LiveComponentBase
{
    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    private bool _enabled;

    protected override void OnInitialized() => _enabled = UsePersistedTable(Table);

    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder) =>
        builder.AddContent(0, $"auto-enabled:{_enabled}");
}

public sealed class DirectSeededPage : Microsoft.AspNetCore.Components.ComponentBase, IDisposable
{
    private LiveBinder? _binder;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private LiveSeedState Seeds { get; set; } = default!;

    public bool SeedingEnabled { get; private set; }

    protected override void OnInitialized() => SeedingEnabled = Seeds.Persist(this, Table);

    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        _binder ??= new LiveBinder(InvokeAsync, StateHasChanged);
        var rows = _binder.UseLiveQuery(() => Table.Connect(), [Table], SortById.Instance);
        builder.AddContent(0, $"{(rows.IsLoading ? "loading" : "ready")}:{string.Join(",", rows.Items.Select(r => r.Title))}");
    }

    public void Dispose()
    {
        Seeds.Release(this);
        _binder?.Dispose();
    }
}

public sealed class ExplicitContractProbe : Microsoft.AspNetCore.Components.ComponentBase, IDisposable
{
    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private LiveSeedState Seeds { get; set; } = default!;

    public bool WithoutContract { get; private set; }

    public bool WithContract { get; private set; }

    protected override void OnInitialized()
    {
        WithoutContract = Seeds.Persist(this, Table);
        WithContract = Seeds.Persist(this, Table, TestJson.Default.Row);
    }

    public void Dispose() => Seeds.Release(this);
}

[Microsoft.AspNetCore.Components.RouteAttribute("/direct-mixed")]
public sealed class DirectMixedHostPage : Microsoft.AspNetCore.Components.ComponentBase, IDisposable
{
    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private LiveSeedState Seeds { get; set; } = default!;

    private bool _staticEnabled;

    protected override void OnInitialized() => _staticEnabled = Seeds.Persist(this, Table);

    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.AddContent(0, $"cb-static:{_staticEnabled};");
        builder.OpenComponent<DirectRawStaticChild>(1);
        builder.CloseComponent();
        builder.OpenComponent<DirectServerSecretChild>(2);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveServer);
        builder.CloseComponent();
        builder.OpenComponent<DirectRawAutoRowChild>(3);
        builder.AddComponentRenderMode(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveAuto);
        builder.CloseComponent();
    }

    public void Dispose() => Seeds.Release(this);
}

[Microsoft.AspNetCore.Components.RouteAttribute("/direct-single")]
public sealed class DirectSingleModePage : Microsoft.AspNetCore.Components.IComponent, IDisposable
{
    private Microsoft.AspNetCore.Components.RenderHandle _renderHandle;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private LiveSeedState Seeds { get; set; } = default!;

    public void Attach(Microsoft.AspNetCore.Components.RenderHandle renderHandle) => _renderHandle = renderHandle;

    public Task SetParametersAsync(Microsoft.AspNetCore.Components.ParameterView parameters)
    {
        parameters.SetParameterProperties(this);
        var enabled = Seeds.Persist(this, Table);
        _renderHandle.Render(b => b.AddContent(0, $"raw-static:{enabled}"));
        return Task.CompletedTask;
    }

    public void Dispose() => Seeds.Release(this);
}

public sealed class DirectRawStaticChild : Microsoft.AspNetCore.Components.IComponent, IDisposable
{
    private Microsoft.AspNetCore.Components.RenderHandle _renderHandle;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private LiveSeedState Seeds { get; set; } = default!;

    public void Attach(Microsoft.AspNetCore.Components.RenderHandle renderHandle) => _renderHandle = renderHandle;

    public Task SetParametersAsync(Microsoft.AspNetCore.Components.ParameterView parameters)
    {
        parameters.SetParameterProperties(this);
        var enabled = Seeds.Persist(this, Table);
        _renderHandle.Render(b => b.AddContent(0, $"raw-static:{enabled};"));
        return Task.CompletedTask;
    }

    public void Dispose() => Seeds.Release(this);
}

public sealed class DirectServerSecretChild : Microsoft.AspNetCore.Components.ComponentBase, IDisposable
{
    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<SecretRow, int> Secrets { get; set; } = default!;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private LiveSeedState Seeds { get; set; } = default!;

    private bool _enabled;

    protected override void OnInitialized() => _enabled = Seeds.Persist(this, Secrets);

    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder) =>
        builder.AddContent(0, $"cb-server:{_enabled};");

    public void Dispose() => Seeds.Release(this);
}

public sealed class DirectRawAutoRowChild : Microsoft.AspNetCore.Components.IComponent, IDisposable
{
    private Microsoft.AspNetCore.Components.RenderHandle _renderHandle;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    [Microsoft.AspNetCore.Components.InjectAttribute]
    private LiveSeedState Seeds { get; set; } = default!;

    public void Attach(Microsoft.AspNetCore.Components.RenderHandle renderHandle) => _renderHandle = renderHandle;

    public Task SetParametersAsync(Microsoft.AspNetCore.Components.ParameterView parameters)
    {
        parameters.SetParameterProperties(this);
        var enabled = Seeds.Persist(this, Table);
        _renderHandle.Render(b => b.AddContent(0, $"raw-auto:{enabled}"));
        return Task.CompletedTask;
    }

    public void Dispose() => Seeds.Release(this);
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
public sealed partial class TestJsonStrings : System.Text.Json.Serialization.JsonSerializerContext;
