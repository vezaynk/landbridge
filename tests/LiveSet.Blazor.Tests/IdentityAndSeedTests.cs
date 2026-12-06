using System.Security.Claims;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using LiveSet.Blazor.Internal;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor.Tests;

/// <summary>Spec §4.4 identity, against a fake <see cref="AuthenticationStateProvider"/>.</summary>
public sealed class IdentityTests
{
    private static List<string?> Names(ILiveIdentity identity, out IDisposable subscription)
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
        using var identity = new AuthenticationStateLiveIdentity(provider);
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
        using var identity = new AuthenticationStateLiveIdentity(provider);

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
        using var identity = new AuthenticationStateLiveIdentity(provider);
        var names = Names(identity, out var sub);
        Assert.Empty(names);

        provider.SignIn("dave");
        Assert.Equal(["dave"], names);
        sub.Dispose();
    }

    [Fact]
    public void NoProvider_IsAnonymous()
    {
        using var identity = new AuthenticationStateLiveIdentity(null);
        var names = Names(identity, out var sub);
        Assert.Equal([null], names);
        sub.Dispose();
    }

    [Fact]
    public void AddBlazor_ReplacesTheDefaultIdentity_WithAScopedAuthBackedOne()
    {
        var services = new ServiceCollection();
        services.AddScoped<ILiveIdentity>(_ => new FixedLiveIdentity()); // what AddLiveSet() registers
        services.AddScoped<AuthenticationStateProvider>(_ => new ManualAuthStateProvider(Task.FromResult(ManualAuthStateProvider.State("erin"))));
        var builder = new LiveSetBuilder(services);
        builder.AddBlazor().AddBlazor(); // idempotent

        Assert.Single(services, d => d.ServiceType == typeof(ILiveIdentity));
        using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope1 = root.CreateScope();
        using var scope2 = root.CreateScope();
        var identity = scope1.ServiceProvider.GetRequiredService<ILiveIdentity>();
        Assert.IsType<AuthenticationStateLiveIdentity>(identity);
        Assert.Same(identity, scope1.ServiceProvider.GetRequiredService<ILiveIdentity>());
        Assert.NotSame(identity, scope2.ServiceProvider.GetRequiredService<ILiveIdentity>());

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
        ctx.Services.AddScoped<ILiveIdentity>(sp => new AuthenticationStateLiveIdentity(sp.GetService<AuthenticationStateProvider>()));

        var identity = ctx.Services.GetRequiredService<ILiveIdentity>();
        var names = Names(identity, out var sub);
        Assert.Equal(["frank"], names);

        auth.SetNotAuthorized();
        Assert.Equal(["frank", null], names);
        sub.Dispose();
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

        // The .NET 8 transport wraps the payload in a JSON string.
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
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
public sealed partial class TestJsonStrings : System.Text.Json.Serialization.JsonSerializerContext;
