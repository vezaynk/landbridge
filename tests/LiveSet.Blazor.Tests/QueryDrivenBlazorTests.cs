using System.Reactive.Subjects;
using Bunit;
using LiveSet.Testing;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor.Tests;

public sealed class QueryDrivenBlazorTests : IAsyncDisposable
{
    public sealed record Item(int Id, string Title, int ProjectId, bool Done = false);

    private readonly BunitContext _ctx = new();
    private readonly InMemoryLiveSource<Item, int> _source = new(r => r.Id);

    public QueryDrivenBlazorTests()
    {
        _ctx.Services.AddLiveSet()
            .AddBlazor()
            .AddTable<Item, int>(r => r.Id, t => t.InMemory(_source).OnDemand());
    }

    public ValueTask DisposeAsync() => _ctx.DisposeAsync();

    [Fact]
    public async Task SwitchingWithDependencies_ShowsLoadingAndNeverTheOldRows_WhileAReactiveVarKeepsThem()
    {
        _source.Default.Reset([new Item(1, "p1-task", ProjectId: 1), new Item(2, "p2-task", ProjectId: 2)]);
        var table = _ctx.Services.GetRequiredService<ILiveTable<Item, int>>();
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        var project = 1;
        using var reactive = new ReactiveVar<int>(1);
        LiveQuery<Item> Rebuilt()
        {
            var id = project;
            return binder.UseLiveQuery(() => table.Where(r => r.ProjectId == id), dependencies: id);
        }

        LiveQuery<Item> Reactive() => binder.UseLiveQuery(() => table.Where(r => r.ProjectId == reactive.Value));
        Assert.Equal(["p1-task"], Rebuilt().Items.Select(i => i.Title));
        Assert.Equal(["p1-task"], Reactive().Items.Select(i => i.Title));

        _source.Default.DeferSubsetLoads = true;
        project = 2;
        reactive.Value = 2;

        Assert.True(Rebuilt().IsLoading);
        Assert.Empty(Rebuilt().Items);
        Assert.False(Reactive().IsLoading);
        Assert.Equal(["p1-task"], Reactive().Items.Select(i => i.Title));

        await Task.Run(() => _source.Default.CompleteDeferredSubsets());
        await Rebuilt().WaitForLoadAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(Rebuilt().IsLoading);
        Assert.Equal(["p2-task"], Rebuilt().Items.Select(i => i.Title));
        Assert.Equal(["p2-task"], Reactive().Items.Select(i => i.Title));
    }

    [Fact]
    public async Task DependenciesAndAReactiveVar_InOneQuery_LoadForTheRecordAndKeepRowsForTheSearch()
    {
        // The guide's combined example.
        _source.Default.Reset([
            new Item(1, "p1-red", ProjectId: 1), new Item(2, "p1-blue", ProjectId: 1), new Item(3, "p2-blue", ProjectId: 2),
        ]);
        var table = _ctx.Services.GetRequiredService<ILiveTable<Item, int>>();
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        var project = 1;
        using var search = new ReactiveVar<string>("red");
        LiveQuery<Item> Render()
        {
            var id = project;
            return binder.UseLiveQuery(() => table.Where(r => r.ProjectId == id && r.Title.Contains(search.Value)), dependencies: id);
        }

        Assert.Equal(["p1-red"], Render().Items.Select(i => i.Title));

        _source.Default.DeferSubsetLoads = true;
        search.Value = "blue";
        Assert.False(Render().IsLoading);
        Assert.Equal(["p1-red"], Render().Items.Select(i => i.Title));
        await Task.Run(() => _source.Default.CompleteDeferredSubsets());
        Assert.Equal(["p1-blue"], Render().Items.Select(i => i.Title));

        project = 2;
        Assert.True(Render().IsLoading);
        Assert.Empty(Render().Items);
        await Task.Run(() => _source.Default.CompleteDeferredSubsets());
        await Render().WaitForLoadAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["p2-blue"], Render().Items.Select(i => i.Title));
    }

    [Fact]
    public async Task PerQueryIsLoading_TracksEachSubsetsInitialLoadIndependently_AndReplaysCollapsedSubsetsReadyOnFirstRender()
    {
        _source.Default.Reset([
            new Item(1, "p1-task", ProjectId: 1),
            new Item(2, "p2-task", ProjectId: 2),
        ]);
        _source.Default.DeferSubsetLoads = true;

        var table = _ctx.Services.GetRequiredService<ILiveTable<Item, int>>();

        // Component 1 mounts querying Project 1 while deferred -> starts IsLoading = true.
        var cut1 = _ctx.Render<QueryProbe<Item>>(p => p
            .Add(x => x.Query, probe => probe.Stream(() => table.Where(r => r.ProjectId == 1)))
            .Add(x => x.Format, r => r.Title));

        Assert.True(cut1.Instance.Last!.IsLoading);
        Assert.Contains("loading", cut1.Markup);
        Assert.Empty(cut1.Instance.Last.Items);

        // Complete Project 1's subset load -> cut1 transitions to ready with "p1-task".
        await Task.Run(() => _source.Default.CompleteDeferredSubsets());
        cut1.WaitForAssertion(() =>
        {
            Assert.False(cut1.Instance.Last!.IsLoading);
            Assert.Equal(["p1-task"], cut1.FindAll("span").Select(e => e.TextContent));
        });
        var cut1RendersAfterLoad = cut1.Instance.Renders;

        // Component 2 mounts querying an UNLOADED subset (Project 2) -> cut2 MUST start IsLoading = true,
        // while cut1 stays IsLoading = false with zero extra renders!
        var cut2 = _ctx.Render<QueryProbe<Item>>(p => p
            .Add(x => x.Query, probe => probe.Stream(() => table.Where(r => r.ProjectId == 2)))
            .Add(x => x.Format, r => r.Title));

        Assert.True(cut2.Instance.Last!.IsLoading);
        Assert.False(cut1.Instance.Last!.IsLoading);
        Assert.Equal(cut1RendersAfterLoad, cut1.Instance.Renders);

        // Component 3 mounts querying Project 1 (already loaded in this scope!) -> ready with items in its FIRST render!
        var cut3 = _ctx.Render<QueryProbe<Item>>(p => p
            .Add(x => x.Query, probe => probe.Stream(() => table.Where(r => 1 == r.ProjectId)))
            .Add(x => x.Format, r => r.Title));

        Assert.Equal(1, cut3.Instance.Renders);
        Assert.False(cut3.Instance.Last!.IsLoading);
        Assert.Equal(["p1-task"], cut3.FindAll("span").Select(e => e.TextContent));

        // Complete Project 2's subset load -> cut2 becomes ready!
        await Task.Run(() => _source.Default.CompleteDeferredSubsets());
        cut2.WaitForAssertion(() =>
        {
            Assert.False(cut2.Instance.Last!.IsLoading);
            Assert.Equal(["p2-task"], cut2.FindAll("span").Select(e => e.TextContent));
        });
    }

    [Fact]
    public async Task StaleWhileRevalidate_ReactiveParameterChange_KeepsOldRowsWithoutLoadingSpinnerFlicker()
    {
        _source.Default.Reset([
            new Item(1, "alpha", ProjectId: 1),
            new Item(2, "beta", ProjectId: 2),
        ]);

        var table = _ctx.Services.GetRequiredService<ILiveTable<Item, int>>();
        var cut = _ctx.Render<ReactiveSubsetProbe>(p => p
            .Add(x => x.Table, table)
            .Add(x => x.ProjectId, 1));

        Assert.False(cut.Instance.Last!.IsLoading);
        Assert.Equal(["alpha"], cut.Instance.Last.Items.Select(r => r.Title));
        Assert.DoesNotContain(true, cut.Instance.LoadingHistory);

        // Defer subset loads and switch parameter ProjectId = 2:
        // Old rows ("alpha") stay displayed, IsLoading stays false (no spinner flicker!), and once loaded, renders "beta" once!
        _source.Default.DeferSubsetLoads = true;
        cut.Render(p => p.Add(x => x.ProjectId, 2));

        Assert.False(cut.Instance.Last.IsLoading);
        Assert.Equal(["alpha"], cut.Instance.Last.Items.Select(r => r.Title));
        Assert.DoesNotContain(0, cut.Instance.ItemCountHistory);

        await Task.Run(() => _source.Default.CompleteDeferredSubsets());
        cut.WaitForAssertion(() => Assert.Equal(["beta"], cut.Instance.Last!.Items.Select(r => r.Title)));

        Assert.DoesNotContain(true, cut.Instance.LoadingHistory);
        Assert.DoesNotContain(0, cut.Instance.ItemCountHistory);
    }

    [Fact]
    public void UseLiveQuery_AutomaticallyInheritsFluentOrderByFromLiveTableQuery()
    {
        _source.Default.Reset([
            new Item(1, "p1-first", ProjectId: 1),
            new Item(2, "p2-second", ProjectId: 2),
            new Item(3, "p2-first", ProjectId: 2),
            new Item(4, "done-ignored", ProjectId: 3, Done: true),
        ]);

        var table = _ctx.Services.GetRequiredService<ILiveTable<Item, int>>();
        var cut = _ctx.Render<QueryProbe<Item>>(p => p
            .Add(x => x.Query, probe => probe.Stream(() => table
                .Where(r => !r.Done)
                .OrderByDescending(r => r.ProjectId)
                .ThenByDescending(r => r.Id)))
            .Add(x => x.Format, r => r.Title));

        Assert.Equal(["p2-first", "p2-second", "p1-first"], cut.FindAll("span").Select(e => e.TextContent));
    }

    [Fact]
    public void UseLiveQuery_ReactiveDirectSubset_PreservesAndUpdatesOrderBy_AndStringUseLiveRowPushesKeySubset()
    {
        _source.Default.Reset([
            new Item(1, "low", ProjectId: 1),
            new Item(2, "high", ProjectId: 3),
            new Item(3, "mid", ProjectId: 2),
        ]);

        using var subsetSubject = new BehaviorSubject<LiveSubset>(new LiveSubset(
            orderBy: [new LiveOrderClause(nameof(Item.ProjectId), LiveSortDirection.Ascending)]));

        var table = _ctx.Services.GetRequiredService<ILiveTable<Item, int>>();
        var cut = _ctx.Render<QueryProbe<Item>>(p => p
            .Add(x => x.Query, probe => probe.Stream(() => table.Query(subsetSubject)))
            .Add(x => x.Format, r => r.Title));

        Assert.Equal(["low", "mid", "high"], cut.FindAll("span").Select(e => e.TextContent));

        // Flipping sort direction on the exact same matching rows re-sorts LiveQuery.Items in place!
        subsetSubject.OnNext(new LiveSubset(
            orderBy: [new LiveOrderClause(nameof(Item.ProjectId), LiveSortDirection.Descending)]));

        cut.WaitForAssertion(() =>
            Assert.Equal(["high", "mid", "low"], cut.FindAll("span").Select(e => e.TextContent)));
    }

    public sealed class ReactiveSubsetProbe : LiveComponentBase
    {
        [Parameter]
        public ILiveTable<Item, int> Table { get; set; } = default!;

        [Parameter]
        public int ProjectId { get; set; }

        public LiveQuery<Item>? Last { get; private set; }

        public List<bool> LoadingHistory { get; } = [];

        public List<int> ItemCountHistory { get; } = [];

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var project = UseReactiveVar(ProjectId);
            var query = Last = UseLiveQuery(() => Table.Where(r => r.ProjectId == project.Value));
            LoadingHistory.Add(query.IsLoading);
            ItemCountHistory.Add(query.Items.Count);
            builder.OpenElement(0, "div");
            builder.AddContent(1, string.Join(",", query.Items.Select(r => r.Title)));
            builder.CloseElement();
        }
    }
}
