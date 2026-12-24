using System.Security.Claims;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor.Tests;

/// <summary>End to end through the real core: <c>AddLiveSet().AddBlazor().AddTable(...).InMemory(...)</c>.</summary>
[Trait("Phase", "Integration")]
public sealed class IntegrationTests
{
    private static readonly string Key = LiveSeedState.DefaultKey<Row, int>();

    private static InMemoryLiveSource<Row, int> Register(BunitContext ctx, Func<LiveSourceRequest, string>? keyForRequest = null)
    {
        var source = new InMemoryLiveSource<Row, int>(r => r.Id, keyForRequest);
        ctx.Services.AddLiveSet()
            .AddBlazor()
            .AddTable<Row, int>(r => r.Id, t => t.InMemory(source).PrerenderSeed(TestJson.Default.Row));
        return source;
    }

    [Fact]
    public async Task Query_WaitFor_RenderCounts_AndDisposal()
    {
        await using var ctx = new BunitContext();
        var source = Register(ctx);
        var cut = ctx.Render<Toggle>(p => p.AddChildContent<SeededPage>());
        Assert.Equal("loading:", cut.Markup);

        // Empty table synced clears loading.
        await Task.Run(() => source.Default.SetSynced());
        cut.WaitForAssertion(() => Assert.Equal("ready:", cut.Markup));

        await Task.Run(() => source.Default.Upsert(new Row(1, "a")));
        cut.WaitForAssertion(() => Assert.Equal("ready:a", cut.Markup));
        Assert.True(source.Default.SubscriberCount > 0);

        cut.Render(p => p.Add(x => x.Show, false));
        Assert.Equal(0, source.Default.SubscriberCount);
    }

    [Fact]
    public async Task UnprojectedChange_RendersZeroTimes()
    {
        await using var ctx = new BunitContext();
        var source = Register(ctx);
        source.Default.Reset([new Row(1, "a", Note: "n1")]);
        var table = ctx.Services.GetRequiredService<ILiveTable<Row, int>>();

        var cut = ctx.Render<QueryProbe<RowView>>(p => p.Add(x => x.Query, probe => probe.Live(() => table.Connect().Transform(r => new RowView(r.Id, r.Title)))));
        cut.WaitForAssertion(() => Assert.Single(cut.Instance.Last!.Items));
        var renders = cut.Instance.Renders;

        await Task.Run(() => source.Default.Upsert(new Row(1, "a", Note: "n2")));
        await cut.InvokeAsync(() => { });
        await cut.InvokeAsync(() => { });
        Assert.Equal(renders, cut.Instance.Renders);

        await Task.Run(() => source.Default.Upsert(new Row(1, "b", Note: "n2")));
        cut.WaitForAssertion(() => Assert.Equal(renders + 1, cut.Instance.Renders));
    }

    [Fact]
    public async Task Identity_FromBunitAuthorization_SelectsTheUsersSource()
    {
        await using var ctx = new BunitContext();
        var auth = ctx.AddAuthorization();
        auth.SetAuthorized("alice");
        var source = Register(ctx, request => $"todos:{request.Context.User.Identity?.Name ?? "anon"}");
        source["todos:alice"].Reset([new Row(1, "alice's")]);
        source["todos:bob"].Reset([new Row(2, "bob's")]);

        var cut = ctx.Render<SeededPage>();
        cut.WaitForAssertion(() => Assert.Equal("ready:alice's", cut.Markup));

        auth.SetAuthorized("bob");
        cut.WaitForAssertion(() => Assert.Equal("ready:bob's", cut.Markup));
    }

    [Fact]
    public async Task PrerenderSeed_RoundTrip_WithAndWithoutMatchingSourceKey()
    {
        JsonElement payload;
        await using (var prerender = new BunitContext())
        {
            var state = prerender.AddBunitPersistentComponentState();
            var source = Register(prerender);
            source.Default.Reset([new Row(1, "a"), new Row(2, "b")]);
            var cut = prerender.Render<SeededPage>();
            cut.WaitForAssertion(() => Assert.Equal("ready:a,b", cut.Markup));
            state.TriggerOnPersisting();
            Assert.True(state.TryTake(Key, out payload));
        }

        // Matching key: rows show at once, not synced; the source is created with the seed.
        await using (var interactive = new BunitContext())
        {
            var state = interactive.AddBunitPersistentComponentState();
            var source = Register(interactive);
            state.Persist(Key, payload);

            // InMemoryLiveSync can't resume: every subscription starts with a reset of its current rows, which would
            // replace the seed. Give it the same rows, not yet synced, as a resuming source would hold.
            source.Default.Reset([new Row(1, "a"), new Row(2, "b")], isSynced: false);
            var cut = interactive.Render<SeededPage>();
            Assert.Equal("loading:a,b", cut.Markup);
            var create = Assert.Single(source.Creates);
            Assert.Equal(InMemoryLiveSource<Row, int>.DefaultKey, create.Seed?.SourceKey);
            Assert.Equal([new Row(1, "a"), new Row(2, "b")], create.Seed!.Rows.Select(r => r.Row).OrderBy(r => r.Id));

            source.Default.Reset([new Row(1, "a"), new Row(3, "c")]);
            cut.WaitForAssertion(() => Assert.Equal("ready:a,c", cut.Markup));
        }

        // Different key (another user): the seed is ignored.
        await using (var other = new BunitContext())
        {
            var state = other.AddBunitPersistentComponentState();
            var auth = other.AddAuthorization();
            auth.SetAuthorized("mallory");
            var source = Register(other, request => $"todos:{request.Context.User.Identity?.Name}");
            state.Persist(Key, payload);
            var cut = other.Render<SeededPage>();
            Assert.Equal("loading:", cut.Markup);
            Assert.DoesNotContain(source.Creates, c => c.Seed is not null);
        }
    }
}
