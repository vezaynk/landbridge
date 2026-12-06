using Bunit;
using LiveSet.Testing;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor.Tests;

public sealed class QueryDxBlazorTests : IAsyncDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly FakeLiveTable<Row, int> _todos = new(r => r.Id);
    private readonly FakeLiveTable<ParentRow, int> _projects = new(p => p.Id);

    public async ValueTask DisposeAsync()
    {
        await _ctx.DisposeAsync();
        _todos.Dispose();
        _projects.Dispose();
    }

    [Fact]
    public async Task AutoWaitFor_OnJoinedStream_ClearsLoadingOnlyWhenAllTouchedTablesSync()
    {
        _todos.Upsert(new Row(1, "write spec", Note: "10"));
        _projects.Upsert(new ParentRow(10, "Core"));

        var cut = _ctx.Render<QueryProbe<string>>(p => p
            .Add(x => x.Query, probe => probe.Stream(() => _todos.LeftJoin(
                _projects,
                r => int.TryParse(r.Note, out var fk) ? fk : (int?)null,
                (r, proj) => $"{r.Title}:{proj?.Name ?? "none"}"))));

        Assert.True(cut.Instance.Last!.IsLoading);
        Assert.Equal(["write spec:Core"], cut.FindAll("span").Select(e => e.TextContent));

        await Task.Run(() => _todos.SetSynced());
        await cut.InvokeAsync(() => { });
        Assert.True(cut.Instance.Last.IsLoading);

        await Task.Run(() => _projects.SetSynced());
        cut.WaitForAssertion(() => Assert.False(cut.Instance.Last.IsLoading));
    }

    [Fact]
    public async Task Limit_SlicesTopItems_AndSuppressesRendersForOutOfWindowChanges()
    {
        _todos.Upsert(new Row(1, "a"), new Row(2, "b"), new Row(3, "c"));
        _todos.SetSynced();

        var order = LiveOrder.By((Row r) => r.Id);
        var cut = _ctx.Render<DirectTableProbe>(p => p
            .Add(x => x.Table, _todos)
            .Add(x => x.Order, order)
            .Add(x => x.Limit, 2));

        Assert.Equal(1, cut.Instance.Renders);
        Assert.Equal(["a", "b"], cut.Instance.Last!.Items.Select(r => r.Title));

        // Adding, editing, and removing rows outside top-2 must trigger zero renders.
        await Task.Run(() => _todos.Upsert(new Row(4, "d")));
        await Task.Run(() => _todos.Upsert(new Row(3, "c-edited")));
        await Task.Run(() => _todos.Remove(4));
        await cut.InvokeAsync(() => { });
        Assert.Equal(1, cut.Instance.Renders);

        // Editing a row inside top-2 renders once.
        await Task.Run(() => _todos.Upsert(new Row(2, "B")));
        cut.WaitForAssertion(() => Assert.Equal(["a", "B"], cut.Instance.Last.Items.Select(r => r.Title)));
        await cut.InvokeAsync(() => { });
        Assert.Equal(2, cut.Instance.Renders);
    }

    [Fact]
    public async Task UseLiveRow_WatchesSingleKey_AndRebindsOnKeyParameterChangeWithoutDroppingHold()
    {
        _todos.Upsert(new Row(1, "first"), new Row(2, "second"));

        var cut = _ctx.Render<SingleRowProbe>(p => p
            .Add(x => x.Table, _todos)
            .Add(x => x.RowId, 1));

        Assert.Equal("loading:first", cut.Markup);
        _todos.RowSubscriptions.ResetMin();

        await Task.Run(() => _todos.SetSynced());
        cut.WaitForAssertion(() => Assert.Equal("ready:first", cut.Markup));

        // Rebind to key 2, then missing key 99: subscription count must never dip to 0 in between.
        cut.Render(p => p.Add(x => x.RowId, 2));
        Assert.Equal("ready:second", cut.Markup);
        Assert.True(_todos.RowSubscriptions.Min >= 1);

        cut.Render(p => p.Add(x => x.RowId, 99));
        Assert.Equal("ready:missing", cut.Markup);

        await Task.Run(() => _todos.Upsert(new Row(99, "arrived")));
        cut.WaitForAssertion(() => Assert.Equal("ready:arrived", cut.Markup));
    }

    [Fact]
    public void UseReactiveVar_UpdatesInlineFromParameterWithoutRebuildingPipeline()
    {
        _todos.Upsert(new Row(1, "active"), new Row(2, "done", Done: true));
        _todos.SetSynced();

        var builds = 0;
        var cut = _ctx.Render<ReactiveParameterProbe>(p => p
            .Add(x => x.Table, _todos)
            .Add(x => x.ShowDone, false)
            .Add(x => x.OnPipelineBuilt, () => builds++));

        Assert.Equal(1, builds);
        Assert.Equal("active", cut.Markup);

        cut.Render(p => p.Add(x => x.ShowDone, true));
        Assert.Equal(1, builds);
        Assert.Equal("done", cut.Markup);
    }

    [Fact]
    public async Task TrackMutation_SurfacesFaultInMutationErrorAndRerenders()
    {
        await using var ctx = new BunitContext();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryLiveSource<Row, int>(r => r.Id);
        source.Default.Reset([new Row(1, "a")]);

        ctx.Services.AddLiveSet()
            .AddBlazor()
            .AddTable<Row, int>(r => r.Id, t => t
                .InMemory(source)
                .OnInsert(async _ =>
                {
                    await gate.Task;
                    throw new InvalidOperationException("save boom");
                }));

        var table = ctx.Services.GetRequiredService<ILiveTable<Row, int>>();
        var cut = ctx.Render<MutationTrackingProbe>(p => p.Add(x => x.Table, table));
        Assert.Equal("ok", cut.Markup);

        await cut.InvokeAsync(() => cut.Instance.Add(new Row(2, "optimistic")));
        Assert.Equal("ok", cut.Markup);

        gate.SetResult();
        cut.WaitForAssertion(() => Assert.Equal("err:save boom", cut.Markup));
    }

    private sealed record ParentRow(int Id, string Name);

    private sealed class DirectTableProbe : LiveComponentBase
    {
        [Parameter, EditorRequired]
        public required ILiveTable<Row, int> Table { get; set; }

        [Parameter]
        public IComparer<Row>? Order { get; set; }

        [Parameter]
        public int? Limit { get; set; }

        public int Renders { get; private set; }

        public LiveQuery<Row>? Last { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            Renders++;
            Last = UseLiveQuery(Table, Order, Limit);
            builder.AddContent(0, string.Join(",", Last.Items.Select(r => r.Title)));
        }
    }

    private sealed class SingleRowProbe : LiveComponentBase
    {
        [Parameter, EditorRequired]
        public required ILiveTable<Row, int> Table { get; set; }

        [Parameter]
        public int RowId { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var row = UseLiveRow(Table, RowId);
            builder.AddContent(0, $"{(row.IsLoading ? "loading" : "ready")}:{(row.HasValue ? row.Value!.Title : "missing")}");
        }
    }

    private sealed class ReactiveParameterProbe : LiveComponentBase
    {
        [Parameter, EditorRequired]
        public required ILiveTable<Row, int> Table { get; set; }

        [Parameter]
        public bool ShowDone { get; set; }

        [Parameter]
        public Action? OnPipelineBuilt { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var showDone = UseReactiveVar(ShowDone);
            var rows = UseLiveQuery(
                () =>
                {
                    OnPipelineBuilt?.Invoke();
                    return Table.Where(showDone, (r, done) => r.Done == done);
                },
                order: LiveOrder.By((Row r) => r.Id));
            builder.AddContent(0, string.Join(",", rows.Items.Select(r => r.Title)));
        }
    }

    private sealed class MutationTrackingProbe : LiveComponentBase
    {
        [Parameter, EditorRequired]
        public required ILiveTable<Row, int> Table { get; set; }

        public void Add(Row row) => TrackMutation(Table.Insert(row));

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            _ = UseLiveQuery(Table);
            builder.AddContent(0, MutationError is { } ex ? $"err:{ex.Message}" : "ok");
        }
    }
}
