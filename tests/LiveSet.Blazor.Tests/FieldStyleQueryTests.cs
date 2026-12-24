using Bunit;
using LiveSet.Testing;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor.Tests;

/// <summary>Queries created in lifecycle methods and kept in fields, the style the guide leads with.</summary>
public sealed class FieldStyleQueryTests : IAsyncDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly InMemoryLiveSource<Answer, int> _source = new(r => r.Id);

    public FieldStyleQueryTests()
    {
        _ctx.Services.AddLiveSet().AddBlazor().AddTable<Answer, int>(r => r.Id, t => t.InMemory(_source));
        _source.Default.Reset([new(1, 1, "a"), new(2, 1, "b"), new(3, 2, "a")]);
    }

    public ValueTask DisposeAsync() => _ctx.DisposeAsync();

    [Fact]
    public async Task Fields_FollowRowsSearchAndParameters_AndRebuildOnlyWhenDependenciesChange()
    {
        var cut = _ctx.Render<AnswersPage>(p => p.Add(x => x.RunId, 1));
        cut.WaitForAssertion(() => Assert.Equal("all=1,2,3 run=1,2", cut.Markup));
        var query = cut.Instance.Answers;

        cut.Render(p => p.Add(x => x.RunId, 1));
        Assert.Same(query, cut.Instance.Answers); // OnParametersSet ran again: same query

        await cut.InvokeAsync(() => cut.Instance.Search.Value = "a");
        cut.WaitForAssertion(() => Assert.Equal("all=1,3 run=1", cut.Markup));
        Assert.Same(query, cut.Instance.Answers);

        cut.Render(p => p.Add(x => x.RunId, 2));
        cut.WaitForAssertion(() => Assert.Equal("all=1,3 run=3", cut.Markup));
        Assert.NotSame(query, cut.Instance.Answers);

        _source.Default.Reset([new(4, 2, "aa")]);
        cut.WaitForAssertion(() => Assert.Equal("all=4 run=4", cut.Markup));
    }

    [Fact]
    public void AnAwaitInOnInitializedAsync_RendersBeforeOnParametersSet_WithTheFieldStillNull()
    {
        var gate = new TaskCompletionSource();
        var cut = _ctx.Render<AnswersPage>(p => p.Add(x => x.RunId, 1).Add(x => x.Load, gate.Task));
        Assert.Equal("all=1,2,3 run=loading", cut.Markup);

        gate.SetResult();
        cut.WaitForAssertion(() => Assert.Equal("all=1,2,3 run=1,2", cut.Markup));
    }

    [Fact]
    public void EarlierNames_BindTheSameWay()
    {
        var table = _ctx.Services.GetRequiredService<ILiveTable<Answer, int>>();
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });

        LiveQuery<Answer> Query(string? key) => binder.UseLiveQuery(() => table.Where(r => r.RunId == 1), limit: 1, key: key);
        Assert.Single(Query("x").Items);
        Assert.Same(Query("x"), Query("x"));
        Assert.NotSame(Query("x"), Query("y"));
        Assert.Equal(3, binder.UseLiveQuery(table).Items.Count);
        Assert.Equal(3, binder.UseLiveQuery(() => table.Connect()).Items.Count);
        Assert.Equal(3, binder.UseLiveQuery(() => table.Connect(), waitFor: [table]).Items.Count);
        Assert.Equal("b", binder.UseLiveRow(table, 2).Value!.Text);

        // Another name for the same call site: a component that mixes them gets one variable.
        var variable = binder.UseReactiveVar(value: 5, key: "v", callerFile: "f", callerLine: 1, callerValue: "x");
        Assert.Same(variable, binder.ReactiveVar(value: 6, key: "v", callerFile: "f", callerLine: 1, callerValue: "x"));
        Assert.Equal(6, variable.Value);
        Assert.Equal(5, binder.ReactiveVar(5).Value);
        Assert.Equal(5, binder.UseLiveValue(() => System.Reactive.Linq.Observable.Return(5), 0).Value);
    }

    [Fact]
    public void ATableWorksInALambda()
    {
        using var table = new FakeLiveTable<Answer, int>(a => a.Id);
        table.Upsert(new Answer(1, 1, "a"), new Answer(2, 1, "b"));
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });

        var all = binder.LiveQuery(() => table);
        Assert.True(all.IsLoading);
        table.SetSynced();
        Assert.False(all.IsLoading);
        Assert.Equal(["a", "b"], all.Select(a => a.Text));
        Assert.Equal(["b"], binder.LiveQuery(() => table, Comparer<Answer>.Create((x, y) => y.Id.CompareTo(x.Id)), limit: 1).Select(a => a.Text));
    }

    [Fact]
    public void AQueryWithoutALambdaDoesNotCompile()
    {
        foreach (var type in new[] { typeof(LiveBinder), typeof(LiveComponentBase) })
        {
            var direct = Assert.Single(
                type.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic),
                m => m.Name == "LiveQuery" && m.GetParameters()[0].ParameterType.Name == "IObservable`1");
            var attribute = Assert.Single(direct.GetCustomAttributes(typeof(ObsoleteAttribute), false).Cast<ObsoleteAttribute>());
            Assert.True(attribute.IsError);
            Assert.Contains("Pass a lambda", attribute.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ALiveValueIsLoadingUntilItHasAValue()
    {
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        var source = new System.Reactive.Subjects.Subject<int>();
        var value = binder.LiveValue(() => source, 0);
        Assert.True(value.IsLoading);
        source.OnNext(0);
        Assert.False(value.IsLoading);

        var failing = new System.Reactive.Subjects.Subject<int>();
        var failed = binder.LiveValue(() => failing, 0);
        failing.OnError(new InvalidOperationException("no"));
        Assert.False(failed.IsLoading);
        Assert.NotNull(failed.Error);
    }

    public sealed record Answer(int Id, int RunId, string Text);

    public sealed class AnswersPage : LiveComponentBase
    {
        private LiveQuery<Answer> _all = default!;

        [Inject]
        private ILiveTable<Answer, int> Table { get; set; } = default!;

        [Parameter]
        public int RunId { get; set; }

        [Parameter]
        public Task Load { get; set; } = Task.CompletedTask;

        public ReactiveVar<string> Search { get; } = new("");

        public LiveQuery<Answer>? Answers { get; private set; }

        protected override void OnInitialized() =>
            _all = LiveQuery(() => Table.Where(r => r.Text.Contains(Search.Value)));

        protected override Task OnInitializedAsync() => Load;

        protected override void OnParametersSet()
        {
            var runId = RunId;
            Answers = LiveQuery(
                () => Table.Where(r => r.RunId == runId && r.Text.Contains(Search.Value)),
                dependencies: runId);
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, $"all={Ids(_all)} run={(Answers is null or { IsLoading: true } ? "loading" : Ids(Answers))}");

        private static string Ids(LiveQuery<Answer> query) => string.Join(",", query.Items.Select(r => r.Id).Order());
    }
}
