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
    public async Task Fields_FollowRowsSearchAndParameters_AndRebuildOnlyWhenTheInputChanges()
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
    public void ATableWorksInALambda()
    {
        using var table = new FakeLiveTable<Answer, int>(a => a.Id);
        table.Upsert(new Answer(1, 1, "a"), new Answer(2, 1, "b"));
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });

        var all = binder.LiveQuery(table, static t => t);
        Assert.True(all.IsLoading);
        table.SetSynced();
        Assert.False(all.IsLoading);
        Assert.Equal(["a", "b"], all.Select(a => a.Text));
        Assert.Equal(["b"], binder.LiveQuery(table, static t => t, Comparer<Answer>.Create((x, y) => y.Id.CompareTo(x.Id)), limit: 1).Select(a => a.Text));
    }

    [Fact]
    public void AQueryWithoutALambdaDoesNotCompile()
    {
        foreach (var type in new[] { typeof(LiveBinder), typeof(LiveComponentBase) })
        {
            var refused = type
                .GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Select(m => (Name: $"{m.Name}({m.GetParameters().FirstOrDefault()?.ParameterType.Name})", Attribute: m.GetCustomAttributes(typeof(ObsoleteAttribute), false).Cast<ObsoleteAttribute>().SingleOrDefault()))
                .Where(m => m.Attribute is not null)
                .OrderBy(m => m.Name, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(["LiveQuery(Func`1)", "LiveQuery(IObservable`1)", "LiveValue(Func`1)"], refused.Select(m => m.Name));
            Assert.All(refused, m => Assert.True(m.Attribute!.IsError));
            Assert.All(refused, m => Assert.Contains("then a static lambda", m.Attribute!.Message, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ALiveValueIsLoadingUntilItHasAValue()
    {
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        var source = new System.Reactive.Subjects.Subject<int>();
        var value = binder.LiveValue(source, static s => s, 0);
        Assert.True(value.IsLoading);
        source.OnNext(0);
        Assert.False(value.IsLoading);

        var failing = new System.Reactive.Subjects.Subject<int>();
        var failed = binder.LiveValue(failing, static s => s, 0);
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
            _all = LiveQuery((Table, Search), static x => x.Table.Where(r => r.Text.Contains(x.Search.Value)));

        protected override Task OnInitializedAsync() => Load;

        protected override void OnParametersSet() =>
            Answers = LiveQuery(
                (Table, RunId, Search),
                static x => x.Table.Where(r => r.RunId == x.RunId && r.Text.Contains(x.Search.Value)));

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, $"all={Ids(_all)} run={(Answers is null or { IsLoading: true } ? "loading" : Ids(Answers))}");

        private static string Ids(LiveQuery<Answer> query) => string.Join(",", query.Items.Select(r => r.Id).Order());
    }
}
