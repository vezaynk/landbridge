using System.Linq.Expressions;
using System.Text.Json.Serialization;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed partial class SubsetTranslationTests
{
    public sealed record TaskRow(
        int Id,
        [property: JsonPropertyName("task_title")] string Title,
        bool Done = false,
        int ProjectId = 0,
        int? Score = null,
        string? Category = null);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
    [JsonSerializable(typeof(TaskRow))]
    private sealed partial class TaskRowJsonContext : JsonSerializerContext;

    private static LiveColumnResolver<TaskRow> CreateResolver(Action<LiveTableBuilder<TaskRow, int>>? configure = null)
    {
        var services = new ServiceCollection();
        var source = new InMemoryLiveSource<TaskRow, int>(r => r.Id);
        services.AddLiveSet().AddTable<TaskRow, int>(r => r.Id, t =>
        {
            t.InMemory(source).OnDemand();
            configure?.Invoke(t);
        });
        using var sp = services.BuildServiceProvider();
        var opts = sp.GetRequiredService<LiveTableOptions<TaskRow, int>>();
        return opts.GetColumnResolver(null);
    }

    private static LiveWhereNode? Translate(
        Expression<Func<TaskRow, bool>> predicate,
        LiveColumnResolver<TaskRow>? resolver = null,
        LiveSubsetOptions? options = null)
    {
        var prepared = PreparedPredicate<TaskRow>.From(predicate);
        var values = prepared.CaptureInitialSnapshot();
        return prepared.Bind(values, resolver ?? CreateResolver(), options).Where;
    }

    [Fact]
    public void ColumnResolution_RespectsExplicitMapping_JsonPropertyName_AndNamingPolicy()
    {
        // Default: [JsonPropertyName("task_title")] wins for Title (reference type -> ColumnCanBeNull: true); ProjectId is int -> ColumnCanBeNull: false.
        var defaultResolver = CreateResolver();
        Assert.Equal(
            new LiveWhereComparison("task_title", LiveComparisonOperator.Equal, "ship", ColumnCanBeNull: true),
            Translate(r => r.Title == "ship", defaultResolver));
        Assert.Equal(
            new LiveWhereComparison("ProjectId", LiveComparisonOperator.Equal, 7, ColumnCanBeNull: false),
            Translate(r => r.ProjectId == 7, defaultResolver));

        // With SnakeCaseLower JsonTypeInfo + explicit .Column override:
        var contractResolver = CreateResolver(t => t
            .JsonContract(TaskRowJsonContext.Default.TaskRow)
            .Column(r => r.Score, "custom_score"));
        Assert.Equal(
            new LiveWhereComparison("task_title", LiveComparisonOperator.Equal, "ship", ColumnCanBeNull: true),
            Translate(r => r.Title == "ship", contractResolver));
        Assert.Equal(
            new LiveWhereComparison("project_id", LiveComparisonOperator.Equal, 7, ColumnCanBeNull: false),
            Translate(r => r.ProjectId == 7, contractResolver));
        Assert.Equal(
            new LiveWhereComparison("custom_score", LiveComparisonOperator.GreaterThanOrEqual, 10, ColumnCanBeNull: true),
            Translate(r => r.Score >= 10, contractResolver));
    }

    [Fact]
    public void Comparisons_HandleAllOperators_FlippedOperands_AndBooleanShorthands()
    {
        var resolver = CreateResolver(t => t.JsonContract(TaskRowJsonContext.Default.TaskRow));

        Assert.Equal(new LiveWhereComparison("id", LiveComparisonOperator.Equal, 5, ColumnCanBeNull: false), Translate(r => r.Id == 5, resolver));
        Assert.Equal(new LiveWhereComparison("id", LiveComparisonOperator.Equal, 5, ColumnCanBeNull: false), Translate(r => 5 == r.Id, resolver));
        Assert.Equal(new LiveWhereComparison("id", LiveComparisonOperator.NotEqual, 5, ColumnCanBeNull: false), Translate(r => r.Id != 5, resolver));
        Assert.Equal(new LiveWhereComparison("id", LiveComparisonOperator.GreaterThan, 5, ColumnCanBeNull: false), Translate(r => 5 < r.Id, resolver));
        Assert.Equal(new LiveWhereComparison("id", LiveComparisonOperator.GreaterThanOrEqual, 5, ColumnCanBeNull: false), Translate(r => 5 <= r.Id, resolver));
        Assert.Equal(new LiveWhereComparison("id", LiveComparisonOperator.LessThan, 5, ColumnCanBeNull: false), Translate(r => 5 > r.Id, resolver));
        Assert.Equal(new LiveWhereComparison("id", LiveComparisonOperator.LessThanOrEqual, 5, ColumnCanBeNull: false), Translate(r => 5 >= r.Id, resolver));

        Assert.Equal(new LiveWhereComparison("done", LiveComparisonOperator.Equal, true, ColumnCanBeNull: false), Translate(r => r.Done, resolver));
        Assert.Equal(new LiveWhereComparison("done", LiveComparisonOperator.Equal, false, ColumnCanBeNull: false), Translate(r => !r.Done, resolver));
    }

    [Fact]
    public void NullChecks_NullableHasValue_AndDynamicNullParameters_ProduceIsNullNodes()
    {
        var resolver = CreateResolver(t => t.JsonContract(TaskRowJsonContext.Default.TaskRow));

        Assert.Equal(LiveWhereNode.IsNull("category"), Translate(r => r.Category == null, resolver));
        Assert.Equal(LiveWhereNode.IsNotNull("category"), Translate(r => r.Category != null, resolver));
        Assert.Equal(LiveWhereNode.IsNotNull("score"), Translate(r => r.Score.HasValue, resolver));
        Assert.Equal(LiveWhereNode.IsNull("score"), Translate(r => !r.Score.HasValue, resolver));
        Assert.Equal(
            new LiveWhereComparison("score", LiveComparisonOperator.Equal, 42, ColumnCanBeNull: true),
            Translate(r => r.Score!.Value == 42, resolver));

        using var dynamicCat = new ReactiveVar<string?>(null);
        Assert.Equal(LiveWhereNode.IsNull("category"), Translate(r => r.Category == dynamicCat.Value, resolver));
        Assert.Equal(LiveWhereNode.IsNotNull("category"), Translate(r => r.Category != dynamicCat.Value, resolver));

        dynamicCat.Value = "ops";
        Assert.Equal(
            new LiveWhereComparison("category", LiveComparisonOperator.Equal, "ops", ColumnCanBeNull: true),
            Translate(r => r.Category == dynamicCat.Value, resolver));
    }

    [Fact]
    public void StringOperations_RecordExactStringComparisonSemantics_AndNullOrEmpty()
    {
        var resolver = CreateResolver(t => t.JsonContract(TaskRowJsonContext.Default.TaskRow));

        // 1-arg string.StartsWith(string) in .NET uses CurrentCulture; 1-arg string.Contains(string) uses Ordinal.
        Assert.Equal(
            new LiveWhereString("task_title", LiveStringOperator.StartsWith, "pre", StringComparison.CurrentCulture),
            Translate(r => r.Title.StartsWith("pre"), resolver));
        // Negated instance string call pushes NOT <match> (without IS NULL OR) so SQL NULLs stay out of the snapshot and don't throw NRE in C#.
        Assert.Equal(
            LiveWhereNode.Not(new LiveWhereString("category", LiveStringOperator.StartsWith, "pre", StringComparison.Ordinal)),
            Translate(r => !r.Category!.StartsWith("pre", StringComparison.Ordinal), resolver));
        // Instance `.Equals((string?)null)` broadens conservatively (null) rather than folding to false and hiding null-receiver NRE.
        Assert.Null(Translate(r => r.Category!.Equals(null), resolver));
        // Static `!string.Equals(r.Category, "x", OrdinalIgnoreCase)` DOES return true for null in C#, so it includes IS NULL OR NOT.
        Assert.Equal(
            LiveWhereNode.Or(
                LiveWhereNode.IsNull("category"),
                LiveWhereNode.Not(new LiveWhereString("category", LiveStringOperator.Equals, "x", StringComparison.OrdinalIgnoreCase))),
            Translate(r => !string.Equals(r.Category, "x", StringComparison.OrdinalIgnoreCase), resolver));
        Assert.Equal(
            new LiveWhereString("task_title", LiveStringOperator.StartsWith, "pre", StringComparison.Ordinal),
            Translate(r => r.Title.StartsWith("pre", StringComparison.Ordinal), resolver));
        Assert.Equal(
            new LiveWhereString("task_title", LiveStringOperator.Contains, "mid", StringComparison.Ordinal),
            Translate(r => r.Title.Contains("mid"), resolver));
        Assert.Equal(
            new LiveWhereString("task_title", LiveStringOperator.Contains, "mid", StringComparison.OrdinalIgnoreCase),
            Translate(r => r.Title.Contains("mid", StringComparison.OrdinalIgnoreCase), resolver));
        Assert.Equal(
            new LiveWhereString("task_title", LiveStringOperator.EndsWith, "suf", StringComparison.Ordinal),
            Translate(r => r.Title.EndsWith("suf", StringComparison.Ordinal), resolver));
        Assert.Equal(
            new LiveWhereString("task_title", LiveStringOperator.Equals, "exact", StringComparison.OrdinalIgnoreCase),
            Translate(r => r.Title.Equals("exact", StringComparison.OrdinalIgnoreCase), resolver));

        // string.IsNullOrEmpty & !string.IsNullOrEmpty
        Assert.Equal(
            LiveWhereNode.Or(
                LiveWhereNode.IsNull("category"),
                LiveWhereNode.Compare("category", LiveComparisonOperator.Equal, string.Empty, columnCanBeNull: true)),
            Translate(r => string.IsNullOrEmpty(r.Category), resolver));

        Assert.Equal(
            LiveWhereNode.And(
                LiveWhereNode.IsNotNull("category"),
                LiveWhereNode.Compare("category", LiveComparisonOperator.NotEqual, string.Empty, columnCanBeNull: false)),
            Translate(r => !string.IsNullOrEmpty(r.Category), resolver));
    }

    [Fact]
    public void Contains_HandlesArraysReadOnlySpan_Lists_EmptySets_AndNullableItems()
    {
        var resolver = CreateResolver(t => t.JsonContract(TaskRowJsonContext.Default.TaskRow));

        int[] arrayIds = [1, 2, 3]; // C# 12+ binds array.Contains to MemoryExtensions.Contains(ReadOnlySpan<int>, int)
        var fromArray = Translate(r => arrayIds.Contains(r.Id), resolver);
        Assert.Equal(new LiveWhereIn("id", [1, 2, 3]), fromArray);

        var listIds = new List<int> { 1, 2, 3 };
        var fromList = Translate(r => listIds.Contains(r.Id), resolver);
        Assert.Equal(fromArray, fromList);
        Assert.Equal(fromArray!.GetHashCode(), fromList!.GetHashCode());

        int[] emptyIds = [];
        Assert.Equal(new LiveWhereConstant(false), Translate(r => emptyIds.Contains(r.Id), resolver));
        Assert.Null(Translate(r => !emptyIds.Contains(r.Id), resolver));

        var categoriesWithNull = new List<string?> { "bugs", null };
        Assert.Equal(
            LiveWhereNode.Or(
                LiveWhereNode.In("category", ["bugs"]),
                LiveWhereNode.IsNull("category")),
            Translate(r => categoriesWithNull.Contains(r.Category), resolver));
    }

    [Fact]
    public void ParameterOnlyGuard_FoldsDynamically_WithoutBroadeningWhenGuardIsFalse()
    {
        var resolver = CreateResolver(t => t.JsonContract(TaskRowJsonContext.Default.TaskRow));
        using var query = new ReactiveVar<string>("");

        var prepared = PreparedPredicate<TaskRow>.From(
            r => string.IsNullOrEmpty(query.Value) || r.Title.Contains(query.Value, StringComparison.OrdinalIgnoreCase));

        // Guard is true -> folds to unconditional (null Where)
        Assert.Null(prepared.Bind(prepared.CaptureInitialSnapshot(), resolver, options: null).Where);

        // Guard becomes false -> folds away the false branch, pushing down Contains("bug")!
        query.Value = "bug";
        Assert.Equal(
            new LiveWhereString("task_title", LiveStringOperator.Contains, "bug", StringComparison.OrdinalIgnoreCase),
            prepared.Bind(prepared.CaptureInitialSnapshot(), resolver, options: null).Where);
    }

    [Fact]
    public void ConservativeBroadening_NeverNarrows_ReportsDiagnostics_AndThrowsInStrictMode()
    {
        var resolver = CreateResolver(t => t.JsonContract(TaskRowJsonContext.Default.TaskRow));
        var reported = new List<LiveUntranslatedFragment>();
        var diagOptions = new LiveSubsetOptions { OnUntranslated = reported.Add };

        // 1. Inside &&: untranslatable conjunct is dropped, translatable conjunct is preserved.
        var andNode = Translate(r => r.ProjectId == 4 && CustomClientPredicate(r), resolver, diagOptions);
        Assert.Equal(new LiveWhereComparison("project_id", LiveComparisonOperator.Equal, 4, ColumnCanBeNull: false), andNode);
        Assert.Single(reported);

        // 2. Inside ||: untranslatable disjunct broadens entire || to unconditional (null).
        reported.Clear();
        var orNode = Translate(r => r.ProjectId == 4 || CustomClientPredicate(r), resolver, diagOptions);
        Assert.Null(orNode);
        Assert.Single(reported);

        // 3. De Morgan negation: !(A && Untranslated) == (!A || !Untranslated) -> MUST broaden to null, NEVER narrow to !A!
        reported.Clear();
        var negatedAnd = Translate(r => !(r.ProjectId == 4 && CustomClientPredicate(r)), resolver, diagOptions);
        Assert.Null(negatedAnd);
        Assert.Single(reported);

        // 4. Negated disjunction: !(A || Untranslated) == (!A && !Untranslated) -> narrows safely to !A (ProjectId != 4).
        reported.Clear();
        var negatedOr = Translate(r => !(r.ProjectId == 4 || CustomClientPredicate(r)), resolver, diagOptions);
        Assert.Equal(new LiveWhereComparison("project_id", LiveComparisonOperator.NotEqual, 4, ColumnCanBeNull: false), negatedOr);
        Assert.Single(reported);

        // 5. Strict mode throws LiveSubsetTranslationException.
        var strictOptions = new LiveSubsetOptions { Strict = true };
        var error = Assert.Throws<LiveSubsetTranslationException>(() =>
            Translate(r => r.ProjectId == 4 && CustomClientPredicate(r), resolver, strictOptions));
        Assert.Contains("table.Filter(...)", error.Message);
    }

    [Fact]
    public void FluentTableQuery_ComposesWhereOrderByLimitOffset_AndDropsLimitWhenPredicateWasBroadened()
    {
        var source = new InMemoryLiveSource<TaskRow, int>(r => r.Id);
        source.Default.Reset([
            new TaskRow(1, "alpha", ProjectId: 1),
            new TaskRow(2, "beta", ProjectId: 1),
            new TaskRow(3, "gamma", ProjectId: 1),
            new TaskRow(4, "delta", ProjectId: 2),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<TaskRow, int>(r => r.Id, t => t
            .InMemory(source)
            .JsonContract(TaskRowJsonContext.Default.TaskRow)
            .OnDemand());

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();

        // Full pushdown: Where + Where + OrderByDescending + Limit(2) + Offset(1)
        using var sub1 = table
            .Where(r => r.ProjectId == 1)
            .Where(r => !r.Done)
            .OrderByDescending(r => r.Id)
            .Limit(2)
            .Offset(1)
            .AsObservableCache();

        var pushed = Assert.Single(source.Default.ActiveSubsets);
        Assert.Equal(
            LiveWhereNode.And(
                new LiveWhereComparison("project_id", LiveComparisonOperator.Equal, 1, ColumnCanBeNull: false),
                new LiveWhereComparison("done", LiveComparisonOperator.Equal, false, ColumnCanBeNull: false)),
            pushed.Where);
        Assert.Equal([new LiveOrderClause("id", LiveSortDirection.Descending)], pushed.OrderBy);
        Assert.Equal(2, pushed.Limit);
        Assert.Equal(1, pushed.Offset);
        // ProjectId=1 ids descending: [3, 2, 1] -> Offset(1).Limit(2) -> [2, 1]
        Assert.Equal([1, 2], sub1.Items.Select(r => r.Id).Order());

        sub1.Dispose();
        Assert.Empty(source.Default.ActiveSubsets);

        // Broadened predicate + Limit(1): server Limit must be omitted from LiveSubset so client filter sees all ProjectId==1 rows,
        // while client-side slicing still enforces Limit(1) accurately!
        using var sub2 = table
            .Where(r => r.ProjectId == 1 && r.Title.Length == 4) // Title.Length is untranslated -> broadened on server
            .OrderBy(r => r.Id)
            .Limit(1)
            .AsObservableCache();

        var broadenedSubset = Assert.Single(source.Default.ActiveSubsets);
        Assert.Equal(new LiveWhereComparison("project_id", LiveComparisonOperator.Equal, 1, ColumnCanBeNull: false), broadenedSubset.Where);
        Assert.Null(broadenedSubset.Limit);
        Assert.Null(broadenedSubset.Offset);
        // Only "beta" (Id=2) has Title.Length == 4 among ProjectId == 1! If server had truncated to Limit=1 first, "alpha" (Id=1) would have hidden "beta"!
        Assert.Equal([2], sub2.Items.Select(r => r.Id));
        sub2.Dispose();

        // String OrderBy + Limit: string sorting depends on DB collation vs Comparer<string>.Default, so OrderBy/Limit stay client-side!
        using var sub3 = table
            .Where(r => r.ProjectId == 1)
            .OrderBy(r => r.Title)
            .Limit(2)
            .AsObservableCache();
        var stringOrderSubset = Assert.Single(source.Default.ActiveSubsets);
        Assert.Empty(stringOrderSubset.OrderBy);
        Assert.Null(stringOrderSubset.Limit);
        Assert.Equal(["alpha", "beta"], sub3.Items.Select(r => r.Title).Order());
    }

    [Fact]
    public void NegatedInstanceStringPredicate_OmitsNullRowsFromSnapshot_WithoutFaultingTable()
    {
        var source = new InMemoryLiveSource<TaskRow, int>(r => r.Id);
        source.Default.Reset([
            new TaskRow(1, "null-cat", Category: null),
            new TaskRow(2, "excluded", Category: "skip-me"),
            new TaskRow(3, "kept", Category: "keep-me"),
        ]);

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<TaskRow, int>(r => r.Id, t => t
            .InMemory(source)
            .JsonContract(TaskRowJsonContext.Default.TaskRow)
            .OnDemand());

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<TaskRow, int>>();

        using var cache = table
            .Where(r => !r.Category!.StartsWith("skip", StringComparison.Ordinal))
            .AsObservableCache();

        Assert.Null(table.Error);
        Assert.Equal([3], cache.Items.Select(r => r.Id));
    }

    [Fact]
    public void FloatingPointOrderBy_WithholdsOrderByAndLimitFromPushdown_SoNaNFirstPageMatchesEager()
    {
        FloatScoreRow[] seed =
        [
            new(2, "finite", Score: 1.0, FloatScore: 1.0f, NullableScore: 1.0),
            new(1, "nan", Score: double.NaN, FloatScore: float.NaN, NullableScore: double.NaN),
            new(3, "null-opt", Score: 2.0, FloatScore: 2.0f, NullableScore: null),
        ];

        var odSrc = new InMemoryLiveSource<FloatScoreRow, int>(r => r.Id);
        var eagerSrc = new InMemoryLiveSource<FloatScoreRow, int>(r => r.Id);
        odSrc.Default.Reset(seed);
        eagerSrc.Default.Reset(seed);

        var odServices = new ServiceCollection();
        odServices.AddLiveSet().AddTable<FloatScoreRow, int>(r => r.Id, t => t.InMemory(odSrc).OnDemand());
        var eagerServices = new ServiceCollection();
        eagerServices.AddLiveSet().AddTable<FloatScoreRow, int>(r => r.Id, t => t.InMemory(eagerSrc));

        using var odSp = odServices.BuildServiceProvider();
        using var eagerSp = eagerServices.BuildServiceProvider();
        using var odScope = odSp.CreateScope();
        using var eagerScope = eagerSp.CreateScope();
        var odTable = odScope.ServiceProvider.GetRequiredService<ILiveTable<FloatScoreRow, int>>();
        var eagerTable = eagerScope.ServiceProvider.GetRequiredService<ILiveTable<FloatScoreRow, int>>();

        // 1. double OrderBy + Limit(1): NaN sorts before 1.0 in Comparer<double>.Default (opposite of Postgres),
        // so OrderBy and Limit stay client-side and OnDemand picks Id=1 matching Eager!
        using (var odDouble = odTable.OrderBy(r => r.Score).Limit(1).AsObservableCache())
        using (var eagerDouble = eagerTable.OrderBy(r => r.Score).Limit(1).AsObservableCache())
        {
            var pushed = Assert.Single(odSrc.Default.ActiveSubsets);
            Assert.Empty(pushed.OrderBy);
            Assert.Null(pushed.Limit);
            Assert.Equal([1], eagerDouble.Items.Select(r => r.Id));
            Assert.Equal([1], odDouble.Items.Select(r => r.Id));
        }

        // 2. float OrderBy + Limit(1): also withheld from pushdown and picks Id=1!
        using (var odFloat = odTable.OrderBy(r => r.FloatScore).Limit(1).AsObservableCache())
        using (var eagerFloat = eagerTable.OrderBy(r => r.FloatScore).Limit(1).AsObservableCache())
        {
            var pushed = Assert.Single(odSrc.Default.ActiveSubsets);
            Assert.Empty(pushed.OrderBy);
            Assert.Null(pushed.Limit);
            Assert.Equal([1], eagerFloat.Items.Select(r => r.Id));
            Assert.Equal([1], odFloat.Items.Select(r => r.Id));
        }

        // 3. Nullable double? OrderBy + Offset(1).Limit(1): [null (Id=3), NaN (Id=1), 1.0 (Id=2)] -> Offset(1).Limit(1) picks Id=1!
        using (var odNullable = odTable.OrderBy(r => r.NullableScore).Offset(1).Limit(1).AsObservableCache())
        using (var eagerNullable = eagerTable.OrderBy(r => r.NullableScore).Offset(1).Limit(1).AsObservableCache())
        {
            var pushed = Assert.Single(odSrc.Default.ActiveSubsets);
            Assert.Empty(pushed.OrderBy);
            Assert.Null(pushed.Limit);
            Assert.Null(pushed.Offset);
            Assert.Equal([1], eagerNullable.Items.Select(r => r.Id));
            Assert.Equal([1], odNullable.Items.Select(r => r.Id));
        }
    }

    [Fact]
    public void FloatingPointRelationalWhere_StaysClientSide_AndEvaluatorUsesCSharpOperatorsOnNaN()
    {
        FloatScoreRow[] seed =
        [
            new(1, "nan", Score: double.NaN, FloatScore: float.NaN, NullableScore: double.NaN),
            new(2, "low", Score: 1.0, FloatScore: 1.0f, NullableScore: 1.0),
            new(3, "high", Score: 5.0, FloatScore: 5.0f, NullableScore: null),
        ];

        var odSrc = new InMemoryLiveSource<FloatScoreRow, int>(r => r.Id);
        var eagerSrc = new InMemoryLiveSource<FloatScoreRow, int>(r => r.Id);
        odSrc.Default.Reset(seed);
        eagerSrc.Default.Reset(seed);

        var odServices = new ServiceCollection();
        odServices.AddLiveSet().AddTable<FloatScoreRow, int>(r => r.Id, t => t.InMemory(odSrc).OnDemand());
        var eagerServices = new ServiceCollection();
        eagerServices.AddLiveSet().AddTable<FloatScoreRow, int>(r => r.Id, t => t.InMemory(eagerSrc));

        using var odSp = odServices.BuildServiceProvider();
        using var eagerSp = eagerServices.BuildServiceProvider();
        using var odScope = odSp.CreateScope();
        using var eagerScope = eagerSp.CreateScope();
        var odTable = odScope.ServiceProvider.GetRequiredService<ILiveTable<FloatScoreRow, int>>();
        var eagerTable = eagerScope.ServiceProvider.GetRequiredService<ILiveTable<FloatScoreRow, int>>();

        // 1. Score < 3.0 + OrderBy(Id).Limit(1): C# `NaN < 3.0` is false (whereas CompareTo returns -1!), so Limit is withheld and Id=2 wins!
        using (var odLt = odTable.Where(r => r.Score < 3.0).OrderBy(r => r.Id).Limit(1).AsObservableCache())
        using (var eagerLt = eagerTable.Where(r => r.Score < 3.0).OrderBy(r => r.Id).Limit(1).AsObservableCache())
        {
            var pushed = Assert.Single(odSrc.Default.ActiveSubsets);
            Assert.Null(pushed.Where);
            Assert.Null(pushed.Limit);
            Assert.Equal([2], eagerLt.Items.Select(r => r.Id));
            Assert.Equal([2], odLt.Items.Select(r => r.Id));
        }

        // 2. Score > 0.0 + OrderBy(Id).Limit(1): C# `NaN > 0.0` is false (whereas Postgres `'NaN' > 0` is TRUE!), so Id=2 wins!
        using (var odGt = odTable.Where(r => r.Score > 0.0).OrderBy(r => r.Id).Limit(1).AsObservableCache())
        using (var eagerGt = eagerTable.Where(r => r.Score > 0.0).OrderBy(r => r.Id).Limit(1).AsObservableCache())
        {
            var pushed = Assert.Single(odSrc.Default.ActiveSubsets);
            Assert.Null(pushed.Where);
            Assert.Null(pushed.Limit);
            Assert.Equal([2], eagerGt.Items.Select(r => r.Id));
            Assert.Equal([2], odGt.Items.Select(r => r.Id));
        }

        // 3. Negated relational !(Score < 3.0) and !(FloatScore > 0f) + OrderBy(Id).Limit(1):
        // C# `!(NaN < 3.0)` and `!(NaN > 0f)` are BOTH true, so Id=1 wins!
        using (var odNegLt = odTable.Where(r => !(r.Score < 3.0)).OrderBy(r => r.Id).Limit(1).AsObservableCache())
        using (var eagerNegLt = eagerTable.Where(r => !(r.Score < 3.0)).OrderBy(r => r.Id).Limit(1).AsObservableCache())
        using (var odNegGt = odTable.Where(r => !(r.FloatScore > 0f)).OrderBy(r => r.Id).Limit(1).AsObservableCache())
        using (var eagerNegGt = eagerTable.Where(r => !(r.FloatScore > 0f)).OrderBy(r => r.Id).Limit(1).AsObservableCache())
        {
            Assert.Equal([1], eagerNegLt.Items.Select(r => r.Id));
            Assert.Equal([1], odNegLt.Items.Select(r => r.Id));
            Assert.Equal([1], eagerNegGt.Items.Select(r => r.Id));
            Assert.Equal([1], odNegGt.Items.Select(r => r.Id));
        }

        // 4. Nullable double? relational & negated relational:
        using (var odNullNeg = odTable.Where(r => !(r.NullableScore < 3.0)).OrderBy(r => r.Id).Limit(2).AsObservableCache())
        using (var eagerNullNeg = eagerTable.Where(r => !(r.NullableScore < 3.0)).OrderBy(r => r.Id).Limit(2).AsObservableCache())
        {
            Assert.Equal([1, 3], eagerNullNeg.Items.Select(r => r.Id));
            Assert.Equal([1, 3], odNullNeg.Items.Select(r => r.Id));
        }

        // 5. Direct LiveSubsetEvaluator IEEE-754 operator checks on NaN (never using CompareTo / object.Equals):
        var resolver = odSp.GetRequiredService<LiveTableOptions<FloatScoreRow, int>>().GetColumnResolver(null);
        var nanRow = seed[0];
        Assert.False(LiveSubsetEvaluator.EvaluateNode(nanRow, new LiveWhereComparison("Score", LiveComparisonOperator.LessThan, 3.0, false), resolver));
        Assert.False(LiveSubsetEvaluator.EvaluateNode(nanRow, new LiveWhereComparison("Score", LiveComparisonOperator.LessThanOrEqual, 3.0, false), resolver));
        Assert.False(LiveSubsetEvaluator.EvaluateNode(nanRow, new LiveWhereComparison("Score", LiveComparisonOperator.GreaterThan, 0.0, false), resolver));
        Assert.False(LiveSubsetEvaluator.EvaluateNode(nanRow, new LiveWhereComparison("Score", LiveComparisonOperator.GreaterThanOrEqual, 0.0, false), resolver));
        Assert.False(LiveSubsetEvaluator.EvaluateNode(nanRow, new LiveWhereComparison("Score", LiveComparisonOperator.Equal, double.NaN, false), resolver));
        Assert.True(LiveSubsetEvaluator.EvaluateNode(nanRow, new LiveWhereComparison("Score", LiveComparisonOperator.NotEqual, 3.0, false), resolver));
        Assert.True(LiveSubsetEvaluator.EvaluateNode(nanRow, new LiveWhereComparison("Score", LiveComparisonOperator.NotEqual, double.NaN, false), resolver));
    }

    public sealed record FloatScoreRow(int Id, string Label, double Score, float FloatScore, double? NullableScore);

    private static bool CustomClientPredicate(TaskRow row) => row.Title.Length > 2;
}
