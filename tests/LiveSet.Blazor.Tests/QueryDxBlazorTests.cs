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

        // Increasing Limit across renders expands the window on both table and LiveStream overloads.
        cut.Render(p => p.Add(x => x.Limit, 3));
        Assert.Equal(["a", "B", "c-edited"], cut.Instance.Last.Items.Select(r => r.Title));

        var streamCut = _ctx.Render<StreamLimitProbe>(p => p
            .Add(x => x.Table, _todos)
            .Add(x => x.Limit, 1));
        Assert.Equal(["a"], streamCut.Instance.Last!.Items.Select(r => r.Title));
        streamCut.Render(p => p.Add(x => x.Limit, 2));
        Assert.Equal(["a", "B"], streamCut.Instance.Last.Items.Select(r => r.Title));
    }

    [Fact]
    public async Task LiveRow_WatchesSingleKey_AndRebindsOnKeyParameterChangeWithoutDroppingHold()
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
    public void ReactiveVar_UpdatesInlineFromParameterWithoutRebuildingPipeline()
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

    [Fact]
    public void LiveQuery_ShowsGroupsInOrder_AndRendersOnlyWhenAGroupChanges()
    {
        var source = new InMemoryLiveSource<Row, int>(r => r.Id);
        source.Default.Reset([new Row(1, "a"), new Row(2, "b"), new Row(3, "b")]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddBlazor().AddTable<Row, int>(r => r.Id, t => t.InMemory(source));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var renders = 0;
        using var binder = new LiveBinder(action => { action(); return Task.CompletedTask; }, () => renders++);

        var groups = binder.LiveQuery(
            scope.ServiceProvider.GetRequiredService<ILiveTable<Row, int>>(),
            static rows => rows.GroupBy(static r => r.Title, static g => g.Select(g.Count(), static (title, count) => (Title: title, Count: count))),
            order: LiveOrder.ByDescending(((string Title, int Count) g) => g.Count));
        Assert.False(groups.IsLoading);
        Assert.Equal([("b", 2), ("a", 1)], groups.Items);

        renders = 0;
        source.Default.Upsert([new Row(4, "a"), new Row(5, "a")]);
        Assert.Equal([("a", 3), ("b", 2)], groups.Items);
        Assert.Equal(1, renders);
    }

    [Fact]
    public async Task TrackMutation_OrdersOutOfOrderCompletions_AndGuardsThrowingOnError()
    {
        var gates = new Dictionary<int, TaskCompletionSource>(capacity: 6);
        var source = new InMemoryLiveSource<Row, int>(r => r.Id);
        source.Default.Reset([]);

        var services = new ServiceCollection();
        services.AddLiveSet()
            .AddBlazor()
            .AddTable<Row, int>(r => r.Id, t => t
                .InMemory(source)
                .OnInsert(async ctx =>
                {
                    if (gates.TryGetValue(ctx.Key, out var tcs))
                    {
                        await tcs.Task;
                    }

                    if (ctx.Modified!.Title.StartsWith("fail:", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(ctx.Modified.Title);
                    }

                    source.Default.Upsert([ctx.Modified]);
                }));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Row, int>>();

        var renders = 0;
        using var binder = new LiveBinder(action => { action(); return Task.CompletedTask; }, () => renders++);

        async Task Shows(string message)
        {
            for (var i = 0; i < 100 && binder.MutationError?.Message != message; i++)
            {
                await Task.Delay(10);
            }

            Assert.Equal(message, binder.MutationError?.Message);
        }

        // 1. A slow failure shows although a newer change was saved first: its row has just disappeared.
        gates[1] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        binder.TrackMutation(table.Insert(new Row(1, "fail:first")));
        binder.TrackMutation(table.Insert(new Row(2, "ok-immediate")));
        gates[1].SetResult();
        await Shows("fail:first");

        // 2. A newer change that saves afterwards doesn't hide the error. The next tracked change does.
        gates[3] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gates[4] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        binder.TrackMutation(table.Insert(new Row(3, "fail:transient")));
        var slow = table.Insert(new Row(4, "ok-slow"));
        binder.TrackMutation(slow);
        Assert.Null(binder.MutationError);

        gates[3].SetResult();
        await Shows("fail:transient");
        gates[4].SetResult();
        await slow;
        await Task.Delay(30);
        Assert.Equal("fail:transient", binder.MutationError?.Message);

        // 3. Two failures finishing out of order -> newer fault is preserved, and throwing onError still triggers render.
        gates[5] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gates[6] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforeRenders = renders;
        binder.TrackMutation(table.Insert(new Row(5, "fail:older")));
        binder.TrackMutation(table.Insert(new Row(6, "fail:newer")), _ => throw new InvalidOperationException("callback boom"));

        gates[6].SetResult();
        for (var i = 0; i < 100 && binder.MutationError is null; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal("fail:newer", binder.MutationError?.Message);
        Assert.True(renders > beforeRenders);

        gates[5].SetResult();
        await Task.Delay(30);
        Assert.Equal("fail:newer", binder.MutationError?.Message);

        // An error from before the clear stays away.
        gates[8] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        binder.TrackMutation(table.Insert(new Row(8, "fail:cleared")));
        binder.ClearMutationError();
        gates[8].SetResult();
        await Task.Delay(30);
        Assert.Null(binder.MutationError);

        // 4. OperationCanceledException (e.g. table disposal canceling in-flight save) does not become MutationError.
        binder.ClearMutationError();
        gates[7] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        binder.TrackMutation(table.Insert(new Row(7, "canceled")));
        gates[7].SetCanceled();
        await Task.Delay(30);
        Assert.Null(binder.MutationError);
    }

    private sealed class StreamLimitProbe : LiveComponentBase
    {
        [Parameter, EditorRequired]
        public required ILiveTable<Row, int> Table { get; set; }

        [Parameter]
        public int? Limit { get; set; }

        public LiveQuery<Row>? Last { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            Last = LiveQuery(Table, static table => table.Where(r => r.Id > 0), LiveOrder.By((Row r) => r.Id), Limit);
            builder.AddContent(0, string.Join(",", Last.Items.Select(r => r.Title)));
        }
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
            Last = LiveQuery((Table, Order), static x => x.Table, Order, Limit);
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
            var row = LiveRow(Table, RowId);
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
            var showDone = ReactiveVar(ShowDone);
            var rows = LiveQuery(
                (Table, showDone, OnPipelineBuilt),
                static x =>
                {
                    x.OnPipelineBuilt?.Invoke();
                    return x.Table.Where(x.showDone, (r, done) => r.Done == done);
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
            _ = LiveQuery(Table);
            builder.AddContent(0, MutationError is { } ex ? $"err:{ex.Message}" : "ok");
        }
    }
}
