using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using DynamicData;
using LiveSet.Blazor.Analyzers;
using Microsoft.AspNetCore.Components;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging;

namespace LiveSet.Blazor.Analyzers.Tests;

public sealed class ExhaustiveDependenciesAnalyzerTests
{
    private static readonly ImmutableArray<MetadataReference> References = BuildMetadataReferences();

    private const string CommonPreamble = """
        #nullable enable
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Linq.Expressions;
        using System.Reactive.Linq;
        using System.Reactive.Subjects;
        using System.Threading;
        using System.Threading.Tasks;
        using DynamicData;
        using DynamicData.Aggregation;
        using LiveSet;
        using LiveSet.Blazor;
        using Microsoft.AspNetCore.Components;
        using Microsoft.AspNetCore.Components.Rendering;
        using Microsoft.Extensions.Logging;

        public sealed record Todo(int Id, int ProjectId, string Title, int Priority = 0, bool Done = false, int? CategoryId = null);
        public sealed record Project(int Id, string Name);
        public sealed class FilterState
        {
            public int CategoryId { get; set; }
            public string Search { get; set; } = "";
            public NestedFilter? Nested { get; set; }
            public IEqualityComparer<string> Eq { get; set; } = StringComparer.Ordinal;
        }
        public sealed class NestedFilter
        {
            public int TagId { get; set; }
        }
        public sealed class MyService
        {
            public int TenantId { get; set; }
            public bool Allow(Todo todo) => todo.ProjectId == TenantId;
        }
        """;

    [Fact]
    public async Task ParameterCapturedInUseLiveQuery_ReportsLIVESET001()
    {
        const string source = CommonPreamble + """

            public sealed class ProjectTodos : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var rows = UseLiveQuery(() => Todos.Where(t => t.ProjectId == ProjectId));
                    _ = rows;
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        var diag = Assert.Single(diagnostics);
        Assert.Equal(ExhaustiveDependenciesAnalyzer.DiagnosticId, diag.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diag.Severity);
        Assert.Equal(
            "Live query captures 'ProjectId' without tracking it; wrap it in ReactiveVar(...) for incremental updates or pass it in 'dependencies' to rebuild when it changes",
            diag.GetMessage());
        Assert.Equal("ProjectId", GetHighlightedText(source, diag));
    }

    [Theory]
    [InlineData("_rows.Items.Any(r => r.Id == t.Id)")]
    [InlineData("_rows!.Any(r => r.Id == t.Id)")]
    [InlineData("_rows.First().Id == t.Id")]
    [InlineData("_rows[0].Id == t.Id")]
    [InlineData("_rows[^1].Id == t.Id")]
    [InlineData("((IEnumerable<Todo>)_rows).Contains(t)")]
    [InlineData("new List<Todo>([.. _rows]).Contains(t)")]
    [InlineData("Among(_rows, t)")]
    [InlineData("AmongQuery(_rows, t)")]
    [InlineData("_rows?.Any(r => r.Id == t.Id) == true")]
    [InlineData("_rows?.First().Id == t.Id")]
    [InlineData("_rows?[0].Id == t.Id")]
    [InlineData("_rows is [_, ..]")]
    [InlineData("_rows is { Count: > 0 }")]
    [InlineData("_rows is LiveQuery<Todo> q && q.Contains(t)")]
    [InlineData("_rows is { } q && q.Contains(t)")]
    [InlineData("(_rows ?? _rows!).Contains(t)")]
    public async Task ReadingALiveQueryAsAList_IsASnapshot_UnlessItsItemsAreADependency(string condition)
    {
        string Source(string arguments) => CommonPreamble + $$"""

            public sealed class Related : LiveComponentBase
            {
                [Inject] private ILiveTable<Todo, int> Todos { get; set; } = default!;
                private LiveQuery<Todo> _rows = default!;
                private static bool Among(IEnumerable<Todo> rows, Todo todo) => rows.Contains(todo);
                private static bool AmongQuery(LiveQuery<Todo>? rows, Todo todo) => rows!.Contains(todo);

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _rows = UseLiveQuery(() => Todos.Where(t => t.Done));
                    _ = UseLiveQuery(() => Todos.Filter(t => {{condition}}){{arguments}});
                }
            }
            """;

        var diagnostic = Assert.Single(await GetAnalyzerDiagnosticsAsync(Source("")));
        Assert.Contains("'_rows.Items'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(await GetAnalyzerDiagnosticsAsync(Source(", dependencies: _rows.Items")));

        // The query itself is always the same object, so listing it changes nothing.
        Assert.Single(await GetAnalyzerDiagnosticsAsync(Source(", dependencies: _rows")));
    }

    [Theory]
    [InlineData("_rows == null")]
    [InlineData("null != _rows")]
    [InlineData("_rows is null")]
    [InlineData("_rows is not null")]
    [InlineData("_rows is { }")]
    [InlineData("_rows.WaitForLoadAsync() == null")]
    [InlineData("_rows?.WaitForLoadAsync() == null")]
    public async Task UsingALiveQueryWithoutItsRows_IsFine(string condition)
    {
        var source = CommonPreamble + $$"""

            public sealed class Related : LiveComponentBase
            {
                [Inject] private ILiveTable<Todo, int> Todos { get; set; } = default!;
                private LiveQuery<Todo> _rows = default!;

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _rows = UseLiveQuery(() => Todos.Where(t => t.Done));
                    _ = UseLiveQuery(() => {{condition}} ? Todos.Where(t => t.Done) : Todos.Where(t => !t.Done));
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    [Fact]
    public async Task EnumeratingALiveQueryInAFactory_IsASnapshot_AndOutsideOneIsFine()
    {
        const string source = CommonPreamble + """

            public sealed class Related : LiveComponentBase
            {
                [Inject] private ILiveTable<Todo, int> Todos { get; set; } = default!;

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var rows = UseLiveQuery(() => Todos.Where(t => t.Done));
                    foreach (var row in rows) { builder.AddContent(0, row.Title); }
                    var first = rows.FirstOrDefault()?.Id;
                    _ = UseLiveQuery(() => Todos.Where(t => t.Id == first), dependencies: first);
                    _ = UseLiveQuery(() =>
                    {
                        var ids = new HashSet<int>();
                        foreach (var row in rows) { ids.Add(row.Id); }
                        return Todos.Filter(t => ids.Contains(t.Id));
                    });
                }
            }
            """;

        Assert.Contains("'rows.Items'", Assert.Single(await GetAnalyzerDiagnosticsAsync(source)).GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MutableFieldLocalAndParameter_InUseLiveQueryAndUseLiveValue_ReportLIVESET001()
    {
        const string source = CommonPreamble + """

            public sealed class MutableCapturesComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                private string _searchText = "";

                public void BindQueries(int outerCategory)
                {
                    var minPriority = 2;

                    _ = UseLiveQuery(() => Todos.Where(t =>
                        t.Title.Contains(_searchText, StringComparison.Ordinal) &&
                        t.Priority >= minPriority &&
                        t.CategoryId == outerCategory));

                    _ = UseLiveValue(
                        () => Todos.Connect().Filter(t => t.Priority >= minPriority && t.Title == _searchText).Count(),
                        initial: 0);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(5, diagnostics.Length);
        Assert.Equal(
            ["_searchText", "minPriority", "outerCategory", "minPriority", "_searchText"],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    private const string ClientPreamble = CommonPreamble + """

        public sealed class LiveClient(string user) : IAsyncDisposable
        {
            public string User { get; } = user;
            public ILiveTable<Todo, int> Todos { get; } = default!;
            public ValueTask DisposeAsync() => default;
        }
        """;

    [Fact]
    public async Task VariablesThatOutliveALocalBinder_AreNotReported()
    {
        const string source = ClientPreamble + """

            public static class Harness
            {
                private static readonly LiveIndex<Todo, int> ByProject = LiveIndex.By((Todo t) => t.ProjectId);

                public static async Task Run(string teacher, int category)
                {
                    await using var client = new LiveClient(teacher);
                    var answers = client.Todos;
                    using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });

                    LiveQuery<Todo> Render(int scanId, int? runId)
                    {
                        var run = binder.UseReactiveVar(runId);
                        return binder.UseLiveQuery(() => client.Todos.Where(ByProject.Is(run)), dependencies: scanId);
                    }

                    LiveQuery<Todo> RenderAlias()
                    {
                        var todos = client.Todos;
                        return binder.UseLiveQuery(() => todos.Where(t => t.CategoryId == category));
                    }

                    _ = Render(1, null);
                    _ = RenderAlias();
                    _ = binder.UseLiveQuery(() => answers.Where(t => t.Title == client.User));
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    [Fact]
    public async Task VariablesThatCanChangeWhileTheBinderLives_AreStillReported()
    {
        const string source = ClientPreamble + """

            public sealed class Harness
            {
                private readonly LiveBinder _binder = new(a => { a(); return Task.CompletedTask; }, () => { });

                public void Run(string teacher, LiveBinder passedIn)
                {
                    var reassigned = new LiveClient(teacher);
                    var changedLater = 1;
                    using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
                    var alias = _binder;
                    var client = new LiveClient(teacher);

                    LiveQuery<Todo> Render(int projectId)
                    {
                        var inner = projectId + 1;
                        _ = binder.UseLiveQuery(() => client.Todos.Where(t => t.ProjectId == projectId));
                        _ = binder.UseLiveQuery(() => client.Todos.Where(t => t.ProjectId == inner));
                        _ = binder.UseLiveQuery(() => client.Todos.Where(t => t.ProjectId == changedLater));
                        return binder.UseLiveQuery(() => reassigned.Todos.Where(t => t.Done));
                    }

                    _ = Render(1);
                    reassigned = new LiveClient("other");
                    changedLater++;
                    for (var i = 0; i < 2; i++)
                    {
                        var perPass = i;
                        _ = binder.UseLiveQuery(() => client.Todos.Where(t => t.ProjectId == perPass));
                    }

                    _ = _binder.UseLiveQuery(() => client.Todos.Where(t => t.Done));
                    _ = passedIn.UseLiveQuery(() => client.Todos.Where(t => t.Done));
                    _ = alias.UseLiveQuery(() => client.Todos.Where(t => t.Done));
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(
            ["projectId", "inner", "changedLater", "reassigned.Todos", "perPass", "client.Todos", "client.Todos", "client.Todos"],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task ReassignedVariables_ReadWhileBuildingAFixedStreamOrDelegate_AreStillReported()
    {
        const string source = ClientPreamble + """

            public static class Harness
            {
                public static void Run(string teacher)
                {
                    var client = new LiveClient(teacher);
                    var category = 1;
                    var priority = 1;
                    var project = 1;
                    using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });

                    var stream = client.Todos.Where(t => t.CategoryId == category);
                    Func<LiveStream<Todo, int>> make = () => client.Todos.Where(t => t.Priority == priority);
                    var changes = client.Todos.Where(t => t.ProjectId == project);

                    _ = binder.UseLiveQuery(() => stream);
                    _ = binder.UseLiveQuery(() => make());
                    _ = binder.UseLiveQuery(() => changes.Changes);
                    category = 2;
                    priority = 2;
                    project = 2;
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(["stream", "make", "changes"], diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
        Assert.Equal(["'category'", "'priority'", "'project'"], diagnostics.Select(d => "'" + d.GetMessage().Split('\'')[1] + "'").ToArray());
    }

    [Fact]
    public async Task LiveBinderOverloads_AndRawPipelineOverloads_ReportUntrackedCaptures()
    {
        const string source = CommonPreamble + """

            public sealed class BinderHost
            {
                public void Run(LiveBinder binder, ILiveTable<Todo, int> todos)
                {
                    var projectId = 7;
                    var threshold = 3;

                    _ = binder.UseLiveQuery(() => todos.Connect().Filter(t => t.ProjectId == projectId));
                    _ = binder.UseLiveQuery(() => todos.Connect().Filter(t => t.ProjectId == projectId), waitFor: [todos]);
                    _ = binder.UseLiveValue(() => todos.Connect().Filter(t => t.Priority > threshold).Count(), 0);

                    // Satisfied when passed via dependencies:
                    _ = binder.UseLiveQuery(() => todos.Connect().Filter(t => t.ProjectId == projectId), dependencies: projectId);
                    _ = binder.UseLiveValue(() => todos.Connect().Filter(t => t.Priority > threshold).Count(), 0, dependencies: threshold);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(3, diagnostics.Length);
        Assert.Equal(["projectId", "projectId", "threshold"], diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task DependenciesSingleTupleNestedTupleAndAnonymousObject_SuppressMatchingCaptures()
    {
        const string source = CommonPreamble + """

            public sealed class TrackedDependenciesComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public bool ShowDone { get; set; }
                private string _searchText = "";

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var minPriority = 1;

                    // Single expression (with and without explicit 'this.')
                    _ = UseLiveQuery(() => Todos.Where(t => t.ProjectId == ProjectId), dependencies: ProjectId);
                    _ = UseLiveQuery(() => Todos.Where(t => t.ProjectId == this.ProjectId), dependencies: ProjectId);
                    _ = UseLiveQuery(() => Todos.Where(t => t.ProjectId == ProjectId), dependencies: this.ProjectId);

                    // ValueTuple & nested ValueTuple
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.ProjectId == ProjectId && t.Title.Contains(_searchText)),
                        dependencies: (ProjectId, _searchText));

                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.ProjectId == ProjectId && t.Done == ShowDone && t.Priority >= minPriority),
                        dependencies: (ProjectId, (ShowDone, minPriority)));

                    // Tuple.Create / ValueTuple.Create
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.ProjectId == ProjectId && t.Done == ShowDone),
                        dependencies: Tuple.Create(ProjectId, ShowDone));
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.ProjectId == ProjectId && t.Done == ShowDone),
                        dependencies: ValueTuple.Create(ProjectId, ShowDone));

                    // Anonymous object (both implicit projection and explicit property names)
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.ProjectId == ProjectId && t.Title.Contains(_searchText)),
                        dependencies: new { ProjectId, Search = _searchText });

                    // UseLiveValue with dependencies
                    _ = UseLiveValue(
                        () => Todos.Connect().Filter(t => t.ProjectId == ProjectId).Count(),
                        initial: 0,
                        dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task PartialDependencies_ReportsOnlyMissingCapture_AndDeduplicatesPerInvocation()
    {
        const string source = CommonPreamble + """

            public sealed class PartialDepsComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public int MinPriority { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.ProjectId == ProjectId && (t.Priority >= MinPriority || MinPriority == 0)),
                        dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        var diag = Assert.Single(diagnostics);
        Assert.Equal("MinPriority", GetHighlightedText(source, diag));
    }

    [Fact]
    public async Task UseReactiveVar_AndExemptReactiveAndServiceTypes_ProduceZeroDiagnostics()
    {
        const string source = CommonPreamble + """

            public sealed class ExemptSymbolsComponent : LiveComponentBase
            {
                private const int DefaultLimit = 25;
                private static readonly string StaticPrefix = "todo:";
                private static string CurrentLocale { get; set; } = "en";

                private readonly ReactiveVar<string> _searchField = new("");
                private readonly MyService _ctorService = new();
                private readonly List<int> _pinnedIds = [1, 2, 3];

                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Inject] public ILiveTable<Project, int> Projects { get; set; } = default!;
                [Inject] public MyService Svc { get; set; } = default!;
                [Inject] public ILogger<ExemptSymbolsComponent> Logger { get; set; } = default!;
                [Inject] public IServiceProvider Services { get; set; } = default!;

                [Parameter] public string Filter { get; set; } = "";
                [Parameter] public ILiveTable<Todo, int> ParamTable { get; set; } = default!;
                [Parameter] public IObservable<bool> ExternalToggle { get; set; } = default!;
                [Parameter] public IComparer<Todo>? CustomComparer { get; set; }
                [Parameter] public IEqualityComparer<string>? StringEq { get; set; }
                [Parameter] public Action? OnBuilt { get; set; }
                [Parameter] public EventCallback<int> OnChanged { get; set; }
                [Parameter] public CancellationToken Cancellation { get; set; }

                public void CheckAll(ISourceCache<Todo, int> cache, IObservableList<int> list, BehaviorSubject<string> subject)
                {
                    const int LocalConst = 10;
                    var filter = UseReactiveVar(Filter);
                    var order = LiveOrder.By((Todo t) => t.Id);
                    var preconnected = Todos.Query();
                    var rawStream = Todos.Connect();

                    // Direct table & row hooks (no factory lambda)
                    _ = UseLiveQuery(Todos, order: order, limit: DefaultLimit);
                    _ = UseLiveRow(Todos, 1);

                    // ReactiveVar, [Inject] services, readonly fields, static/const, nameof, delegates, observables, DynamicData
                    _ = UseLiveQuery(() =>
                    {
                        static void TouchExemptValues(EventCallback<int> cb, CancellationToken ct) => _ = (cb, ct);
                        OnBuilt?.Invoke();
                        TouchExemptValues(OnChanged, Cancellation);
                        _ = Logger.IsEnabled(LogLevel.Debug);
                        _ = Services.GetService(typeof(MyService));
                        var tag = nameof(Filter);
                        return Todos
                            .Where(filter, (t, f) =>
                                t.Title.Contains(f, StringComparison.OrdinalIgnoreCase) &&
                                t.Title.StartsWith(StaticPrefix, StringComparison.Ordinal) &&
                                t.Title != CurrentLocale &&
                                t.Title != tag &&
                                t.Priority <= DefaultLimit + LocalConst &&
                                Svc.Allow(t) &&
                                _ctorService.Allow(t) &&
                                _pinnedIds.Contains(t.Id))
                            .Where(_searchField, static (t, s) => s.Length == 0 || t.Title.Contains(s))
                            .LeftJoin(Projects.Query(), t => t.ProjectId, (t, p) => (t, p));
                    });

                    _ = UseLiveQuery(() => preconnected.Where(ExternalToggle, (t, flag) => t.Done == flag), order: CustomComparer);
                    _ = UseLiveQuery(() => ParamTable.Where(subject, (t, s) => StringEq == null || StringEq.Equals(t.Title, s)));
                    _ = UseLiveQuery(() => rawStream);
                    _ = UseLiveQuery(() => cache.Connect());
                    _ = UseLiveValue(() => list.Connect().Count(), 0);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task InnerLocals_OutVars_Patterns_AndObjectInitializers_AreNotTreatedAsOuterCaptures()
    {
        const string source = CommonPreamble + """

            public sealed class TodoDto
            {
                // Same property names as on the enclosing component to verify ImplicitReceiver vs ContainingTypeInstance!
                public string Title { get; set; } = "";
                public bool Done { get; set; }
            }

            public sealed class ScopingEdgeCasesComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public string Title { get; set; } = "component-title";
                [Parameter] public bool Done { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var builds = 0;
                    _ = UseLiveQuery(() =>
                    {
                        builds++;
                        var localMin = 1;
                        bool LocalPredicate(Todo item)
                        {
                            if (item is { Done: false } active && int.TryParse(active.Title, out var parsed))
                            {
                                return parsed >= localMin;
                            }

                            return false;
                        }

                        return Todos
                            .Filter(LocalPredicate)
                            .Select(t => new TodoDto { Title = t.Title, Done = t.Done });
                    });
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task NestedMemberPath_IsSatisfiedByRootOrFullChain_AndFlaggedOtherwise()
    {
        const string source = CommonPreamble + """

            public sealed class NestedPathComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public FilterState FilterModel { get; set; } = new();
                [Parameter] public FilterState? OptionalFilter { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // 1. Flagged when neither FilterModel nor FilterModel.CategoryId is in dependencies
                    _ = UseLiveQuery(() => Todos.Where(t => t.CategoryId == FilterModel.CategoryId));

                    // 2. Flagged when only a sibling property is in dependencies
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.CategoryId == FilterModel.CategoryId),
                        dependencies: FilterModel.Search);

                    // 3. Satisfied by root object FilterModel
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.CategoryId == FilterModel.CategoryId),
                        dependencies: FilterModel);

                    // 4. Satisfied by exact member path FilterModel.CategoryId
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.CategoryId == FilterModel.CategoryId),
                        dependencies: FilterModel.CategoryId);

                    // 5. Deep path satisfied by intermediate prefix
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.CategoryId == FilterModel.Nested!.TagId),
                        dependencies: FilterModel.Nested);

                    // 6. Null-conditional path flagged when untracked, satisfied by root or conditional path
                    _ = UseLiveQuery(() => Todos.Filter(t => t.CategoryId == OptionalFilter?.CategoryId));
                    _ = UseLiveQuery(
                        () => Todos.Filter(t => t.CategoryId == OptionalFilter?.CategoryId),
                        dependencies: OptionalFilter);
                    _ = UseLiveQuery(
                        () => Todos.Filter(t => t.CategoryId == OptionalFilter?.CategoryId),
                        dependencies: OptionalFilter?.CategoryId);

                    // 7. Capturing whole FilterModel is NOT satisfied by narrower FilterModel.CategoryId
                    _ = UseLiveQuery(
                        () => Todos.Where(t => MatchesModel(t, FilterModel)),
                        dependencies: FilterModel.CategoryId);
                }

                private static bool MatchesModel(Todo todo, FilterState model) =>
                    todo.CategoryId == model.CategoryId && todo.Title.Contains(model.Search);
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(4, diagnostics.Length);
        Assert.Equal(
            [
                "FilterModel.CategoryId",
                "FilterModel.CategoryId",
                "OptionalFilter?.CategoryId",
                "FilterModel",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());

        Assert.Contains("'FilterModel.CategoryId'", diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'OptionalFilter.CategoryId'", diagnostics[2].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'FilterModel'", diagnostics[3].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HelperMethodsAndOuterLocalFunctions_FlagStateReads_IgnorePureHelpers()
    {
        const string source = CommonPreamble + """

            public sealed class HelperMethodComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private bool IsUrgentPure(Todo t) => t.Priority >= 5;

                private bool MatchesProject(Todo t) => t.ProjectId == ProjectId;

                private LiveStream<Todo, int> BuildProjectStream() => Todos.Where(t => t.ProjectId == ProjectId);

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var minPriority = 3;
                    bool LocalMatches(Todo t) => t.Priority >= minPriority;

                    // Pure instance helper (no mutable state read) -> 0 diagnostics
                    _ = UseLiveQuery(() => Todos.Where(t => IsUrgentPure(t)));
                    _ = UseLiveQuery(() => Todos.Filter(IsUrgentPure));

                    // Stateful instance helper / method group / outer local function without dependencies -> flagged
                    _ = UseLiveQuery(() => Todos.Where(t => MatchesProject(t)));
                    _ = UseLiveQuery(() => Todos.Filter(MatchesProject));
                    _ = UseLiveQuery(BuildProjectStream);
                    _ = UseLiveQuery(() => Todos.Filter(LocalMatches));

                    // Same helpers WITH matching dependencies -> 0 diagnostics
                    _ = UseLiveQuery(() => Todos.Filter(MatchesProject), dependencies: ProjectId);
                    _ = UseLiveQuery(BuildProjectStream, dependencies: ProjectId);
                    _ = UseLiveQuery(() => Todos.Filter(LocalMatches), dependencies: minPriority);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(4, diagnostics.Length);
        Assert.Contains("'ProjectId'", diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'ProjectId'", diagnostics[1].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'ProjectId'", diagnostics[2].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'minPriority'", diagnostics[3].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RazorGeneratedCodeWithLinePragma_AnalyzesAutoGeneratedTree_AndMapsDiagnosticToRazorFile()
    {
        const string generatedRazorSource = CommonPreamble + """
            // <auto-generated/>
            #pragma warning disable 1591
            namespace App.Pages
            {
                #line default
                public partial class TodosPage : LiveComponentBase
                {
                    #pragma warning disable 1998
                    protected override void BuildRenderTree(RenderTreeBuilder __builder)
                    {
            #nullable restore
            #line 14 "/app/Pages/TodosPage.razor"
                        var visible = UseLiveQuery(() => Todos.Where(t => t.Title.Contains(RouteFilter)));
            #line default
            #line hidden
            #nullable disable
                        _ = visible;
                    }
                    #pragma warning restore 1998

            #nullable restore
            #line 28 "/app/Pages/TodosPage.razor"
                    [Parameter] public string RouteFilter { get; set; } = "";
            #line default
            #line hidden
            #nullable disable
                    [Inject] private ILiveTable<Todo, int> Todos { get; set; } = default!;
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(
            generatedRazorSource,
            filePath: "/obj/Debug/net10.0/Microsoft.NET.Sdk.Razor.SourceGenerators/TodosPage_razor.g.cs");

        var diag = Assert.Single(diagnostics);
        Assert.Equal(ExhaustiveDependenciesAnalyzer.DiagnosticId, diag.Id);
        Assert.Contains("'RouteFilter'", diag.GetMessage(), StringComparison.Ordinal);

        var mapped = diag.Location.GetMappedLineSpan();
        Assert.Equal("/app/Pages/TodosPage.razor", mapped.Path);
        Assert.Equal(13, mapped.StartLinePosition.Line); // 0-based line 13 == 1-based line 14 in TodosPage.razor
    }

    [Fact]
    public async Task PartialComponentCodeBehind_BaseProperties_Indexers_AndMutualRecursion_HandleCleanly()
    {
        const string codeBehind = CommonPreamble + """

            public abstract class AppBase : LiveComponentBase
            {
                [Inject] protected MyService BaseService { get; set; } = default!;
                [Parameter] public int BaseTenantId { get; set; }
            }

            public sealed partial class SplitComponent : AppBase
            {
                [Inject] private ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public List<int> SelectedIds { get; set; } = [];
                [Parameter] public int ActiveIndex { get; set; }
            }
            """;

        const string razorGenerated = """
            // <auto-generated/>
            #nullable enable
            using LiveSet;
            using Microsoft.AspNetCore.Components.Rendering;

            public sealed partial class SplitComponent
            {
                private bool MutualA(Todo t, int depth) => depth <= 0 ? t.ProjectId == BaseTenantId : MutualB(t, depth - 1);
                private bool MutualB(Todo t, int depth) => MutualA(t, depth - 1);

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // BaseService ([Inject]) is exempt; BaseTenantId, SelectedIds, ActiveIndex are flagged
                    _ = UseLiveQuery(() => Todos.Where(t =>
                        BaseService.Allow(t) &&
                        MutualA(t, 2) &&
                        t.Id == SelectedIds[ActiveIndex]));

                    // Satisfied when all three are in dependencies
                    _ = UseLiveQuery(
                        () => Todos.Where(t => BaseService.Allow(t) && MutualA(t, 2) && t.Id == SelectedIds[ActiveIndex]),
                        dependencies: (BaseTenantId, SelectedIds, ActiveIndex));
                }
            }
            """;

        var tree1 = CSharpSyntaxTree.ParseText(codeBehind, path: "/app/SplitComponent.razor.cs");
        var tree2 = CSharpSyntaxTree.ParseText(razorGenerated, path: "/obj/SplitComponent_razor.g.cs");

        var compilation = CSharpCompilation.Create(
            assemblyName: "SplitTestAssembly",
            syntaxTrees: [tree1, tree2],
            references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        Assert.Empty(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));

        var diagnostics = (await compilation.WithAnalyzers([new ExhaustiveDependenciesAnalyzer()]).GetAnalyzerDiagnosticsAsync())
            .OrderBy(static d => d.Location.SourceSpan.Start)
            .ToArray();

        Assert.Equal(3, diagnostics.Length);
        Assert.Contains("'BaseTenantId'", diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'SelectedIds'", diagnostics[1].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'ActiveIndex'", diagnostics[2].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompilationWithoutLiveSetBlazor_ExitsCleanlyWithZeroDiagnostics()
    {
        const string plainCSharp = """
            using System;
            public sealed class Unrelated
            {
                public int UseLiveQuery(Func<int> query) => query();
                public int Compute(int x) => UseLiveQuery(() => x + 1);
            }
            """;

        var tree = CSharpSyntaxTree.ParseText(plainCSharp);
        var minimalRefs = References
            .Where(static r => r.Display is null || !r.Display.Contains("LiveSet", StringComparison.OrdinalIgnoreCase))
            .ToImmutableArray();

        var compilation = CSharpCompilation.Create(
            "PlainAssembly",
            [tree],
            minimalRefs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        Assert.Empty(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));
        var diagnostics = await compilation.WithAnalyzers([new ExhaustiveDependenciesAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task SynchronousReadsOnReactiveVarTableStatusAndExemptLeafUnderMutableRoot_ReportLIVESET001()
    {
        const string source = CommonPreamble + """

            public sealed class StaleReadsComponent : LiveComponentBase
            {
                private readonly ReactiveVar<string> _readonlySearch = new("");

                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public string Search { get; set; } = "";
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public FilterState Filter { get; set; } = new();

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var search = UseReactiveVar(Search);

                    // Subscribing to ReactiveVar (length-1 chain or table Where(Expression<Func<TRow, bool>>) ReactiveVar.Value) stays quiet:
                    _ = UseLiveQuery(() => Todos.Where(search, static (t, s) => t.Title == s));
                    _ = UseLiveQuery(() => Todos.Where(_readonlySearch, static (t, s) => t.Title == s));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == search.Value));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == _readonlySearch.Value));

                    // Reading .Value synchronously inside a Func<TRow, bool> delegate (Filter / LiveStream.Where) does NOT subscribe -> warns!
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == search.Value));
                    _ = UseLiveQuery(() => Todos.Select(static t => t).Where(t => t.Title == _readonlySearch.Value));

                    // Reading table status synchronously inside a row predicate -> warns on IsSynced, PendingCount, and ProjectId!
                    _ = UseLiveQuery(() => Todos.Where(t => Todos.IsSynced && Todos.PendingCount >= 0 && t.ProjectId == ProjectId));

                    // Exempt leaf (IEqualityComparer<string>) under mutable root Filter -> warns on Filter.Eq!
                    _ = UseLiveQuery(() => Todos.Where(t => Filter.Eq.Equals(t.Title, "x")));
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(6, diagnostics.Length);
        Assert.Equal(
            [
                "search.Value",
                "_readonlySearch.Value",
                "Todos.IsSynced",
                "Todos.PendingCount",
                "ProjectId",
                "Filter.Eq",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task CrossFileCodeBehindHelpers_NonThisMethodGroups_AndLocalDelegateFactories_ReportLIVESET001()
    {
        const string codeBehind = CommonPreamble + """

            public sealed class ExternalBuilder
            {
                public LiveStream<Todo, int> Build() => throw new NotImplementedException();
            }

            public sealed partial class SplitPage : LiveComponentBase
            {
                [Inject] private ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public ExternalBuilder Other { get; set; } = new();

                private LiveStream<Todo, int> Build() => Todos.Where(t => t.ProjectId == ProjectId);
                private bool Matches(Todo t) => t.ProjectId == ProjectId;
            }
            """;

        const string razorGenerated = """
            // <auto-generated/>
            #nullable enable
            using System;
            using LiveSet;
            using Microsoft.AspNetCore.Components.Rendering;

            public sealed partial class SplitPage
            {
                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // 1. Cross-file method group & helper call defined in SplitPage.razor.cs
                    _ = UseLiveQuery(Build);
                    _ = UseLiveQuery(() => Todos.Filter(Matches));

                    // 2. Non-'this' method group receiver
                    _ = UseLiveQuery(Other.Build);

                    // 3. Lambda stored in a local variable
                    Func<LiveStream<Todo, int>> factory = () => Todos.Where(t => t.ProjectId == ProjectId);
                    _ = UseLiveQuery(factory);

                    // Satisfied when dependencies are supplied:
                    _ = UseLiveQuery(Build, dependencies: ProjectId);
                    _ = UseLiveQuery(() => Todos.Filter(Matches), dependencies: ProjectId);
                    _ = UseLiveQuery(Other.Build, dependencies: Other);
                    _ = UseLiveQuery(factory, dependencies: ProjectId);
                }
            }
            """;

        var tree1 = CSharpSyntaxTree.ParseText(codeBehind, path: "/app/SplitPage.razor.cs");
        var tree2 = CSharpSyntaxTree.ParseText(razorGenerated, path: "/obj/SplitPage_razor.g.cs");

        var compilation = CSharpCompilation.Create(
            assemblyName: "CrossFileSplitAssembly",
            syntaxTrees: [tree1, tree2],
            references: References,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        Assert.Empty(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));

        var diagnostics = (await compilation.WithAnalyzers([new ExhaustiveDependenciesAnalyzer()]).GetAnalyzerDiagnosticsAsync())
            .OrderBy(static d => d.Location.SourceSpan.Start)
            .ToArray();

        Assert.Equal(4, diagnostics.Length);
        Assert.Contains("'ProjectId'", diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'ProjectId'", diagnostics[1].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Other'", diagnostics[2].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'ProjectId'", diagnostics[3].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OrderAndComparerClosures_LimitTracking_AndSingleInputComputedDependencies_WorkAsExpected()
    {
        const string source = CommonPreamble + """

            public sealed class LambdaTodoEq(Func<Todo, Todo, bool> eq) : IEqualityComparer<Todo>
            {
                public bool Equals(Todo? x, Todo? y) => x is not null && y is not null && eq(x, y);
                public int GetHashCode(Todo obj) => 0;
            }

            public sealed class OrderAndComparerComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int Direction { get; set; } = 1;
                [Parameter] public int Bucket { get; set; } = 5;
                [Parameter] public int MaxRows { get; set; } = 10;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public int? OptionalProjectId { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // Untracked captures in order / comparer closures -> warn!
                    _ = UseLiveQuery(
                        () => Todos.Query(),
                        order: Comparer<Todo>.Create((a, b) => Direction * (a.Id - b.Id)));

                    _ = UseLiveQuery(
                        Todos,
                        order: LiveOrder.By((Todo t) => Direction * t.Id));

                    _ = UseLiveQuery(
                        () => Todos.Query(),
                        comparer: new LambdaTodoEq((a, b) => (a.Priority / Bucket) == (b.Priority / Bucket)));

                    // Satisfied when Direction / Bucket are in dependencies:
                    _ = UseLiveQuery(
                        () => Todos.Query(),
                        order: Comparer<Todo>.Create((a, b) => Direction * (a.Id - b.Id)),
                        dependencies: Direction);

                    _ = UseLiveQuery(
                        () => Todos.Query(),
                        comparer: new LambdaTodoEq((a, b) => (a.Priority / Bucket) == (b.Priority / Bucket)),
                        dependencies: Bucket);

                    // 'limit:' already participates in UseLiveQuery's rebuild key -> satisfies MaxRows!
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.Id <= MaxRows),
                        limit: MaxRows);

                    // Single-input computed dependency expressions (ProjectId + 1, OptionalProjectId ?? 0) -> satisfied!
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.ProjectId == ProjectId + 1),
                        dependencies: ProjectId + 1);

                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.ProjectId == (OptionalProjectId ?? 0)),
                        dependencies: OptionalProjectId ?? 0);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(3, diagnostics.Length);
        Assert.Equal(["Direction", "Direction", "Bucket"], diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task ObservableStatusStreams_ReactivePrefixStop_NestedUseReactiveVar_AndWaitForInitialCaptures()
    {
        const string source = CommonPreamble + """

            public sealed class RoundTwoCasesComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Inject] public ILiveTable<Project, int> Extra { get; set; } = default!;
                [Parameter] public string Search { get; set; } = "";
                [Parameter] public int ProjectId { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var search = UseReactiveVar(Search);
                    var stream = Todos.Query();

                    // 1. Observable status/change streams on tables & LiveStream are live subscriptions -> 0 diagnostics!
                    _ = UseLiveValue(() => Todos.IsSyncedChanged, false);
                    _ = UseLiveValue(() => Todos.PendingCountChanged, 0);
                    _ = UseLiveValue(() => Todos.ErrorChanged, (Exception?)null);
                    _ = UseLiveValue(() => Todos.PendingKeys, (IReadOnlySet<int>?)null);
                    _ = UseLiveQuery(() => stream.Changes, waitFor: [Todos]);

                    // 2. Prefix stop on stable reactive/table instances:
                    // dependencies: search does NOT track search.Value in Filter(...), and dependencies: Todos does NOT track Todos.IsSynced!
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == search.Value), dependencies: search);
                    _ = UseLiveQuery(() => Todos.Where(t => Todos.IsSynced), dependencies: Todos);

                    // Passing the actual snapshot value path satisfies both:
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == search.Value), dependencies: search.Value);
                    _ = UseLiveQuery(() => Todos.Where(t => Todos.IsSynced), dependencies: Todos.IsSynced);

                    // 3. Calling UseReactiveVar INSIDE the factory runs only once -> flags Search!
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == UseReactiveVar(Search).Value));
                    _ = UseLiveQuery(() => Todos.Where(UseReactiveVar(Search), (t, s) => t.Title == s));

                    // 4. Untracked captures in waitFor and UseLiveValue initial -> flagged unless in dependencies!
                    _ = UseLiveQuery(() => Todos.Connect(), waitFor: ProjectId == 0 ? [Todos] : [Todos, Extra]);
                    _ = UseLiveValue(() => Observable.Never<int>(), ProjectId);

                    _ = UseLiveQuery(() => Todos.Connect(), waitFor: ProjectId == 0 ? [Todos] : [Todos, Extra], dependencies: ProjectId);
                    _ = UseLiveValue(() => Observable.Never<int>(), ProjectId, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(6, diagnostics.Length);
        Assert.Equal(
            [
                "search.Value",
                "Todos.IsSynced",
                "Search",
                "Search",
                "ProjectId",
                "ProjectId",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task LocalLiveMembers_LivePropertiesAndFields_RawReactiveVarLocals_UseLiveRowComparer_AndStructPrefixes_AreVerified()
    {
        const string source = CommonPreamble + """

            public sealed class LambdaTodoEq(Func<Todo, Todo, bool> eq) : IEqualityComparer<Todo>
            {
                public bool Equals(Todo? x, Todo? y) => x is not null && y is not null && eq(x, y);
                public int GetHashCode(Todo obj) => 0;
            }

            public sealed class Round3EdgeCasesComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public int Bucket { get; set; } = 1;
                [Parameter] public string Search { get; set; } = "";
                [Parameter] public CancellationToken Cancellation { get; set; }
                [Parameter] public EventCallback<int> OnChanged { get; set; }

                private LiveStream<Todo, int> Filtered => Todos.Where(t => t.ProjectId == ProjectId);
                private IObservable<int> ProjectStream => Observable.Return(ProjectId);
                private LiveStream<Todo, int>? _fieldStream;

                protected override void OnInitialized()
                {
                    _fieldStream = Todos.Where(t => t.ProjectId == ProjectId);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // 1. Live member on a local still inspects the local's initializer (stream.Changes, stream!.Changes, stream?.Changes).
                    var s1 = Todos.Where(t => t.ProjectId == ProjectId);
                    LiveStream<Todo, int>? s2 = Todos.Where(t => t.ProjectId == ProjectId);
                    LiveStream<Todo, int>? s3 = Todos.Where(t => t.ProjectId == ProjectId);
                    _ = UseLiveQuery(() => s1.Changes);
                    _ = UseLiveQuery(() => s2!.Changes);
                    _ = UseLiveQuery(() => s3?.Changes ?? Observable.Empty<IChangeSet<Todo, int>>());

                    // 2. Computed live properties and one-time initialized live fields are walked.
                    _ = UseLiveQuery(() => Filtered);
                    _ = UseLiveValue(() => ProjectStream, 0);
                    _ = UseLiveQuery(() => _fieldStream!);

                    // 3. Direct 'new ReactiveVar<T>(Search)' local is NOT a hook and flags Search, while UseReactiveVar(Search) stays quiet.
                    var created = new ReactiveVar<string>(Search);
                    _ = UseLiveQuery(() => Todos.Where(created, (t, s) => t.Title == s));
                    var tracked = UseReactiveVar(Search);
                    _ = UseLiveQuery(() => Todos.Where(tracked, (t, s) => t.Title == s));

                    // 4. UseLiveRow inspects comparer (while rowKey is already in its rebuild key).
                    _ = UseLiveRow(Todos, ProjectId, comparer: new LambdaTodoEq((a, b) => (a.Priority / Bucket) == (b.Priority / Bucket)));
                    _ = UseLiveRow(Todos, ProjectId, comparer: new LambdaTodoEq((a, b) => a.ProjectId == ProjectId && b.ProjectId == ProjectId));

                    // 5. Cancellation.IsCancellationRequested still warns under dependencies: Cancellation, while
                    //    Cancellation.CanBeCanceled and OnChanged.HasDelegate are covered by their struct prefixes.
                    _ = UseLiveQuery(() => Todos.Where(t => !Cancellation.IsCancellationRequested), dependencies: Cancellation);
                    _ = UseLiveQuery(() => Todos.Where(t => Cancellation.CanBeCanceled || OnChanged.HasDelegate), dependencies: (Cancellation, OnChanged));
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(9, diagnostics.Length);
        Assert.Equal(
            [
                "s1",
                "s2",
                "s3",
                "Filtered",
                "ProjectStream",
                "_fieldStream",
                "created",
                "Bucket",
                "Cancellation.IsCancellationRequested",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task LiveIndex_LiveIndexMatch_ILiveContext_AndILiveUser_AreExempt()
    {
        const string source = CommonPreamble + """

            public sealed class IndexedComponent : LiveComponentBase
            {
                private static readonly LiveIndex<Todo, int> StaticByProject = new(static t => t.ProjectId);

                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public LiveIndex<Todo, int> ByProject { get; set; } = default!;
                [Parameter] public ILiveContext LiveContext { get; set; } = default!;
                [Parameter] public ILiveUser LiveUser { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var reactiveId = UseReactiveVar(ProjectId);
                    var reactiveMatch = ByProject.Is(reactiveId);
                    _ = UseLiveQuery(() => Todos.Where(reactiveMatch));
                    _ = UseLiveQuery(() => Todos.Where(StaticByProject.Is(reactiveId)));

                    var scalarMatch = ByProject.Is(ProjectId);
                    _ = UseLiveQuery(() => Todos.Where(scalarMatch), dependencies: ProjectId);

                    _ = UseLiveQuery(() =>
                    {
                        _ = LiveContext;
                        _ = LiveUser;
                        return Todos.Query();
                    });
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task PrimaryConstructor_UnmutatedParameter_IsExempt_AndDoesNotWalkClassMembers()
    {
        const string source = CommonPreamble + """

            public sealed class PrimaryCtorComponent(MyService service) : LiveComponentBase
            {
                private LiveStream<Todo, int>? _stream;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _stream = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    _stream = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() =>
                    {
                        _ = service;
                        return Todos.Query();
                    });
                    _ = UseLiveQuery(() => _stream!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task OneTimeStreamMembers_InFieldInitializer_Ctor_OnInitialized_AndOnInitializedAsync_ReportCapturedParameter()
    {
        const string source = CommonPreamble + """

            public sealed class OneTimeStreamInitComponent(int mutatedPrimaryParam) : LiveComponentBase
            {
                private static readonly ILiveTable<Todo, int> StaticTodos = default!;

                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int Param { get; set; }

                private readonly LiveStream<Todo, int> _fromFieldInit = StaticTodos.Where(x => x.ProjectId == mutatedPrimaryParam);
                private readonly LiveStream<Todo, int>? _fromCtor;
                private LiveStream<Todo, int>? _fromOnInit;
                private LiveStream<Todo, int>? _fromOnInitAsync;
                private LiveStream<Todo, int>? AutoPropStream { get; set; }

                public OneTimeStreamInitComponent() : this(0)
                {
                    _fromCtor = Todos?.Where(x => x.ProjectId == Param);
                }

                public void MutatePrimary() => mutatedPrimaryParam++;

                protected override void OnInitialized()
                {
                    _fromOnInit = Todos.Where(x => x.ProjectId == Param);
                    AutoPropStream = Todos.Where(x => x.ProjectId == Param);
                }

                protected override Task OnInitializedAsync()
                {
                    _fromOnInitAsync = Todos.Where(x => x.ProjectId == Param);
                    return Task.CompletedTask;
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _fromFieldInit);
                    _ = UseLiveQuery(() => _fromCtor!);
                    _ = UseLiveQuery(() => _fromOnInit!);
                    _ = UseLiveQuery(() => _fromOnInitAsync!);
                    _ = UseLiveQuery(() => AutoPropStream!);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(5, diagnostics.Length);
        Assert.Contains("'mutatedPrimaryParam'", diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.All(diagnostics.Skip(1), d => Assert.Contains("'Param'", d.GetMessage(), StringComparison.Ordinal));
        Assert.Equal(
            ["_fromFieldInit", "_fromCtor", "_fromOnInit", "_fromOnInitAsync", "AutoPropStream"],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task StreamFieldReassignedInOnParametersSet_OnParametersSetAsync_SetParametersAsync_BuildRenderTree_OrHelper_StaysSilent()
    {
        const string source = CommonPreamble + """

            public sealed class ReassignedStreamComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int Param { get; set; }

                private LiveStream<Todo, int>? _onParamsSet;
                private LiveStream<Todo, int>? _onParamsSetAsync;
                private LiveStream<Todo, int>? _setParamsAsync;
                private LiveStream<Todo, int>? _buildRenderTree;
                private LiveStream<Todo, int>? _helperReassigned;
                private readonly ReactiveVar<int> _updatedReactiveVar;

                public ReassignedStreamComponent()
                {
                    _updatedReactiveVar = new ReactiveVar<int>(Param);
                }

                protected override void OnInitialized()
                {
                    _onParamsSet = Todos.Where(x => x.ProjectId == Param);
                    _onParamsSetAsync = Todos.Where(x => x.ProjectId == Param);
                    _setParamsAsync = Todos.Where(x => x.ProjectId == Param);
                    _buildRenderTree = Todos.Where(x => x.ProjectId == Param);
                    _helperReassigned = Todos.Where(x => x.ProjectId == Param);
                }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _setParamsAsync = Todos.Where(x => x.ProjectId == Param);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void OnParametersSet()
                {
                    _onParamsSet = Todos.Where(x => x.ProjectId == Param);
                    _updatedReactiveVar.Value = Param;
                    RebuildHelper();
                }

                protected override Task OnParametersSetAsync()
                {
                    _onParamsSetAsync = Todos.Where(x => x.ProjectId == Param);
                    return Task.CompletedTask;
                }

                private void RebuildHelper()
                {
                    _helperReassigned = Todos.Where(x => x.ProjectId == Param);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _buildRenderTree = Todos.Where(x => x.ProjectId == Param);

                    _ = UseLiveQuery(() => _onParamsSet!);
                    _ = UseLiveQuery(() => _onParamsSetAsync!);
                    _ = UseLiveQuery(() => _setParamsAsync!);
                    _ = UseLiveQuery(() => _buildRenderTree!);
                    _ = UseLiveQuery(() => _helperReassigned!);
                    _ = UseLiveQuery(() => Todos.Where(_updatedReactiveVar, static (t, id) => t.ProjectId == id));
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task NonPrivateSettableOrRefOutStreamMember_StaysSilent()
    {
        const string source = CommonPreamble + """

            public class BaseNonPrivateStreamComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int Param { get; set; }

                protected LiveStream<Todo, int>? ProtectedStream;
                protected readonly ReactiveVar<int> ProtectedReactiveVar;
                public LiveStream<Todo, int>? PublicAutoProp { get; set; }
                private LiveStream<Todo, int>? _outStream;
                private LiveStream<Todo, int>? _refLocalStream;

                public BaseNonPrivateStreamComponent()
                {
                    ProtectedReactiveVar = new ReactiveVar<int>(Param);
                }

                protected override void OnInitialized()
                {
                    ProtectedStream = Todos.Where(x => x.ProjectId == Param);
                    PublicAutoProp = Todos.Where(x => x.ProjectId == Param);
                    AssignOut(out _outStream);
                    ref var slot = ref _refLocalStream;
                    slot = Todos.Where(x => x.ProjectId == Param);
                }

                private void AssignOut(out LiveStream<Todo, int> target) =>
                    target = Todos.Where(x => x.ProjectId == Param);

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => ProtectedStream!);
                    _ = UseLiveQuery(() => Todos.Where(ProtectedReactiveVar, static (t, id) => t.ProjectId == id));
                    _ = UseLiveQuery(() => PublicAutoProp!);
                    _ = UseLiveQuery(() => _outStream!);
                    _ = UseLiveQuery(() => _refLocalStream!);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task MultiAssignedStreamLocal_StaysSilent_WhileMultiAssignedValueLocal_ReportsLocal()
    {
        const string source = CommonPreamble + """

            public sealed class MultiAssignedLocalsComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int Param { get; set; }
                [Parameter] public bool Cond { get; set; }

                private bool TryBuild(out LiveStream<Todo, int> stream)
                {
                    stream = Todos.Where(r => r.ProjectId == Param);
                    return true;
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // Multi-assigned stream local -> stay silent (do not guess control flow)
                    LiveStream<Todo, int> q;
                    if (Cond)
                    {
                        q = Todos.Where(r => r.ProjectId == Param);
                    }
                    else
                    {
                        q = Todos.Query();
                    }

                    _ = UseLiveQuery(() => q);

                    // Out-assigned stream local -> stay silent
                    _ = TryBuild(out var outStream);
                    _ = UseLiveQuery(() => outStream);

                    // Multi-assigned value local -> reports 'x' unless covered in dependencies
                    int x = 1;
                    x = 2;
                    _ = UseLiveQuery(() => Todos.Where(r => r.Id == x));
                    _ = UseLiveQuery(() => Todos.Where(r => r.Id == x), dependencies: x);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        var diag = Assert.Single(diagnostics);
        Assert.Contains("'x'", diag.GetMessage(), StringComparison.Ordinal);
        Assert.Equal("x", GetHighlightedText(source, diag));
    }

    [Fact]
    public async Task VirtualInterfaceDelegateAndCollectionIndexedCalls_StaySilentOnUnknownBodies()
    {
        const string source = CommonPreamble + """

            public interface IQueryFactory
            {
                LiveStream<Todo, int> Create();
            }

            public class VirtualAndDelegateComponent : LiveComponentBase
            {
                private readonly List<Func<LiveStream<Todo, int>>> _builders = [];
                private readonly IQueryFactory _factoryService = default!;

                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int Param { get; set; }
                [Parameter] public Func<LiveStream<Todo, int>> ExternalFactory { get; set; } = default!;

                protected virtual LiveStream<Todo, int> BuildVirtual() => Todos.Where(t => t.ProjectId == Param);

                public void Run(Func<LiveStream<Todo, int>> delegateParam)
                {
                    _ = UseLiveQuery(() => BuildVirtual());
                    _ = UseLiveQuery(BuildVirtual);
                    _ = UseLiveQuery(() => _factoryService.Create());
                    _ = UseLiveQuery(() => ExternalFactory());
                    _ = UseLiveQuery(() => delegateParam());
                    _ = UseLiveQuery(() => _builders[0]());
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task ReadOnlyAutoProperty_InitOnlyNonParameter_AndSupplyParameterFromQuery_AreDistinguished()
    {
        const string source = CommonPreamble + """

            public sealed class PropertyKindsComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;

                private int GetOnlyAuto { get; } = 10;
                public int InitOnlyNonParam { get; init; } = 20;

                [SupplyParameterFromQuery]
                public int RouteQueryFilter { get; init; }

                [CascadingParameter]
                public int CascadingTenantId { get; init; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => Todos.Where(t =>
                        t.Priority >= GetOnlyAuto &&
                        t.Priority <= InitOnlyNonParam &&
                        t.ProjectId == RouteQueryFilter &&
                        t.CategoryId == CascadingTenantId));
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(2, diagnostics.Length);
        Assert.Equal(["RouteQueryFilter", "CascadingTenantId"], diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task ComputedValueProperty_WalksGetter_ExemptsPureConstants_AndRespectsDependencies()
    {
        const string source = CommonPreamble + """

            public sealed class ComputedValueComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private int ConstantCap => 50;
                private int EffectiveProject => ProjectId + 1;

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => Todos.Where(t => t.Priority < ConstantCap));
                    _ = UseLiveQuery(() => Todos.Where(t => t.ProjectId == EffectiveProject));
                    _ = UseLiveQuery(() => Todos.Where(t => t.ProjectId == EffectiveProject), dependencies: EffectiveProject);
                    _ = UseLiveQuery(() => Todos.Where(t => t.ProjectId == EffectiveProject), dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        var diag = Assert.Single(diagnostics);
        Assert.Contains("'ProjectId'", diag.GetMessage(), StringComparison.Ordinal);
        Assert.Equal("EffectiveProject", GetHighlightedText(source, diag));
    }

    [Fact]
    public async Task QueryComprehensionRangeVariables_EagerUseReactiveVar_AndLocalAliases_WorkCleanly()
    {
        const string source = CommonPreamble + """

            public sealed class DashboardHolder
            {
                public ILiveTable<Todo, int> Todos { get; set; } = default!;
            }

            public sealed class AliasesAndQuerySyntaxComponent : LiveComponentBase
            {
                private static readonly LiveIndex<Todo, int> ByProject = new(static t => t.ProjectId);

                [Inject] public DashboardHolder Db { get; set; } = default!;
                [Inject] public MyService Svc { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public int MinPriority { get; set; }
                [Parameter] public string Search { get; set; } = "";

                private ReactiveVar<string> MakeSearchVar() => UseReactiveVar(Search);

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // 1. Eager UseReactiveVar (and render-site helper wrapping UseReactiveVar) exempts its input; inside factory warns
                    var match = ByProject.Is(UseReactiveVar(ProjectId));
                    _ = UseLiveQuery(() => Db.Todos.Where(match));
                    var search = MakeSearchVar();
                    _ = UseLiveQuery(() => Db.Todos.Where(search, static (t, s) => t.Title == s));
                    _ = UseLiveQuery(() => Db.Todos.Where(MakeSearchVar(), static (t, s) => t.Title == s));

                    // 2. Single-assigned local aliases cover both directions in dependencies
                    var dep = ProjectId;
                    _ = UseLiveQuery(() => Db.Todos.Where(t => t.ProjectId == ProjectId), dependencies: dep);
                    _ = UseLiveQuery(() => Db.Todos.Where(t => t.ProjectId == dep), dependencies: ProjectId);

                    // 3. Single-assigned local aliases to [Inject] roots stay exempt, while snapshot reads (including via inner local alias) report
                    var todos = Db.Todos;
                    var svc = Svc;
                    _ = UseLiveQuery(() => todos.Where(t => svc.Allow(t)));
                    _ = UseLiveQuery(() => todos.Where(t => todos.IsSynced));
                    _ = UseLiveQuery(() =>
                    {
                        var innerAlias = search;
                        return Db.Todos.Filter(t => t.Title == innerAlias.Value);
                    });

                    // 4. Query comprehension range and 'let' variables are exempt, outer captures report
                    _ = UseLiveValue(
                        () => from x in Observable.Return(1)
                              let doubled = x * 2
                              where doubled >= MinPriority
                              select doubled,
                        initial: 0);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(4, diagnostics.Length);
        Assert.Equal(["MakeSearchVar()", "todos.IsSynced", "innerAlias.Value", "MinPriority"], diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task CastedReceivers_AndRenderSiteUseReactiveVarPropertyGetters_HandleCleanly()
    {
        const string source = CommonPreamble + """

            public abstract class ProbeBase : LiveComponentBase
            {
                [Parameter] public string Search { get; set; } = "";
            }

            public sealed class CastAndGetterComponent : ProbeBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public FilterState FilterModel { get; set; } = new();
                [Parameter] public object BoxedFilter { get; set; } = new FilterState();

                private ReactiveVar<string> SearchVar => UseReactiveVar(Search);
                private ReactiveVar<string> SearchVarWithSetter { get => UseReactiveVar(Search); set { } }
                private Func<LiveStream<Todo, int>> Factory => () => Todos.Where(t => t.ProjectId == ProjectId);

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // 1. Casted 'this' base access and casted table snapshot reads report
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == ((ProbeBase)this).Search));
                    _ = UseLiveQuery(() => Todos.Where(t => ((ILiveTable<Todo, int>)Todos).IsSynced));
                    _ = UseLiveQuery(() => Todos.Where(t => (Todos as ILiveTable<Todo, int>)!.IsSynced));

                    // 2. Casted member chain extracts full path and is satisfied by narrow dependencies: FilterModel.CategoryId
                    _ = UseLiveQuery(() => Todos.Where(t => t.CategoryId == ((FilterState)FilterModel).CategoryId));
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.CategoryId == ((FilterState)FilterModel).CategoryId),
                        dependencies: FilterModel.CategoryId);
                    _ = UseLiveQuery(
                        () => Todos.Filter(t => t.CategoryId == (FilterModel as FilterState)?.CategoryId),
                        dependencies: FilterModel.CategoryId);
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.CategoryId == ((FilterState)BoxedFilter).CategoryId),
                        dependencies: ((FilterState)BoxedFilter).CategoryId);

                    // 3. Render-site UseReactiveVar property getters stay quiet; reading inside factory or lambda-returning getter warns
                    var viaProperty = SearchVar;
                    var viaSettableProperty = SearchVarWithSetter;
                    _ = UseLiveQuery(() => Todos.Where(viaProperty, static (t, s) => t.Title == s));
                    _ = UseLiveQuery(() => Todos.Where(viaSettableProperty, static (t, s) => t.Title == s));
                    _ = UseLiveQuery(() => Todos.Where(SearchVar, static (t, s) => t.Title == s));

                    var factory = Factory;
                    _ = UseLiveQuery(factory);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(6, diagnostics.Length);
        Assert.Contains("'Search'", diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Todos.IsSynced'", diagnostics[1].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Todos.IsSynced'", diagnostics[2].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'FilterModel.CategoryId'", diagnostics[3].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[4].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'ProjectId'", diagnostics[5].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NestedConditionalAccessChains_ExtractFullPath_AndMatchDependencies()
    {
        const string source = CommonPreamble + """

            public sealed class ChainNode
            {
                public ChainNode? Next { get; set; }
                public int TagId { get; set; }
            }

            public sealed class NestedConditionalAccessComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public FilterState? OptionalFilter { get; set; }
                [Parameter] public ChainNode? Node { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Priority == (OptionalFilter?.Nested?.TagId ?? 0)));
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Priority == ((OptionalFilter?.Nested)?.TagId ?? 0)));
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Priority == (Node?.Next?.Next?.TagId ?? 0)));

                    _ = UseLiveQuery(
                        () => Todos.Filter(t => t.Priority == (OptionalFilter?.Nested?.TagId ?? 0)),
                        dependencies: OptionalFilter?.Nested?.TagId);
                    _ = UseLiveQuery(
                        () => Todos.Filter(t => t.Priority == ((OptionalFilter?.Nested)?.TagId ?? 0)),
                        dependencies: (OptionalFilter?.Nested)?.TagId);
                    _ = UseLiveQuery(
                        () => Todos.Filter(t => t.Priority == (OptionalFilter?.Nested?.TagId ?? 0)),
                        dependencies: OptionalFilter);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(3, diagnostics.Length);
        Assert.Contains("'OptionalFilter.Nested.TagId'", diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.Equal("OptionalFilter?.Nested?.TagId", GetHighlightedText(source, diagnostics[0]));
        Assert.Contains("'OptionalFilter.Nested.TagId'", diagnostics[1].GetMessage(), StringComparison.Ordinal);
        Assert.Equal("(OptionalFilter?.Nested)?.TagId", GetHighlightedText(source, diagnostics[1]));
        Assert.Contains("'Node.Next.Next.TagId'", diagnostics[2].GetMessage(), StringComparison.Ordinal);
        Assert.Equal("Node?.Next?.Next?.TagId", GetHighlightedText(source, diagnostics[2]));
    }

    [Fact]
    public async Task QualifiedThisAndCastedThisStreamReassignments_InOnParametersSet_StaySilent()
    {
        const string source = CommonPreamble + """

            public sealed class QualifiedStreamWriteComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int> _thisQuery = default!;
                private LiveStream<Todo, int> _castQuery = default!;
                private LiveStream<Todo, int> AutoThisQuery { get; set; } = default!;
                private readonly ReactiveVar<int> _thisReactive = new(0);
                private LiveStream<Todo, int> _oneTimeThisQuery = default!;

                protected override void OnInitialized()
                {
                    this._thisQuery = Todos.Where(t => t.ProjectId == ProjectId);
                    ((QualifiedStreamWriteComponent)this)._castQuery = Todos.Where(t => t.ProjectId == ProjectId);
                    this.AutoThisQuery = Todos.Where(t => t.ProjectId == ProjectId);
                    this._oneTimeThisQuery = Todos.Where(t => t.ProjectId == ProjectId);
                }

                protected override void OnParametersSet()
                {
                    this._thisQuery = Todos.Where(t => t.ProjectId == ProjectId);
                    ((QualifiedStreamWriteComponent)this)._castQuery = Todos.Where(t => t.ProjectId == ProjectId);
                    this.AutoThisQuery = Todos.Where(t => t.ProjectId == ProjectId);
                    this._thisReactive.Value = ProjectId;
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _thisQuery);
                    _ = UseLiveQuery(() => _castQuery);
                    _ = UseLiveQuery(() => AutoThisQuery);
                    _ = UseLiveQuery(() => Todos.Where(_thisReactive, static (t, id) => t.ProjectId == id));
                    _ = UseLiveQuery(() => _oneTimeThisQuery);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        var diag = Assert.Single(diagnostics);
        Assert.Contains("'ProjectId'", diag.GetMessage(), StringComparison.Ordinal);
        Assert.Equal("_oneTimeThisQuery", GetHighlightedText(source, diag));
    }

    [Fact]
    public async Task LocalRootAliasOnMultiSegmentDependencyPath_SatisfiesCapturedMemberChains()
    {
        const string source = CommonPreamble + """

            public sealed class LocalAliasDependencyPathComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public FilterState FilterModel { get; set; } = new();
                [Parameter] public FilterState? OptionalFilter { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var alias = FilterModel;
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.CategoryId == FilterModel.CategoryId),
                        dependencies: alias.CategoryId);
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.CategoryId == FilterModel.CategoryId && t.Title == FilterModel.Search),
                        dependencies: (alias.CategoryId, alias.Search));

                    var nestedAlias = OptionalFilter?.Nested;
                    _ = UseLiveQuery(
                        () => Todos.Filter(t => t.Priority == (OptionalFilter?.Nested?.TagId ?? 0)),
                        dependencies: nestedAlias?.TagId);

                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.Title == FilterModel.Search),
                        dependencies: alias.CategoryId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        var diag = Assert.Single(diagnostics);
        Assert.Contains("'FilterModel.Search'", diag.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConditionalSwitchAndCoalesceThisReceivers_ReportThisMemberAlongsideConditionsAndNonThisArms()
    {
        const string source = CommonPreamble + """

            public sealed class ConditionalThisReceiverComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public bool Flag { get; set; }
                [Parameter] public int Mode { get; set; }
                [Parameter] public string Search { get; set; } = "";
                [Parameter] public ConditionalThisReceiverComponent OtherComp { get; set; } = default!;
                [Parameter] public ConditionalThisReceiverComponent? MaybeSelf { get; set; }
                [Parameter] public FilterState FilterModel { get; set; } = new();
                [Parameter] public FilterState OtherFilter { get; set; } = new();

                private string ComputedSearch => Search;
                private bool Matches(Todo todo) => todo.Title == Search;
                private static bool MatchesViaParam(ConditionalThisReceiverComponent comp, Todo todo) => todo.Title == comp.Search;

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // 1. All-'this' conditional/switch receivers report both the 'this' member and condition
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == (Flag ? this : this).Search));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == (Flag ? this : this).Search), dependencies: Flag);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == (Flag ? this : this).Search), dependencies: Search);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == (Flag ? this : this).Search), dependencies: (Flag, Search));
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == (Mode switch { 0 => this, _ => this }).Search), dependencies: Mode);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == (Flag ? this : this).ComputedSearch), dependencies: Search);

                    // 2. Mixed 'this' + non-'this' receivers report the 'this' member alongside condition and non-'this' arms
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == (Flag ? this : OtherComp).Search));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == (Flag ? this : OtherComp).Search), dependencies: (Flag, OtherComp));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == (MaybeSelf ?? this).Search), dependencies: MaybeSelf);
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == (Mode switch { 0 => this, _ => OtherComp }).Search), dependencies: (Mode, OtherComp));
                    _ = UseLiveQuery(() => Todos.Where(t => (Flag ? this : OtherComp).Matches(t)), dependencies: (Flag, OtherComp));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == (Flag ? this : OtherComp).ComputedSearch), dependencies: (Flag, OtherComp));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == (Flag ? this : OtherComp).Search), dependencies: (Flag, OtherComp, Search));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == Search), dependencies: (Flag ? this : OtherComp).Search);

                    // 3. Mixed non-'this' receivers report condition and each non-'this' arm
                    _ = UseLiveQuery(() => Todos.Where(t => t.CategoryId == (Flag ? FilterModel : OtherFilter).CategoryId));

                    // 4. Single-assigned outer local 'this' and mixed-'this' aliases expand 'this' members/helpers
                    var self = this;
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == self.Search));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == self.Search), dependencies: self);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == self.Search), dependencies: Search);
                    _ = UseLiveQuery(() => Todos.Filter(self.Matches));
                    _ = UseLiveQuery(() => Todos.Filter(self.Matches), dependencies: self);
                    _ = UseLiveQuery(() => Todos.Where(t => self.Matches(t)), dependencies: self);
                    _ = UseLiveQuery(() => Todos.Where(t => MatchesViaParam(self, t)), dependencies: self);
                    _ = UseLiveQuery(() => Todos.Filter(self.Matches), dependencies: Search);

                    var target = Flag ? this : OtherComp;
                    var maybe = MaybeSelf ?? this;
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == target.Search));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == target.Search), dependencies: target);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == maybe.Search), dependencies: maybe);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == target.Search), dependencies: (Flag, OtherComp));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == target.Search), dependencies: Search);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == target.Search), dependencies: (target, Search));
                    _ = UseLiveQuery(() => Todos.Filter(target.Matches), dependencies: target);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == target.ComputedSearch), dependencies: target);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(32, diagnostics.Length);

        // 1. All-'this' queries
        Assert.Equal(["(Flag ? this : this).Search", "Flag"], [GetHighlightedText(source, diagnostics[0]), GetHighlightedText(source, diagnostics[1])]);
        Assert.Contains("'Search'", diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Flag'", diagnostics[1].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[2].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Flag'", diagnostics[3].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[4].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Flag'", diagnostics[5].GetMessage(), StringComparison.Ordinal);

        // 2. Mixed 'this' + non-'this' queries
        Assert.Contains("'Search'", diagnostics[6].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Flag'", diagnostics[7].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'OtherComp'", diagnostics[8].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[9].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[10].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[11].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[12].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[13].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[14].GetMessage(), StringComparison.Ordinal);

        // 3. Mixed FilterModel/OtherFilter
        Assert.Contains("'Flag'", diagnostics[15].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'FilterModel'", diagnostics[16].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'OtherFilter'", diagnostics[17].GetMessage(), StringComparison.Ordinal);

        // 4. Outer local 'self', 'target', and 'maybe' aliases
        Assert.Contains("'Search'", diagnostics[18].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[19].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[20].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[21].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[22].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[23].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[24].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'target'", diagnostics[25].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[26].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[27].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[28].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'target'", diagnostics[29].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[30].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Search'", diagnostics[31].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PatternDeconstructionHelperMemberAndCollectionThisAliases_ReportThisMembers()
    {
        const string source = CommonPreamble + """

            public interface ISearchHost
            {
                string Search { get; }
                bool Matches(Todo todo);
            }

            public sealed class PatternAndHelperThisAliasComponent : LiveComponentBase, ISearchHost
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public string Search { get; set; } = "";
                [Parameter] public PatternAndHelperThisAliasComponent OtherComp { get; set; } = default!;
                [Parameter] public object ExternalBoxedFilter { get; set; } = default!;

                private PatternAndHelperThisAliasComponent _selfField = default!;
                private object _boxedSelfField = default!;
                private PatternAndHelperThisAliasComponent SelfProp => this;
                private object BoxedProp => this;
                private PatternAndHelperThisAliasComponent GetSelf() => this;
                private object GetSelfObj() => this;
                public bool Matches(Todo todo) => todo.Title == Search;
                private bool TryGetSelf(out PatternAndHelperThisAliasComponent comp) { comp = this; return true; }

                protected override void OnInitialized()
                {
                    _selfField = this;
                    _boxedSelfField = this;
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // 1. Factory-local pattern, property pattern, and deconstruction 'this' aliases warn on 'Search'
                    _ = UseLiveQuery(() =>
                    {
                        if (this is var inner) { return Todos.Where(t => t.Title == inner.Search); }
                        return Todos.Where(static _ => true);
                    });
                    _ = UseLiveQuery(() =>
                    {
                        if (this is { Search: var patSearch }) { return Todos.Where(t => t.Title == patSearch); }
                        return Todos.Where(static _ => true);
                    });
                    _ = UseLiveQuery(() =>
                    {
                        var (inner, _) = (this, 1);
                        return Todos.Where(t => t.Title == inner.Search);
                    });

                    // 2. Render-site pattern and deconstruction 'this' aliases still warn when only the alias is in dependencies
                    if (this is var self)
                    {
                        _ = UseLiveQuery(() => Todos.Where(t => t.Title == self.Search), dependencies: self);
                        _ = UseLiveQuery(() => Todos.Filter(self.Matches), dependencies: self);
                        _ = UseLiveQuery(() => Todos.Where(t => t.Title == self.Search), dependencies: Search);
                        _ = UseLiveQuery(() => Todos.Filter(self.Matches), dependencies: Search);
                    }

                    var (self2, _) = (this, 1);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == self2.Search), dependencies: self2);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == self2.Search), dependencies: Search);

                    // 3. 'this'-returning helper, computed property, and one-time-initialized field
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == GetSelf().Search));
                    _ = UseLiveQuery(() => Todos.Filter(GetSelf().Matches));
                    var selfFromHelper = GetSelf();
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == selfFromHelper.Search), dependencies: selfFromHelper);
                    _ = UseLiveQuery(() => Todos.Filter(selfFromHelper.Matches), dependencies: selfFromHelper);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == selfFromHelper.Search), dependencies: Search);

                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == SelfProp.Search), dependencies: SelfProp);
                    _ = UseLiveQuery(() => Todos.Filter(SelfProp.Matches), dependencies: SelfProp);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == SelfProp.Search), dependencies: Search);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == _selfField.Search), dependencies: _selfField);

                    // 4. Collection, out-var, and interface receivers that may inhabit 'this' still warn on 'Search'
                    var arr = new[] { this };
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == arr[0].Search), dependencies: arr);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == arr[0].Search), dependencies: (arr, Search));

                    if (TryGetSelf(out var outSelf))
                    {
                        _ = UseLiveQuery(() => Todos.Where(t => t.Title == outSelf.Search), dependencies: outSelf);
                    }

                    ISearchHost iface = this;
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == iface.Search), dependencies: iface);
                    _ = UseLiveQuery(() => Todos.Filter(iface.Matches), dependencies: iface);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == iface.Search), dependencies: Search);

                    // 5. Boxed 'object' and System.* interface ('IDisposable') 'this' aliases still warn on 'Search'
                    object boxed = this;
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)boxed).Search), dependencies: boxed);
                    _ = UseLiveQuery(() => Todos.Filter(((PatternAndHelperThisAliasComponent)boxed).Matches), dependencies: boxed);
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)boxed).Search), dependencies: Search);

                    IDisposable disp = this;
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)disp).Search), dependencies: disp);
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)disp).Search), dependencies: Search);

                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)GetSelfObj()).Search));
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)BoxedProp).Search), dependencies: BoxedProp);
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)BoxedProp).Search), dependencies: Search);
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)_boxedSelfField).Search), dependencies: _boxedSelfField);

                    object[] objArr = [this];
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)objArr[0]).Search), dependencies: objArr);
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)objArr[0]).Search), dependencies: (objArr, Search));

                    object objFromHelper = GetSelfObj();
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)objFromHelper).Search), dependencies: objFromHelper);
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Title == ((PatternAndHelperThisAliasComponent)objFromHelper).Search), dependencies: Search);

                    // 6. External [Parameter] component/boxed instances and fresh 'new' instances do NOT warn on 'this.Search'
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == OtherComp.Search), dependencies: OtherComp);
                    var otherAlias = OtherComp;
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == otherAlias.Search), dependencies: otherAlias);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == new PatternAndHelperThisAliasComponent().Search));
                    _ = UseLiveQuery(() => Todos.Filter(t => t.Id == ((FilterState)ExternalBoxedFilter).CategoryId), dependencies: ExternalBoxedFilter);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(25, diagnostics.Length);
        Assert.All(diagnostics, d => Assert.Contains("'Search'", d.GetMessage(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhereObservableExpressionStream_AllowsReactiveVarValueInsideExpressionTree_AndWarnsOutside()
    {
        const string source = CommonPreamble + """

            public sealed class DynamicWhereExpressionComponent : LiveComponentBase
            {
                [Inject] public required ILiveTable<Todo, int> Todos { get; init; }
                [Parameter] public int ProjectId { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var minPriority = UseReactiveVar(1);
                    var includeDone = UseReactiveVar(false);
                    var dynamicFilter = UseReactiveVar<Expression<Func<Todo, bool>>?>(t => !t.Done);

                    // 1. Passing ReactiveVar<Expression<Func<Todo, bool>>?> directly -> clean
                    _ = UseLiveQuery(() => Todos.Where(dynamicFilter));

                    // 2. Building Expression<Func<Todo, bool>> inside an observable stream while reading ReactiveVar.Value inside the expression tree -> clean
                    _ = UseLiveQuery(() => Todos.Where(includeDone.Select<bool, Expression<Func<Todo, bool>>?>(
                        all => all ? t => t.Priority >= minPriority.Value : t => !t.Done && t.Priority >= minPriority.Value)));

                    // 3. Chained LiveTableQuery.Where(IObservable<Expression<Func<Todo, bool>>?>) via single-assigned local -> clean
                    IObservable<Expression<Func<Todo, bool>>?> localPredicates = includeDone.Select<bool, Expression<Func<Todo, bool>>?>(
                        all => all ? null : t => t.Priority >= minPriority.Value);
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title != "").Where(localPredicates));

                    // 4. Reading ReactiveVar.Value OUTSIDE the expression tree (eagerly in the Select delegate) -> warns LIVESET001 on minPriority.Value!
                    _ = UseLiveQuery(() => Todos.Where(includeDone.Select<bool, Expression<Func<Todo, bool>>?>(
                        all => minPriority.Value > 0 ? t => t.Done == all : null)));

                    // 5. Capturing untracked [Parameter] ProjectId inside the emitted expression tree without dependencies -> warns LIVESET001 on ProjectId!
                    _ = UseLiveQuery(() => Todos.Where(includeDone.Select<bool, Expression<Func<Todo, bool>>?>(
                        _ => t => t.ProjectId == ProjectId)));
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(2, diagnostics.Length);
        Assert.Contains("'minPriority.Value'", diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'ProjectId'", diagnostics[1].GetMessage(), StringComparison.Ordinal);
    }

    /// <summary>Analyzes the source as written (with the earlier Use… names) and with the current names, which must agree.</summary>
    private static async Task<ImmutableArray<Diagnostic>> GetAnalyzerDiagnosticsAsync(
        string source,
        string filePath = "/src/TestComponent.cs")
    {
        var renamed = System.Text.RegularExpressions.Regex.Replace(source, @"\bUse(LiveQuery|LiveRow|LiveValue|ReactiveVar|PacedMutations)\b", "$1");
        var results = await Task.WhenAll(AnalyzeAsync(source, filePath), AnalyzeAsync(renamed, filePath));
        Assert.Equal(results[0].Select(static d => d.GetMessage()), results[1].Select(static d => d.GetMessage()));
        return results[0];
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, string filePath)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest),
            path: filePath);

        var compilation = CSharpCompilation.Create(
            assemblyName: "AnalyzerTestAssembly",
            syntaxTrees: [syntaxTree],
            references: References,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));

        var compilerErrors = compilation
            .GetDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .ToArray();

        Assert.True(
            compilerErrors.Length == 0,
            $"Test snippet failed C# compilation:{Environment.NewLine}{string.Join(Environment.NewLine, compilerErrors.Select(static e => e.ToString()))}");

        var withAnalyzers = compilation.WithAnalyzers([new ExhaustiveDependenciesAnalyzer()]);
        var diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync();
        return diagnostics
            .OrderBy(static d => d.Location.SourceSpan.Start)
            .ToImmutableArray();
    }

    private static string GetHighlightedText(string source, Diagnostic diagnostic)
    {
        var span = diagnostic.Location.SourceSpan;
        return source.Substring(span.Start, span.Length);
    }

    internal static ImmutableArray<MetadataReference> BuildMetadataReferences()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                paths.Add(path);
            }
        }

        Type[] anchorTypes =
        [
            typeof(ILiveTable<,>),
            typeof(LiveComponentBase),
            typeof(IChangeSet<,>),
            typeof(Observable),
            typeof(Subject<>),
            typeof(ComponentBase),
            typeof(ILogger),
        ];

        foreach (var type in anchorTypes)
        {
            if (!string.IsNullOrEmpty(type.Assembly.Location))
            {
                paths.Add(type.Assembly.Location);
            }
        }

        return paths
            .Select(static p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToImmutableArray();
    }
}
