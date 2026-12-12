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
            "Live query captures 'ProjectId' without tracking it; wrap it in UseReactiveVar(...) for incremental updates or pass it in 'dependencies' to rebuild when it changes",
            diag.GetMessage());
        Assert.Equal("ProjectId", GetHighlightedText(source, diag));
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
                [Inject] public ILiveCollection<Project, int> Projects { get; set; } = default!;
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
                            .Where(LocalPredicate)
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
                    _ = UseLiveQuery(() => Todos.Where(t => t.CategoryId == OptionalFilter?.CategoryId));
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.CategoryId == OptionalFilter?.CategoryId),
                        dependencies: OptionalFilter);
                    _ = UseLiveQuery(
                        () => Todos.Where(t => t.CategoryId == OptionalFilter?.CategoryId),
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
                    _ = UseLiveQuery(() => Todos.Where(IsUrgentPure));

                    // Stateful instance helper / method group / outer local function without dependencies -> flagged
                    _ = UseLiveQuery(() => Todos.Where(t => MatchesProject(t)));
                    _ = UseLiveQuery(() => Todos.Where(MatchesProject));
                    _ = UseLiveQuery(BuildProjectStream);
                    _ = UseLiveQuery(() => Todos.Where(LocalMatches));

                    // Same helpers WITH matching dependencies -> 0 diagnostics
                    _ = UseLiveQuery(() => Todos.Where(MatchesProject), dependencies: ProjectId);
                    _ = UseLiveQuery(BuildProjectStream, dependencies: ProjectId);
                    _ = UseLiveQuery(() => Todos.Where(LocalMatches), dependencies: minPriority);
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

                    // Subscribing to ReactiveVar (length-1 chain) stays quiet:
                    _ = UseLiveQuery(() => Todos.Where(search, static (t, s) => t.Title == s));
                    _ = UseLiveQuery(() => Todos.Where(_readonlySearch, static (t, s) => t.Title == s));

                    // Reading .Value synchronously inside a static predicate does NOT subscribe -> warns!
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == search.Value));
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == _readonlySearch.Value));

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
                    _ = UseLiveQuery(() => Todos.Where(Matches));

                    // 2. Non-'this' method group receiver
                    _ = UseLiveQuery(Other.Build);

                    // 3. Lambda stored in a local variable
                    Func<LiveStream<Todo, int>> factory = () => Todos.Where(t => t.ProjectId == ProjectId);
                    _ = UseLiveQuery(factory);

                    // Satisfied when dependencies are supplied:
                    _ = UseLiveQuery(Build, dependencies: ProjectId);
                    _ = UseLiveQuery(() => Todos.Where(Matches), dependencies: ProjectId);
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
                    // dependencies: search does NOT track search.Value, and dependencies: Todos does NOT track Todos.IsSynced!
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == search.Value), dependencies: search);
                    _ = UseLiveQuery(() => Todos.Where(t => Todos.IsSynced), dependencies: Todos);

                    // Passing the actual snapshot value path satisfies both:
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == search.Value), dependencies: search.Value);
                    _ = UseLiveQuery(() => Todos.Where(t => Todos.IsSynced), dependencies: Todos.IsSynced);

                    // 3. Calling UseReactiveVar INSIDE the factory runs only once -> flags Search!
                    _ = UseLiveQuery(() => Todos.Where(t => t.Title == UseReactiveVar(Search).Value));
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

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // 1. Live member on a local still inspects the local's initializer (stream.Changes, stream!.Changes, stream?.Changes).
                    var s1 = Todos.Where(t => t.ProjectId == ProjectId);
                    LiveStream<Todo, int>? s2 = Todos.Where(t => t.ProjectId == ProjectId);
                    LiveStream<Todo, int>? s3 = Todos.Where(t => t.ProjectId == ProjectId);
                    _ = UseLiveQuery(() => s1.Changes);
                    _ = UseLiveQuery(() => s2!.Changes);
                    _ = UseLiveQuery(() => s3?.Changes ?? Observable.Empty<IChangeSet<Todo, int>>());

                    // 2. Computed live properties and assigned mutable live fields are walked.
                    _fieldStream = Todos.Where(t => t.ProjectId == ProjectId);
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
    public async Task MemberAssignmentLocals_LocalFunctions_CoalesceAssignment_BaseProperties_AndReactiveVarHelpers_AreVerified()
    {
        const string source = CommonPreamble + """

            public sealed class LambdaEq(Func<Todo, Todo, bool> eq) : IEqualityComparer<Todo>
            {
                public bool Equals(Todo? x, Todo? y) => x is not null && y is not null && eq(x, y);
                public int GetHashCode(Todo obj) => 0;
            }

            public abstract class BaseStreamComponent : LiveComponentBase
            {
                protected LiveStream<Todo, int>? InheritedStream { get; set; }
            }

            public sealed class DerivedStreamComponent : BaseStreamComponent
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public int Bucket { get; set; } = 1;
                [Parameter] public string Search { get; set; } = "";

                private LiveStream<Todo, int>? _sLocal;
                private LiveStream<Todo, int>? _sLocalFunc;
                private LiveStream<Todo, int>? _sDelegateLocal;
                private LiveStream<Todo, int>? _sParam;
                private LiveStream<Todo, int>? _sCoalesce;
                private IEqualityComparer<Todo>? _cmp;

                private ReactiveVar<string> MakeSearchVar() => UseReactiveVar(Search);

                private void Load(int paramId)
                {
                    LiveStream<Todo, int> Build() => Todos.Where(t => t.ProjectId == ProjectId);
                    Func<LiveStream<Todo, int>> buildDel = () => Todos.Where(t => t.ProjectId == ProjectId);

                    _sLocalFunc = Build();
                    _sDelegateLocal = buildDel();
                    _sParam = Todos.Where(t => t.ProjectId == paramId);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    var id = ProjectId;
                    _sLocal = Todos.Where(t => t.ProjectId == id);
                    _sCoalesce ??= Todos.Where(t => t.ProjectId == ProjectId);
                    InheritedStream = Todos.Where(t => t.ProjectId == ProjectId);

                    var bucket = Bucket;
                    _cmp = new LambdaEq((a, b) => (a.Priority / bucket) == (b.Priority / bucket));

                    _ = UseLiveQuery(() => _sLocal!);
                    _ = UseLiveQuery(() => _sLocalFunc!);
                    _ = UseLiveQuery(() => _sDelegateLocal!);
                    _ = UseLiveQuery(() => _sParam!);
                    _ = UseLiveQuery(() => _sCoalesce!);
                    _ = UseLiveQuery(() => InheritedStream!);
                    _ = UseLiveRow(Todos, 1, comparer: _cmp);

                    // Render-site helper returning UseReactiveVar(Search) stays quiet; calling it inside the factory warns.
                    var search = MakeSearchVar();
                    _ = UseLiveQuery(() => Todos.Where(search, (t, s) => t.Title == s));
                    _ = UseLiveQuery(() => Todos.Where(MakeSearchVar(), (t, s) => t.Title == s));
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(8, diagnostics.Length);
        Assert.Equal(
            [
                "_sLocal",
                "_sLocalFunc",
                "_sDelegateLocal",
                "_sParam",
                "_sCoalesce",
                "InheritedStream",
                "_cmp",
                "MakeSearchVar()",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task DerivedOverrides_DerivedAssignments_CoalesceReactiveVar_Deconstruction_OutLocal_EventAdd_SetterValue_AndLocalAlias_AreVerified()
    {
        const string source = CommonPreamble + """

            public abstract class BaseHookComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;

                protected abstract LiveStream<Todo, int> Build();
                protected virtual LiveStream<Todo, int> Stream => Todos.Query();
                protected LiveStream<Todo, int>? AssignedStream { get; set; }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(Build);
                    _ = UseLiveQuery(() => Stream);
                    _ = UseLiveQuery(() => AssignedStream!);
                }
            }

            public sealed class DerivedHookComponent : BaseHookComponent
            {
                [Parameter] public int ProjectId { get; set; }

                protected override LiveStream<Todo, int> Build() =>
                    Todos.Where(t => t.ProjectId == ProjectId);

                protected override LiveStream<Todo, int> Stream =>
                    Todos.Where(t => t.ProjectId == ProjectId);

                protected override void OnInitialized()
                {
                    AssignedStream = Todos.Where(t => t.ProjectId == ProjectId);
                }
            }

            public sealed class RoundFiveWritesComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public string Search { get; set; } = "";

                private int _setterProjectId;
                private LiveStream<Todo, int>? _fromSetter;

                [Parameter]
                public int SetterProjectId
                {
                    get => _setterProjectId;
                    set
                    {
                        _setterProjectId = value;
                        _fromSetter = Todos.Where(t => t.ProjectId == value);
                    }
                }

                private ReactiveVar<string>? _coalescedSearch;
                private ReactiveVar<string>? _simpleSearch;
                private LiveStream<Todo, int>? _deconStream;
                private int _deconNum;
                private LiveStream<Todo, int>? _aliasedStream;
                private event Func<LiveStream<Todo, int>>? _evt;

                private ReactiveVar<string> MakeLocalSearchVar()
                {
                    var localVar = UseReactiveVar(Search);
                    return localVar;
                }

                private void Load(out LiveStream<Todo, int> local)
                {
                    local = Todos.Where(t => t.ProjectId == ProjectId);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // 1. Coalesce assignment of UseReactiveVar only runs while null -> warns! Simple render assignment stays quiet.
                    _coalescedSearch ??= UseReactiveVar(Search);
                    _ = UseLiveQuery(() => Todos.Where(_coalescedSearch, (t, s) => t.Title == s));

                    _simpleSearch = UseReactiveVar(Search);
                    _ = UseLiveQuery(() => Todos.Where(_simpleSearch, (t, s) => t.Title == s));

                    // 2. Deconstruction, out local, and event += writes -> warn!
                    (_deconStream, _deconNum) = (Todos.Where(t => t.ProjectId == ProjectId), 1);
                    _ = UseLiveQuery(() => _deconStream!);

                    Load(out var outLocal);
                    _ = UseLiveQuery(() => outLocal!);

                    _evt += () => Todos.Where(t => t.ProjectId == ProjectId);
                    _ = UseLiveQuery(() => _evt!.Invoke());

                    // 3. Property setter 'value' reports 'SetterProjectId' when untracked, and clears with dependencies: SetterProjectId!
                    _ = UseLiveQuery(() => _fromSetter!);
                    _ = UseLiveQuery(() => _fromSetter!, dependencies: SetterProjectId);

                    // 4. Single-assignment local alias clears with BOTH dependencies: id AND dependencies: ProjectId!
                    var id = ProjectId;
                    _aliasedStream = Todos.Where(t => t.ProjectId == id);
                    _ = UseLiveQuery(() => _aliasedStream!, dependencies: id);
                    _ = UseLiveQuery(() => _aliasedStream!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => Todos.Where(t => t.ProjectId == id), dependencies: ProjectId);

                    // 5. Render-site helper returning a local holding UseReactiveVar(Search) stays quiet; inside factory warns!
                    var helperVar = MakeLocalSearchVar();
                    _ = UseLiveQuery(() => Todos.Where(helperVar, (t, s) => t.Title == s));
                    _ = UseLiveQuery(() => Todos.Where(MakeLocalSearchVar(), (t, s) => t.Title == s));
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(9, diagnostics.Length);
        Assert.Equal(
            [
                "Build",
                "Stream",
                "AssignedStream",
                "_coalescedSearch",
                "_deconStream",
                "outLocal",
                "_evt",
                "_fromSetter",
                "MakeLocalSearchVar()",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
        Assert.Contains("'SetterProjectId'", diagnostics[7].GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("'value'", diagnostics[7].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutCalleeLocalsAndParams_NonRebuildingLifecycleAssignments_RefLocals_DeconstructMethod_SetterLocal_AndRenderReactiveVarHelpers_AreVerified()
    {
        const string source = CommonPreamble + """

            public abstract class BaseSearchHookComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                protected ReactiveVar<string>? InheritedSearch;

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => Todos.Where(InheritedSearch!, (t, s) => t.Title == s));
                }
            }

            public sealed class DerivedSearchHookComponent : BaseSearchHookComponent
            {
                [Parameter] public string Search { get; set; } = "";

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    InheritedSearch = UseReactiveVar(Search);
                    base.BuildRenderTree(builder);
                }
            }

            public sealed class RoundSixCasesComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public int OtherId { get; set; }
                [Parameter] public string Search { get; set; } = "";

                private LiveStream<Todo, int>? _sInit;
                private LiveStream<Todo, int>? _sClick;
                private LiveStream<Todo, int>? _sParamSet;
                private LiveStream<Todo, int>? _sRender;
                private LiveStream<Todo, int>? _sRef;
                private LiveStream<Todo, int>? _sDeconMethod;
                private int _nDeconMethod;
                private LiveStream<Todo, int>? _fromSetterLocal;
                private ReactiveVar<string>? _ensuredSearch;

                [Parameter]
                public int SetterWithLocal
                {
                    get => 0;
                    set
                    {
                        var id = value;
                        _fromSetterLocal = Todos.Where(t => t.ProjectId == id);
                    }
                }

                public void Deconstruct(out LiveStream<Todo, int> stream, out int n)
                {
                    stream = Todos.Where(t => t.ProjectId == ProjectId);
                    n = 1;
                }

                protected override void OnInitialized() =>
                    _sInit = Todos.Where(t => t.ProjectId == ProjectId);

                protected override void OnParametersSet() =>
                    _sParamSet = Todos.Where(t => t.ProjectId == ProjectId);

                private void OnClick()
                {
                    var id = ProjectId;
                    _sClick = Todos.Where(t => t.ProjectId == id);
                }

                private void EnsureSearch() => _ensuredSearch = UseReactiveVar(Search);

                private void LoadLocal(out LiveStream<Todo, int> local)
                {
                    var id = ProjectId;
                    local = Todos.Where(t => t.ProjectId == id);
                }

                private void LoadLocalFunc(out LiveStream<Todo, int> local)
                {
                    LiveStream<Todo, int> Build() => Todos.Where(t => t.ProjectId == ProjectId);
                    local = Build();
                }

                private void LoadDelegate(out LiveStream<Todo, int> local)
                {
                    Func<LiveStream<Todo, int>> build = () => Todos.Where(t => t.ProjectId == ProjectId);
                    local = build();
                }

                private void LoadWithParams(int unusedId, int projectId, out LiveStream<Todo, int> local)
                {
                    var id = projectId;
                    local = Todos.Where(t => t.ProjectId == id);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    // 1. out/ref callees see locals, local functions, delegates, and substitute only referenced parameters.
                    LoadLocal(out var s1);
                    _ = UseLiveQuery(() => s1);

                    LoadLocalFunc(out var s2);
                    _ = UseLiveQuery(() => s2);

                    LoadDelegate(out var s3);
                    _ = UseLiveQuery(() => s3);

                    LoadWithParams(OtherId, ProjectId, out var s4);
                    _ = UseLiveQuery(() => s4);
                    _ = UseLiveQuery(() => s4, dependencies: ProjectId);

                    // 2. Non-rebuilding assignments (OnInitialized, OnClick) still warn even with dependencies: ProjectId,
                    //    while OnParametersSet and render-method assignments stay quiet with dependencies: ProjectId.
                    _ = UseLiveQuery(() => _sInit!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sClick!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sParamSet!, dependencies: ProjectId);

                    _sRender = Todos.Where(t => t.ProjectId == ProjectId);
                    _ = UseLiveQuery(() => _sRender!, dependencies: ProjectId);

                    // 3. ref local write and custom Deconstruct method write -> warn!
                    ref var slot = ref _sRef;
                    slot = Todos.Where(t => t.ProjectId == ProjectId);
                    _ = UseLiveQuery(() => _sRef!);

                    (_sDeconMethod, _nDeconMethod) = this;
                    _ = UseLiveQuery(() => _sDeconMethod!);

                    // 4. Setter copying value into local reports 'SetterWithLocal' on bare hook and clears with dependencies: SetterWithLocal.
                    _ = UseLiveQuery(() => _fromSetterLocal!);
                    _ = UseLiveQuery(() => _fromSetterLocal!, dependencies: SetterWithLocal);

                    // 5. Render helper assigning _ensuredSearch = UseReactiveVar(Search) runs every render -> quiet.
                    EnsureSearch();
                    _ = UseLiveQuery(() => Todos.Where(_ensuredSearch!, (t, s) => t.Title == s));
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
                "s4",
                "_sInit",
                "_sClick",
                "_sRef",
                "_sDeconMethod",
                "_fromSetterLocal",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
        Assert.Contains("'ProjectId'", diagnostics[3].GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("'OtherId'", diagnostics[3].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'ProjectId'", diagnostics[5].GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("'id'", diagnostics[5].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'SetterWithLocal'", diagnostics[8].GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("'id'", diagnostics[8].GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("'value'", diagnostics[8].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AsyncSplit_NestedFunctions_PostHookOutAndDeconstruct_RefCoalesce_RefReturningCallsAndProperties_AndPreHookReactiveVarAndEvents_AreVerified()
    {
        const string source = CommonPreamble + """

            public sealed class SetParametersPostAwaitComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _sAfterBase;

                public override async Task SetParametersAsync(ParameterView parameters)
                {
                    await base.SetParametersAsync(parameters);
                    _sAfterBase = Todos.Where(t => t.ProjectId == ProjectId);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _sAfterBase!, dependencies: ProjectId);
                }
            }

            public sealed class RoundSevenCasesComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public string Search { get; set; } = "";

                private LiveStream<Todo, int>? _sBeforeAwait;
                private LiveStream<Todo, int>? _sAfterAwait;
                private LiveStream<Todo, int>? _sHelperAfterAwait;
                private LiveStream<Todo, int>? _sAfterRender;

                private LiveStream<Todo, int>? _sUncalledLocal;
                private LiveStream<Todo, int>? _sStoredLambda;
                private LiveStream<Todo, int>? _sDeclaredAboveCalledBelow;
                private LiveStream<Todo, int>? _sCalledAboveDeclaredBelow;
                private LiveStream<Todo, int>? _sSyncLocalInParamSet;
                private Action? _click;

                private LiveStream<Todo, int>? _sOutBeforeHook;
                private LiveStream<Todo, int>? _sOutAfterHook;
                private LiveStream<Todo, int>? _sDeconThisAfterHook;
                private LiveStream<Todo, int>? _sDeconTupleAfterHook;
                private int _n1;
                private int _n2;
                private LiveStream<Todo, int>? _sRefCoalesce;
                private LiveStream<Todo, int>? _sFieldCoalesce;

                private LiveStream<Todo, int>? _sSlotMethod;
                private LiveStream<Todo, int>? _sSlotProp;

                private ReactiveVar<string>? _searchParamSet;
                private ReactiveVar<string>? _searchAfterAwait;
                private event Func<LiveStream<Todo, int>>? _evtParamSet;
                private event Func<LiveStream<Todo, int>>? _evtAfterAwait;

                private ref LiveStream<Todo, int>? SlotMethod() => ref _sSlotMethod;
                private ref LiveStream<Todo, int>? SlotProp => ref _sSlotProp;

                public void Deconstruct(out LiveStream<Todo, int> stream, out int n)
                {
                    stream = Todos.Where(t => t.ProjectId == ProjectId);
                    n = 1;
                }

                private void AssignHelperAfterAwait() =>
                    _sHelperAfterAwait = Todos.Where(t => t.ProjectId == ProjectId);

                private void Load(out LiveStream<Todo, int> local) =>
                    local = Todos.Where(t => t.ProjectId == ProjectId);

                private void LoadCoalesce(ref LiveStream<Todo, int>? local) =>
                    local ??= Todos.Where(t => t.ProjectId == ProjectId);

                protected override void OnParametersSet()
                {
                    void SyncInit() => _sSyncLocalInParamSet = Todos.Where(t => t.ProjectId == ProjectId);
                    SyncInit();

                    _click = () => _sStoredLambda = Todos.Where(t => t.ProjectId == ProjectId);
                    LoadCoalesce(ref _sRefCoalesce);

                    _searchParamSet = UseReactiveVar(Search);
                    _evtParamSet += () => Todos.Where(t => t.ProjectId == ProjectId);
                }

                protected override async Task OnParametersSetAsync()
                {
                    _sBeforeAwait = Todos.Where(t => t.ProjectId == ProjectId);
                    await Task.Yield();
                    _sAfterAwait = Todos.Where(t => t.ProjectId == ProjectId);
                    AssignHelperAfterAwait();
                    _searchAfterAwait = UseReactiveVar(Search);
                    _evtAfterAwait += () => Todos.Where(t => t.ProjectId == ProjectId);
                }

                protected override void OnAfterRender(bool firstRender) =>
                    _sAfterRender = Todos.Where(t => t.ProjectId == ProjectId);

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    void Uncalled() => _sUncalledLocal = Todos.Where(t => t.ProjectId == ProjectId);
                    void DeclaredAboveCalledBelow() => _sDeclaredAboveCalledBelow = Todos.Where(t => t.ProjectId == ProjectId);

                    CalledAboveDeclaredBelow();
                    Load(out _sOutBeforeHook);
                    _sFieldCoalesce ??= Todos.Where(t => t.ProjectId == ProjectId);
                    Load(out SlotMethod());
                    SlotProp = Todos.Where(t => t.ProjectId == ProjectId);

                    // 1. Pre-await OnParametersSetAsync stays quiet with dependencies; post-await and OnAfterRender warn!
                    _ = UseLiveQuery(() => _sBeforeAwait!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sAfterAwait!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sHelperAfterAwait!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sAfterRender!, dependencies: ProjectId);

                    // 2. Nested functions: uncalled local, stored lambda, and declared-above-called-below warn;
                    //    called-above-declared-below and sync local in OnParametersSet stay quiet with dependencies (and warn without).
                    _ = UseLiveQuery(() => _sUncalledLocal!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sStoredLambda!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sDeclaredAboveCalledBelow!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sCalledAboveDeclaredBelow!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sCalledAboveDeclaredBelow!);
                    _ = UseLiveQuery(() => _sSyncLocalInParamSet!, dependencies: ProjectId);

                    // 3. Before-hook out stays quiet with dependencies; after-hook out/deconstructions and ??= warn!
                    _ = UseLiveQuery(() => _sOutBeforeHook!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sOutAfterHook!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sDeconThisAfterHook!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sDeconTupleAfterHook!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sRefCoalesce!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sFieldCoalesce!, dependencies: ProjectId);

                    // 4. ref-returning call passed as out and ref-returning property assignment report for both field and ref accessor!
                    _ = UseLiveQuery(() => _sSlotMethod!);
                    _ = UseLiveQuery(() => SlotMethod()!);
                    _ = UseLiveQuery(() => _sSlotMethod!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => SlotMethod()!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => SlotProp!);
                    _ = UseLiveQuery(() => _sSlotProp!);
                    _ = UseLiveQuery(() => _sSlotProp!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => SlotProp!, dependencies: ProjectId);

                    // 5. UseReactiveVar and _evt += in OnParametersSet stay quiet; post-await warns!
                    _ = UseLiveQuery(() => Todos.Where(_searchParamSet!, (t, s) => t.Title == s));
                    _ = UseLiveQuery(() => Todos.Where(_searchAfterAwait!, (t, s) => t.Title == s));
                    _ = UseLiveQuery(() => _evtParamSet!.Invoke(), dependencies: ProjectId);
                    _ = UseLiveQuery(() => _evtParamSet!.Invoke());
                    _ = UseLiveQuery(() => _evtAfterAwait!.Invoke(), dependencies: ProjectId);

                    DeclaredAboveCalledBelow();
                    Load(out _sOutAfterHook);
                    (_sDeconThisAfterHook, _n1) = this;
                    (_sDeconTupleAfterHook, _n2) = (Todos.Where(t => t.ProjectId == ProjectId), 1);

                    void CalledAboveDeclaredBelow() => _sCalledAboveDeclaredBelow = Todos.Where(t => t.ProjectId == ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(20, diagnostics.Length);
        Assert.Equal(
            [
                "_sAfterBase",
                "_sAfterAwait",
                "_sHelperAfterAwait",
                "_sAfterRender",
                "_sUncalledLocal",
                "_sStoredLambda",
                "_sDeclaredAboveCalledBelow",
                "_sCalledAboveDeclaredBelow",
                "_sOutAfterHook",
                "_sDeconThisAfterHook",
                "_sDeconTupleAfterHook",
                "_sRefCoalesce",
                "_sFieldCoalesce",
                "_sSlotMethod",
                "SlotMethod()",
                "SlotProp",
                "_sSlotProp",
                "_searchAfterAwait",
                "_evtParamSet",
                "_evtAfterAwait",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task AsyncForeachAndUsing_PostYieldCatch_SetParametersStaleVsParameterView_ConfigureAwait_UnawaitedAsync_FlowRefRebind_TupleCallDeconstruct_AndYieldBranch_AreVerified()
    {
        const string source = CommonPreamble + """

            public sealed class SyncAsyncRes : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            public sealed class YieldingAsyncRes : IAsyncDisposable
            {
                public async ValueTask DisposeAsync() => await Task.Yield();
            }

            public sealed class AsyncForeachAndUsingComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private IAsyncEnumerable<int> _pages = default!;
                private LiveStream<Todo, int>? _beforeForeach;
                private LiveStream<Todo, int>? _inSyncForeach;
                private LiveStream<Todo, int>? _afterSyncForeach;
                private LiveStream<Todo, int>? _inForeach;
                private LiveStream<Todo, int>? _afterForeach;

                protected override async Task OnParametersSetAsync()
                {
                    _beforeForeach = Todos.Where(t => t.ProjectId == ProjectId);
                    await foreach (var _ in SyncNumbersAsync())
                    {
                        _inSyncForeach = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                    _afterSyncForeach = Todos.Where(t => t.ProjectId == ProjectId);

                    await foreach (var _ in _pages)
                    {
                        _inForeach = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                    _afterForeach = Todos.Where(t => t.ProjectId == ProjectId);
                }

                private static async IAsyncEnumerable<int> SyncNumbersAsync()
                {
                    yield return 1;
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _beforeForeach!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _inSyncForeach!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterSyncForeach!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _inForeach!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterForeach!, dependencies: ProjectId);
                }
            }

            public sealed class AsyncUsingStatementAndDeclComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _afterSyncDisposedUsing;
                private LiveStream<Todo, int>? _insideAsyncUsing;
                private LiveStream<Todo, int>? _afterAsyncUsing;

                protected override async Task OnParametersSetAsync()
                {
                    await using (var s = new SyncAsyncRes())
                    {
                        _ = s;
                    }
                    _afterSyncDisposedUsing = Todos.Where(t => t.ProjectId == ProjectId);

                    await using (var r = new YieldingAsyncRes())
                    {
                        _insideAsyncUsing = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                    _afterAsyncUsing = Todos.Where(t => t.ProjectId == ProjectId);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _afterSyncDisposedUsing!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _insideAsyncUsing!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterAsyncUsing!, dependencies: ProjectId);
                }
            }

            public sealed class AsyncUsingDeclScopeExitComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _afterSyncScopeExit;
                private LiveStream<Todo, int>? _beforeScopeExit;
                private LiveStream<Todo, int>? _afterScopeExit;

                protected override async Task OnParametersSetAsync()
                {
                    {
                        await using var s = new SyncAsyncRes();
                        _ = s;
                    }
                    _afterSyncScopeExit = Todos.Where(t => t.ProjectId == ProjectId);

                    {
                        await using var r = new YieldingAsyncRes();
                        _beforeScopeExit = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                    _afterScopeExit = Todos.Where(t => t.ProjectId == ProjectId);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _afterSyncScopeExit!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _beforeScopeExit!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterScopeExit!, dependencies: ProjectId);
                }
            }

            public sealed class PostYieldCatchAndFinallyComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _inPostYieldCatch;
                private LiveStream<Todo, int>? _inPostYieldFinally;

                protected override async Task OnParametersSetAsync()
                {
                    try
                    {
                        await Task.Yield();
                    }
                    catch
                    {
                        _inPostYieldCatch = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                    finally
                    {
                        _inPostYieldFinally = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _inPostYieldCatch!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _inPostYieldFinally!, dependencies: ProjectId);
                }
            }

            public sealed class SetParametersStaleVsParameterViewComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _staleBeforeBase;
                private LiveStream<Todo, int>? _fromTryGetValue;
                private LiveStream<Todo, int>? _fromGetValueOrDefault;
                private LiveStream<Todo, int>? _untrackedTryGetValue;

                public override async Task SetParametersAsync(ParameterView parameters)
                {
                    _staleBeforeBase = Todos.Where(t => t.ProjectId == ProjectId);
                    var id = parameters.TryGetValue<int>(nameof(ProjectId), out var value) ? value : 0;
                    _fromTryGetValue = Todos.Where(t => t.ProjectId == id);
                    _fromGetValueOrDefault = Todos.Where(t => t.ProjectId == parameters.GetValueOrDefault<int>(nameof(ProjectId)));
                    _untrackedTryGetValue = Todos.Where(t => t.ProjectId == id);
                    await base.SetParametersAsync(parameters);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _staleBeforeBase!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _fromTryGetValue!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _fromGetValueOrDefault!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _untrackedTryGetValue!);
                }
            }

            public sealed class SetParametersSetPropertiesComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _freshAfterSetProps;
                private LiveStream<Todo, int>? _staleAliasAfterSetProps;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    var staleAlias = ProjectId;
                    parameters.SetParameterProperties(this);
                    _freshAfterSetProps = Todos.Where(t => t.ProjectId == ProjectId);
                    _staleAliasAfterSetProps = Todos.Where(t => t.ProjectId == staleAlias);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _freshAfterSetProps!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _staleAliasAfterSetProps!, dependencies: ProjectId);
                }
            }

            public sealed class SetParametersAwaitBeforeBaseComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _afterYieldAndSetProps;
                private LiveStream<Todo, int>? _afterYieldAndTryGetValue;
                private LiveStream<Todo, int>? _fromUnawaitedInSetParams;

                public override async Task SetParametersAsync(ParameterView parameters)
                {
                    await Task.Yield();
                    var id = parameters.TryGetValue<int>(nameof(ProjectId), out var value) ? value : 0;
                    _afterYieldAndTryGetValue = Todos.Where(t => t.ProjectId == id);
                    parameters.SetParameterProperties(this);
                    _ = FireAndForgetWriteAsync();
                    _afterYieldAndSetProps = Todos.Where(t => t.ProjectId == ProjectId);
                    await base.SetParametersAsync(ParameterView.Empty);
                }

                private async Task FireAndForgetWriteAsync()
                {
                    await Task.Yield();
                    _fromUnawaitedInSetParams = Todos.Where(t => t.ProjectId == ProjectId);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _afterYieldAndSetProps!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterYieldAndTryGetValue!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _fromUnawaitedInSetParams!, dependencies: ProjectId);
                }
            }

            public sealed class SetParametersSharedHelperStaleComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _sViaSharedAssign;
                private LiveStream<Todo, int>? _staleViaBuild;
                private LiveStream<Todo, int>? _freshViaBuild;

                private void Assign() => _sViaSharedAssign = Todos.Where(t => t.ProjectId == ProjectId);

                private LiveStream<Todo, int> Build() => Todos.Where(t => t.ProjectId == ProjectId);

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    Assign();
                    _staleViaBuild = Build();
                    return base.SetParametersAsync(parameters);
                }

                protected override void OnParametersSet()
                {
                    if (false)
                    {
                        Assign();
                    }

                    _freshViaBuild = Build();
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _sViaSharedAssign!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _staleViaBuild!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _freshViaBuild!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => Build(), dependencies: ProjectId);
                }
            }

            public sealed class ConfigureAwaitAndLocalFuncSyncComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _afterConfiguredSyncAwaits;
                private LiveStream<Todo, int>? _innerSyncLocal;
                private LiveStream<Todo, int>? _afterSyncLocal;
                private LiveStream<Todo, int>? _afterForceYielding;

                protected override async Task OnParametersSetAsync()
                {
                    await Task.CompletedTask.ConfigureAwait(false);
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    await base.OnParametersSetAsync().ConfigureAwait(false);
                    _afterConfiguredSyncAwaits = Todos.Where(t => t.ProjectId == ProjectId);

                    async Task LocalSync()
                    {
                        await Task.CompletedTask;
                        _innerSyncLocal = Todos.Where(t => t.ProjectId == ProjectId);
                    }

                    await LocalSync();
                    _afterSyncLocal = Todos.Where(t => t.ProjectId == ProjectId);

                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    _afterForceYielding = Todos.Where(t => t.ProjectId == ProjectId);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _afterConfiguredSyncAwaits!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _innerSyncLocal!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterSyncLocal!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterForceYielding!, dependencies: ProjectId);
                }
            }

            public sealed class UnawaitedAsyncAndRefAndTupleComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public int OtherId { get; set; }

                private LiveStream<Todo, int>? _beforeInternalAwait;
                private LiveStream<Todo, int>? _afterInternalAwait;
                private LiveStream<Todo, int>? _afterUnawaitedCall;

                private LiveStream<Todo, int>? _sReboundClean;
                private LiveStream<Todo, int>? _sReboundLate;

                private LiveStream<Todo, int>? _sFromPair;
                private LiveStream<Todo, int>? _sFromBlockPair;
                private LiveStream<Todo, int>? _sFromUntrackedElem;

                protected override void OnParametersSet()
                {
                    _ = LoadAsync();
                    _afterUnawaitedCall = Todos.Where(t => t.ProjectId == ProjectId);

                    ref var slot = ref _sReboundClean;
                    slot = Todos.Where(t => t.ProjectId == ProjectId);
                    slot = ref _sReboundLate;
                    slot = Todos.Where(t => t.ProjectId == OtherId);

                    (_sFromPair, var n1) = Pair();
                    (_sFromBlockPair, var n2) = BlockPair(ProjectId, OtherId);
                    (_sFromUntrackedElem, var n3) = BlockPair(OtherId, ProjectId);
                    _ = n1 + n2 + n3;
                }

                private async Task LoadAsync()
                {
                    _beforeInternalAwait = Todos.Where(t => t.ProjectId == ProjectId);
                    await Task.Yield();
                    _afterInternalAwait = Todos.Where(t => t.ProjectId == ProjectId);
                }

                private (LiveStream<Todo, int> Stream, int Count) Pair() =>
                    (Todos.Where(t => t.ProjectId == ProjectId), OtherId);

                private (LiveStream<Todo, int> Stream, int Count) BlockPair(int trackedId, int otherCount)
                {
                    var s = Todos.Where(t => t.ProjectId == trackedId);
                    return (s, otherCount);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _beforeInternalAwait!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterInternalAwait!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterUnawaitedCall!, dependencies: ProjectId);

                    _ = UseLiveQuery(() => _sReboundClean!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sReboundLate!, dependencies: ProjectId);

                    _ = UseLiveQuery(() => _sFromPair!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sFromBlockPair!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sFromUntrackedElem!, dependencies: ProjectId);
                }
            }

            public sealed class YieldingBranchComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _sElseOfYield;

                protected override async Task OnParametersSetAsync()
                {
                    if (ProjectId == 0)
                    {
                        await Task.Yield();
                    }
                    else
                    {
                        _sElseOfYield = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _sElseOfYield!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(
            [
                "_inForeach",
                "_afterForeach",
                "_afterAsyncUsing",
                "_afterScopeExit",
                "_inPostYieldCatch",
                "_inPostYieldFinally",
                "_staleBeforeBase",
                "_untrackedTryGetValue",
                "_staleAliasAfterSetProps",
                "_fromUnawaitedInSetParams",
                "_sViaSharedAssign",
                "_staleViaBuild",
                "_afterForceYielding",
                "_afterInternalAwait",
                "_sReboundLate",
                "_sFromUntrackedElem",
                "_sElseOfYield",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task SetParametersEarlyReturns_AndValueTaskWrappingTaskConstructors_AreVerified()
    {
        const string source = CommonPreamble + """

            public sealed class TaskWrappedSyncDisp : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => new ValueTask(Task.CompletedTask);
            }

            public sealed class TaskWrappedYieldDisp : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => new ValueTask(Task.Delay(1));
            }

            public sealed class ValueTaskFromTaskCtorComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _afterTaskDisp;
                private LiveStream<Todo, int>? _afterValueTaskOfTaskFromResult;
                private LiveStream<Todo, int>? _afterYieldingTaskDisp;
                private LiveStream<Todo, int>? _afterYieldingValueTaskOfTask;

                private static async Task<int> YieldingIntAsync()
                {
                    await Task.Yield();
                    return 1;
                }

                protected override async Task OnParametersSetAsync()
                {
                    await using (var d = new TaskWrappedSyncDisp())
                    {
                        _ = d;
                    }

                    _afterTaskDisp = Todos.Where(t => t.ProjectId == ProjectId);

                    var n = await new ValueTask<int>(Task.FromResult(1));
                    _ = n;
                    await new ValueTask(Task.CompletedTask);
                    _afterValueTaskOfTaskFromResult = Todos.Where(t => t.ProjectId == ProjectId);

                    if (ProjectId < 0)
                    {
                        await using (var yd = new TaskWrappedYieldDisp())
                        {
                            _ = yd;
                        }

                        _afterYieldingTaskDisp = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                    else
                    {
                        _ = await new ValueTask<int>(YieldingIntAsync());
                        _afterYieldingValueTaskOfTask = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _afterTaskDisp!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterValueTaskOfTaskFromResult!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterYieldingTaskDisp!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _afterYieldingValueTaskOfTask!, dependencies: ProjectId);
                }
            }

            public sealed class SetParametersIfEarlyReturnComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                public bool Flag { get; set; }
                public bool SkipRender { get; set; }

                private LiveStream<Todo, int>? _early;
                private LiveStream<Todo, int>? _sometimes;
                private LiveStream<Todo, int>? _sometimesViaParamView;
                private LiveStream<Todo, int>? _partialStale;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    if (SkipRender)
                    {
                        return Task.CompletedTask;
                    }

                    if (Flag)
                    {
                        parameters.SetParameterProperties(this);
                        var localId = ProjectId;
                        _early = Todos.Where(t => t.ProjectId == localId);
                        _sometimes = Todos.Where(t => t.ProjectId == ProjectId);
                        _sometimesViaParamView = Todos.Where(t => t.ProjectId == parameters.GetValueOrDefault<int>(nameof(ProjectId)));
                        _partialStale = Todos.Where(t => t.ProjectId == ProjectId);
                        return base.SetParametersAsync(ParameterView.Empty);
                    }

                    _partialStale = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    _early = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _early!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sometimes!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sometimesViaParamView!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _partialStale!, dependencies: ProjectId);
                }
            }

            public sealed class SetParametersSwitchEarlyReturnComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                public int Mode { get; set; }

                private LiveStream<Todo, int>? _switchedAllBase;
                private LiveStream<Todo, int>? _switchedMissingArm;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    switch (Mode)
                    {
                        case 0:
                            parameters.SetParameterProperties(this);
                            _switchedAllBase = Todos.Where(t => t.ProjectId == ProjectId);
                            _switchedMissingArm = Todos.Where(t => t.ProjectId == ProjectId);
                            return base.SetParametersAsync(ParameterView.Empty);
                        case 1:
                            return Task.CompletedTask;
                        default:
                            parameters.SetParameterProperties(this);
                            _switchedAllBase = Todos.Where(t => t.ProjectId == ProjectId);
                            return base.SetParametersAsync(ParameterView.Empty);
                    }
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _switchedAllBase!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _switchedMissingArm!, dependencies: ProjectId);
                }
            }

            public sealed class SetParametersNonExhaustiveSwitchComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                public int Mode { get; set; }

                private LiveStream<Todo, int>? _nonExhaustive;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    switch (Mode)
                    {
                        case 0:
                            parameters.SetParameterProperties(this);
                            _nonExhaustive = Todos.Where(t => t.ProjectId == ProjectId);
                            return base.SetParametersAsync(ParameterView.Empty);
                        case 1:
                            parameters.SetParameterProperties(this);
                            _nonExhaustive = Todos.Where(t => t.ProjectId == ProjectId);
                            return base.SetParametersAsync(ParameterView.Empty);
                    }

                    return base.SetParametersAsync(parameters);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _nonExhaustive!, dependencies: ProjectId);
                }
            }

            public enum FilterTab
            {
                Active,
                Completed,
            }

            public sealed class SetParametersEnumSwitchAndGotoComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                public FilterTab Tab { get; set; }
                public bool JumpToBase { get; set; }

                private LiveStream<Todo, int>? _enumExhaustive;
                private LiveStream<Todo, int>? _skippedByGoto;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    switch (Tab)
                    {
                        case FilterTab.Active:
                            parameters.SetParameterProperties(this);
                            _enumExhaustive = Todos.Where(t => !t.Done && t.ProjectId == ProjectId);
                            break;
                        case FilterTab.Completed:
                            parameters.SetParameterProperties(this);
                            _enumExhaustive = Todos.Where(t => t.Done && t.ProjectId == ProjectId);
                            break;
                    }

                    if (JumpToBase)
                    {
                        goto CallBase;
                    }

                    _skippedByGoto = Todos.Where(t => t.ProjectId == ProjectId);
                CallBase:
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _enumExhaustive!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _skippedByGoto!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(
            [
                "_afterYieldingTaskDisp",
                "_afterYieldingValueTaskOfTask",
                "_sometimes",
                "_sometimesViaParamView",
                "_partialStale",
                "_switchedMissingArm",
                "_nonExhaustive",
                // `_skippedByGoto` is deliberately silent: goto bails the analysis (Scope notes).
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task SetParametersOutRefStaleOrdering_SwitchBackwardGoto_DerivedOverrideBypass_AndStructuredRefWrites_AreVerified()
    {
        const string source = CommonPreamble + """

            public sealed class OutStaleBeforeApplyComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _staleOutBeforeApply;

                private void Load(ParameterView parameters, out LiveStream<Todo, int>? local)
                {
                    local = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    Load(parameters, out _staleOutBeforeApply);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _staleOutBeforeApply!, dependencies: ProjectId);
                }
            }

            public sealed class OutFreshAfterApplyComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _freshOutAfterApply;

                private void Load(ParameterView parameters, out LiveStream<Todo, int>? local)
                {
                    parameters.SetParameterProperties(this);
                    local = Todos.Where(t => t.ProjectId == ProjectId);
                }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    Load(parameters, out _freshOutAfterApply);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _freshOutAfterApply!, dependencies: ProjectId);
                }
            }

            public sealed class RefBranchingStaleComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                public bool Flag { get; set; }

                private LiveStream<Todo, int>? _refHalfStale;

                private void Load(ParameterView parameters, ref LiveStream<Todo, int>? local)
                {
                    if (Flag)
                    {
                        local = Todos.Where(t => t.ProjectId == ProjectId);
                        parameters.SetParameterProperties(this);
                    }
                    else
                    {
                        parameters.SetParameterProperties(this);
                        local = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    Load(parameters, ref _refHalfStale);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _refHalfStale!, dependencies: ProjectId);
                }
            }

            public sealed class SwitchCrossSectionGotoComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                public bool Flag { get; set; }

                private LiveStream<Todo, int>? _switchGotoSkipped;
                private LiveStream<Todo, int>? _switchGotoBoth;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    switch (Flag)
                    {
                        case true:
                            parameters.SetParameterProperties(this);
                            _switchGotoSkipped = Todos.Where(t => t.ProjectId == ProjectId);
                            _switchGotoBoth = Todos.Where(t => t.ProjectId == ProjectId);
                            goto done;
                        done:
                            return base.SetParametersAsync(ParameterView.Empty);
                        case false:
                            parameters.SetParameterProperties(this);
                            _switchGotoBoth = Todos.Where(t => t.ProjectId == ProjectId);
                            goto done;
                    }
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _switchGotoSkipped!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _switchGotoBoth!, dependencies: ProjectId);
                }
            }

            public sealed class SwitchGotoCaseLabelComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                public int Mode { get; set; }

                private LiveStream<Todo, int>? _viaGotoCase;
                private LiveStream<Todo, int>? _skippedViaGotoDefault;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    switch (Mode)
                    {
                        case 0:
                            parameters.SetParameterProperties(this);
                            _viaGotoCase = Todos.Where(t => t.ProjectId == ProjectId);
                            return base.SetParametersAsync(ParameterView.Empty);
                        case 1:
                            goto case 0;
                        case 2:
                            parameters.SetParameterProperties(this);
                            _viaGotoCase = Todos.Where(t => t.ProjectId == ProjectId);
                            _skippedViaGotoDefault = Todos.Where(t => t.ProjectId == ProjectId);
                            return base.SetParametersAsync(ParameterView.Empty);
                        case 3:
                            goto default;
                        default:
                            parameters.SetParameterProperties(this);
                            _viaGotoCase = Todos.Where(t => t.ProjectId == ProjectId);
                            return base.SetParametersAsync(ParameterView.Empty);
                    }
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _viaGotoCase!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _skippedViaGotoDefault!, dependencies: ProjectId);
                }
            }

            public class BaseBypassedSetParamsComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                protected LiveStream<Todo, int>? _baseBypassed;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _baseBypassed = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _baseBypassed!, dependencies: ProjectId);
                }
            }

            public sealed class DerivedBypassingSetParamsComponent : BaseBypassedSetParamsComponent
            {
                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    StateHasChanged();
                    return Task.CompletedTask;
                }
            }

            public class BaseChainedSetParamsComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                protected LiveStream<Todo, int>? _baseChained;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _baseChained = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _baseChained!, dependencies: ProjectId);
                }
            }

            public sealed class DerivedChainedSetParamsComponent : BaseChainedSetParamsComponent
            {
                public override Task SetParametersAsync(ParameterView parameters)
                {
                    return base.SetParametersAsync(parameters);
                }
            }

            public sealed class StructuredRefWriteComponent : LiveComponentBase
            {
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                public int Mode { get; set; }

                private LiveStream<Todo, int>? _refViaSwitch;
                private LiveStream<Todo, int>? _refViaWhileTrueBreak;
                private LiveStream<Todo, int>? _refViaTryCatchBoth;
                private LiveStream<Todo, int>? _refViaPartialTryCatch;

                private void LoadSwitch(ref LiveStream<Todo, int>? local)
                {
                    switch (Mode)
                    {
                        case 0:
                            local = Todos.Where(t => t.ProjectId == ProjectId);
                            break;
                        default:
                            local = Todos.Where(t => t.ProjectId == ProjectId);
                            break;
                    }
                }

                private void LoadLoop(ref LiveStream<Todo, int>? local)
                {
                    while (true)
                    {
                        local = Todos.Where(t => t.ProjectId == ProjectId);
                        break;
                    }
                }

                private void LoadTryCatchBoth(ref LiveStream<Todo, int>? local)
                {
                    try
                    {
                        local = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                    catch
                    {
                        local = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                }

                private void LoadPartialTryCatch(ref LiveStream<Todo, int>? local)
                {
                    try
                    {
                        local = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                    catch
                    {
                    }
                }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    LoadSwitch(ref _refViaSwitch);
                    LoadLoop(ref _refViaWhileTrueBreak);
                    LoadTryCatchBoth(ref _refViaTryCatchBoth);
                    LoadPartialTryCatch(ref _refViaPartialTryCatch);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _refViaSwitch!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _refViaWhileTrueBreak!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _refViaTryCatchBoth!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _refViaPartialTryCatch!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        // `_switchGotoSkipped` and `_skippedViaGotoDefault` are deliberately silent: goto bails the analysis (Scope notes).
        Assert.Equal(
            [
                "_staleOutBeforeApply",
                "_refHalfStale",
                "_baseBypassed",
                "_refViaPartialTryCatch",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task SetParametersMultiHopBackwardGoto_RenderTreeReplacement_OverloadDisambiguation_DeadStaleOverwrite_AndNonEmptyForEach_AreVerified()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using LiveSet;
            using LiveSet.Blazor;
            using Microsoft.AspNetCore.Components;
            using Microsoft.AspNetCore.Components.Rendering;

            namespace TestApp;

            public sealed record Todo(int Id, int ProjectId, bool Done);

            // 1. Multi-hop backward goto (4-hop and 20-hop) skipping assignment vs assigning before return
            public sealed class MultiHopBackwardGotoComponent : LiveComponentBase
            {
                private LiveStream<Todo, int>? _fourHopSkipped;
                private LiveStream<Todo, int>? _twentyHopSkipped;
                private LiveStream<Todo, int>? _fourHopAssigned;

                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public int Branch { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    if (Branch == 0)
                    {
                        _fourHopSkipped = Todos.Where(t => t.ProjectId == ProjectId);
                        _twentyHopSkipped = Todos.Where(t => t.ProjectId == ProjectId);
                        _fourHopAssigned = Todos.Where(t => t.ProjectId == ProjectId);
                        return base.SetParametersAsync(ParameterView.Empty);
                    }

                    if (Branch == 1)
                    {
                        _twentyHopSkipped = Todos.Where(t => t.ProjectId == ProjectId);
                        goto l1;
                    }

                    _fourHopSkipped = Todos.Where(t => t.ProjectId == ProjectId);
                    _fourHopAssigned = Todos.Where(t => t.ProjectId == ProjectId);
                    goto m1;

                l5:
                    _fourHopAssigned = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                l4:
                    goto l5;
                l3:
                    goto l4;
                l2:
                    goto l3;
                l1:
                    goto l2;

                m20:
                    return base.SetParametersAsync(ParameterView.Empty);
                m19: goto m20;
                m18: goto m19;
                m17: goto m18;
                m16: goto m17;
                m15: goto m16;
                m14: goto m15;
                m13: goto m14;
                m12: goto m13;
                m11: goto m12;
                m10: goto m11;
                m9: goto m10;
                m8: goto m9;
                m7: goto m8;
                m6: goto m7;
                m5: goto m6;
                m4: goto m5;
                m3: goto m4;
                m2: goto m3;
                m1: goto m2;
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _fourHopSkipped!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _twentyHopSkipped!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _fourHopAssigned!, dependencies: ProjectId);
                }
            }

            // 2. Subtype replacing BuildRenderTree does not invalidate base SetParametersAsync guarantee,
            //    while subtype calling base.BuildRenderTree without base.SetParametersAsync still warns.
            public class BaseReplacedRenderTreeComponent : LiveComponentBase
            {
                private LiveStream<Todo, int>? _s;

                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _s = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                    => _ = UseLiveQuery(() => _s!, dependencies: ProjectId);
            }

            public sealed class DerivedReplacesRenderTreeComponent : BaseReplacedRenderTreeComponent
            {
                protected override void BuildRenderTree(RenderTreeBuilder builder) { }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    StateHasChanged();
                    return Task.CompletedTask;
                }
            }

            public class BaseChainedRenderTreeComponent : LiveComponentBase
            {
                private LiveStream<Todo, int>? _chainedWarn;

                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _chainedWarn = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                    => _ = UseLiveQuery(() => _chainedWarn!, dependencies: ProjectId);
            }

            public sealed class DerivedCallsBaseRenderTreeComponent : BaseChainedRenderTreeComponent
            {
                protected override void BuildRenderTree(RenderTreeBuilder builder) => base.BuildRenderTree(builder);

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    StateHasChanged();
                    return Task.CompletedTask;
                }
            }

            // 3. Non-override SetParametersAsync(object) overload declared above override SetParametersAsync(ParameterView)
            public sealed class OverloadedSetParametersComponent : LiveComponentBase
            {
                private LiveStream<Todo, int>? _fromRealOverride;

                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public Task SetParametersAsync(object unused) => Task.CompletedTask;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _fromRealOverride = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                    => _ = UseLiveQuery(() => _fromRealOverride!, dependencies: ProjectId);
            }

            // 4. Stale pre-apply write overwritten on all render paths vs partial overwrite vs escaped before overwrite,
            //    and 5. foreach over non-empty collection (new[] { 1 }) vs dynamic collection
            public sealed class DeadStaleOverwriteAndForEachComponent : LiveComponentBase
            {
                private LiveStream<Todo, int>? _overwrittenDirect;
                private LiveStream<Todo, int>? _overwrittenViaHelper;
                private LiveStream<Todo, int>? _overwrittenOnOneBranchOnly;
                private LiveStream<Todo, int>? _escapedBeforeOverwrite;
                private LiveStream<Todo, int>? _forEachOneElement;
                private LiveStream<Todo, int>? _forEachDynamic;

                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public bool Flag { get; set; }
                [Parameter] public IEnumerable<int> DynamicItems { get; set; } = Array.Empty<int>();

                private void RebuildHelper() => _overwrittenViaHelper = Todos.Where(t => t.ProjectId == ProjectId);

                private void LoadViaOneElementForEach(ref LiveStream<Todo, int>? local)
                {
                    foreach (var n in new[] { 1 })
                    {
                        local = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                }

                private void LoadViaDynamicForEach(ref LiveStream<Todo, int>? local)
                {
                    foreach (var n in DynamicItems)
                    {
                        local = Todos.Where(t => t.ProjectId == ProjectId);
                    }
                }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _overwrittenDirect = Todos.Where(t => t.ProjectId == ProjectId);
                    RebuildHelper();
                    _overwrittenOnOneBranchOnly = Todos.Where(t => t.ProjectId == ProjectId);
                    var localOverwritten = Todos.Where(t => t.ProjectId == ProjectId);

                    parameters.SetParameterProperties(this);

                    _escapedBeforeOverwrite = _overwrittenDirect;
                    _overwrittenDirect = Todos.Where(t => t.ProjectId == ProjectId);
                    RebuildHelper();
                    if (Flag)
                    {
                        _overwrittenOnOneBranchOnly = Todos.Where(t => t.ProjectId == ProjectId);
                    }

                    foreach (var n in new[] { 1 })
                    {
                        localOverwritten = Todos.Where(t => t.ProjectId == ProjectId);
                    }

                    _ = UseLiveQuery(() => localOverwritten, dependencies: ProjectId);

                    LoadViaOneElementForEach(ref _forEachOneElement);
                    LoadViaDynamicForEach(ref _forEachDynamic);

                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _overwrittenDirect!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _overwrittenViaHelper!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _overwrittenOnOneBranchOnly!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _escapedBeforeOverwrite!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _forEachOneElement!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _forEachDynamic!, dependencies: ProjectId);
                }
            }
            """;

        // Deliberately silent (see the Scope notes): the goto components (`_fourHopSkipped`, `_twentyHopSkipped`), since
        // goto bails the SetParametersAsync analysis; and `_forEachDynamic`, since a loop body is taken to run.
        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(
            [
                "_chainedWarn",
                "_overwrittenOnOneBranchOnly",
                "_escapedBeforeOverwrite",
            ],
            diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task ANonPrivateHelper_RunsOnlyWhereACallerRunsIt()
    {
        // A derived type that never calls the protected helper must not make its hook look executed for that type.
        const string source = CommonPreamble + """

            public class BaseC : LiveComponentBase
            {
                private LiveStream<Todo, int>? _s;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                protected void RenderCore() => _ = UseLiveQuery(() => _s!, dependencies: ProjectId);

                protected override void BuildRenderTree(RenderTreeBuilder b) => RenderCore();

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _s = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }
            }

            public sealed class DerivedC : BaseC
            {
                protected override void BuildRenderTree(RenderTreeBuilder b) { }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    StateHasChanged();
                    return Task.CompletedTask;
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    [Fact]
    public async Task AForEachBody_IsTakenToRun_WhateverTheCollection()
    {
        // Iteration counts are not tracked (Scope notes): even the capacity-only, empty collection is silent.
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _capacityOnly;
                private LiveStream<Todo, int>? _added;
                private LiveStream<Todo, int>? _indexed;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    foreach (var n in new List<int> { Capacity = 1 })
                        _capacityOnly = Todos.Where(t => t.ProjectId == ProjectId);
                    foreach (var n in new List<int> { 1 })
                        _added = Todos.Where(t => t.ProjectId == ProjectId);
                    foreach (var n in new Dictionary<int, int> { [1] = 1 })
                        _indexed = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _capacityOnly!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _added!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _indexed!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task ACopyOfAnOverwrittenField_TakesTheLiveWrite_NotTheDeadStaleOne()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                private LiveStream<Todo, int>? _chained;
                private LiveStream<Todo, int>? _chainedCopy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    _chained = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    _copy = _src;
                    _chained = _chained.Where(t => t.Done);
                    _chainedCopy = _chained;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _src!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _chainedCopy!, dependencies: ProjectId);
                }
            }
            """;

        // `_chained` re-reads itself, so its pre-apply stream reaches `_chainedCopy` and stays stale.
        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(["_chainedCopy"], diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task AForBody_IsTakenToRun_WhateverItsFirstTest()
    {
        // Iteration counts are not tracked (Scope notes): `i < 0` is silent too.
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _constBound;
                private LiveStream<Todo, int>? _literalBound;
                private LiveStream<Todo, int>? _zeroBound;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    const int n = 1;
                    for (var i = 0; i < n; i++)
                        _constBound = Todos.Where(t => t.ProjectId == ProjectId);
                    for (int i = 0; i < 1; i++)
                        _literalBound = Todos.Where(t => t.ProjectId == ProjectId);
                    for (var i = 0; i < 0; i++)
                        _zeroBound = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _constBound!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _literalBound!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _zeroBound!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task AWriteThroughAnAliasOrASnapshot_IsAnOverwrite_SoItsCopyIsSilent()
    {
        // Values are not tracked (Scope notes): `_a = alias` overwrites `_a`, whatever `alias` holds.
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _a;
                private LiveStream<Todo, int>? _aCopy;
                private LiveStream<Todo, int>? _b;
                private LiveStream<Todo, int>? _hold;
                private LiveStream<Todo, int>? _bCopy;
                private LiveStream<Todo, int>? _c;
                private LiveStream<Todo, int>? _cCopy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _a = Todos.Where(t => t.ProjectId == ProjectId);
                    _b = Todos.Where(t => t.ProjectId == ProjectId);
                    _c = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    var alias = _a;
                    _a = alias;
                    _aCopy = _a;
                    _hold = _b;
                    _b = _hold;
                    _bCopy = _b;
                    var aliasC = _c;
                    _c = aliasC.Where(t => t.Done);
                    _cCopy = _c;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _aCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _bCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _cCopy!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task AForHeaderThatAssignsANonConstant_StillHasItsBodyTakenToRun()
    {
        // Iteration counts are not tracked (Scope notes).
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _comma;
                private LiveStream<Todo, int>? _unsigned;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    int i;
                    for (i = 0, i = ProjectId; i < 1; i++)
                        _comma = Todos.Where(t => t.ProjectId == ProjectId);
                    for (var j = -1; j < 1u; j++)
                        _unsigned = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _comma!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _unsigned!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task OnlyTheConstructorsARuntimeTypeChainsTo_RunForIt()
    {
        const string baseType = CommonPreamble + """

            public class BaseC : LiveComponentBase
            {
                private LiveStream<Todo, int>? _s;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public BaseC() {}
                public BaseC(int unused) => RenderCore();

                protected void RenderCore() => _ = UseLiveQuery(() => _s!, dependencies: ProjectId);

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _s = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }
            }
            """;

        // Chains to BaseC(), which never renders the hook: quiet.
        const string implicitCtor = baseType + """

            public sealed class DerivedC : BaseC
            {
                protected override void BuildRenderTree(RenderTreeBuilder b) {}

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    return Task.CompletedTask;
                }
            }
            """;
        Assert.Empty(await GetAnalyzerDiagnosticsAsync(implicitCtor));

        // Chains to BaseC(int), which renders the hook, and skips the write: right to warn.
        const string intCtor = baseType + """

            public sealed class DerivedViaIntCtor : BaseC
            {
                public DerivedViaIntCtor() : base(1) {}

                protected override void BuildRenderTree(RenderTreeBuilder b) {}

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    return Task.CompletedTask;
                }
            }
            """;
        var diagnostics = await GetAnalyzerDiagnosticsAsync(intCtor);
        Assert.Equal(["_s"], diagnostics.Select(d => GetHighlightedText(intCtor, d)).ToArray());
    }

    [Fact]
    public async Task AWriteInANestedBlockThatAlwaysRuns_KillsTheStaleWrite()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    {
                        _src = Todos.Where(t => t.Done);
                    }
                    _copy = _src;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    [Fact]
    public async Task AWriteInSetParametersAsync_KillsAConstructorsWrite()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public C()
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _src = Todos.Where(t => t.Done);
                    _copy = _src;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    // Cursor review 6289611015, finding 1. Declared `DerivedC()`: its implicit `base()` is bound by the compiler (the constructor body operation's initializer),
    // so the analyzer follows the constructor overload resolution picks, including the two pairs a hand-written ranking
    // got wrong (`params int[]` over `(int = 0, params int[])`, and `params ReadOnlySpan<int>` over `params int[]`).
    // Implicit `DerivedC()`: nothing to bind; only an accessible parameterless base constructor is known to win, and
    // anything else is unknown, so the hook is not taken to run through it (silent, see the Scope notes).
    [Theory]
    [InlineData("public BaseC(int unused = 0) => RenderCore();\n    public BaseC() {}", true, false)]
    [InlineData("public BaseC(int unused = 0) => RenderCore();\n    public BaseC() {}", false, false)]
    [InlineData("public BaseC(params int[] xs) => RenderCore();\n    public BaseC() {}", true, false)]
    [InlineData("public BaseC(params int[] xs) => RenderCore();\n    public BaseC() {}", false, false)]
    [InlineData("public BaseC() => RenderCore();\n    public BaseC(int unused = 0) {}", true, true)]
    [InlineData("public BaseC() => RenderCore();\n    public BaseC(int unused = 0) {}", false, true)]
    [InlineData("private BaseC() {}\n    public BaseC(int unused = 0) => RenderCore();", true, true)]
    [InlineData("private BaseC() {}\n    public BaseC(int unused = 0) => RenderCore();", false, false)]
    [InlineData("public BaseC(params int[] xs) {}\n    public BaseC(int unused = 0) => RenderCore();", true, true)]
    [InlineData("public BaseC(params int[] xs) {}\n    public BaseC(int unused = 0) => RenderCore();", false, false)]
    [InlineData("public BaseC(params int[] xs) => RenderCore();\n    public BaseC(int unused = 0, params int[] ys) {}", true, true)]
    [InlineData("public BaseC(params int[] xs) => RenderCore();\n    public BaseC(int unused = 0, params int[] ys) {}", false, false)]
    [InlineData("public BaseC(params int[] xs) {}\n    public BaseC(int unused = 0, params int[] ys) => RenderCore();", true, false)]
    [InlineData("public BaseC(params int[] xs) {}\n    public BaseC(int unused = 0, params int[] ys) => RenderCore();", false, false)]
    [InlineData("public BaseC(params int[] xs) {}\n    public BaseC(params System.ReadOnlySpan<int> xs) => RenderCore();", true, true)]
    [InlineData("public BaseC(params int[] xs) {}\n    public BaseC(params System.ReadOnlySpan<int> xs) => RenderCore();", false, false)]
    [InlineData("public BaseC(params System.ReadOnlySpan<int> xs) => RenderCore();\n    public BaseC(params int[] xs) {}", true, true)]
    public async Task AnImplicitBaseConstructorCall_IsBoundByTheCompiler_OrUnknownAndSilent(string constructors, bool derivedDeclaresConstructor, bool renders)
    {
        var source = CommonPreamble + """

            public class BaseC : LiveComponentBase
            {
                private LiveStream<Todo, int>? _s;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                CTORS

                protected void RenderCore() => _ = UseLiveQuery(() => _s!, dependencies: ProjectId);

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _s = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }
            }

            public sealed class DerivedC : BaseC
            {
                DERIVED_CTOR

                protected override void BuildRenderTree(RenderTreeBuilder b) {}

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    return Task.CompletedTask;
                }
            }
            """.Replace("CTORS", constructors, StringComparison.Ordinal)
            .Replace("DERIVED_CTOR", derivedDeclaresConstructor ? "public DerivedC() {}" : "", StringComparison.Ordinal);

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(renders ? ["_s"] : Array.Empty<string>(), diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    [Fact]
    public async Task AWriteWhoseValueMayAliasTheStaleStream_IsStillAnOverwrite_SoItsCopyIsSilent()
    {
        // Values are not tracked (Scope notes): each of these writes counts as an overwrite.
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _a;
                private LiveStream<Todo, int>? _aCopy;
                private LiveStream<Todo, int>? _b;
                private LiveStream<Todo, int>? _bCopy;
                private LiveStream<Todo, int>? _c;
                private LiveStream<Todo, int>? _cCopy;
                private LiveStream<Todo, int>? _d;
                private LiveStream<Todo, int>? _dCopy;
                private LiveStream<Todo, int>? _e;
                private LiveStream<Todo, int>? _eCopy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? HoldD => _d;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _a = Todos.Where(t => t.ProjectId == ProjectId);
                    _b = Todos.Where(t => t.ProjectId == ProjectId);
                    _c = Todos.Where(t => t.ProjectId == ProjectId);
                    _d = Todos.Where(t => t.ProjectId == ProjectId);
                    _e = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);

                    void Snap(out LiveStream<Todo, int>? local) { local = _a; }
                    Snap(out var alias);
                    _a = alias;
                    _aCopy = _a;

                    var (deconAlias, _) = (_b, 0);
                    _b = deconAlias;
                    _bCopy = _b;

                    if (_c is not LiveStream<Todo, int> patternAlias)
                        throw new InvalidOperationException();
                    _c = patternAlias;
                    _cCopy = _c;

                    _d = HoldD;
                    _dCopy = _d;

                    LiveStream<Todo, int>? ReadE() => _e;
                    _e = ReadE();
                    _eCopy = _e;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _aCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _bCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _cCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _dCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _eCopy!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task WhetherAWriteCarriesTheStaleStream_DependsOnTheValueAtThatWrite()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _hold;
                private LiveStream<Todo, int>? _copy;
                private LiveStream<Todo, int>? _other;
                private LiveStream<Todo, int>? _snap;
                private LiveStream<Todo, int>? _otherCopy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private void Snapshot() => _snap = _other;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    _other = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    _hold = _src;
                    _hold = Todos.Where(t => t.Done);
                    _src = _hold;
                    _copy = _src;
                    _snap = Todos.Where(t => t.Done);
                    _other = _snap;
                    _otherCopy = _other;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _otherCopy!, dependencies: ProjectId);
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    [Fact]
    public async Task AnOverwrite_DropsTheStaleWrite_WhateverItsValueHolds()
    {
        // Values are not tracked (Scope notes): `_a = _aHold` overwrites `_a`, even after `Snapshot()`.
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _a;
                private LiveStream<Todo, int>? _aHold;
                private LiveStream<Todo, int>? _aCopy;
                private LiveStream<Todo, int>? _b;
                private LiveStream<Todo, int>? _bCopy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private void Snapshot() => _aHold = _a;
                private void Snap(out LiveStream<Todo, int>? local) => local = _b;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _a = Todos.Where(t => t.ProjectId == ProjectId);
                    _b = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    _aHold = Todos.Where(t => t.Done);
                    Snapshot();
                    _a = _aHold;
                    _aCopy = _a;
                    var bHold = Todos.Where(t => t.Done);
                    Snap(out bHold);
                    _b = bHold;
                    _bCopy = _b;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _aCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _bCopy!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task AWriteInANestedStatement_DropsTheStaleWrite()
    {
        // Any write that may run before the read counts, so the try-with-catch `_g` is silent too.
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private readonly object _gate = new();
                private readonly IDisposable _res = new System.IO.MemoryStream();
                private LiveStream<Todo, int>? _a, _b, _c, _d, _e, _f, _g;
                private LiveStream<Todo, int>? _aCopy, _bCopy, _cCopy, _dCopy, _eCopy, _fCopy, _gCopy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _a = Todos.Where(t => t.ProjectId == ProjectId);
                    _b = Todos.Where(t => t.ProjectId == ProjectId);
                    _c = Todos.Where(t => t.ProjectId == ProjectId);
                    _d = Todos.Where(t => t.ProjectId == ProjectId);
                    _e = Todos.Where(t => t.ProjectId == ProjectId);
                    _f = Todos.Where(t => t.ProjectId == ProjectId);
                    _g = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    lock (_gate)
                        _a = Todos.Where(t => t.Done);
                    _aCopy = _a;
                    checked
                    {
                        _b = Todos.Where(t => t.Done);
                    }
                    _bCopy = _b;
                    using (_res)
                        _c = Todos.Where(t => t.Done);
                    _cCopy = _c;
                    unsafe
                    {
                        _d = Todos.Where(t => t.Done);
                    }
                    _dCopy = _d;
                    try { } finally { _e = Todos.Where(t => t.Done); }
                    _eCopy = _e;
                    try { _f = Todos.Where(t => t.Done); } finally { }
                    _fCopy = _f;
                    try { _g = Todos.Where(t => t.Done); } catch (InvalidOperationException) { }
                    _gCopy = _g;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _aCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _bCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _cCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _dCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _eCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _fCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _gCopy!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source, allowUnsafe: true);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task AConstructorWriteThroughAHelper_IsKilledByASetParametersWriteThroughAHelper()
    {
        const string ctorHelper = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public C() => Init();
                private void Init() => _src = Todos.Where(t => t.ProjectId == ProjectId);

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _src = Todos.Where(t => t.Done);
                    _copy = _src;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """;
        Assert.Empty(await GetAnalyzerDiagnosticsAsync(ctorHelper));

        const string applyHelper = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public C()
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                }

                private void Apply()
                {
                    _src = Todos.Where(t => t.Done);
                    _copy = _src;
                }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    Apply();
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """;
        Assert.Empty(await GetAnalyzerDiagnosticsAsync(applyHelper));
    }

    [Fact]
    public async Task AForHeaderElement_DoesNotStopTheBodyBeingTakenToRun()
    {
        // Iteration counts are not tracked (Scope notes).
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _touch;
                private LiveStream<Todo, int>? _byRef;
                private LiveStream<Todo, int>? _captured;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                static void Touch() {}
                static void Bump(ref int x) => x = 5;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    int i;
                    for (i = 0, Touch(); i < 1; i++)
                        _touch = Todos.Where(t => t.ProjectId == ProjectId);
                    int j;
                    for (j = 0, Bump(ref j); j < 1; j++)
                        _byRef = Todos.Where(t => t.ProjectId == ProjectId);
                    int k;
                    void SetK() => k = 5;
                    for (k = 0, SetK(); k < 1; k++)
                        _captured = Todos.Where(t => t.ProjectId == ProjectId);
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _touch!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _byRef!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _captured!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Empty(diagnostics);
    }

    // Cursor review 6289611015, finding 2. An indexer's value is not tracked: `_src = this[0]` is an overwrite of unknown
    // value, so the pre-apply stream it returns here goes unreported. Likewise a method result: what a called method reads
    // is unknown, since it may run after any write in its caller. Both deliberately silent (Scope notes).
    [Fact]
    public async Task AnIndexerOrMethodResult_IsUnknown_SoItIsSilent()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? _viaMethod;
                private LiveStream<Todo, int>? _methodCopy;

                private LiveStream<Todo, int>? this[int i] => _src;
                private LiveStream<Todo, int>? ViaMethod() => _viaMethod;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    _viaMethod = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    _src = this[0];
                    _copy = _src;
                    _methodCopy = ViaMethod();
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _methodCopy!, dependencies: ProjectId);
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    // Finding 3. A write in any form overwrites the stale stream: an out argument, a deconstruction, a write through a
    // ref local, and a write through a ref-returning property.
    [Fact]
    public async Task AWriteInAnyForm_DropsTheStaleWrite()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _viaOut, _viaDeconstruction, _viaRefLocal, _viaRefProperty;
                private LiveStream<Todo, int>? _outCopy, _deconstructionCopy, _refLocalCopy, _refPropertyCopy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private void Snap(out LiveStream<Todo, int>? stream) => stream = Todos.Where(t => t.Done);
                private ref LiveStream<Todo, int>? Slot => ref _viaRefProperty;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _viaOut = Todos.Where(t => t.ProjectId == ProjectId);
                    _viaDeconstruction = Todos.Where(t => t.ProjectId == ProjectId);
                    _viaRefLocal = Todos.Where(t => t.ProjectId == ProjectId);
                    _viaRefProperty = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    Snap(out _viaOut);
                    _outCopy = _viaOut;
                    (_viaDeconstruction, _) = (Todos.Where(t => t.Done), 0);
                    _deconstructionCopy = _viaDeconstruction;
                    ref var slot = ref _viaRefLocal;
                    slot = Todos.Where(t => t.Done);
                    _refLocalCopy = _viaRefLocal;
                    Slot = Todos.Where(t => t.Done);
                    _refPropertyCopy = _viaRefProperty;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _outCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _deconstructionCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _refLocalCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _refPropertyCopy!, dependencies: ProjectId);
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    // Finding 4. A property is overwritten like a field, and a getter over a field is followed to that field; neither
    // keeps the stale stream alive because something elsewhere once stored it there.
    [Fact]
    public async Task APropertyCarrier_IsOverwrittenLikeAField()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _hold;
                private LiveStream<Todo, int>? _copy;
                private LiveStream<Todo, int>? _otherCopy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private LiveStream<Todo, int>? Other { get; set; }
                private LiveStream<Todo, int>? HoldProp { get; set; }
                private LiveStream<Todo, int>? Hold => _hold;
                private void SnapshotProp() => HoldProp = Other;
                private void Snapshot() => _hold = _src;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    Other = Todos.Where(t => t.ProjectId == ProjectId);
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    HoldProp = Todos.Where(t => t.Done);
                    Other = HoldProp;
                    _otherCopy = Other;
                    _hold = Todos.Where(t => t.Done);
                    _src = Hold;
                    _copy = _src;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _otherCopy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    // Finding 5. A call or an object creation between the fresh write and the read does not bring the stale write back.
    [Fact]
    public async Task ACallBetweenTheWriteAndTheRead_DoesNotRestoreTheStaleWrite()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src, _hold, _copy;
                private LiveStream<Todo, int>? _src2, _hold2, _copy2;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private void Snapshot() => _hold = _src;
                private void Snapshot2() => _hold2 = _src2;

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    _src2 = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    _hold = Todos.Where(t => t.Done);
                    _ = _hold?.ToString();
                    _src = _hold;
                    _copy = _src;
                    _hold2 = Todos.Where(t => t.Done);
                    _ = new object();
                    _src2 = _hold2;
                    _copy2 = _src2;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _copy2!, dependencies: ProjectId);
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    // Finding 6. A helper's stale write is overwritten by a later write in SetParametersAsync, whether the helper is
    // synchronous and called from SetParametersAsync, or async and started by the constructor.
    [Fact]
    public async Task AHelpersStaleWrite_IsOverwrittenByALaterWrite()
    {
        const string syncHelper = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private void Init() => _src = Todos.Where(t => t.ProjectId == ProjectId);

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    Init();
                    _src = Todos.Where(t => t.Done);
                    _copy = _src;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """;
        Assert.Empty(await GetAnalyzerDiagnosticsAsync(syncHelper));

        const string asyncCtorHelper = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public C() => _ = Init();

                private async Task Init()
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    await Task.CompletedTask;
                }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    _src = Todos.Where(t => t.Done);
                    _copy = _src;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """;
        Assert.Empty(await GetAnalyzerDiagnosticsAsync(asyncCtorHelper));
    }

    // Finding 7. A goto in a nested local function does not affect the method, and a goto case after the copy does not
    // sit between the write and the read: the fresh write still overwrites the stale one. A goto or label in the method's
    // own body bails the analysis to silence as a whole (Scope notes).
    [Theory]
    [InlineData("void Helper() { goto done; done:; }", "")]
    [InlineData("", "switch (ProjectId) { case 0: goto case 1; case 1: break; }")]
    [InlineData("void Helper() { goto done; done:; }", "switch (ProjectId) { case 0: goto case 1; case 1: break; }")]
    public async Task AGotoInANestedFunction_OrInTheMethod_IsSilent(string before, string after)
    {
        var source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    BEFORE
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    _src = Todos.Where(t => t.Done);
                    _copy = _src;
                    AFTER
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """.Replace("BEFORE", before, StringComparison.Ordinal).Replace("AFTER", after, StringComparison.Ordinal);

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    // Finding 8. A local function that only reads the loop variable does not stop the body being taken to run (and no
    // loop is ever taken to run zero times: Scope notes).
    [Fact]
    public async Task AForHeaderCall_WithALocalFunctionReadingTheVariable_RunsTheBody()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _touch;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                static void Touch() {}

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    parameters.SetParameterProperties(this);
                    int i;
                    void Log() => _ = i;
                    for (i = 0, Touch(); i < 1; i++)
                        _touch = Todos.Where(t => t.ProjectId == ProjectId);
                    Log();
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _touch!, dependencies: ProjectId);
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    // Finding 9. Every path through a try with a catch stores the fresh stream when both arms write it.
    [Fact]
    public async Task WritesOnTheTryAndCatchArms_DropTheStaleWrite()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    try { _src = Todos.Where(t => t.Done); }
                    catch (InvalidOperationException) { _src = Todos.Where(t => t.Done); }
                    _copy = _src;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    // A member that may not hold what was last stored in it is unknown: a property with computed accessors (its backing
    // field is overwritten here), and a component parameter (applying the parameters overwrites it). Silent.
    [Fact]
    public async Task AComputedPropertyOrAParameter_IsUnknown_SoItIsSilent()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _backing;
                private LiveStream<Todo, int>? _copy;
                private LiveStream<Todo, int>? _sourceCopy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }
                [Parameter] public LiveStream<Todo, int>? Source { get; set; }

                private LiveStream<Todo, int>? Computed { get => _backing; set => _backing = value; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    Computed = Todos.Where(t => t.ProjectId == ProjectId);
                    Source = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    _backing = Todos.Where(t => t.Done);
                    _copy = Computed;
                    _sourceCopy = Source;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _sourceCopy!, dependencies: ProjectId);
                }
            }
            """;

        Assert.Empty(await GetAnalyzerDiagnosticsAsync(source));
    }

    // Cursor review 6307157578, finding 1. An await in a nested function that has not run before the read does not
    // count as a write; one in the method's own body before the read still does (silent).
    [Fact]
    public async Task AnAwaitInANestedFunctionNotYetRun_IsNotAWrite()
    {
        const string template = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override async Task SetParametersAsync(ParameterView parameters)
                {
                    async Task Later()
                    {
                        await Task.Yield();
                    }

                    Func<Task> lambda = async () => await Task.Yield();
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    BEFORE_READ
                    _copy = _src;
                    await Later();
                    await lambda();
                    await base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """;

        var notRun = template.Replace("BEFORE_READ", "", StringComparison.Ordinal);
        Assert.Equal(["_copy"], (await GetAnalyzerDiagnosticsAsync(notRun)).Select(d => GetHighlightedText(notRun, d)).ToArray());

        var ownBody = template.Replace("BEFORE_READ", "await Task.Yield();", StringComparison.Ordinal);
        Assert.Empty(await GetAnalyzerDiagnosticsAsync(ownBody));

        var invokedBefore = template.Replace("BEFORE_READ", "_ = Later();", StringComparison.Ordinal);
        Assert.Empty(await GetAnalyzerDiagnosticsAsync(invokedBefore));

        // Cursor review 6307401794, finding 3: a method group does not run the method.
        var methodGroup = template.Replace("BEFORE_READ", "Func<Task> pending = Later;", StringComparison.Ordinal);
        Assert.Equal(["_copy"], (await GetAnalyzerDiagnosticsAsync(methodGroup)).Select(d => GetHighlightedText(methodGroup, d)).ToArray());

        // Cursor review 6307611831, finding 2: referring to a method first does not stop a later call from entering it.
        var memberTemplate = template
            .Replace(
                "public override async Task SetParametersAsync",
                "private async Task Deferred() { await Task.Yield(); }\n    private async Task Child() { await Task.Yield(); }\n    private async Task Parent() { await Child(); }\n\n    public override async Task SetParametersAsync",
                StringComparison.Ordinal);
        var memberGroup = memberTemplate.Replace("BEFORE_READ", "Func<Task> pending = Deferred;", StringComparison.Ordinal);
        Assert.Equal(["_copy"], (await GetAnalyzerDiagnosticsAsync(memberGroup)).Select(d => GetHighlightedText(memberGroup, d)).ToArray());
        var memberGroupThenCall = memberTemplate.Replace("BEFORE_READ", "Func<Task> pending = Deferred; _ = Deferred();", StringComparison.Ordinal);
        Assert.Empty(await GetAnalyzerDiagnosticsAsync(memberGroupThenCall));

        // Cursor review 6308350458, finding 4: nothing inside a body only referenced runs, its calls included.
        var nestedGroup = memberTemplate.Replace("BEFORE_READ", "Func<Task> pending = Parent;", StringComparison.Ordinal);
        Assert.Equal(["_copy"], (await GetAnalyzerDiagnosticsAsync(nestedGroup)).Select(d => GetHighlightedText(nestedGroup, d)).ToArray());
        var nestedCall = memberTemplate.Replace("BEFORE_READ", "_ = Parent();", StringComparison.Ordinal);
        Assert.Empty(await GetAnalyzerDiagnosticsAsync(nestedCall));
    }

    // Cursor review 6307157578, finding 2. Reading a ref-returning property or method by value stores nothing; taking its
    // ref and writing through it (or assigning through it) still counts (silent).
    [Theory]
    [InlineData("var fromProperty = Slot;", true)]
    [InlineData("var fromMethod = Get();", true)]
    [InlineData("ref var slot = ref Slot; slot = Todos.Where(t => t.Done);", false)]
    [InlineData("ref var slot = ref Get(); slot = Todos.Where(t => t.Done);", false)]
    [InlineData("Slot = Todos.Where(t => t.Done);", false)]
    [InlineData("Get() = Todos.Where(t => t.Done);", false)]
    [InlineData("Snap(ref Slot);", false)]
    // Cursor review 6307401794, finding 1: a taken ref is a write of `_src` only when its storage is `_src`, and a write
    // through it keeps the direct-write exceptions.
    [InlineData("Counter++;", true)]
    [InlineData("Other = Todos.Where(t => t.Done);", true)]
    [InlineData("ref var slot = ref Other; slot = Todos.Where(t => t.Done);", true)]
    [InlineData("Snap(ref Other);", true)]
    [InlineData("Slot = _src;", true)]
    [InlineData("Slot = _src.Where(t => t.Done);", true)]
    [InlineData("(ProjectId > 0 ? ref Slot : ref Other) = Todos.Where(t => t.Done);", false)]
    // Finding 2: a ref only selected for return is not a write, however it is nested, and an uncalled local function's
    // body does not run.
    [InlineData("var fromConditional = Cond();", true)]
    [InlineData("ref var slot = ref Cond(); slot = Todos.Where(t => t.Done);", false)]
    [InlineData("ref LiveStream<Todo, int>? LocalCond() => ref (true ? ref _src : ref _src);", true)]
    // Cursor review 6307611831, finding 1: a stored value that resolves to `_src` (through a ref return, a conditional, a
    // query over it, or a deconstruction) builds on the stale stream, wherever it is stored.
    [InlineData("Slot = Get();", true)]
    [InlineData("Slot = Slot;", true)]
    [InlineData("Slot = Slot.Where(t => t.Done);", true)]
    [InlineData("Slot = Get().Where(t => t.Done);", true)]
    [InlineData("_src = Get();", true)]
    [InlineData("_src = Slot;", true)]
    [InlineData("_src = Cond();", true)]
    [InlineData("Get() = Get();", true)]
    [InlineData("Get() = Slot;", true)]
    [InlineData("(Slot, _n) = (_src, 1);", true)]
    [InlineData("(_src, _n) = (_src, 1);", true)]
    [InlineData("_src = Other;", false)]
    [InlineData("_src = ProjectId > 0 ? _src : Other;", false)]
    [InlineData("(_src, _n) = (Todos.Where(t => t.Done), 1);", false)]
    [InlineData("(_n, _src) = (1, Other);", false)]
    // Finding 3: only the accessor an operation runs is entered.
    [InlineData("_ = SetterWritesSrc;", true)]
    [InlineData("SetterWritesSrc = Todos.Where(t => t.Done);", false)]
    [InlineData("GetterWritesSrc = Todos.Where(t => t.Done);", true)]
    [InlineData("_ = GetterWritesSrc;", false)]
    [InlineData("GetterWritesSrc ??= Todos.Where(t => t.Done);", false)]
    [InlineData("Evt += static () => { };", true)]
    [InlineData("Evt -= static () => { };", false)]
    // Cursor review 6308350458, finding 1: deconstructing a tuple runs no code of this compilation.
    [InlineData("(_n, _m) = (1, 2);", true)]
    [InlineData("(Slot, _n) = (Get(), 1);", true)]
    [InlineData("(_other, _n) = (Todos.Where(t => t.Done), 1);", true)]
    [InlineData("(Slot, _n) = (Other, 1);", false)]
    // Finding 2: a ref-returning member resolved once can be resolved again on another branch; a cycle stays unknown.
    [InlineData("_src = ProjectId > 0 ? Slot : Slot;", true)]
    [InlineData("_src = ProjectId > 0 ? Get() : Get();", true)]
    [InlineData("_src = ProjectId > 0 ? ViaSlot() : Slot;", true)]
    [InlineData("_src = ProjectId switch { 0 => Get(), _ => Get() };", true)]
    [InlineData("_src = TwoReturns();", true)]
    [InlineData("_src = ProjectId > 0 ? Get() : Other;", false)]
    [InlineData("_src = Recur();", false)]
    // Finding 3: the receiver is this instance however it is written, and a reference conversion keeps the value.
    [InlineData("_src = (this)._src;", true)]
    [InlineData("Slot = (this).Slot;", true)]
    [InlineData("_src = (this).Get();", true)]
    [InlineData("_src = this.Get();", true)]
    [InlineData("_src = (LiveStream<Todo, int>?)_src;", true)]
    [InlineData("_src = new C()._src;", false)]
    // Cursor review 6308701656, finding 1: a partial member's body is its implementation part.
    [InlineData("Mutate();", false)]
    [InlineData("_src = Part();", true)]
    [InlineData("Part() = Todos.Where(t => t.Done);", false)]
    [InlineData("PartialSrc = Todos.Where(t => t.Done);", false)]
    [InlineData("_src = PartialSrc;", false)]
    // Finding 2: a receiver is this instance when every arm of it is.
    [InlineData("_src = (ProjectId > 0 ? this : this)._src;", true)]
    [InlineData("_src = (ProjectId > 0 ? this : this).Get();", true)]
    [InlineData("_src = (ProjectId switch { 0 => this, _ => this })._src;", true)]
    [InlineData("(Slot, _n) = ((ProjectId > 0 ? this : this).Get(), 1);", true)]
    [InlineData("_src = (ProjectId > 0 ? this : new C())._src;", false)]
    // Finding 3: `??` and `??=` store the member when every side of them is the member.
    [InlineData("_src ??= _src;", true)]
    [InlineData("_src = _src ?? _src;", true)]
    [InlineData("Slot ??= Get();", true)]
    [InlineData("_src ??= Other;", false)]
    [InlineData("_src = _src ?? Other;", false)]
    // Other value-keeping operations: `?.` queries, queries under a conditional, an assignment's value, an `as`
    // conversion. A by-value result (a getter or method returning the member) is not seen stored, so it stays silent,
    // like a fresh result (Scope notes).
    [InlineData("_src = _src?.Where(t => t.Done);", true)]
    [InlineData("_src = ProjectId > 0 ? _src.Where(t => t.Done) : _src;", true)]
    [InlineData("_src = (_other = _src);", true)]
    [InlineData("_src = Current();", false)]
    [InlineData("_src = CurrentProp;", false)]
    [InlineData("_src = (object?)_src as LiveStream<Todo, int>;", true)]
    [InlineData("_src = Fresh();", false)]
    [InlineData("_src = (_src ??= Other);", false)]
    public async Task ARefReturnReadByValue_IsNotAWrite_ButTakingItsRefIs(string beforeRead, bool reports)
    {
        var source = CommonPreamble + """

            public sealed partial class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _src;
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                private partial void Mutate();
                private partial void Mutate() => _src = Todos.Where(t => t.Done);
                private partial ref LiveStream<Todo, int>? Part();
                private partial ref LiveStream<Todo, int>? Part() => ref _src;
                private partial LiveStream<Todo, int>? PartialSrc { get; set; }
                private partial LiveStream<Todo, int>? PartialSrc { get => _src; set => _src = value; }
                private LiveStream<Todo, int>? Current() => _src;
                private LiveStream<Todo, int>? CurrentProp => _src;
                private LiveStream<Todo, int>? Fresh() => Todos.Where(t => t.Done);

                private int _count;
                private LiveStream<Todo, int>? _other;

                private ref LiveStream<Todo, int>? Slot => ref _src;
                private ref LiveStream<Todo, int>? Get() => ref _src;
                private ref int Counter => ref _count;
                private ref LiveStream<Todo, int>? Other => ref _other;
                private ref LiveStream<Todo, int>? Cond() => ref (ProjectId > 0 ? ref _src : ref _src);
                private void Snap(ref LiveStream<Todo, int>? stream) => stream = Todos.Where(t => t.Done);

                private int _n, _m;
                private ref LiveStream<Todo, int>? ViaSlot() => ref Slot;
                private ref LiveStream<Todo, int>? Recur() => ref Recur();
                private ref LiveStream<Todo, int>? TwoReturns()
                {
                    if (ProjectId > 0) return ref Slot;
                    return ref Slot;
                }
                private LiveStream<Todo, int>? SetterWritesSrc { get => _other; set => _src = value; }
                private LiveStream<Todo, int>? GetterWritesSrc
                {
                    get { _src = Todos.Where(t => t.Done); return _src; }
                    set { }
                }
                private event Action? Evt { add { } remove { _src = Todos.Where(t => t.Done); } }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    BEFORE_READ
                    _copy = _src;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """.Replace("BEFORE_READ", beforeRead, StringComparison.Ordinal);

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(reports ? ["_copy"] : Array.Empty<string>(), diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    // Cursor review 6308350458, finding 3: `base` is this instance too, so storing the member back through it keeps the
    // stale stream; a fresh value stored through it replaces it.
    [Theory]
    [InlineData("_src = base._src;", true)]
    [InlineData("_src = base.Get();", true)]
    [InlineData("base.Get() = _src;", true)]
    [InlineData("base.Get() = Todos.Where(t => t.Done);", false)]
    public async Task AWriteThroughBase_ResolvesToThisInstance(string beforeRead, bool reports)
    {
        var source = CommonPreamble + """

            public abstract class Holder : LiveComponentBase
            {
                protected LiveStream<Todo, int>? _src;
                protected ref LiveStream<Todo, int>? Get() => ref _src;
            }

            public sealed class C : Holder
            {
                private LiveStream<Todo, int>? _copy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    BEFORE_READ
                    _copy = _src;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                }
            }
            """.Replace("BEFORE_READ", beforeRead, StringComparison.Ordinal);

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(reports ? ["_copy"] : Array.Empty<string>(), diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    // The stale write still reports when nothing may overwrite it before the read, directly or through a copy, and when
    // the only later write builds on the stale stream itself.
    [Fact]
    public async Task AStaleWriteNothingOverwrites_StillReports()
    {
        const string source = CommonPreamble + """

            public sealed class C : LiveComponentBase
            {
                private LiveStream<Todo, int>? _direct, _src, _copy, _chained, _chainedCopy;
                [Inject] public ILiveTable<Todo, int> Todos { get; set; } = default!;
                [Parameter] public int ProjectId { get; set; }

                public override Task SetParametersAsync(ParameterView parameters)
                {
                    _direct = Todos.Where(t => t.ProjectId == ProjectId);
                    _src = Todos.Where(t => t.ProjectId == ProjectId);
                    _chained = Todos.Where(t => t.ProjectId == ProjectId);
                    parameters.SetParameterProperties(this);
                    _copy = _src;
                    _chained = _chained.Where(t => t.Done);
                    _chainedCopy = _chained;
                    return base.SetParametersAsync(ParameterView.Empty);
                }

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    _ = UseLiveQuery(() => _direct!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _copy!, dependencies: ProjectId);
                    _ = UseLiveQuery(() => _chainedCopy!, dependencies: ProjectId);
                }
            }
            """;

        var diagnostics = await GetAnalyzerDiagnosticsAsync(source);
        Assert.Equal(["_direct", "_copy", "_chainedCopy"], diagnostics.Select(d => GetHighlightedText(source, d)).ToArray());
    }

    private static async Task<ImmutableArray<Diagnostic>> GetAnalyzerDiagnosticsAsync(
        string source,
        string filePath = "/src/TestComponent.cs",
        bool allowUnsafe = false)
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
                nullableContextOptions: NullableContextOptions.Enable,
                allowUnsafe: allowUnsafe));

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

    private static ImmutableArray<MetadataReference> BuildMetadataReferences()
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
