using LiveSet.Blazor.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace LiveSet.Blazor.Analyzers.Tests;

public sealed class QueryInputAnalyzerTests
{
    [Theory]
    [InlineData("LiveQuery(Todos);")]
    [InlineData("LiveQuery(Todos, order: LiveOrder.By((Todo t) => t.Id), limit: Limit);")]
    [InlineData("LiveQuery(Todos, static todos => todos.Where(t => t.Id > 0));")]
    [InlineData("LiveQuery((Todos, RunId, _search), static x => x.Todos.Where(t => t.RunId == x.RunId && t.Text.Contains(x._search.Value)));")]
    [InlineData("LiveQuery((Todos, Filter.Text), static x => x.Todos.Where(t => t.Text == x.Text));")]
    [InlineData("LiveQuery(new { Todos, RunId }, static x => x.Todos.Where(t => t.RunId == x.RunId));")]
    [InlineData("LiveQuery(Todos, static todos => todos.Connect(), [Todos]);")]
    [InlineData("LiveQuery(Todos, StaticQuery);")]
    [InlineData("LiveValue(Todos, static todos => todos.Connect().Count(), 0);")]
    [InlineData("var binder = new LiveBinder(InvokeAsync, StateHasChanged); binder.LiveQuery(Todos, static todos => todos.Where(t => t.Id > 0));")]
    [InlineData("System.Func<ILiveTable<Todo, int>, LiveStream<Todo, int>> passedOn = static todos => todos.Query(); LiveQuery(Todos, passedOn);")]
    [InlineData("LiveRow(Todos, RunId);")]
    public async Task ExplicitInput_IsNotReported(string statement) => Assert.Empty(await AnalyzeAsync(statement));

    [Theory]
    [InlineData("LiveQuery(Todos, todos => todos.Where(t => t.Id > 0));", "add 'static'")]
    [InlineData("LiveQuery(Todos, todos => todos.Where(t => t.RunId == RunId));", "pass 'RunId' in the input")]
    [InlineData("LiveQuery(Todos, todos => todos.Where(t => t.Text == Filter.Text));", "pass 'Filter.Text' in the input")]
    [InlineData("LiveQuery(Todos, todos => todos.Filter(t => t.Text == (Maybe ?? Filter).Text));", "pass 'Maybe.Text', 'Filter.Text' in the input")]
    [InlineData("LiveQuery(Todos, todos => todos.Filter(t => t.Text == Maybe?.Text));", "pass 'Maybe.Text' in the input")]
    [InlineData("LiveQuery(Todos, todos => todos.Where(t => t.Text.Contains(_search.Value)));", "pass '_search' in the input")]
    [InlineData("var id = RunId; LiveQuery(0, _ => Todos.Where(t => t.RunId == id));", "pass 'Todos', 'id' in the input")]
    [InlineData("LiveQuery(Todos, delegate(ILiveTable<Todo, int> todos) { return todos.Query(); });", "add 'static'")]
    [InlineData("LiveQuery(Todos, RunId == 0 ? (System.Func<ILiveTable<Todo, int>, LiveStream<Todo, int>>)(static todos => todos.Query()) : todos => todos.Query());", "add 'static'")]
    [InlineData("LiveQuery(Todos, todos => todos.Connect(), [Todos]);", "add 'static'")]
    [InlineData("LiveValue(Todos, todos => todos.Connect().Count(), 0);", "add 'static'")]
    [InlineData("LiveQuery(Todos, InstanceQuery);", "make 'InstanceQuery' static")]
    [InlineData("var binder = new LiveBinder(InvokeAsync, StateHasChanged); binder.LiveQuery(Todos, todos => todos.Query());", "add 'static'")]
    public async Task LambdaThatIsNotStatic_IsAnError(string statement, string advice)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(statement));
        Assert.Equal(("LIVESET001", DiagnosticSeverity.Error), (diagnostic.Id, diagnostic.Severity));
        Assert.Contains(advice, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("LiveQuery(this, static page => page.Todos.Where(t => t.RunId == page.RunId));", "'this'")]
    [InlineData("var page = this; LiveQuery(page, static p => p.Todos.Where(t => t.RunId == p.RunId));", "'page'")]
    [InlineData("LiveQuery((Todos, this), static x => x.Todos.Query());", "'this'")]
    [InlineData("LiveQuery(new { Todos, Page = this }, static x => x.Todos.Query());", "'this'")]
    [InlineData("LiveQuery((Todos, _others), static x => x.Todos.Query());", "'_others'")]
    [InlineData("LiveValue((Todos, _others), static x => x.Todos.Connect().Count(), 0);", "'_others'")]
    public async Task InputThatHidesChanges_IsAnError(string statement, string named)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(statement));
        Assert.Equal(("LIVESET003", DiagnosticSeverity.Error), (diagnostic.Id, diagnostic.Severity));
        Assert.Contains(named, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("LiveQuery(Todos, static t => t.Query(), order: LiveOrder.By((Todo t) => t.Id == RunId));", "add it to the input")]
    [InlineData("var id = RunId; LiveQuery(Todos, static t => t.Query(), order: LiveOrder.By((Todo t) => t.Id == id));", "add it to the input")]
    [InlineData("LiveQuery(Todos, static t => t.Query(), order: Descending ? LiveOrder.ByDescending((Todo t) => t.Id) : LiveOrder.By((Todo t) => t.Id));", "add it to the input")]
    [InlineData("LiveQuery(Todos, static t => t.Query(), order: Order);", "'Order' does nothing; add it to the input")]
    [InlineData("LiveQuery(Todos, Order);", "LiveQuery((table, Order), static x => x.table, ...)")]
    [InlineData("var order = Descending ? LiveOrder.ByDescending((Todo t) => t.Id) : LiveOrder.By((Todo t) => t.Id); LiveQuery(Todos, order);", "(table, order)")]
    [InlineData("LiveQuery((Todos, _search), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Text.Contains(_search.Value)));", "'_search.Value' does nothing; add it to the input")]
    [InlineData("var search = ReactiveVar(Filter.Text); LiveQuery(Todos, order: LiveOrder.By((Todo t) => t.Text.Contains(search.Value)));", "(table, search.Value)")]
    [InlineData("LiveQuery(Todos, order: LiveOrder.By((Todo t) => t.Text == Filter.Text));", "(table, Filter.Text)")]
    [InlineData("LiveQuery((Todos, Filter), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Text == Filter.Text));", "'Filter.Text' does nothing; add it to the input")]
    [InlineData("LiveQuery(Todos, order: LiveOrder.By((Todo t) => t.Text == (Maybe?.Text ?? \"\")));", "(table, Maybe.Text)")]
    [InlineData("LiveQuery((Todos, Maybe), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Id == Maybe?.Text.Length));", "'Maybe.Text' does nothing; add it to the input")]
    [InlineData("LiveQuery(Todos, order: CurrentOrder);", "(table, Descending)")]
    [InlineData("var order = CurrentOrder; LiveQuery(Todos, order);", "(table, order)")]
    [InlineData("var order = MakeOrder(); LiveQuery(Todos, order);", "(table, order)")]
    [InlineData("var text = ReadText(); LiveQuery(Todos, order: LiveOrder.By((Todo t) => t.Text == text));", "(table, text)")]
    [InlineData("LiveOrder<Todo> Local() => Descending ? LiveOrder.ByDescending((Todo t) => t.Id) : LiveOrder.By((Todo t) => t.Id); LiveQuery(Todos, Local());", "(table, Descending)")]
    [InlineData("LiveQuery(Todos, order: LiveOrder.By((Todo t) => t.Text == (Maybe ?? Filter).Text));", "(table, Maybe.Text)")]
    [InlineData("LiveQuery(Todos, order: LiveOrder.By((Todo t) => t.Text == (Boxed as FilterState)!.Text));", "(table, Boxed.Text)")]
    [InlineData("LiveQuery(Todos, order: MakeOrder());", "(table, Descending)")]
    [InlineData("LiveQuery(Todos, order: ThroughBoth());", "(table, Descending)")]
    [InlineData("var filter = Filter; LiveQuery(Todos, order: LiveOrder.By((Todo t) => t.Text == filter.Text));", "(table, filter.Text)")]
    [InlineData("LiveQuery<Todo> Sorted(System.Collections.Generic.IComparer<Todo> order) => LiveQuery(Todos, order); Sorted(LiveOrder.By((Todo t) => t.Id));", "(table, order)")]
    [InlineData("var first = 1; if (RunId == 0) { first = 2; } LiveQuery(Todos, static t => t.Query(), order: LiveOrder.By((Todo t) => t.Id == first));", "add it to the input")]
    [InlineData("LiveQuery(Todos, order: LiveOrder.By((Todo t) => t.Id == RunId));", "LiveQuery((table, RunId), static x => x.table, ...)")]
    public async Task OrderFromAValueOutsideTheInput_IsAWarning(string statement, string advice)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(statement));
        Assert.Equal(("LIVESET004", DiagnosticSeverity.Warning), (diagnostic.Id, diagnostic.Severity));
        Assert.Contains(advice, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("LiveQuery((Todos, RunId), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Id == RunId));")]
    [InlineData("var id = RunId; LiveQuery((Todos, id), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Id == id));")]
    [InlineData("var first = ReactiveVar(RunId); LiveQuery((Todos, first), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Id));")]
    [InlineData("var first = 1; LiveQuery(Todos, static t => t.Query(), order: LiveOrder.By((Todo t) => t.Id == first));")]
    [InlineData("var order = LiveOrder.By((Todo t) => t.Id); LiveQuery(Todos, static t => t.Query(), order: order);")]
    [InlineData("LiveQuery((Todos, Order), static x => x.Todos.Query(), order: Order);")]
    [InlineData("LiveQuery((Todos, _search.Value), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Text.Contains(_search.Value)));")]
    [InlineData("LiveQuery((Todos, Filter.Text), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Text == Filter.Text));")]
    [InlineData("LiveQuery((Todos, Filter.Text.Length), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Id == Filter.Text.Length));")]
    [InlineData("LiveQuery((Todos, Descending), static x => x.Todos.Query(), order: CurrentOrder);")]
    [InlineData("LiveQuery((Todos, Descending), static x => x.Todos.Query(), order: MakeOrder());")]
    [InlineData("LiveQuery((Todos, CurrentOrder), static x => x.Todos.Query(), order: CurrentOrder);")]
    [InlineData("LiveQuery(Todos, order: FixedOrder());")]
    [InlineData("var order = FixedOrder(); LiveQuery(Todos, order);")]
    [InlineData("var order = CurrentOrder; LiveQuery((Todos, Descending), static x => x.Todos.Query(), order);")]
    [InlineData("LiveOrder<Todo> Local() => LiveOrder.By((Todo t) => t.Id); LiveQuery(Todos, Local());")]
    [InlineData("LiveQuery((Todos, Replaced), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Text == Replaced.Text));")]
    [InlineData("LiveQuery((Todos, Replaced.Text), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Text == Replaced.Text));")]
    [InlineData("var text = Filter.Text; LiveQuery((Todos, text), static x => x.Todos.Query(), order: LiveOrder.By((Todo t) => t.Text == text));")]
    [InlineData("LiveQuery(Todos, static t => t.Query(), order: LiveOrder.By((Todo t) => t.Id == Fixed));")]
    public async Task OrderFromTheInputOrFixed_IsNotReported(string statement) => Assert.Empty(await AnalyzeAsync(statement));

    /// <summary>What someone types first, or knows from another library. The compiler refuses it with an example of the right call.</summary>
    [Theory]
    [InlineData("LiveQuery(() => Todos.Where(t => t.RunId == RunId));")]
    [InlineData("LiveQuery(() => Todos.Where(t => t.Id > 0), LiveOrder.By((Todo t) => t.Id), 5);")]
    [InlineData("LiveQuery(() => Todos.Connect(), waitFor: [Todos]);")]
    [InlineData("LiveQuery(Todos.Where(t => t.Id > 0));")]
    [InlineData("LiveValue(() => Todos.Connect().Count(), 0);")]
    public void AQueryWithoutInput_IsRefusedWithAnExample(string statement)
    {
        var error = Assert.Single(Compile(statement).GetDiagnostics(), static d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("CS0619", error.Id);
        Assert.Contains("then a static lambda that builds it", error.GetMessage(), StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<Diagnostic>> AnalyzeAsync(string statement)
    {
        var compilation = Compile(statement);
        Assert.Empty(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));
        return await compilation.WithAnalyzers([new QueryInputAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    }

    private static CSharpCompilation Compile(string statement) => CSharpCompilation.Create(
        "QueryInputTest",
        [CSharpSyntaxTree.ParseText($$"""
            #nullable enable
            using DynamicData;
            using DynamicData.Aggregation;
            using LiveSet;
            using LiveSet.Blazor;

            public sealed record Todo(int Id, int RunId, string Text);
            public sealed class FilterState { public string Text { get; set; } = ""; }
            public sealed class Page : LiveComponentBase
            {
                private const int Fixed = 1;
                private readonly ReactiveVar<string> _search = new("");
                private LiveQuery<Todo>? _others;
                public ILiveTable<Todo, int> Todos { get; set; } = default!;
                public int RunId { get; set; }
                public int Limit { get; set; }
                public bool Descending { get; set; }
                public System.Collections.Generic.IComparer<Todo>? Order { get; set; }
                public FilterState Filter { get; } = new();
                public FilterState? Maybe { get; }
                private object Boxed { get; } = new FilterState();
                private string ReadText() => Filter.Text;
                private LiveOrder<Todo> CurrentOrder => Descending ? LiveOrder.ByDescending((Todo t) => t.Id) : LiveOrder.By((Todo t) => t.Id);
                private LiveOrder<Todo> MakeOrder() { if (Descending) { return LiveOrder.ByDescending((Todo t) => t.Id); } return LiveOrder.By((Todo t) => t.Id); }
                private LiveOrder<Todo> ThroughBoth() => Descending ? ThroughBoth() : CurrentOrder;
                private LiveOrder<Todo> FixedOrder() => LiveOrder.By((Todo t) => t.Id == Fixed);
                public Todo Replaced { get; set; } = new(0, 0, "");
                private static LiveStream<Todo, int> StaticQuery(ILiveTable<Todo, int> todos) => todos.Query();
                private LiveStream<Todo, int> InstanceQuery(ILiveTable<Todo, int> todos) => todos.Query();
                protected override void OnParametersSet()
                {
                    _others = null;
                    {{statement}}
                }
            }
            """)],
        TestReferences.All,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
}
