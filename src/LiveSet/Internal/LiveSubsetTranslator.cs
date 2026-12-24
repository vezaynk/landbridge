using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reactive.Linq;
using System.Reflection;

namespace LiveSet;

internal readonly record struct BoundPredicate<TRow>(
    Func<TRow, bool> Predicate,
    LiveWhereNode? Where,
    IReadOnlyList<LiveUntranslatedFragment> Untranslated,
    IReadOnlyList<InMemoryColumnClause>? ExtraInMemoryClauses = null)
    where TRow : notnull;

/// <summary>
/// Pre-analyzes one or more table-head <c>Where</c> expression trees: extracts captured <see cref="ReactiveVar{T}"/>s and
/// explicit reactive parameters, precompiles a single tear-free <c>(TRow, object?[]) =&gt; bool</c> evaluator, and translates
/// each parameter snapshot into a normalized, conservatively broadened <see cref="LiveWhereNode"/>.
/// </summary>
internal sealed class PreparedPredicate<TRow>
    where TRow : notnull
{
    private readonly Func<TRow, object?[], bool> _compiled;
    private readonly Expression _body;
    private readonly ParameterExpression _rowParam;
    private readonly IReadOnlyDictionary<Expression, int> _reactiveNodeSlots;
    private readonly IReadOnlyDictionary<ParameterExpression, int> _paramSlots;
    private readonly IReadOnlyList<IObservable<object?>> _streams;
    private readonly IReadOnlyList<IReactiveVar?> _initialVars;

    private PreparedPredicate(
        Func<TRow, object?[], bool> compiled,
        Expression body,
        ParameterExpression rowParam,
        IReadOnlyDictionary<Expression, int> reactiveNodeSlots,
        IReadOnlyDictionary<ParameterExpression, int> paramSlots,
        IReadOnlyList<IObservable<object?>> streams,
        IReadOnlyList<IReactiveVar?> initialVars)
    {
        _compiled = compiled;
        _body = body;
        _rowParam = rowParam;
        _reactiveNodeSlots = reactiveNodeSlots;
        _paramSlots = paramSlots;
        _streams = streams;
        _initialVars = initialVars;
    }

    public bool IsReactive => _streams.Count > 0;

    public bool CanCaptureInitialSynchronously => _initialVars.All(static v => v is not null);

    public object?[] CaptureInitialSnapshot()
    {
        if (_initialVars.Count == 0)
        {
            return [];
        }

        var snap = new object?[_initialVars.Count];
        for (var i = 0; i < _initialVars.Count; i++)
        {
            snap[i] = _initialVars[i]!.BoxedValue;
        }

        return snap;
    }

    public IObservable<object?[]> ObserveParameters(LiveScope? scope)
    {
        if (_streams.Count == 0)
        {
            return Observable.Return(Array.Empty<object?>());
        }

        if (_streams.Count == 1)
        {
            return _streams[0].InScope(scope).Select(static v => new object?[] { v });
        }

        return _streams.Select(stream => stream.InScope(scope)).CombineLatest(static list => list.ToArray());
    }

    public static PreparedPredicate<TRow> From(Expression<Func<TRow, bool>> expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return Build(expression.Parameters[0], expression.Body, [], []);
    }

    public static PreparedPredicate<TRow> From<TVar>(
        IObservable<TVar> variable,
        Expression<Func<TRow, TVar, bool>> expression)
    {
        ArgumentNullException.ThrowIfNull(variable);
        ArgumentNullException.ThrowIfNull(expression);
        return Build(
            expression.Parameters[0],
            expression.Body,
            [(expression.Parameters[1], variable.Select(static v => (object?)v), variable as IReactiveVar)],
            []);
    }

    public static PreparedPredicate<TRow> From<T1, T2>(
        (IObservable<T1> First, IObservable<T2> Second) variables,
        Expression<Func<TRow, T1, T2, bool>> expression)
    {
        ArgumentNullException.ThrowIfNull(variables.First);
        ArgumentNullException.ThrowIfNull(variables.Second);
        ArgumentNullException.ThrowIfNull(expression);
        return Build(
            expression.Parameters[0],
            expression.Body,
            [
                (expression.Parameters[1], variables.First.Select(static v => (object?)v), variables.First as IReactiveVar),
                (expression.Parameters[2], variables.Second.Select(static v => (object?)v), variables.Second as IReactiveVar),
            ],
            []);
    }

    public static PreparedPredicate<TRow> From<T1, T2, T3>(
        (IObservable<T1> First, IObservable<T2> Second, IObservable<T3> Third) variables,
        Expression<Func<TRow, T1, T2, T3, bool>> expression)
    {
        ArgumentNullException.ThrowIfNull(variables.First);
        ArgumentNullException.ThrowIfNull(variables.Second);
        ArgumentNullException.ThrowIfNull(variables.Third);
        ArgumentNullException.ThrowIfNull(expression);
        return Build(
            expression.Parameters[0],
            expression.Body,
            [
                (expression.Parameters[1], variables.First.Select(static v => (object?)v), variables.First as IReactiveVar),
                (expression.Parameters[2], variables.Second.Select(static v => (object?)v), variables.Second as IReactiveVar),
                (expression.Parameters[3], variables.Third.Select(static v => (object?)v), variables.Third as IReactiveVar),
            ],
            []);
    }

    /// <summary>Both conditions, with the variables of both.</summary>
    public PreparedPredicate<TRow> And(PreparedPredicate<TRow> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        var body = ParameterRebinder.Replace(next._body, next._rowParam, _rowParam);
        var variables = ExplicitVariables().ToList();
        foreach (var (param, stream, reactiveVar) in next.ExplicitVariables())
        {
            // The same expression can be used twice with different variables, so its parameters can't be shared.
            var own = Expression.Parameter(param.Type, param.Name);
            body = ParameterRebinder.Replace(body, param, own);
            variables.Add((own, stream, reactiveVar));
        }

        return Build(_rowParam, Expression.AndAlso(_body, body), [.. variables], []);
    }

    private IEnumerable<(ParameterExpression Param, IObservable<object?> Stream, IReactiveVar? Var)> ExplicitVariables() =>
        _paramSlots.OrderBy(static kv => kv.Value).Select(kv => (kv.Key, _streams[kv.Value], _initialVars[kv.Value]));

    public BoundPredicate<TRow> Bind(
        object?[] snapshot,
        LiveColumnResolver<TRow> resolver,
        LiveSubsetOptions? options)
    {
        var untranslated = new List<LiveUntranslatedFragment>();
        var where = LiveSubsetTranslator.TranslateWhere(
            _body,
            _rowParam,
            resolver,
            _reactiveNodeSlots,
            _paramSlots,
            snapshot,
            untranslated);

        var extraClauses = LiveSubsetTranslator.ExtractInMemoryExtraClauses(
            _body,
            _rowParam,
            resolver,
            _reactiveNodeSlots,
            _paramSlots,
            snapshot);

        LiveSubsetTranslator.ReportUntranslated(untranslated, options, isCondition: true);
        var snapCopy = snapshot.Length == 0 ? Array.Empty<object?>() : snapshot;
        var compiled = _compiled;
        return new BoundPredicate<TRow>(row => compiled(row, snapCopy), where, untranslated, extraClauses);
    }

    private static PreparedPredicate<TRow> Build(
        ParameterExpression rowParam,
        Expression body,
        ReadOnlySpan<(ParameterExpression Param, IObservable<object?> Stream, IReactiveVar? Var)> explicitParams,
        ReadOnlySpan<IReactiveVar> seedVars)
    {
        var streams = new List<IObservable<object?>>(explicitParams.Length + seedVars.Length);
        var initialVars = new List<IReactiveVar?>(explicitParams.Length + seedVars.Length);
        var paramSlots = new Dictionary<ParameterExpression, int>(ReferenceEqualityComparer.Instance);
        var varToSlot = new Dictionary<IReactiveVar, int>(ReferenceEqualityComparer.Instance);

        foreach (var (param, stream, rv) in explicitParams)
        {
            var slot = streams.Count;
            streams.Add(stream);
            initialVars.Add(rv);
            paramSlots[param] = slot;
            if (rv is not null)
            {
                varToSlot[rv] = slot;
            }
        }

        var scanner = new ReactiveVarScanner(rowParam, paramSlots.Keys);
        scanner.Visit(body);

        var reactiveNodeSlots = new Dictionary<Expression, int>(ReferenceEqualityComparer.Instance);
        foreach (var (node, rv) in scanner.CapturedNodes)
        {
            if (!varToSlot.TryGetValue(rv, out var slot))
            {
                slot = streams.Count;
                streams.Add(rv.BoxedChanges);
                initialVars.Add(rv);
                varToSlot[rv] = slot;
            }

            reactiveNodeSlots[node] = slot;
        }

        Func<TRow, object?[], bool> compiled;
        var aotSafeBody = AotSafeRewriter.Instance.Visit(body);
        if (streams.Count == 0)
        {
            var stateless = Expression.Lambda<Func<TRow, bool>>(aotSafeBody, rowParam).Compile();
            compiled = (row, _) => stateless(row);
        }
        else
        {
            var stateParam = Expression.Parameter(typeof(object?[]), "__state");
            var rewritten = new SnapshotRewriter(stateParam, reactiveNodeSlots, paramSlots).Visit(body);
            var aotSafeRewritten = AotSafeRewriter.Instance.Visit(rewritten);
            compiled = Expression.Lambda<Func<TRow, object?[], bool>>(aotSafeRewritten, rowParam, stateParam).Compile();
        }

        return new PreparedPredicate<TRow>(
            compiled,
            body,
            rowParam,
            reactiveNodeSlots,
            paramSlots,
            streams,
            initialVars);
    }

    internal sealed class ParameterRebinder(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        public static Expression Replace(Expression body, ParameterExpression from, ParameterExpression to) =>
            from == to ? body : new ParameterRebinder(from, to).Visit(body);

        protected override Expression VisitParameter(ParameterExpression node) =>
            node == from ? to : base.VisitParameter(node);
    }

    private sealed class ReactiveVarScanner(
        ParameterExpression rowParam,
        IEnumerable<ParameterExpression> extraParams) : ExpressionVisitor
    {
        private readonly HashSet<ParameterExpression> _boundParams = [rowParam, .. extraParams];

        public List<(MemberExpression Node, IReactiveVar Var)> CapturedNodes { get; } = [];

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Member is PropertyInfo { Name: nameof(ReactiveVar<int>.Value) }
                && node.Expression is not null
                && !LiveSubsetTranslator.ContainsAnyParameter(node.Expression, _boundParams)
                && LiveSubsetTranslator.TryEvaluateConstantOrClosure(node.Expression, out var target)
                && target is IReactiveVar rv)
            {
                CapturedNodes.Add((node, rv));
                return node;
            }

            return base.VisitMember(node);
        }
    }

    private sealed class SnapshotRewriter(
        ParameterExpression stateParam,
        IReadOnlyDictionary<Expression, int> reactiveNodeSlots,
        IReadOnlyDictionary<ParameterExpression, int> paramSlots) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            if (reactiveNodeSlots.TryGetValue(node, out var slot))
            {
                return ReadSlot(slot, node.Type);
            }

            return base.VisitMember(node);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (paramSlots.TryGetValue(node, out var slot))
            {
                return ReadSlot(slot, node.Type);
            }

            return base.VisitParameter(node);
        }

        private UnaryExpression ReadSlot(int slot, Type targetType) =>
            Expression.Convert(
                Expression.ArrayIndex(stateParam, Expression.Constant(slot)),
                targetType);
    }

    /// <summary>
    /// Rewrites C# 12+ <see cref="MemoryExtensions.Contains{T}(ReadOnlySpan{T}, T)"/> calls over arrays / strings into
    /// non-byref-like calls before <c>Expression.Compile()</c>, because Native AOT's <c>LightCompiler</c> expression
    /// interpreter cannot push <see cref="ReadOnlySpan{T}"/> (<c>ref struct</c>) values onto its boxed evaluation stack.
    /// </summary>
    internal sealed class AotSafeRewriter : ExpressionVisitor
    {
        public static AotSafeRewriter Instance { get; } = new();

        private static readonly MethodInfo BoxedListContainsMethod =
            typeof(AotSafeRewriter).GetMethod(nameof(ListContainsBoxed), BindingFlags.NonPublic | BindingFlags.Static)!;

        private static readonly MethodInfo StringContainsCharMethod =
            typeof(string).GetMethod(nameof(string.Contains), [typeof(char)])!;

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(MemoryExtensions)
                && node.Method.Name == nameof(MemoryExtensions.Contains)
                && node.Arguments.Count is 2 or 3
                && LiveSubsetTranslator.TryUnwrapSpanSource(node.Arguments[0], out var spanSource))
            {
                var visitedSource = Visit(spanSource);
                var visitedItem = Visit(node.Arguments[1]);

                if (typeof(IList).IsAssignableFrom(visitedSource.Type))
                {
                    var comparerExpr = node.Arguments.Count == 3
                        ? Expression.Convert(Visit(node.Arguments[2]), typeof(object))
                        : (Expression)Expression.Constant(null, typeof(object));
                    return Expression.Call(
                        BoxedListContainsMethod,
                        Expression.Convert(visitedSource, typeof(IList)),
                        Expression.Convert(visitedItem, typeof(object)),
                        comparerExpr);
                }

                if (visitedSource.Type == typeof(string) && visitedItem.Type == typeof(char) && node.Arguments.Count == 2)
                {
                    return Expression.Call(visitedSource, StringContainsCharMethod, visitedItem);
                }
            }

            return base.VisitMethodCall(node);
        }

        private static bool ListContainsBoxed(IList? list, object? item, object? comparer)
        {
            if (list is null)
            {
                return false;
            }

            if (comparer is null)
            {
                return list.Contains(item);
            }

            if (comparer is IEqualityComparer eq)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    if (eq.Equals(list[i], item))
                    {
                        return true;
                    }
                }

                return false;
            }

            return list.Contains(item);
        }
    }
}

internal static class LiveSubsetTranslator
{
    public static void ReportUntranslated(
        IReadOnlyList<LiveUntranslatedFragment> untranslated,
        LiveSubsetOptions? options,
        bool isCondition = false)
    {
        if (untranslated.Count == 0 || options is null)
        {
            return;
        }

        if (options.OnUntranslated is { } callback)
        {
            foreach (var item in untranslated)
            {
                callback(item);
            }
        }

        if (options.Strict)
        {
            throw new LiveSubsetTranslationException(untranslated[0].Expression, untranslated[0].Reason, isCondition);
        }
    }

    public static bool TryTranslateOrderClause<TRow, TProp>(
        Expression<Func<TRow, TProp>> keySelector,
        LiveSortDirection direction,
        bool hasCustomComparer,
        LiveColumnResolver<TRow> resolver,
        bool trustSourceOrdering,
        out LiveOrderClause? clause,
        out LiveUntranslatedFragment? untranslated)
        where TRow : notnull
    {
        if (hasCustomComparer)
        {
            clause = null;
            untranslated = new LiveUntranslatedFragment(keySelector.Body, "OrderBy with a custom IComparer cannot be pushed down");
            return false;
        }

        if (resolver.TryResolveColumnAccess(keySelector.Body, keySelector.Parameters[0], out var column, out var columnType, out _))
        {
            if (!IsPushableOrderType(columnType, trustSourceOrdering))
            {
                var underlying = Nullable.GetUnderlyingType(columnType) ?? columnType;
                clause = null;
                untranslated = new LiveUntranslatedFragment(
                    keySelector.Body,
                    $"OrderBy on '{underlying.Name}' depends on database collation or representation and is evaluated in memory");
                return false;
            }

            clause = new LiveOrderClause(column, direction);
            untranslated = null;
            return true;
        }

        clause = null;
        untranslated = new LiveUntranslatedFragment(keySelector.Body, "OrderBy expression is not a direct mapped row property");
        return false;
    }

    public static Expression ReplaceParameter(Expression body, ParameterExpression from, ParameterExpression to) =>
        PreparedPredicate<object>.ParameterRebinder.Replace(body, from, to);

    internal static IReadOnlyList<InMemoryColumnClause>? ExtractInMemoryExtraClauses<TRow>(
        Expression body,
        ParameterExpression rowParam,
        LiveColumnResolver<TRow> resolver,
        IReadOnlyDictionary<Expression, int> reactiveNodeSlots,
        IReadOnlyDictionary<ParameterExpression, int> paramSlots,
        object?[] snapshot)
        where TRow : notnull
    {
        List<InMemoryColumnClause>? extra = null;
        VisitConjunct(body, negated: false);
        return extra;

        bool TryEvalLocal(Expression expr, out object? val) =>
            TryEvaluateValue(expr, reactiveNodeSlots, paramSlots, snapshot, out val);

        void VisitConjunct(Expression expr, bool negated)
        {
            expr = LiveColumnResolver<TRow>.StripConvert(expr);
            if (!ContainsParameter(expr, rowParam))
            {
                return;
            }

            switch (expr)
            {
                case UnaryExpression { NodeType: ExpressionType.Not } notExpr:
                    VisitConjunct(notExpr.Operand, !negated);
                    return;

                case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.And } andExpr
                    when andExpr.Type == typeof(bool) && !negated:
                    VisitConjunct(andExpr.Left, negated: false);
                    VisitConjunct(andExpr.Right, negated: false);
                    return;

                case BinaryExpression { NodeType: ExpressionType.OrElse or ExpressionType.Or } orExpr
                    when orExpr.Type == typeof(bool) && negated:
                    VisitConjunct(orExpr.Left, negated: true);
                    VisitConjunct(orExpr.Right, negated: true);
                    return;

                case ConditionalExpression conditional when conditional.Type == typeof(bool)
                    && !ContainsParameter(conditional.Test, rowParam)
                    && TryEvalLocal(conditional.Test, out var testVal)
                    && testVal is bool taken:
                    VisitConjunct(taken ? conditional.IfTrue : conditional.IfFalse, negated);
                    return;

                case BinaryExpression binary when IsExtraComparisonNode(binary.NodeType):
                    TryExtractExtraBinary(binary, negated);
                    return;

                case MethodCallExpression call when !negated && call.Method.Name == nameof(Enumerable.Contains):
                    TryExtractElementContains(call);
                    return;
            }
        }

        static bool IsExtraComparisonNode(ExpressionType t) =>
            t is ExpressionType.Equal
                or ExpressionType.LessThan
                or ExpressionType.LessThanOrEqual
                or ExpressionType.GreaterThan
                or ExpressionType.GreaterThanOrEqual;

        static LiveComparisonOperator MapExtraOp(ExpressionType t, bool reversed) =>
            (t, reversed) switch
            {
                (ExpressionType.Equal, _) => LiveComparisonOperator.Equal,
                (ExpressionType.LessThan, false) => LiveComparisonOperator.LessThan,
                (ExpressionType.LessThan, true) => LiveComparisonOperator.GreaterThan,
                (ExpressionType.LessThanOrEqual, false) => LiveComparisonOperator.LessThanOrEqual,
                (ExpressionType.LessThanOrEqual, true) => LiveComparisonOperator.GreaterThanOrEqual,
                (ExpressionType.GreaterThan, false) => LiveComparisonOperator.GreaterThan,
                (ExpressionType.GreaterThan, true) => LiveComparisonOperator.LessThan,
                (ExpressionType.GreaterThanOrEqual, false) => LiveComparisonOperator.GreaterThanOrEqual,
                (ExpressionType.GreaterThanOrEqual, true) => LiveComparisonOperator.LessThanOrEqual,
                _ => LiveComparisonOperator.Equal,
            };

        static LiveComparisonOperator InvertExtraOp(LiveComparisonOperator op) =>
            op switch
            {
                LiveComparisonOperator.LessThan => LiveComparisonOperator.GreaterThanOrEqual,
                LiveComparisonOperator.LessThanOrEqual => LiveComparisonOperator.GreaterThan,
                LiveComparisonOperator.GreaterThan => LiveComparisonOperator.LessThanOrEqual,
                LiveComparisonOperator.GreaterThanOrEqual => LiveComparisonOperator.LessThan,
                _ => op,
            };

        void TryExtractExtraBinary(BinaryExpression binary, bool negated)
        {
            var leftHasRow = ContainsParameter(binary.Left, rowParam);
            var rightHasRow = ContainsParameter(binary.Right, rowParam);
            if (leftHasRow == rightHasRow)
            {
                return;
            }

            var rowSide = leftHasRow ? binary.Left : binary.Right;
            var valSide = leftHasRow ? binary.Right : binary.Left;

            // 1. string.Compare(r.Prop, val[, StringComparison]) <op> 0 or r.Prop.CompareTo(val) <op> 0:
            var strippedRowSide = LiveColumnResolver<TRow>.StripConvert(rowSide);
            if (strippedRowSide is MethodCallExpression cmpCall
                && TryEvalLocal(valSide, out var zeroObj)
                && zeroObj is 0)
            {
                var op = MapExtraOp(binary.NodeType, reversed: !leftHasRow);
                if (negated)
                {
                    if (op == LiveComparisonOperator.Equal)
                    {
                        return;
                    }

                    op = InvertExtraOp(op);
                }

                TryExtractCompareToZero(cmpCall, op);
                return;
            }

            // 2. Relational `<`, `<=`, `>`, `>=` on enum or char (dropped by SQL pushdown for collation/representation safety):
            if (binary.NodeType == ExpressionType.Equal)
            {
                return; // Already translated by TranslateWhere!
            }

            if (!resolver.TryResolveColumnAccess(rowSide, rowParam, out var column, out var columnType, out var canBeNull))
            {
                return;
            }

            var nonNullColType = Nullable.GetUnderlyingType(columnType) ?? columnType;
            if (!nonNullColType.IsEnum && nonNullColType != typeof(char) && nonNullColType != typeof(string))
            {
                return;
            }

            if (negated && canBeNull)
            {
                // !(nullableCol < x) is true when nullableCol is null (OR IS NULL), not a pure non-null range.
                return;
            }

            if (!TryEvalLocal(valSide, out var rawVal) || rawVal is null)
            {
                return;
            }

            object? normVal;
            try
            {
                normVal = ConvertValue(rawVal, nonNullColType);
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
                return;
            }

            if (normVal is null)
            {
                return;
            }

            var relOp = MapExtraOp(binary.NodeType, reversed: !leftHasRow);
            if (negated)
            {
                relOp = InvertExtraOp(relOp);
            }

            (extra ??= []).Add(new InMemoryColumnClause(column, InMemoryClauseKind.Comparison, relOp, Value: normVal));
        }

        void TryExtractCompareToZero(MethodCallExpression cmpCall, LiveComparisonOperator op)
        {
            var m = cmpCall.Method;

            // Instance `r.Prop.CompareTo(val)` (throws NRE if reference r.Prop is null, so null rows never match):
            if (cmpCall.Object is not null
                && m.Name == nameof(IComparable.CompareTo)
                && cmpCall.Arguments is [var arg]
                && !ContainsParameter(arg, rowParam)
                && resolver.TryResolveColumnAccess(cmpCall.Object, rowParam, out var instCol, out var instColType, out _)
                && TryEvalLocal(arg, out var instVal)
                && instVal is not null)
            {
                var nonNullType = Nullable.GetUnderlyingType(instColType) ?? instColType;
                // Only emit if TranslateWhere didn't already emit this expression (CompareTo is never translated by TranslateWhere):
                object? converted;
                try
                {
                    converted = ConvertValue(instVal, nonNullType);
                }
#pragma warning disable CA1031
                catch (Exception)
#pragma warning restore CA1031
                {
                    return;
                }

                if (converted is not null)
                {
                    (extra ??= []).Add(new InMemoryColumnClause(instCol, InMemoryClauseKind.Comparison, op, Value: converted));
                }

                return;
            }

            // Static `string.Compare(a, b[, StringComparison])` or `string.CompareOrdinal(a, b)`:
            if (cmpCall.Object is null
                && m.DeclaringType == typeof(string)
                && m.Name is nameof(string.Compare) or nameof(string.CompareOrdinal)
                && cmpCall.Arguments.Count is 2 or 3)
            {
                var aHasRow = ContainsParameter(cmpCall.Arguments[0], rowParam);
                var bHasRow = ContainsParameter(cmpCall.Arguments[1], rowParam);
                if (!(aHasRow ^ bHasRow))
                {
                    return;
                }

                var colArg = aHasRow ? cmpCall.Arguments[0] : cmpCall.Arguments[1];
                var valArg = aHasRow ? cmpCall.Arguments[1] : cmpCall.Arguments[0];
                if (!resolver.TryResolveColumnAccess(colArg, rowParam, out var strCol, out var strColType, out var strCanBeNull)
                    || (Nullable.GetUnderlyingType(strColType) ?? strColType) != typeof(string)
                    || !TryEvalLocal(valArg, out var rawStr)
                    || rawStr is not string targetStr)
                {
                    return;
                }

                var sc = m.Name == nameof(string.CompareOrdinal)
                    ? StringComparison.Ordinal
                    : StringComparison.CurrentCulture;
                if (cmpCall.Arguments.Count == 3)
                {
                    if (ContainsParameter(cmpCall.Arguments[2], rowParam)
                        || !TryEvalLocal(cmpCall.Arguments[2], out var cmpArg)
                        || cmpArg is not StringComparison parsedSc)
                    {
                        return;
                    }

                    sc = parsedSc;
                }

                var effOp = aHasRow ? op : MapExtraOp(
                    op switch
                    {
                        LiveComparisonOperator.LessThan => ExpressionType.LessThan,
                        LiveComparisonOperator.LessThanOrEqual => ExpressionType.LessThanOrEqual,
                        LiveComparisonOperator.GreaterThan => ExpressionType.GreaterThan,
                        LiveComparisonOperator.GreaterThanOrEqual => ExpressionType.GreaterThanOrEqual,
                        _ => ExpressionType.Equal,
                    },
                    reversed: true);

                // string.Compare(null, "M") returns -1 (< 0), so `<` / `<=` matches null rows if the column can hold null!
                // Only `>`, `>=`, and `==` exclude null rows unconditionally when targetStr != null.
                if (strCanBeNull && effOp is LiveComparisonOperator.LessThan or LiveComparisonOperator.LessThanOrEqual)
                {
                    return;
                }

                (extra ??= []).Add(new InMemoryColumnClause(
                    strCol,
                    InMemoryClauseKind.Comparison,
                    effOp,
                    Value: targetStr,
                    StringComparison: sc));
            }
        }

        void TryExtractElementContains(MethodCallExpression call)
        {
            Expression? collectionExpr = null;
            Expression? itemExpr = null;
            object? customComparer = null;

            if (call.Object is not null && call.Arguments.Count == 1 && call.Object.Type != typeof(string))
            {
                collectionExpr = call.Object;
                itemExpr = call.Arguments[0];
            }
            else if (call.Object is null && call.Arguments.Count is 2 or 3)
            {
                var arg0 = call.Arguments[0];
                if (call.Method.DeclaringType == typeof(MemoryExtensions))
                {
                    TryUnwrapSpanSource(arg0, out arg0);
                }

                if (arg0.Type == typeof(string))
                {
                    return;
                }

                if (call.Arguments.Count == 3)
                {
                    if (ContainsParameter(call.Arguments[2], rowParam)
                        || !TryEvalLocal(call.Arguments[2], out customComparer))
                    {
                        return;
                    }
                }

                collectionExpr = arg0;
                itemExpr = call.Arguments[1];
            }

            if (collectionExpr is null
                || itemExpr is null
                || ContainsParameter(itemExpr, rowParam)
                || !resolver.TryResolveColumnAccess(collectionExpr, rowParam, out var colName, out var colType, out _)
                || colType == typeof(string)
                || !typeof(IEnumerable).IsAssignableFrom(colType))
            {
                return;
            }

            if (!TryEvalLocal(itemExpr, out var elemValue))
            {
                return;
            }

            (extra ??= []).Add(new InMemoryColumnClause(
                colName,
                InMemoryClauseKind.ElementContains,
                Value: elemValue,
                CustomComparer: customComparer));
        }
    }

    public static void ValidateIndexSelector<TRow, TValue>(
        Expression<Func<TRow, TValue>> selector,
        LiveColumnResolver<TRow> resolver,
        LiveSubsetOptions? options)
        where TRow : notnull
    {
        if (options is null || (!options.Strict && options.OnUntranslated is null))
        {
            return;
        }

        if (!resolver.TryResolveColumnAccess(selector.Body, selector.Parameters[0], out _, out _, out _))
        {
            ReportUntranslated(
                [new LiveUntranslatedFragment(selector.Body, "LiveIndex selector is not a direct mapped row property")],
                options);
        }
    }

    public static LiveSubset BuildIndexSubset<TRow, TValue>(
        Expression<Func<TRow, TValue>> selector,
        TValue value,
        LiveColumnResolver<TRow> resolver,
        LiveSubsetOptions? options,
        bool reportUntranslated = true)
        where TRow : notnull
    {
        if (!resolver.TryResolveColumnAccess(selector.Body, selector.Parameters[0], out var column, out var columnType, out var canBeNull))
        {
            if (reportUntranslated)
            {
                ReportUntranslated(
                    [new LiveUntranslatedFragment(selector.Body, "LiveIndex selector is not a direct mapped row property")],
                    options);
            }

            return LiveSubset.All;
        }

        object? normalized = value;
        if (normalized is not null)
        {
            try
            {
                normalized = ConvertValue(normalized, columnType);
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }

        if ((normalized is float f && (float.IsNaN(f) || float.IsInfinity(f)))
            || (normalized is double d && (double.IsNaN(d) || double.IsInfinity(d))))
        {
            if (reportUntranslated)
            {
                ReportUntranslated(
                    [new LiveUntranslatedFragment(selector.Body, "NaN/Infinity floating-point comparisons cannot be pushed down safely")],
                    options);
            }

            return LiveSubset.All;
        }

        return new LiveSubset(where: LiveWhereNode.Compare(column, LiveComparisonOperator.Equal, normalized, canBeNull));
    }

    internal static bool IsPushableOrderType(Type columnType, bool trustSourceOrdering = false)
    {
        var underlying = Nullable.GetUnderlyingType(columnType) ?? columnType;
        if (underlying.IsEnum)
        {
            return trustSourceOrdering;
        }

        if (underlying == typeof(string))
        {
            return trustSourceOrdering;
        }

        // Note: IEEE 754 float/double are excluded because Comparer<float/double>.Default sorts NaN before -Infinity,
        // whereas SQL/Postgres sorts NaN after +Infinity.
        return underlying == typeof(bool)
            || underlying == typeof(byte)
            || underlying == typeof(sbyte)
            || underlying == typeof(short)
            || underlying == typeof(ushort)
            || underlying == typeof(int)
            || underlying == typeof(uint)
            || underlying == typeof(long)
            || underlying == typeof(ulong)
            || underlying == typeof(decimal)
            || underlying == typeof(Guid)
            || underlying == typeof(DateTime)
            || underlying == typeof(DateTimeOffset)
            || underlying == typeof(DateOnly)
            || underlying == typeof(TimeOnly);
    }

    public static LiveWhereNode? TranslateWhere<TRow>(
        Expression expression,
        ParameterExpression rowParam,
        LiveColumnResolver<TRow> resolver,
        IReadOnlyDictionary<Expression, int> reactiveNodeSlots,
        IReadOnlyDictionary<ParameterExpression, int> paramSlots,
        object?[] snapshot,
        List<LiveUntranslatedFragment> untranslated)
        where TRow : notnull
    {
        var ctx = new TranslationContext<TRow>(rowParam, resolver, reactiveNodeSlots, paramSlots, snapshot, untranslated);
        var node = ctx.TranslateBoolean(expression, negated: false);
        return node is LiveWhereConstant { Value: true } ? null : node;
    }

    /// <summary>
    /// Normalizes a caller-supplied direct <see cref="LiveWhereNode"/> using the exact same pushability and De Morgan
    /// broadening rules as LINQ <see cref="TranslateWhere{TRow}"/>, withholding relational comparisons on
    /// <c>string</c>/<c>char</c>/<c>enum</c>/<c>float</c>/<c>double</c>, <c>NaN</c>/<c>Infinity</c> floats, and unmapped columns.
    /// </summary>
    public static LiveWhereNode? NormalizeDirectWhere<TRow>(
        LiveWhereNode node,
        LiveColumnResolver<TRow> resolver,
        List<LiveUntranslatedFragment> untranslated)
        where TRow : notnull
    {
        var normalized = NormalizeDirectWhereCore(node, negated: false, resolver, untranslated);
        return normalized is LiveWhereConstant { Value: true } ? null : normalized;
    }

    private static LiveWhereNode? NormalizeDirectWhereCore<TRow>(
        LiveWhereNode node,
        bool negated,
        LiveColumnResolver<TRow> resolver,
        List<LiveUntranslatedFragment> untranslated)
        where TRow : notnull
    {
        switch (node)
        {
            case LiveWhereConstant c:
            {
                var effective = negated ? !c.Value : c.Value;
                return effective ? null : new LiveWhereConstant(false);
            }

            case LiveWhereNot not:
                return NormalizeDirectWhereCore(not.Operand, !negated, resolver, untranslated);

            case LiveWhereAnd and:
            {
                var clauses = new LiveWhereNode?[and.Clauses.Count];
                for (var i = 0; i < and.Clauses.Count; i++)
                {
                    clauses[i] = NormalizeDirectWhereCore(and.Clauses[i], negated, resolver, untranslated);
                }

                // De Morgan when negated: !(A && B) => !A || !B
                return negated ? LiveWhereNode.Or(clauses) : LiveWhereNode.And(clauses);
            }

            case LiveWhereOr or:
            {
                var clauses = new LiveWhereNode?[or.Clauses.Count];
                for (var i = 0; i < or.Clauses.Count; i++)
                {
                    clauses[i] = NormalizeDirectWhereCore(or.Clauses[i], negated, resolver, untranslated);
                }

                // De Morgan when negated: !(A || B) => !A && !B
                return negated ? LiveWhereNode.And(clauses) : LiveWhereNode.Or(clauses);
            }

            case LiveWhereIsNull isNull:
            {
                if (!resolver.TryGetColumnPushdownInfo(isNull.Column, out _))
                {
                    untranslated.Add(new LiveUntranslatedFragment(
                        Expression.Constant(isNull.Column),
                        $"Column '{isNull.Column}' is not a direct mapped row property"));
                    return null;
                }

                return negated ? LiveWhereNode.IsNotNull(isNull.Column) : isNull;
            }

            case LiveWhereComparison cmp:
            {
                if (!resolver.TryGetColumnPushdownInfo(cmp.Column, out var propType))
                {
                    untranslated.Add(new LiveUntranslatedFragment(
                        Expression.Constant(cmp.Column),
                        "Comparison target is not a direct mapped row property"));
                    return null;
                }

                var val = cmp.Value;
                if (propType is not null && val is not null)
                {
                    try
                    {
                        var converted = ConvertValue(val, propType);
                        if (converted is not null
                            && (propType.IsEnum
                                || val is Enum
                                || cmp.Operator is not (LiveComparisonOperator.Equal or LiveComparisonOperator.NotEqual)
                                || Equals(ConvertValue(converted, val.GetType()), val)))
                        {
                            val = converted;
                        }
                    }
#pragma warning disable CA1031
                    catch (Exception)
#pragma warning restore CA1031
                    {
                    }
                }

                if ((val is float f && (float.IsNaN(f) || float.IsInfinity(f)))
                    || (val is double d && (double.IsNaN(d) || double.IsInfinity(d))))
                {
                    untranslated.Add(new LiveUntranslatedFragment(
                        Expression.Constant(cmp.Column),
                        "NaN/Infinity floating-point comparisons cannot be pushed down safely"));
                    return null;
                }

                if (val is not null && cmp.Operator is not (LiveComparisonOperator.Equal or LiveComparisonOperator.NotEqual))
                {
                    var nonNullColType = propType is not null
                        ? (Nullable.GetUnderlyingType(propType) ?? propType)
                        : val.GetType();
                    if (nonNullColType == typeof(float) || nonNullColType == typeof(double) || val is float or double)
                    {
                        untranslated.Add(new LiveUntranslatedFragment(
                            Expression.Constant(cmp.Column),
                            "Relational floating-point comparisons differ on IEEE 754 NaN values and are evaluated in memory"));
                        return null;
                    }

                    if (nonNullColType == typeof(string) || nonNullColType == typeof(char) || nonNullColType.IsEnum || val is string or char or Enum)
                    {
                        untranslated.Add(new LiveUntranslatedFragment(
                            Expression.Constant(cmp.Column),
                            "Relational string/enum ordering depends on database collation or representation and is evaluated in memory"));
                        return null;
                    }
                }

                var leaf = ReferenceEquals(val, cmp.Value)
                    ? cmp
                    : LiveWhereNode.Compare(cmp.Column, cmp.Operator, val, cmp.ColumnCanBeNull);
                return negated ? LiveWhereNode.Not(leaf) : leaf;
            }

            case LiveWhereIn inNode:
            {
                if (!resolver.TryGetColumnPushdownInfo(inNode.Column, out var propType))
                {
                    untranslated.Add(new LiveUntranslatedFragment(
                        Expression.Constant(inNode.Column),
                        $"Column '{inNode.Column}' is not a direct mapped row property"));
                    return null;
                }

                for (var i = 0; i < inNode.Values.Count; i++)
                {
                    var elem = inNode.Values[i];
                    if (propType is not null && elem is not null)
                    {
                        try
                        {
                            var converted = ConvertValue(elem, propType);
                            if (converted is not null
                                && (propType.IsEnum
                                    || elem is Enum
                                    || Equals(ConvertValue(converted, elem.GetType()), elem)))
                            {
                                elem = converted;
                            }
                        }
#pragma warning disable CA1031
                        catch (Exception)
#pragma warning restore CA1031
                        {
                        }
                    }

                    if ((elem is float f && (float.IsNaN(f) || float.IsInfinity(f)))
                        || (elem is double d && (double.IsNaN(d) || double.IsInfinity(d))))
                    {
                        untranslated.Add(new LiveUntranslatedFragment(
                            Expression.Constant(inNode.Column),
                            "NaN/Infinity floating-point IN values cannot be pushed down safely"));
                        return null;
                    }
                }

                return negated ? LiveWhereNode.Not(inNode) : inNode;
            }

            case LiveWhereString strNode:
            {
                if (!resolver.TryGetColumnPushdownInfo(strNode.Column, out _))
                {
                    untranslated.Add(new LiveUntranslatedFragment(
                        Expression.Constant(strNode.Column),
                        $"Column '{strNode.Column}' is not a direct mapped row property"));
                    return null;
                }

                return negated ? LiveWhereNode.Not(strNode) : strNode;
            }

            default:
                return null;
        }
    }

    internal static bool ContainsParameter(Expression? expression, ParameterExpression target)
    {
        if (expression is null)
        {
            return false;
        }

        var detector = new SingleParamDetector(target);
        detector.Visit(expression);
        return detector.Found;
    }

    internal static bool ContainsAnyParameter(Expression? expression, HashSet<ParameterExpression> targets)
    {
        if (expression is null || targets.Count == 0)
        {
            return false;
        }

        var detector = new MultiParamDetector(targets);
        detector.Visit(expression);
        return detector.Found;
    }

    internal static bool TryEvaluateConstantOrClosure(Expression expression, out object? value) =>
        TryEvaluateValue(expression, null, null, [], out value);

    internal static bool TryEvaluateValue(
        Expression expression,
        IReadOnlyDictionary<Expression, int>? reactiveNodeSlots,
        IReadOnlyDictionary<ParameterExpression, int>? paramSlots,
        object?[] snapshot,
        out object? value)
    {
        try
        {
            value = EvaluateCore(expression, reactiveNodeSlots, paramSlots, snapshot);
            return true;
        }
#pragma warning disable CA1031 // Untranslatable or throwing evaluation falls back conservatively.
        catch (Exception)
#pragma warning restore CA1031
        {
            value = null;
            return false;
        }
    }

    private static object? EvaluateCore(
        Expression expression,
        IReadOnlyDictionary<Expression, int>? reactiveNodeSlots,
        IReadOnlyDictionary<ParameterExpression, int>? paramSlots,
        object?[] snapshot)
    {
        if (reactiveNodeSlots is not null && reactiveNodeSlots.TryGetValue(expression, out var rvSlot))
        {
            return snapshot[rvSlot];
        }

        switch (expression)
        {
            case ConstantExpression constant:
                return constant.Value;

            case ParameterExpression param when paramSlots is not null && paramSlots.TryGetValue(param, out var pSlot):
                return snapshot[pSlot];

            case UnaryExpression { NodeType: ExpressionType.Quote } quote:
                return quote.Operand;

            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert:
            {
                var operand = EvaluateCore(convert.Operand, reactiveNodeSlots, paramSlots, snapshot);
                return IsSpanType(convert.Type) ? operand : ConvertValue(operand, convert.Type);
            }

            case UnaryExpression { NodeType: ExpressionType.TypeAs } typeAs:
            {
                var operand = EvaluateCore(typeAs.Operand, reactiveNodeSlots, paramSlots, snapshot);
                return operand is not null && typeAs.Type.IsInstanceOfType(operand) ? operand : null;
            }

            case MemberExpression member:
            {
                var target = member.Expression is null
                    ? null
                    : EvaluateCore(member.Expression, reactiveNodeSlots, paramSlots, snapshot);
                if (member.Expression is not null && target is null && Nullable.GetUnderlyingType(member.Expression.Type) is not null)
                {
                    return member.Member.Name == "HasValue" ? (object)false : throw new InvalidOperationException("Nullable object must have a value.");
                }

                return member.Member switch
                {
                    FieldInfo field => field.GetValue(target),
                    PropertyInfo prop => target is IReactiveVar rv && prop.Name == nameof(ReactiveVar<int>.Value)
                        ? rv.BoxedValue
                        : prop.GetValue(target),
                    _ => CompileAndEvaluate(expression, reactiveNodeSlots, paramSlots, snapshot),
                };
            }

            case NewArrayExpression { NodeType: ExpressionType.NewArrayInit } newArray:
            {
                var items = new object?[newArray.Expressions.Count];
                for (var i = 0; i < items.Length; i++)
                {
                    items[i] = EvaluateCore(newArray.Expressions[i], reactiveNodeSlots, paramSlots, snapshot);
                }

                return items;
            }

            // Unwrap C# 12+ implicit array/list -> ReadOnlySpan<T> / Span<T> conversions (ref structs cannot be boxed).
            case MethodCallExpression { Method.Name: "op_Implicit" or "AsSpan", Arguments: [var spanSource] } spanCall
                when IsSpanType(spanCall.Type):
                return EvaluateCore(spanSource, reactiveNodeSlots, paramSlots, snapshot);

            default:
                return CompileAndEvaluate(expression, reactiveNodeSlots, paramSlots, snapshot);
        }
    }

    private static bool IsSpanType(Type type) =>
        type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(ReadOnlySpan<>) || type.GetGenericTypeDefinition() == typeof(Span<>));

    internal static bool TryUnwrapSpanSource(Expression expr, out Expression source)
    {
        if (expr is MethodCallExpression { Method.Name: "op_Implicit" or "AsSpan", Arguments: [var arg] } call && IsSpanType(call.Type))
        {
            source = arg;
            return true;
        }

        if (expr is UnaryExpression { NodeType: ExpressionType.Convert, Operand: var op } unary && IsSpanType(unary.Type))
        {
            source = op;
            return true;
        }

        source = expr;
        return false;
    }

    private static object? CompileAndEvaluate(
        Expression expression,
        IReadOnlyDictionary<Expression, int>? reactiveNodeSlots,
        IReadOnlyDictionary<ParameterExpression, int>? paramSlots,
        object?[] snapshot)
    {
        var substituted = new ConstantSubstitutor(reactiveNodeSlots, paramSlots, snapshot).Visit(expression);
        var aotSafe = PreparedPredicate<object>.AotSafeRewriter.Instance.Visit(substituted);
        var boxed = aotSafe.Type.IsValueType ? Expression.Convert(aotSafe, typeof(object)) : aotSafe;
        return Expression.Lambda<Func<object?>>(boxed).Compile()();
    }

    internal static object? ConvertValue(object? value, Type targetType)
    {
        if (value is null)
        {
            return null;
        }

        var nonNullTarget = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (nonNullTarget == typeof(object) || nonNullTarget.IsInstanceOfType(value))
        {
            return value;
        }

        if (nonNullTarget.IsEnum)
        {
            return Enum.ToObject(nonNullTarget, value);
        }

        if (value.GetType().IsEnum && nonNullTarget == Enum.GetUnderlyingType(value.GetType()))
        {
            return Convert.ChangeType(value, nonNullTarget, CultureInfo.InvariantCulture);
        }

        return Convert.ChangeType(value, nonNullTarget, CultureInfo.InvariantCulture);
    }

    private sealed class ConstantSubstitutor(
        IReadOnlyDictionary<Expression, int>? reactiveNodeSlots,
        IReadOnlyDictionary<ParameterExpression, int>? paramSlots,
        object?[] snapshot) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            if (reactiveNodeSlots is not null && reactiveNodeSlots.TryGetValue(node, out var slot))
            {
                return Expression.Constant(snapshot[slot], node.Type);
            }

            return base.VisitMember(node);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (paramSlots is not null && paramSlots.TryGetValue(node, out var slot))
            {
                return Expression.Constant(snapshot[slot], node.Type);
            }

            return base.VisitParameter(node);
        }
    }

    private sealed class SingleParamDetector(ParameterExpression target) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        public override Expression? Visit(Expression? node) => Found ? node : base.Visit(node);

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node == target)
            {
                Found = true;
            }

            return node;
        }
    }

    private sealed class MultiParamDetector(HashSet<ParameterExpression> targets) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        public override Expression? Visit(Expression? node) => Found ? node : base.Visit(node);

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (targets.Contains(node))
            {
                Found = true;
            }

            return node;
        }
    }

    private sealed class TranslationContext<TRow>(
        ParameterExpression rowParam,
        LiveColumnResolver<TRow> resolver,
        IReadOnlyDictionary<Expression, int> reactiveNodeSlots,
        IReadOnlyDictionary<ParameterExpression, int> paramSlots,
        object?[] snapshot,
        List<LiveUntranslatedFragment> untranslated)
        where TRow : notnull
    {
        public LiveWhereNode? TranslateBoolean(Expression expr, bool negated)
        {
            expr = LiveColumnResolver<TRow>.StripConvert(expr);

            // Parameter/closure-only boolean subexpressions fold to their exact runtime truth value!
            // Example: `s.Length == 0 || t.Title.Contains(s)` folds `s.Length == 0` to true/false for the current `s`.
            if (!ContainsParameter(expr, rowParam))
            {
                if (TryEval(expr, out var rawBool) && rawBool is bool b)
                {
                    var effective = negated ? !b : b;
                    return effective ? null : new LiveWhereConstant(false);
                }

                untranslated.Add(new LiveUntranslatedFragment(expr, "Failed to evaluate parameter-only boolean expression"));
                return null;
            }

            switch (expr)
            {
                case UnaryExpression { NodeType: ExpressionType.Not } notExpr:
                    return TranslateBoolean(notExpr.Operand, !negated);

                case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.And } andExpr
                    when andExpr.Type == typeof(bool):
                {
                    if (!negated)
                    {
                        var left = TranslateBoolean(andExpr.Left, negated: false);
                        var right = TranslateBoolean(andExpr.Right, negated: false);
                        return LiveWhereNode.And(left, right);
                    }
                    else
                    {
                        // De Morgan: !(A && B) => !A || !B
                        var left = TranslateBoolean(andExpr.Left, negated: true);
                        var right = TranslateBoolean(andExpr.Right, negated: true);
                        return LiveWhereNode.Or(left, right);
                    }
                }

                case BinaryExpression { NodeType: ExpressionType.OrElse or ExpressionType.Or } orExpr
                    when orExpr.Type == typeof(bool):
                {
                    if (!negated)
                    {
                        var left = TranslateBoolean(orExpr.Left, negated: false);
                        var right = TranslateBoolean(orExpr.Right, negated: false);
                        return LiveWhereNode.Or(left, right);
                    }
                    else
                    {
                        // De Morgan: !(A || B) => !A && !B
                        var left = TranslateBoolean(orExpr.Left, negated: true);
                        var right = TranslateBoolean(orExpr.Right, negated: true);
                        return LiveWhereNode.And(left, right);
                    }
                }

                case ConditionalExpression conditional when conditional.Type == typeof(bool):
                {
                    // If the condition depends only on parameters/constants, translate only the taken branch!
                    if (!ContainsParameter(conditional.Test, rowParam)
                        && TryEval(conditional.Test, out var testVal)
                        && testVal is bool taken)
                    {
                        return TranslateBoolean(taken ? conditional.IfTrue : conditional.IfFalse, negated);
                    }

                    // General boolean conditional (T ? A : B) == (T && A) || (!T && B), when pure.
                    untranslated.Add(new LiveUntranslatedFragment(expr, "Row-dependent conditional ternary cannot be pushed down"));
                    return null;
                }

                case BinaryExpression binary when IsComparisonNodeType(binary.NodeType):
                    return TranslateBinaryComparison(binary, negated);

                case MethodCallExpression call:
                    return TranslateMethodCall(call, negated);

                default:
                {
                    // Nullable<T>.HasValue
                    if (resolver.TryResolveNullableHasValue(expr, rowParam, out var hasValCol))
                    {
                        return negated
                            ? LiveWhereNode.IsNull(hasValCol)
                            : LiveWhereNode.IsNotNull(hasValCol);
                    }

                    // Boolean column shorthand: t => t.Done / t => !t.Done / t => t.NullableBool.Value
                    if (resolver.TryResolveColumnAccess(expr, rowParam, out var boolCol, out var colType, out var canBeNull)
                        && (Nullable.GetUnderlyingType(colType) ?? colType) == typeof(bool))
                    {
                        if (!negated)
                        {
                            return LiveWhereNode.Compare(boolCol, LiveComparisonOperator.Equal, true, canBeNull);
                        }

                        return canBeNull
                            ? LiveWhereNode.Or(
                                LiveWhereNode.IsNull(boolCol),
                                LiveWhereNode.Compare(boolCol, LiveComparisonOperator.Equal, false, canBeNull))
                            : LiveWhereNode.Compare(boolCol, LiveComparisonOperator.Equal, false, columnCanBeNull: false);
                    }

                    untranslated.Add(new LiveUntranslatedFragment(expr, $"Unsupported boolean expression '{expr.NodeType}'"));
                    return null;
                }
            }
        }

        private LiveWhereNode? TranslateBinaryComparison(BinaryExpression binary, bool negated)
        {
            var leftHasRow = ContainsParameter(binary.Left, rowParam);
            var rightHasRow = ContainsParameter(binary.Right, rowParam);

            if (leftHasRow && rightHasRow)
            {
                untranslated.Add(new LiveUntranslatedFragment(binary, "Column-to-column comparisons cannot be pushed down"));
                return null;
            }

            // Boolean equality with literal/param bool: e.g. `(t.Done == false)` or `(expr == true)`
            var rowSide = leftHasRow ? binary.Left : binary.Right;
            var valSide = leftHasRow ? binary.Right : binary.Left;

            if (!resolver.TryResolveColumnAccess(rowSide, rowParam, out var column, out var columnType, out var canBeNull))
            {
                // Special case: `t.Nullable.HasValue == true/false`
                if (binary.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                    && resolver.TryResolveNullableHasValue(rowSide, rowParam, out var hvCol)
                    && TryEval(valSide, out var hvRaw)
                    && hvRaw is bool hvBool)
                {
                    var wantsHasValue = binary.NodeType == ExpressionType.Equal ? hvBool : !hvBool;
                    if (negated)
                    {
                        wantsHasValue = !wantsHasValue;
                    }

                    return wantsHasValue ? LiveWhereNode.IsNotNull(hvCol) : LiveWhereNode.IsNull(hvCol);
                }

                untranslated.Add(new LiveUntranslatedFragment(binary, "Comparison target is not a direct mapped row property"));
                return null;
            }

            if (!TryEval(valSide, out var rawValue))
            {
                untranslated.Add(new LiveUntranslatedFragment(valSide, "Failed to evaluate comparison parameter value"));
                return null;
            }

            var op = MapComparisonOperator(binary.NodeType, reversed: !leftHasRow);
            var normalizedValue = NormalizeScalarForColumn(rawValue, columnType);

            // Guard against NaN/Infinity floats and relational float/double/string/char/enum comparisons.
            if (IsNonFiniteFloat(normalizedValue))
            {
                untranslated.Add(new LiveUntranslatedFragment(binary, "NaN/Infinity floating-point comparisons cannot be pushed down safely"));
                return null;
            }

            var nonNullColType = Nullable.GetUnderlyingType(columnType) ?? columnType;
            if (normalizedValue is not null && op is not (LiveComparisonOperator.Equal or LiveComparisonOperator.NotEqual))
            {
                if (nonNullColType == typeof(float) || nonNullColType == typeof(double))
                {
                    untranslated.Add(new LiveUntranslatedFragment(binary, "Relational floating-point comparisons differ on IEEE 754 NaN values and are evaluated in memory"));
                    return null;
                }

                if (nonNullColType == typeof(string) || nonNullColType == typeof(char) || nonNullColType.IsEnum)
                {
                    untranslated.Add(new LiveUntranslatedFragment(binary, "Relational string/enum ordering depends on database collation or representation and is evaluated in memory"));
                    return null;
                }
            }

            return BuildComparisonWith3VL(column, op, normalizedValue, canBeNull, negated);
        }

        private static LiveWhereNode BuildComparisonWith3VL(
            string column,
            LiveComparisonOperator op,
            object? value,
            bool canBeNull,
            bool negated)
        {
            if (value is null)
            {
                return op switch
                {
                    LiveComparisonOperator.Equal => negated ? LiveWhereNode.IsNotNull(column) : LiveWhereNode.IsNull(column),
                    LiveComparisonOperator.NotEqual => negated ? LiveWhereNode.IsNull(column) : LiveWhereNode.IsNotNull(column),
                    // In C#, lifted `<, <=, >, >=` against `null` always evaluates to `false` (so negated is always `true`).
                    _ => new LiveWhereConstant(negated),
                };
            }

            if (!negated)
            {
                return LiveWhereNode.Compare(column, op, value, canBeNull);
            }

            var inverted = InvertOperator(op);
            if (inverted == LiveComparisonOperator.NotEqual)
            {
                // !(col == nonNull) is `col != nonNull` (LiveWhereComparison carries canBeNull for 3VL SQL rendering).
                return LiveWhereNode.Compare(column, LiveComparisonOperator.NotEqual, value, canBeNull);
            }

            if (inverted == LiveComparisonOperator.Equal)
            {
                // !(col != nonNull) -> when col is null, `null != nonNull` is true, so `!(true)` is false!
                // Therefore `col == nonNull` is exact in both C# and SQL 3VL even for nullable columns!
                return LiveWhereNode.Compare(column, LiveComparisonOperator.Equal, value, canBeNull);
            }

            // Negated relational comparison: e.g. `!(col < 5)`.
            // When `col` is `null` in C#, `null < 5` is `false`, so `!(null < 5)` is `true`!
            var rel = LiveWhereNode.Compare(column, inverted, value, canBeNull);
            return canBeNull ? LiveWhereNode.Or(LiveWhereNode.IsNull(column), rel)! : rel;
        }

        private LiveWhereNode? TranslateMethodCall(MethodCallExpression call, bool negated)
        {
            var method = call.Method;

            // 1. string.IsNullOrEmpty(t.Col)
            if (method.DeclaringType == typeof(string)
                && method.Name == nameof(string.IsNullOrEmpty)
                && call.Arguments is [var strArg]
                && resolver.TryResolveColumnAccess(strArg, rowParam, out var nullEmptyCol, out _, out _))
            {
                return !negated
                    ? LiveWhereNode.Or(
                        LiveWhereNode.IsNull(nullEmptyCol),
                        LiveWhereNode.Compare(nullEmptyCol, LiveComparisonOperator.Equal, string.Empty, columnCanBeNull: true))
                    : LiveWhereNode.And(
                        LiveWhereNode.IsNotNull(nullEmptyCol),
                        LiveWhereNode.Compare(nullEmptyCol, LiveComparisonOperator.NotEqual, string.Empty, columnCanBeNull: false));
            }

            // 2. string instance StartsWith / Contains / EndsWith / Equals
            if (method.DeclaringType == typeof(string)
                && call.Object is { } strObj
                && resolver.TryResolveColumnAccess(strObj, rowParam, out var strCol, out _, out _))
            {
                if (method.Name is nameof(string.StartsWith) or nameof(string.Contains) or nameof(string.EndsWith))
                {
                    if (TryExtractStringPatternAndComparison(call, out var pattern, out var comparison))
                    {
                        var strOp = method.Name switch
                        {
                            nameof(string.StartsWith) => LiveStringOperator.StartsWith,
                            nameof(string.Contains) => LiveStringOperator.Contains,
                            _ => LiveStringOperator.EndsWith,
                        };
                        var matchNode = LiveWhereNode.StringMatch(strCol, strOp, pattern, comparison);
                        // Push negation as NOT <match> (without IS NULL OR): null.StartsWith(...) throws in C#,
                        // so SQL NULL rows must stay out of the snapshot rather than reaching the compiled call.
                        return !negated ? matchNode : LiveWhereNode.Not(matchNode);
                    }
                }
                else if (method.Name == nameof(string.Equals) && call.Arguments.Count is 1 or 2)
                {
                    if (!ContainsParameter(call.Arguments[0], rowParam) && TryEval(call.Arguments[0], out var eqTarget))
                    {
                        var comparison = StringComparison.Ordinal;
                        if (call.Arguments.Count == 2)
                        {
                            if (ContainsParameter(call.Arguments[1], rowParam)
                                || !TryEval(call.Arguments[1], out var cmpObj)
                                || cmpObj is not StringComparison sc)
                            {
                                untranslated.Add(new LiveUntranslatedFragment(call, "Dynamic StringComparison cannot be pushed down"));
                                return null;
                            }

                            comparison = sc;
                        }

                        if (eqTarget is string eqStr)
                        {
                            if (comparison == StringComparison.Ordinal)
                            {
                                // Instance call throws on null receiver, so pass canBeNull: false to keep NULLs out of != snapshots.
                                return BuildComparisonWith3VL(strCol, LiveComparisonOperator.Equal, eqStr, canBeNull: false, negated);
                            }

                            var strEq = LiveWhereNode.StringMatch(strCol, LiveStringOperator.Equals, eqStr, comparison);
                            return !negated ? strEq : LiveWhereNode.Not(strEq);
                        }
                    }
                }
            }

            // 3. Static string.Equals(a, b[, StringComparison]) or object.Equals(a, b)
            if (call.Object is null
                && method.Name == nameof(object.Equals)
                && (method.DeclaringType == typeof(string) || method.DeclaringType == typeof(object))
                && call.Arguments.Count is 2 or 3)
            {
                var aHasRow = ContainsParameter(call.Arguments[0], rowParam);
                var bHasRow = ContainsParameter(call.Arguments[1], rowParam);
                if (aHasRow ^ bHasRow)
                {
                    var colExpr = aHasRow ? call.Arguments[0] : call.Arguments[1];
                    var valExpr = aHasRow ? call.Arguments[1] : call.Arguments[0];
                    if (resolver.TryResolveColumnAccess(colExpr, rowParam, out var eqCol, out var eqColType, out var eqCanBeNull)
                        && TryEval(valExpr, out var eqVal))
                    {
                        var comparison = StringComparison.Ordinal;
                        if (call.Arguments.Count == 3)
                        {
                            if (ContainsParameter(call.Arguments[2], rowParam)
                                || !TryEval(call.Arguments[2], out var cmpObj)
                                || cmpObj is not StringComparison sc)
                            {
                                untranslated.Add(new LiveUntranslatedFragment(call, "Dynamic StringComparison cannot be pushed down"));
                                return null;
                            }

                            comparison = sc;
                        }

                        var norm = NormalizeScalarForColumn(eqVal, eqColType);
                        if (IsNonFiniteFloat(norm))
                        {
                            untranslated.Add(new LiveUntranslatedFragment(call, "NaN/Infinity floating-point Equals cannot be pushed down safely"));
                            return null;
                        }

                        if (norm is string s && comparison != StringComparison.Ordinal)
                        {
                            var strEq = LiveWhereNode.StringMatch(eqCol, LiveStringOperator.Equals, s, comparison);
                            return !negated
                                ? strEq
                                : (eqCanBeNull ? LiveWhereNode.Or(LiveWhereNode.IsNull(eqCol), LiveWhereNode.Not(strEq)) : LiveWhereNode.Not(strEq));
                        }

                        return BuildComparisonWith3VL(eqCol, LiveComparisonOperator.Equal, norm, eqCanBeNull, negated);
                    }
                }
            }

            // 4. Instance value.Equals(other): e.g. t.Id.Equals(guid) or guid.Equals(t.Id)
            if (call.Object is not null
                && method.Name == nameof(object.Equals)
                && call.Arguments is [var singleEqArg])
            {
                var objHasRow = ContainsParameter(call.Object, rowParam);
                var argHasRow = ContainsParameter(singleEqArg, rowParam);
                if (objHasRow ^ argHasRow)
                {
                    var colExpr = objHasRow ? call.Object : singleEqArg;
                    var valExpr = objHasRow ? singleEqArg : call.Object;
                    if (resolver.TryResolveColumnAccess(colExpr, rowParam, out var eqCol, out var eqColType, out var eqCanBeNull)
                        && (Nullable.GetUnderlyingType(eqColType) ?? eqColType) != typeof(string)
                        && TryEval(valExpr, out var eqVal))
                    {
                        // Avoid translating reference-type receiver `.Equals(null)` or `((object?)null).Equals(t.Col)` which throw NRE in C#.
                        var receiverIsRef = !call.Object.Type.IsValueType;
                        if (!(receiverIsRef && eqVal is null))
                        {
                            var norm = NormalizeScalarForColumn(eqVal, eqColType);
                            if (!IsNonFiniteFloat(norm))
                            {
                                var effectiveCanBeNull = objHasRow && receiverIsRef ? false : eqCanBeNull;
                                return BuildComparisonWith3VL(eqCol, LiveComparisonOperator.Equal, norm, effectiveCanBeNull, negated);
                            }
                        }
                    }
                }
            }

            // 5. Collection / Enumerable / MemoryExtensions Contains (`ids.Contains(t.Col)`)
            if (method.Name == nameof(Enumerable.Contains) && TryTranslateCollectionContains(call, negated, out var containsNode, out var handledContains))
            {
                if (handledContains)
                {
                    return containsNode;
                }
            }

            untranslated.Add(new LiveUntranslatedFragment(call, $"Method '{method.DeclaringType?.Name}.{method.Name}' cannot be pushed down"));
            return null;
        }

        private bool TryExtractStringPatternAndComparison(
            MethodCallExpression call,
            out string pattern,
            out StringComparison comparison)
        {
            pattern = string.Empty;
            comparison = call.Method.Name == nameof(string.Contains)
                ? StringComparison.Ordinal
                : StringComparison.CurrentCulture;

            if (call.Arguments.Count is not (1 or 2) || ContainsParameter(call.Arguments[0], rowParam))
            {
                return false;
            }

            if (!TryEval(call.Arguments[0], out var rawPattern) || rawPattern is null)
            {
                return false;
            }

            if (rawPattern is string s)
            {
                pattern = s;
            }
            else if (rawPattern is char c)
            {
                pattern = c.ToString();
                if (call.Arguments.Count == 1)
                {
                    // string.StartsWith(char) / EndsWith(char) / Contains(char) in .NET all use Ordinal comparison!
                    comparison = StringComparison.Ordinal;
                }
            }
            else
            {
                return false;
            }

            if (call.Arguments.Count == 2)
            {
                if (ContainsParameter(call.Arguments[1], rowParam)
                    || !TryEval(call.Arguments[1], out var rawCmp)
                    || rawCmp is not StringComparison sc)
                {
                    return false;
                }

                comparison = sc;
            }

            return true;
        }

        private bool TryTranslateCollectionContains(
            MethodCallExpression call,
            bool negated,
            out LiveWhereNode? result,
            out bool handled)
        {
            result = null;
            handled = false;

            Expression? collectionExpr = null;
            Expression? itemExpr = null;

            if (call.Object is not null && call.Arguments.Count == 1 && call.Object.Type != typeof(string))
            {
                // Instance `list.Contains(t.Col)`
                collectionExpr = call.Object;
                itemExpr = call.Arguments[0];
            }
            else if (call.Object is null && call.Arguments.Count is 2 or 3)
            {
                // Static `Enumerable.Contains(source, item[, comparer])` or `MemoryExtensions.Contains(span, item[, comparer])`
                if (call.Arguments.Count == 3)
                {
                    if (ContainsParameter(call.Arguments[2], rowParam)
                        || !TryEval(call.Arguments[2], out var cmp)
                        || cmp is not null)
                    {
                        // Custom IEqualityComparer may have case-insensitive or custom semantics; broaden conservatively.
                        return false;
                    }
                }

                collectionExpr = call.Arguments[0];
                itemExpr = call.Arguments[1];
            }

            if (collectionExpr is null
                || itemExpr is null
                || ContainsParameter(collectionExpr, rowParam)
                || !resolver.TryResolveColumnAccess(itemExpr, rowParam, out var column, out var columnType, out var canBeNull))
            {
                return false;
            }

            if (!TryEval(collectionExpr, out var evaluatedCollection) || evaluatedCollection is null or string || evaluatedCollection is not IEnumerable enumerable)
            {
                return false;
            }

            var nonNullValues = new List<object>();
            var hasNull = false;
            foreach (var element in enumerable)
            {
                var norm = NormalizeScalarForColumn(element, columnType);
                if (norm is null)
                {
                    hasNull = true;
                }
                else if (norm is float f && (float.IsNaN(f) || float.IsInfinity(f)))
                {
                    return false;
                }
                else if (norm is double d && (double.IsNaN(d) || double.IsInfinity(d)))
                {
                    return false;
                }
                else if (!ContainsScalar(nonNullValues, norm))
                {
                    nonNullValues.Add(norm);
                }
            }

            handled = true;
            if (!negated)
            {
                if (nonNullValues.Count == 0 && !hasNull)
                {
                    // `[].Contains(t.Col)` -> empty IN list (always false).
                    result = new LiveWhereConstant(false);
                    return true;
                }

                if (nonNullValues.Count == 0 && hasNull)
                {
                    result = LiveWhereNode.IsNull(column);
                    return true;
                }

                var inNode = LiveWhereNode.In(column, nonNullValues);
                result = hasNull ? LiveWhereNode.Or(inNode, LiveWhereNode.IsNull(column)) : inNode;
                return true;
            }
            else
            {
                // Negated `!collection.Contains(t.Col)` with exact 3-valued logic:
                if (hasNull)
                {
                    // `null` is in the collection, so `null` rows must NOT match!
                    var notNull = LiveWhereNode.IsNotNull(column);
                    result = nonNullValues.Count == 0
                        ? notNull
                        : LiveWhereNode.And(notNull, LiveWhereNode.Not(LiveWhereNode.In(column, nonNullValues)));
                    return true;
                }

                if (nonNullValues.Count == 0)
                {
                    // `![].Contains(t.Col)` is unconditionally true!
                    result = null;
                    return true;
                }

                var notIn = LiveWhereNode.Not(LiveWhereNode.In(column, nonNullValues));
                result = canBeNull ? LiveWhereNode.Or(LiveWhereNode.IsNull(column), notIn) : notIn;
                return true;
            }
        }

        private static bool ContainsScalar(List<object> list, object candidate)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (LiveWhereNode.ScalarEquals(list[i], candidate))
                {
                    return true;
                }
            }

            return false;
        }

        private static object? NormalizeScalarForColumn(object? rawValue, Type columnType)
        {
            if (rawValue is null)
            {
                return null;
            }

            try
            {
                return ConvertValue(rawValue, columnType);
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
                return rawValue;
            }
        }

        private bool TryEval(Expression expr, out object? value) =>
            TryEvaluateValue(expr, reactiveNodeSlots, paramSlots, snapshot, out value);

        private static bool IsNonFiniteFloat(object? value) =>
            (value is float f && (float.IsNaN(f) || float.IsInfinity(f)))
            || (value is double d && (double.IsNaN(d) || double.IsInfinity(d)));

        private static bool IsComparisonNodeType(ExpressionType nodeType) =>
            nodeType is ExpressionType.Equal
                or ExpressionType.NotEqual
                or ExpressionType.LessThan
                or ExpressionType.LessThanOrEqual
                or ExpressionType.GreaterThan
                or ExpressionType.GreaterThanOrEqual;

        private static LiveComparisonOperator MapComparisonOperator(ExpressionType nodeType, bool reversed) =>
            (nodeType, reversed) switch
            {
                (ExpressionType.Equal, _) => LiveComparisonOperator.Equal,
                (ExpressionType.NotEqual, _) => LiveComparisonOperator.NotEqual,
                (ExpressionType.LessThan, false) => LiveComparisonOperator.LessThan,
                (ExpressionType.LessThan, true) => LiveComparisonOperator.GreaterThan,
                (ExpressionType.LessThanOrEqual, false) => LiveComparisonOperator.LessThanOrEqual,
                (ExpressionType.LessThanOrEqual, true) => LiveComparisonOperator.GreaterThanOrEqual,
                (ExpressionType.GreaterThan, false) => LiveComparisonOperator.GreaterThan,
                (ExpressionType.GreaterThan, true) => LiveComparisonOperator.LessThan,
                (ExpressionType.GreaterThanOrEqual, false) => LiveComparisonOperator.GreaterThanOrEqual,
                (ExpressionType.GreaterThanOrEqual, true) => LiveComparisonOperator.LessThanOrEqual,
                _ => throw new ArgumentOutOfRangeException(nameof(nodeType)),
            };

        private static LiveComparisonOperator InvertOperator(LiveComparisonOperator op) =>
            op switch
            {
                LiveComparisonOperator.Equal => LiveComparisonOperator.NotEqual,
                LiveComparisonOperator.NotEqual => LiveComparisonOperator.Equal,
                LiveComparisonOperator.LessThan => LiveComparisonOperator.GreaterThanOrEqual,
                LiveComparisonOperator.LessThanOrEqual => LiveComparisonOperator.GreaterThan,
                LiveComparisonOperator.GreaterThan => LiveComparisonOperator.LessThanOrEqual,
                LiveComparisonOperator.GreaterThanOrEqual => LiveComparisonOperator.LessThan,
                _ => throw new ArgumentOutOfRangeException(nameof(op)),
            };
    }
}

/// <summary>
/// Evaluates a <see cref="LiveSubset"/> in memory against a sequence of rows (used by <see cref="Testing.InMemoryLiveSync{TRow, TKey}"/>).
/// </summary>
internal static class LiveSubsetEvaluator
{
    public static IReadOnlyList<TRow> Evaluate<TRow>(
        IEnumerable<TRow> source,
        LiveSubset subset,
        LiveColumnResolver<TRow> resolver,
        IComparer<TRow>? tieBreaker = null)
        where TRow : notnull
    {
        IEnumerable<TRow> query = source;
        if (subset.Where is { } where)
        {
            query = query.Where(row => EvaluateNode(row, where, resolver));
        }

        if (subset.OrderBy.Count > 0)
        {
            var comparer = Comparer<TRow>.Create((a, b) =>
            {
                var cmp = CompareOrder(a, b, subset.OrderBy, resolver, out _);
                return cmp != 0 || tieBreaker is null ? cmp : tieBreaker.Compare(a, b);
            });
            query = query.OrderBy(static r => r, comparer);
        }
        else if (tieBreaker is not null && (subset.Limit.HasValue || subset.Offset is > 0))
        {
            query = query.OrderBy(static r => r, tieBreaker);
        }

        if (subset.Offset is > 0)
        {
            query = query.Skip(subset.Offset.Value);
        }

        if (subset.Limit is { } limit)
        {
            query = query.Take(limit);
        }

        return [.. query];
    }

    public static bool EvaluateNode<TRow>(TRow row, LiveWhereNode node, LiveColumnResolver<TRow> resolver)
        where TRow : notnull =>
        EvaluateNode3VL(row, node, resolver, negated: false) == true;

    public static int CompareOrder<TRow>(
        TRow a,
        TRow b,
        IReadOnlyList<LiveOrderClause> orderBy,
        LiveColumnResolver<TRow> resolver,
        out bool anyUnresolvedColumn)
        where TRow : notnull
    {
        anyUnresolvedColumn = false;
        for (var i = 0; i < orderBy.Count; i++)
        {
            var clause = orderBy[i];
            var foundA = resolver.TryGetColumnValue(a, clause.Column, out var valA);
            var foundB = resolver.TryGetColumnValue(b, clause.Column, out var valB);
            if (!foundA || !foundB)
            {
                anyUnresolvedColumn = true;
                continue;
            }

            var cmp = BoxedComparableComparer.Instance.Compare(valA, valB);
            if (cmp != 0)
            {
                return clause.Direction == LiveSortDirection.Descending ? -cmp : cmp;
            }
        }

        return 0;
    }

    private static bool? EvaluateNode3VL<TRow>(
        TRow row,
        LiveWhereNode node,
        LiveColumnResolver<TRow> resolver,
        bool negated)
        where TRow : notnull
    {
        switch (node)
        {
            case LiveWhereConstant c:
                return negated ? !c.Value : c.Value;

            case LiveWhereNot not:
                return EvaluateNode3VL(row, not.Operand, resolver, !negated);

            case LiveWhereAnd and:
            {
                // Push negation down via Kleene De Morgan: !(A && B) === (!A) || (!B) so unresolved leaf columns are
                // always evaluated in positive monotone position and broaden conservatively to true instead of narrowing.
                if (negated)
                {
                    return EvaluateDisjunction3VL(row, and.Clauses, resolver, negated: true);
                }

                return EvaluateConjunction3VL(row, and.Clauses, resolver, negated: false);
            }

            case LiveWhereOr or:
            {
                // Kleene De Morgan: !(A || B) === (!A) && (!B).
                if (negated)
                {
                    return EvaluateConjunction3VL(row, or.Clauses, resolver, negated: true);
                }

                return EvaluateDisjunction3VL(row, or.Clauses, resolver, negated: false);
            }

            case LiveWhereIsNull isNull:
            {
                // Conservatively return true in NNF position if column cannot be resolved so we never narrow.
                if (!resolver.TryGetColumnValue(row, isNull.Column, out var nullVal))
                {
                    return true;
                }

                var isNullResult = nullVal is null;
                return negated ? !isNullResult : isNullResult;
            }

            case LiveWhereComparison cmp:
            {
                if (!resolver.TryGetColumnValue(row, cmp.Column, out var actual))
                {
                    return true;
                }

                if (actual is null)
                {
                    return cmp.Operator == LiveComparisonOperator.NotEqual && cmp.ColumnCanBeNull
                        ? !negated
                        : null;
                }

                if (TryEvaluateFloatingPointComparison(actual, cmp.Value, cmp.Operator, out var fpResult))
                {
                    return negated ? !fpResult : fpResult;
                }

                if (cmp.Operator == LiveComparisonOperator.Equal)
                {
                    var eq = ScalarCompareEquals(actual, cmp.Value);
                    return negated ? !eq : eq;
                }

                if (cmp.Operator == LiveComparisonOperator.NotEqual)
                {
                    var neq = !ScalarCompareEquals(actual, cmp.Value);
                    return negated ? !neq : neq;
                }

                var c = CompareBoxed(actual, cmp.Value);
                var cmpResult = cmp.Operator switch
                {
                    LiveComparisonOperator.LessThan => c < 0,
                    LiveComparisonOperator.LessThanOrEqual => c <= 0,
                    LiveComparisonOperator.GreaterThan => c > 0,
                    LiveComparisonOperator.GreaterThanOrEqual => c >= 0,
                    _ => true,
                };
                return negated ? !cmpResult : cmpResult;
            }

            case LiveWhereIn inNode:
            {
                if (!resolver.TryGetColumnValue(row, inNode.Column, out var actual))
                {
                    return true;
                }

                if (actual is null)
                {
                    return null;
                }

                var matched = false;
                for (var i = 0; i < inNode.Values.Count; i++)
                {
                    if (ScalarCompareEquals(actual, inNode.Values[i]))
                    {
                        matched = true;
                        break;
                    }
                }

                return negated ? !matched : matched;
            }

            case LiveWhereString strNode:
            {
                if (!resolver.TryGetColumnValue(row, strNode.Column, out var rawStr))
                {
                    return true;
                }

                if (rawStr is not string s)
                {
                    return null;
                }

                var strResult = strNode.Operator switch
                {
                    LiveStringOperator.StartsWith => s.StartsWith(strNode.Value, strNode.Comparison),
                    LiveStringOperator.Contains => s.Contains(strNode.Value, strNode.Comparison),
                    LiveStringOperator.EndsWith => s.EndsWith(strNode.Value, strNode.Comparison),
                    LiveStringOperator.Equals => string.Equals(s, strNode.Value, strNode.Comparison),
                    _ => true,
                };
                return negated ? !strResult : strResult;
            }

            default:
                return true;
        }
    }

    private static bool? EvaluateConjunction3VL<TRow>(
        TRow row,
        IReadOnlyList<LiveWhereNode> clauses,
        LiveColumnResolver<TRow> resolver,
        bool negated)
        where TRow : notnull
    {
        var sawUnknown = false;
        for (var i = 0; i < clauses.Count; i++)
        {
            var res = EvaluateNode3VL(row, clauses[i], resolver, negated);
            if (res == false)
            {
                return false;
            }

            if (res is null)
            {
                sawUnknown = true;
            }
        }

        return sawUnknown ? null : true;
    }

    private static bool? EvaluateDisjunction3VL<TRow>(
        TRow row,
        IReadOnlyList<LiveWhereNode> clauses,
        LiveColumnResolver<TRow> resolver,
        bool negated)
        where TRow : notnull
    {
        var sawUnknown = false;
        for (var i = 0; i < clauses.Count; i++)
        {
            var res = EvaluateNode3VL(row, clauses[i], resolver, negated);
            if (res == true)
            {
                return true;
            }

            if (res is null)
            {
                sawUnknown = true;
            }
        }

        return sawUnknown ? null : false;
    }

    private static bool TryEvaluateFloatingPointComparison(
        object actual,
        object expected,
        LiveComparisonOperator op,
        out bool result)
    {
        try
        {
            if (actual is double || expected is double)
            {
                var ad = actual is double d1 ? d1 : Convert.ToDouble(actual, CultureInfo.InvariantCulture);
                var bd = expected is double d2 ? d2 : Convert.ToDouble(expected, CultureInfo.InvariantCulture);
                result = op switch
                {
                    LiveComparisonOperator.Equal => ad == bd,
                    LiveComparisonOperator.NotEqual => ad != bd,
                    LiveComparisonOperator.LessThan => ad < bd,
                    LiveComparisonOperator.LessThanOrEqual => ad <= bd,
                    LiveComparisonOperator.GreaterThan => ad > bd,
                    LiveComparisonOperator.GreaterThanOrEqual => ad >= bd,
                    _ => true,
                };
                return true;
            }

            if (actual is float || expected is float)
            {
                var af = actual is float f1 ? f1 : Convert.ToSingle(actual, CultureInfo.InvariantCulture);
                var bf = expected is float f2 ? f2 : Convert.ToSingle(expected, CultureInfo.InvariantCulture);
                result = op switch
                {
                    LiveComparisonOperator.Equal => af == bf,
                    LiveComparisonOperator.NotEqual => af != bf,
                    LiveComparisonOperator.LessThan => af < bf,
                    LiveComparisonOperator.LessThanOrEqual => af <= bf,
                    LiveComparisonOperator.GreaterThan => af > bf,
                    LiveComparisonOperator.GreaterThanOrEqual => af >= bd_f(bf),
                    _ => true,
                };
                return true;
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        result = false;
        return false;

        static float bd_f(float v) => v;
    }

    private static bool ScalarCompareEquals(object actual, object expected)
    {
        if (TryEvaluateFloatingPointComparison(actual, expected, LiveComparisonOperator.Equal, out var fpEq))
        {
            return fpEq;
        }

        if (actual.GetType() == expected.GetType())
        {
            return actual.Equals(expected);
        }

        try
        {
            var converted = LiveSubsetTranslator.ConvertValue(expected, actual.GetType());
            if (!actual.Equals(converted))
            {
                return false;
            }

            if (actual is Enum || expected is Enum)
            {
                return true;
            }

            return Equals(LiveSubsetTranslator.ConvertValue(converted, expected.GetType()), expected);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return actual.Equals(expected);
        }
    }

    private static int CompareBoxed(object a, object b)
    {
        if (a.GetType() != b.GetType())
        {
            b = LiveSubsetTranslator.ConvertValue(b, a.GetType()) ?? b;
        }

        return ((IComparable)a).CompareTo(b);
    }

    private sealed class BoxedComparableComparer : IComparer<object?>
    {
        public static BoxedComparableComparer Instance { get; } = new();

        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            return CompareBoxed(x, y);
        }
    }
}
