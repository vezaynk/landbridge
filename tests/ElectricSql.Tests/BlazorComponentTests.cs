using System.Reactive.Linq;
using System.Reactive.Subjects;
using Bunit;
using ElectricSql.Blazor;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace ElectricSql.Tests;

public sealed class BlazorComponentTests : IAsyncDisposable
{
    private readonly BunitContext _ctx = new();

    [Fact]
    public void ObservableView_DefaultLoadingIsEmpty_AndUnhandledErrorsBubbleToErrorBoundary()
    {
        var first = new Subject<int>();
        var second = new Subject<int>();
        RenderFragment<int> child = v => b => b.AddContent(0, $"value {v}");

        var cut = _ctx.Render<ErrorBoundary>(eb => eb
            .Add(x => x.ErrorContent, ex => b => b.AddContent(0, $"boundary caught: {ex.Message}"))
            .AddChildContent<ObservableView<int>>(p => p
                .Add(x => x.Stream, first)
                .Add(x => x.Dependencies, "a")
                .Add(x => x.ChildContent, child)));

        Assert.Equal("", cut.Markup.Trim()); // zero hard-coded loading markup when Loading is unset

        first.OnNext(1);
        cut.WaitForAssertion(() => Assert.Contains("value 1", cut.Markup));

        var inner = cut.FindComponent<ObservableView<int>>();
        inner.Render(p => p.Add(x => x.Stream, second).Add(x => x.Dependencies, "a"));
        first.OnNext(2);
        cut.WaitForAssertion(() => Assert.Contains("value 2", cut.Markup));
        Assert.False(second.HasObservers);

        inner.Render(p => p.Add(x => x.Stream, second).Add(x => x.Dependencies, "b"));
        Assert.False(first.HasObservers);
        second.OnError(new InvalidOperationException("boom"));
        cut.WaitForAssertion(() => Assert.Contains("boundary caught: boom", cut.Markup));
    }

    [Fact]
    public void DeferRendering_HoldsPreviousContentAcrossTransitions_AndElectricDefaultsCascade()
    {
        var first = new Subject<string>();
        var second = new Subject<string>();
        RenderFragment<string> child = v => b => b.AddContent(0, $"screen:{v}");

        var cut = _ctx.Render<ElectricDefaults>(d => d
            .Add(x => x.DeferRendering, true)
            .Add(x => x.Loading, b => b.AddContent(0, "custom-loading"))
            .Add(x => x.ErrorContent, ex => b => b.AddContent(0, $"default-err:{ex.Message}"))
            .AddChildContent<ObservableView<string>>(p => p
                .Add(x => x.Stream, first)
                .Add(x => x.Dependencies, "session-1")
                .Add(x => x.ChildContent, child)));

        // DeferRendering skips Loading on initial mount too until data arrives.
        Assert.Equal("", cut.Markup.Trim());

        first.OnNext("alpha");
        cut.WaitForAssertion(() => Assert.Contains("screen:alpha", cut.Markup));

        // Transitioning to session-2 keeps screen:alpha on screen while session-2 is still loading.
        var view = cut.FindComponent<ObservableView<string>>();
        view.Render(p => p.Add(x => x.Stream, second).Add(x => x.Dependencies, "session-2"));
        Assert.Contains("screen:alpha", cut.Markup);
        Assert.DoesNotContain("custom-loading", cut.Markup);

        second.OnNext("beta");
        cut.WaitForAssertion(() => Assert.Contains("screen:beta", cut.Markup));

        // Errors still surface immediately through ElectricDefaults.ErrorContent.
        second.OnError(new InvalidOperationException("broken"));
        cut.WaitForAssertion(() => Assert.Contains("default-err:broken", cut.Markup));
    }

    [Fact]
    public void UseObservable_SubscribesOncePerCallSite_AcrossRenders()
    {
        var subscriptions = 0;
        var subject = new BehaviorSubject<int>(7);
        var source = Observable.Defer(() =>
        {
            Interlocked.Increment(ref subscriptions);
            return subject;
        });

        var cut = _ctx.Render<HookProbe>(p => p.Add(x => x.Source, source));
        Assert.Contains("7", cut.Markup); // a replaying source shows its value in the first render
        Assert.Equal(1, cut.Instance.Renders); // and doesn't trigger a second one

        cut.Render();
        cut.Render();
        subject.OnNext(8);
        cut.WaitForAssertion(() => Assert.Contains("8", cut.Markup));
        Assert.Equal(1, subscriptions);

        cut.Instance.Dispose();
        Assert.False(subject.HasObservers);
    }

    [Fact]
    public async Task ShapeView_SupportsShapeDefinition_EmptyTemplate_AndUseShapeIndexAndSelectorHooks()
    {
        var r1 = Guid.NewGuid();
        var insertGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var statusGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = await FakeElectric.StartAsync(async (ctx, i) =>
        {
            switch (i)
            {
                case 0:
                    await FakeElectric.WriteJsonAsync(ctx, $"[{FakeElectric.UpToDate}]");
                    break;
                case 1:
                    await insertGate.Task.WaitAsync(ctx.RequestAborted);
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $"[{FakeElectric.Insert("r1", r1, "alpha")},{FakeElectric.UpToDate}]",
                        offset: "0_1",
                        cursor: "c1",
                        schema: null);
                    break;
                case 2:
                    await statusGate.Task.WaitAsync(ctx.RequestAborted);
                    await FakeElectric.WriteJsonAsync(
                        ctx,
                        $$$"""[{"key":"r1","headers":{"operation":"update"},"value":{"id":"{{{r1}}}","status":"busy"}},{{{FakeElectric.UpToDate}}}]""",
                        offset: "0_2",
                        cursor: "c2",
                        schema: null);
                    break;
                default:
                    await FakeElectric.HangAsync(ctx);
                    break;
            }
        });

        await using var client = server.CreateElectricClient(o => o.TypeInfoResolver = TestElectricJsonContext.Default);
        _ctx.Services.AddSingleton<IElectricClient>(client);

        var shapeDef = ShapeDefinition.ForTable<FakeRunnerRow>("runners");
        RenderFragment<ShapeState<FakeRunnerRow>> child = s => b => b.AddContent(0, $"rows:{string.Join(",", s.Rows.Select(r => r.Label))}");

        var cut = _ctx.Render<ShapeView<FakeRunnerRow>>(p => p
            .Add(x => x.Shape, shapeDef)
            .Add(x => x.Empty, b => b.AddContent(0, "no-runners"))
            .Add(x => x.ChildContent, child));

        cut.WaitForAssertion(() => Assert.Contains("no-runners", cut.Markup), TimeSpan.FromSeconds(5));

        var countProbe = _ctx.Render<CountSelectorProbe>(p => p.Add(x => x.Shape, shapeDef));
        Assert.Contains("count:0", countProbe.Markup);
        var rendersAfterEmpty = countProbe.Instance.Renders;

        insertGate.SetResult();
        cut.WaitForAssertion(() => Assert.Contains("rows:alpha", cut.Markup), TimeSpan.FromSeconds(5));
        countProbe.WaitForAssertion(() => Assert.Contains("count:1", countProbe.Markup), TimeSpan.FromSeconds(5));
        var rendersAfterInsert = countProbe.Instance.Renders;
        Assert.True(rendersAfterInsert > rendersAfterEmpty);

        // Index hook resolves r1 on first render from warm cache without rebuilding on re-render.
        var indexProbe = _ctx.Render<IndexHookProbe>(p => p.Add(x => x.Shape, shapeDef).Add(x => x.LookupId, r1));
        Assert.Contains("found:alpha:idle", indexProbe.Markup);

        // Status update mutates the row (updating IndexHookProbe), while CountSelectorProbe does NOT re-render!
        statusGate.SetResult();
        indexProbe.WaitForAssertion(() => Assert.Contains("found:alpha:busy", indexProbe.Markup), TimeSpan.FromSeconds(5));
        Assert.Equal(rendersAfterInsert, countProbe.Instance.Renders);

        // Dynamic selector closure over a component parameter updates immediately on re-render when the parameter changes!
        var filterProbe = _ctx.Render<FilteredSelectorProbe>(p => p.Add(x => x.Shape, shapeDef).Add(x => x.StatusFilter, "idle"));
        Assert.Contains("matched:none", filterProbe.Markup);

        filterProbe.Render(p => p.Add(x => x.Shape, shapeDef).Add(x => x.StatusFilter, "busy"));
        Assert.Contains("matched:alpha", filterProbe.Markup);

        // Closure keySelector in UseShapeIndex does NOT rebuild the index across re-renders unless dependencies change!
        var closureIndexProbe = _ctx.Render<ClosureIndexProbe>(p =>
            p.Add(x => x.Shape, shapeDef).Add(x => x.KeyByStatus, false).Add(x => x.UnrelatedCounter, 1));
        closureIndexProbe.WaitForAssertion(() => Assert.NotNull(closureIndexProbe.Instance.LastIndex));
        var initialDict = closureIndexProbe.Instance.LastIndex!;
        Assert.True(initialDict.ContainsKey("alpha"));

        closureIndexProbe.Render(p =>
            p.Add(x => x.Shape, shapeDef).Add(x => x.KeyByStatus, false).Add(x => x.UnrelatedCounter, 2));
        Assert.Same(initialDict, closureIndexProbe.Instance.LastIndex);

        closureIndexProbe.Render(p =>
            p.Add(x => x.Shape, shapeDef).Add(x => x.KeyByStatus, true).Add(x => x.UnrelatedCounter, 2));
        closureIndexProbe.WaitForAssertion(() => Assert.True(closureIndexProbe.Instance.LastIndex!.ContainsKey("busy")));
    }

    public async ValueTask DisposeAsync() => await _ctx.DisposeAsync();

    private sealed class HookProbe : ElectricComponentBase
    {
        [Parameter]
        public IObservable<int> Source { get; set; } = default!;

        public int Renders { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            Renders++;
            var live = UseObservable(Source);
            builder.AddContent(0, live.HasValue ? live.Value.ToString() : "loading");
        }
    }

    private sealed class CountSelectorProbe : ElectricComponentBase
    {
        [Parameter]
        public ShapeDefinition<FakeRunnerRow> Shape { get; set; }

        public int Renders { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            Renders++;
            var count = UseShape(Shape, s => s.Rows.Count);
            builder.AddContent(0, count.HasValue ? $"count:{count.Value}" : "loading");
        }
    }

    private sealed class IndexHookProbe : ElectricComponentBase
    {
        [Parameter]
        public ShapeDefinition<FakeRunnerRow> Shape { get; set; }

        [Parameter]
        public Guid LookupId { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var byId = UseShapeIndex(Shape, r => r.Id);
            if (byId is not null && byId.TryGetValue(LookupId, out var row))
            {
                builder.AddContent(0, $"found:{row.Label}:{row.Status}");
            }
        }
    }

    private sealed class FilteredSelectorProbe : ElectricComponentBase
    {
        [Parameter]
        public ShapeDefinition<FakeRunnerRow> Shape { get; set; }

        [Parameter]
        public string StatusFilter { get; set; } = "idle";

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var labels = UseShape(
                Shape,
                s => string.Join(",", s.Rows.Where(r => r.Status == StatusFilter).Select(r => r.Label)));
            builder.AddContent(0, labels.HasValue ? $"matched:{(labels.Value is { Length: > 0 } v ? v : "none")}" : "loading");
        }
    }

    private sealed class ClosureIndexProbe : ElectricComponentBase
    {
        [Parameter]
        public ShapeDefinition<FakeRunnerRow> Shape { get; set; }

        [Parameter]
        public bool KeyByStatus { get; set; }

        [Parameter]
        public int UnrelatedCounter { get; set; }

        public System.Collections.Immutable.ImmutableDictionary<string, FakeRunnerRow>? LastIndex { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var useStatus = KeyByStatus;
            LastIndex = UseShapeIndex(Shape, r => useStatus ? r.Status : r.Label, dependencies: useStatus);
            builder.AddContent(0, $"{UnrelatedCounter}:{LastIndex?.Count ?? 0}");
        }
    }
}
