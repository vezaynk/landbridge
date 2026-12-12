using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace LiveSet.Blazor.Analyzers;

/// <summary>
/// Reports <c>LIVESET001</c> when a <c>UseLiveQuery</c>, <c>UseLiveRow</c> or <c>UseLiveValue</c> hook argument captures an untracked
/// non-reactive value without wrapping it in <c>UseReactiveVar</c> or listing it in <c>dependencies</c>.
/// </summary>
/// <remarks>
/// <para>
/// Scope. A member holding a value that <c>dependencies</c> cannot rebuild (a stream built before
/// <c>SetParametersAsync</c> applies the parameters, or one not re-evaluated on rebuild) is reported only when the analyzer
/// can see that nothing replaced it before the read. Where the data flow is uncertain it stays silent. It does not track:
/// </para>
/// <list type="bullet">
/// <item>Values. Any write to the member, in any form (assignment, deconstruction, <c>out</c>/<c>ref</c> argument, a write
/// through a ref whose storage may be the member, a setter), that may run before the read replaces the stale value,
/// whatever it stores: one in the reading function before the read or in a loop around it, or one in code invoked there. An
/// <c>await</c> in a function that has been entered (not one only declared or referenced as a method group), a delegate
/// call or an overridable member counts as such a write. A ref only returned, or a ref-returning member read by value, does
/// not. A write keeps it only when the value stored is provably the member itself or a LiveSet query over it
/// on this instance (<c>m = m</c>, <c>m = (c ? this : this).m</c>, <c>m = m.Where(…)</c>, <c>m = m?.Where(…)</c>,
/// <c>m ??= m</c>, <c>m = m ?? m</c>, <c>Slot = Get()</c> where both return <c>ref m</c>, <c>(m, n) = (m, 1)</c>); storage
/// and values are resolved on the operation tree, partial members through their implementation, not traced through locals
/// (<c>var s = m; m = s;</c> counts as a fresh write). A property access enters only the accessor it runs, an event
/// <c>+=</c>/<c>-=</c> only <c>add</c>/<c>remove</c>; nothing in a body only referenced (a method group) counts as run,
/// including the calls it makes.</item>
/// <item>Values it cannot see stored: an indexer, a method result or getter, a computed or overridable property, a component
/// parameter. These are unknown, so silent.</item>
/// <item>Iteration counts. A loop body is taken to run at least once (unless its condition is the constant <c>false</c>).</item>
/// <item><c>goto</c> and labels. One in the own body (not a nested function) of <c>SetParametersAsync</c>, of a helper it runs,
/// or of the function around a read, bails the analysis to silence.</item>
/// <item>Constructor overloads. The implicit <c>base()</c> of a declared constructor is bound by the compiler; for an
/// undeclared constructor only an accessible parameterless base constructor is known to be chosen, and otherwise the chain is
/// unknown, so a hook is not taken to run through it.</item>
/// </list>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ExhaustiveDependenciesAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for untracked reactive dependencies in live query/value factories.</summary>
    public const string DiagnosticId = "LIVESET001";

    /// <summary>Descriptor for <c>LIVESET001</c>.</summary>
    public static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Untracked reactive dependency in live query",
        messageFormat: "Live query captures '{0}' without tracking it; wrap it in UseReactiveVar(...) for incremental updates or pass it in 'dependencies' to rebuild when it changes",
        category: "LiveSet.Blazor",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Factory lambdas passed to UseLiveQuery and UseLiveValue run once per call site unless 'dependencies' changes. Wrap reactive inputs in UseReactiveVar(...) or pass them in 'dependencies'.");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        // Razor components compile into source-generated .razor.g.cs files with #line mappings back to .razor.
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static startContext =>
        {
            var known = KnownSymbols.TryCreate(startContext.Compilation);
            if (known is null)
            {
                return;
            }

            startContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, known),
                OperationKind.Invocation);
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, KnownSymbols known)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var targetMethod = invocation.TargetMethod;
        if (targetMethod.Name is not ("UseLiveQuery" or "UseLiveValue" or "UseLiveRow"))
        {
            return;
        }

        if (!known.IsHookHost(targetMethod.ContainingType) ||
            known.IsHookHost(context.ContainingSymbol?.ContainingType))
        {
            return;
        }

        var inspectedArgs = FindInspectedArguments(invocation);
        if (inspectedArgs.Count == 0)
        {
            return;
        }

        var dependencyPaths = ExtractDependencies(invocation, known, context);
        var lifecycle = BuildLifecycleContext(invocation, inspectedArgs, known, context);
        var reportedPaths = new HashSet<CapturePath>();
        var visitedMethods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var visitedLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var visitedMembers = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        foreach (var arg in inspectedArgs)
        {
            WalkOperation(
                arg.Value,
                scopeMethod: null,
                locationOverride: null,
                parameterSubstitutions: null,
                invocation,
                lifecycle,
                known,
                dependencyPaths,
                reportedPaths,
                visitedMethods,
                visitedLocals,
                visitedMembers,
                context,
                staleComponentParameters: lifecycle.IsStaleParameterOperation(invocation));
        }
    }

    private static List<IArgumentOperation> FindInspectedArguments(IInvocationOperation invocation)
    {
        var results = new List<IArgumentOperation>(capacity: 3);
        var methodName = invocation.TargetMethod.Name;
        foreach (var argument in invocation.Arguments)
        {
            if (argument.ArgumentKind == ArgumentKind.DefaultValue)
            {
                continue;
            }

            var paramName = argument.Parameter?.Name;
            if (methodName == "UseLiveQuery" && paramName is "query" or "pipeline" or "waitFor" or "order" or "comparer")
            {
                results.Add(argument);
            }
            else if (methodName == "UseLiveValue" && paramName is "value" or "initial")
            {
                results.Add(argument);
            }
            else if (methodName == "UseLiveRow" && paramName == "comparer")
            {
                results.Add(argument);
            }
        }

        return results;
    }

    private static List<CapturePath> ExtractDependencies(IInvocationOperation invocation, KnownSymbols known, OperationAnalysisContext context)
    {
        var paths = new List<CapturePath>();
        foreach (var argument in invocation.Arguments)
        {
            if (argument.ArgumentKind == ArgumentKind.DefaultValue)
            {
                continue;
            }

            if (argument.Parameter?.Name is "dependencies" or "limit" or "table" or "rowKey")
            {
                CollectDependencyPaths(argument.Value, invocation, known, context, paths);
            }
        }

        return paths;
    }

    private static void CollectDependencyPaths(
        IOperation? operation,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<CapturePath> results)
    {
        var current = UnwrapValueConversions(operation);
        if (current is null || (current.ConstantValue.HasValue && current.ConstantValue.Value is null))
        {
            return;
        }

        switch (current)
        {
            case ITupleOperation tuple:
                foreach (var element in tuple.Elements)
                {
                    CollectDependencyPaths(element, rootInvocation, known, context, results);
                }

                return;

            case IAnonymousObjectCreationOperation anonymousObject:
                foreach (var initializer in anonymousObject.Initializers)
                {
                    if (initializer is ISimpleAssignmentOperation assignment)
                    {
                        CollectDependencyPaths(assignment.Value, rootInvocation, known, context, results);
                    }
                    else
                    {
                        CollectDependencyPaths(initializer, rootInvocation, known, context, results);
                    }
                }

                return;

            case IObjectCreationOperation objectCreation when KnownSymbols.IsTupleConstruction(objectCreation.Type):
                foreach (var arg in objectCreation.Arguments)
                {
                    CollectDependencyPaths(arg.Value, rootInvocation, known, context, results);
                }

                return;

            case IInvocationOperation tupleCreate when known.IsTupleFactoryMethod(tupleCreate.TargetMethod):
                foreach (var arg in tupleCreate.Arguments)
                {
                    CollectDependencyPaths(arg.Value, rootInvocation, known, context, results);
                }

                return;

            case IConditionalAccessOperation conditionalAccess:
                CollectDependencyPaths(conditionalAccess.WhenNotNull, rootInvocation, known, context, results);
                return;

            default:
                if (TryExtractMemberChain(current, scopeMethod: null, parameterSubstitutions: null, rootInvocation, known, context.Compilation, out var chain, out _, out _, context.CancellationToken))
                {
                    results.Add(new CapturePath(chain));
                    if (chain.Length == 1 &&
                        chain[0] is ILocalSymbol depLocal &&
                        TryGetSingleAssignedLocalExpression(depLocal, rootInvocation.SemanticModel, context.Compilation, out var localRhs, context.CancellationToken))
                    {
                        CollectDependencyPaths(localRhs, rootInvocation, known, context, results);
                    }

                    return;
                }

                // A single-dependency computed value (e.g. ProjectId + 1, -Direction, ProjectId ?? 0) changes whenever
                // that input changes, so treat that sole input path as covered.
                var innerCandidates = new HashSet<CapturePath>();
                CollectCandidateChainsInExpression(current, rootInvocation, known, context.Compilation, innerCandidates, context.CancellationToken);
                if (innerCandidates.Count == 1)
                {
                    foreach (var single in innerCandidates)
                    {
                        results.Add(single);
                    }
                }

                return;
        }
    }

    private static void CollectCandidateChainsInExpression(
        IOperation? node,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        Compilation compilation,
        HashSet<CapturePath> candidates,
        CancellationToken cancellationToken)
    {
        if (node is null || node.ConstantValue.HasValue || node is INameOfOperation or ITypeOfOperation or ISizeOfOperation)
        {
            return;
        }

        if (node is IInvocationOperation pvCall &&
            TryMatchParameterViewLookup(pvCall, GetEnclosingComponentType(rootInvocation), out var pvProp) &&
            pvProp is not null)
        {
            candidates.Add(new CapturePath(ImmutableArray.Create<ISymbol>(pvProp)));
            if (pvCall.TargetMethod.Name == "GetValueOrDefault" && pvCall.Arguments.Length == 2)
            {
                CollectCandidateChainsInExpression(pvCall.Arguments[1].Value, rootInvocation, known, compilation, candidates, cancellationToken);
            }

            return;
        }

        if (node is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IPropertyReferenceOperation)
        {
            if (!IsPrefixOfLargerMemberChain(node) &&
                TryExtractMemberChain(node, scopeMethod: null, parameterSubstitutions: null, rootInvocation, known, compilation, out var chain, out _, out _, cancellationToken) &&
                !known.IsExemptChain(chain))
            {
                candidates.Add(new CapturePath(chain));
            }
        }

        foreach (var child in node.ChildOperations)
        {
            CollectCandidateChainsInExpression(child, rootInvocation, known, compilation, candidates, cancellationToken);
        }
    }

    private static void WalkOperation(
        IOperation? operation,
        IMethodSymbol? scopeMethod,
        Location? locationOverride,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        List<CapturePath> dependencyPaths,
        HashSet<CapturePath> reportedPaths,
        HashSet<IMethodSymbol> visitedMethods,
        HashSet<ILocalSymbol> visitedLocals,
        HashSet<ISymbol> visitedMembers,
        OperationAnalysisContext context,
        bool staleComponentParameters = false)
    {
        if (operation is null)
        {
            return;
        }

        context.CancellationToken.ThrowIfCancellationRequested();

        if (operation.ConstantValue.HasValue ||
            operation is INameOfOperation or ITypeOfOperation or ISizeOfOperation)
        {
            return;
        }

        if (operation is IAnonymousFunctionOperation anonymousFunc)
        {
            WalkOperation(
                anonymousFunc.Body,
                scopeMethod ?? anonymousFunc.Symbol,
                locationOverride,
                parameterSubstitutions,
                rootInvocation,
                lifecycle,
                known,
                dependencyPaths,
                reportedPaths,
                visitedMethods,
                visitedLocals,
                visitedMembers,
                context,
                staleComponentParameters);
            return;
        }

        if (operation is IInvocationOperation pvLookupCall &&
            TryMatchParameterViewLookup(pvLookupCall, GetEnclosingComponentType(rootInvocation) ?? context.ContainingSymbol?.ContainingType, out var pvMatchedProp) &&
            pvMatchedProp is not null)
        {
            var pvChain = ImmutableArray.Create<ISymbol>(pvMatchedProp);
            if (!known.IsExemptChain(pvChain) &&
                !IsSatisfiedByDependencies(pvChain, dependencyPaths, rootInvocation, context.Compilation, known, depth: 0, context.CancellationToken))
            {
                var capturePath = new CapturePath(pvChain);
                if (reportedPaths.Add(capturePath))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Rule, locationOverride ?? pvLookupCall.Syntax.GetLocation(), capturePath.DisplayName));
                }
            }

            if (pvLookupCall.TargetMethod.Name == "GetValueOrDefault" && pvLookupCall.Arguments.Length == 2)
            {
                WalkOperation(
                    pvLookupCall.Arguments[1].Value,
                    scopeMethod,
                    locationOverride,
                    parameterSubstitutions,
                    rootInvocation,
                    lifecycle,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    visitedLocals,
                    visitedMembers,
                    context,
                    staleComponentParameters);
            }

            return;
        }

        if (operation is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IPropertyReferenceOperation or IEventReferenceOperation)
        {
            if (operation is IParameterReferenceOperation substParamRef &&
                parameterSubstitutions is not null &&
                parameterSubstitutions.TryGetValue(substParamRef.Parameter.OriginalDefinition, out var substitutedExpr) &&
                !IsPrefixOfLargerMemberChain(operation))
            {
                WalkOperation(
                    substitutedExpr,
                    scopeMethod: null,
                    locationOverride ?? substParamRef.Syntax.GetLocation(),
                    parameterSubstitutions.Remove(substParamRef.Parameter.OriginalDefinition),
                    rootInvocation,
                    lifecycle,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    visitedLocals,
                    visitedMembers,
                    context,
                    staleComponentParameters);
                return;
            }

            if (operation is ILocalReferenceOperation localRef &&
                (scopeMethod is null || !IsDeclaredWithin(localRef.Local, scopeMethod)) &&
                known.ShouldInspectLocalInitializer(localRef.Local.Type))
            {
                TryAnalyzeLocalInitializerAndAssignments(
                    localRef.Local,
                    localRef,
                    locationOverride ?? localRef.Syntax.GetLocation(),
                    parameterSubstitutions,
                    rootInvocation,
                    lifecycle,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    visitedLocals,
                    visitedMembers,
                    context,
                    staleComponentParameters);
            }
            else if (operation is IFieldReferenceOperation fieldRef &&
                     !fieldRef.Field.IsStatic &&
                     !fieldRef.Field.IsConst &&
                     !fieldRef.Field.IsReadOnly &&
                     UnwrapParentheses(fieldRef.Instance) is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } fieldReceiver &&
                     !known.IsIntrinsicOrAmbientSymbol(fieldRef.Field) &&
                     known.ShouldInspectLocalInitializer(fieldRef.Field.Type))
            {
                TryAnalyzeMemberInitializerAndAssignments(
                    CanonicalizeMemberSymbol(fieldRef.Field),
                    fieldReceiver.Type as INamedTypeSymbol ?? context.ContainingSymbol?.ContainingType,
                    locationOverride ?? fieldRef.Syntax.GetLocation(),
                    rootInvocation,
                    lifecycle,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    visitedLocals,
                    visitedMembers,
                    context,
                    staleComponentParameters,
                    fieldRef,
                    readThroughCall: scopeMethod is { MethodKind: not MethodKind.AnonymousFunction });
            }
            else if (operation is IEventReferenceOperation eventRef &&
                     !eventRef.Event.IsStatic &&
                     UnwrapParentheses(eventRef.Instance) is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } eventReceiver &&
                     !known.IsIntrinsicOrAmbientSymbol(eventRef.Event) &&
                     known.ShouldInspectLocalInitializer(eventRef.Event.Type))
            {
                TryAnalyzeMemberInitializerAndAssignments(
                    CanonicalizeMemberSymbol(eventRef.Event),
                    eventReceiver.Type as INamedTypeSymbol ?? context.ContainingSymbol?.ContainingType,
                    locationOverride ?? eventRef.Syntax.GetLocation(),
                    rootInvocation,
                    lifecycle,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    visitedLocals,
                    visitedMembers,
                    context,
                    staleComponentParameters,
                    eventRef,
                    readThroughCall: scopeMethod is { MethodKind: not MethodKind.AnonymousFunction });
            }
            else if (operation is IPropertyReferenceOperation propRef &&
                     !propRef.Property.IsStatic &&
                     !propRef.Property.IsIndexer &&
                     propRef.Arguments.IsEmpty &&
                     UnwrapParentheses(propRef.Instance) is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } propReceiver &&
                     !known.IsIntrinsicOrAmbientSymbol(propRef.Property) &&
                     known.ShouldInspectLocalInitializer(propRef.Property.Type))
            {
                var propReportLocation = locationOverride ?? propRef.Syntax.GetLocation();
                if (propRef.Property.GetMethod is { } getter &&
                    (!getter.IsImplicitlyDeclared || getter.IsAbstract || getter.IsVirtual || getter.IsOverride))
                {
                    TryAnalyzeReferencedMethod(
                        getter,
                        propRef,
                        propRef.Instance,
                        propReportLocation,
                        outerSubstitutions: null,
                        rootInvocation,
                        lifecycle,
                        known,
                        dependencyPaths,
                        reportedPaths,
                        visitedMethods,
                        visitedLocals,
                        visitedMembers,
                        context,
                        staleComponentParameters);
                }

                TryAnalyzeMemberInitializerAndAssignments(
                    CanonicalizeMemberSymbol(propRef.Property),
                    propReceiver.Type as INamedTypeSymbol ?? context.ContainingSymbol?.ContainingType,
                    propReportLocation,
                    rootInvocation,
                    lifecycle,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    visitedLocals,
                    visitedMembers,
                    context,
                    staleComponentParameters,
                    propRef,
                    readThroughCall: scopeMethod is { MethodKind: not MethodKind.AnonymousFunction });
            }

            if (!IsPureWriteOrStatementCounter(operation) &&
                !IsPrefixOfLargerMemberChain(operation))
            {
                if (TryExtractMemberChain(operation, scopeMethod, parameterSubstitutions, rootInvocation, known, context.Compilation, out var chain, out var chainLocation, out var fromParameterView, context.CancellationToken))
                {
                    var isStaleParamRead = !fromParameterView &&
                                           IsComponentParameterSymbol(chain[0]) &&
                                           (staleComponentParameters ||
                                            (operation is ILocalReferenceOperation staleAliasRef &&
                                             IsLocalAssignedInStaleRegion(staleAliasRef.Local, staleAliasRef, rootInvocation, context.Compilation, lifecycle, context.CancellationToken)));
                    if (!known.IsExemptChain(chain) &&
                        (isStaleParamRead || !IsSatisfiedByDependencies(chain, dependencyPaths, rootInvocation, context.Compilation, known, depth: 0, context.CancellationToken)))
                    {
                        var capturePath = new CapturePath(chain);
                        if (reportedPaths.Add(capturePath))
                        {
                            var reportLocation = locationOverride ?? chainLocation;
                            context.ReportDiagnostic(Diagnostic.Create(Rule, reportLocation, capturePath.DisplayName));
                        }
                    }
                }
                else if (operation is ILocalReferenceOperation outOfScopeLocalRef &&
                         (scopeMethod is null || !IsDeclaredWithin(outOfScopeLocalRef.Local, scopeMethod)) &&
                         !SameEnclosingMember(outOfScopeLocalRef.Local, rootInvocation) &&
                         visitedLocals.Add(outOfScopeLocalRef.Local) &&
                         TryGetSingleAssignedLocalExpression(outOfScopeLocalRef.Local, rootInvocation.SemanticModel, context.Compilation, out var localExpr, context.CancellationToken) &&
                         localExpr is not null)
                {
                    WalkOperation(
                        localExpr,
                        scopeMethod: null,
                        locationOverride ?? outOfScopeLocalRef.Syntax.GetLocation(),
                        parameterSubstitutions,
                        rootInvocation,
                        lifecycle,
                        known,
                        dependencyPaths,
                        reportedPaths,
                        visitedMethods,
                        visitedLocals,
                        visitedMembers,
                        context,
                        staleComponentParameters);
                }
            }
        }
        else if (operation is IInvocationOperation innerCall && !innerCall.TargetMethod.IsStatic)
        {
            if (ShouldInspectHelperMethod(innerCall.TargetMethod, innerCall.Instance, scopeMethod))
            {
                TryAnalyzeReferencedMethod(
                    innerCall.TargetMethod,
                    innerCall,
                    innerCall.Instance,
                    locationOverride ?? innerCall.Syntax.GetLocation(),
                    parameterSubstitutions,
                    rootInvocation,
                    lifecycle,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    visitedLocals,
                    visitedMembers,
                    context,
                    staleComponentParameters);
            }
        }
        else if (operation is IMethodReferenceOperation innerMethodRef && !innerMethodRef.Method.IsStatic)
        {
            if (ShouldInspectHelperMethod(innerMethodRef.Method, innerMethodRef.Instance, scopeMethod))
            {
                TryAnalyzeReferencedMethod(
                    innerMethodRef.Method,
                    innerMethodRef,
                    innerMethodRef.Instance,
                    locationOverride ?? innerMethodRef.Syntax.GetLocation(),
                    parameterSubstitutions,
                    rootInvocation,
                    lifecycle,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    visitedLocals,
                    visitedMembers,
                    context,
                    staleComponentParameters);
            }
        }

        foreach (var child in operation.ChildOperations)
        {
            WalkOperation(
                child,
                scopeMethod,
                locationOverride,
                parameterSubstitutions,
                rootInvocation,
                lifecycle,
                known,
                dependencyPaths,
                reportedPaths,
                visitedMethods,
                visitedLocals,
                visitedMembers,
                context,
                staleComponentParameters);
        }
    }

    private static bool ShouldInspectHelperMethod(IMethodSymbol method, IOperation? instance, IMethodSymbol? scopeMethod)
    {
        if (method.MethodKind == MethodKind.LocalFunction)
        {
            return scopeMethod is null || !IsDeclaredWithin(method, scopeMethod);
        }

        if (method.MethodKind == MethodKind.Ordinary)
        {
            return instance is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };
        }

        return false;
    }

    private static readonly List<CapturePath> EmptyDependencies = [];

    private enum TraceOutcome
    {
        CompletedSync = 0,
        YieldedAsync = 1,
        ReachedHookOrBaseSetParams = 2,
    }

    private sealed class SetParametersTraceState
    {
        public bool AppliedParameters;
        public HashSet<SyntaxNode> FreshNodes = [];
    }

    private const int MaxSetParamsOpenPaths = 64;

    private readonly struct RecordedWrite : IEquatable<RecordedWrite>
    {
        public RecordedWrite(SyntaxNode outerSyntax, SyntaxNode leafSyntax, bool isStale)
        {
            OuterSyntax = outerSyntax;
            LeafSyntax = leafSyntax;
            IsStale = isStale;
        }

        public SyntaxNode OuterSyntax { get; }

        public SyntaxNode LeafSyntax { get; }

        public bool IsStale { get; }

        public bool Equals(RecordedWrite other) =>
            OuterSyntax == other.OuterSyntax &&
            LeafSyntax == other.LeafSyntax &&
            IsStale == other.IsStale;

        public override bool Equals(object? obj) => obj is RecordedWrite other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var h = OuterSyntax.GetHashCode();
                h = (h * 397) ^ LeafSyntax.GetHashCode();
                h = (h * 397) ^ (IsStale ? 1 : 0);
                return h;
            }
        }
    }

    private sealed class SetParamsTracePath
    {
        public bool AppliedParameters;
        public bool QueuedRenderViaStateHasChanged;
        public HashSet<SyntaxNode> ExecutedNodes = [];
        public Dictionary<ISymbol, HashSet<RecordedWrite>> MemberWrites = new(SymbolEqualityComparer.Default);
        public HashSet<ISymbol> FullOverwrittenMembers = new(SymbolEqualityComparer.Default);
        public Dictionary<ILocalSymbol, HashSet<RecordedWrite>> LocalWrites = new(SymbolEqualityComparer.Default);
        public HashSet<ILocalSymbol> FullOverwrittenLocals = new(SymbolEqualityComparer.Default);

        public SetParamsTracePath Clone()
        {
            var copy = new SetParamsTracePath
            {
                AppliedParameters = AppliedParameters,
                QueuedRenderViaStateHasChanged = QueuedRenderViaStateHasChanged,
                ExecutedNodes = new HashSet<SyntaxNode>(ExecutedNodes),
                FullOverwrittenMembers = new HashSet<ISymbol>(FullOverwrittenMembers, SymbolEqualityComparer.Default),
                FullOverwrittenLocals = new HashSet<ILocalSymbol>(FullOverwrittenLocals, SymbolEqualityComparer.Default),
            };
            foreach (var kvp in MemberWrites)
            {
                copy.MemberWrites[kvp.Key] = new HashSet<RecordedWrite>(kvp.Value);
            }

            foreach (var kvp in LocalWrites)
            {
                copy.LocalWrites[kvp.Key] = new HashSet<RecordedWrite>(kvp.Value);
            }

            return copy;
        }

        public void OverwriteMemberWrite(ISymbol canonicalMember, SyntaxNode outerSyntax, SyntaxNode leafSyntax, bool isStale)
        {
            MemberWrites[canonicalMember] = [new RecordedWrite(outerSyntax, leafSyntax, isStale)];
            FullOverwrittenMembers.Add(canonicalMember);
        }

        public void AppendMemberWrite(ISymbol canonicalMember, SyntaxNode outerSyntax, SyntaxNode leafSyntax, bool isStale)
        {
            if (!MemberWrites.TryGetValue(canonicalMember, out var writes))
            {
                writes = [];
                MemberWrites[canonicalMember] = writes;
            }

            writes.Add(new RecordedWrite(outerSyntax, leafSyntax, isStale));
        }

        public void OverwriteLocalWrite(ILocalSymbol local, SyntaxNode outerSyntax, SyntaxNode leafSyntax, bool isStale)
        {
            LocalWrites[local] = [new RecordedWrite(outerSyntax, leafSyntax, isStale)];
            FullOverwrittenLocals.Add(local);
        }

        public void AppendLocalWrite(ILocalSymbol local, SyntaxNode outerSyntax, SyntaxNode leafSyntax, bool isStale)
        {
            if (!LocalWrites.TryGetValue(local, out var writes))
            {
                writes = [];
                LocalWrites[local] = writes;
            }

            writes.Add(new RecordedWrite(outerSyntax, leafSyntax, isStale));
        }

        private static bool HasAnyStale(HashSet<RecordedWrite> writes)
        {
            foreach (var w in writes)
            {
                if (w.IsStale)
                {
                    return true;
                }
            }

            return false;
        }

        public bool HasSameSignature(SetParamsTracePath other)
        {
            if (AppliedParameters != other.AppliedParameters ||
                QueuedRenderViaStateHasChanged != other.QueuedRenderViaStateHasChanged ||
                MemberWrites.Count != other.MemberWrites.Count ||
                LocalWrites.Count != other.LocalWrites.Count ||
                FullOverwrittenMembers.Count != other.FullOverwrittenMembers.Count ||
                FullOverwrittenLocals.Count != other.FullOverwrittenLocals.Count)
            {
                return false;
            }

            foreach (var m in FullOverwrittenMembers)
            {
                if (!other.FullOverwrittenMembers.Contains(m))
                {
                    return false;
                }
            }

            foreach (var l in FullOverwrittenLocals)
            {
                if (!other.FullOverwrittenLocals.Contains(l))
                {
                    return false;
                }
            }

            foreach (var kvp in MemberWrites)
            {
                if (!other.MemberWrites.TryGetValue(kvp.Key, out var otherSet) ||
                    HasAnyStale(kvp.Value) != HasAnyStale(otherSet))
                {
                    return false;
                }
            }

            foreach (var kvp in LocalWrites)
            {
                if (!other.LocalWrites.TryGetValue(kvp.Key, out var otherSet) ||
                    HasAnyStale(kvp.Value) != HasAnyStale(otherSet))
                {
                    return false;
                }
            }

            return true;
        }

        public void MergeExactFrom(SetParamsTracePath other)
        {
            ExecutedNodes.UnionWith(other.ExecutedNodes);
            foreach (var kvp in other.MemberWrites)
            {
                if (!MemberWrites.TryGetValue(kvp.Key, out var existing))
                {
                    existing = [];
                    MemberWrites[kvp.Key] = existing;
                }

                existing.UnionWith(kvp.Value);
            }

            foreach (var kvp in other.LocalWrites)
            {
                if (!LocalWrites.TryGetValue(kvp.Key, out var existing))
                {
                    existing = [];
                    LocalWrites[kvp.Key] = existing;
                }

                existing.UnionWith(kvp.Value);
            }
        }

        public void WidenConservativelyFrom(SetParamsTracePath other)
        {
            AppliedParameters &= other.AppliedParameters;
            QueuedRenderViaStateHasChanged |= other.QueuedRenderViaStateHasChanged;
            ExecutedNodes.UnionWith(other.ExecutedNodes);
            FullOverwrittenMembers.IntersectWith(other.FullOverwrittenMembers);
            FullOverwrittenLocals.IntersectWith(other.FullOverwrittenLocals);
            MergeExactFrom(other);
        }
    }

    private sealed class SetParamsTargetAccumulator
    {
        /// <summary>See <see cref="SetParamsTraceContext.Unstructured"/>.</summary>
        public bool Unstructured { get; set; }

        public bool HasAnyPath;
        public HashSet<SyntaxNode> ExecutedNodes = [];
        public HashSet<ISymbol> GuaranteedMembers = new(SymbolEqualityComparer.Default);
        public Dictionary<ISymbol, HashSet<SyntaxNode>> LiveMemberOuterWriteNodes = new(SymbolEqualityComparer.Default);
        public Dictionary<ISymbol, HashSet<SyntaxNode>> LiveMemberLeafWriteNodes = new(SymbolEqualityComparer.Default);
        public Dictionary<ISymbol, HashSet<SyntaxNode>> SurvivingStaleMemberLeafWrites = new(SymbolEqualityComparer.Default);
        public HashSet<ILocalSymbol> GuaranteedLocals = new(SymbolEqualityComparer.Default);
        public Dictionary<ILocalSymbol, HashSet<SyntaxNode>> LiveLocalOuterWriteNodes = new(SymbolEqualityComparer.Default);
        public Dictionary<ILocalSymbol, HashSet<SyntaxNode>> LiveLocalLeafWriteNodes = new(SymbolEqualityComparer.Default);
        public Dictionary<ILocalSymbol, HashSet<SyntaxNode>> SurvivingStaleLocalLeafWrites = new(SymbolEqualityComparer.Default);

        public void Record(SetParamsTracePath path)
        {
            ExecutedNodes.UnionWith(path.ExecutedNodes);
            foreach (var kvp in path.MemberWrites)
            {
                if (!LiveMemberOuterWriteNodes.TryGetValue(kvp.Key, out var outerSet))
                {
                    outerSet = [];
                    LiveMemberOuterWriteNodes[kvp.Key] = outerSet;
                }

                if (!LiveMemberLeafWriteNodes.TryGetValue(kvp.Key, out var leafSet))
                {
                    leafSet = [];
                    LiveMemberLeafWriteNodes[kvp.Key] = leafSet;
                }

                foreach (var w in kvp.Value)
                {
                    outerSet.Add(w.OuterSyntax);
                    leafSet.Add(w.LeafSyntax);
                    if (w.IsStale)
                    {
                        if (!SurvivingStaleMemberLeafWrites.TryGetValue(kvp.Key, out var staleSet))
                        {
                            staleSet = [];
                            SurvivingStaleMemberLeafWrites[kvp.Key] = staleSet;
                        }

                        staleSet.Add(w.LeafSyntax);
                    }
                }
            }

            foreach (var kvp in path.LocalWrites)
            {
                if (!LiveLocalOuterWriteNodes.TryGetValue(kvp.Key, out var outerSet))
                {
                    outerSet = [];
                    LiveLocalOuterWriteNodes[kvp.Key] = outerSet;
                }

                if (!LiveLocalLeafWriteNodes.TryGetValue(kvp.Key, out var leafSet))
                {
                    leafSet = [];
                    LiveLocalLeafWriteNodes[kvp.Key] = leafSet;
                }

                foreach (var w in kvp.Value)
                {
                    outerSet.Add(w.OuterSyntax);
                    leafSet.Add(w.LeafSyntax);
                    if (w.IsStale)
                    {
                        if (!SurvivingStaleLocalLeafWrites.TryGetValue(kvp.Key, out var staleSet))
                        {
                            staleSet = [];
                            SurvivingStaleLocalLeafWrites[kvp.Key] = staleSet;
                        }

                        staleSet.Add(w.LeafSyntax);
                    }
                }
            }

            if (!HasAnyPath)
            {
                HasAnyPath = true;
                foreach (var key in path.FullOverwrittenMembers)
                {
                    GuaranteedMembers.Add(key);
                }

                foreach (var localKey in path.FullOverwrittenLocals)
                {
                    GuaranteedLocals.Add(localKey);
                }
            }
            else
            {
                GuaranteedMembers.RemoveWhere(key => !path.FullOverwrittenMembers.Contains(key));
                GuaranteedLocals.RemoveWhere(localKey => !path.FullOverwrittenLocals.Contains(localKey));
            }
        }

        public void RecordExitStaleSurvivals(SetParamsTracePath path)
        {
            foreach (var kvp in path.MemberWrites)
            {
                foreach (var w in kvp.Value)
                {
                    if (w.IsStale)
                    {
                        if (!SurvivingStaleMemberLeafWrites.TryGetValue(kvp.Key, out var staleSet))
                        {
                            staleSet = [];
                            SurvivingStaleMemberLeafWrites[kvp.Key] = staleSet;
                        }

                        staleSet.Add(w.LeafSyntax);
                    }
                }
            }

            foreach (var kvp in path.LocalWrites)
            {
                foreach (var w in kvp.Value)
                {
                    if (w.IsStale)
                    {
                        if (!SurvivingStaleLocalLeafWrites.TryGetValue(kvp.Key, out var staleSet))
                        {
                            staleSet = [];
                            SurvivingStaleLocalLeafWrites[kvp.Key] = staleSet;
                        }

                        staleSet.Add(w.LeafSyntax);
                    }
                }
            }
        }
    }

    private sealed class SetParamsCallFrame
    {
        public SetParamsCallFrame(
            IOperation bodyRootOp,
            List<SetParamsTracePath> openPaths,
            ImmutableDictionary<IParameterSymbol, (ISymbol Member, SyntaxNode CallSyntax)>? refParameterBindings = null,
            ImmutableDictionary<IParameterSymbol, (ILocalSymbol Local, SyntaxNode CallSyntax)>? refLocalParameterBindings = null)
        {
            BodyRootOp = bodyRootOp;
            OpenPaths = openPaths;
            RefParameterBindings = refParameterBindings;
            RefLocalParameterBindings = refLocalParameterBindings;
        }

        public IOperation BodyRootOp { get; }

        public List<SetParamsTracePath> OpenPaths { get; set; }

        public ImmutableDictionary<IParameterSymbol, (ISymbol Member, SyntaxNode CallSyntax)>? RefParameterBindings { get; }

        public ImmutableDictionary<IParameterSymbol, (ILocalSymbol Local, SyntaxNode CallSyntax)>? RefLocalParameterBindings { get; }

        public List<SetParamsTracePath> ReturnedPaths { get; } = [];

        public List<SetParamsTracePath> ThrownPaths { get; } = [];

        public List<SetParamsTracePath> YieldedPaths { get; } = [];

        public Dictionary<ILabelSymbol, List<SetParamsTracePath>> PendingBranches { get; } = new(SymbolEqualityComparer.Default);
    }

    private sealed class SetParamsTraceContext
    {
        public SetParamsTraceContext(
            HashSet<SyntaxNode> staleEnteredCallNodes,
            HashSet<SyntaxNode> trackedMemberLeafWrites,
            HashSet<SyntaxNode> trackedLocalLeafWrites,
            HashSet<ILocalSymbol> midBodyStaleObservedLocals)
        {
            StaleEnteredCallNodes = staleEnteredCallNodes;
            TrackedMemberLeafWrites = trackedMemberLeafWrites;
            TrackedLocalLeafWrites = trackedLocalLeafWrites;
            MidBodyStaleObservedLocals = midBodyStaleObservedLocals;
        }

        public HashSet<SyntaxNode> StaleEnteredCallNodes { get; }

        public HashSet<SyntaxNode> TrackedMemberLeafWrites { get; }

        public HashSet<SyntaxNode> TrackedLocalLeafWrites { get; }

        public HashSet<ILocalSymbol> MidBodyStaleObservedLocals { get; }

        public SetParamsTargetAccumulator ReachedRoot { get; } = new();

        public SetParamsTargetAccumulator ReachedBase { get; } = new();

        /// <summary>A traced body has <c>goto</c> or a label in its own body: the SetParametersAsync analysis bails.</summary>
        public bool Unstructured { get; set; }
    }

    private sealed class LifecycleContext
    {
        private readonly Dictionary<SyntaxTree, SemanticModel> _models;
        private readonly HashSet<SyntaxNode> _setParamsLocalPreHookNodes;
        private readonly Dictionary<ISymbol, HashSet<SyntaxNode>> _setParamsGuaranteedMemberOuterWrites;
        private readonly Dictionary<ISymbol, HashSet<SyntaxNode>> _setParamsGuaranteedMemberLeafWrites;
        private readonly Dictionary<ISymbol, HashSet<SyntaxNode>> _setParamsSurvivingStaleMemberLeafWrites;
        private readonly HashSet<SyntaxNode> _trackedMemberLeafWrites;
        private readonly Dictionary<ILocalSymbol, HashSet<SyntaxNode>> _setParamsGuaranteedLocalOuterWrites;
        private readonly Dictionary<ILocalSymbol, HashSet<SyntaxNode>> _setParamsGuaranteedLocalLeafWrites;
        private readonly Dictionary<ILocalSymbol, HashSet<SyntaxNode>> _setParamsSurvivingStaleLocalLeafWrites;
        private readonly HashSet<SyntaxNode> _trackedLocalLeafWrites;
        private readonly HashSet<ILocalSymbol> _midBodyStaleObservedLocals;
        private readonly HashSet<SyntaxNode> _staleEnteredCallSyntaxNodes;

        public LifecycleContext(
            HashSet<SyntaxNode> preHookSyntaxNodes,
            HashSet<SyntaxNode> setParamsLocalPreHookNodes,
            Dictionary<ISymbol, HashSet<SyntaxNode>> setParamsGuaranteedMemberOuterWrites,
            Dictionary<ISymbol, HashSet<SyntaxNode>> setParamsGuaranteedMemberLeafWrites,
            Dictionary<ISymbol, HashSet<SyntaxNode>> setParamsSurvivingStaleMemberLeafWrites,
            HashSet<SyntaxNode> trackedMemberLeafWrites,
            Dictionary<ILocalSymbol, HashSet<SyntaxNode>> setParamsGuaranteedLocalOuterWrites,
            Dictionary<ILocalSymbol, HashSet<SyntaxNode>> setParamsGuaranteedLocalLeafWrites,
            Dictionary<ILocalSymbol, HashSet<SyntaxNode>> setParamsSurvivingStaleLocalLeafWrites,
            HashSet<SyntaxNode> trackedLocalLeafWrites,
            HashSet<ILocalSymbol> midBodyStaleObservedLocals,
            HashSet<SyntaxNode> staleParameterSyntaxNodes,
            HashSet<SyntaxNode> staleEnteredCallSyntaxNodes,
            HashSet<SyntaxNode> factorySyntaxNodes,
            Dictionary<SyntaxTree, SemanticModel> models,
            bool bailed)
        {
            Bailed = bailed;
            PreHookSyntaxNodes = preHookSyntaxNodes;
            _setParamsLocalPreHookNodes = setParamsLocalPreHookNodes;
            _setParamsGuaranteedMemberOuterWrites = setParamsGuaranteedMemberOuterWrites;
            _setParamsGuaranteedMemberLeafWrites = setParamsGuaranteedMemberLeafWrites;
            _setParamsSurvivingStaleMemberLeafWrites = setParamsSurvivingStaleMemberLeafWrites;
            _trackedMemberLeafWrites = trackedMemberLeafWrites;
            _setParamsGuaranteedLocalOuterWrites = setParamsGuaranteedLocalOuterWrites;
            _setParamsGuaranteedLocalLeafWrites = setParamsGuaranteedLocalLeafWrites;
            _setParamsSurvivingStaleLocalLeafWrites = setParamsSurvivingStaleLocalLeafWrites;
            _trackedLocalLeafWrites = trackedLocalLeafWrites;
            _midBodyStaleObservedLocals = midBodyStaleObservedLocals;
            StaleParameterSyntaxNodes = staleParameterSyntaxNodes;
            _staleEnteredCallSyntaxNodes = staleEnteredCallSyntaxNodes;
            FactorySyntaxNodes = factorySyntaxNodes;
            _models = models;
        }

        public HashSet<SyntaxNode> PreHookSyntaxNodes { get; }

        /// <summary>
        /// A traced SetParametersAsync (or a helper it runs) has <c>goto</c> or a label in its own body. The analysis
        /// bails to silence: no write is stale, and every write is taken to be re-evaluated on rebuild.
        /// </summary>
        public bool Bailed { get; }

        public HashSet<SyntaxNode> StaleParameterSyntaxNodes { get; }

        public HashSet<SyntaxNode> FactorySyntaxNodes { get; }

        public bool IsPreHookOperation(IOperation? operation) =>
            operation?.Syntax is { } syntax &&
            (PreHookSyntaxNodes.Contains(syntax) || _setParamsLocalPreHookNodes.Contains(syntax));

        public bool IsPreHookMemberWrite(ISymbol targetMember, IOperation? writeOperation)
        {
            if (writeOperation?.Syntax is not { } syntax)
            {
                return false;
            }

            if (PreHookSyntaxNodes.Contains(syntax))
            {
                return true;
            }

            var canonical = CanonicalizeMemberSymbol(targetMember);
            return _setParamsGuaranteedMemberOuterWrites.TryGetValue(canonical, out var memberNodes) &&
                   memberNodes.Contains(syntax);
        }

        public bool HasGuaranteedSetParamsMemberOverwrite(ISymbol targetMember) =>
            _setParamsGuaranteedMemberOuterWrites.ContainsKey(CanonicalizeMemberSymbol(targetMember));

        public bool IsLiveSetParamsMemberOuterWrite(ISymbol targetMember, IOperation? writeOperation) =>
            writeOperation?.Syntax is { } syntax &&
            _setParamsGuaranteedMemberOuterWrites.TryGetValue(CanonicalizeMemberSymbol(targetMember), out var set) &&
            set.Contains(syntax);

        public bool IsLiveSetParamsMemberLeafWrite(ISymbol canonicalMember, IOperation? leafOperation) =>
            leafOperation?.Syntax is { } syntax &&
            _setParamsGuaranteedMemberLeafWrites.TryGetValue(canonicalMember, out var set) &&
            set.Contains(syntax);

        public bool IsTrackedMemberLeafWrite(IOperation? leafOperation) =>
            leafOperation?.Syntax is { } syntax && _trackedMemberLeafWrites.Contains(syntax);

        public bool IsSurvivingStaleMemberLeafWrite(ISymbol canonicalMember, IOperation? leafOperation) =>
            !Bailed &&
            leafOperation?.Syntax is { } syntax &&
            _setParamsSurvivingStaleMemberLeafWrites.TryGetValue(canonicalMember, out var set) &&
            set.Contains(syntax);

        public bool IsMemberLeafWriteStale(ISymbol targetMember, IOperation? writeOperation, bool isReferenceMidSetParams)
        {
            if (!isReferenceMidSetParams && IsTrackedMemberLeafWrite(writeOperation))
            {
                return IsSurvivingStaleMemberLeafWrite(CanonicalizeMemberSymbol(targetMember), writeOperation);
            }

            return IsStaleParameterOperation(writeOperation);
        }

        public bool HasGuaranteedSetParamsLocalOverwrite(ILocalSymbol local) =>
            _setParamsGuaranteedLocalOuterWrites.ContainsKey(local);

        public bool IsLiveSetParamsLocalOuterWrite(ILocalSymbol local, IOperation? writeOperation) =>
            writeOperation?.Syntax is { } syntax &&
            _setParamsGuaranteedLocalOuterWrites.TryGetValue(local, out var set) &&
            set.Contains(syntax);

        public bool IsLiveSetParamsLocalLeafWrite(ILocalSymbol local, IOperation? leafOperation) =>
            leafOperation?.Syntax is { } syntax &&
            _setParamsGuaranteedLocalLeafWrites.TryGetValue(local, out var set) &&
            set.Contains(syntax);

        public bool IsTrackedLocalLeafWrite(IOperation? leafOperation) =>
            leafOperation?.Syntax is { } syntax && _trackedLocalLeafWrites.Contains(syntax);

        public bool IsSurvivingStaleLocalLeafWrite(ILocalSymbol local, IOperation? leafOperation) =>
            !Bailed &&
            leafOperation?.Syntax is { } syntax &&
            _setParamsSurvivingStaleLocalLeafWrites.TryGetValue(local, out var set) &&
            set.Contains(syntax);

        public bool IsLocalLeafWriteStale(ILocalSymbol local, IOperation? writeOperation, bool isReferenceAtHook)
        {
            if (isReferenceAtHook && IsTrackedLocalLeafWrite(writeOperation))
            {
                return IsSurvivingStaleLocalLeafWrite(local, writeOperation);
            }

            return IsStaleParameterOperation(writeOperation);
        }

        public bool HasSurvivingStaleLocalWriteAtHook(ILocalSymbol local) =>
            !Bailed &&
            _setParamsSurvivingStaleLocalLeafWrites.TryGetValue(local, out var set) && set.Count > 0;

        public bool WasLocalObservedStaleMidBody(ILocalSymbol local) =>
            !Bailed &&
            _midBodyStaleObservedLocals.Contains(local);

        public bool IsStaleParameterOperation(IOperation? operation) =>
            !Bailed &&
            operation?.Syntax is { } syntax && StaleParameterSyntaxNodes.Contains(syntax);

        public bool WasCallEnteredWithStaleParameters(IOperation? operation) =>
            !Bailed &&
            operation?.Syntax is { } syntax && _staleEnteredCallSyntaxNodes.Contains(syntax);

        public bool IsFactoryOperation(IOperation? operation) =>
            operation?.Syntax is { } syntax && FactorySyntaxNodes.Contains(syntax);

        public bool ReEvaluatesOnRebuild(IOperation? operation) =>
            Bailed || IsPreHookOperation(operation) || IsFactoryOperation(operation);

        public bool ReEvaluatesMemberWriteOnRebuild(ISymbol targetMember, IOperation? writeOperation) =>
            Bailed || IsPreHookMemberWrite(targetMember, writeOperation) || IsFactoryOperation(writeOperation);

        public SemanticModel GetSemanticModel(Compilation compilation, SyntaxTree tree)
        {
            if (_models.TryGetValue(tree, out var cached))
            {
                return cached;
            }

            var created = GetSemanticModelForTree(compilation, hintModel: null, tree);
            _models[tree] = created;
            return created;
        }
    }

    private static LifecycleContext BuildLifecycleContext(
        IInvocationOperation rootInvocation,
        List<IArgumentOperation> inspectedArgs,
        KnownSymbols known,
        OperationAnalysisContext context)
    {
        var models = new Dictionary<SyntaxTree, SemanticModel>();
        if (rootInvocation.SemanticModel is { } rootModel)
        {
            models[rootModel.SyntaxTree] = rootModel;
        }

        var freshPreHookNodes = new HashSet<SyntaxNode>();
        var setParamsLocalPreHookNodes = new HashSet<SyntaxNode>();
        var setParamsGuaranteedMemberOuterWrites = new Dictionary<ISymbol, HashSet<SyntaxNode>>(SymbolEqualityComparer.Default);
        var setParamsGuaranteedMemberLeafWrites = new Dictionary<ISymbol, HashSet<SyntaxNode>>(SymbolEqualityComparer.Default);
        var setParamsSurvivingStaleMemberLeafWrites = new Dictionary<ISymbol, HashSet<SyntaxNode>>(SymbolEqualityComparer.Default);
        var trackedMemberLeafWrites = new HashSet<SyntaxNode>();
        var setParamsGuaranteedLocalOuterWrites = new Dictionary<ILocalSymbol, HashSet<SyntaxNode>>(SymbolEqualityComparer.Default);
        var setParamsGuaranteedLocalLeafWrites = new Dictionary<ILocalSymbol, HashSet<SyntaxNode>>(SymbolEqualityComparer.Default);
        var setParamsSurvivingStaleLocalLeafWrites = new Dictionary<ILocalSymbol, HashSet<SyntaxNode>>(SymbolEqualityComparer.Default);
        var trackedLocalLeafWrites = new HashSet<SyntaxNode>();
        var midBodyStaleObservedLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var preSetParamsNodes = new HashSet<SyntaxNode>();
        var staleEnteredCallNodes = new HashSet<SyntaxNode>();
        var factoryNodes = new HashSet<SyntaxNode>();
        var activeStack = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var helperCache = new Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)>(HelperTraceKeyComparer.Instance);

        var unstructured = false;
        var entryMethods = new List<(IMethodSymbol Method, bool StopAtRoot)>();
        var seenEntryMethods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);

        var rootMethod = GetOwningMethodSymbol(context.ContainingSymbol);
        var rootIsSetParams = known.IsComponentSetParametersMethod(rootMethod);
        if (rootMethod is not null && !rootIsSetParams && seenEntryMethods.Add(rootMethod.OriginalDefinition))
        {
            entryMethods.Add((rootMethod.OriginalDefinition, StopAtRoot: true));
        }

        void MergeAccumulatorSurvivingStale(SetParamsTargetAccumulator acc)
        {
            foreach (var kvp in acc.SurvivingStaleMemberLeafWrites)
            {
                if (!setParamsSurvivingStaleMemberLeafWrites.TryGetValue(kvp.Key, out var dest))
                {
                    dest = [];
                    setParamsSurvivingStaleMemberLeafWrites[kvp.Key] = dest;
                }

                dest.UnionWith(kvp.Value);
            }

            foreach (var kvp in acc.SurvivingStaleLocalLeafWrites)
            {
                if (!setParamsSurvivingStaleLocalLeafWrites.TryGetValue(kvp.Key, out var dest))
                {
                    dest = [];
                    setParamsSurvivingStaleLocalLeafWrites[kvp.Key] = dest;
                }

                dest.UnionWith(kvp.Value);
            }
        }

        void PopulateSingleTargetGuarantees(SetParamsTargetAccumulator acc)
        {
            setParamsLocalPreHookNodes.UnionWith(acc.ExecutedNodes);
            MergeAccumulatorSurvivingStale(acc);
            foreach (var member in acc.GuaranteedMembers)
            {
                if (acc.LiveMemberOuterWriteNodes.TryGetValue(member, out var outerNodes))
                {
                    setParamsGuaranteedMemberOuterWrites[member] = new HashSet<SyntaxNode>(outerNodes);
                }

                if (acc.LiveMemberLeafWriteNodes.TryGetValue(member, out var leafNodes))
                {
                    setParamsGuaranteedMemberLeafWrites[member] = new HashSet<SyntaxNode>(leafNodes);
                }
            }

            foreach (var local in acc.GuaranteedLocals)
            {
                if (acc.LiveLocalOuterWriteNodes.TryGetValue(local, out var outerNodes))
                {
                    setParamsGuaranteedLocalOuterWrites[local] = new HashSet<SyntaxNode>(outerNodes);
                }

                if (acc.LiveLocalLeafWriteNodes.TryGetValue(local, out var leafNodes))
                {
                    setParamsGuaranteedLocalLeafWrites[local] = new HashSet<SyntaxNode>(leafNodes);
                }
            }
        }

        var containingType = context.ContainingSymbol?.ContainingType;
        if (containingType is not null)
        {
            var baseTypeDef = containingType.OriginalDefinition;
            var strictSubtypes = known.GetStrictlyDerivedTypes(baseTypeDef);
            var hierarchyTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            for (var t = containingType;
                 t is not null && t.SpecialType != SpecialType.System_Object && !known.IsHookHost(t);
                 t = t.BaseType)
            {
                hierarchyTypes.Add(t.OriginalDefinition);
            }

            foreach (var derived in strictSubtypes)
            {
                hierarchyTypes.Add(derived);
            }

            foreach (var type in hierarchyTypes)
            {
                foreach (var member in type.GetMembers())
                {
                    if (member is not IMethodSymbol m || m.IsImplicitlyDeclared)
                    {
                        continue;
                    }

                    var def = m.OriginalDefinition;
                    if (def.Name == "BuildRenderTree" && def.Parameters.Length == 1)
                    {
                        if (seenEntryMethods.Add(def))
                        {
                            entryMethods.Add((def, StopAtRoot: true));
                        }
                    }
                    else if (def.Name is "OnParametersSet" or "OnParametersSetAsync")
                    {
                        if (seenEntryMethods.Add(def))
                        {
                            entryMethods.Add((def, StopAtRoot: false));
                        }
                    }
                }
            }

            if (rootIsSetParams && rootMethod is not null)
            {
                var acc = TraceSetParametersEntry(
                    rootMethod.OriginalDefinition,
                    stopAtRootInvocation: true,
                    rootInvocation,
                    known,
                    context,
                    models,
                    preSetParamsNodes,
                    staleEnteredCallNodes,
                    trackedMemberLeafWrites,
                    trackedLocalLeafWrites,
                    midBodyStaleObservedLocals,
                    activeStack,
                    helperCache);
                unstructured |= acc.Unstructured;
                if (acc.HasAnyPath)
                {
                    PopulateSingleTargetGuarantees(acc);
                }
                else
                {
                    MergeAccumulatorSurvivingStale(acc);
                }
            }
            else
            {
                var candidateRuntimeTypes = new List<INamedTypeSymbol>();
                if (!baseTypeDef.IsAbstract || strictSubtypes.Count == 0)
                {
                    candidateRuntimeTypes.Add(baseTypeDef);
                }

                foreach (var sub in strictSubtypes)
                {
                    if ((!sub.IsAbstract || !HasStrictSubtypeInList(sub, strictSubtypes)) &&
                        CanRuntimeTypeExecuteHook(sub, baseTypeDef, context.ContainingSymbol, rootInvocation, known, context, models))
                    {
                        candidateRuntimeTypes.Add(sub);
                    }
                }

                if (candidateRuntimeTypes.Count == 0)
                {
                    candidateRuntimeTypes.Add(baseTypeDef);
                }

                var tracedOverrides = new Dictionary<IMethodSymbol, SetParamsTargetAccumulator>(SymbolEqualityComparer.Default);
                HashSet<ISymbol>? commonGuaranteedMembers = null;
                var anyTypeWithoutGuaranteedSetParams = false;

                foreach (var runtimeType in candidateRuntimeTypes)
                {
                    var mostDerived = FindMostDerivedSetParametersOverride(runtimeType, known);
                    if (mostDerived is null)
                    {
                        anyTypeWithoutGuaranteedSetParams = true;
                        continue;
                    }

                    if (!tracedOverrides.TryGetValue(mostDerived, out var acc))
                    {
                        acc = TraceSetParametersEntry(
                            mostDerived,
                            stopAtRootInvocation: false,
                            rootInvocation,
                            known,
                            context,
                            models,
                            preSetParamsNodes,
                            staleEnteredCallNodes,
                            trackedMemberLeafWrites,
                            trackedLocalLeafWrites,
                            midBodyStaleObservedLocals,
                            activeStack,
                            helperCache);
                        unstructured |= acc.Unstructured;
                        tracedOverrides[mostDerived] = acc;
                    }

                    if (!acc.HasAnyPath)
                    {
                        anyTypeWithoutGuaranteedSetParams = true;
                    }
                    else if (commonGuaranteedMembers is null)
                    {
                        commonGuaranteedMembers = new HashSet<ISymbol>(acc.GuaranteedMembers, SymbolEqualityComparer.Default);
                    }
                    else
                    {
                        commonGuaranteedMembers.IntersectWith(acc.GuaranteedMembers);
                    }
                }

                // Also sweep any non-leaf base SetParametersAsync overrides for surviving stale parameter writes without
                // adding unreachable base writes to active runtime accumulators.
                var staleCheckedMethods = new HashSet<IMethodSymbol>(tracedOverrides.Keys, SymbolEqualityComparer.Default);
                foreach (var type in hierarchyTypes)
                {
                    foreach (var member in type.GetMembers("SetParametersAsync"))
                    {
                        if (member is IMethodSymbol { IsImplicitlyDeclared: false, IsStatic: false } spMethod &&
                            known.IsComponentSetParametersMethod(spMethod) &&
                            staleCheckedMethods.Add(spMethod.OriginalDefinition))
                        {
                            var baseSweepAcc = TraceSetParametersEntry(
                                spMethod.OriginalDefinition,
                                stopAtRootInvocation: false,
                                rootInvocation,
                                known,
                                context,
                                models,
                                preSetParamsNodes,
                                staleEnteredCallNodes,
                                trackedMemberLeafWrites,
                                trackedLocalLeafWrites,
                                midBodyStaleObservedLocals,
                                activeStack,
                                helperCache);
                            unstructured |= baseSweepAcc.Unstructured;
                            MergeAccumulatorSurvivingStale(baseSweepAcc);
                        }
                    }
                }

                foreach (var acc in tracedOverrides.Values)
                {
                    MergeAccumulatorSurvivingStale(acc);
                    if (acc.HasAnyPath)
                    {
                        setParamsLocalPreHookNodes.UnionWith(acc.ExecutedNodes);
                    }
                }

                if (!anyTypeWithoutGuaranteedSetParams && commonGuaranteedMembers is { Count: > 0 })
                {
                    foreach (var member in commonGuaranteedMembers)
                    {
                        foreach (var acc in tracedOverrides.Values)
                        {
                            if (acc.HasAnyPath)
                            {
                                if (acc.LiveMemberOuterWriteNodes.TryGetValue(member, out var outerNodes))
                                {
                                    if (!setParamsGuaranteedMemberOuterWrites.TryGetValue(member, out var destOuter))
                                    {
                                        destOuter = [];
                                        setParamsGuaranteedMemberOuterWrites[member] = destOuter;
                                    }

                                    destOuter.UnionWith(outerNodes);
                                }

                                if (acc.LiveMemberLeafWriteNodes.TryGetValue(member, out var leafNodes))
                                {
                                    if (!setParamsGuaranteedMemberLeafWrites.TryGetValue(member, out var destLeaf))
                                    {
                                        destLeaf = [];
                                        setParamsGuaranteedMemberLeafWrites[member] = destLeaf;
                                    }

                                    destLeaf.UnionWith(leafNodes);
                                }
                            }
                        }
                    }
                }
            }
        }
        else if (rootIsSetParams && rootMethod is not null)
        {
            var acc = TraceSetParametersEntry(
                rootMethod.OriginalDefinition,
                stopAtRootInvocation: true,
                rootInvocation,
                known,
                context,
                models,
                preSetParamsNodes,
                staleEnteredCallNodes,
                trackedMemberLeafWrites,
                trackedLocalLeafWrites,
                midBodyStaleObservedLocals,
                activeStack,
                helperCache);
            unstructured |= acc.Unstructured;
            if (acc.HasAnyPath)
            {
                PopulateSingleTargetGuarantees(acc);
            }
            else
            {
                MergeAccumulatorSurvivingStale(acc);
            }
        }

        foreach (var entry in entryMethods)
        {
            TraceMethodBodies(
                entry.Method,
                stopAtRootInvocation: entry.StopAtRoot,
                stopAtAwait: true,
                stopAtBaseSetParameters: false,
                rootInvocation,
                known,
                context,
                models,
                freshPreHookNodes,
                activeStack,
                helperCache);
        }

        // If the hook sits inside an enclosing local function or RenderFragment lambda, also trace that immediate body up to the hook.
        if (FindImmediateEnclosingNestedBody(rootInvocation) is { } nestedHookBody)
        {
            TraceSynchronousExecution(
                nestedHookBody,
                stopAtRootInvocation: true,
                stopAtAwait: true,
                stopAtBaseSetParameters: false,
                setParamsState: null,
                rootInvocation,
                known,
                context,
                models,
                freshPreHookNodes,
                activeStack,
                helperCache);
        }

        // A traced SetParametersAsync (or helper) with goto or a label: nothing is known to be stale (silence over a guess).
        if (unstructured)
        {
            preSetParamsNodes.Clear();
        }

        var preHookNodes = new HashSet<SyntaxNode>(freshPreHookNodes);
        var staleParamNodes = new HashSet<SyntaxNode>(preSetParamsNodes);

        var factoryCache = new Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)>(HelperTraceKeyComparer.Instance);
        foreach (var arg in inspectedArgs)
        {
            TraceFactoryArgument(arg.Value, rootInvocation, known, context, models, factoryNodes, activeStack, factoryCache);
        }

        return new LifecycleContext(
            preHookNodes,
            setParamsLocalPreHookNodes,
            setParamsGuaranteedMemberOuterWrites,
            setParamsGuaranteedMemberLeafWrites,
            setParamsSurvivingStaleMemberLeafWrites,
            trackedMemberLeafWrites,
            setParamsGuaranteedLocalOuterWrites,
            setParamsGuaranteedLocalLeafWrites,
            setParamsSurvivingStaleLocalLeafWrites,
            trackedLocalLeafWrites,
            midBodyStaleObservedLocals,
            staleParamNodes,
            staleEnteredCallNodes,
            factoryNodes,
            models,
            bailed: unstructured);
    }

    private static bool CanRuntimeTypeExecuteHook(
        INamedTypeSymbol runtimeType,
        INamedTypeSymbol hookContainingTypeDef,
        ISymbol? hookContainingSymbol,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models)
    {
        if (SymbolEqualityComparer.Default.Equals(runtimeType.OriginalDefinition, hookContainingTypeDef))
        {
            return true;
        }

        var targetMethod = GetOwningMethodSymbol(hookContainingSymbol);
        if (targetMethod is null)
        {
            return true;
        }

        var targetMethodDef = targetMethod.OriginalDefinition;
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var worklist = new Queue<IMethodSymbol>();
        var claimedVirtualRoots = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);

        void Enqueue(IMethodSymbol? candidate)
        {
            if (candidate is null || candidate.IsAbstract || candidate.IsImplicitlyDeclared)
            {
                return;
            }

            var def = candidate.OriginalDefinition;
            if (visited.Add(def))
            {
                worklist.Enqueue(def);
            }
        }

        void ScanOperationForMemberCalls(IOperation? op)
        {
            if (op is null)
            {
                return;
            }

            if (op is IInvocationOperation inv &&
                !inv.TargetMethod.IsStatic &&
                inv.TargetMethod.MethodKind != MethodKind.LocalFunction &&
                UnwrapParentheses(inv.Instance) is null or IInstanceReferenceOperation)
            {
                if (inv.Instance?.Syntax is BaseExpressionSyntax || !inv.IsVirtual)
                {
                    Enqueue(inv.TargetMethod);
                }
                else
                {
                    Enqueue(FindMostDerivedMethodOnRuntimeType(runtimeType, inv.TargetMethod, known));
                }
            }
            else if (op is IMethodReferenceOperation mRef &&
                     !mRef.Method.IsStatic &&
                     mRef.Method.MethodKind != MethodKind.LocalFunction &&
                     UnwrapParentheses(mRef.Instance) is null or IInstanceReferenceOperation)
            {
                if (mRef.Instance?.Syntax is BaseExpressionSyntax || !mRef.IsVirtual)
                {
                    Enqueue(mRef.Method);
                }
                else
                {
                    Enqueue(FindMostDerivedMethodOnRuntimeType(runtimeType, mRef.Method, known));
                }
            }
            else if (op is IPropertyReferenceOperation pRef &&
                     !pRef.Property.IsStatic &&
                     UnwrapParentheses(pRef.Instance) is null or IInstanceReferenceOperation)
            {
                var isBase = pRef.Instance?.Syntax is BaseExpressionSyntax;
                if (pRef.Property.GetMethod is { } getter)
                {
                    Enqueue(isBase ? getter : FindMostDerivedMethodOnRuntimeType(runtimeType, getter, known));
                }

                if (pRef.Property.SetMethod is { } setter)
                {
                    Enqueue(isBase ? setter : FindMostDerivedMethodOnRuntimeType(runtimeType, setter, known));
                }
            }
            else if (op is IEventAssignmentOperation evAssign &&
                     evAssign.EventReference is IEventReferenceOperation evRef &&
                     !evRef.Event.IsStatic &&
                     UnwrapParentheses(evRef.Instance) is null or IInstanceReferenceOperation)
            {
                var isBase = evRef.Instance?.Syntax is BaseExpressionSyntax;
                var acc = evAssign.Adds ? evRef.Event.AddMethod : evRef.Event.RemoveMethod;
                if (acc is not null)
                {
                    Enqueue(isBase ? acc : FindMostDerivedMethodOnRuntimeType(runtimeType, acc, known));
                }
            }

            foreach (var child in op.ChildOperations)
            {
                ScanOperationForMemberCalls(child);
            }
        }

        for (var cur = runtimeType.OriginalDefinition;
             cur is not null && cur.SpecialType != SpecialType.System_Object && !known.IsHookHost(cur);
             cur = cur.BaseType?.OriginalDefinition)
        {
            foreach (var member in cur.GetMembers())
            {
                if (member is IFieldSymbol or IPropertySymbol && !member.IsImplicitlyDeclared)
                {
                    foreach (var syntaxRef in BodyReferences(member))
                    {
                        var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                        if (!models.TryGetValue(syntaxRef.SyntaxTree, out var model))
                        {
                            model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
                            models[syntaxRef.SyntaxTree] = model;
                        }

                        if (model.GetOperation(syntax, context.CancellationToken) is { } initOp)
                        {
                            ScanOperationForMemberCalls(initOp);
                        }
                    }
                }

                if (member is not IMethodSymbol { IsImplicitlyDeclared: false } m)
                {
                    continue;
                }

                var mDef = m.OriginalDefinition;
                if (mDef.IsVirtual || mDef.IsOverride || mDef.IsAbstract)
                {
                    var vRoot = KnownSymbols.ExtractRootMethodDefinition(mDef);
                    if (claimedVirtualRoots.Add(vRoot) && !mDef.IsAbstract)
                    {
                        Enqueue(mDef);
                    }
                }
                // A non-virtual helper is not a seed, whatever its accessibility: a hook only runs during render, so it
                // runs for this runtime type only if a constructor it chains through or an override the runtime calls
                // reaches it. Constructors are seeded below, along the runtime type's own chain.
            }
        }

        foreach (var ctor in ConstructorChainOf(runtimeType.OriginalDefinition, known, rootInvocation, context))
        {
            Enqueue(ctor);
        }

        if (visited.Contains(targetMethodDef))
        {
            return true;
        }

        while (worklist.Count > 0)
        {
            var current = worklist.Dequeue();
            if (SymbolEqualityComparer.Default.Equals(current, targetMethodDef))
            {
                return true;
            }

            foreach (var bodyOp in GetCallableBodyOperations(current, rootInvocation, context, models))
            {
                ScanOperationForMemberCalls(bodyOp);
                if (visited.Contains(targetMethodDef))
                {
                    return true;
                }
            }
        }

        return visited.Contains(targetMethodDef);
    }

    /// <summary>
    /// The constructors an instance of <paramref name="runtimeType"/> runs: its own instance constructors, then each one's
    /// target as <see cref="ChainedConstructor"/> binds it, up to the hook host. A base constructor no chain reaches is
    /// not taken to run for this type (when a link is unknown, the chain stops: silence over a guess).
    /// </summary>
    private static List<IMethodSymbol> ConstructorChainOf(
        INamedTypeSymbol runtimeType,
        KnownSymbols known,
        IInvocationOperation rootInvocation,
        OperationAnalysisContext context)
    {
        var result = new List<IMethodSymbol>();
        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<IMethodSymbol>();
        foreach (var ctor in runtimeType.InstanceConstructors)
        {
            pending.Push(ctor.OriginalDefinition);
        }

        while (pending.Count > 0)
        {
            var ctor = pending.Pop();
            if (!seen.Add(ctor) || ctor.ContainingType is not { } type || known.IsHookHost(type))
            {
                continue;
            }

            result.Add(ctor);
            if (ChainedConstructor(ctor, rootInvocation, context) is { } next)
            {
                pending.Push(next.OriginalDefinition);
            }
        }

        return result;
    }

    /// <summary>
    /// The constructor <paramref name="ctor"/> chains to, as the compiler bound it: an explicit <c>: this(…)</c> /
    /// <c>: base(…)</c>, a primary constructor's base arguments, or the implicit <c>base()</c> of a declared constructor
    /// (the initializer in its <see cref="IConstructorBodyOperation"/>). A constructor with no syntax of its own (the
    /// implicit default one) has nothing to bind; it is known to chain to the base type's accessible parameterless
    /// constructor when there is one (no other candidate can beat it), and is unknown otherwise. Unknown is
    /// <see langword="null"/>: the chain stops there, so no hook is taken to run through it.
    /// </summary>
    private static IMethodSymbol? ChainedConstructor(IMethodSymbol ctor, IInvocationOperation rootInvocation, OperationAnalysisContext context)
    {
        foreach (var syntaxRef in BodyReferences(ctor))
        {
            var syntax = syntaxRef.GetSyntax(context.CancellationToken);
            var model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
            switch (syntax)
            {
                case ConstructorDeclarationSyntax { Initializer: { } initializer }:
                    return model.GetSymbolInfo(initializer, context.CancellationToken).Symbol as IMethodSymbol;
                case ConstructorDeclarationSyntax declaration:
                    return model.GetOperation(declaration, context.CancellationToken) is IConstructorBodyOperation { Initializer: { } implicitInitializer }
                        ? implicitInitializer.DescendantsAndSelf().OfType<IInvocationOperation>().FirstOrDefault()?.TargetMethod
                        : null;
                case TypeDeclarationSyntax { BaseList.Types: var baseTypes } when baseTypes.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault() is { } primaryBase:
                    return model.GetSymbolInfo(primaryBase, context.CancellationToken).Symbol as IMethodSymbol;
            }
        }

        return ctor.ContainingType.BaseType?.InstanceConstructors.FirstOrDefault(candidate =>
            candidate.Parameters.IsEmpty && context.Compilation.IsSymbolAccessibleWithin(candidate, ctor.ContainingType));
    }

    private static IMethodSymbol FindMostDerivedMethodOnRuntimeType(
        INamedTypeSymbol runtimeType,
        IMethodSymbol targetMethod,
        KnownSymbols known)
    {
        var def = targetMethod.OriginalDefinition;
        if (!def.IsVirtual && !def.IsOverride && !def.IsAbstract)
        {
            return def;
        }

        var rootDef = KnownSymbols.ExtractRootMethodDefinition(def);
        for (var cur = runtimeType.OriginalDefinition;
             cur is not null && cur.SpecialType != SpecialType.System_Object && !known.IsHookHost(cur);
             cur = cur.BaseType?.OriginalDefinition)
        {
            foreach (var member in cur.GetMembers(def.Name))
            {
                if (member is IMethodSymbol { IsImplicitlyDeclared: false, IsStatic: false, IsAbstract: false } candidate &&
                    (candidate.IsOverride || candidate.IsVirtual) &&
                    SymbolEqualityComparer.Default.Equals(KnownSymbols.ExtractRootMethodDefinition(candidate), rootDef))
                {
                    return candidate.OriginalDefinition;
                }
            }
        }

        return def;
    }

    private static bool HasStrictSubtypeInList(INamedTypeSymbol candidateBase, IReadOnlyCollection<INamedTypeSymbol> types)
    {
        foreach (var other in types)
        {
            for (var cur = other.BaseType; cur is not null && cur.SpecialType != SpecialType.System_Object; cur = cur.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(cur.OriginalDefinition, candidateBase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IMethodSymbol? FindMostDerivedSetParametersOverride(INamedTypeSymbol runtimeType, KnownSymbols known)
    {
        for (var cur = runtimeType;
             cur is not null && cur.SpecialType != SpecialType.System_Object && !known.IsHookHost(cur);
             cur = cur.BaseType)
        {
            foreach (var member in cur.OriginalDefinition.GetMembers("SetParametersAsync"))
            {
                if (member is IMethodSymbol { IsImplicitlyDeclared: false, IsStatic: false, IsAbstract: false } m &&
                    !BodyReferences(m).IsEmpty &&
                    known.IsComponentSetParametersMethod(m))
                {
                    return m.OriginalDefinition;
                }
            }
        }

        return null;
    }

    private static SetParamsTargetAccumulator TraceSetParametersEntry(
        IMethodSymbol methodDef,
        bool stopAtRootInvocation,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<SyntaxNode> staleParamNodes,
        HashSet<SyntaxNode> staleEnteredCallNodes,
        HashSet<SyntaxNode> trackedMemberLeafWrites,
        HashSet<SyntaxNode> trackedLocalLeafWrites,
        HashSet<ILocalSymbol> midBodyStaleObservedLocals,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        var result = new SetParamsTargetAccumulator();
        if (methodDef.IsAbstract || methodDef.IsImplicitlyDeclared || !activeStack.Add(methodDef))
        {
            return result;
        }

        try
        {
            foreach (var bodyOp in GetCallableBodyOperations(methodDef, rootInvocation, context, models))
            {
                var traceCtx = new SetParamsTraceContext(staleEnteredCallNodes, trackedMemberLeafWrites, trackedLocalLeafWrites, midBodyStaleObservedLocals);
                var initialPaths = new List<SetParamsTracePath> { new() };
                var frame = new SetParamsCallFrame(bodyOp, initialPaths);
                TraceSetParametersOperation(
                    bodyOp,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait: false,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);

                foreach (var kvp in frame.PendingBranches)
                {
                    foreach (var pendingPath in kvp.Value)
                    {
                        traceCtx.ReachedBase.Record(pendingPath);
                        if (stopAtRootInvocation)
                        {
                            traceCtx.ReachedRoot.Record(pendingPath);
                        }
                    }
                }

                frame.PendingBranches.Clear();
                result.Unstructured |= traceCtx.Unstructured;

                foreach (var openPath in frame.OpenPaths)
                {
                    if (openPath.QueuedRenderViaStateHasChanged)
                    {
                        traceCtx.ReachedBase.Record(openPath);
                    }
                    else
                    {
                        result.RecordExitStaleSurvivals(openPath);
                    }
                }

                foreach (var retPath in frame.ReturnedPaths)
                {
                    if (retPath.QueuedRenderViaStateHasChanged)
                    {
                        traceCtx.ReachedBase.Record(retPath);
                    }
                    else
                    {
                        result.RecordExitStaleSurvivals(retPath);
                    }
                }

                var chosenTarget = stopAtRootInvocation && traceCtx.ReachedRoot.HasAnyPath
                    ? traceCtx.ReachedRoot
                    : traceCtx.ReachedBase;
                if (chosenTarget.HasAnyPath)
                {
                    result.ExecutedNodes.UnionWith(chosenTarget.ExecutedNodes);
                    foreach (var kvp in chosenTarget.LiveMemberOuterWriteNodes)
                    {
                        if (!result.LiveMemberOuterWriteNodes.TryGetValue(kvp.Key, out var set))
                        {
                            set = [];
                            result.LiveMemberOuterWriteNodes[kvp.Key] = set;
                        }

                        set.UnionWith(kvp.Value);
                    }

                    foreach (var kvp in chosenTarget.LiveMemberLeafWriteNodes)
                    {
                        if (!result.LiveMemberLeafWriteNodes.TryGetValue(kvp.Key, out var set))
                        {
                            set = [];
                            result.LiveMemberLeafWriteNodes[kvp.Key] = set;
                        }

                        set.UnionWith(kvp.Value);
                    }

                    foreach (var kvp in chosenTarget.SurvivingStaleMemberLeafWrites)
                    {
                        if (!result.SurvivingStaleMemberLeafWrites.TryGetValue(kvp.Key, out var set))
                        {
                            set = [];
                            result.SurvivingStaleMemberLeafWrites[kvp.Key] = set;
                        }

                        set.UnionWith(kvp.Value);
                    }

                    foreach (var kvp in chosenTarget.LiveLocalOuterWriteNodes)
                    {
                        if (!result.LiveLocalOuterWriteNodes.TryGetValue(kvp.Key, out var set))
                        {
                            set = [];
                            result.LiveLocalOuterWriteNodes[kvp.Key] = set;
                        }

                        set.UnionWith(kvp.Value);
                    }

                    foreach (var kvp in chosenTarget.LiveLocalLeafWriteNodes)
                    {
                        if (!result.LiveLocalLeafWriteNodes.TryGetValue(kvp.Key, out var set))
                        {
                            set = [];
                            result.LiveLocalLeafWriteNodes[kvp.Key] = set;
                        }

                        set.UnionWith(kvp.Value);
                    }

                    foreach (var kvp in chosenTarget.SurvivingStaleLocalLeafWrites)
                    {
                        if (!result.SurvivingStaleLocalLeafWrites.TryGetValue(kvp.Key, out var set))
                        {
                            set = [];
                            result.SurvivingStaleLocalLeafWrites[kvp.Key] = set;
                        }

                        set.UnionWith(kvp.Value);
                    }

                    if (!result.HasAnyPath)
                    {
                        result.HasAnyPath = true;
                        foreach (var m in chosenTarget.GuaranteedMembers)
                        {
                            result.GuaranteedMembers.Add(m);
                        }

                        foreach (var l in chosenTarget.GuaranteedLocals)
                        {
                            result.GuaranteedLocals.Add(l);
                        }
                    }
                    else
                    {
                        result.GuaranteedMembers.IntersectWith(chosenTarget.GuaranteedMembers);
                        result.GuaranteedLocals.IntersectWith(chosenTarget.GuaranteedLocals);
                    }
                }
            }
        }
        finally
        {
            activeStack.Remove(methodDef);
        }

        return result;
    }

    private static IEnumerable<IOperation> GetCallableBodyOperations(
        IMethodSymbol methodDef,
        IInvocationOperation rootInvocation,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models)
    {
        foreach (var syntaxRef in BodyReferences(methodDef))
        {
            var syntax = syntaxRef.GetSyntax(context.CancellationToken);
            if (syntax is BaseMethodDeclarationSyntax mDecl && mDecl.Body is null && mDecl.ExpressionBody is null)
            {
                continue;
            }

            if (syntax is AccessorDeclarationSyntax aDecl && aDecl.Body is null && aDecl.ExpressionBody is null)
            {
                continue;
            }

            if (!models.TryGetValue(syntaxRef.SyntaxTree, out var model))
            {
                model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
                models[syntaxRef.SyntaxTree] = model;
            }

            if (model.GetOperation(syntax, context.CancellationToken) is IMethodBodyBaseOperation methodBody)
            {
                if (methodBody is IConstructorBodyOperation { Initializer: { } ctorInitializer })
                {
                    // `: base(RenderCore())` runs before the body.
                    yield return ctorInitializer;
                }

                var body = methodBody.BlockBody ?? methodBody.ExpressionBody;
                if (body is not null)
                {
                    yield return body;
                }

                continue;
            }

            if (syntax is BaseMethodDeclarationSyntax { Body: { } blockSyntax } &&
                model.GetOperation(blockSyntax, context.CancellationToken) is { } blockOp)
            {
                yield return blockOp;
                continue;
            }

            if (syntax is BaseMethodDeclarationSyntax { ExpressionBody.Expression: { } exprSyntax } &&
                model.GetOperation(exprSyntax, context.CancellationToken) is { } exprOp)
            {
                yield return exprOp;
                continue;
            }

            if (syntax is AccessorDeclarationSyntax { Body: { } accBlockSyntax } &&
                model.GetOperation(accBlockSyntax, context.CancellationToken) is { } accBlockOp)
            {
                yield return accBlockOp;
                continue;
            }

            if (syntax is AccessorDeclarationSyntax { ExpressionBody.Expression: { } accExprSyntax } &&
                model.GetOperation(accExprSyntax, context.CancellationToken) is { } accExprOp)
            {
                yield return accExprOp;
                continue;
            }

            foreach (var fallbackOp in GetOperationsForSyntax(syntax, model, context.CancellationToken))
            {
                yield return fallbackOp;
            }
        }
    }

    private static List<SetParamsTracePath> CloneSetParamsPaths(List<SetParamsTracePath> source)
    {
        var list = new List<SetParamsTracePath>(source.Count);
        foreach (var path in source)
        {
            list.Add(path.Clone());
        }

        return list;
    }

    private static void CompactOpenPaths(List<SetParamsTracePath> paths)
    {
        if (paths.Count <= 1)
        {
            return;
        }

        for (var i = 0; i < paths.Count; i++)
        {
            var keeper = paths[i];
            for (var j = paths.Count - 1; j > i; j--)
            {
                if (keeper.HasSameSignature(paths[j]))
                {
                    keeper.MergeExactFrom(paths[j]);
                    paths.RemoveAt(j);
                }
            }
        }

        while (paths.Count > MaxSetParamsOpenPaths)
        {
            var last = paths[paths.Count - 1];
            paths.RemoveAt(paths.Count - 1);
            paths[paths.Count - 1].WidenConservativelyFrom(last);
        }
    }

    private static void RecordSyntaxOnOpenPaths(
        SyntaxNode syntax,
        List<SetParamsTracePath> openPaths,
        HashSet<SyntaxNode> staleParamNodes)
    {
        var anyStale = false;
        foreach (var path in openPaths)
        {
            path.ExecutedNodes.Add(syntax);
            if (!path.AppliedParameters)
            {
                anyStale = true;
            }
        }

        if (anyStale)
        {
            staleParamNodes.Add(syntax);
        }
    }

    private static void AddPendingBranchPaths(
        Dictionary<ILabelSymbol, List<SetParamsTracePath>> pendingBranches,
        ILabelSymbol targetLabel,
        List<SetParamsTracePath> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        if (!pendingBranches.TryGetValue(targetLabel, out var list))
        {
            list = [];
            pendingBranches[targetLabel] = list;
        }

        list.AddRange(paths);
        CompactOpenPaths(list);
    }

    private static void RecordStaleEnteredCallIfAny(
        SyntaxNode callSyntax,
        List<SetParamsTracePath> openPaths,
        SetParamsTraceContext traceCtx)
    {
        foreach (var path in openPaths)
        {
            if (!path.AppliedParameters)
            {
                traceCtx.StaleEnteredCallNodes.Add(callSyntax);
                return;
            }
        }
    }

    private static void ScanCapturedLocalReadsInNestedOperation(
        IOperation? node,
        List<SetParamsTracePath> openPaths,
        SetParamsTraceContext traceCtx)
    {
        if (node is null || openPaths.Count == 0)
        {
            return;
        }

        if (node is ILocalReferenceOperation { Local.IsRef: false } localRef)
        {
            var isPureSimpleWrite = localRef.Parent is ISimpleAssignmentOperation { IsRef: false } sa &&
                                    UnwrapParentheses(sa.Target) == localRef;
            if (!isPureSimpleWrite)
            {
                foreach (var path in openPaths)
                {
                    if (path.LocalWrites.TryGetValue(localRef.Local, out var currentWrites))
                    {
                        foreach (var lw in currentWrites)
                        {
                            if (lw.IsStale)
                            {
                                traceCtx.MidBodyStaleObservedLocals.Add(localRef.Local);
                                break;
                            }
                        }
                    }
                }
            }
        }

        foreach (var child in node.ChildOperations)
        {
            ScanCapturedLocalReadsInNestedOperation(child, openPaths, traceCtx);
        }
    }

    private static void TraceSetParametersOperation(
        IOperation? node,
        SetParamsCallFrame frame,
        SetParamsTraceContext traceCtx,
        bool stopAtRootInvocation,
        bool stopAtAwait,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<SyntaxNode> staleParamNodes,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        if (node is null || frame.OpenPaths.Count == 0)
        {
            return;
        }

        context.CancellationToken.ThrowIfCancellationRequested();

        if (stopAtRootInvocation && node == rootInvocation)
        {
            foreach (var child in node.ChildOperations)
            {
                TraceSetParametersOperation(
                    child,
                    frame,
                    traceCtx,
                    stopAtRootInvocation: false,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
            }

            RecordSyntaxOnOpenPaths(node.Syntax, frame.OpenPaths, staleParamNodes);
            foreach (var path in frame.OpenPaths)
            {
                traceCtx.ReachedRoot.Record(path);
            }

            frame.OpenPaths.Clear();
            return;
        }

        if (node is IAnonymousFunctionOperation anonFunc)
        {
            if (stopAtRootInvocation && IsDescendantOf(rootInvocation, anonFunc))
            {
                TraceSetParametersOperation(
                    anonFunc.Body,
                    frame,
                    traceCtx,
                    stopAtRootInvocation: true,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                return;
            }

            ScanCapturedLocalReadsInNestedOperation(anonFunc.Body, frame.OpenPaths, traceCtx);
            RecordSyntaxOnOpenPaths(node.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is ILocalFunctionOperation)
        {
            return;
        }

        if (node is IMethodBodyBaseOperation methodBody)
        {
            TraceSetParametersOperation(
                methodBody.BlockBody ?? methodBody.ExpressionBody,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            return;
        }

        // goto and labels are not traced: the whole SetParametersAsync analysis bails (see SetParamsTraceContext.Unstructured).
        if (node is ILabeledOperation or IBranchOperation { BranchKind: BranchKind.GoTo })
        {
            traceCtx.Unstructured = true;
            frame.OpenPaths.Clear();
            return;
        }

        if (node is IBlockOperation blockOp)
        {
            var hasYieldingAsyncUsingDecl = false;
            foreach (var stmt in blockOp.Operations)
            {
                if (frame.OpenPaths.Count == 0)
                {
                    break;
                }

                if (stmt is IUsingDeclarationOperation { IsAsynchronous: true } asyncUsingDecl)
                {
                    TraceSetParametersOperation(
                        asyncUsingDecl.DeclarationGroup,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                    RecordSyntaxOnOpenPaths(asyncUsingDecl.Syntax, frame.OpenPaths, staleParamNodes);
                    if (stopAtAwait &&
                        !IsKnownSynchronouslyDisposedResources(asyncUsingDecl.DeclarationGroup, rootInvocation, known, context, models, activeStack, helperCache))
                    {
                        hasYieldingAsyncUsingDecl = true;
                    }

                    continue;
                }

                TraceSetParametersOperation(
                    stmt,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
            }


            CompactOpenPaths(frame.OpenPaths);
            RecordSyntaxOnOpenPaths(blockOp.Syntax, frame.OpenPaths, staleParamNodes);
            if (stopAtAwait && hasYieldingAsyncUsingDecl && frame.OpenPaths.Count > 0)
            {
                frame.YieldedPaths.AddRange(frame.OpenPaths);
                frame.OpenPaths.Clear();
            }

            return;
        }

        if (node is IReturnOperation returnOp)
        {
            TraceSetParametersOperation(
                returnOp.ReturnedValue,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            if (frame.OpenPaths.Count > 0)
            {
                RecordSyntaxOnOpenPaths(returnOp.Syntax, frame.OpenPaths, staleParamNodes);
                frame.ReturnedPaths.AddRange(frame.OpenPaths);
                frame.OpenPaths.Clear();
            }

            return;
        }

        if (node is IThrowOperation throwOp)
        {
            TraceSetParametersOperation(
                throwOp.Exception,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            if (frame.OpenPaths.Count > 0)
            {
                RecordSyntaxOnOpenPaths(throwOp.Syntax, frame.OpenPaths, staleParamNodes);
                frame.ThrownPaths.AddRange(frame.OpenPaths);
                frame.OpenPaths.Clear();
            }

            return;
        }

        if (node is IBranchOperation branchOp)
        {
            RecordSyntaxOnOpenPaths(branchOp.Syntax, frame.OpenPaths, staleParamNodes);
            if (branchOp.Target is { } targetLabel)
            {
                AddPendingBranchPaths(frame.PendingBranches, targetLabel, frame.OpenPaths);
            }

            frame.OpenPaths.Clear();
            return;
        }

        if (node is IConditionalOperation conditional)
        {
            TraceSetParametersOperation(
                conditional.Condition,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            if (frame.OpenPaths.Count == 0)
            {
                return;
            }

            if (conditional.Condition.ConstantValue is { HasValue: true, Value: bool constCond })
            {
                var takenBranch = constCond ? conditional.WhenTrue : conditional.WhenFalse;
                if (takenBranch is not null)
                {
                    TraceSetParametersOperation(
                        takenBranch,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                }

                RecordSyntaxOnOpenPaths(conditional.Syntax, frame.OpenPaths, staleParamNodes);
                return;
            }

            var falsePaths = CloneSetParamsPaths(frame.OpenPaths);
            TraceSetParametersOperation(
                conditional.WhenTrue,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            var trueOpen = frame.OpenPaths;

            if (conditional.WhenFalse is not null)
            {
                frame.OpenPaths = falsePaths;
                TraceSetParametersOperation(
                    conditional.WhenFalse,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                falsePaths = frame.OpenPaths;
            }

            trueOpen.AddRange(falsePaths);
            CompactOpenPaths(trueOpen);
            frame.OpenPaths = trueOpen;
            RecordSyntaxOnOpenPaths(conditional.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } shortCircuitBin)
        {
            TraceSetParametersOperation(
                shortCircuitBin.LeftOperand,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            if (frame.OpenPaths.Count == 0)
            {
                return;
            }

            if (shortCircuitBin.LeftOperand.ConstantValue is { HasValue: true, Value: bool leftConst })
            {
                var evalRight = shortCircuitBin.OperatorKind == BinaryOperatorKind.ConditionalAnd ? leftConst : !leftConst;
                if (evalRight)
                {
                    TraceSetParametersOperation(
                        shortCircuitBin.RightOperand,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                }

                RecordSyntaxOnOpenPaths(shortCircuitBin.Syntax, frame.OpenPaths, staleParamNodes);
                return;
            }

            var skipRightPaths = CloneSetParamsPaths(frame.OpenPaths);
            TraceSetParametersOperation(
                shortCircuitBin.RightOperand,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            frame.OpenPaths.AddRange(skipRightPaths);
            CompactOpenPaths(frame.OpenPaths);
            RecordSyntaxOnOpenPaths(shortCircuitBin.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is ICoalesceOperation coalesceOp)
        {
            TraceSetParametersOperation(
                coalesceOp.Value,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            if (frame.OpenPaths.Count == 0)
            {
                return;
            }

            var nonNullPaths = CloneSetParamsPaths(frame.OpenPaths);
            TraceSetParametersOperation(
                coalesceOp.WhenNull,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            frame.OpenPaths.AddRange(nonNullPaths);
            CompactOpenPaths(frame.OpenPaths);
            RecordSyntaxOnOpenPaths(coalesceOp.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is IConditionalAccessOperation condAccessOp)
        {
            TraceSetParametersOperation(
                condAccessOp.Operation,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            if (frame.OpenPaths.Count == 0)
            {
                return;
            }

            var nullReceiverPaths = CloneSetParamsPaths(frame.OpenPaths);
            TraceSetParametersOperation(
                condAccessOp.WhenNotNull,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            frame.OpenPaths.AddRange(nullReceiverPaths);
            CompactOpenPaths(frame.OpenPaths);
            RecordSyntaxOnOpenPaths(condAccessOp.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is ISwitchOperation switchOp)
        {
            var postSwitchPaths = new List<SetParamsTracePath>();
            List<SetParamsTracePath>? preSwitchPaths = null;
            var isExhaustive = true;

            if (frame.OpenPaths.Count > 0)
            {
                TraceSetParametersOperation(
                    switchOp.Value,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.OpenPaths.Count == 0)
                {
                    return;
                }

                preSwitchPaths = frame.OpenPaths;
                isExhaustive = IsExhaustiveSwitchStatement(switchOp);

                if (preSwitchPaths.Count > 0)
                {
                    foreach (var switchCase in switchOp.Cases)
                    {
                        var clauseOpenPaths = new List<SetParamsTracePath>();
                        var hasReachableClause = false;
                        foreach (var clause in switchCase.Clauses)
                        {
                            if (clause is IPatternCaseClauseOperation { Guard.ConstantValue: { HasValue: true, Value: false } })
                            {
                                continue;
                            }

                            hasReachableClause = true;
                            frame.OpenPaths = CloneSetParamsPaths(preSwitchPaths);
                            TraceSetParametersOperation(
                                clause,
                                frame,
                                traceCtx,
                                stopAtRootInvocation,
                                stopAtAwait,
                                rootInvocation,
                                known,
                                context,
                                models,
                                staleParamNodes,
                                activeStack,
                                helperCache);
                            clauseOpenPaths.AddRange(frame.OpenPaths);
                        }

                        if (!hasReachableClause)
                        {
                            continue;
                        }

                        CompactOpenPaths(clauseOpenPaths);
                        frame.OpenPaths = clauseOpenPaths;
                        foreach (var bodyStmt in switchCase.Body)
                        {
                            if (frame.OpenPaths.Count == 0)
                            {
                                break;
                            }

                            TraceSetParametersOperation(
                                bodyStmt,
                                frame,
                                traceCtx,
                                stopAtRootInvocation,
                                stopAtAwait,
                                rootInvocation,
                                known,
                                context,
                                models,
                                staleParamNodes,
                                activeStack,
                                helperCache);
                        }

                        postSwitchPaths.AddRange(frame.OpenPaths);
                        if (frame.PendingBranches.TryGetValue(switchOp.ExitLabel, out var breakPaths))
                        {
                            frame.PendingBranches.Remove(switchOp.ExitLabel);
                            postSwitchPaths.AddRange(breakPaths);
                        }
                    }
                }
            }

            if (!isExhaustive && preSwitchPaths is { Count: > 0 })
            {
                postSwitchPaths.AddRange(CloneSetParamsPaths(preSwitchPaths));
            }

            CompactOpenPaths(postSwitchPaths);
            frame.OpenPaths = postSwitchPaths;
            RecordSyntaxOnOpenPaths(switchOp.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is ISwitchExpressionOperation switchExpr)
        {
            TraceSetParametersOperation(
                switchExpr.Value,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            if (frame.OpenPaths.Count == 0 || switchExpr.Arms.IsEmpty)
            {
                return;
            }

            var preExprPaths = frame.OpenPaths;
            var postArmPaths = new List<SetParamsTracePath>();
            foreach (var arm in switchExpr.Arms)
            {
                if (arm.Guard?.ConstantValue is { HasValue: true, Value: false })
                {
                    continue;
                }

                frame.OpenPaths = CloneSetParamsPaths(preExprPaths);
                TraceSetParametersOperation(
                    arm,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                postArmPaths.AddRange(frame.OpenPaths);
            }

            CompactOpenPaths(postArmPaths);
            frame.OpenPaths = postArmPaths;
            RecordSyntaxOnOpenPaths(switchExpr.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is ITryOperation tryOp)
        {
            var preTryPaths = !tryOp.Catches.IsEmpty ? CloneSetParamsPaths(frame.OpenPaths) : null;
            var outerReturnedCount = frame.ReturnedPaths.Count;
            var outerThrownCount = frame.ThrownPaths.Count;

            TraceSetParametersOperation(
                tryOp.Body,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);

            var postTryOpen = frame.OpenPaths;
            List<SetParamsTracePath>? bodyThrown = null;
            if (!tryOp.Catches.IsEmpty && frame.ThrownPaths.Count > outerThrownCount)
            {
                bodyThrown = frame.ThrownPaths.GetRange(outerThrownCount, frame.ThrownPaths.Count - outerThrownCount);
                frame.ThrownPaths.RemoveRange(outerThrownCount, frame.ThrownPaths.Count - outerThrownCount);
            }

            foreach (var catchClause in tryOp.Catches)
            {
                var catchEntry = CloneSetParamsPaths(preTryPaths!);
                if (bodyThrown is not null)
                {
                    catchEntry.AddRange(CloneSetParamsPaths(bodyThrown));
                    CompactOpenPaths(catchEntry);
                }

                frame.OpenPaths = catchEntry;
                TraceSetParametersOperation(
                    catchClause,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                postTryOpen.AddRange(frame.OpenPaths);
            }

            CompactOpenPaths(postTryOpen);
            frame.OpenPaths = postTryOpen;

            if (tryOp.Finally is not null)
            {
                if (frame.OpenPaths.Count > 0)
                {
                    TraceSetParametersOperation(
                        tryOp.Finally,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                }

                if (frame.ReturnedPaths.Count > outerReturnedCount)
                {
                    var pendingReturns = frame.ReturnedPaths.GetRange(outerReturnedCount, frame.ReturnedPaths.Count - outerReturnedCount);
                    frame.ReturnedPaths.RemoveRange(outerReturnedCount, frame.ReturnedPaths.Count - outerReturnedCount);
                    var savedOpen = frame.OpenPaths;
                    frame.OpenPaths = pendingReturns;
                    TraceSetParametersOperation(
                        tryOp.Finally,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                    frame.ReturnedPaths.AddRange(frame.OpenPaths);
                    frame.OpenPaths = savedOpen;
                }

                if (frame.ThrownPaths.Count > outerThrownCount)
                {
                    var pendingThrows = frame.ThrownPaths.GetRange(outerThrownCount, frame.ThrownPaths.Count - outerThrownCount);
                    frame.ThrownPaths.RemoveRange(outerThrownCount, frame.ThrownPaths.Count - outerThrownCount);
                    var savedOpen = frame.OpenPaths;
                    frame.OpenPaths = pendingThrows;
                    TraceSetParametersOperation(
                        tryOp.Finally,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                    frame.ThrownPaths.AddRange(frame.OpenPaths);
                    frame.OpenPaths = savedOpen;
                }
            }

            RecordSyntaxOnOpenPaths(tryOp.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is ILoopOperation loopOp)
        {
            if (loopOp is IForEachLoopOperation forEachLoop)
            {
                TraceSetParametersOperation(
                    forEachLoop.Collection,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.OpenPaths.Count == 0)
                {
                    return;
                }

                if (forEachLoop.IsAsynchronous &&
                    stopAtAwait &&
                    !IsKnownSynchronouslyCompletedAsyncEnumerable(
                        forEachLoop.Collection,
                        rootInvocation,
                        known,
                        context,
                        models,
                        activeStack,
                        helperCache,
                        depth: 0))
                {
                    frame.YieldedPaths.AddRange(frame.OpenPaths);
                    frame.OpenPaths.Clear();
                    return;
                }

                // Iteration counts are not tracked: a loop body is taken to run at least once (see the Scope notes).
                TraceSetParametersOperation(
                    forEachLoop.Body,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.PendingBranches.TryGetValue(forEachLoop.ContinueLabel, out var feCont))
                {
                    frame.PendingBranches.Remove(forEachLoop.ContinueLabel);
                    frame.OpenPaths.AddRange(feCont);
                }

                if (frame.PendingBranches.TryGetValue(forEachLoop.ExitLabel, out var feBreak))
                {
                    frame.PendingBranches.Remove(forEachLoop.ExitLabel);
                    frame.OpenPaths.AddRange(feBreak);
                }

                CompactOpenPaths(frame.OpenPaths);
                RecordSyntaxOnOpenPaths(forEachLoop.Syntax, frame.OpenPaths, staleParamNodes);
                return;
            }

            if (loopOp is IWhileLoopOperation whileLoop)
            {
                if (whileLoop.ConditionIsTop)
                {
                    TraceSetParametersOperation(
                        whileLoop.Condition,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                    if (frame.OpenPaths.Count == 0)
                    {
                        return;
                    }

                    if (whileLoop.Condition?.ConstantValue is { HasValue: true, Value: false })
                    {
                        RecordSyntaxOnOpenPaths(whileLoop.Syntax, frame.OpenPaths, staleParamNodes);
                        return;
                    }

                    // The body is taken to run at least once; the loop leaves through break, or when its test turns false.
                    var neverExits = whileLoop.Condition?.ConstantValue is { HasValue: true, Value: true };
                    var postWhilePaths = new List<SetParamsTracePath>();
                    TraceSetParametersOperation(
                        whileLoop.Body,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                    if (frame.PendingBranches.TryGetValue(whileLoop.ContinueLabel, out var wCont))
                    {
                        frame.PendingBranches.Remove(whileLoop.ContinueLabel);
                        frame.OpenPaths.AddRange(wCont);
                    }

                    if (frame.PendingBranches.TryGetValue(whileLoop.ExitLabel, out var wBreak))
                    {
                        frame.PendingBranches.Remove(whileLoop.ExitLabel);
                        postWhilePaths.AddRange(wBreak);
                    }

                    if (!neverExits)
                    {
                        postWhilePaths.AddRange(frame.OpenPaths);
                    }

                    CompactOpenPaths(postWhilePaths);
                    frame.OpenPaths = postWhilePaths;
                    RecordSyntaxOnOpenPaths(whileLoop.Syntax, frame.OpenPaths, staleParamNodes);
                    return;
                }
                else
                {
                    var postDoPaths = new List<SetParamsTracePath>();
                    TraceSetParametersOperation(
                        whileLoop.Body,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                    if (frame.PendingBranches.TryGetValue(whileLoop.ContinueLabel, out var doCont))
                    {
                        frame.PendingBranches.Remove(whileLoop.ContinueLabel);
                        frame.OpenPaths.AddRange(doCont);
                    }

                    if (frame.PendingBranches.TryGetValue(whileLoop.ExitLabel, out var doBreak))
                    {
                        frame.PendingBranches.Remove(whileLoop.ExitLabel);
                        postDoPaths.AddRange(doBreak);
                    }

                    TraceSetParametersOperation(
                        whileLoop.Condition,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                    if (whileLoop.Condition?.ConstantValue is not { HasValue: true, Value: true })
                    {
                        postDoPaths.AddRange(frame.OpenPaths);
                    }

                    CompactOpenPaths(postDoPaths);
                    frame.OpenPaths = postDoPaths;
                    RecordSyntaxOnOpenPaths(whileLoop.Syntax, frame.OpenPaths, staleParamNodes);
                    return;
                }
            }

            if (loopOp is IForLoopOperation forLoop)
            {
                foreach (var before in forLoop.Before)
                {
                    TraceSetParametersOperation(
                        before,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                }

                TraceSetParametersOperation(
                    forLoop.Condition,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.OpenPaths.Count == 0)
                {
                    return;
                }

                if (forLoop.Condition?.ConstantValue is { HasValue: true, Value: false })
                {
                    RecordSyntaxOnOpenPaths(forLoop.Syntax, frame.OpenPaths, staleParamNodes);
                    return;
                }

                // The body is taken to run at least once; an infinite loop leaves only through break.
                var neverExits = forLoop.Condition is null || forLoop.Condition.ConstantValue is { HasValue: true, Value: true };
                var postForPaths = new List<SetParamsTracePath>();
                TraceSetParametersOperation(
                    forLoop.Body,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.PendingBranches.TryGetValue(forLoop.ContinueLabel, out var fCont))
                {
                    frame.PendingBranches.Remove(forLoop.ContinueLabel);
                    frame.OpenPaths.AddRange(fCont);
                    CompactOpenPaths(frame.OpenPaths);
                }

                foreach (var atBottom in forLoop.AtLoopBottom)
                {
                    TraceSetParametersOperation(
                        atBottom,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                }

                if (frame.PendingBranches.TryGetValue(forLoop.ExitLabel, out var fBreak))
                {
                    frame.PendingBranches.Remove(forLoop.ExitLabel);
                    postForPaths.AddRange(fBreak);
                }

                if (!neverExits)
                {
                    postForPaths.AddRange(frame.OpenPaths);
                }

                CompactOpenPaths(postForPaths);
                frame.OpenPaths = postForPaths;
                RecordSyntaxOnOpenPaths(forLoop.Syntax, frame.OpenPaths, staleParamNodes);
                return;
            }
        }

        if (node is IUsingOperation usingOp)
        {
            TraceSetParametersOperation(
                usingOp.Resources,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            TraceSetParametersOperation(
                usingOp.Body,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            RecordSyntaxOnOpenPaths(usingOp.Syntax, frame.OpenPaths, staleParamNodes);
            if (usingOp.IsAsynchronous &&
                stopAtAwait &&
                frame.OpenPaths.Count > 0 &&
                !IsKnownSynchronouslyDisposedResources(usingOp.Resources, rootInvocation, known, context, models, activeStack, helperCache))
            {
                frame.YieldedPaths.AddRange(frame.OpenPaths);
                frame.OpenPaths.Clear();
            }

            return;
        }

        if (node is IAwaitOperation awaitOp)
        {
            TraceSetParametersOperation(
                awaitOp.Operation,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            if (frame.OpenPaths.Count == 0)
            {
                return;
            }

            var isSyncAwait = IsKnownSynchronouslyCompletedAwait(
                awaitOp.Operation,
                rootInvocation,
                known,
                context,
                models,
                activeStack,
                helperCache,
                depth: 0);

            if (stopAtAwait && !isSyncAwait)
            {
                frame.YieldedPaths.AddRange(frame.OpenPaths);
                frame.OpenPaths.Clear();
                return;
            }

            if (!isSyncAwait)
            {
                var flushedAnyQueuedRender = false;
                foreach (var path in frame.OpenPaths)
                {
                    if (path.QueuedRenderViaStateHasChanged)
                    {
                        traceCtx.ReachedBase.Record(path);
                        path.QueuedRenderViaStateHasChanged = false;
                        flushedAnyQueuedRender = true;
                    }
                }

                if (flushedAnyQueuedRender)
                {
                    CompactOpenPaths(frame.OpenPaths);
                }
            }

            RecordSyntaxOnOpenPaths(awaitOp.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is IInvocationOperation call)
        {
            foreach (var child in call.ChildOperations)
            {
                TraceSetParametersOperation(
                    child,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.OpenPaths.Count == 0)
                {
                    return;
                }
            }

            if (call.TargetMethod.Name == "SetParameterProperties" &&
                call.TargetMethod.ContainingType?.Name == "ParameterView" &&
                (call.Arguments.IsEmpty ||
                 UnwrapValueConversions(call.Arguments[0].Value) is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }))
            {
                foreach (var path in frame.OpenPaths)
                {
                    path.AppliedParameters = true;
                }

                CompactOpenPaths(frame.OpenPaths);
            }

            if (call.TargetMethod.Name == "StateHasChanged" &&
                call.Arguments.IsEmpty &&
                UnwrapParentheses(call.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            {
                foreach (var path in frame.OpenPaths)
                {
                    path.QueuedRenderViaStateHasChanged = true;
                }

                CompactOpenPaths(frame.OpenPaths);
            }

            var isDirectlyAwaited = IsDirectlyAwaitedInvocation(call);
            if (call.TargetMethod.Name == "SetParametersAsync" &&
                call.TargetMethod.Parameters.Length == 1 &&
                known.IsParameterViewType(call.TargetMethod.Parameters[0].Type) &&
                UnwrapParentheses(call.Instance) is null or IInstanceReferenceOperation &&
                (call.Instance?.Syntax is BaseExpressionSyntax || !call.IsVirtual))
            {
                var baseDef = call.TargetMethod.OriginalDefinition;
                if (!baseDef.IsAbstract &&
                    !baseDef.IsImplicitlyDeclared &&
                    !BodyReferences(baseDef).IsEmpty &&
                    !known.IsHookHost(baseDef.ContainingType))
                {
                    RecordStaleEnteredCallIfAny(call.Syntax, frame.OpenPaths, traceCtx);
                    var baseStopAtAwait = stopAtAwait || !isDirectlyAwaited;
                    TraceSetParametersInvokedCallable(
                        baseDef,
                        call,
                        call.Instance,
                        isVirtualCall: false,
                        isDirectlyAwaited,
                        callArguments: call.Arguments,
                        frame,
                        traceCtx,
                        stopAtRootInvocation,
                        baseStopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                    if (frame.OpenPaths.Count > 0)
                    {
                        RecordSyntaxOnOpenPaths(call.Syntax, frame.OpenPaths, staleParamNodes);
                    }

                    return;
                }

                foreach (var path in frame.OpenPaths)
                {
                    traceCtx.ReachedBase.Record(path);
                }

                frame.OpenPaths.Clear();
                return;
            }

            var hasOutOrRefArg = false;
            foreach (var arg in call.Arguments)
            {
                if (arg.Parameter is { RefKind: RefKind.Out or RefKind.Ref })
                {
                    hasOutOrRefArg = true;
                    break;
                }
            }

            RecordStaleEnteredCallIfAny(call.Syntax, frame.OpenPaths, traceCtx);
            var shouldStepIntoCall =
                call.TargetMethod.MethodKind == MethodKind.LocalFunction ||
                (!call.TargetMethod.IsStatic && ShouldInspectHelperMethod(call.TargetMethod, call.Instance, scopeMethod: null)) ||
                (hasOutOrRefArg && !BodyReferences(call.TargetMethod.OriginalDefinition).IsEmpty);
            if (shouldStepIntoCall)
            {
                var calleeStopAtAwait = stopAtAwait || !isDirectlyAwaited;
                TraceSetParametersInvokedCallable(
                    call.TargetMethod,
                    call,
                    call.Instance,
                    isVirtualCall: call.IsVirtual,
                    isDirectlyAwaited,
                    callArguments: call.Arguments,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    calleeStopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
            }

            if (frame.OpenPaths.Count > 0)
            {
                if (!shouldStepIntoCall)
                {
                    var wroteAnyOutTarget = false;
                    foreach (var arg in call.Arguments)
                    {
                        if (arg.Parameter is { RefKind: RefKind.Out })
                        {
                            if (TryResolveDefiniteWriteTarget(arg.Value, frame, rootInvocation, known, context, out var argMember, out var outerWriteSyntax) &&
                                argMember is not null)
                            {
                                var effectiveOuter = outerWriteSyntax ?? call.Syntax;
                                traceCtx.TrackedMemberLeafWrites.Add(call.Syntax);
                                foreach (var path in frame.OpenPaths)
                                {
                                    path.OverwriteMemberWrite(argMember, effectiveOuter, call.Syntax, isStale: !path.AppliedParameters);
                                }

                                wroteAnyOutTarget = true;
                            }
                            else if (TryResolveDefiniteLocalWriteTarget(arg.Value, frame, rootInvocation, known, context, out var argLocal, out var localOuterSyntax) &&
                                     argLocal is not null)
                            {
                                var effectiveOuter = localOuterSyntax ?? call.Syntax;
                                traceCtx.TrackedLocalLeafWrites.Add(call.Syntax);
                                foreach (var path in frame.OpenPaths)
                                {
                                    path.OverwriteLocalWrite(argLocal, effectiveOuter, call.Syntax, isStale: !path.AppliedParameters);
                                }

                                wroteAnyOutTarget = true;
                            }
                        }
                    }

                    if (wroteAnyOutTarget)
                    {
                        CompactOpenPaths(frame.OpenPaths);
                    }
                }

                RecordSyntaxOnOpenPaths(call.Syntax, frame.OpenPaths, staleParamNodes);
            }

            return;
        }

        if (node is IPropertyReferenceOperation propRef &&
            !propRef.Property.IsStatic &&
            !propRef.Property.IsIndexer &&
            propRef.Arguments.IsEmpty &&
            UnwrapParentheses(propRef.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            if (propRef.Instance is not null)
            {
                TraceSetParametersOperation(
                    propRef.Instance,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.OpenPaths.Count == 0)
                {
                    return;
                }
            }

            var isPureSimpleWriteTarget = propRef.Parent is ISimpleAssignmentOperation { IsRef: false } simpleAssign && simpleAssign.Target == propRef;
            if (!isPureSimpleWriteTarget && propRef.Property.GetMethod is { IsImplicitlyDeclared: false } getter)
            {
                TraceSetParametersInvokedCallable(
                    getter,
                    propRef,
                    propRef.Instance,
                    isVirtualCall: propRef.Instance?.Syntax is not BaseExpressionSyntax,
                    isDirectlyAwaited: false,
                    callArguments: ImmutableArray<IArgumentOperation>.Empty,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
            }

            if (frame.OpenPaths.Count > 0)
            {
                RecordSyntaxOnOpenPaths(propRef.Syntax, frame.OpenPaths, staleParamNodes);
            }

            return;
        }

        if (node is IVariableDeclaratorOperation varDeclarator)
        {
            foreach (var child in varDeclarator.ChildOperations)
            {
                TraceSetParametersOperation(
                    child,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.OpenPaths.Count == 0)
                {
                    return;
                }
            }

            RecordSyntaxOnOpenPaths(varDeclarator.Syntax, frame.OpenPaths, staleParamNodes);
            if (!varDeclarator.Symbol.IsRef && varDeclarator.Initializer?.Value is not null)
            {
                traceCtx.TrackedLocalLeafWrites.Add(varDeclarator.Syntax);
                foreach (var path in frame.OpenPaths)
                {
                    path.OverwriteLocalWrite(varDeclarator.Symbol, varDeclarator.Syntax, varDeclarator.Syntax, isStale: !path.AppliedParameters);
                }

                CompactOpenPaths(frame.OpenPaths);
            }

            return;
        }

        if (node is ILocalReferenceOperation localReadRef)
        {
            var isPureSimpleLocalWriteTarget = localReadRef.Parent is ISimpleAssignmentOperation { IsRef: false } simpleLocalAssign &&
                                               UnwrapParentheses(simpleLocalAssign.Target) == localReadRef;
            if (!isPureSimpleLocalWriteTarget && !localReadRef.Local.IsRef)
            {
                foreach (var path in frame.OpenPaths)
                {
                    if (path.LocalWrites.TryGetValue(localReadRef.Local, out var currentLocalWrites))
                    {
                        foreach (var lw in currentLocalWrites)
                        {
                            if (lw.IsStale)
                            {
                                traceCtx.MidBodyStaleObservedLocals.Add(localReadRef.Local);
                                break;
                            }
                        }
                    }
                }
            }

            RecordSyntaxOnOpenPaths(localReadRef.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is IAssignmentOperation assignment and not IDeconstructionAssignmentOperation)
        {
            foreach (var child in assignment.ChildOperations)
            {
                TraceSetParametersOperation(
                    child,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.OpenPaths.Count == 0)
                {
                    return;
                }
            }

            RecordSyntaxOnOpenPaths(assignment.Syntax, frame.OpenPaths, staleParamNodes);

            if (assignment is not ISimpleAssignmentOperation { IsRef: true } &&
                UnwrapParentheses(assignment.Target) is IPropertyReferenceOperation
                {
                    Property: { IsStatic: false, IsIndexer: false, SetMethod: { IsImplicitlyDeclared: false } setter },
                    Arguments.IsEmpty: true,
                } setterPropRef &&
                UnwrapParentheses(setterPropRef.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            {
                TraceSetParametersInvokedCallable(
                    setter,
                    assignment,
                    setterPropRef.Instance,
                    isVirtualCall: setterPropRef.Instance?.Syntax is not BaseExpressionSyntax,
                    isDirectlyAwaited: false,
                    callArguments: ImmutableArray<IArgumentOperation>.Empty,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
            }

            if (frame.OpenPaths.Count > 0 &&
                assignment is not ISimpleAssignmentOperation { IsRef: true } and not ICoalesceAssignmentOperation)
            {
                if (TryResolveDefiniteWriteTarget(assignment.Target, frame, rootInvocation, known, context, out var assignedMember, out var assignedSyntaxOverride) &&
                    assignedMember is not null)
                {
                    var outerSyntax = assignedSyntaxOverride ?? assignment.Syntax;
                    var isKill = assignment is ISimpleAssignmentOperation &&
                                 !DoesOperationReadMember(assignment.Value, assignedMember, frame);
                    traceCtx.TrackedMemberLeafWrites.Add(assignment.Syntax);
                    foreach (var path in frame.OpenPaths)
                    {
                        if (isKill)
                        {
                            path.OverwriteMemberWrite(assignedMember, outerSyntax, assignment.Syntax, isStale: !path.AppliedParameters);
                        }
                        else
                        {
                            path.AppendMemberWrite(assignedMember, outerSyntax, assignment.Syntax, isStale: !path.AppliedParameters);
                        }
                    }

                    CompactOpenPaths(frame.OpenPaths);
                }
                else if (TryResolveDefiniteLocalWriteTarget(assignment.Target, frame, rootInvocation, known, context, out var assignedLocal, out var localSyntaxOverride) &&
                         assignedLocal is not null)
                {
                    var outerSyntax = localSyntaxOverride ?? assignment.Syntax;
                    var isKill = assignment is ISimpleAssignmentOperation &&
                                 !DoesOperationReadLocal(assignment.Value, assignedLocal, frame);
                    traceCtx.TrackedLocalLeafWrites.Add(assignment.Syntax);
                    foreach (var path in frame.OpenPaths)
                    {
                        if (isKill)
                        {
                            path.OverwriteLocalWrite(assignedLocal, outerSyntax, assignment.Syntax, isStale: !path.AppliedParameters);
                        }
                        else
                        {
                            path.AppendLocalWrite(assignedLocal, outerSyntax, assignment.Syntax, isStale: !path.AppliedParameters);
                        }
                    }

                    CompactOpenPaths(frame.OpenPaths);
                }
            }

            return;
        }

        if (node is IDeconstructionAssignmentOperation deconOp)
        {
            foreach (var child in deconOp.ChildOperations)
            {
                TraceSetParametersOperation(
                    child,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.OpenPaths.Count == 0)
                {
                    return;
                }
            }

            RecordStaleEnteredCallIfAny(deconOp.Syntax, frame.OpenPaths, traceCtx);
            if (deconOp.Syntax is AssignmentExpressionSyntax deconSyntax)
            {
                if (!models.TryGetValue(deconSyntax.SyntaxTree, out var deconModel))
                {
                    deconModel = deconOp.SemanticModel ?? GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, deconSyntax.SyntaxTree);
                    models[deconSyntax.SyntaxTree] = deconModel;
                }

                TraceSetParametersDeconstructionMethods(
                    deconModel.GetDeconstructionInfo(deconSyntax),
                    deconOp,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
            }

            if (frame.OpenPaths.Count > 0)
            {
                RecordSyntaxOnOpenPaths(deconOp.Syntax, frame.OpenPaths, staleParamNodes);
                var leafTargets = new List<IOperation>();
                CollectDeconstructionTargetLeaves(deconOp.Target, leafTargets);
                var wroteAnyDeconTarget = false;
                foreach (var leaf in leafTargets)
                {
                    if (leaf is IPropertyReferenceOperation
                        {
                            Property: { IsStatic: false, IsIndexer: false, SetMethod: { IsImplicitlyDeclared: false } leafSetter },
                            Arguments.IsEmpty: true,
                        } leafPropRef &&
                        UnwrapParentheses(leafPropRef.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
                    {
                        TraceSetParametersInvokedCallable(
                            leafSetter,
                            deconOp,
                            leafPropRef.Instance,
                            isVirtualCall: leafPropRef.Instance?.Syntax is not BaseExpressionSyntax,
                            isDirectlyAwaited: false,
                            callArguments: ImmutableArray<IArgumentOperation>.Empty,
                            frame,
                            traceCtx,
                            stopAtRootInvocation,
                            stopAtAwait,
                            rootInvocation,
                            known,
                            context,
                            models,
                            staleParamNodes,
                            activeStack,
                            helperCache);
                    }

                    if (frame.OpenPaths.Count > 0)
                    {
                        if (TryResolveDefiniteWriteTarget(leaf, frame, rootInvocation, known, context, out var deconMember, out var deconSyntaxOverride) &&
                            deconMember is not null)
                        {
                            var outerSyntax = deconSyntaxOverride ?? deconOp.Syntax;
                            var isKill = !DoesOperationReadMember(deconOp.Value, deconMember, frame);
                            traceCtx.TrackedMemberLeafWrites.Add(deconOp.Syntax);
                            foreach (var path in frame.OpenPaths)
                            {
                                if (isKill)
                                {
                                    path.OverwriteMemberWrite(deconMember, outerSyntax, deconOp.Syntax, isStale: !path.AppliedParameters);
                                }
                                else
                                {
                                    path.AppendMemberWrite(deconMember, outerSyntax, deconOp.Syntax, isStale: !path.AppliedParameters);
                                }
                            }

                            wroteAnyDeconTarget = true;
                        }
                        else if (TryResolveDefiniteLocalWriteTarget(leaf, frame, rootInvocation, known, context, out var deconLocal, out var deconLocalOverride) &&
                                 deconLocal is not null)
                        {
                            var outerSyntax = deconLocalOverride ?? deconOp.Syntax;
                            var isKill = !DoesOperationReadLocal(deconOp.Value, deconLocal, frame);
                            traceCtx.TrackedLocalLeafWrites.Add(deconOp.Syntax);
                            foreach (var path in frame.OpenPaths)
                            {
                                if (isKill)
                                {
                                    path.OverwriteLocalWrite(deconLocal, outerSyntax, deconOp.Syntax, isStale: !path.AppliedParameters);
                                }
                                else
                                {
                                    path.AppendLocalWrite(deconLocal, outerSyntax, deconOp.Syntax, isStale: !path.AppliedParameters);
                                }
                            }

                            wroteAnyDeconTarget = true;
                        }
                    }
                }

                if (wroteAnyDeconTarget)
                {
                    CompactOpenPaths(frame.OpenPaths);
                }
            }

            return;
        }

        if (node is IEventAssignmentOperation eventAssign)
        {
            foreach (var child in eventAssign.ChildOperations)
            {
                TraceSetParametersOperation(
                    child,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                if (frame.OpenPaths.Count == 0)
                {
                    return;
                }
            }

            RecordSyntaxOnOpenPaths(eventAssign.Syntax, frame.OpenPaths, staleParamNodes);
            if (eventAssign.Adds &&
                TryResolveDefiniteWriteTarget(eventAssign.EventReference, frame, rootInvocation, known, context, out var evMember, out var evSyntaxOverride) &&
                evMember is not null)
            {
                var outerSyntax = evSyntaxOverride ?? eventAssign.Syntax;
                traceCtx.TrackedMemberLeafWrites.Add(eventAssign.Syntax);
                foreach (var path in frame.OpenPaths)
                {
                    path.AppendMemberWrite(evMember, outerSyntax, eventAssign.Syntax, isStale: !path.AppliedParameters);
                }

                CompactOpenPaths(frame.OpenPaths);
            }

            return;
        }

        foreach (var child in node.ChildOperations)
        {
            TraceSetParametersOperation(
                child,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
            if (frame.OpenPaths.Count == 0)
            {
                return;
            }
        }

        RecordSyntaxOnOpenPaths(node.Syntax, frame.OpenPaths, staleParamNodes);
    }

    private static void TraceSetParametersDeconstructionMethods(
        DeconstructionInfo info,
        IOperation callSite,
        SetParamsCallFrame frame,
        SetParamsTraceContext traceCtx,
        bool stopAtRootInvocation,
        bool stopAtAwait,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<SyntaxNode> staleParamNodes,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        if (info.Method is { IsStatic: false } deconMethod &&
            ShouldInspectHelperMethod(deconMethod, instance: null, scopeMethod: null))
        {
            TraceSetParametersInvokedCallable(
                deconMethod,
                callSite,
                instance: null,
                isVirtualCall: deconMethod.IsVirtual || deconMethod.IsOverride || deconMethod.IsAbstract,
                isDirectlyAwaited: false,
                callArguments: ImmutableArray<IArgumentOperation>.Empty,
                frame,
                traceCtx,
                stopAtRootInvocation,
                stopAtAwait,
                rootInvocation,
                known,
                context,
                models,
                staleParamNodes,
                activeStack,
                helperCache);
        }

        if (!info.Nested.IsDefault)
        {
            foreach (var nested in info.Nested)
            {
                TraceSetParametersDeconstructionMethods(
                    nested,
                    callSite,
                    frame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
            }
        }
    }

    private static ImmutableDictionary<IParameterSymbol, (ISymbol Member, SyntaxNode CallSyntax)>? BuildCalleeRefParameterBindings(
        IMethodSymbol candidateMethod,
        ImmutableArray<IArgumentOperation> callArguments,
        SyntaxNode callSiteSyntax,
        SetParamsCallFrame callerFrame,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context)
    {
        if (callArguments.IsEmpty)
        {
            return null;
        }

        ImmutableDictionary<IParameterSymbol, (ISymbol Member, SyntaxNode CallSyntax)>.Builder? builder = null;
        foreach (var arg in callArguments)
        {
            if (arg.Parameter is { RefKind: RefKind.Ref or RefKind.Out } param &&
                param.Ordinal < candidateMethod.Parameters.Length &&
                TryResolveDefiniteWriteTarget(arg.Value, callerFrame, rootInvocation, known, context, out var member, out var outerCallSyntax) &&
                member is not null)
            {
                builder ??= ImmutableDictionary.CreateBuilder<IParameterSymbol, (ISymbol Member, SyntaxNode CallSyntax)>(SymbolEqualityComparer.Default);
                var mappedParam = candidateMethod.Parameters[param.Ordinal].OriginalDefinition;
                builder[mappedParam] = (member, outerCallSyntax ?? callSiteSyntax);
            }
        }

        return builder?.ToImmutable();
    }

    private static ImmutableDictionary<IParameterSymbol, (ILocalSymbol Local, SyntaxNode CallSyntax)>? BuildCalleeRefLocalParameterBindings(
        IMethodSymbol candidateMethod,
        ImmutableArray<IArgumentOperation> callArguments,
        SyntaxNode callSiteSyntax,
        SetParamsCallFrame callerFrame,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context)
    {
        if (callArguments.IsEmpty)
        {
            return null;
        }

        ImmutableDictionary<IParameterSymbol, (ILocalSymbol Local, SyntaxNode CallSyntax)>.Builder? builder = null;
        foreach (var arg in callArguments)
        {
            if (arg.Parameter is { RefKind: RefKind.Ref or RefKind.Out } param &&
                param.Ordinal < candidateMethod.Parameters.Length &&
                TryResolveDefiniteLocalWriteTarget(arg.Value, callerFrame, rootInvocation, known, context, out var local, out var outerCallSyntax) &&
                local is not null)
            {
                builder ??= ImmutableDictionary.CreateBuilder<IParameterSymbol, (ILocalSymbol Local, SyntaxNode CallSyntax)>(SymbolEqualityComparer.Default);
                var mappedParam = candidateMethod.Parameters[param.Ordinal].OriginalDefinition;
                builder[mappedParam] = (local, outerCallSyntax ?? callSiteSyntax);
            }
        }

        return builder?.ToImmutable();
    }

    private static void TraceSetParametersInvokedCallable(
        IMethodSymbol targetMethod,
        IOperation callSite,
        IOperation? instance,
        bool isVirtualCall,
        bool isDirectlyAwaited,
        ImmutableArray<IArgumentOperation> callArguments,
        SetParamsCallFrame callerFrame,
        SetParamsTraceContext traceCtx,
        bool stopAtRootInvocation,
        bool stopAtAwait,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<SyntaxNode> staleParamNodes,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        if (callerFrame.OpenPaths.Count == 0)
        {
            return;
        }

        var def = targetMethod.OriginalDefinition;
        if (def.MethodKind == MethodKind.LocalFunction)
        {
            var localFunc = FindEnclosingLocalFunctionOperation(callSite, def);
            if (localFunc?.Body is null || !activeStack.Add(def))
            {
                return;
            }

            var lfRefBindings = BuildCalleeRefParameterBindings(def, callArguments, callSite.Syntax, callerFrame, rootInvocation, known, context);
            var lfLocalRefBindings = BuildCalleeRefLocalParameterBindings(def, callArguments, callSite.Syntax, callerFrame, rootInvocation, known, context);
            try
            {
                var calleeFrame = new SetParamsCallFrame(localFunc.Body, callerFrame.OpenPaths, lfRefBindings, lfLocalRefBindings);
                TraceSetParametersOperation(
                    localFunc.Body,
                    calleeFrame,
                    traceCtx,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    staleParamNodes,
                    activeStack,
                    helperCache);
                var resumedOpen = calleeFrame.OpenPaths;
                resumedOpen.AddRange(calleeFrame.ReturnedPaths);
                if (!isDirectlyAwaited)
                {
                    resumedOpen.AddRange(calleeFrame.YieldedPaths);
                }
                else
                {
                    callerFrame.YieldedPaths.AddRange(calleeFrame.YieldedPaths);
                }

                callerFrame.ThrownPaths.AddRange(calleeFrame.ThrownPaths);
                CompactOpenPaths(resumedOpen);
                callerFrame.OpenPaths = resumedOpen;
            }
            finally
            {
                activeStack.Remove(def);
            }

            return;
        }

        var candidates = new List<IMethodSymbol>();
        if (!def.IsAbstract && !def.IsImplicitlyDeclared && !BodyReferences(def).IsEmpty)
        {
            candidates.Add(def);
        }

        if ((isVirtualCall || def.IsAbstract) && (def.IsAbstract || def.IsVirtual || def.IsOverride))
        {
            var receiverType = instance?.Type as INamedTypeSymbol ?? context.ContainingSymbol?.ContainingType;
            if (receiverType is not null)
            {
                foreach (var ov in known.GetOverridingMethods(def, receiverType))
                {
                    var ovDef = ov.OriginalDefinition;
                    if (!ovDef.IsAbstract && !ovDef.IsImplicitlyDeclared && !BodyReferences(ovDef).IsEmpty &&
                        !candidates.Contains(ovDef, SymbolEqualityComparer.Default))
                    {
                        candidates.Add(ovDef);
                    }
                }
            }
        }

        if (candidates.Count == 0)
        {
            return;
        }

        var entryPaths = callerFrame.OpenPaths;
        var mergedOpen = new List<SetParamsTracePath>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var candidateRefBindings = BuildCalleeRefParameterBindings(candidate, callArguments, callSite.Syntax, callerFrame, rootInvocation, known, context);
            var candidateLocalRefBindings = BuildCalleeRefLocalParameterBindings(candidate, callArguments, callSite.Syntax, callerFrame, rootInvocation, known, context);
            var candidateInput = i == candidates.Count - 1 ? entryPaths : CloneSetParamsPaths(entryPaths);
            if (!activeStack.Add(candidate))
            {
                mergedOpen.AddRange(candidateInput);
                continue;
            }

            try
            {
                var currentCandidateOpen = candidateInput;
                foreach (var bodyOp in GetCallableBodyOperations(candidate, rootInvocation, context, models))
                {
                    var calleeFrame = new SetParamsCallFrame(bodyOp, currentCandidateOpen, candidateRefBindings, candidateLocalRefBindings);
                    TraceSetParametersOperation(
                        bodyOp,
                        calleeFrame,
                        traceCtx,
                        stopAtRootInvocation,
                        stopAtAwait,
                        rootInvocation,
                        known,
                        context,
                        models,
                        staleParamNodes,
                        activeStack,
                        helperCache);
                    var nextOpen = calleeFrame.OpenPaths;
                    nextOpen.AddRange(calleeFrame.ReturnedPaths);
                    if (!isDirectlyAwaited)
                    {
                        nextOpen.AddRange(calleeFrame.YieldedPaths);
                    }
                    else
                    {
                        callerFrame.YieldedPaths.AddRange(calleeFrame.YieldedPaths);
                    }

                    callerFrame.ThrownPaths.AddRange(calleeFrame.ThrownPaths);
                    currentCandidateOpen = nextOpen;
                }

                mergedOpen.AddRange(currentCandidateOpen);
            }
            finally
            {
                activeStack.Remove(candidate);
            }
        }

        CompactOpenPaths(mergedOpen);
        callerFrame.OpenPaths = mergedOpen;
    }

    private static void CollectDeconstructionTargetLeaves(IOperation? target, List<IOperation> leaves)
    {
        var unwrapped = UnwrapDeconstructionTarget(target);
        if (unwrapped is null)
        {
            return;
        }

        if (unwrapped is ITupleOperation tuple)
        {
            foreach (var elem in tuple.Elements)
            {
                CollectDeconstructionTargetLeaves(elem, leaves);
            }

            return;
        }

        leaves.Add(unwrapped);
    }

    private static bool TryResolveDefiniteWriteTarget(
        IOperation? rawTarget,
        SetParamsCallFrame frame,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        out ISymbol? canonicalMember,
        out SyntaxNode? overrideWriteSyntax)
    {
        canonicalMember = null;
        overrideWriteSyntax = null;
        var resolvedTargets = new List<IOperation>();
        ResolveEffectiveWriteTargets(
            rawTarget,
            frame.BodyRootOp,
            rootInvocation,
            known,
            context,
            resolvedTargets,
            new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
            new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
        if (resolvedTargets.Count == 0)
        {
            return false;
        }

        ISymbol? common = null;
        SyntaxNode? commonOverride = null;
        var first = true;
        foreach (var effTarget in resolvedTargets)
        {
            ISymbol? currentCanonical = null;
            SyntaxNode? currentOverride = null;
            if (TryGetInstanceMemberSymbol(effTarget) is { } member)
            {
                currentCanonical = CanonicalizeMemberSymbol(member);
            }
            else if (effTarget is IParameterReferenceOperation paramRef &&
                     frame.RefParameterBindings is not null &&
                     frame.RefParameterBindings.TryGetValue(paramRef.Parameter.OriginalDefinition, out var bound))
            {
                currentCanonical = bound.Member;
                currentOverride = bound.CallSyntax;
            }

            if (currentCanonical is null)
            {
                return false;
            }

            if (first)
            {
                common = currentCanonical;
                commonOverride = currentOverride;
                first = false;
            }
            else if (!SymbolEqualityComparer.Default.Equals(common, currentCanonical) || commonOverride != currentOverride)
            {
                return false;
            }
        }

        canonicalMember = common;
        overrideWriteSyntax = commonOverride;
        return common is not null;
    }

    private static bool TryResolveDefiniteLocalWriteTarget(
        IOperation? rawTarget,
        SetParamsCallFrame frame,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        out ILocalSymbol? targetLocal,
        out SyntaxNode? overrideWriteSyntax)
    {
        targetLocal = null;
        overrideWriteSyntax = null;
        var resolvedTargets = new List<IOperation>();
        ResolveEffectiveWriteTargets(
            rawTarget,
            frame.BodyRootOp,
            rootInvocation,
            known,
            context,
            resolvedTargets,
            new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
            new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
        if (resolvedTargets.Count == 0)
        {
            return false;
        }

        ILocalSymbol? common = null;
        SyntaxNode? commonOverride = null;
        var first = true;
        foreach (var effTarget in resolvedTargets)
        {
            ILocalSymbol? currentLocal = null;
            SyntaxNode? currentOverride = null;
            if (effTarget is ILocalReferenceOperation { Local.IsRef: false } localRef)
            {
                currentLocal = localRef.Local;
            }
            else if (effTarget is IParameterReferenceOperation paramRef &&
                     frame.RefLocalParameterBindings is not null &&
                     frame.RefLocalParameterBindings.TryGetValue(paramRef.Parameter.OriginalDefinition, out var bound))
            {
                currentLocal = bound.Local;
                currentOverride = bound.CallSyntax;
            }

            if (currentLocal is null)
            {
                return false;
            }

            if (first)
            {
                common = currentLocal;
                commonOverride = currentOverride;
                first = false;
            }
            else if (!SymbolEqualityComparer.Default.Equals(common, currentLocal) || commonOverride != currentOverride)
            {
                return false;
            }
        }

        targetLocal = common;
        overrideWriteSyntax = commonOverride;
        return common is not null;
    }

    private static bool DoesOperationReadMember(IOperation? node, ISymbol canonicalMember, SetParamsCallFrame frame)
    {
        if (node is null)
        {
            return false;
        }

        if (TryGetInstanceMemberSymbol(node) is { } m &&
            SymbolEqualityComparer.Default.Equals(CanonicalizeMemberSymbol(m), canonicalMember))
        {
            return true;
        }

        if (node is IParameterReferenceOperation paramRef &&
            frame.RefParameterBindings is not null &&
            frame.RefParameterBindings.TryGetValue(paramRef.Parameter.OriginalDefinition, out var bound) &&
            SymbolEqualityComparer.Default.Equals(bound.Member, canonicalMember))
        {
            return true;
        }

        if (node is IInvocationOperation call && !call.TargetMethod.IsStatic &&
            UnwrapParentheses(call.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
            call.TargetMethod.MethodKind == MethodKind.Ordinary &&
            !BodyReferences(call.TargetMethod.OriginalDefinition).IsEmpty)
        {
            // Conservative: an instance helper invoked inside the RHS may read the member before overwriting it.
            return true;
        }

        foreach (var child in node.ChildOperations)
        {
            if (DoesOperationReadMember(child, canonicalMember, frame))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DoesOperationReadLocal(IOperation? node, ILocalSymbol local, SetParamsCallFrame frame)
    {
        if (node is null)
        {
            return false;
        }

        if (node is ILocalReferenceOperation localRef &&
            SymbolEqualityComparer.Default.Equals(localRef.Local, local))
        {
            return true;
        }

        if (node is IParameterReferenceOperation paramRef &&
            frame.RefLocalParameterBindings is not null &&
            frame.RefLocalParameterBindings.TryGetValue(paramRef.Parameter.OriginalDefinition, out var bound) &&
            SymbolEqualityComparer.Default.Equals(bound.Local, local))
        {
            return true;
        }

        foreach (var child in node.ChildOperations)
        {
            if (DoesOperationReadLocal(child, local, frame))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="member"/> may have been written, other than by one of its stale (pre-apply) writes, on a
    /// path that may run before <paramref name="reference"/>. When it may, such a value is
    /// not known to reach the read, and is dropped there (silence over a guess). Deliberately coarse, with no value
    /// tracking:
    /// <list type="bullet">
    /// <item>A write in any form counts when its storage may be the member: an assignment (compound and <c>??=</c> too),
    /// a deconstruction, an increment, an <c>out</c>/<c>ref</c> argument, or taking a <c>ref</c> (a ref local, a ref
    /// reassignment), or a foreach into it. The storage is resolved on the operation tree through value-keeping
    /// conversions, ref conditionals and switches, and the refs a ref-returning member returns (an unknown ref-returning
    /// body may be the member; one already being resolved is a cycle and resolves nowhere). A ref only selected for
    /// return, or a ref-returning member read by value, is not a write. A write whose stored value (paired by position in
    /// a deconstruction; for <c>??=</c>, its right side) resolves on every arm of conditionals, switches, <c>??</c>,
    /// <c>??=</c>, assignment values and <c>?.</c> to <c>m</c> on this instance (a receiver whose every arm is
    /// <c>this</c>, <c>base</c> or implicit),
    /// through the same forms with only known ref-returning bodies, or to a LiveSet query over it, does not count, since
    /// it builds on the value it replaces. Locals are not traced: a value stored through one counts as fresh.</item>
    /// <item>It counts when it lies in the reading function before the read, or anywhere in a loop around the read, nested
    /// lambdas and local functions included (anywhere in the enclosing member when the read is in a lambda or local
    /// function other than the hook's own arguments, since it may run at any point); and when it lies in code called
    /// there: a method, accessor, indexer, operator, constructor or local function of this compilation, followed through
    /// its own calls (a method group is followed for its writes, but is not entered, nor is anything it calls; a
    /// deconstruction of a tuple runs no code; a property or event access enters
    /// only the accessor it runs: <c>get</c> for a read, <c>set</c> for an assignment, both for a compound one, <c>add</c>
    /// for <c>+=</c>, <c>remove</c> for <c>-=</c>). Code whose body is not known (a
    /// delegate call, an overridable member) counts as a write, as does an <c>await</c> in the own body of a function
    /// that has been entered (the reading one, or one invoked there), during which other code may run.</item>
    /// <item>A <c>goto</c> or a label in the own body (not in a nested function) of a function around the read counts as
    /// a write.</item>
    /// <item>A member that may not hold what was last stored in it counts as written: a component parameter (applying the
    /// parameters writes it), a property with a computed or overridable accessor, an event with custom accessors.</item>
    /// </list>
    /// </summary>
    private static bool MayBeOverwrittenBeforeRead(
        SyntaxNode reference,
        ISymbol member,
        List<AssignedValueEntry> entries,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        OperationAnalysisContext context)
    {
        var canonical = CanonicalizeMemberSymbol(member);
        if (!HoldsWhatIsStored(canonical))
        {
            return true;
        }

        var functions = reference.Ancestors().Where(IsFunctionSyntax).ToList();
        if (functions.Count == 0)
        {
            return false;
        }

        if (functions.Any(HasUnstructuredControlFlow))
        {
            return true;
        }

        // The hook's own arguments run when the hook does, which the lifecycle trace accounts for; any other lambda or
        // local function may run at any point of its enclosing member.
        var inHookArgument = reference.SyntaxTree == rootInvocation.Syntax.SyntaxTree && rootInvocation.Syntax.Span.Contains(reference.Span);
        var nested = functions.Count > 1 && !inHookArgument;
        var outermost = nested ? functions[functions.Count - 1] : functions[0];
        var cancellationToken = context.CancellationToken;
        // The stale writes themselves do not replace the stale value; any other write does, even one whose value is not
        // re-evaluated either (what it stores is not what was read before it).
        var staleValues = entries.Where(static e => e.StaleComponentParameters).Select(static e => e.Expression.Syntax).ToList();
        var loops = reference.Ancestors().TakeWhile(a => a != outermost).Where(IsLoopStatement).ToList();
        // A callee is scanned once entered (its awaits count) and once only referenced; an entered scan covers both.
        var entered = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var referenced = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        // The ref-returning members being resolved, for cycles.
        var resolving = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        return outermost.DescendantNodes()
            .Where(n => !n.Span.Contains(reference.Span) &&
                        (nested || n.Span.End <= reference.SpanStart || loops.Any(loop => loop.Span.Contains(n.Span))))
            .Any(n => MayWrite(n, outermost, inReadingFunction: true));

        // `body` is the function being scanned when it has been entered (the reading one, or a callee it invokes); null
        // for one only referenced (a method group) or reached from one, whose writes may still run later but whose
        // awaits suspend nothing here.
        bool MayWrite(SyntaxNode node, SyntaxNode? body, bool inReadingFunction)
        {
            switch (node)
            {
                // An await suspends only the function it is in: one in a nested function counts once that function is
                // entered (scanned as a callee where it is invoked), not where it is declared.
                case AwaitExpressionSyntax:
                case CommonForEachStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword }:
                case UsingStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword }:
                case LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword }:
                    return node.Ancestors().FirstOrDefault(IsFunctionSyntax) == body;
            }

            if (node is not ExpressionSyntax and not CommonForEachStatementSyntax and not UsingStatementSyntax and not ArgumentSyntax and not VariableDeclaratorSyntax ||
                lifecycle.GetSemanticModel(context.Compilation, node.SyntaxTree).GetOperation(node, cancellationToken) is not { } operation)
            {
                return false;
            }

            if (WritesMember(operation, inReadingFunction))
            {
                return true;
            }

            foreach (var (callee, invoked) in CalledMembers(operation))
            {
                if (callee is null || callee is IMethodSymbol { MethodKind: MethodKind.DelegateInvoke })
                {
                    return true;
                }

                if (BodyReferences(callee).IsEmpty)
                {
                    continue;
                }

                if (IsOverridable(callee))
                {
                    return true;
                }

                // A call runs its callee only when the code making it runs: inside a body only referenced, it is a
                // reference too.
                var enters = invoked && body is not null;
                if ((enters ? entered.Add(callee) : !entered.Contains(callee) && referenced.Add(callee)) &&
                    BodyReferences(callee).Any(r => r.GetSyntax(cancellationToken) is var calleeBody &&
                                                              calleeBody.DescendantNodesAndSelf().Any(n => MayWrite(n, enters ? calleeBody : null, inReadingFunction: false))))
                {
                    return true;
                }
            }

            return false;
        }

        // Whether an operation writes storage that may be the member, other than with the value it already holds: an
        // assignment, deconstruction (elements paired by position), compound assignment, increment, event assignment,
        // `out`/`ref` argument, ref local or ref reassignment (taking the ref is the write), or foreach target.
        bool WritesMember(IOperation operation, bool inReadingFunction)
        {
            switch (operation)
            {
                case ISimpleAssignmentOperation { IsRef: true } refAssignment:
                    return MayBeMember(refAssignment.Value);
                case ISimpleAssignmentOperation assignment:
                    return Stores(assignment.Target, assignment.Value, operation, inReadingFunction);
                case IDeconstructionAssignmentOperation deconstruction:
                    return Pair(deconstruction.Target, deconstruction.Value).Any(p => Stores(p.Target, p.Value, operation, inReadingFunction));
                case ICompoundAssignmentOperation compound:
                    return MayBeMember(compound.Target);
                case ICoalesceAssignmentOperation coalesce:
                    return Stores(coalesce.Target, coalesce.Value, operation, inReadingFunction);
                case IIncrementOrDecrementOperation increment:
                    return MayBeMember(increment.Target);
                case IEventAssignmentOperation eventAssignment:
                    return MayBeMember(eventAssignment.EventReference);
                case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument:
                    return MayBeMember(argument.Value);
                case IVariableDeclaratorOperation { Symbol.RefKind: RefKind.Ref, Initializer.Value: var taken }:
                    return MayBeMember(taken);
                case IForEachLoopOperation { LoopControlVariable: var loopTarget } when loopTarget is not IVariableDeclaratorOperation:
                    return Pair(loopTarget, null).Any(p => MayBeMember(p.Target));
                default:
                    return false;
            }
        }

        // An assignment of `value` (null when it cannot be paired) to `target` replaces the stale value when the target may
        // be the member, unless the value is one of its stale writes, builds on the member itself, or is read in the
        // same assignment that the read is part of.
        bool Stores(IOperation target, IOperation? value, IOperation write, bool inReadingFunction)
        {
            if (!MayBeMember(target))
            {
                return false;
            }

            var written = value?.Syntax ?? write.Syntax;
            var isStaleWrite = staleValues.Any(v => written.SyntaxTree == v.SyntaxTree && written.Span.Contains(v.Span));
            var buildsOnItself = value is not null && BuildsOnMember(value);
            var readFirst = inReadingFunction && !nested && loops.Count == 0 &&
                            write.Syntax.SyntaxTree == reference.SyntaxTree && write.Syntax.Span.Contains(reference.Span);
            return !isStaleWrite && !buildsOnItself && !readFirst;
        }

        // Whether a value is the member itself, with nothing but value-keeping operations around it: a LiveSet query over
        // it (`m.Where(…)`, `m?.Where(…)`), which builds on the value it reads, or any of the forms `Resolves` follows.
        bool BuildsOnMember(IOperation value) => Resolves(value, must: true);

        bool MayBeMember(IOperation? storage) => Resolves(storage, must: false);

        // Whether the storage (may) or value (must) an operation denotes is the member.
        bool Resolves(IOperation? operation, bool must) => Arms(operation, must, IsMember);

        // Walks the operations that select or keep a value down to its leaves, which `leaf` judges: value-keeping
        // conversions, ref conditionals and switches, and (for values) `??`, `??=`, an assignment's value, `?.` and a
        // LiveSet query over its receiver. With `must`, every arm has to pass; otherwise some arm.
        bool Arms(IOperation? operation, bool must, Func<IOperation, bool, bool> leaf)
        {
            bool Join(IEnumerable<IOperation?> arms) =>
                must ? arms.All(arm => Arms(arm, must, leaf)) : arms.Any(arm => Arms(arm, must, leaf));

            switch (Unwrap(operation))
            {
                case null:
                    return false;
                case IConditionalOperation { WhenFalse: { } whenFalse } conditional:
                    return Join([conditional.WhenTrue, whenFalse]);
                case ISwitchExpressionOperation switchExpression:
                    return Join(switchExpression.Arms.Select(static arm => arm.Value));
                case ITupleOperation tuple when !must:
                    return Join(tuple.Elements);
                case ICoalesceOperation coalesce when must:
                    return Join([coalesce.Value, coalesce.WhenNull]);
                case ICoalesceAssignmentOperation coalesceAssignment when must:
                    return Join([coalesceAssignment.Target, coalesceAssignment.Value]);
                case ISimpleAssignmentOperation { IsRef: false } assignment when must:
                    return Arms(assignment.Value, must, leaf);
                case IConditionalAccessOperation conditionalAccess when must:
                    return Arms(conditionalAccess.WhenNotNull, must, leaf);
                case IConditionalAccessInstanceOperation instance when must:
                    return Arms(ConditionalAccessReceiver(instance), must, leaf);
                case IInvocationOperation { TargetMethod: { DeclaringSyntaxReferences.IsEmpty: true } method } query
                    when must && method.ContainingNamespace?.ToDisplayString() is "LiveSet" or "LiveSet.Blazor":
                    return Arms(method.IsExtensionMethod ? query.Arguments.FirstOrDefault()?.Value : query.Instance, must, leaf);
                case var unwrapped:
                    return leaf(unwrapped, must);
            }
        }

        // A leaf that is the member: on this instance (under `must`), directly or through the ref a ref-returning member
        // returns. A by-value result (a getter, an indexer, a method) is a value it cannot see stored (Scope notes).
        bool IsMember(IOperation operation, bool must)
        {
            switch (operation)
            {
                case IMemberReferenceOperation reference:
                    if (must && !IsThisInstance(reference.Instance))
                    {
                        return false;
                    }

                    if (SymbolEqualityComparer.Default.Equals(CanonicalizeMemberSymbol(reference.Member), canonical))
                    {
                        return true;
                    }

                    return reference is IPropertyReferenceOperation { Property: { ReturnsByRef: true, GetMethod: { } getter } } &&
                           ThroughReturns(getter, must);
                case IInvocationOperation { TargetMethod.ReturnsByRef: true } invocation:
                    return (!must || IsThisInstance(invocation.Instance)) && ThroughReturns(invocation.TargetMethod, must);
                default:
                    return false;
            }
        }

        // A receiver that is this instance (`this`, `base`, implicit) on every arm, or absent (a static member).
        bool IsThisInstance(IOperation? instance) =>
            instance is null ||
            Arms(instance, must: true, static (leaf, _) => leaf is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance });

        // Whether the refs a ref-returning member of this compilation returns resolve to the member. A member on the resolution stack is a
        // cycle, which resolves nowhere.
        bool ThroughReturns(IMethodSymbol method, bool must)
        {
            var implementation = (IMethodSymbol)WithBody(method.OriginalDefinition);
            if (implementation.DeclaringSyntaxReferences.IsEmpty || IsOverridable(implementation))
            {
                return !must;
            }

            if (!resolving.Add(implementation))
            {
                return false;
            }

            try
            {
                var returned = new List<IOperation?>();
                foreach (var declaration in implementation.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancellationToken)))
                {
                    var bodyOperation = lifecycle.GetSemanticModel(context.Compilation, declaration.SyntaxTree).GetOperation(declaration, cancellationToken);
                    if (bodyOperation is null)
                    {
                        returned.Add(null);
                        continue;
                    }

                    CollectReturns(bodyOperation is ILocalFunctionOperation localFunction ? localFunction.Body ?? bodyOperation : bodyOperation, returned);
                }

                return must
                    ? returned.Count > 0 && returned.All(r => Resolves(r, must))
                    : returned.Count == 0 || returned.Any(r => r is null || Resolves(r, must));
            }
            finally
            {
                resolving.Remove(implementation);
            }
        }
    }

    /// <summary>The receiver a <c>?.</c> instance stands for: the operand of the conditional access it is under.</summary>
    private static IOperation? ConditionalAccessReceiver(IConditionalAccessInstanceOperation instance)
    {
        IOperation current = instance;
        while (current.Parent is { } parent)
        {
            if (parent is IConditionalAccessOperation conditionalAccess && conditionalAccess.WhenNotNull == current)
            {
                return conditionalAccess.Operation;
            }

            current = parent;
        }

        return null;
    }

    /// <summary>
    /// The declaration of a member that has its body: the implementation part of a partial method or of a partial
    /// property's accessor; the member itself otherwise. Every walk from a member to its body goes through this.
    /// </summary>
    private static ISymbol WithBody(ISymbol symbol)
    {
        switch (symbol)
        {
            case IMethodSymbol { PartialImplementationPart: { } implementation }:
                return implementation;
            case IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet, AssociatedSymbol: IPropertySymbol property } accessor
                when PartialPropertyImplementation(property) is { } implementation:
                return (accessor.MethodKind == MethodKind.PropertyGet ? implementation.GetMethod : implementation.SetMethod) ?? symbol;
            case IPropertySymbol property when PartialPropertyImplementation(property) is { } implementation:
                return implementation;
            default:
                return symbol;
        }
    }

    /// <summary>The syntax of the declaration of a member that has its body (see <see cref="WithBody"/>).</summary>
    private static ImmutableArray<SyntaxReference> BodyReferences(ISymbol symbol) => WithBody(symbol).DeclaringSyntaxReferences;

    // Partial properties (C# 13) postdate the Roslyn this analyzer builds against; the compiler running it exposes them.
    private static readonly System.Reflection.PropertyInfo? PropertyPartialImplementationPart =
        typeof(IPropertySymbol).GetProperty("PartialImplementationPart");

    private static IPropertySymbol? PartialPropertyImplementation(IPropertySymbol property) =>
        PropertyPartialImplementationPart?.GetValue(property) as IPropertySymbol;

    /// <summary>The values a function body returns, not counting nested lambdas and local functions.</summary>
    private static void CollectReturns(IOperation operation, List<IOperation?> returned)
    {
        foreach (var child in operation.ChildOperations)
        {
            switch (child)
            {
                case IReturnOperation { Kind: OperationKind.Return } @return:
                    returned.Add(@return.ReturnedValue);
                    break;
                case IAnonymousFunctionOperation or ILocalFunctionOperation:
                    break;
                default:
                    CollectReturns(child, returned);
                    break;
            }
        }
    }

    /// <summary>
    /// The targets of a deconstruction (or a foreach into existing variables), each with the value it receives when the
    /// value is a tuple literal that pairs with it by position, or <see langword="null"/>.
    /// </summary>
    private static IEnumerable<(IOperation Target, IOperation? Value)> Pair(IOperation target, IOperation? value)
    {
        if (Unwrap(target) is not ITupleOperation targetTuple)
        {
            yield return (target, value);
            yield break;
        }

        var valueTuple = Unwrap(value) as ITupleOperation;
        for (var i = 0; i < targetTuple.Elements.Length; i++)
        {
            var element = valueTuple is not null && i < valueTuple.Elements.Length ? valueTuple.Elements[i] : null;
            foreach (var pair in Pair(targetTuple.Elements[i], element))
            {
                yield return pair;
            }
        }
    }

    /// <summary>
    /// An operation without the conversions that keep its value (identity, reference, nullable, tuple; not a
    /// user-defined one, which computes a new value) and without parentheses.
    /// </summary>
    private static IOperation? Unwrap(IOperation? operation)
    {
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation { OperatorMethod: null } conversion:
                    operation = conversion.Operand;
                    continue;
                case IParenthesizedOperation parenthesized:
                    operation = parenthesized.Operand;
                    continue;
                default:
                    return operation;
            }
        }
    }

    private static bool IsOverridable(ISymbol member) =>
        member.ContainingType?.TypeKind == TypeKind.Interface ||
        (member is { IsVirtual: true } or { IsAbstract: true } or { IsOverride: true, IsSealed: false } && member.ContainingType?.IsSealed != true);

    /// <summary>
    /// Whether reading <paramref name="member"/> yields what was last stored in it: a field, a field-like event, or a
    /// non-overridable auto-property that is not a component parameter (which applying the parameters writes).
    /// </summary>
    private static bool HoldsWhatIsStored(ISymbol member)
    {
        switch (member)
        {
            case IFieldSymbol:
                return true;
            case IEventSymbol eventSymbol:
                return !BodyReferences(eventSymbol).IsEmpty &&
                       BodyReferences(eventSymbol).All(static r => r.GetSyntax() is VariableDeclaratorSyntax);
            case IPropertySymbol property:
                if (property is { IsVirtual: true } or { IsAbstract: true } or { IsOverride: true } ||
                    BodyReferences(property).IsEmpty ||
                    property.GetAttributes().Any(static a => IsParameterAttribute(a.AttributeClass)))
                {
                    return false;
                }

                return BodyReferences(property).All(static r =>
                    r.GetSyntax() is PropertyDeclarationSyntax { ExpressionBody: null, AccessorList.Accessors: var accessors } &&
                    accessors.All(static a => a.Body is null && a.ExpressionBody is null));
            default:
                return false;
        }

        static bool IsParameterAttribute(INamedTypeSymbol? attribute)
        {
            for (var current = attribute; current is not null; current = current.BaseType)
            {
                if (current is { Name: "ParameterAttribute" or "CascadingParameterAttributeBase" or "CascadingParameterAttribute" } &&
                    current.ContainingNamespace?.ToDisplayString() == "Microsoft.AspNetCore.Components")
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The members an operation runs code of, explicitly or implicitly, and whether it invokes them here (a method group
    /// only refers to one). <see langword="null"/> stands for code that cannot be named here (a deconstruction,
    /// <c>foreach</c> or <c>using</c> on a type of this compilation).
    /// </summary>
    private static IEnumerable<(ISymbol? Member, bool Invoked)> CalledMembers(IOperation operation)
    {
        switch (operation)
        {
            case IInvocationOperation invocation:
                yield return (invocation.TargetMethod.OriginalDefinition, true);
                break;
            case IObjectCreationOperation { Constructor: { } constructor }:
                yield return (constructor.OriginalDefinition, true);
                break;
            case IPropertyReferenceOperation property:
                var (gets, sets) = AccessorsRun(property);
                if (gets && property.Property.GetMethod is { } getter)
                {
                    yield return (getter.OriginalDefinition, true);
                }

                if (sets && property.Property.SetMethod is { } setter)
                {
                    yield return (setter.OriginalDefinition, true);
                }

                break;
            case IEventReferenceOperation { Parent: IEventAssignmentOperation eventAssignment } eventReference
                when (eventAssignment.Adds ? eventReference.Event.AddMethod : eventReference.Event.RemoveMethod) is { } eventAccessor:
                yield return (eventAccessor.OriginalDefinition, true);
                break;
            case IMethodReferenceOperation methodReference:
                yield return (methodReference.Method.OriginalDefinition, false);
                break;
            case IBinaryOperation { OperatorMethod: { } binaryOperator }:
                yield return (binaryOperator.OriginalDefinition, true);
                break;
            case IUnaryOperation { OperatorMethod: { } unaryOperator }:
                yield return (unaryOperator.OriginalDefinition, true);
                break;
            case IIncrementOrDecrementOperation { OperatorMethod: { } incrementOperator }:
                yield return (incrementOperator.OriginalDefinition, true);
                break;
            case ICompoundAssignmentOperation { OperatorMethod: { } compoundOperator }:
                yield return (compoundOperator.OriginalDefinition, true);
                break;
            case IConversionOperation { OperatorMethod: { } conversionOperator }:
                yield return (conversionOperator.OriginalDefinition, true);
                break;
            case IDeconstructionAssignmentOperation deconstruction when IsFromSource(deconstruction.Value.Type):
            case IForEachLoopOperation forEach when IsFromSource(UnwrapValueConversions(forEach.Collection)?.Type):
            case IUsingOperation @using when @using.Resources.DescendantsAndSelf().Any(static r => IsFromSource(r.Type)):
                yield return (null, true);
                break;
        }

        static bool IsFromSource(ITypeSymbol? type) => type is { IsTupleType: false } && type.Locations.Any(static l => l.IsInSource);
    }

    /// <summary>
    /// The accessors a property reference runs: a read runs <c>get</c>, an assignment or deconstruction into it runs
    /// <c>set</c>, a compound assignment, <c>??=</c> or increment runs both. A ref-returning property only runs <c>get</c>.
    /// </summary>
    private static (bool Get, bool Set) AccessorsRun(IPropertyReferenceOperation property)
    {
        if (property.Property.ReturnsByRef)
        {
            return (true, false);
        }

        IOperation current = property;
        while (current.Parent is ITupleOperation)
        {
            current = current.Parent;
        }

        return current.Parent switch
        {
            ISimpleAssignmentOperation assignment when assignment.Target == current => (false, true),
            IDeconstructionAssignmentOperation deconstruction when deconstruction.Target == current => (false, true),
            ICompoundAssignmentOperation compound when compound.Target == current => (true, true),
            ICoalesceAssignmentOperation coalesce when coalesce.Target == current => (true, true),
            IIncrementOrDecrementOperation increment when increment.Target == current => (true, true),
            _ => (true, false),
        };
    }

    /// <summary>Whether a function has <c>goto</c> or a label in its own body (not in a nested lambda or local function).</summary>
    private static bool HasUnstructuredControlFlow(SyntaxNode function) =>
        function.DescendantNodes(n => n == function || !IsFunctionSyntax(n))
            .Any(static n => n is GotoStatementSyntax or LabeledStatementSyntax);

    private static bool IsLoopStatement(SyntaxNode node) =>
        node is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax;

    private static bool IsFunctionSyntax(SyntaxNode n) =>
        n is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or ArrowExpressionClauseSyntax { Parent: BasePropertyDeclarationSyntax } or
             LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax;

    private static ISymbol? TryGetInstanceMemberSymbol(IOperation? target)
    {
        if (target is IFieldReferenceOperation fieldTarget &&
            !fieldTarget.Field.IsStatic &&
            UnwrapParentheses(fieldTarget.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            return fieldTarget.Field;
        }

        if (target is IPropertyReferenceOperation propTarget &&
            !propTarget.Property.IsStatic &&
            !propTarget.Property.IsIndexer &&
            propTarget.Arguments.IsEmpty &&
            UnwrapParentheses(propTarget.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            return propTarget.Property;
        }

        if (target is IEventReferenceOperation evTarget &&
            !evTarget.Event.IsStatic &&
            UnwrapParentheses(evTarget.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            return evTarget.Event;
        }

        return null;
    }

    private static bool IsExhaustiveSwitchStatement(ISwitchOperation switchOp)
    {
        var valueType = switchOp.Value.Type;
        var hasBoolTrue = false;
        var hasBoolFalse = false;
        HashSet<object>? remainingEnumValues = null;
        if (valueType is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType && !HasFlagsAttribute(enumType))
        {
            foreach (var member in enumType.GetMembers())
            {
                if (member is IFieldSymbol { IsConst: true, HasConstantValue: true, ConstantValue: { } enumVal })
                {
                    (remainingEnumValues ??= []).Add(enumVal);
                }
            }
        }

        foreach (var switchCase in switchOp.Cases)
        {
            foreach (var clause in switchCase.Clauses)
            {
                if (clause is IDefaultCaseClauseOperation)
                {
                    return true;
                }

                if (clause is ISingleValueCaseClauseOperation { Value.ConstantValue: { HasValue: true, Value: var singleConst } })
                {
                    if (singleConst is true)
                    {
                        hasBoolTrue = true;
                    }
                    else if (singleConst is false)
                    {
                        hasBoolFalse = true;
                    }

                    if (singleConst is not null)
                    {
                        remainingEnumValues?.Remove(singleConst);
                    }
                }
                else if (clause is IPatternCaseClauseOperation { Guard: null or { ConstantValue: { HasValue: true, Value: true } } } patClause)
                {
                    if (IsCatchAllSwitchPattern(patClause.Pattern, valueType))
                    {
                        return true;
                    }

                    if (patClause.Pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: var patConst } })
                    {
                        if (patConst is true)
                        {
                            hasBoolTrue = true;
                        }
                        else if (patConst is false)
                        {
                            hasBoolFalse = true;
                        }

                        if (patConst is not null)
                        {
                            remainingEnumValues?.Remove(patConst);
                        }
                    }
                }
            }
        }

        if (valueType?.SpecialType == SpecialType.System_Boolean && hasBoolTrue && hasBoolFalse)
        {
            return true;
        }

        if (remainingEnumValues is { Count: 0 })
        {
            return true;
        }

        return false;
    }

    private static bool IsCatchAllSwitchPattern(IPatternOperation pattern, ITypeSymbol? inputType)
    {
        if (pattern is IDiscardPatternOperation)
        {
            return true;
        }

        if (pattern is IDeclarationPatternOperation { MatchesNull: true } declPat &&
            inputType is not null &&
            (declPat.MatchedType is null ||
             SymbolEqualityComparer.Default.Equals(inputType, declPat.MatchedType) ||
             declPat.MatchedType.SpecialType == SpecialType.System_Object))
        {
            return true;
        }

        return false;
    }

    private static bool HasFlagsAttribute(INamedTypeSymbol enumType)
    {
        foreach (var attr in enumType.GetAttributes())
        {
            if (attr.AttributeClass is { Name: "FlagsAttribute" } attrClass &&
                attrClass.ContainingNamespace?.ToDisplayString() == "System")
            {
                return true;
            }
        }

        return false;
    }

    private sealed class HelperTraceKeyComparer : IEqualityComparer<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams)>
    {
        public static readonly HelperTraceKeyComparer Instance = new();

        public bool Equals(
            (IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams) x,
            (IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams) y) =>
            x.StopAtRoot == y.StopAtRoot &&
            x.StopAtAwait == y.StopAtAwait &&
            x.StopAtBaseSetParams == y.StopAtBaseSetParams &&
            SymbolEqualityComparer.Default.Equals(x.Method, y.Method);

        public int GetHashCode((IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams) obj)
        {
            unchecked
            {
                var hash = SymbolEqualityComparer.Default.GetHashCode(obj.Method);
                hash = (hash * 397) ^ (obj.StopAtRoot ? 1 : 0);
                hash = (hash * 397) ^ (obj.StopAtAwait ? 2 : 0);
                hash = (hash * 397) ^ (obj.StopAtBaseSetParams ? 4 : 0);
                return hash;
            }
        }
    }

    private static IOperation? FindImmediateEnclosingNestedBody(IInvocationOperation rootInvocation)
    {
        for (var current = rootInvocation.Parent; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation anon)
            {
                return anon.Body;
            }

            if (current is ILocalFunctionOperation localFunc)
            {
                return localFunc.Body;
            }
        }

        return null;
    }

    private static void TraceFactoryArgument(
        IOperation? argValue,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<SyntaxNode> targetNodes,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        var unwrapped = UnwrapValueConversions(argValue);
        if (unwrapped is null)
        {
            return;
        }

        if (unwrapped is IAnonymousFunctionOperation anon)
        {
            TraceSynchronousExecution(
                anon.Body,
                stopAtRootInvocation: false,
                stopAtAwait: true,
                stopAtBaseSetParameters: false,
                setParamsState: null,
                rootInvocation,
                known,
                context,
                models,
                targetNodes,
                activeStack,
                helperCache);
            return;
        }

        if (unwrapped is IMethodReferenceOperation methodRef &&
            !methodRef.Method.IsStatic &&
            ShouldInspectHelperMethod(methodRef.Method, methodRef.Instance, scopeMethod: null))
        {
            TraceInvokedHelperTargets(
                methodRef.Method,
                methodRef,
                methodRef.Instance,
                isVirtualCall: methodRef.IsVirtual,
                stopAtRootInvocation: false,
                stopAtAwait: true,
                stopAtBaseSetParameters: false,
                setParamsState: null,
                rootInvocation,
                known,
                context,
                models,
                targetNodes,
                activeStack,
                helperCache);
            return;
        }

        TraceSynchronousExecution(
            unwrapped,
            stopAtRootInvocation: false,
            stopAtAwait: true,
            stopAtBaseSetParameters: false,
            setParamsState: null,
            rootInvocation,
            known,
            context,
            models,
            targetNodes,
            activeStack,
            helperCache);
    }

    private static TraceOutcome TraceMethodBodies(
        IMethodSymbol methodDef,
        bool stopAtRootInvocation,
        bool stopAtAwait,
        bool stopAtBaseSetParameters,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<SyntaxNode> targetNodes,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache,
        SetParametersTraceState? setParamsState = null)
    {
        if (methodDef.IsAbstract || methodDef.IsImplicitlyDeclared)
        {
            return TraceOutcome.CompletedSync;
        }

        var key = (methodDef, stopAtRootInvocation, stopAtAwait, stopAtBaseSetParameters);
        if (setParamsState is null && helperCache.TryGetValue(key, out var cached))
        {
            targetNodes.UnionWith(cached.Nodes);
            return cached.Outcome;
        }

        if (!activeStack.Add(methodDef))
        {
            return TraceOutcome.CompletedSync;
        }

        var methodNodes = setParamsState is null ? new HashSet<SyntaxNode>() : targetNodes;
        var worstOutcome = TraceOutcome.CompletedSync;
        try
        {
            foreach (var syntaxRef in BodyReferences(methodDef))
            {
                var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                if (!models.TryGetValue(syntaxRef.SyntaxTree, out var model))
                {
                    model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
                    models[syntaxRef.SyntaxTree] = model;
                }

                foreach (var bodyOp in GetOperationsForSyntax(syntax, model, context.CancellationToken))
                {
                    var outcome = TraceSynchronousExecution(
                        bodyOp,
                        stopAtRootInvocation,
                        stopAtAwait,
                        stopAtBaseSetParameters,
                        setParamsState,
                        rootInvocation,
                        known,
                        context,
                        models,
                        methodNodes,
                        activeStack,
                        helperCache);
                    if (outcome > worstOutcome)
                    {
                        worstOutcome = outcome;
                    }
                }
            }
        }
        finally
        {
            activeStack.Remove(methodDef);
        }

        if (setParamsState is null)
        {
            helperCache[key] = (worstOutcome, methodNodes);
            targetNodes.UnionWith(methodNodes);
        }

        return worstOutcome;
    }

    private static TraceOutcome TraceInvokedHelperTargets(
        IMethodSymbol targetMethod,
        IOperation callSite,
        IOperation? instance,
        bool isVirtualCall,
        bool stopAtRootInvocation,
        bool stopAtAwait,
        bool stopAtBaseSetParameters,
        SetParametersTraceState? setParamsState,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<SyntaxNode> targetNodes,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        var def = targetMethod.OriginalDefinition;
        if (def.MethodKind == MethodKind.LocalFunction)
        {
            var lfKey = (def, stopAtRootInvocation, stopAtAwait, stopAtBaseSetParameters);
            if (setParamsState is null && helperCache.TryGetValue(lfKey, out var cachedLf))
            {
                targetNodes.UnionWith(cachedLf.Nodes);
                return cachedLf.Outcome;
            }

            var localFunc = FindEnclosingLocalFunctionOperation(callSite, def);
            if (localFunc?.Body is null || !activeStack.Add(def))
            {
                return TraceOutcome.CompletedSync;
            }

            var lfNodes = setParamsState is null ? new HashSet<SyntaxNode>() : targetNodes;
            TraceOutcome lfOutcome;
            try
            {
                lfOutcome = TraceSynchronousExecution(
                    localFunc.Body,
                    stopAtRootInvocation,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    setParamsState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    lfNodes,
                    activeStack,
                    helperCache);
            }
            finally
            {
                activeStack.Remove(def);
            }

            if (setParamsState is null)
            {
                helperCache[lfKey] = (lfOutcome, lfNodes);
                targetNodes.UnionWith(lfNodes);
            }

            return lfOutcome;
        }

        var baseOutcome = TraceMethodBodies(
            def,
            stopAtRootInvocation,
            stopAtAwait,
            stopAtBaseSetParameters,
            rootInvocation,
            known,
            context,
            models,
            targetNodes,
            activeStack,
            helperCache,
            setParamsState);

        if ((isVirtualCall || def.IsAbstract) && (def.IsAbstract || def.IsVirtual || def.IsOverride))
        {
            var receiverType = instance?.Type as INamedTypeSymbol ?? context.ContainingSymbol?.ContainingType;
            if (receiverType is not null)
            {
                foreach (var ov in known.GetOverridingMethods(def, receiverType))
                {
                    var ovOutcome = TraceMethodBodies(
                        ov.OriginalDefinition,
                        stopAtRootInvocation,
                        stopAtAwait,
                        stopAtBaseSetParameters,
                        rootInvocation,
                        known,
                        context,
                        models,
                        targetNodes,
                        activeStack,
                        helperCache,
                        setParamsState);
                    if (ovOutcome > baseOutcome)
                    {
                        baseOutcome = ovOutcome;
                    }
                }
            }
        }

        return baseOutcome;
    }

    private static TraceOutcome TraceSynchronousExecution(
        IOperation? node,
        bool stopAtRootInvocation,
        bool stopAtAwait,
        bool stopAtBaseSetParameters,
        SetParametersTraceState? setParamsState,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<SyntaxNode> targetNodes,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        if (node is null)
        {
            return TraceOutcome.CompletedSync;
        }

        context.CancellationToken.ThrowIfCancellationRequested();

        var activeTargetSet = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;

        if (stopAtRootInvocation && node == rootInvocation)
        {
            foreach (var child in node.ChildOperations)
            {
                TraceSynchronousExecution(
                    child,
                    stopAtRootInvocation: false,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    setParamsState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    activeTargetSet,
                    activeStack,
                    helperCache);
            }

            return TraceOutcome.ReachedHookOrBaseSetParams;
        }

        if (node is IAnonymousFunctionOperation anonFunc)
        {
            if (stopAtRootInvocation && IsDescendantOf(rootInvocation, anonFunc))
            {
                return TraceSynchronousExecution(
                    anonFunc.Body,
                    stopAtRootInvocation: true,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    setParamsState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    activeTargetSet,
                    activeStack,
                    helperCache);
            }

            return TraceOutcome.CompletedSync;
        }

        if (node is ILocalFunctionOperation)
        {
            return TraceOutcome.CompletedSync;
        }

        if (node is IBlockOperation blockOp)
        {
            var hasAsyncUsingDecl = false;
            foreach (var stmt in blockOp.Operations)
            {
                var currentDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
                if (stmt is IUsingDeclarationOperation { IsAsynchronous: true } asyncUsingDecl)
                {
                    var declOutcome = TraceSynchronousExecution(
                        asyncUsingDecl.DeclarationGroup,
                        stopAtRootInvocation,
                        stopAtAwait,
                        stopAtBaseSetParameters,
                        setParamsState,
                        rootInvocation,
                        known,
                        context,
                        models,
                        currentDest,
                        activeStack,
                        helperCache);
                    if (declOutcome != TraceOutcome.CompletedSync)
                    {
                        return declOutcome;
                    }

                    (setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes).Add(asyncUsingDecl.Syntax);
                    if (!IsKnownSynchronouslyDisposedResources(asyncUsingDecl.DeclarationGroup, rootInvocation, known, context, models, activeStack, helperCache))
                    {
                        hasAsyncUsingDecl = true;
                    }

                    continue;
                }

                var stmtOutcome = TraceSynchronousExecution(
                    stmt,
                    stopAtRootInvocation,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    setParamsState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    currentDest,
                    activeStack,
                    helperCache);
                if (stmtOutcome != TraceOutcome.CompletedSync)
                {
                    return stmtOutcome;
                }
            }

            (setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes).Add(blockOp.Syntax);
            return stopAtAwait && hasAsyncUsingDecl ? TraceOutcome.YieldedAsync : TraceOutcome.CompletedSync;
        }

        if (node is IForEachLoopOperation { IsAsynchronous: true } asyncForEach)
        {
            var collOutcome = TraceSynchronousExecution(
                asyncForEach.Collection,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                activeTargetSet,
                activeStack,
                helperCache);
            if (collOutcome != TraceOutcome.CompletedSync)
            {
                return collOutcome;
            }

            if (stopAtAwait &&
                !IsKnownSynchronouslyCompletedAsyncEnumerable(
                    asyncForEach.Collection,
                    rootInvocation,
                    known,
                    context,
                    models,
                    activeStack,
                    helperCache,
                    depth: 0))
            {
                return TraceOutcome.YieldedAsync;
            }

            var loopBodyDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
            var loopBodyOutcome = TraceSynchronousExecution(
                asyncForEach.Body,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                loopBodyDest,
                activeStack,
                helperCache);
            if (loopBodyOutcome != TraceOutcome.CompletedSync)
            {
                return loopBodyOutcome;
            }

            (setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes).Add(asyncForEach.Syntax);
            return TraceOutcome.CompletedSync;
        }

        if (node is IUsingOperation { IsAsynchronous: true } asyncUsing)
        {
            var resOutcome = TraceSynchronousExecution(
                asyncUsing.Resources,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                activeTargetSet,
                activeStack,
                helperCache);
            if (resOutcome != TraceOutcome.CompletedSync)
            {
                return resOutcome;
            }

            var bodyDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
            var bodyOutcome = TraceSynchronousExecution(
                asyncUsing.Body,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                bodyDest,
                activeStack,
                helperCache);
            if (bodyOutcome != TraceOutcome.CompletedSync)
            {
                return bodyOutcome;
            }

            (setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes).Add(asyncUsing.Syntax);
            return stopAtAwait && !IsKnownSynchronouslyDisposedResources(asyncUsing.Resources, rootInvocation, known, context, models, activeStack, helperCache)
                ? TraceOutcome.YieldedAsync
                : TraceOutcome.CompletedSync;
        }

        if (node is IConditionalOperation conditional)
        {
            var condOutcome = TraceSynchronousExecution(
                conditional.Condition,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                activeTargetSet,
                activeStack,
                helperCache);
            if (condOutcome != TraceOutcome.CompletedSync)
            {
                return condOutcome;
            }

            if (conditional.Condition.ConstantValue is { HasValue: true, Value: bool constCond })
            {
                var takenBranch = constCond ? conditional.WhenTrue : conditional.WhenFalse;
                var takenDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
                if (takenBranch is not null)
                {
                    var takenOutcome = TraceSynchronousExecution(
                        takenBranch,
                        stopAtRootInvocation,
                        stopAtAwait,
                        stopAtBaseSetParameters,
                        setParamsState,
                        rootInvocation,
                        known,
                        context,
                        models,
                        takenDest,
                        activeStack,
                        helperCache);
                    if (takenOutcome != TraceOutcome.CompletedSync)
                    {
                        return takenOutcome;
                    }
                }

                (setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes).Add(conditional.Syntax);
                return TraceOutcome.CompletedSync;
            }

            var destAfterCond = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
            var trueNodes = new HashSet<SyntaxNode>();
            var trueState = setParamsState is not null ? new SetParametersTraceState { AppliedParameters = setParamsState.AppliedParameters } : null;
            var trueOutcome = TraceSynchronousExecution(
                conditional.WhenTrue,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                trueState,
                rootInvocation,
                known,
                context,
                models,
                trueNodes,
                activeStack,
                helperCache);

            var falseNodes = new HashSet<SyntaxNode>();
            var falseState = setParamsState is not null ? new SetParametersTraceState { AppliedParameters = setParamsState.AppliedParameters } : null;
            var falseOutcome = conditional.WhenFalse is not null
                ? TraceSynchronousExecution(
                    conditional.WhenFalse,
                    stopAtRootInvocation,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    falseState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    falseNodes,
                    activeStack,
                    helperCache)
                : TraceOutcome.CompletedSync;

            if (trueOutcome == TraceOutcome.CompletedSync && falseOutcome == TraceOutcome.CompletedSync)
            {
                destAfterCond.UnionWith(trueNodes);
                destAfterCond.UnionWith(falseNodes);
                if (setParamsState is not null)
                {
                    if (trueState is not null)
                    {
                        setParamsState.FreshNodes.UnionWith(trueState.FreshNodes);
                    }

                    if (falseState is not null)
                    {
                        setParamsState.FreshNodes.UnionWith(falseState.FreshNodes);
                    }

                    if (conditional.WhenFalse is not null && trueState?.AppliedParameters == true && falseState?.AppliedParameters == true)
                    {
                        setParamsState.AppliedParameters = true;
                    }
                }

                destAfterCond.Add(conditional.Syntax);
                return TraceOutcome.CompletedSync;
            }

            if (stopAtRootInvocation && trueOutcome == TraceOutcome.ReachedHookOrBaseSetParams && IsDescendantOf(rootInvocation, conditional.WhenTrue))
            {
                destAfterCond.UnionWith(trueNodes);
                if (setParamsState is not null && trueState is not null)
                {
                    setParamsState.FreshNodes.UnionWith(trueState.FreshNodes);
                }
            }

            if (stopAtRootInvocation && conditional.WhenFalse is not null && falseOutcome == TraceOutcome.ReachedHookOrBaseSetParams && IsDescendantOf(rootInvocation, conditional.WhenFalse))
            {
                destAfterCond.UnionWith(falseNodes);
                if (setParamsState is not null && falseState is not null)
                {
                    setParamsState.FreshNodes.UnionWith(falseState.FreshNodes);
                }
            }

            return trueOutcome >= falseOutcome ? trueOutcome : falseOutcome;
        }

        if (node is ISwitchOperation switchOp)
        {
            var valOutcome = TraceSynchronousExecution(
                switchOp.Value,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                activeTargetSet,
                activeStack,
                helperCache);
            if (valOutcome != TraceOutcome.CompletedSync)
            {
                return valOutcome;
            }

            var destAfterVal = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
            var worstCaseOutcome = TraceOutcome.CompletedSync;
            var bufferedCases = new List<(ISwitchCaseOperation Case, TraceOutcome Outcome, HashSet<SyntaxNode> Nodes, HashSet<SyntaxNode>? Fresh)>(switchOp.Cases.Length);
            foreach (var switchCase in switchOp.Cases)
            {
                var caseNodes = new HashSet<SyntaxNode>();
                var caseState = setParamsState is not null ? new SetParametersTraceState { AppliedParameters = setParamsState.AppliedParameters } : null;
                var caseOutcome = TraceSynchronousExecution(
                    switchCase,
                    stopAtRootInvocation,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    caseState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    caseNodes,
                    activeStack,
                    helperCache);
                bufferedCases.Add((switchCase, caseOutcome, caseNodes, caseState?.FreshNodes));
                if (caseOutcome > worstCaseOutcome)
                {
                    worstCaseOutcome = caseOutcome;
                }
            }

            if (worstCaseOutcome == TraceOutcome.CompletedSync)
            {
                foreach (var bc in bufferedCases)
                {
                    destAfterVal.UnionWith(bc.Nodes);
                    if (setParamsState is not null && bc.Fresh is not null)
                    {
                        setParamsState.FreshNodes.UnionWith(bc.Fresh);
                    }
                }

                destAfterVal.Add(switchOp.Syntax);
                return TraceOutcome.CompletedSync;
            }

            if (stopAtRootInvocation)
            {
                foreach (var bc in bufferedCases)
                {
                    if (bc.Outcome == TraceOutcome.ReachedHookOrBaseSetParams && IsDescendantOf(rootInvocation, bc.Case))
                    {
                        destAfterVal.UnionWith(bc.Nodes);
                        if (setParamsState is not null && bc.Fresh is not null)
                        {
                            setParamsState.FreshNodes.UnionWith(bc.Fresh);
                        }
                    }
                }
            }

            return worstCaseOutcome;
        }

        if (node is ISwitchExpressionOperation switchExpr)
        {
            var valOutcome = TraceSynchronousExecution(
                switchExpr.Value,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                activeTargetSet,
                activeStack,
                helperCache);
            if (valOutcome != TraceOutcome.CompletedSync)
            {
                return valOutcome;
            }

            var destAfterVal = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
            var worstArmOutcome = TraceOutcome.CompletedSync;
            var bufferedArms = new List<(ISwitchExpressionArmOperation Arm, TraceOutcome Outcome, HashSet<SyntaxNode> Nodes, HashSet<SyntaxNode>? Fresh)>(switchExpr.Arms.Length);
            foreach (var arm in switchExpr.Arms)
            {
                var armNodes = new HashSet<SyntaxNode>();
                var armState = setParamsState is not null ? new SetParametersTraceState { AppliedParameters = setParamsState.AppliedParameters } : null;
                var armOutcome = TraceSynchronousExecution(
                    arm,
                    stopAtRootInvocation,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    armState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    armNodes,
                    activeStack,
                    helperCache);
                bufferedArms.Add((arm, armOutcome, armNodes, armState?.FreshNodes));
                if (armOutcome > worstArmOutcome)
                {
                    worstArmOutcome = armOutcome;
                }
            }

            if (worstArmOutcome == TraceOutcome.CompletedSync)
            {
                foreach (var ba in bufferedArms)
                {
                    destAfterVal.UnionWith(ba.Nodes);
                    if (setParamsState is not null && ba.Fresh is not null)
                    {
                        setParamsState.FreshNodes.UnionWith(ba.Fresh);
                    }
                }

                destAfterVal.Add(switchExpr.Syntax);
                return TraceOutcome.CompletedSync;
            }

            if (stopAtRootInvocation)
            {
                foreach (var ba in bufferedArms)
                {
                    if (ba.Outcome == TraceOutcome.ReachedHookOrBaseSetParams && IsDescendantOf(rootInvocation, ba.Arm))
                    {
                        destAfterVal.UnionWith(ba.Nodes);
                        if (setParamsState is not null && ba.Fresh is not null)
                        {
                            setParamsState.FreshNodes.UnionWith(ba.Fresh);
                        }
                    }
                }
            }

            return worstArmOutcome;
        }

        if (node is ITryOperation tryOp)
        {
            var bodyOutcome = TraceSynchronousExecution(
                tryOp.Body,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                activeTargetSet,
                activeStack,
                helperCache);
            if (bodyOutcome != TraceOutcome.CompletedSync)
            {
                return bodyOutcome;
            }

            var worstCatchOutcome = TraceOutcome.CompletedSync;
            var bufferedCatches = new List<(ICatchClauseOperation Clause, TraceOutcome Outcome, HashSet<SyntaxNode> Nodes, HashSet<SyntaxNode>? Fresh)>(tryOp.Catches.Length);
            foreach (var catchClause in tryOp.Catches)
            {
                var catchNodes = new HashSet<SyntaxNode>();
                var catchState = setParamsState is not null ? new SetParametersTraceState { AppliedParameters = setParamsState.AppliedParameters } : null;
                var catchOutcome = TraceSynchronousExecution(
                    catchClause,
                    stopAtRootInvocation,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    catchState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    catchNodes,
                    activeStack,
                    helperCache);
                bufferedCatches.Add((catchClause, catchOutcome, catchNodes, catchState?.FreshNodes));
                if (catchOutcome > worstCatchOutcome)
                {
                    worstCatchOutcome = catchOutcome;
                }
            }

            if (worstCatchOutcome != TraceOutcome.CompletedSync)
            {
                if (stopAtRootInvocation)
                {
                    var destForHookCatch = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
                    foreach (var bc in bufferedCatches)
                    {
                        if (bc.Outcome == TraceOutcome.ReachedHookOrBaseSetParams && IsDescendantOf(rootInvocation, bc.Clause))
                        {
                            destForHookCatch.UnionWith(bc.Nodes);
                            if (setParamsState is not null && bc.Fresh is not null)
                            {
                                setParamsState.FreshNodes.UnionWith(bc.Fresh);
                            }
                        }
                    }
                }

                return worstCatchOutcome;
            }

            var catchDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
            foreach (var bc in bufferedCatches)
            {
                catchDest.UnionWith(bc.Nodes);
                if (setParamsState is not null && bc.Fresh is not null)
                {
                    setParamsState.FreshNodes.UnionWith(bc.Fresh);
                }
            }

            if (tryOp.Finally is not null)
            {
                var finallyDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
                var finallyOutcome = TraceSynchronousExecution(
                    tryOp.Finally,
                    stopAtRootInvocation,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    setParamsState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    finallyDest,
                    activeStack,
                    helperCache);
                if (finallyOutcome != TraceOutcome.CompletedSync)
                {
                    return finallyOutcome;
                }
            }

            (setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes).Add(tryOp.Syntax);
            return TraceOutcome.CompletedSync;
        }

        if (node is IAwaitOperation awaitOp)
        {
            var operandOutcome = TraceSynchronousExecution(
                awaitOp.Operation,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                activeTargetSet,
                activeStack,
                helperCache);
            if (operandOutcome != TraceOutcome.CompletedSync)
            {
                return operandOutcome;
            }

            if (stopAtAwait &&
                !IsKnownSynchronouslyCompletedAwait(
                    awaitOp.Operation,
                    rootInvocation,
                    known,
                    context,
                    models,
                    activeStack,
                    helperCache,
                    depth: 0))
            {
                return TraceOutcome.YieldedAsync;
            }

            (setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes).Add(awaitOp.Syntax);
            return TraceOutcome.CompletedSync;
        }

        if (node is IInvocationOperation call)
        {
            foreach (var child in call.ChildOperations)
            {
                var childDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
                var childOutcome = TraceSynchronousExecution(
                    child,
                    stopAtRootInvocation,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    setParamsState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    childDest,
                    activeStack,
                    helperCache);
                if (childOutcome != TraceOutcome.CompletedSync)
                {
                    return childOutcome;
                }
            }

            if (setParamsState is not null &&
                call.TargetMethod.Name == "SetParameterProperties" &&
                call.TargetMethod.ContainingType?.Name == "ParameterView")
            {
                setParamsState.AppliedParameters = true;
            }

            if (stopAtBaseSetParameters &&
                call.TargetMethod.Name == "SetParametersAsync" &&
                (call.Instance?.Syntax is BaseExpressionSyntax || !call.IsVirtual))
            {
                return TraceOutcome.ReachedHookOrBaseSetParams;
            }

            var callDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
            if (!call.TargetMethod.IsStatic && ShouldInspectHelperMethod(call.TargetMethod, call.Instance, scopeMethod: null))
            {
                var calleeStopAtAwait = stopAtAwait || !IsDirectlyAwaitedInvocation(call);
                var calleeOutcome = TraceInvokedHelperTargets(
                    call.TargetMethod,
                    call,
                    call.Instance,
                    isVirtualCall: call.IsVirtual,
                    stopAtRootInvocation,
                    calleeStopAtAwait,
                    stopAtBaseSetParameters,
                    setParamsState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    callDest,
                    activeStack,
                    helperCache);
                // Only ReachedHookOrBaseSetParams halts the caller of an unawaited invocation; an async callee that
                // yields internally returns an incomplete Task and lets the caller continue synchronously unless awaited.
                if (calleeOutcome == TraceOutcome.ReachedHookOrBaseSetParams)
                {
                    return TraceOutcome.ReachedHookOrBaseSetParams;
                }
            }

            callDest.Add(call.Syntax);
            return TraceOutcome.CompletedSync;
        }

        if (node is IPropertyReferenceOperation propRef &&
            !propRef.Property.IsStatic &&
            !propRef.Property.IsIndexer &&
            propRef.Arguments.IsEmpty &&
            propRef.Property.GetMethod is { IsImplicitlyDeclared: false } getter &&
            UnwrapParentheses(propRef.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            if (propRef.Instance is not null)
            {
                var instOutcome = TraceSynchronousExecution(
                    propRef.Instance,
                    stopAtRootInvocation,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    setParamsState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    activeTargetSet,
                    activeStack,
                    helperCache);
                if (instOutcome != TraceOutcome.CompletedSync)
                {
                    return instOutcome;
                }
            }

            var propDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
            var getterOutcome = TraceInvokedHelperTargets(
                getter,
                propRef,
                propRef.Instance,
                isVirtualCall: propRef.Instance?.Syntax is not BaseExpressionSyntax,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                propDest,
                activeStack,
                helperCache);
            if (getterOutcome == TraceOutcome.ReachedHookOrBaseSetParams)
            {
                return TraceOutcome.ReachedHookOrBaseSetParams;
            }

            propDest.Add(propRef.Syntax);
            return TraceOutcome.CompletedSync;
        }

        if (node is IDeconstructionAssignmentOperation deconOp)
        {
            foreach (var child in deconOp.ChildOperations)
            {
                var childDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
                var childOutcome = TraceSynchronousExecution(
                    child,
                    stopAtRootInvocation,
                    stopAtAwait,
                    stopAtBaseSetParameters,
                    setParamsState,
                    rootInvocation,
                    known,
                    context,
                    models,
                    childDest,
                    activeStack,
                    helperCache);
                if (childOutcome != TraceOutcome.CompletedSync)
                {
                    return childOutcome;
                }
            }

            var deconDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
            if (deconOp.Syntax is AssignmentExpressionSyntax deconSyntax)
            {
                if (!models.TryGetValue(deconSyntax.SyntaxTree, out var deconModel))
                {
                    deconModel = deconOp.SemanticModel ?? GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, deconSyntax.SyntaxTree);
                    models[deconSyntax.SyntaxTree] = deconModel;
                }

                TraceDeconstructionMethods(
                    deconModel.GetDeconstructionInfo(deconSyntax),
                    deconOp,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    deconDest,
                    activeStack,
                    helperCache);
            }

            deconDest.Add(deconOp.Syntax);
            return TraceOutcome.CompletedSync;
        }

        foreach (var child in node.ChildOperations)
        {
            var childDest = setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes;
            var childOutcome = TraceSynchronousExecution(
                child,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters,
                setParamsState,
                rootInvocation,
                known,
                context,
                models,
                childDest,
                activeStack,
                helperCache);
            if (childOutcome != TraceOutcome.CompletedSync)
            {
                return childOutcome;
            }
        }

        (setParamsState is { AppliedParameters: true } ? setParamsState.FreshNodes : targetNodes).Add(node.Syntax);
        return TraceOutcome.CompletedSync;
    }

    private static void TraceDeconstructionMethods(
        DeconstructionInfo info,
        IOperation callSite,
        bool stopAtRootInvocation,
        bool stopAtAwait,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<SyntaxNode> targetNodes,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        if (info.Method is { } deconMethod && !deconMethod.IsStatic)
        {
            TraceInvokedHelperTargets(
                deconMethod,
                callSite,
                instance: null,
                isVirtualCall: deconMethod.IsVirtual || deconMethod.IsOverride || deconMethod.IsAbstract,
                stopAtRootInvocation,
                stopAtAwait,
                stopAtBaseSetParameters: false,
                setParamsState: null,
                rootInvocation,
                known,
                context,
                models,
                targetNodes,
                activeStack,
                helperCache);
        }

        if (!info.Nested.IsDefault)
        {
            foreach (var nested in info.Nested)
            {
                TraceDeconstructionMethods(
                    nested,
                    callSite,
                    stopAtRootInvocation,
                    stopAtAwait,
                    rootInvocation,
                    known,
                    context,
                    models,
                    targetNodes,
                    activeStack,
                    helperCache);
            }
        }
    }

    private static bool IsKnownSynchronouslyCompletedAwait(
        IOperation? awaitedOperation,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache,
        int depth)
    {
        if (depth > 4)
        {
            return false;
        }

        var unwrapped = UnwrapValueConversions(awaitedOperation);
        while (unwrapped is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: { } configuredReceiver } configureCall &&
               IsInlineConfigureAwaitArguments(configureCall.Arguments))
        {
            unwrapped = UnwrapValueConversions(configuredReceiver);
        }

        if (unwrapped is IPropertyReferenceOperation { Property: { IsStatic: true, Name: "CompletedTask" } prop } &&
            prop.ContainingType?.Name is "Task" or "ValueTask" &&
            prop.ContainingType.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks")
        {
            return true;
        }

        if (unwrapped is IInvocationOperation { TargetMethod: { IsStatic: true, Name: "FromResult" } fromResult } &&
            fromResult.ContainingType?.Name is "Task" or "ValueTask" &&
            fromResult.ContainingType.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks")
        {
            return true;
        }

        if (unwrapped is IDefaultValueOperation { Type: { Name: "ValueTask" } defVt } &&
            defVt.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks")
        {
            return true;
        }

        if (unwrapped is IObjectCreationOperation { Type: INamedTypeSymbol { Name: "ValueTask" } ctorVt } vtCreate &&
            ctorVt.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks")
        {
            if (vtCreate.Arguments.IsEmpty ||
                (ctorVt.IsGenericType &&
                 ctorVt.TypeArguments.Length == 1 &&
                 vtCreate.Arguments.Length == 1 &&
                 SymbolEqualityComparer.Default.Equals(vtCreate.Arguments[0].Parameter?.Type, ctorVt.TypeArguments[0])))
            {
                return true;
            }

            if (vtCreate.Arguments.Length == 1 &&
                vtCreate.Arguments[0].Parameter?.Type is INamedTypeSymbol { Name: "Task" } taskParamType &&
                taskParamType.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks" &&
                (!ctorVt.IsGenericType
                    ? !taskParamType.IsGenericType
                    : taskParamType.IsGenericType &&
                      taskParamType.TypeArguments.Length == 1 &&
                      ctorVt.TypeArguments.Length == 1 &&
                      SymbolEqualityComparer.Default.Equals(taskParamType.TypeArguments[0], ctorVt.TypeArguments[0])))
            {
                return IsKnownSynchronouslyCompletedAwait(
                    vtCreate.Arguments[0].Value,
                    rootInvocation,
                    known,
                    context,
                    models,
                    activeStack,
                    helperCache,
                    depth + 1);
            }
        }

        if (unwrapped is ILocalReferenceOperation { Local.IsRef: false } localTask &&
            TryGetSingleAssignedLocalExpression(localTask.Local, rootInvocation.SemanticModel, context.Compilation, out var localTaskInit, context.CancellationToken) &&
            localTaskInit is not null)
        {
            return IsKnownSynchronouslyCompletedAwait(
                localTaskInit,
                rootInvocation,
                known,
                context,
                models,
                activeStack,
                helperCache,
                depth + 1);
        }

        if (unwrapped is IConditionalOperation condTask)
        {
            if (condTask.Condition.ConstantValue is { HasValue: true, Value: bool constTaskCond })
            {
                return IsKnownSynchronouslyCompletedAwait(
                    constTaskCond ? condTask.WhenTrue : condTask.WhenFalse,
                    rootInvocation,
                    known,
                    context,
                    models,
                    activeStack,
                    helperCache,
                    depth + 1);
            }

            return condTask.WhenFalse is not null &&
                   IsKnownSynchronouslyCompletedAwait(condTask.WhenTrue, rootInvocation, known, context, models, activeStack, helperCache, depth + 1) &&
                   IsKnownSynchronouslyCompletedAwait(condTask.WhenFalse, rootInvocation, known, context, models, activeStack, helperCache, depth + 1);
        }

        if (unwrapped is ISwitchExpressionOperation switchTask && !switchTask.Arms.IsEmpty)
        {
            var anyReachableArm = false;
            foreach (var arm in switchTask.Arms)
            {
                if (arm.Guard?.ConstantValue is { HasValue: true, Value: false })
                {
                    continue;
                }

                anyReachableArm = true;
                if (!IsKnownSynchronouslyCompletedAwait(arm.Value, rootInvocation, known, context, models, activeStack, helperCache, depth + 1))
                {
                    return false;
                }
            }

            return anyReachableArm;
        }

        if (unwrapped is IInvocationOperation { IsVirtual: false, TargetMethod: { Name: "OnParametersSetAsync" } baseOnParamMethod } &&
            baseOnParamMethod.ContainingType?.Name == "ComponentBase")
        {
            return true;
        }

        if (unwrapped is IInvocationOperation helperCall &&
            TryResolveSingleConcreteSourceMethod(helperCall.TargetMethod, helperCall.Instance?.Type, helperCall.IsVirtual, known, out var concreteMethod) &&
            concreteMethod is not null)
        {
            return DoesTaskCallableCompleteSynchronously(
                concreteMethod,
                helperCall,
                rootInvocation,
                known,
                context,
                models,
                activeStack,
                helperCache,
                depth);
        }

        return false;
    }

    private static bool TryResolveSingleConcreteSourceMethod(
        IMethodSymbol targetMethod,
        ITypeSymbol? receiverType,
        bool isVirtualCall,
        KnownSymbols known,
        out IMethodSymbol? concreteDefinition)
    {
        concreteDefinition = null;
        var def = targetMethod.OriginalDefinition;
        if (def.MethodKind == MethodKind.LocalFunction)
        {
            concreteDefinition = def;
            return true;
        }

        if (def.IsAbstract || def.IsImplicitlyDeclared || BodyReferences(def).IsEmpty)
        {
            return false;
        }

        if (isVirtualCall && !def.IsStatic && (def.IsVirtual || def.IsOverride))
        {
            if (receiverType is not INamedTypeSymbol namedReceiver)
            {
                return false;
            }

            if (!namedReceiver.IsSealed && known.GetOverridingMethods(def, namedReceiver).Count > 0)
            {
                return false;
            }
        }

        concreteDefinition = def;
        return true;
    }

    private static bool DoesTaskCallableCompleteSynchronously(
        IMethodSymbol methodDef,
        IOperation? callSiteForLocalFunc,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache,
        int depth)
    {
        if (depth > 4)
        {
            return false;
        }

        if (methodDef.MethodKind == MethodKind.LocalFunction)
        {
            if (callSiteForLocalFunc is null)
            {
                return false;
            }

            var lfKey = (methodDef, false, true, false);
            TraceOutcome lfOutcome;
            var lf = FindEnclosingLocalFunctionOperation(callSiteForLocalFunc, methodDef);
            if (lf?.Body is null)
            {
                return false;
            }

            if (helperCache.TryGetValue(lfKey, out var cachedLf) ||
                helperCache.TryGetValue((methodDef, true, true, false), out cachedLf))
            {
                lfOutcome = cachedLf.Outcome;
            }
            else
            {
                if (!activeStack.Add(methodDef))
                {
                    return false;
                }

                var throwaway = new HashSet<SyntaxNode>();
                try
                {
                    lfOutcome = TraceSynchronousExecution(
                        lf.Body,
                        stopAtRootInvocation: false,
                        stopAtAwait: true,
                        stopAtBaseSetParameters: false,
                        setParamsState: null,
                        rootInvocation,
                        known,
                        context,
                        models,
                        throwaway,
                        activeStack,
                        helperCache);
                }
                finally
                {
                    activeStack.Remove(methodDef);
                }
            }

            if (lfOutcome != TraceOutcome.CompletedSync)
            {
                return false;
            }

            if (methodDef.IsAsync)
            {
                return true;
            }

            var lfReturns = new List<IOperation>();
            CollectBodyReturnValues(lf.Body, lfReturns);
            if (lfReturns.Count == 0)
            {
                return false;
            }

            foreach (var ret in lfReturns)
            {
                if (!IsKnownSynchronouslyCompletedAwait(ret, rootInvocation, known, context, models, activeStack, helperCache, depth + 1))
                {
                    return false;
                }
            }

            return true;
        }

        var bodyOutcome = TraceIsolatedMethodOutcome(methodDef, rootInvocation, known, context, models, activeStack, helperCache);
        if (bodyOutcome != TraceOutcome.CompletedSync)
        {
            return false;
        }

        if (methodDef.IsAsync)
        {
            return true;
        }

        var returnExprs = new List<IOperation>();
        foreach (var syntaxRef in BodyReferences(methodDef))
        {
            var syntax = syntaxRef.GetSyntax(context.CancellationToken);
            if (!models.TryGetValue(syntaxRef.SyntaxTree, out var model))
            {
                model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
                models[syntaxRef.SyntaxTree] = model;
            }

            foreach (var bodyOp in GetOperationsForSyntax(syntax, model, context.CancellationToken))
            {
                CollectBodyReturnValues(bodyOp, returnExprs);
            }
        }

        if (returnExprs.Count == 0)
        {
            return false;
        }

        foreach (var ret in returnExprs)
        {
            if (!IsKnownSynchronouslyCompletedAwait(ret, rootInvocation, known, context, models, activeStack, helperCache, depth + 1))
            {
                return false;
            }
        }

        return true;
    }

    private static TraceOutcome TraceIsolatedMethodOutcome(
        IMethodSymbol methodDef,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        if (helperCache.TryGetValue((methodDef, false, true, false), out var cached) ||
            helperCache.TryGetValue((methodDef, true, true, false), out cached))
        {
            return cached.Outcome;
        }

        if (!activeStack.Add(methodDef))
        {
            return TraceOutcome.YieldedAsync;
        }

        var throwawayNodes = new HashSet<SyntaxNode>();
        var worstOutcome = TraceOutcome.CompletedSync;
        try
        {
            foreach (var syntaxRef in BodyReferences(methodDef))
            {
                var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                if (!models.TryGetValue(syntaxRef.SyntaxTree, out var model))
                {
                    model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
                    models[syntaxRef.SyntaxTree] = model;
                }

                foreach (var bodyOp in GetOperationsForSyntax(syntax, model, context.CancellationToken))
                {
                    var outcome = TraceSynchronousExecution(
                        bodyOp,
                        stopAtRootInvocation: false,
                        stopAtAwait: true,
                        stopAtBaseSetParameters: false,
                        setParamsState: null,
                        rootInvocation,
                        known,
                        context,
                        models,
                        throwawayNodes,
                        activeStack,
                        helperCache);
                    if (outcome > worstOutcome)
                    {
                        worstOutcome = outcome;
                    }
                }
            }
        }
        finally
        {
            activeStack.Remove(methodDef);
        }

        return worstOutcome;
    }

    private static bool IsKnownSynchronouslyCompletedAsyncEnumerable(
        IOperation? collectionOperation,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache,
        int depth)
    {
        if (depth > 4)
        {
            return false;
        }

        var unwrapped = UnwrapValueConversions(collectionOperation);
        while (unwrapped is IInvocationOperation extCall &&
               extCall.TargetMethod.ContainingType?.Name == "TaskAsyncEnumerableExtensions" &&
               !extCall.Arguments.IsEmpty &&
               ((extCall.TargetMethod.Name == "WithCancellation" && extCall.Arguments.Length == 2) ||
                (extCall.TargetMethod.Name == "ConfigureAwait" && extCall.Arguments.Length == 2 && extCall.Arguments[1].Value.ConstantValue is { HasValue: true, Value: bool })))
        {
            unwrapped = UnwrapValueConversions(extCall.Arguments[0].Value);
        }

        if (unwrapped is ILocalReferenceOperation localRef &&
            !localRef.Local.IsRef &&
            TryGetSingleAssignedLocalExpression(localRef.Local, rootInvocation.SemanticModel, context.Compilation, out var localRhs, context.CancellationToken) &&
            localRhs is not null)
        {
            return IsKnownSynchronouslyCompletedAsyncEnumerable(localRhs, rootInvocation, known, context, models, activeStack, helperCache, depth + 1);
        }

        IMethodSymbol? targetMethod = null;
        ITypeSymbol? receiverType = null;
        var isVirtual = false;
        if (unwrapped is IInvocationOperation call)
        {
            targetMethod = call.TargetMethod;
            receiverType = call.Instance?.Type;
            isVirtual = call.IsVirtual;
        }
        else if (unwrapped is IPropertyReferenceOperation { Property: { IsIndexer: false, GetMethod: { } getter } } propRef && propRef.Arguments.IsEmpty)
        {
            targetMethod = getter;
            receiverType = propRef.Instance?.Type;
            isVirtual = propRef.Instance?.Syntax is not BaseExpressionSyntax;
        }

        if (targetMethod is null ||
            !TryResolveSingleConcreteSourceMethod(targetMethod, receiverType, isVirtual, known, out var concreteDef) ||
            concreteDef is null)
        {
            return false;
        }

        if (concreteDef.MethodKind == MethodKind.LocalFunction)
        {
            var lf = FindEnclosingLocalFunctionOperation(unwrapped!, concreteDef);
            if (lf?.Body is null || !activeStack.Add(concreteDef))
            {
                return false;
            }

            TraceOutcome lfOutcome;
            try
            {
                lfOutcome = TraceSynchronousExecution(
                    lf.Body,
                    stopAtRootInvocation: false,
                    stopAtAwait: true,
                    stopAtBaseSetParameters: false,
                    setParamsState: null,
                    rootInvocation,
                    known,
                    context,
                    models,
                    new HashSet<SyntaxNode>(),
                    activeStack,
                    helperCache);
            }
            finally
            {
                activeStack.Remove(concreteDef);
            }

            if (lfOutcome != TraceOutcome.CompletedSync)
            {
                return false;
            }

            if (concreteDef.IsAsync)
            {
                return true;
            }

            var lfRets = new List<IOperation>();
            CollectBodyReturnValues(lf.Body, lfRets);
            if (lfRets.Count == 0)
            {
                return false;
            }

            foreach (var ret in lfRets)
            {
                if (!IsKnownSynchronouslyCompletedAsyncEnumerable(ret, rootInvocation, known, context, models, activeStack, helperCache, depth + 1))
                {
                    return false;
                }
            }

            return true;
        }

        var outcome = TraceIsolatedMethodOutcome(concreteDef, rootInvocation, known, context, models, activeStack, helperCache);
        if (outcome != TraceOutcome.CompletedSync)
        {
            return false;
        }

        if (concreteDef.IsAsync)
        {
            return true;
        }

        var returnExprs = new List<IOperation>();
        foreach (var syntaxRef in BodyReferences(concreteDef))
        {
            var syntax = syntaxRef.GetSyntax(context.CancellationToken);
            if (!models.TryGetValue(syntaxRef.SyntaxTree, out var model))
            {
                model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
                models[syntaxRef.SyntaxTree] = model;
            }

            foreach (var bodyOp in GetOperationsForSyntax(syntax, model, context.CancellationToken))
            {
                CollectBodyReturnValues(bodyOp, returnExprs);
            }
        }

        if (returnExprs.Count == 0)
        {
            return false;
        }

        foreach (var ret in returnExprs)
        {
            if (!IsKnownSynchronouslyCompletedAsyncEnumerable(ret, rootInvocation, known, context, models, activeStack, helperCache, depth + 1))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsKnownSynchronouslyDisposedResources(
        IOperation? resourcesOperation,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        if (resourcesOperation is null)
        {
            return true;
        }

        if (resourcesOperation is IVariableDeclarationGroupOperation declGroup)
        {
            foreach (var decl in declGroup.Declarations)
            {
                foreach (var declarator in decl.Declarators)
                {
                    if (!IsKnownSynchronouslyDisposedSingle(declarator.Initializer?.Value, declarator.Symbol.Type, rootInvocation, known, context, models, activeStack, helperCache))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        if (resourcesOperation is IVariableDeclarationOperation varDecl)
        {
            foreach (var declarator in varDecl.Declarators)
            {
                if (!IsKnownSynchronouslyDisposedSingle(declarator.Initializer?.Value, declarator.Symbol.Type, rootInvocation, known, context, models, activeStack, helperCache))
                {
                    return false;
                }
            }

            return true;
        }

        return IsKnownSynchronouslyDisposedSingle(resourcesOperation, resourcesOperation.Type, rootInvocation, known, context, models, activeStack, helperCache);
    }

    private static bool IsDirectlyAwaitedInvocation(IInvocationOperation call)
    {
        IOperation current = call;
        while (current.Parent is not null)
        {
            var parent = current.Parent;
            if (parent is IParenthesizedOperation or IConversionOperation)
            {
                current = parent;
                continue;
            }

            if (parent is IInvocationOperation { TargetMethod.Name: "ConfigureAwait" } configCall &&
                configCall.Instance == current &&
                IsInlineConfigureAwaitArguments(configCall.Arguments))
            {
                current = configCall;
                continue;
            }

            return parent is IAwaitOperation;
        }

        return false;
    }

    private static bool IsKnownSynchronouslyDisposedSingle(
        IOperation? valueOperation,
        ITypeSymbol? declaredType,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        HashSet<IMethodSymbol> activeStack,
        Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)> helperCache)
    {
        var unwrapped = UnwrapValueConversions(valueOperation);
        while (unwrapped is IInvocationOperation extCall &&
               extCall.TargetMethod.Name == "ConfigureAwait" &&
               extCall.TargetMethod.ContainingType?.Name == "TaskAsyncEnumerableExtensions" &&
               extCall.Arguments.Length == 2 &&
               extCall.Arguments[1].Value.ConstantValue is { HasValue: true, Value: bool })
        {
            unwrapped = UnwrapValueConversions(extCall.Arguments[0].Value);
        }

        if (unwrapped is ILocalReferenceOperation localRes &&
            !localRes.Local.IsRef &&
            TryGetSingleAssignedLocalExpression(localRes.Local, rootInvocation.SemanticModel, context.Compilation, out var localResInit, context.CancellationToken) &&
            localResInit is not null)
        {
            unwrapped = UnwrapValueConversions(localResInit);
        }

        INamedTypeSymbol? concreteType = null;
        var exactTypeKnown = false;
        if (unwrapped is IObjectCreationOperation { Type: INamedTypeSymbol createdType })
        {
            concreteType = createdType;
            exactTypeKnown = true;
        }
        else if ((unwrapped?.Type ?? declaredType) is INamedTypeSymbol named &&
                 !named.IsAbstract &&
                 named.TypeKind is TypeKind.Class or TypeKind.Struct)
        {
            concreteType = named;
            exactTypeKnown = named.IsSealed || named.IsValueType || known.GetStrictlyDerivedTypes(named).Count == 0;
        }

        if (!exactTypeKnown || concreteType is null || BodyReferences(concreteType).IsEmpty)
        {
            return false;
        }

        IMethodSymbol? disposeMethod = null;
        var iAsyncDisposable = context.Compilation.GetTypeByMetadataName("System.IAsyncDisposable");
        if (iAsyncDisposable is not null)
        {
            foreach (var member in iAsyncDisposable.GetMembers("DisposeAsync"))
            {
                if (member is IMethodSymbol { Parameters.IsEmpty: true } ifaceMethod &&
                    concreteType.FindImplementationForInterfaceMember(ifaceMethod) is IMethodSymbol impl)
                {
                    disposeMethod = impl;
                    break;
                }
            }
        }

        if (disposeMethod is null)
        {
            for (var current = concreteType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            {
                foreach (var member in current.GetMembers("DisposeAsync"))
                {
                    if (member is IMethodSymbol { IsStatic: false, Parameters.IsEmpty: true } candidate)
                    {
                        disposeMethod = candidate;
                        break;
                    }
                }

                if (disposeMethod is not null)
                {
                    break;
                }
            }
        }

        if (disposeMethod is null || disposeMethod.IsAbstract || BodyReferences(disposeMethod).IsEmpty)
        {
            return false;
        }

        return DoesTaskCallableCompleteSynchronously(
            disposeMethod.OriginalDefinition,
            callSiteForLocalFunc: null,
            rootInvocation,
            known,
            context,
            models,
            activeStack,
            helperCache,
            depth: 0);
    }

    private static bool IsInlineConfigureAwaitArguments(ImmutableArray<IArgumentOperation> arguments)
    {
        if (arguments.Length == 0)
        {
            return true;
        }

        if (arguments.Length != 1 || !arguments[0].Value.ConstantValue.HasValue)
        {
            return false;
        }

        var val = arguments[0].Value.ConstantValue.Value;
        if (val is bool)
        {
            return true;
        }

        // ConfigureAwaitOptions.ForceYielding == 4; any flag combination without ForceYielding runs inline when completed.
        if (val is int optionsFlags)
        {
            return (optionsFlags & 4) == 0;
        }

        return false;
    }

    private static bool IsLocalAssignedInStaleRegion(
        ILocalSymbol local,
        IOperation referenceSite,
        IInvocationOperation rootInvocation,
        Compilation compilation,
        LifecycleContext lifecycle,
        CancellationToken cancellationToken)
    {
        if (local.IsRef || BodyReferences(local).IsEmpty || lifecycle.StaleParameterSyntaxNodes.Count == 0)
        {
            return false;
        }

        var declSyntax = BodyReferences(local)[0].GetSyntax(cancellationToken);
        if (IsDescendantOf(referenceSite, rootInvocation) &&
            lifecycle.HasGuaranteedSetParamsLocalOverwrite(local))
        {
            return lifecycle.HasSurvivingStaleLocalWriteAtHook(local);
        }

        if (!IsDescendantOf(referenceSite, rootInvocation) &&
            lifecycle.IsTrackedLocalLeafWrite(rootInvocation.SemanticModel?.GetOperation(declSyntax, cancellationToken)))
        {
            return lifecycle.HasSurvivingStaleLocalWriteAtHook(local) || lifecycle.WasLocalObservedStaleMidBody(local);
        }

        if (lifecycle.StaleParameterSyntaxNodes.Contains(declSyntax))
        {
            return true;
        }

        var model = GetSemanticModelForTree(compilation, rootInvocation.SemanticModel, declSyntax.SyntaxTree);
        SyntaxNode rootSyntax = declSyntax;
        while (rootSyntax.Parent is not null &&
               rootSyntax is not (AccessorDeclarationSyntax or BaseMethodDeclarationSyntax) &&
               rootSyntax.Parent.GetType().Name is not ("ClassDeclarationSyntax" or "StructDeclarationSyntax" or "RecordDeclarationSyntax" or "CompilationUnitSyntax" or "NamespaceDeclarationSyntax" or "FileScopedNamespaceDeclarationSyntax"))
        {
            rootSyntax = rootSyntax.Parent;
        }

        foreach (var op in GetOperationsForSyntax(rootSyntax, model, cancellationToken))
        {
            if (HasStaleWriteToLocal(op, local, lifecycle))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasStaleWriteToLocal(IOperation node, ILocalSymbol target, LifecycleContext lifecycle)
    {
        if (node is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return false;
        }

        if (node is IVariableDeclaratorOperation declarator &&
            SymbolEqualityComparer.Default.Equals(declarator.Symbol, target) &&
            declarator.Initializer?.Value is not null &&
            lifecycle.IsStaleParameterOperation(declarator))
        {
            return true;
        }

        if (node is IAssignmentOperation assignment and not IDeconstructionAssignmentOperation &&
            UnwrapParentheses(assignment.Target) is ILocalReferenceOperation localTarget &&
            SymbolEqualityComparer.Default.Equals(localTarget.Local, target) &&
            lifecycle.IsStaleParameterOperation(assignment))
        {
            return true;
        }

        foreach (var child in node.ChildOperations)
        {
            if (HasStaleWriteToLocal(child, target, lifecycle))
            {
                return true;
            }
        }

        return false;
    }

    private static IMethodSymbol? GetOwningMethodSymbol(ISymbol? symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingSymbol)
        {
            if (current is IMethodSymbol m && m.MethodKind is not (MethodKind.AnonymousFunction or MethodKind.LocalFunction))
            {
                return m.OriginalDefinition;
            }
        }

        return null;
    }

    private static bool SameEnclosingMember(ILocalSymbol local, IInvocationOperation rootInvocation)
    {
        var localOwner = GetOwningMethodSymbol(local);
        var rootOwner = rootInvocation.SemanticModel is { } model
            ? GetOwningMethodSymbol(model.GetEnclosingSymbol(rootInvocation.Syntax.SpanStart))
            : null;
        return localOwner is not null && rootOwner is not null && SymbolEqualityComparer.Default.Equals(localOwner, rootOwner);
    }

    private static void TryAnalyzeLocalInitializerAndAssignments(
        ILocalSymbol local,
        IOperation referenceSite,
        Location reportLocation,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        List<CapturePath> dependencyPaths,
        HashSet<CapturePath> reportedPaths,
        HashSet<IMethodSymbol> visitedMethods,
        HashSet<ILocalSymbol> visitedLocals,
        HashSet<ISymbol> visitedMembers,
        OperationAnalysisContext context,
        bool staleComponentParameters)
    {
        if (!visitedLocals.Add(local))
        {
            return;
        }

        IOperation? outermostRoot = null;
        for (var current = referenceSite.Parent; current is not null; current = current.Parent)
        {
            outermostRoot = current;
        }

        if (outermostRoot is null)
        {
            return;
        }

        var localOwner = GetOwningMethodSymbol(local);
        var isReferenceAtHook = IsDescendantOf(referenceSite, rootInvocation) && !staleComponentParameters;
        var assignedExpressions = new List<AssignedValueEntry>();
        CollectLocalAssignedValues(outermostRoot, outermostRoot, local, localOwner, isReferenceAtHook, outerSubstitutions, rootInvocation, lifecycle, known, context, assignedExpressions);
        foreach (var entry in assignedExpressions)
        {
            var effectiveDeps = ResolveAllowedDependencies(entry, dependencyPaths);
            WalkOperation(
                entry.Expression,
                entry.ScopeMethod,
                reportLocation,
                entry.ParameterSubstitutions,
                rootInvocation,
                lifecycle,
                known,
                effectiveDeps,
                reportedPaths,
                visitedMethods,
                visitedLocals,
                visitedMembers,
                context,
                staleComponentParameters || entry.StaleComponentParameters);
        }
    }

    private readonly struct AssignedValueEntry
    {
        public AssignedValueEntry(
            IOperation expression,
            IMethodSymbol? scopeMethod,
            Location? derivedReportLocation,
            ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions,
            bool reEvaluatesOnRebuild,
            IPropertySymbol? setterProperty = null,
            bool staleComponentParameters = false)
        {
            Expression = expression;
            ScopeMethod = scopeMethod;
            DerivedReportLocation = derivedReportLocation;
            ParameterSubstitutions = parameterSubstitutions;
            ReEvaluatesOnRebuild = reEvaluatesOnRebuild;
            SetterProperty = setterProperty;
            StaleComponentParameters = staleComponentParameters;
        }

        public IOperation Expression { get; }

        public IMethodSymbol? ScopeMethod { get; }

        public Location? DerivedReportLocation { get; }

        public ImmutableDictionary<IParameterSymbol, IOperation>? ParameterSubstitutions { get; }

        public bool ReEvaluatesOnRebuild { get; }

        public IPropertySymbol? SetterProperty { get; }

        public bool StaleComponentParameters { get; }

        /// <summary>Listing its captures in <c>dependencies</c> does not rebuild this value: it is stale, or not re-evaluated.</summary>
        public bool BypassesDependencies => StaleComponentParameters || !ReEvaluatesOnRebuild;
    }

    private static List<CapturePath> ResolveAllowedDependencies(AssignedValueEntry entry, List<CapturePath> hookDependencies)
    {
        if (entry.ReEvaluatesOnRebuild)
        {
            return hookDependencies;
        }

        if (entry.SetterProperty is { } setterProp && hookDependencies.Count > 0)
        {
            List<CapturePath>? filtered = null;
            foreach (var dep in hookDependencies)
            {
                if (!dep.Symbols.IsEmpty && AreEquivalentMemberSymbols(dep.Symbols[0], setterProp))
                {
                    (filtered ??= []).Add(dep);
                }
            }

            return filtered ?? EmptyDependencies;
        }

        return EmptyDependencies;
    }

    private static void CollectLocalAssignedValues(
        IOperation node,
        IOperation methodRootOp,
        ILocalSymbol target,
        IMethodSymbol? enclosingMethod,
        bool isReferenceAtHook,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results)
    {
        var sameRootAsHook = SameOutermostOperationRoot(methodRootOp, rootInvocation);
        var filterToLiveHookWrites = isReferenceAtHook &&
                                     sameRootAsHook &&
                                     known.IsComponentSetParametersMethod(enclosingMethod) &&
                                     lifecycle.HasGuaranteedSetParamsLocalOverwrite(target);
        HashSet<SyntaxNode>? localSyncNodes = null;
        bool LocalWriteRebuilds(IOperation writeOp)
        {
            if (sameRootAsHook)
            {
                return lifecycle.ReEvaluatesOnRebuild(writeOp);
            }

            if (lifecycle.ReEvaluatesOnRebuild(writeOp))
            {
                return true;
            }

            if (localSyncNodes is null)
            {
                localSyncNodes = [];
                var models = new Dictionary<SyntaxTree, SemanticModel>();
                if (rootInvocation.SemanticModel is { } rm)
                {
                    models[rm.SyntaxTree] = rm;
                }

                TraceSynchronousExecution(
                    methodRootOp,
                    stopAtRootInvocation: false,
                    stopAtAwait: true,
                    stopAtBaseSetParameters: false,
                    setParamsState: null,
                    rootInvocation,
                    known,
                    context,
                    models,
                    localSyncNodes,
                    new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default),
                    new Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)>(HelperTraceKeyComparer.Instance));
            }

            return localSyncNodes.Contains(writeOp.Syntax);
        }

        CollectLocalAssignedValuesCore(
            node,
            methodRootOp,
            target,
            isReferenceAtHook,
            filterToLiveHookWrites,
            LocalWriteRebuilds,
            outerSubstitutions,
            rootInvocation,
            lifecycle,
            known,
            context,
            results);
    }

    private static void CollectLocalAssignedValuesCore(
        IOperation node,
        IOperation methodRootOp,
        ILocalSymbol target,
        bool isReferenceAtHook,
        bool filterToLiveHookWrites,
        Func<IOperation, bool> localWriteRebuilds,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results)
    {
        if (node is IVariableDeclaratorOperation declarator &&
            !declarator.Symbol.IsRef &&
            SymbolEqualityComparer.Default.Equals(declarator.Symbol, target) &&
            declarator.Initializer?.Value is { } initValue &&
            !IsPreHookUseReactiveVarWrite(declarator, initValue, rootInvocation, lifecycle, known, context))
        {
            if (!filterToLiveHookWrites || lifecycle.IsLiveSetParamsLocalOuterWrite(target, declarator))
            {
                results.Add(new AssignedValueEntry(
                    initValue,
                    scopeMethod: null,
                    derivedReportLocation: null,
                    outerSubstitutions,
                    reEvaluatesOnRebuild: localWriteRebuilds(declarator),
                    staleComponentParameters: lifecycle.IsLocalLeafWriteStale(target, declarator, isReferenceAtHook)));
            }
        }
        else if (node is IAssignmentOperation assignment and not IDeconstructionAssignmentOperation and not ISimpleAssignmentOperation { IsRef: true })
        {
            var resolvedTargets = new List<IOperation>();
            ResolveEffectiveWriteTargets(
                assignment.Target,
                methodRootOp,
                rootInvocation,
                known,
                context,
                resolvedTargets,
                new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
            foreach (var effTarget in resolvedTargets)
            {
                if (effTarget is ILocalReferenceOperation localTarget &&
                    SymbolEqualityComparer.Default.Equals(localTarget.Local, target) &&
                    !(assignment is ISimpleAssignmentOperation && IsPreHookUseReactiveVarWrite(assignment, assignment.Value, rootInvocation, lifecycle, known, context)))
                {
                    if (!filterToLiveHookWrites || lifecycle.IsLiveSetParamsLocalOuterWrite(target, assignment))
                    {
                        results.Add(new AssignedValueEntry(
                            assignment.Value,
                            scopeMethod: null,
                            derivedReportLocation: null,
                            outerSubstitutions,
                            reEvaluatesOnRebuild: localWriteRebuilds(assignment),
                            staleComponentParameters: lifecycle.IsLocalLeafWriteStale(target, assignment, isReferenceAtHook)));
                    }
                }
            }
        }
        else if (node is IDeconstructionAssignmentOperation deconstruction)
        {
            if (!filterToLiveHookWrites || lifecycle.IsLiveSetParamsLocalOuterWrite(target, deconstruction))
            {
                CollectDeconstructionWrites(
                    deconstruction,
                    methodRootOp,
                    reEvaluatesOnRebuild: localWriteRebuilds(deconstruction),
                    setterProperty: null,
                    staleComponentParameters: lifecycle.IsLocalLeafWriteStale(target, deconstruction, isReferenceAtHook),
                    allowPreHookReactiveVarExemption: lifecycle.IsPreHookOperation(deconstruction) && !IsDescendantOf(deconstruction, rootInvocation),
                    isMemberWrite: false,
                    outerSubstitutions,
                    targetMatcher: effTarget => effTarget is ILocalReferenceOperation localLeaf && SymbolEqualityComparer.Default.Equals(localLeaf.Local, target),
                    derivedLocationSelector: null,
                    rootInvocation,
                    lifecycle,
                    known,
                    context,
                    results);
            }
        }
        else if (node is IInvocationOperation call)
        {
            foreach (var arg in call.Arguments)
            {
                if (arg.Parameter is { RefKind: RefKind.Out or RefKind.Ref } outParam)
                {
                    var resolvedTargets = new List<IOperation>();
                    ResolveEffectiveWriteTargets(
                        arg.Value,
                        methodRootOp,
                        rootInvocation,
                        known,
                        context,
                        resolvedTargets,
                        new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                        new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
                    foreach (var effTarget in resolvedTargets)
                    {
                        if (effTarget is ILocalReferenceOperation outLocal &&
                            SymbolEqualityComparer.Default.Equals(outLocal.Local, target))
                        {
                            if (!filterToLiveHookWrites || lifecycle.IsLiveSetParamsLocalOuterWrite(target, call))
                            {
                                CollectOutParameterAssignedValues(
                                    call,
                                    outParam,
                                    derivedReportLocation: null,
                                    reEvaluatesOnRebuild: localWriteRebuilds(call),
                                    setterProperty: null,
                                    staleComponentParameters: isReferenceAtHook ? false : lifecycle.IsStaleParameterOperation(call),
                                    isMemberWrite: false,
                                    outerSubstitutions,
                                    rootInvocation,
                                    lifecycle,
                                    known,
                                    context,
                                    results,
                                    callEnteredStale: lifecycle.WasCallEnteredWithStaleParameters(call),
                                    liveSetParamsFilterMember: null,
                                    staleCheckMember: null,
                                    liveSetParamsFilterLocal: filterToLiveHookWrites ? target : null,
                                    staleCheckLocal: isReferenceAtHook ? target : null);
                            }
                        }
                    }
                }
            }
        }

        foreach (var child in node.ChildOperations)
        {
            CollectLocalAssignedValuesCore(child, methodRootOp, target, isReferenceAtHook, filterToLiveHookWrites, localWriteRebuilds, outerSubstitutions, rootInvocation, lifecycle, known, context, results);
        }
    }

    private static bool IsOperationInsideSetParametersOverrideOutsideHook(
        IOperation? operation,
        IInvocationOperation rootInvocation,
        KnownSymbols known)
    {
        if (operation is null || IsDescendantOf(operation, rootInvocation))
        {
            return false;
        }

        var model = operation.SemanticModel;
        if (model is null)
        {
            return false;
        }

        var enclosing = GetOwningMethodSymbol(model.GetEnclosingSymbol(operation.Syntax.SpanStart));
        return known.IsComponentSetParametersMethod(enclosing);
    }

    private static void TryAnalyzeMemberInitializerAndAssignments(
        ISymbol member,
        INamedTypeSymbol? receiverType,
        Location reportLocation,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        List<CapturePath> dependencyPaths,
        HashSet<CapturePath> reportedPaths,
        HashSet<IMethodSymbol> visitedMethods,
        HashSet<ILocalSymbol> visitedLocals,
        HashSet<ISymbol> visitedMembers,
        OperationAnalysisContext context,
        bool staleComponentParameters,
        IOperation? referenceSite = null,
        bool readThroughCall = false)
    {
        if (!visitedMembers.Add(member) || member.ContainingType is not { } declaringType)
        {
            return;
        }

        var rootModel = rootInvocation.SemanticModel;
        var baseReceiverDef = (receiverType ?? declaringType).OriginalDefinition;
        var isReferenceMidSetParams = staleComponentParameters ||
                                      IsOperationInsideSetParametersOverrideOutsideHook(referenceSite, rootInvocation, known);
        var assignedExpressions = new List<AssignedValueEntry>();

        foreach (var syntaxRef in BodyReferences(member))
        {
            var syntax = syntaxRef.GetSyntax(context.CancellationToken);
            var targetModel = GetSemanticModelForTree(context.Compilation, rootModel, syntaxRef.SyntaxTree);
            CollectMemberInitializerValuesFromSyntax(syntax, targetModel, derivedReportLocation: null, assignedExpressions, context.CancellationToken);
        }

        var hierarchyAndSelfTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        for (var currentType = receiverType ?? declaringType;
             currentType is not null && currentType.SpecialType != SpecialType.System_Object && !known.IsHookHost(currentType);
             currentType = currentType.BaseType)
        {
            hierarchyAndSelfTypes.Add(currentType.OriginalDefinition);
        }

        hierarchyAndSelfTypes.Add(declaringType.OriginalDefinition);

        var derivedTypes = known.GetStrictlyDerivedTypes(baseReceiverDef);
        var allCandidateTypes = new List<(INamedTypeSymbol Type, bool IsStrictlyDerived)>();
        foreach (var t in hierarchyAndSelfTypes)
        {
            allCandidateTypes.Add((t, false));
        }

        foreach (var d in derivedTypes)
        {
            if (!hierarchyAndSelfTypes.Contains(d))
            {
                allCandidateTypes.Add((d, true));
            }
        }

        foreach (var entry in allCandidateTypes)
        {
            var candidateType = entry.Type;
            var isStrictlyDerived = entry.IsStrictlyDerived;

            foreach (var typeMember in candidateType.GetMembers())
            {
                if (isStrictlyDerived &&
                    typeMember is IPropertySymbol or IEventSymbol &&
                    AreEquivalentMemberSymbols(typeMember, member))
                {
                    var memberLoc = typeMember.Locations.FirstOrDefault(static l => l.IsInSource);
                    foreach (var syntaxRef in BodyReferences(typeMember))
                    {
                        var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                        var targetModel = GetSemanticModelForTree(context.Compilation, rootModel, syntaxRef.SyntaxTree);
                        CollectMemberInitializerValuesFromSyntax(syntax, targetModel, memberLoc, assignedExpressions, context.CancellationToken);
                    }
                }

                if (typeMember is not IMethodSymbol method || method.IsImplicitlyDeclared)
                {
                    continue;
                }

                var methodDef = method.OriginalDefinition;
                var setterProp = methodDef is { MethodKind: MethodKind.PropertySet, AssociatedSymbol: IPropertySymbol sp } && !sp.IsStatic && !sp.IsIndexer
                    ? sp
                    : null;
                HashSet<SyntaxNode>? setterSyncNodes = null;
                if (setterProp is not null)
                {
                    setterSyncNodes = [];
                    var setterModels = new Dictionary<SyntaxTree, SemanticModel>();
                    if (rootModel is not null)
                    {
                        setterModels[rootModel.SyntaxTree] = rootModel;
                    }

                    TraceMethodBodies(
                        methodDef,
                        stopAtRootInvocation: false,
                        stopAtAwait: true,
                        stopAtBaseSetParameters: false,
                        rootInvocation,
                        known,
                        context,
                        setterModels,
                        setterSyncNodes,
                        new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default),
                        new Dictionary<(IMethodSymbol Method, bool StopAtRoot, bool StopAtAwait, bool StopAtBaseSetParams), (TraceOutcome Outcome, HashSet<SyntaxNode> Nodes)>(HelperTraceKeyComparer.Instance));
                }

                var inSetParamsOverride = known.IsComponentSetParametersMethod(methodDef);
                var filterToRenderLiveWrites = inSetParamsOverride &&
                                               !isReferenceMidSetParams &&
                                               lifecycle.HasGuaranteedSetParamsMemberOverwrite(member);
                foreach (var syntaxRef in BodyReferences(methodDef))
                {
                    var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                    var targetModel = lifecycle.GetSemanticModel(context.Compilation, syntaxRef.SyntaxTree);
                    foreach (var rootOp in GetOperationsForSyntax(syntax, targetModel, context.CancellationToken))
                    {
                        CollectMemberAssignedValuesInOperation(
                            rootOp,
                            rootOp,
                            member,
                            isStrictlyDerived,
                            isReferenceMidSetParams,
                            filterToRenderLiveWrites,
                            setterProp,
                            setterSyncNodes,
                            rootInvocation,
                            lifecycle,
                            known,
                            context,
                            assignedExpressions);
                    }
                }
            }
        }

        // A value `dependencies` cannot rebuild (stale, or not re-evaluated) only counts at a read nothing may have
        // overwritten it before. A read in a called method or accessor (a method result, a getter) may run after any
        // write in its caller, so what it reads is unknown.
        if (referenceSite is not null &&
            assignedExpressions.Any(static entry => entry.BypassesDependencies) &&
            (readThroughCall || MayBeOverwrittenBeforeRead(referenceSite.Syntax, member, assignedExpressions, rootInvocation, lifecycle, context)))
        {
            assignedExpressions.RemoveAll(static entry => entry.BypassesDependencies);
        }

        foreach (var entry in assignedExpressions)
        {
            var effectiveReportLocation = entry.DerivedReportLocation ?? reportLocation;
            var effectiveReportedPaths = entry.DerivedReportLocation is not null
                ? new HashSet<CapturePath>(reportedPaths)
                : reportedPaths;
            var effectiveDeps = ResolveAllowedDependencies(entry, dependencyPaths);
            WalkOperation(
                entry.Expression,
                entry.ScopeMethod,
                effectiveReportLocation,
                entry.ParameterSubstitutions,
                rootInvocation,
                lifecycle,
                known,
                effectiveDeps,
                effectiveReportedPaths,
                visitedMethods,
                visitedLocals,
                visitedMembers,
                context,
                staleComponentParameters || entry.StaleComponentParameters);
        }
    }

    private static void CollectMemberInitializerValuesFromSyntax(
        SyntaxNode syntax,
        SemanticModel model,
        Location? derivedReportLocation,
        List<AssignedValueEntry> results,
        CancellationToken cancellationToken)
    {
        var op = model.GetOperation(syntax, cancellationToken);
        if (op is ISymbolInitializerOperation initializer)
        {
            results.Add(new AssignedValueEntry(initializer.Value, scopeMethod: null, derivedReportLocation, parameterSubstitutions: null, reEvaluatesOnRebuild: false));
            return;
        }

        if (op is IVariableDeclaratorOperation { Initializer.Value: { } varInit })
        {
            results.Add(new AssignedValueEntry(varInit, scopeMethod: null, derivedReportLocation, parameterSubstitutions: null, reEvaluatesOnRebuild: false));
            return;
        }

        foreach (var child in syntax.ChildNodes())
        {
            CollectMemberInitializerValuesFromSyntax(child, model, derivedReportLocation, results, cancellationToken);
        }
    }

    private static void CollectMemberAssignedValuesInOperation(
        IOperation node,
        IOperation methodRootOp,
        ISymbol targetMember,
        bool isStrictlyDerived,
        bool isReferenceMidSetParams,
        bool filterToRenderLiveWrites,
        IPropertySymbol? setterProp,
        HashSet<SyntaxNode>? setterSyncNodes,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results)
    {
        if (node is IAssignmentOperation assignment and not IDeconstructionAssignmentOperation and not ISimpleAssignmentOperation { IsRef: true })
        {
            var resolvedTargets = new List<IOperation>();
            ResolveEffectiveWriteTargets(
                assignment.Target,
                methodRootOp,
                rootInvocation,
                known,
                context,
                resolvedTargets,
                new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
            foreach (var effTarget in resolvedTargets)
            {
                if (IsMatchingInstanceMemberTarget(effTarget, targetMember))
                {
                    if (filterToRenderLiveWrites && !lifecycle.IsLiveSetParamsMemberOuterWrite(targetMember, assignment))
                    {
                        continue;
                    }

                    var isExemptPreHook = assignment is ISimpleAssignmentOperation &&
                                          IsPreHookUseReactiveVarWrite(assignment, assignment.Value, rootInvocation, lifecycle, known, context, targetMember);
                    if (!isExemptPreHook)
                    {
                        var derivedLoc = isStrictlyDerived ? assignment.Target.Syntax.GetLocation() : null;
                        var canRebuild = lifecycle.ReEvaluatesMemberWriteOnRebuild(targetMember, assignment) && assignment is not ICoalesceAssignmentOperation;
                        var activeSetter = assignment is not ICoalesceAssignmentOperation && setterSyncNodes?.Contains(assignment.Syntax) == true
                            ? setterProp
                            : null;
                        var writeStale = lifecycle.IsMemberLeafWriteStale(targetMember, assignment, isReferenceMidSetParams);
                        results.Add(new AssignedValueEntry(assignment.Value, scopeMethod: null, derivedLoc, parameterSubstitutions: null, canRebuild, activeSetter, writeStale));
                    }
                }
            }
        }
        else if (node is IDeconstructionAssignmentOperation deconstruction)
        {
            if (!filterToRenderLiveWrites || lifecycle.IsLiveSetParamsMemberOuterWrite(targetMember, deconstruction))
            {
                var activeSetter = setterSyncNodes?.Contains(deconstruction.Syntax) == true ? setterProp : null;
                CollectDeconstructionWrites(
                    deconstruction,
                    methodRootOp,
                    reEvaluatesOnRebuild: lifecycle.ReEvaluatesMemberWriteOnRebuild(targetMember, deconstruction),
                    setterProperty: activeSetter,
                    staleComponentParameters: lifecycle.IsMemberLeafWriteStale(targetMember, deconstruction, isReferenceMidSetParams),
                    allowPreHookReactiveVarExemption: lifecycle.IsPreHookMemberWrite(targetMember, deconstruction) && !IsDescendantOf(deconstruction, rootInvocation),
                    isMemberWrite: true,
                    outerSubstitutions: null,
                    targetMatcher: effTarget => IsMatchingInstanceMemberTarget(effTarget, targetMember),
                    derivedLocationSelector: rawLeaf => isStrictlyDerived ? rawLeaf.Syntax.GetLocation() : null,
                    rootInvocation,
                    lifecycle,
                    known,
                    context,
                    results);
            }
        }
        else if (node is IEventAssignmentOperation { Adds: true } eventAssignment)
        {
            var evTarget = UnwrapParentheses(eventAssignment.EventReference);
            if (IsMatchingInstanceMemberTarget(evTarget, targetMember))
            {
                if (!filterToRenderLiveWrites || lifecycle.IsLiveSetParamsMemberOuterWrite(targetMember, eventAssignment))
                {
                    var derivedLoc = isStrictlyDerived ? evTarget!.Syntax.GetLocation() : null;
                    var canRebuild = lifecycle.ReEvaluatesMemberWriteOnRebuild(targetMember, eventAssignment);
                    var activeSetter = setterSyncNodes?.Contains(eventAssignment.Syntax) == true ? setterProp : null;
                    var writeStale = lifecycle.IsMemberLeafWriteStale(targetMember, eventAssignment, isReferenceMidSetParams);
                    results.Add(new AssignedValueEntry(eventAssignment.HandlerValue, scopeMethod: null, derivedLoc, parameterSubstitutions: null, reEvaluatesOnRebuild: canRebuild, activeSetter, writeStale));
                }
            }
        }
        else if (node is IInvocationOperation call)
        {
            foreach (var arg in call.Arguments)
            {
                if (arg.Parameter is { RefKind: RefKind.Out or RefKind.Ref } outParam)
                {
                    var resolvedTargets = new List<IOperation>();
                    ResolveEffectiveWriteTargets(
                        arg.Value,
                        methodRootOp,
                        rootInvocation,
                        known,
                        context,
                        resolvedTargets,
                        new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                        new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
                    foreach (var effTarget in resolvedTargets)
                    {
                        if (IsMatchingInstanceMemberTarget(effTarget, targetMember))
                        {
                            if (filterToRenderLiveWrites && !lifecycle.IsLiveSetParamsMemberOuterWrite(targetMember, call))
                            {
                                continue;
                            }

                            var derivedLoc = isStrictlyDerived ? arg.Value.Syntax.GetLocation() : null;
                            var activeSetter = setterSyncNodes?.Contains(call.Syntax) == true ? setterProp : null;
                            var canonicalTarget = CanonicalizeMemberSymbol(targetMember);
                            CollectOutParameterAssignedValues(
                                call,
                                outParam,
                                derivedLoc,
                                reEvaluatesOnRebuild: lifecycle.ReEvaluatesMemberWriteOnRebuild(targetMember, call),
                                setterProperty: activeSetter,
                                staleComponentParameters: isReferenceMidSetParams ? lifecycle.IsStaleParameterOperation(call) : false,
                                isMemberWrite: true,
                                outerSubstitutions: null,
                                rootInvocation,
                                lifecycle,
                                known,
                                context,
                                results,
                                callEnteredStale: lifecycle.WasCallEnteredWithStaleParameters(call),
                                liveSetParamsFilterMember: filterToRenderLiveWrites ? canonicalTarget : null,
                                staleCheckMember: !isReferenceMidSetParams ? canonicalTarget : null,
                                liveSetParamsFilterLocal: null,
                                staleCheckLocal: null);
                        }
                    }
                }
            }
        }

        foreach (var child in node.ChildOperations)
        {
            CollectMemberAssignedValuesInOperation(
                child,
                methodRootOp,
                targetMember,
                isStrictlyDerived,
                isReferenceMidSetParams,
                filterToRenderLiveWrites,
                setterProp,
                setterSyncNodes,
                rootInvocation,
                lifecycle,
                known,
                context,
                results);
        }
    }

    private static bool IsDescendantOf(IOperation node, IOperation ancestor)
    {
        for (IOperation? current = node; current is not null; current = current.Parent)
        {
            if (current == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    private static void ResolveEffectiveWriteTargets(
        IOperation? rawTarget,
        IOperation methodRootOp,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<IOperation> resolvedTargets,
        HashSet<ILocalSymbol> visitedRefLocals,
        HashSet<IMethodSymbol> visitedRefMethods)
    {
        var unwrapped = UnwrapDeconstructionTarget(rawTarget);
        if (unwrapped is null)
        {
            return;
        }

        if (unwrapped is IConditionalOperation conditional)
        {
            ResolveEffectiveWriteTargets(conditional.WhenTrue, methodRootOp, rootInvocation, known, context, resolvedTargets, visitedRefLocals, visitedRefMethods);
            ResolveEffectiveWriteTargets(conditional.WhenFalse, methodRootOp, rootInvocation, known, context, resolvedTargets, visitedRefLocals, visitedRefMethods);
            return;
        }

        if (unwrapped is ILocalReferenceOperation { Local: { IsRef: true } refLocal } refLocalUse)
        {
            if (!visitedRefLocals.Add(refLocal))
            {
                return;
            }

            var refBindings = new List<IOperation>();
            CollectRefLocalBindingsAtUse(methodRootOp, refLocalUse, refLocal, refBindings);
            foreach (var binding in refBindings)
            {
                ResolveEffectiveWriteTargets(binding, methodRootOp, rootInvocation, known, context, resolvedTargets, visitedRefLocals, visitedRefMethods);
            }

            return;
        }

        if (unwrapped is IInvocationOperation { TargetMethod.ReturnsByRef: true } refCall &&
            !refCall.TargetMethod.IsStatic &&
            ShouldInspectHelperMethod(refCall.TargetMethod, refCall.Instance, scopeMethod: null))
        {
            ResolveRefReturningMethodTargets(
                refCall.TargetMethod,
                refCall,
                refCall.Instance,
                isVirtualCall: refCall.IsVirtual,
                rootInvocation,
                known,
                context,
                resolvedTargets,
                visitedRefLocals,
                visitedRefMethods);
            return;
        }

        if (unwrapped is IPropertyReferenceOperation { Property: { ReturnsByRef: true, IsStatic: false, IsIndexer: false, GetMethod: { } refGetter } } refProp &&
            refProp.Arguments.IsEmpty &&
            UnwrapParentheses(refProp.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            var beforeCount = resolvedTargets.Count;
            ResolveRefReturningMethodTargets(
                refGetter,
                refProp,
                refProp.Instance,
                isVirtualCall: refProp.Instance?.Syntax is not BaseExpressionSyntax,
                rootInvocation,
                known,
                context,
                resolvedTargets,
                visitedRefLocals,
                visitedRefMethods);
            if (resolvedTargets.Count == beforeCount)
            {
                resolvedTargets.Add(unwrapped);
            }

            return;
        }

        resolvedTargets.Add(unwrapped);
    }

    private static void ResolveRefReturningMethodTargets(
        IMethodSymbol refMethod,
        IOperation callSite,
        IOperation? instance,
        bool isVirtualCall,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<IOperation> resolvedTargets,
        HashSet<ILocalSymbol> visitedRefLocals,
        HashSet<IMethodSymbol> visitedRefMethods)
    {
        var refDef = refMethod.OriginalDefinition;
        if (refDef.MethodKind == MethodKind.LocalFunction)
        {
            if (visitedRefMethods.Add(refDef))
            {
                var lf = FindEnclosingLocalFunctionOperation(callSite, refDef);
                if (lf?.Body is not null)
                {
                    var returns = new List<IOperation>();
                    CollectBodyReturnValues(lf.Body, returns);
                    foreach (var ret in returns)
                    {
                        ResolveEffectiveWriteTargets(ret, lf.Body, rootInvocation, known, context, resolvedTargets, visitedRefLocals, visitedRefMethods);
                    }
                }
            }

            return;
        }

        var candidates = new List<IMethodSymbol> { refDef };
        if ((isVirtualCall || refDef.IsAbstract) && (refDef.IsAbstract || refDef.IsVirtual || refDef.IsOverride))
        {
            var receiverType = instance?.Type as INamedTypeSymbol ?? context.ContainingSymbol?.ContainingType;
            if (receiverType is not null)
            {
                foreach (var ov in known.GetOverridingMethods(refDef, receiverType))
                {
                    candidates.Add(ov.OriginalDefinition);
                }
            }
        }

        foreach (var candidate in candidates)
        {
            if (candidate.IsAbstract || candidate.IsImplicitlyDeclared || !visitedRefMethods.Add(candidate))
            {
                continue;
            }

            foreach (var syntaxRef in BodyReferences(candidate))
            {
                var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                var model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
                foreach (var bodyOp in GetOperationsForSyntax(syntax, model, context.CancellationToken))
                {
                    var returns = new List<IOperation>();
                    CollectBodyReturnValues(bodyOp, returns);
                    foreach (var ret in returns)
                    {
                        ResolveEffectiveWriteTargets(ret, bodyOp, rootInvocation, known, context, resolvedTargets, visitedRefLocals, visitedRefMethods);
                    }
                }
            }
        }
    }

    private static void CollectRefLocalBindingsAtUse(
        IOperation methodRootOp,
        IOperation useSite,
        ILocalSymbol refLocal,
        List<IOperation> bindings)
    {
        var current = new List<IOperation>();
        if (WalkRefLocalFlow(methodRootOp, useSite, refLocal, current, bindings) && bindings.Count > 0)
        {
            return;
        }

        CollectAllRefLocalBindings(methodRootOp, refLocal, bindings);
    }

    private static bool WalkRefLocalFlow(
        IOperation? node,
        IOperation useSite,
        ILocalSymbol refLocal,
        List<IOperation> current,
        List<IOperation>? foundAtUse)
    {
        if (node is null)
        {
            return false;
        }

        if (foundAtUse is not null && node == useSite)
        {
            AddUniqueOperations(foundAtUse, current);
            return true;
        }

        if (node is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return false;
        }

        if (node is IVariableDeclaratorOperation { Symbol.IsRef: true } declarator &&
            SymbolEqualityComparer.Default.Equals(declarator.Symbol, refLocal))
        {
            if (declarator.Initializer?.Value is { } refInit)
            {
                if (WalkRefLocalFlow(refInit, useSite, refLocal, current, foundAtUse))
                {
                    return true;
                }

                current.Clear();
                current.Add(refInit);
            }

            return false;
        }

        if (node is ISimpleAssignmentOperation { IsRef: true } refAssign &&
            UnwrapParentheses(refAssign.Target) is ILocalReferenceOperation refTarget &&
            SymbolEqualityComparer.Default.Equals(refTarget.Local, refLocal))
        {
            if (WalkRefLocalFlow(refAssign.Value, useSite, refLocal, current, foundAtUse))
            {
                return true;
            }

            current.Clear();
            current.Add(refAssign.Value);
            return false;
        }

        if (node is IConditionalOperation cond)
        {
            if (WalkRefLocalFlow(cond.Condition, useSite, refLocal, current, foundAtUse))
            {
                return true;
            }

            var trueList = new List<IOperation>(current);
            if (WalkRefLocalFlow(cond.WhenTrue, useSite, refLocal, trueList, foundAtUse))
            {
                return true;
            }

            var falseList = new List<IOperation>(current);
            if (cond.WhenFalse is not null && WalkRefLocalFlow(cond.WhenFalse, useSite, refLocal, falseList, foundAtUse))
            {
                return true;
            }

            current.Clear();
            AddUniqueOperations(current, trueList);
            AddUniqueOperations(current, falseList);
            return false;
        }

        if (node is ISwitchOperation switchOp)
        {
            if (WalkRefLocalFlow(switchOp.Value, useSite, refLocal, current, foundAtUse))
            {
                return true;
            }

            var merged = new List<IOperation>();
            var hasDefault = false;
            foreach (var sc in switchOp.Cases)
            {
                foreach (var cl in sc.Clauses)
                {
                    if (cl.CaseKind == CaseKind.Default)
                    {
                        hasDefault = true;
                    }
                }

                var branch = new List<IOperation>(current);
                if (WalkRefLocalFlow(sc, useSite, refLocal, branch, foundAtUse))
                {
                    return true;
                }

                AddUniqueOperations(merged, branch);
            }

            if (!hasDefault)
            {
                AddUniqueOperations(merged, current);
            }

            current.Clear();
            current.AddRange(merged);
            return false;
        }

        if (node is ILoopOperation loopOp)
        {
            var pass1 = new List<IOperation>(current);
            foreach (var child in loopOp.ChildOperations)
            {
                WalkRefLocalFlow(child, useSite, refLocal, pass1, foundAtUse: null);
            }

            AddUniqueOperations(current, pass1);
            foreach (var child in loopOp.ChildOperations)
            {
                if (WalkRefLocalFlow(child, useSite, refLocal, current, foundAtUse))
                {
                    return true;
                }
            }

            return false;
        }

        if (node is ITryOperation tryOp)
        {
            var beforeTry = new List<IOperation>(current);
            if (WalkRefLocalFlow(tryOp.Body, useSite, refLocal, current, foundAtUse))
            {
                return true;
            }

            var catchEntry = new List<IOperation>(beforeTry);
            AddUniqueOperations(catchEntry, current);
            foreach (var cc in tryOp.Catches)
            {
                var catchState = new List<IOperation>(catchEntry);
                if (WalkRefLocalFlow(cc, useSite, refLocal, catchState, foundAtUse))
                {
                    return true;
                }

                AddUniqueOperations(current, catchState);
            }

            if (tryOp.Finally is not null && WalkRefLocalFlow(tryOp.Finally, useSite, refLocal, current, foundAtUse))
            {
                return true;
            }

            return false;
        }

        foreach (var child in node.ChildOperations)
        {
            if (WalkRefLocalFlow(child, useSite, refLocal, current, foundAtUse))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddUniqueOperations(List<IOperation> target, List<IOperation> additions)
    {
        foreach (var op in additions)
        {
            if (!target.Contains(op))
            {
                target.Add(op);
            }
        }
    }

    private static void CollectAllRefLocalBindings(IOperation node, ILocalSymbol refLocal, List<IOperation> bindings)
    {
        if (node is IVariableDeclaratorOperation { Symbol.IsRef: true } declarator &&
            SymbolEqualityComparer.Default.Equals(declarator.Symbol, refLocal) &&
            declarator.Initializer?.Value is { } refInit)
        {
            bindings.Add(refInit);
        }
        else if (node is ISimpleAssignmentOperation { IsRef: true } refAssign &&
                 UnwrapParentheses(refAssign.Target) is ILocalReferenceOperation refTarget &&
                 SymbolEqualityComparer.Default.Equals(refTarget.Local, refLocal))
        {
            bindings.Add(refAssign.Value);
        }

        foreach (var child in node.ChildOperations)
        {
            CollectAllRefLocalBindings(child, refLocal, bindings);
        }
    }

    private static void CollectDeconstructionWrites(
        IDeconstructionAssignmentOperation deconstruction,
        IOperation methodRootOp,
        bool reEvaluatesOnRebuild,
        IPropertySymbol? setterProperty,
        bool staleComponentParameters,
        bool allowPreHookReactiveVarExemption,
        bool isMemberWrite,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        Func<IOperation, bool> targetMatcher,
        Func<IOperation, Location?>? derivedLocationSelector,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results)
    {
        DeconstructionInfo deconInfo = default;
        if (deconstruction.Syntax is AssignmentExpressionSyntax assignSyntax)
        {
            var model = deconstruction.SemanticModel ?? lifecycle.GetSemanticModel(context.Compilation, assignSyntax.SyntaxTree);
            deconInfo = model.GetDeconstructionInfo(assignSyntax);
        }

        CollectDeconstructionLevel(
            deconstruction.Target,
            deconstruction.Value,
            deconInfo,
            methodRootOp,
            reEvaluatesOnRebuild,
            setterProperty,
            staleComponentParameters,
            allowPreHookReactiveVarExemption,
            isMemberWrite,
            outerSubstitutions,
            targetMatcher,
            derivedLocationSelector,
            rootInvocation,
            lifecycle,
            known,
            context,
            results);
    }

    private static void CollectDeconstructionLevel(
        IOperation? target,
        IOperation? value,
        DeconstructionInfo deconInfo,
        IOperation methodRootOp,
        bool reEvaluatesOnRebuild,
        IPropertySymbol? setterProperty,
        bool staleComponentParameters,
        bool allowPreHookReactiveVarExemption,
        bool isMemberWrite,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        Func<IOperation, bool> targetMatcher,
        Func<IOperation, Location?>? derivedLocationSelector,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results)
    {
        var unwrappedTarget = UnwrapDeconstructionTarget(target);
        var unwrappedValue = UnwrapValueConversions(value);
        if (unwrappedTarget is null || unwrappedValue is null)
        {
            return;
        }

        if (unwrappedTarget is ITupleOperation targetTuple)
        {
            if (unwrappedValue is ITupleOperation valueTuple && targetTuple.Elements.Length == valueTuple.Elements.Length)
            {
                for (var i = 0; i < targetTuple.Elements.Length; i++)
                {
                    var nestedInfo = !deconInfo.Nested.IsDefault && i < deconInfo.Nested.Length ? deconInfo.Nested[i] : default;
                    CollectDeconstructionLevel(
                        targetTuple.Elements[i],
                        valueTuple.Elements[i],
                        nestedInfo,
                        methodRootOp,
                        reEvaluatesOnRebuild,
                        setterProperty,
                        staleComponentParameters,
                        allowPreHookReactiveVarExemption,
                        isMemberWrite,
                        outerSubstitutions,
                        targetMatcher,
                        derivedLocationSelector,
                        rootInvocation,
                        lifecycle,
                        known,
                        context,
                        results);
                }

                return;
            }

            if ((deconInfo.Method is null ||
                 (BodyReferences(deconInfo.Method.OriginalDefinition).IsEmpty && KnownSymbols.IsTupleConstruction(unwrappedValue.Type))) &&
                TryProjectTupleElementExpressions(
                    unwrappedValue,
                    targetTuple.Elements.Length,
                    outerSubstitutions,
                    rootInvocation,
                    known,
                    context,
                    depth: 0,
                    out var projectedElements,
                    out var projectedConditions))
            {
                var beforeAll = results.Count;
                for (var i = 0; i < targetTuple.Elements.Length; i++)
                {
                    var nestedInfo = !deconInfo.Nested.IsDefault && i < deconInfo.Nested.Length ? deconInfo.Nested[i] : default;
                    foreach (var proj in projectedElements[i])
                    {
                        CollectDeconstructionLevel(
                            targetTuple.Elements[i],
                            proj.Expression,
                            nestedInfo,
                            methodRootOp,
                            reEvaluatesOnRebuild,
                            setterProperty,
                            staleComponentParameters,
                            allowPreHookReactiveVarExemption,
                            isMemberWrite,
                            proj.Substitutions,
                            targetMatcher,
                            derivedLocationSelector,
                            rootInvocation,
                            lifecycle,
                            known,
                            context,
                            results);
                    }
                }

                if (results.Count > beforeAll && projectedConditions.Count > 0)
                {
                    Location? condDerivedLoc = null;
                    for (var idx = beforeAll; idx < results.Count; idx++)
                    {
                        if (results[idx].DerivedReportLocation is { } dl)
                        {
                            condDerivedLoc = dl;
                            break;
                        }
                    }

                    foreach (var cond in projectedConditions)
                    {
                        results.Add(new AssignedValueEntry(cond.Expression, scopeMethod: null, condDerivedLoc, cond.Substitutions, reEvaluatesOnRebuild, setterProperty, staleComponentParameters));
                    }
                }

                return;
            }

            if (deconInfo.Method is { } deconstructMethod)
            {
                var paramOffset = deconstructMethod.IsExtensionMethod || deconstructMethod.IsStatic ? 1 : 0;
                for (var i = 0; i < targetTuple.Elements.Length; i++)
                {
                    var elem = targetTuple.Elements[i];
                    var paramIdx = i + paramOffset;
                    if (paramIdx >= deconstructMethod.Parameters.Length)
                    {
                        continue;
                    }

                    var outParam = deconstructMethod.Parameters[paramIdx];
                    var resolvedTargets = new List<IOperation>();
                    ResolveEffectiveWriteTargets(
                        elem,
                        methodRootOp,
                        rootInvocation,
                        known,
                        context,
                        resolvedTargets,
                        new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                        new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
                    foreach (var effTarget in resolvedTargets)
                    {
                        if (targetMatcher(effTarget))
                        {
                            var derivedLoc = derivedLocationSelector?.Invoke(elem);
                            CollectDeconstructMethodParameterWrites(
                                deconstructMethod,
                                outParam,
                                unwrappedValue,
                                derivedLoc,
                                reEvaluatesOnRebuild,
                                setterProperty,
                                staleComponentParameters,
                                isMemberWrite,
                                outerSubstitutions,
                                rootInvocation,
                                lifecycle,
                                known,
                                context,
                                results);
                        }
                    }
                }

                return;
            }

            foreach (var elem in targetTuple.Elements)
            {
                CollectDeconstructionLevel(
                    elem,
                    unwrappedValue,
                    default,
                    methodRootOp,
                    reEvaluatesOnRebuild,
                    setterProperty,
                    staleComponentParameters,
                    allowPreHookReactiveVarExemption,
                    isMemberWrite,
                    outerSubstitutions,
                    targetMatcher,
                    derivedLocationSelector,
                    rootInvocation,
                    lifecycle,
                    known,
                    context,
                    results);
            }

            return;
        }

        var leafResolved = new List<IOperation>();
        ResolveEffectiveWriteTargets(
            unwrappedTarget,
            methodRootOp,
            rootInvocation,
            known,
            context,
            leafResolved,
            new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
            new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
        foreach (var effTarget in leafResolved)
        {
            if (targetMatcher(effTarget))
            {
                var isExemptPreHook = allowPreHookReactiveVarExemption &&
                                      IsUseReactiveVarOrWrapperInvocation(unwrappedValue, bodyRoot: GetOutermostOperationRoot(unwrappedValue), rootInvocation, known, context, depth: 0);
                if (!isExemptPreHook)
                {
                    var derivedLoc = derivedLocationSelector?.Invoke(unwrappedTarget);
                    results.Add(new AssignedValueEntry(unwrappedValue, scopeMethod: null, derivedLoc, outerSubstitutions, reEvaluatesOnRebuild, setterProperty, staleComponentParameters));
                }
            }
        }
    }

    private static bool TryProjectTupleElementExpressions(
        IOperation? expr,
        int arity,
        ImmutableDictionary<IParameterSymbol, IOperation>? substitutions,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        int depth,
        out List<(IOperation Expression, ImmutableDictionary<IParameterSymbol, IOperation>? Substitutions)>[] projectedElements,
        out List<(IOperation Expression, ImmutableDictionary<IParameterSymbol, IOperation>? Substitutions)> projectedConditions)
    {
        projectedElements = new List<(IOperation, ImmutableDictionary<IParameterSymbol, IOperation>?)>[arity];
        for (var i = 0; i < arity; i++)
        {
            projectedElements[i] = [];
        }

        projectedConditions = [];
        if (depth > 5)
        {
            return false;
        }

        var unwrapped = UnwrapValueConversions(expr);
        if (unwrapped is null)
        {
            return false;
        }

        if (unwrapped is ITupleOperation tupleOp)
        {
            if (tupleOp.Elements.Length != arity)
            {
                return false;
            }

            for (var i = 0; i < arity; i++)
            {
                projectedElements[i].Add((tupleOp.Elements[i], substitutions));
            }

            return true;
        }

        if (unwrapped is IObjectCreationOperation tupleCtor &&
            KnownSymbols.IsTupleConstruction(tupleCtor.Type) &&
            tupleCtor.Arguments.Length == arity &&
            tupleCtor.Initializer is null)
        {
            for (var i = 0; i < arity; i++)
            {
                var arg = tupleCtor.Arguments[i];
                var ord = arg.Parameter?.Ordinal ?? i;
                if (ord < 0 || ord >= arity)
                {
                    return false;
                }

                projectedElements[ord].Add((arg.Value, substitutions));
            }

            return true;
        }

        if (unwrapped is IInvocationOperation tupleFactory &&
            known.IsTupleFactoryMethod(tupleFactory.TargetMethod) &&
            tupleFactory.Arguments.Length == arity)
        {
            for (var i = 0; i < arity; i++)
            {
                var arg = tupleFactory.Arguments[i];
                var ord = arg.Parameter?.Ordinal ?? i;
                if (ord < 0 || ord >= arity)
                {
                    return false;
                }

                projectedElements[ord].Add((arg.Value, substitutions));
            }

            return true;
        }

        if (unwrapped is IConditionalOperation condOp && condOp.WhenFalse is not null)
        {
            if (!TryProjectTupleElementExpressions(condOp.WhenTrue, arity, substitutions, rootInvocation, known, context, depth + 1, out var trueElems, out var trueConds) ||
                !TryProjectTupleElementExpressions(condOp.WhenFalse, arity, substitutions, rootInvocation, known, context, depth + 1, out var falseElems, out var falseConds))
            {
                return false;
            }

            for (var i = 0; i < arity; i++)
            {
                projectedElements[i].AddRange(trueElems[i]);
                projectedElements[i].AddRange(falseElems[i]);
            }

            projectedConditions.Add((condOp.Condition, substitutions));
            projectedConditions.AddRange(trueConds);
            projectedConditions.AddRange(falseConds);
            return true;
        }

        if (unwrapped is ILocalReferenceOperation localRef &&
            !localRef.Local.IsRef &&
            TryGetSingleAssignedLocalExpression(localRef.Local, rootInvocation.SemanticModel, context.Compilation, out var localRhs, context.CancellationToken) &&
            localRhs is not null)
        {
            return TryProjectTupleElementExpressions(localRhs, arity, substitutions, rootInvocation, known, context, depth + 1, out projectedElements, out projectedConditions);
        }

        if (unwrapped is IPropertyReferenceOperation propRef &&
            !propRef.Property.IsStatic &&
            !propRef.Property.IsIndexer &&
            propRef.Arguments.IsEmpty &&
            propRef.Property.GetMethod is { IsImplicitlyDeclared: false } propGetter &&
            UnwrapParentheses(propRef.Instance) is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            return TryProjectCallableReturnTuples(
                propGetter,
                propRef,
                propRef.Instance,
                isVirtualCall: propRef.Instance?.Syntax is not BaseExpressionSyntax,
                ImmutableArray<IArgumentOperation>.Empty,
                arity,
                substitutions,
                rootInvocation,
                known,
                context,
                depth + 1,
                projectedElements,
                projectedConditions);
        }

        if (unwrapped is IInvocationOperation helperCall &&
            !helperCall.TargetMethod.IsStatic &&
            ShouldInspectHelperMethod(helperCall.TargetMethod, helperCall.Instance, scopeMethod: null))
        {
            return TryProjectCallableReturnTuples(
                helperCall.TargetMethod,
                helperCall,
                helperCall.Instance,
                isVirtualCall: helperCall.IsVirtual,
                helperCall.Arguments,
                arity,
                substitutions,
                rootInvocation,
                known,
                context,
                depth + 1,
                projectedElements,
                projectedConditions);
        }

        return false;
    }

    private static bool TryProjectCallableReturnTuples(
        IMethodSymbol targetMethod,
        IOperation callSite,
        IOperation? instance,
        bool isVirtualCall,
        ImmutableArray<IArgumentOperation> arguments,
        int arity,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        int depth,
        List<(IOperation Expression, ImmutableDictionary<IParameterSymbol, IOperation>? Substitutions)>[] projectedElements,
        List<(IOperation Expression, ImmutableDictionary<IParameterSymbol, IOperation>? Substitutions)> projectedConditions)
    {
        foreach (var arg in arguments)
        {
            if (arg.Parameter is { RefKind: RefKind.Out or RefKind.Ref })
            {
                return false;
            }
        }

        var def = targetMethod.OriginalDefinition;
        if (def.MethodKind == MethodKind.LocalFunction)
        {
            var lf = FindEnclosingLocalFunctionOperation(callSite, def);
            if (lf?.Body is null || !TryExtractStraightLineReturnExpression(lf.Body, out var lfReturn))
            {
                return false;
            }

            var lfSubst = BuildCallParameterSubstitutions(def, arguments, outerSubstitutions);
            if (!TryProjectTupleElementExpressions(lfReturn, arity, lfSubst, rootInvocation, known, context, depth, out var lfElems, out var lfConds))
            {
                return false;
            }

            for (var i = 0; i < arity; i++)
            {
                projectedElements[i].AddRange(lfElems[i]);
            }

            projectedConditions.AddRange(lfConds);
            return true;
        }

        var candidates = new List<IMethodSymbol> { def };
        if ((isVirtualCall || def.IsAbstract) && (def.IsAbstract || def.IsVirtual || def.IsOverride))
        {
            var receiverType = instance?.Type as INamedTypeSymbol ?? context.ContainingSymbol?.ContainingType;
            if (receiverType is not null)
            {
                foreach (var ov in known.GetOverridingMethods(def, receiverType))
                {
                    candidates.Add(ov.OriginalDefinition);
                }
            }
        }

        var matchedAnyConcrete = false;
        foreach (var candidate in candidates)
        {
            if (candidate.IsAbstract)
            {
                continue;
            }

            if (candidate.IsImplicitlyDeclared || BodyReferences(candidate).IsEmpty)
            {
                return false;
            }

            var candSubst = BuildCallParameterSubstitutions(candidate, arguments, outerSubstitutions);
            var foundBody = false;
            foreach (var syntaxRef in BodyReferences(candidate))
            {
                var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                var model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
                foreach (var bodyOp in GetOperationsForSyntax(syntax, model, context.CancellationToken))
                {
                    foundBody = true;
                    if (!TryExtractStraightLineReturnExpression(bodyOp, out var retExpr) ||
                        !TryProjectTupleElementExpressions(retExpr, arity, candSubst, rootInvocation, known, context, depth, out var candElems, out var candConds))
                    {
                        return false;
                    }

                    for (var i = 0; i < arity; i++)
                    {
                        projectedElements[i].AddRange(candElems[i]);
                    }

                    projectedConditions.AddRange(candConds);
                    matchedAnyConcrete = true;
                }
            }

            if (!foundBody)
            {
                return false;
            }
        }

        return matchedAnyConcrete;
    }

    private static ImmutableDictionary<IParameterSymbol, IOperation>? BuildCallParameterSubstitutions(
        IMethodSymbol candidateMethod,
        ImmutableArray<IArgumentOperation> arguments,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions)
    {
        if (arguments.IsEmpty)
        {
            return outerSubstitutions;
        }

        var builder = outerSubstitutions is not null
            ? outerSubstitutions.ToBuilder()
            : ImmutableDictionary.CreateBuilder<IParameterSymbol, IOperation>(SymbolEqualityComparer.Default);
        foreach (var arg in arguments)
        {
            if (arg.ArgumentKind != ArgumentKind.DefaultValue &&
                arg.Parameter is { RefKind: RefKind.None or RefKind.In or RefKind.RefReadOnly } p &&
                p.Ordinal < candidateMethod.Parameters.Length)
            {
                builder[candidateMethod.Parameters[p.Ordinal].OriginalDefinition] = arg.Value;
            }
        }

        return builder.Count > 0 ? builder.ToImmutable() : null;
    }

    private static bool TryExtractStraightLineReturnExpression(IOperation bodyOp, out IOperation? returnExpression)
    {
        returnExpression = null;
        if (bodyOp is IMethodBodyBaseOperation methodBody)
        {
            var activeBlock = methodBody.ExpressionBody ?? methodBody.BlockBody;
            return activeBlock is not null && TryExtractStraightLineReturnExpression(activeBlock, out returnExpression);
        }

        if (bodyOp is IBlockOperation block)
        {
            if (block.Operations.IsEmpty)
            {
                return false;
            }

            for (var i = 0; i < block.Operations.Length - 1; i++)
            {
                if (block.Operations[i] is not IVariableDeclarationGroupOperation)
                {
                    return false;
                }
            }

            if (block.Operations[block.Operations.Length - 1] is IReturnOperation { ReturnedValue: { } retVal })
            {
                returnExpression = retVal;
                return true;
            }

            return false;
        }

        if (bodyOp is IReturnOperation { ReturnedValue: { } directRet })
        {
            returnExpression = directRet;
            return true;
        }

        returnExpression = bodyOp;
        return true;
    }

    private static void CollectDeconstructMethodParameterWrites(
        IMethodSymbol deconstructMethod,
        IParameterSymbol outParameter,
        IOperation receiverValue,
        Location? derivedReportLocation,
        bool reEvaluatesOnRebuild,
        IPropertySymbol? setterProperty,
        bool staleComponentParameters,
        bool isMemberWrite,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results)
    {
        var definition = deconstructMethod.OriginalDefinition;
        if (BodyReferences(definition).IsEmpty)
        {
            results.Add(new AssignedValueEntry(receiverValue, scopeMethod: null, derivedReportLocation, outerSubstitutions, reEvaluatesOnRebuild, setterProperty, staleComponentParameters));
            return;
        }

        var targetOutParam = outParameter.OriginalDefinition;
        var candidateMethods = new List<IMethodSymbol> { definition };
        if (!definition.IsStatic && (definition.IsAbstract || definition.IsVirtual || definition.IsOverride))
        {
            if (receiverValue.Type is INamedTypeSymbol receiverType)
            {
                foreach (var ov in known.GetOverridingMethods(definition, receiverType))
                {
                    candidateMethods.Add(ov);
                }
            }
        }

        var rootModel = rootInvocation.SemanticModel;
        foreach (var candidateMethod in candidateMethods)
        {
            if (candidateMethod.IsAbstract)
            {
                continue;
            }

            var mappedParam = candidateMethod.Parameters.Length > targetOutParam.Ordinal
                ? candidateMethod.Parameters[targetOutParam.Ordinal].OriginalDefinition
                : targetOutParam;

            var substBuilder = outerSubstitutions is not null
                ? outerSubstitutions.ToBuilder()
                : ImmutableDictionary.CreateBuilder<IParameterSymbol, IOperation>(SymbolEqualityComparer.Default);
            if ((candidateMethod.IsExtensionMethod || candidateMethod.IsStatic) && candidateMethod.Parameters.Length > 0)
            {
                substBuilder[candidateMethod.Parameters[0].OriginalDefinition] = receiverValue;
            }

            var subst = substBuilder.Count > 0 ? substBuilder.ToImmutable() : null;
            foreach (var syntaxRef in BodyReferences(candidateMethod))
            {
                var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                var targetModel = GetSemanticModelForTree(context.Compilation, rootModel, syntaxRef.SyntaxTree);
                foreach (var bodyOp in GetOperationsForSyntax(syntax, targetModel, context.CancellationToken))
                {
                    CollectParameterWritesInBody(
                        bodyOp,
                        bodyOp,
                        mappedParam,
                        candidateMethod,
                        derivedReportLocation,
                        reEvaluatesOnRebuild,
                        setterProperty,
                        staleComponentParameters,
                        isMemberWrite,
                        subst,
                        rootInvocation,
                        lifecycle,
                        known,
                        context,
                        results);
                }
            }
        }
    }

    private static bool IsMatchingInstanceMemberTarget(IOperation? target, ISymbol targetMember)
    {
        if (target is IFieldReferenceOperation fieldTarget &&
            UnwrapParentheses(fieldTarget.Instance) is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            return AreEquivalentMemberSymbols(fieldTarget.Field, targetMember);
        }

        if (target is IPropertyReferenceOperation propTarget &&
            UnwrapParentheses(propTarget.Instance) is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            return AreEquivalentMemberSymbols(propTarget.Property, targetMember);
        }

        if (target is IEventReferenceOperation evTarget &&
            UnwrapParentheses(evTarget.Instance) is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            return AreEquivalentMemberSymbols(evTarget.Event, targetMember);
        }

        return false;
    }

    private static void CollectDeconstructionPairs(
        IOperation? target,
        IOperation? value,
        List<(IOperation TargetLeaf, IOperation ValueExpr)> pairs)
    {
        var unwrappedTarget = UnwrapDeconstructionTarget(target);
        var unwrappedValue = UnwrapValueConversions(value);
        if (unwrappedTarget is null || unwrappedValue is null)
        {
            return;
        }

        if (unwrappedTarget is ITupleOperation targetTuple)
        {
            if (unwrappedValue is ITupleOperation valueTuple && targetTuple.Elements.Length == valueTuple.Elements.Length)
            {
                for (var i = 0; i < targetTuple.Elements.Length; i++)
                {
                    CollectDeconstructionPairs(targetTuple.Elements[i], valueTuple.Elements[i], pairs);
                }
            }
            else
            {
                foreach (var elem in targetTuple.Elements)
                {
                    CollectDeconstructionPairs(elem, unwrappedValue, pairs);
                }
            }

            return;
        }

        pairs.Add((unwrappedTarget, unwrappedValue));
    }

    private static IOperation? UnwrapDeconstructionTarget(IOperation? op)
    {
        var current = op;
        while (current is not null)
        {
            switch (current)
            {
                case IParenthesizedOperation p:
                    current = p.Operand;
                    break;
                case IConversionOperation c:
                    current = c.Operand;
                    break;
                case IDeclarationExpressionOperation d:
                    current = d.Expression;
                    break;
                default:
                    return current;
            }
        }

        return null;
    }

    private static void CollectOutParameterAssignedValues(
        IInvocationOperation call,
        IParameterSymbol outParameter,
        Location? derivedReportLocation,
        bool reEvaluatesOnRebuild,
        IPropertySymbol? setterProperty,
        bool staleComponentParameters,
        bool isMemberWrite,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results,
        bool callEnteredStale = false,
        ISymbol? liveSetParamsFilterMember = null,
        ISymbol? staleCheckMember = null,
        ILocalSymbol? liveSetParamsFilterLocal = null,
        ILocalSymbol? staleCheckLocal = null)
    {
        var definition = call.TargetMethod.OriginalDefinition;
        if (BodyReferences(definition).IsEmpty)
        {
            return;
        }

        var targetOutParam = outParameter.OriginalDefinition;
        var candidateMethods = new List<IMethodSymbol> { definition };
        if (!definition.IsStatic && (definition.IsAbstract || definition.IsVirtual || definition.IsOverride))
        {
            var receiverType = call.Instance?.Type as INamedTypeSymbol ?? context.ContainingSymbol?.ContainingType;
            if (receiverType is not null)
            {
                foreach (var ov in known.GetOverridingMethods(definition, receiverType))
                {
                    candidateMethods.Add(ov);
                }
            }
        }

        var rootModel = rootInvocation.SemanticModel;
        foreach (var candidateMethod in candidateMethods)
        {
            var mappedParam = candidateMethod.Parameters.Length > targetOutParam.Ordinal
                ? candidateMethod.Parameters[targetOutParam.Ordinal].OriginalDefinition
                : targetOutParam;

            var substBuilder = outerSubstitutions is not null
                ? outerSubstitutions.ToBuilder()
                : ImmutableDictionary.CreateBuilder<IParameterSymbol, IOperation>(SymbolEqualityComparer.Default);
            foreach (var inArg in call.Arguments)
            {
                if (inArg.ArgumentKind != ArgumentKind.DefaultValue &&
                    inArg.Parameter is { RefKind: RefKind.None or RefKind.In or RefKind.RefReadOnly } inParam &&
                    inParam.Ordinal < candidateMethod.Parameters.Length)
                {
                    substBuilder[candidateMethod.Parameters[inParam.Ordinal].OriginalDefinition] = inArg.Value;
                }
            }

            var subst = substBuilder.Count > 0 ? substBuilder.ToImmutable() : null;

            if (candidateMethod.MethodKind == MethodKind.LocalFunction)
            {
                var localFunc = FindEnclosingLocalFunctionOperation(call, candidateMethod);
                if (localFunc?.Body is not null)
                {
                    CollectParameterWritesInBody(
                        localFunc.Body,
                        localFunc.Body,
                        mappedParam,
                        candidateMethod,
                        derivedReportLocation,
                        reEvaluatesOnRebuild,
                        setterProperty,
                        staleComponentParameters,
                        isMemberWrite,
                        subst,
                        rootInvocation,
                        lifecycle,
                        known,
                        context,
                        results,
                        callEnteredStale,
                        liveSetParamsFilterMember,
                        staleCheckMember,
                        liveSetParamsFilterLocal,
                        staleCheckLocal);
                }
            }
            else if (!candidateMethod.IsAbstract)
            {
                foreach (var syntaxRef in BodyReferences(candidateMethod))
                {
                    var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                    var targetModel = GetSemanticModelForTree(context.Compilation, rootModel, syntaxRef.SyntaxTree);
                    foreach (var bodyOp in GetOperationsForSyntax(syntax, targetModel, context.CancellationToken))
                    {
                        CollectParameterWritesInBody(
                            bodyOp,
                            bodyOp,
                            mappedParam,
                            candidateMethod,
                            derivedReportLocation,
                            reEvaluatesOnRebuild,
                            setterProperty,
                            staleComponentParameters,
                            isMemberWrite,
                            subst,
                            rootInvocation,
                            lifecycle,
                            known,
                            context,
                            results,
                            callEnteredStale,
                            liveSetParamsFilterMember,
                            staleCheckMember,
                            liveSetParamsFilterLocal,
                            staleCheckLocal);
                    }
                }
            }
        }
    }

    private static void CollectParameterWritesInBody(
        IOperation node,
        IOperation bodyRootOp,
        IParameterSymbol targetParam,
        IMethodSymbol enclosingMethod,
        Location? derivedReportLocation,
        bool reEvaluatesOnRebuild,
        IPropertySymbol? setterProperty,
        bool staleComponentParameters,
        bool isMemberWrite,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results,
        bool callEnteredStale = false,
        ISymbol? liveSetParamsFilterMember = null,
        ISymbol? staleCheckMember = null,
        ILocalSymbol? liveSetParamsFilterLocal = null,
        ILocalSymbol? staleCheckLocal = null)
    {
        bool IsDeadFilteredLeaf(IOperation leafOp)
        {
            if (liveSetParamsFilterMember is not null && !lifecycle.IsLiveSetParamsMemberLeafWrite(liveSetParamsFilterMember, leafOp))
            {
                return true;
            }

            if (liveSetParamsFilterLocal is not null && !lifecycle.IsLiveSetParamsLocalLeafWrite(liveSetParamsFilterLocal, leafOp))
            {
                return true;
            }

            return false;
        }

        bool ComputeLeafStale(IOperation leafOp)
        {
            if (staleComponentParameters)
            {
                return true;
            }

            if (staleCheckMember is not null && lifecycle.IsTrackedMemberLeafWrite(leafOp))
            {
                return lifecycle.IsSurvivingStaleMemberLeafWrite(staleCheckMember, leafOp);
            }

            if (staleCheckLocal is not null && lifecycle.IsTrackedLocalLeafWrite(leafOp))
            {
                return lifecycle.IsSurvivingStaleLocalLeafWrite(staleCheckLocal, leafOp);
            }

            return callEnteredStale && lifecycle.IsStaleParameterOperation(leafOp);
        }

        if (node is IAssignmentOperation assignment and not IDeconstructionAssignmentOperation and not ISimpleAssignmentOperation { IsRef: true })
        {
            var resolvedTargets = new List<IOperation>();
            ResolveEffectiveWriteTargets(
                assignment.Target,
                bodyRootOp,
                rootInvocation,
                known,
                context,
                resolvedTargets,
                new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
            foreach (var effTarget in resolvedTargets)
            {
                if (effTarget is IParameterReferenceOperation paramTarget &&
                    SymbolEqualityComparer.Default.Equals(paramTarget.Parameter.OriginalDefinition, targetParam))
                {
                    if (IsDeadFilteredLeaf(assignment))
                    {
                        continue;
                    }

                    var isExemptPreHook = reEvaluatesOnRebuild &&
                                          assignment is ISimpleAssignmentOperation &&
                                          IsPreHookUseReactiveVarWrite(assignment, assignment.Value, rootInvocation, lifecycle, known, context);
                    if (!isExemptPreHook)
                    {
                        var isCoalesceOnMember = isMemberWrite && assignment is ICoalesceAssignmentOperation;
                        var writeRebuild = reEvaluatesOnRebuild && !isCoalesceOnMember;
                        var writeSetter = !isCoalesceOnMember ? setterProperty : null;
                        var writeStale = ComputeLeafStale(assignment);
                        results.Add(new AssignedValueEntry(assignment.Value, scopeMethod: null, derivedReportLocation, parameterSubstitutions, writeRebuild, writeSetter, writeStale));
                    }
                }
            }
        }
        else if (node is IDeconstructionAssignmentOperation deconstruction)
        {
            if (!IsDeadFilteredLeaf(deconstruction))
            {
                var pairs = new List<(IOperation TargetLeaf, IOperation ValueExpr)>();
                CollectDeconstructionPairs(deconstruction.Target, deconstruction.Value, pairs);
                foreach (var pair in pairs)
                {
                    var resolvedTargets = new List<IOperation>();
                    ResolveEffectiveWriteTargets(
                        pair.TargetLeaf,
                        bodyRootOp,
                        rootInvocation,
                        known,
                        context,
                        resolvedTargets,
                        new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                        new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
                    foreach (var effTarget in resolvedTargets)
                    {
                        if (effTarget is IParameterReferenceOperation paramLeaf &&
                            SymbolEqualityComparer.Default.Equals(paramLeaf.Parameter.OriginalDefinition, targetParam))
                        {
                            var writeStale = ComputeLeafStale(deconstruction);
                            results.Add(new AssignedValueEntry(pair.ValueExpr, scopeMethod: null, derivedReportLocation, parameterSubstitutions, reEvaluatesOnRebuild, setterProperty, writeStale));
                        }
                    }
                }
            }
        }
        else if (node is IInvocationOperation nestedCall && !SymbolEqualityComparer.Default.Equals(nestedCall.TargetMethod.OriginalDefinition, enclosingMethod))
        {
            foreach (var arg in nestedCall.Arguments)
            {
                if (arg.Parameter is { RefKind: RefKind.Out or RefKind.Ref } nestedOut)
                {
                    var resolvedTargets = new List<IOperation>();
                    ResolveEffectiveWriteTargets(
                        arg.Value,
                        bodyRootOp,
                        rootInvocation,
                        known,
                        context,
                        resolvedTargets,
                        new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                        new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
                    foreach (var effTarget in resolvedTargets)
                    {
                        if (effTarget is IParameterReferenceOperation forwardedParam &&
                            SymbolEqualityComparer.Default.Equals(forwardedParam.Parameter.OriginalDefinition, targetParam))
                        {
                            var nestedStale = staleComponentParameters ||
                                              (staleCheckMember is null && staleCheckLocal is null && callEnteredStale && lifecycle.IsStaleParameterOperation(nestedCall));
                            var nestedEnteredStale = callEnteredStale && lifecycle.WasCallEnteredWithStaleParameters(nestedCall);
                            CollectOutParameterAssignedValues(
                                nestedCall,
                                nestedOut,
                                derivedReportLocation,
                                reEvaluatesOnRebuild,
                                setterProperty,
                                nestedStale,
                                isMemberWrite,
                                parameterSubstitutions,
                                rootInvocation,
                                lifecycle,
                                known,
                                context,
                                results,
                                nestedEnteredStale,
                                liveSetParamsFilterMember,
                                staleCheckMember,
                                liveSetParamsFilterLocal,
                                staleCheckLocal);
                        }
                    }
                }
            }
        }

        foreach (var child in node.ChildOperations)
        {
            CollectParameterWritesInBody(
                child,
                bodyRootOp,
                targetParam,
                enclosingMethod,
                derivedReportLocation,
                reEvaluatesOnRebuild,
                setterProperty,
                staleComponentParameters,
                isMemberWrite,
                parameterSubstitutions,
                rootInvocation,
                lifecycle,
                known,
                context,
                results,
                callEnteredStale,
                liveSetParamsFilterMember,
                staleCheckMember,
                liveSetParamsFilterLocal,
                staleCheckLocal);
        }
    }

    private static bool IsPreHookUseReactiveVarWrite(
        IOperation writeOperation,
        IOperation expr,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context,
        ISymbol? targetMember = null)
    {
        var isPreHook = targetMember is not null
            ? lifecycle.IsPreHookMemberWrite(targetMember, writeOperation)
            : lifecycle.IsPreHookOperation(writeOperation);
        if (IsDescendantOf(writeOperation, rootInvocation) || !isPreHook)
        {
            return false;
        }

        return IsUseReactiveVarOrWrapperInvocation(expr, bodyRoot: GetOutermostOperationRoot(expr), rootInvocation, known, context, depth: 0);
    }

    private static IOperation GetOutermostOperationRoot(IOperation op)
    {
        var current = op;
        while (current.Parent is not null)
        {
            current = current.Parent;
        }

        return current;
    }

    private static bool SameOutermostOperationRoot(IOperation a, IOperation b) =>
        GetOutermostOperationRoot(a) == GetOutermostOperationRoot(b);

    private static bool IsUseReactiveVarOrWrapperInvocation(
        IOperation? expr,
        IOperation? bodyRoot,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        int depth)
    {
        if (depth > 5)
        {
            return false;
        }

        var unwrapped = UnwrapValueConversions(expr);
        if (unwrapped is ILocalReferenceOperation localRef && bodyRoot is not null)
        {
            var localWrites = new List<IOperation>();
            if (!TryCollectSimpleLocalWrites(bodyRoot, localRef.Local, localWrites) || localWrites.Count == 0)
            {
                return false;
            }

            foreach (var writeExpr in localWrites)
            {
                if (!IsUseReactiveVarOrWrapperInvocation(writeExpr, bodyRoot, rootInvocation, known, context, depth + 1))
                {
                    return false;
                }
            }

            return true;
        }

        if (unwrapped is not IInvocationOperation inv)
        {
            return false;
        }

        if (inv.TargetMethod.Name == "UseReactiveVar" && known.IsHookHost(inv.TargetMethod.ContainingType))
        {
            return true;
        }

        if (inv.TargetMethod.IsStatic ||
            !ShouldInspectHelperMethod(inv.TargetMethod, inv.Instance, scopeMethod: null) ||
            !known.IsReactiveVarType(inv.TargetMethod.ReturnType))
        {
            return false;
        }

        var definition = inv.TargetMethod.OriginalDefinition;
        var returnValues = new List<(IOperation Expr, IOperation BodyRoot)>();
        if (definition.MethodKind == MethodKind.LocalFunction)
        {
            var localFunc = FindEnclosingLocalFunctionOperation(inv, definition);
            if (localFunc?.Body is not null)
            {
                var temp = new List<IOperation>();
                CollectBodyReturnValues(localFunc.Body, temp);
                foreach (var r in temp)
                {
                    returnValues.Add((r, localFunc.Body));
                }
            }
        }
        else
        {
            var rootModel = rootInvocation.SemanticModel;
            foreach (var syntaxRef in BodyReferences(definition))
            {
                var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                var targetModel = GetSemanticModelForTree(context.Compilation, rootModel, syntaxRef.SyntaxTree);
                foreach (var bodyOp in GetOperationsForSyntax(syntax, targetModel, context.CancellationToken))
                {
                    var temp = new List<IOperation>();
                    CollectBodyReturnValues(bodyOp, temp);
                    foreach (var r in temp)
                    {
                        returnValues.Add((r, bodyOp));
                    }
                }
            }
        }

        if (returnValues.Count == 0)
        {
            return false;
        }

        foreach (var ret in returnValues)
        {
            if (!IsUseReactiveVarOrWrapperInvocation(ret.Expr, ret.BodyRoot, rootInvocation, known, context, depth + 1))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryCollectSimpleLocalWrites(IOperation node, ILocalSymbol target, List<IOperation> writes)
    {
        if (node is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return true;
        }

        if (node is IVariableDeclaratorOperation declarator &&
            SymbolEqualityComparer.Default.Equals(declarator.Symbol, target))
        {
            if (declarator.Initializer?.Value is { } initVal)
            {
                writes.Add(initVal);
            }
        }
        else if (node is IAssignmentOperation assignment and not IDeconstructionAssignmentOperation &&
                 UnwrapParentheses(assignment.Target) is ILocalReferenceOperation localTarget &&
                 SymbolEqualityComparer.Default.Equals(localTarget.Local, target))
        {
            if (assignment is not ISimpleAssignmentOperation)
            {
                return false;
            }

            writes.Add(assignment.Value);
        }
        else if (node is IDeconstructionAssignmentOperation deconstruction)
        {
            var pairs = new List<(IOperation TargetLeaf, IOperation ValueExpr)>();
            CollectDeconstructionPairs(deconstruction.Target, deconstruction.Value, pairs);
            foreach (var pair in pairs)
            {
                if (pair.TargetLeaf is ILocalReferenceOperation localLeaf &&
                    SymbolEqualityComparer.Default.Equals(localLeaf.Local, target))
                {
                    writes.Add(pair.ValueExpr);
                }
            }
        }
        else if (node is IIncrementOrDecrementOperation incDec &&
                 UnwrapParentheses(incDec.Target) is ILocalReferenceOperation incTarget &&
                 SymbolEqualityComparer.Default.Equals(incTarget.Local, target))
        {
            return false;
        }
        else if (node is IInvocationOperation call)
        {
            foreach (var arg in call.Arguments)
            {
                if (arg.Parameter is { RefKind: RefKind.Out or RefKind.Ref } &&
                    UnwrapDeconstructionTarget(arg.Value) is ILocalReferenceOperation refLocal &&
                    SymbolEqualityComparer.Default.Equals(refLocal.Local, target))
                {
                    return false;
                }
            }
        }

        foreach (var child in node.ChildOperations)
        {
            if (!TryCollectSimpleLocalWrites(child, target, writes))
            {
                return false;
            }
        }

        return true;
    }

    private static void CollectBodyReturnValues(IOperation bodyOp, List<IOperation> results)
    {
        if (bodyOp is IMethodBodyBaseOperation or IBlockOperation)
        {
            CollectReturnedExpressions(bodyOp, results);
        }
        else if (bodyOp is IReturnOperation { ReturnedValue: { } retVal })
        {
            results.Add(retVal);
        }
        else
        {
            results.Add(bodyOp);
        }
    }

    private static void CollectReturnedExpressions(IOperation node, List<IOperation> results)
    {
        if (node is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return;
        }

        if (node is IReturnOperation { ReturnedValue: { } returnedValue })
        {
            results.Add(returnedValue);
            return;
        }

        foreach (var child in node.ChildOperations)
        {
            CollectReturnedExpressions(child, results);
        }
    }

    private static IEnumerable<IOperation> GetOperationsForSyntax(SyntaxNode syntax, SemanticModel model, CancellationToken cancellationToken)
    {
        if (model.GetOperation(syntax, cancellationToken) is { } direct)
        {
            yield return direct;
            yield break;
        }

        foreach (var child in syntax.ChildNodes())
        {
            foreach (var childOp in GetOperationsForSyntax(child, model, cancellationToken))
            {
                yield return childOp;
            }
        }
    }

    private static void TryAnalyzeReferencedMethod(
        IMethodSymbol method,
        IOperation callSiteOperation,
        IOperation? instance,
        Location reportLocation,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        List<CapturePath> dependencyPaths,
        HashSet<CapturePath> reportedPaths,
        HashSet<IMethodSymbol> visitedMethods,
        HashSet<ILocalSymbol> visitedLocals,
        HashSet<ISymbol> visitedMembers,
        OperationAnalysisContext context,
        bool staleComponentParameters = false)
    {
        if (instance is not (null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }))
        {
            return;
        }

        var definition = method.OriginalDefinition;
        if (!visitedMethods.Add(definition))
        {
            return;
        }

        if (definition.MethodKind == MethodKind.LocalFunction)
        {
            var localFuncOp = FindEnclosingLocalFunctionOperation(callSiteOperation, definition);
            if (localFuncOp?.Body is not null)
            {
                WalkOperation(
                    localFuncOp.Body,
                    definition,
                    reportLocation,
                    outerSubstitutions,
                    rootInvocation,
                    lifecycle,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    visitedLocals,
                    visitedMembers,
                    context,
                    staleComponentParameters);
            }

            return;
        }

        var rootModel = rootInvocation.SemanticModel;
        if (!definition.IsAbstract && !definition.IsImplicitlyDeclared)
        {
            foreach (var syntaxRef in BodyReferences(definition))
            {
                var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                var targetModel = GetSemanticModelForTree(context.Compilation, rootModel, syntaxRef.SyntaxTree);
                foreach (var bodyOp in GetOperationsForSyntax(syntax, targetModel, context.CancellationToken))
                {
                    WalkOperation(
                        bodyOp,
                        definition,
                        reportLocation,
                        outerSubstitutions,
                        rootInvocation,
                        lifecycle,
                        known,
                        dependencyPaths,
                        reportedPaths,
                        visitedMethods,
                        visitedLocals,
                        visitedMembers,
                        context,
                        staleComponentParameters);
                }
            }
        }

        if (definition.IsAbstract || definition.IsVirtual || definition.IsOverride)
        {
            var receiverType = instance?.Type as INamedTypeSymbol ?? context.ContainingSymbol?.ContainingType;
            if (receiverType is not null)
            {
                foreach (var overrideMethod in known.GetOverridingMethods(definition, receiverType))
                {
                    var overrideDef = overrideMethod.OriginalDefinition;
                    if (!visitedMethods.Add(overrideDef) || overrideDef.IsAbstract || overrideDef.IsImplicitlyDeclared)
                    {
                        continue;
                    }

                    var overrideSymbol = overrideDef.AssociatedSymbol ?? overrideDef;
                    var overrideReportLoc = overrideSymbol.Locations.FirstOrDefault(static l => l.IsInSource) ?? reportLocation;
                    var overrideReportedPaths = new HashSet<CapturePath>(reportedPaths);

                    foreach (var syntaxRef in BodyReferences(overrideDef))
                    {
                        var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                        var targetModel = GetSemanticModelForTree(context.Compilation, rootModel, syntaxRef.SyntaxTree);
                        foreach (var bodyOp in GetOperationsForSyntax(syntax, targetModel, context.CancellationToken))
                        {
                            WalkOperation(
                                bodyOp,
                                overrideDef,
                                overrideReportLoc,
                                outerSubstitutions,
                                rootInvocation,
                                lifecycle,
                                known,
                                dependencyPaths,
                                overrideReportedPaths,
                                visitedMethods,
                                visitedLocals,
                                visitedMembers,
                                context,
                                staleComponentParameters);
                        }
                    }
                }
            }
        }
    }

    private static SemanticModel GetSemanticModelForTree(Compilation compilation, SemanticModel? hintModel, SyntaxTree tree)
    {
        if (hintModel is not null && hintModel.SyntaxTree == tree)
        {
            return hintModel;
        }

#pragma warning disable RS1030 // Partial components and base/derived components span syntax trees within the compilation.
        return compilation.GetSemanticModel(tree);
#pragma warning restore RS1030
    }

    private static ILocalFunctionOperation? FindEnclosingLocalFunctionOperation(IOperation start, IMethodSymbol targetLocalFunction)
    {
        IOperation? outermostRoot = null;
        for (var current = start.Parent; current is not null; current = current.Parent)
        {
            outermostRoot = current;
        }

        return outermostRoot is null ? null : SearchLocalFunction(outermostRoot, targetLocalFunction);
    }

    private static ILocalFunctionOperation? SearchLocalFunction(IOperation node, IMethodSymbol target)
    {
        if (node is ILocalFunctionOperation localFunc &&
            SymbolEqualityComparer.Default.Equals(localFunc.Symbol.OriginalDefinition, target))
        {
            return localFunc;
        }

        foreach (var child in node.ChildOperations)
        {
            var found = SearchLocalFunction(child, target);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static bool IsPureWriteOrStatementCounter(IOperation operation)
    {
        var parent = UnwrapParenthesesParent(operation);
        if (parent is ISimpleAssignmentOperation assignment &&
            UnwrapParentheses(assignment.Target) == operation &&
            assignment.Parent is IExpressionStatementOperation)
        {
            return true;
        }

        if (parent is IIncrementOrDecrementOperation incDec &&
            UnwrapParentheses(incDec.Target) == operation &&
            incDec.Parent is IExpressionStatementOperation)
        {
            return true;
        }

        return false;
    }

    private static bool IsPrefixOfLargerMemberChain(IOperation operation)
    {
        var current = operation;
        while (current.Parent is IParenthesizedOperation parenthesized)
        {
            current = parenthesized;
        }

        var parent = current.Parent;
        if (parent is IFieldReferenceOperation fieldParent &&
            !fieldParent.Field.IsStatic &&
            UnwrapParentheses(fieldParent.Instance) == operation)
        {
            return true;
        }

        if (parent is IPropertyReferenceOperation propParent &&
            !propParent.Property.IsStatic &&
            !propParent.Property.IsIndexer &&
            propParent.Arguments.IsEmpty &&
            UnwrapParentheses(propParent.Instance) == operation)
        {
            return true;
        }

        if (parent is IConditionalAccessOperation conditionalAccess &&
            UnwrapParentheses(conditionalAccess.Operation) == operation &&
            StartsWithMemberAccessOnConditionalReceiver(conditionalAccess))
        {
            return true;
        }

        return false;
    }

    private static bool StartsWithMemberAccessOnConditionalReceiver(IConditionalAccessOperation conditionalAccess)
    {
        return ContainsMemberAccessDirectlyOnConditionalInstance(conditionalAccess.WhenNotNull, conditionalAccess);
    }

    private static bool ContainsMemberAccessDirectlyOnConditionalInstance(IOperation? node, IConditionalAccessOperation targetConditional)
    {
        if (node is null)
        {
            return false;
        }

        if (node is IFieldReferenceOperation fieldRef &&
            !fieldRef.Field.IsStatic &&
            IsConditionalInstanceOf(fieldRef.Instance, targetConditional))
        {
            return true;
        }

        if (node is IPropertyReferenceOperation propRef &&
            !propRef.Property.IsStatic &&
            !propRef.Property.IsIndexer &&
            propRef.Arguments.IsEmpty &&
            IsConditionalInstanceOf(propRef.Instance, targetConditional))
        {
            return true;
        }

        foreach (var child in node.ChildOperations)
        {
            // Do not cross into a nested conditional access's WhenNotNull unless its Operation is what binds targetConditional.
            if (ContainsMemberAccessDirectlyOnConditionalInstance(child, targetConditional))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsConditionalInstanceOf(IOperation? instance, IConditionalAccessOperation targetConditional)
    {
        var unwrapped = UnwrapParentheses(instance);
        if (unwrapped is not IConditionalAccessInstanceOperation condInstance)
        {
            return false;
        }

        return FindEnclosingConditionalAccess(condInstance) == targetConditional;
    }

    private static IConditionalAccessOperation? FindEnclosingConditionalAccess(IConditionalAccessInstanceOperation condInstance)
    {
        for (var parent = condInstance.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IConditionalAccessOperation conditionalAccess)
            {
                return conditionalAccess;
            }
        }

        return null;
    }

    private static bool TryExtractMemberChain(
        IOperation operation,
        IMethodSymbol? scopeMethod,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        Compilation compilation,
        out ImmutableArray<ISymbol> chain,
        out Location location,
        out bool fromParameterView,
        CancellationToken cancellationToken)
    {
        chain = default;
        location = operation.Syntax.GetLocation();
        fromParameterView = false;

        var reversed = new List<ISymbol>(capacity: 4);
        IOperation? current = UnwrapParentheses(operation);
        IConditionalAccessOperation? outermostConditional = null;
        HashSet<ILocalSymbol>? expandedLocals = null;
        HashSet<IParameterSymbol>? expandedParams = null;

        while (current is not null)
        {
            switch (current)
            {
                case IInvocationOperation pvInvocation when
                    pvInvocation.TargetMethod.Name == "GetValueOrDefault" &&
                    (pvInvocation.Arguments.Length == 1 ||
                     (pvInvocation.Arguments.Length == 2 && pvInvocation.Arguments[1].Value.ConstantValue.HasValue)) &&
                    TryMatchParameterViewLookup(pvInvocation, GetEnclosingComponentType(rootInvocation), out var pvLookupProp) &&
                    pvLookupProp is not null:
                    reversed.Add(pvLookupProp);
                    fromParameterView = true;
                    current = null;
                    break;

                case ILocalReferenceOperation localRef:
                    if (localRef.Local.IsConst)
                    {
                        return false;
                    }

                    if (scopeMethod is not null && IsDeclaredWithin(localRef.Local, scopeMethod))
                    {
                        return false;
                    }

                    if (!localRef.Local.IsRef &&
                        TryGetSingleParameterViewOutProperty(
                            localRef.Local,
                            GetEnclosingComponentType(rootInvocation),
                            rootInvocation.SemanticModel,
                            compilation,
                            out var pvOutProp,
                            cancellationToken) &&
                        pvOutProp is not null)
                    {
                        reversed.Add(pvOutProp);
                        fromParameterView = true;
                        current = null;
                        break;
                    }

                    if (!localRef.Local.IsRef &&
                        !SameEnclosingMember(localRef.Local, rootInvocation) &&
                        (expandedLocals ??= new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default)).Add(localRef.Local) &&
                        expandedLocals.Count <= 8 &&
                        TryGetSingleAssignedLocalExpression(localRef.Local, rootInvocation.SemanticModel, compilation, out var singleRhs, cancellationToken) &&
                        singleRhs is not null)
                    {
                        current = UnwrapValueConversions(singleRhs);
                        continue;
                    }

                    reversed.Add(localRef.Local);
                    current = null;
                    break;

                case IParameterReferenceOperation paramRef:
                    if (scopeMethod is not null && IsDeclaredWithin(paramRef.Parameter, scopeMethod))
                    {
                        return false;
                    }

                    if (parameterSubstitutions is not null &&
                        parameterSubstitutions.TryGetValue(paramRef.Parameter.OriginalDefinition, out var substitutedArg) &&
                        (expandedParams ??= new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default)).Add(paramRef.Parameter.OriginalDefinition) &&
                        expandedParams.Count <= 8)
                    {
                        current = UnwrapValueConversions(substitutedArg);
                        continue;
                    }

                    if (paramRef.Parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.PropertySet, AssociatedSymbol: IPropertySymbol setterProp } &&
                        !setterProp.IsStatic &&
                        !setterProp.IsIndexer &&
                        setterProp.Parameters.IsEmpty)
                    {
                        reversed.Add(setterProp);
                        current = null;
                        break;
                    }

                    reversed.Add(paramRef.Parameter);
                    current = null;
                    break;

                case IFieldReferenceOperation fieldRef:
                    if (fieldRef.Field.IsStatic || fieldRef.Field.IsConst)
                    {
                        return false;
                    }

                    reversed.Add(fieldRef.Field);
                    var fieldInstance = UnwrapParentheses(fieldRef.Instance);
                    if (fieldInstance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
                    {
                        current = null;
                    }
                    else if (fieldInstance is IConditionalAccessInstanceOperation fieldCondInstance)
                    {
                        var enclosingCond = FindEnclosingConditionalAccess(fieldCondInstance);
                        if (enclosingCond is null)
                        {
                            return false;
                        }

                        outermostConditional = enclosingCond;
                        current = UnwrapParentheses(enclosingCond.Operation);
                    }
                    else if (fieldInstance is not null and not IInstanceReferenceOperation)
                    {
                        current = fieldInstance;
                    }
                    else
                    {
                        return false;
                    }

                    break;

                case IPropertyReferenceOperation propRef:
                    if (propRef.Property.IsStatic || propRef.Property.IsIndexer || !propRef.Arguments.IsEmpty)
                    {
                        return false;
                    }

                    reversed.Add(propRef.Property);
                    var propInstance = UnwrapParentheses(propRef.Instance);
                    if (propInstance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
                    {
                        current = null;
                    }
                    else if (propInstance is IConditionalAccessInstanceOperation propCondInstance)
                    {
                        var enclosingCond = FindEnclosingConditionalAccess(propCondInstance);
                        if (enclosingCond is null)
                        {
                            return false;
                        }

                        outermostConditional = enclosingCond;
                        current = UnwrapParentheses(enclosingCond.Operation);
                    }
                    else if (propInstance is not null and not IInstanceReferenceOperation)
                    {
                        current = propInstance;
                    }
                    else
                    {
                        return false;
                    }

                    break;

                default:
                    return false;
            }
        }

        if (reversed.Count == 0)
        {
            return false;
        }

        reversed.Reverse();
        chain = reversed.ToImmutableArray();
        if (outermostConditional is not null)
        {
            location = outermostConditional.Syntax.GetLocation();
        }

        return true;
    }

    private static INamedTypeSymbol? GetEnclosingComponentType(IInvocationOperation rootInvocation) =>
        rootInvocation.SemanticModel?.GetEnclosingSymbol(rootInvocation.Syntax.SpanStart)?.ContainingType;

    private static bool IsComponentParameterSymbol(ISymbol symbol)
    {
        if (symbol is not IPropertySymbol prop)
        {
            return false;
        }

        for (var current = prop; current is not null; current = current.OverriddenProperty)
        {
            foreach (var attr in current.GetAttributes())
            {
                if (attr.AttributeClass is { Name: "ParameterAttribute" or "CascadingParameterAttribute" } attrClass &&
                    attrClass.ContainingNamespace?.ToDisplayString() == "Microsoft.AspNetCore.Components")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryMatchParameterViewLookup(
        IInvocationOperation call,
        INamedTypeSymbol? componentType,
        out IPropertySymbol? matchedProperty)
    {
        matchedProperty = null;
        if (call.TargetMethod.Name is not ("TryGetValue" or "GetValueOrDefault") ||
            call.TargetMethod.ContainingType is not { Name: "ParameterView" } containing ||
            containing.ContainingNamespace?.ToDisplayString() != "Microsoft.AspNetCore.Components" ||
            call.Arguments.IsEmpty)
        {
            return false;
        }

        IArgumentOperation? keyArg = null;
        foreach (var arg in call.Arguments)
        {
            if ((arg.Parameter?.Ordinal ?? 0) == 0)
            {
                keyArg = arg;
                break;
            }
        }

        if (keyArg?.Value.ConstantValue is not { HasValue: true, Value: string keyName } ||
            string.IsNullOrEmpty(keyName))
        {
            return false;
        }

        var callContainingType = call.SemanticModel?.GetEnclosingSymbol(call.Syntax.SpanStart)?.ContainingType;
        matchedProperty = FindComponentParameterByName(callContainingType, keyName) ??
                          (SymbolEqualityComparer.Default.Equals(callContainingType, componentType)
                              ? null
                              : FindComponentParameterByName(componentType, keyName));
        return matchedProperty is not null;
    }

    private static IPropertySymbol? FindComponentParameterByName(INamedTypeSymbol? startType, string keyName)
    {
        IPropertySymbol? caseInsensitiveMatch = null;
        for (var current = startType;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is IPropertySymbol { IsStatic: false, IsIndexer: false } prop &&
                    IsComponentParameterSymbol(prop))
                {
                    if (string.Equals(prop.Name, keyName, StringComparison.Ordinal))
                    {
                        return prop;
                    }

                    if (caseInsensitiveMatch is null && string.Equals(prop.Name, keyName, StringComparison.OrdinalIgnoreCase))
                    {
                        caseInsensitiveMatch = prop;
                    }
                }
            }
        }

        return caseInsensitiveMatch;
    }

    private static bool TryGetSingleParameterViewOutProperty(
        ILocalSymbol local,
        INamedTypeSymbol? componentType,
        SemanticModel? hintModel,
        Compilation compilation,
        out IPropertySymbol? matchedProperty,
        CancellationToken cancellationToken)
    {
        matchedProperty = null;
        if (local.IsRef || BodyReferences(local).IsEmpty)
        {
            return false;
        }

        var declSyntax = BodyReferences(local)[0].GetSyntax(cancellationToken);
        var model = GetSemanticModelForTree(compilation, hintModel, declSyntax.SyntaxTree);
        SyntaxNode rootSyntax = declSyntax;
        while (rootSyntax.Parent is not null &&
               rootSyntax is not (AccessorDeclarationSyntax or BaseMethodDeclarationSyntax) &&
               rootSyntax.Parent.GetType().Name is not ("ClassDeclarationSyntax" or "StructDeclarationSyntax" or "RecordDeclarationSyntax" or "CompilationUnitSyntax" or "NamespaceDeclarationSyntax" or "FileScopedNamespaceDeclarationSyntax"))
        {
            rootSyntax = rootSyntax.Parent;
        }

        IPropertySymbol? found = null;
        var outCount = 0;
        foreach (var op in GetOperationsForSyntax(rootSyntax, model, cancellationToken))
        {
            if (!ScanParameterViewOutWrites(op, local, componentType, ref found, ref outCount))
            {
                return false;
            }
        }

        if (outCount == 1 && found is not null)
        {
            matchedProperty = found;
            return true;
        }

        return false;
    }

    private static bool ScanParameterViewOutWrites(
        IOperation node,
        ILocalSymbol target,
        INamedTypeSymbol? componentType,
        ref IPropertySymbol? foundProperty,
        ref int outWriteCount)
    {
        if (node is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return true;
        }

        if (node is IVariableDeclaratorOperation declarator &&
            SymbolEqualityComparer.Default.Equals(declarator.Symbol, target) &&
            declarator.Initializer?.Value is not null)
        {
            return false;
        }

        if (node is IAssignmentOperation assignment and not IDeconstructionAssignmentOperation &&
            UnwrapParentheses(assignment.Target) is ILocalReferenceOperation localTarget &&
            SymbolEqualityComparer.Default.Equals(localTarget.Local, target))
        {
            return false;
        }

        if (node is IDeconstructionAssignmentOperation deconstruction)
        {
            var pairs = new List<(IOperation TargetLeaf, IOperation ValueExpr)>();
            CollectDeconstructionPairs(deconstruction.Target, deconstruction.Value, pairs);
            foreach (var pair in pairs)
            {
                if (pair.TargetLeaf is ILocalReferenceOperation localLeaf &&
                    SymbolEqualityComparer.Default.Equals(localLeaf.Local, target))
                {
                    return false;
                }
            }
        }

        if (node is IIncrementOrDecrementOperation incDec &&
            UnwrapParentheses(incDec.Target) is ILocalReferenceOperation incTarget &&
            SymbolEqualityComparer.Default.Equals(incTarget.Local, target))
        {
            return false;
        }

        if (node is IInvocationOperation call)
        {
            foreach (var arg in call.Arguments)
            {
                if (arg.Parameter is { RefKind: RefKind.Out or RefKind.Ref } &&
                    UnwrapDeconstructionTarget(arg.Value) is ILocalReferenceOperation refLocal &&
                    SymbolEqualityComparer.Default.Equals(refLocal.Local, target))
                {
                    if (arg.Parameter.RefKind == RefKind.Out &&
                        call.TargetMethod.Name == "TryGetValue" &&
                        TryMatchParameterViewLookup(call, componentType, out var prop) &&
                        prop is not null)
                    {
                        foundProperty = prop;
                        outWriteCount++;
                    }
                    else
                    {
                        return false;
                    }
                }
            }
        }

        foreach (var child in node.ChildOperations)
        {
            if (!ScanParameterViewOutWrites(child, target, componentType, ref foundProperty, ref outWriteCount))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDeclaredWithin(ISymbol symbol, IMethodSymbol scopeMethod)
    {
        if (SymbolEqualityComparer.Default.Equals(symbol, scopeMethod))
        {
            return true;
        }

        for (var current = symbol.ContainingSymbol;
             current is not null and not INamedTypeSymbol and not INamespaceSymbol;
             current = current.ContainingSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(current, scopeMethod))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSatisfiedByDependencies(
        ImmutableArray<ISymbol> capturedChain,
        List<CapturePath> dependencies,
        IInvocationOperation rootInvocation,
        Compilation compilation,
        KnownSymbols known,
        int depth,
        CancellationToken cancellationToken)
    {
        if (dependencies.Count == 0)
        {
            return false;
        }

        foreach (var dep in dependencies)
        {
            if (dep.Symbols.Length > capturedChain.Length || !IsPrefixMatch(dep.Symbols, capturedChain))
            {
                continue;
            }

            // A dependency prefix ending on a stable reactive/table/status object (e.g. dependencies: search or
            // dependencies: Todos) never changes reference equality when its snapshot properties (search.Value,
            // Todos.IsSynced) change; require the snapshot member path itself. Value-equal structs whose inspected
            // member only changes when the struct value changes (EventCallback.HasDelegate, CancellationToken.CanBeCanceled;
            // NOT CancellationToken.IsCancellationRequested) remain satisfied by the struct prefix.
            if (dep.Symbols.Length < capturedChain.Length &&
                known.EndsOnDirectOnlyExemptObject(dep.Symbols) &&
                !known.IsValueEqualStructMemberCoveredByPrefix(dep.Symbols, capturedChain))
            {
                continue;
            }

            return true;
        }

        if (depth < 6 &&
            capturedChain.Length > 0 &&
            capturedChain[0] is ILocalSymbol local &&
            TryGetSingleAssignedLocalExpression(local, rootInvocation.SemanticModel, compilation, out var rhs, cancellationToken) &&
            rhs is not null)
        {
            var unwrappedRhs = UnwrapValueConversions(rhs);
            if (unwrappedRhs is not null && TryExtractMemberChain(unwrappedRhs, scopeMethod: null, parameterSubstitutions: null, rootInvocation, known, compilation, out var aliasChain, out _, out _, cancellationToken))
            {
                var builder = ImmutableArray.CreateBuilder<ISymbol>(aliasChain.Length + capturedChain.Length - 1);
                builder.AddRange(aliasChain);
                for (var i = 1; i < capturedChain.Length; i++)
                {
                    builder.Add(capturedChain[i]);
                }

                return IsSatisfiedByDependencies(builder.ToImmutable(), dependencies, rootInvocation, compilation, known, depth + 1, cancellationToken);
            }

            if (capturedChain.Length == 1 && unwrappedRhs is not null && IsPureDeterministicExpression(unwrappedRhs, GetEnclosingComponentType(rootInvocation)))
            {
                var innerCandidates = new HashSet<CapturePath>();
                CollectCandidateChainsInExpression(unwrappedRhs, rootInvocation, known, compilation, innerCandidates, cancellationToken);
                if (innerCandidates.Count > 0)
                {
                    foreach (var candidate in innerCandidates)
                    {
                        if (!IsSatisfiedByDependencies(candidate.Symbols, dependencies, rootInvocation, compilation, known, depth + 1, cancellationToken))
                        {
                            return false;
                        }
                    }

                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryGetSingleAssignedLocalExpression(
        ILocalSymbol local,
        SemanticModel? hintModel,
        Compilation compilation,
        out IOperation? singleExpression,
        CancellationToken cancellationToken)
    {
        singleExpression = null;
        if (local.IsRef || BodyReferences(local).IsEmpty)
        {
            return false;
        }

        var declSyntax = BodyReferences(local)[0].GetSyntax(cancellationToken);
        var model = GetSemanticModelForTree(compilation, hintModel, declSyntax.SyntaxTree);
        SyntaxNode rootSyntax = declSyntax;
        while (rootSyntax.Parent is not null &&
               rootSyntax is not (AccessorDeclarationSyntax or BaseMethodDeclarationSyntax) &&
               rootSyntax.Parent.GetType().Name is not ("ClassDeclarationSyntax" or "StructDeclarationSyntax" or "RecordDeclarationSyntax" or "CompilationUnitSyntax" or "NamespaceDeclarationSyntax" or "FileScopedNamespaceDeclarationSyntax"))
        {
            rootSyntax = rootSyntax.Parent;
        }

        var writes = new List<IOperation>();
        foreach (var op in GetOperationsForSyntax(rootSyntax, model, cancellationToken))
        {
            if (!TryCollectSimpleLocalWrites(op, local, writes))
            {
                return false;
            }
        }

        if (writes.Count != 1)
        {
            return false;
        }

        singleExpression = writes[0];
        return true;
    }

    private static bool IsPureDeterministicExpression(IOperation operation, INamedTypeSymbol? componentType)
    {
        if (operation is IInvocationOperation pvCall &&
            TryMatchParameterViewLookup(pvCall, componentType, out var pvProp) &&
            pvProp is not null)
        {
            return pvCall.TargetMethod.Name != "GetValueOrDefault" ||
                   pvCall.Arguments.Length != 2 ||
                   IsPureDeterministicExpression(pvCall.Arguments[1].Value, componentType);
        }

        if (operation is IInvocationOperation or IObjectCreationOperation or IDynamicInvocationOperation or IAwaitOperation)
        {
            return false;
        }

        foreach (var child in operation.ChildOperations)
        {
            if (!IsPureDeterministicExpression(child, componentType))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPrefixMatch(ImmutableArray<ISymbol> prefix, ImmutableArray<ISymbol> full)
    {
        for (var i = 0; i < prefix.Length; i++)
        {
            if (!AreEquivalentMemberSymbols(prefix[i], full[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static ISymbol CanonicalizeMemberSymbol(ISymbol symbol)
    {
        if (symbol is IFieldSymbol { AssociatedSymbol: IEventSymbol assocEvent })
        {
            return GetRootEventDefinition(assocEvent);
        }

        if (symbol is IEventSymbol ev)
        {
            return GetRootEventDefinition(ev);
        }

        if (symbol is IPropertySymbol prop)
        {
            return GetRootPropertyDefinition(prop);
        }

        return symbol.OriginalDefinition;
    }

    private static bool AreEquivalentMemberSymbols(ISymbol left, ISymbol right)
    {
        if (SymbolEqualityComparer.Default.Equals(left, right))
        {
            return true;
        }

        return SymbolEqualityComparer.Default.Equals(CanonicalizeMemberSymbol(left), CanonicalizeMemberSymbol(right));
    }

    private static IPropertySymbol GetRootPropertyDefinition(IPropertySymbol property)
    {
        var current = property;
        while (current.OverriddenProperty is not null)
        {
            current = current.OverriddenProperty;
        }

        return current.OriginalDefinition;
    }

    private static IEventSymbol GetRootEventDefinition(IEventSymbol eventSymbol)
    {
        var current = eventSymbol;
        while (current.OverriddenEvent is not null)
        {
            current = current.OverriddenEvent;
        }

        return current.OriginalDefinition;
    }

    private static IOperation? UnwrapValueConversions(IOperation? operation)
    {
        var current = operation;
        while (current is not null)
        {
            switch (current)
            {
                case IConversionOperation conversion:
                    current = conversion.Operand;
                    break;
                case IParenthesizedOperation parenthesized:
                    current = parenthesized.Operand;
                    break;
                default:
                    return current;
            }
        }

        return null;
    }

    private static IOperation? UnwrapParentheses(IOperation? operation)
    {
        var current = operation;
        while (current is IParenthesizedOperation parenthesized)
        {
            current = parenthesized.Operand;
        }

        return current;
    }

    private static IOperation? UnwrapParenthesesParent(IOperation operation)
    {
        var current = operation;
        while (current.Parent is IParenthesizedOperation parenthesized)
        {
            current = parenthesized;
        }

        return current.Parent;
    }

    private readonly struct CapturePath : IEquatable<CapturePath>
    {
        public CapturePath(ImmutableArray<ISymbol> symbols)
        {
            Symbols = symbols;
        }

        public ImmutableArray<ISymbol> Symbols { get; }

        public string DisplayName => Symbols.Length == 1
            ? Symbols[0].Name
            : string.Join(".", Symbols.Select(static s => s.Name));

        public bool Equals(CapturePath other)
        {
            if (Symbols.Length != other.Symbols.Length)
            {
                return false;
            }

            for (var i = 0; i < Symbols.Length; i++)
            {
                if (!AreEquivalentMemberSymbols(Symbols[i], other.Symbols[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is CapturePath other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = 17;
                foreach (var symbol in Symbols)
                {
                    var canonical = CanonicalizeMemberSymbol(symbol);
                    hash = (hash * 31) + SymbolEqualityComparer.Default.GetHashCode(canonical);
                }

                return hash;
            }
        }
    }

    private sealed class KnownSymbols
    {
        private static readonly string[] DirectOnlyExemptMetadataNames =
        [
            "LiveSet.ILiveTable`2",
            "LiveSet.ILiveCollection`2",
            "LiveSet.ILiveCollectionLease`2",
            "LiveSet.ILiveCollectionSource`2",
            "LiveSet.ILiveStatus",
            "LiveSet.LiveStream`2",
            "LiveSet.ReactiveVar`1",
            "LiveSet.LiveOrder`1",
            "System.IObservable`1",
            "DynamicData.ISourceCache`2",
            "DynamicData.IObservableCache`2",
            "DynamicData.ISourceList`1",
            "DynamicData.IObservableList`1",
            "System.Collections.Generic.IComparer`1",
            "System.Collections.Generic.IEqualityComparer`1",
            "System.Collections.IComparer",
            "System.Collections.IEqualityComparer",
            "System.Delegate",
            "System.MulticastDelegate",
            "Microsoft.AspNetCore.Components.EventCallback",
            "Microsoft.AspNetCore.Components.EventCallback`1",
            "System.Threading.CancellationToken",
        ];

        private static readonly string[] LiveStreamPropertyMetadataNames =
        [
            "System.IObservable`1",
            "LiveSet.LiveStream`2",
            "LiveSet.ReactiveVar`1",
        ];

        private static readonly string[] LocalBuilderInspectMetadataNames =
        [
            "LiveSet.ILiveTable`2",
            "LiveSet.ILiveCollection`2",
            "LiveSet.ILiveCollectionLease`2",
            "LiveSet.ILiveCollectionSource`2",
            "LiveSet.ILiveStatus",
            "LiveSet.LiveStream`2",
            "LiveSet.ReactiveVar`1",
            "LiveSet.LiveOrder`1",
            "System.IObservable`1",
            "DynamicData.ISourceCache`2",
            "DynamicData.IObservableCache`2",
            "DynamicData.ISourceList`1",
            "DynamicData.IObservableList`1",
            "System.Collections.Generic.IComparer`1",
            "System.Collections.Generic.IEqualityComparer`1",
            "System.Collections.IComparer",
            "System.Collections.IEqualityComparer",
        ];

        private static readonly string[] AmbientServiceMetadataNames =
        [
            "Microsoft.Extensions.Logging.ILogger",
            "Microsoft.Extensions.Logging.ILogger`1",
            "System.IServiceProvider",
            "Microsoft.Extensions.DependencyInjection.IServiceScope",
            "Microsoft.Extensions.DependencyInjection.AsyncServiceScope",
        ];

        private readonly INamedTypeSymbol? _liveComponentBase;
        private readonly INamedTypeSymbol? _liveBinder;
        private readonly INamedTypeSymbol? _iComponent;
        private readonly INamedTypeSymbol? _parameterView;
        private readonly INamedTypeSymbol? _injectAttribute;
        private readonly INamedTypeSymbol? _reactiveVar;
        private readonly INamedTypeSymbol? _cancellationToken;
        private readonly INamedTypeSymbol? _eventCallback;
        private readonly INamedTypeSymbol? _eventCallbackGeneric;
        private readonly INamedTypeSymbol? _tupleStatic;
        private readonly INamedTypeSymbol? _valueTupleStatic;
        private readonly ImmutableHashSet<ISymbol> _directOnlyExemptTypes;
        private readonly ImmutableHashSet<ISymbol> _liveStreamPropertyTypes;
        private readonly ImmutableHashSet<ISymbol> _localBuilderTypes;
        private readonly ImmutableHashSet<ISymbol> _ambientServiceTypes;
        private readonly ImmutableArray<INamedTypeSymbol> _sourceTypes;

        private KnownSymbols(
            INamedTypeSymbol? liveComponentBase,
            INamedTypeSymbol? liveBinder,
            INamedTypeSymbol? iComponent,
            INamedTypeSymbol? parameterView,
            INamedTypeSymbol? injectAttribute,
            INamedTypeSymbol? reactiveVar,
            INamedTypeSymbol? cancellationToken,
            INamedTypeSymbol? eventCallback,
            INamedTypeSymbol? eventCallbackGeneric,
            INamedTypeSymbol? tupleStatic,
            INamedTypeSymbol? valueTupleStatic,
            ImmutableHashSet<ISymbol> directOnlyExemptTypes,
            ImmutableHashSet<ISymbol> liveStreamPropertyTypes,
            ImmutableHashSet<ISymbol> localBuilderTypes,
            ImmutableHashSet<ISymbol> ambientServiceTypes,
            ImmutableArray<INamedTypeSymbol> sourceTypes)
        {
            _liveComponentBase = liveComponentBase;
            _liveBinder = liveBinder;
            _iComponent = iComponent;
            _parameterView = parameterView;
            _injectAttribute = injectAttribute;
            _reactiveVar = reactiveVar;
            _cancellationToken = cancellationToken;
            _eventCallback = eventCallback;
            _eventCallbackGeneric = eventCallbackGeneric;
            _tupleStatic = tupleStatic;
            _valueTupleStatic = valueTupleStatic;
            _directOnlyExemptTypes = directOnlyExemptTypes;
            _liveStreamPropertyTypes = liveStreamPropertyTypes;
            _localBuilderTypes = localBuilderTypes;
            _ambientServiceTypes = ambientServiceTypes;
            _sourceTypes = sourceTypes;
        }

        public static KnownSymbols? TryCreate(Compilation compilation)
        {
            var liveComponentBase = compilation.GetTypeByMetadataName("LiveSet.Blazor.LiveComponentBase");
            var liveBinder = compilation.GetTypeByMetadataName("LiveSet.Blazor.LiveBinder");
            if (liveComponentBase is null && liveBinder is null)
            {
                return null;
            }

            var sourceTypes = ImmutableArray.CreateBuilder<INamedTypeSymbol>();
            CollectSourceTypes(compilation.GlobalNamespace, sourceTypes);

            return new KnownSymbols(
                liveComponentBase,
                liveBinder,
                compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.IComponent"),
                compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.ParameterView"),
                compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.InjectAttribute"),
                compilation.GetTypeByMetadataName("LiveSet.ReactiveVar`1")?.OriginalDefinition,
                compilation.GetTypeByMetadataName("System.Threading.CancellationToken"),
                compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.EventCallback"),
                compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.EventCallback`1")?.OriginalDefinition,
                compilation.GetTypeByMetadataName("System.Tuple"),
                compilation.GetTypeByMetadataName("System.ValueTuple"),
                ResolveTypeSet(compilation, DirectOnlyExemptMetadataNames),
                ResolveTypeSet(compilation, LiveStreamPropertyMetadataNames),
                ResolveTypeSet(compilation, LocalBuilderInspectMetadataNames),
                ResolveTypeSet(compilation, AmbientServiceMetadataNames),
                sourceTypes.ToImmutable());
        }

        private static void CollectSourceTypes(INamespaceSymbol ns, ImmutableArray<INamedTypeSymbol>.Builder results)
        {
            foreach (var type in ns.GetTypeMembers())
            {
                CollectNestedSourceTypes(type, results);
            }

            foreach (var childNs in ns.GetNamespaceMembers())
            {
                CollectSourceTypes(childNs, results);
            }
        }

        private static void CollectNestedSourceTypes(INamedTypeSymbol type, ImmutableArray<INamedTypeSymbol>.Builder results)
        {
            if (!BodyReferences(type).IsEmpty)
            {
                results.Add(type.OriginalDefinition);
            }

            foreach (var nested in type.GetTypeMembers())
            {
                CollectNestedSourceTypes(nested, results);
            }
        }

        public List<INamedTypeSymbol> GetStrictlyDerivedTypes(INamedTypeSymbol baseType)
        {
            var baseDef = baseType.OriginalDefinition;
            var results = new List<INamedTypeSymbol>();
            foreach (var candidate in _sourceTypes)
            {
                if (SymbolEqualityComparer.Default.Equals(candidate, baseDef))
                {
                    continue;
                }

                for (var current = candidate.BaseType; current is not null; current = current.BaseType)
                {
                    if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseDef))
                    {
                        results.Add(candidate);
                        break;
                    }
                }
            }

            return results;
        }

        public List<IMethodSymbol> GetOverridingMethods(IMethodSymbol baseMethod, INamedTypeSymbol receiverType)
        {
            var targetRoot = GetRootMethodDefinition(baseMethod);
            var derivedTypes = GetStrictlyDerivedTypes(receiverType);
            var results = new List<IMethodSymbol>();
            foreach (var derived in derivedTypes)
            {
                foreach (var member in derived.GetMembers())
                {
                    if (member is IMethodSymbol candidate &&
                        candidate.IsOverride &&
                        SymbolEqualityComparer.Default.Equals(GetRootMethodDefinition(candidate), targetRoot))
                    {
                        results.Add(candidate.OriginalDefinition);
                    }
                }
            }

            return results;
        }

        public static IMethodSymbol ExtractRootMethodDefinition(IMethodSymbol method) => GetRootMethodDefinition(method);

        public bool IsParameterViewType(ITypeSymbol? type)
        {
            if (type is null || type.TypeKind == TypeKind.Error)
            {
                return false;
            }

            if (_parameterView is not null)
            {
                return SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, _parameterView);
            }

            return type.Name == "ParameterView" &&
                   type.ContainingNamespace?.ToDisplayString() == "Microsoft.AspNetCore.Components";
        }

        public bool IsComponentSetParametersMethod(IMethodSymbol? method)
        {
            if (method is null ||
                method.IsStatic ||
                method.Name != "SetParametersAsync" ||
                method.Parameters.Length != 1 ||
                !IsParameterViewType(method.Parameters[0].Type))
            {
                return false;
            }

            var def = method.OriginalDefinition;
            if (def.IsOverride || IsHookHost(def.ContainingType))
            {
                return true;
            }

            if (_iComponent is not null && def.ContainingType is { } containing)
            {
                foreach (var ifaceMember in _iComponent.GetMembers("SetParametersAsync"))
                {
                    if (ifaceMember is IMethodSymbol ifaceMethod &&
                        containing.FindImplementationForInterfaceMember(ifaceMethod) is IMethodSymbol impl &&
                        SymbolEqualityComparer.Default.Equals(impl.OriginalDefinition, def))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static IMethodSymbol GetRootMethodDefinition(IMethodSymbol method)
        {
            var current = method;
            while (current.OverriddenMethod is not null)
            {
                current = current.OverriddenMethod;
            }

            return current.OriginalDefinition;
        }

        private static ImmutableHashSet<ISymbol> ResolveTypeSet(Compilation compilation, string[] metadataNames)
        {
            var builder = ImmutableHashSet.CreateBuilder<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var metadataName in metadataNames)
            {
                var type = compilation.GetTypeByMetadataName(metadataName);
                if (type is not null)
                {
                    builder.Add(type.OriginalDefinition);
                }
            }

            return builder.ToImmutable();
        }

        public bool IsHookHost(INamedTypeSymbol? containingType)
        {
            if (containingType is null)
            {
                return false;
            }

            var original = containingType.OriginalDefinition;
            return (_liveComponentBase is not null && SymbolEqualityComparer.Default.Equals(original, _liveComponentBase)) ||
                   (_liveBinder is not null && SymbolEqualityComparer.Default.Equals(original, _liveBinder));
        }

        public bool IsReactiveVarType(ITypeSymbol? type)
        {
            if (type is null || type.TypeKind == TypeKind.Error || _reactiveVar is null)
            {
                return false;
            }

            var unwrapped = UnwrapNullable(type);
            return SymbolEqualityComparer.Default.Equals(unwrapped.OriginalDefinition, _reactiveVar);
        }

        public static bool IsTupleConstruction(ITypeSymbol? type)
        {
            if (type is not INamedTypeSymbol named)
            {
                return false;
            }

            if (named.IsTupleType)
            {
                return true;
            }

            return named.ContainingNamespace?.ToDisplayString() == "System" &&
                   named.Name is "Tuple" or "ValueTuple";
        }

        public bool IsTupleFactoryMethod(IMethodSymbol method)
        {
            if (method.Name != "Create" || !method.IsStatic)
            {
                return false;
            }

            var containing = method.ContainingType;
            return (_tupleStatic is not null && SymbolEqualityComparer.Default.Equals(containing, _tupleStatic)) ||
                   (_valueTupleStatic is not null && SymbolEqualityComparer.Default.Equals(containing, _valueTupleStatic));
        }

        public bool ShouldInspectLocalInitializer(ITypeSymbol? type)
        {
            if (type is null || type.TypeKind == TypeKind.Error)
            {
                return false;
            }

            var unwrapped = UnwrapNullable(type);
            if (unwrapped.TypeKind == TypeKind.Delegate)
            {
                return true;
            }

            return MatchesType(unwrapped, _localBuilderTypes);
        }

        public bool IsIntrinsicOrAmbientSymbol(ISymbol symbol)
        {
            if (IsIntrinsicRootExempt(symbol))
            {
                return true;
            }

            var type = GetSymbolType(symbol);
            return type is not null && type.TypeKind != TypeKind.Error && MatchesType(type, _ambientServiceTypes);
        }

        public bool IsValueEqualStructMemberCoveredByPrefix(ImmutableArray<ISymbol> prefix, ImmutableArray<ISymbol> capturedChain)
        {
            if (capturedChain.Length != prefix.Length + 1)
            {
                return false;
            }

            var prefixType = GetSymbolType(prefix[prefix.Length - 1]);
            if (prefixType is null)
            {
                return false;
            }

            var unwrapped = UnwrapNullable(prefixType);
            var leafName = capturedChain[capturedChain.Length - 1].Name;
            if (_cancellationToken is not null && SymbolEqualityComparer.Default.Equals(unwrapped, _cancellationToken))
            {
                return leafName == "CanBeCanceled";
            }

            if ((_eventCallback is not null && SymbolEqualityComparer.Default.Equals(unwrapped, _eventCallback)) ||
                (_eventCallbackGeneric is not null && SymbolEqualityComparer.Default.Equals(unwrapped.OriginalDefinition, _eventCallbackGeneric)))
            {
                return leafName == "HasDelegate";
            }

            return false;
        }

        public bool EndsOnDirectOnlyExemptObject(ImmutableArray<ISymbol> symbols)
        {
            if (symbols.IsEmpty)
            {
                return false;
            }

            var lastType = GetSymbolType(symbols[symbols.Length - 1]);
            return lastType is not null && lastType.TypeKind != TypeKind.Error && IsDirectOnlyExemptType(lastType);
        }

        public bool IsExemptChain(ImmutableArray<ISymbol> chain)
        {
            if (chain.IsEmpty)
            {
                return true;
            }

            var root = chain[0];
            var rootType = GetSymbolType(root);
            if (rootType is null || rootType.TypeKind == TypeKind.Error)
            {
                return true;
            }

            var rootIsIntrinsicOrAmbient = IsIntrinsicRootExempt(root) || MatchesType(rootType, _ambientServiceTypes);
            var rootIsDirectOnly = IsDirectOnlyExemptType(rootType);
            if (chain.Length == 1)
            {
                return rootIsIntrinsicOrAmbient || rootIsDirectOnly;
            }

            // An untracked mutable root (e.g. [Parameter] FilterState Filter) is never hidden by a leaf type.
            if (!rootIsIntrinsicOrAmbient && !rootIsDirectOnly)
            {
                return false;
            }

            // When stepping off a reactive/table/status/token/delegate receiver, observable/stream members
            // (Todos.IsSyncedChanged, PendingCountChanged, ErrorChanged, PendingKeys, stream.Changes) subscribe to
            // updates and stay exempt, while synchronous snapshot members (search.Value, Todos.IsSynced,
            // Todos.PendingCount, Cancellation.CanBeCanceled) do NOT subscribe and must warn.
            for (var i = 0; i < chain.Length - 1; i++)
            {
                var receiverType = GetSymbolType(chain[i]);
                if (receiverType is null || receiverType.TypeKind == TypeKind.Error)
                {
                    return true;
                }

                if (IsDirectOnlyExemptType(receiverType))
                {
                    var nextType = GetSymbolType(chain[i + 1]);
                    if (nextType is null || nextType.TypeKind == TypeKind.Error)
                    {
                        return true;
                    }

                    if (!MatchesType(nextType, _liveStreamPropertyTypes))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private bool IsIntrinsicRootExempt(ISymbol symbol)
        {
            if (symbol.IsStatic)
            {
                return true;
            }

            return symbol switch
            {
                ILocalSymbol local => local.IsConst,
                IFieldSymbol field => field.IsConst || field.IsReadOnly || HasInjectAttribute(field),
                IPropertySymbol property => HasInjectAttributeWithOverrides(property),
                _ => false,
            };
        }

        private static ITypeSymbol? GetSymbolType(ISymbol symbol) => symbol switch
        {
            ILocalSymbol local => local.Type,
            IParameterSymbol parameter => parameter.Type,
            IFieldSymbol field => field.Type,
            IPropertySymbol property => property.Type,
            _ => null,
        };

        private bool HasInjectAttributeWithOverrides(IPropertySymbol property)
        {
            for (var current = property; current is not null; current = current.OverriddenProperty)
            {
                if (HasInjectAttribute(current))
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasInjectAttribute(ISymbol symbol)
        {
            if (_injectAttribute is null)
            {
                return false;
            }

            foreach (var attr in symbol.GetAttributes())
            {
                if (attr.AttributeClass is { } attrClass &&
                    SymbolEqualityComparer.Default.Equals(attrClass.OriginalDefinition, _injectAttribute))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsDirectOnlyExemptType(ITypeSymbol type)
        {
            var unwrapped = UnwrapNullable(type);
            if (unwrapped.TypeKind == TypeKind.Delegate)
            {
                return true;
            }

            return MatchesType(unwrapped, _directOnlyExemptTypes);
        }

        private static ITypeSymbol UnwrapNullable(ITypeSymbol type) =>
            type is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
                TypeArguments.Length: 1
            } nullable
                ? nullable.TypeArguments[0]
                : type;

        private static bool MatchesType(ITypeSymbol type, ImmutableHashSet<ISymbol> targetSet)
        {
            var unwrapped = UnwrapNullable(type);
            if (unwrapped is ITypeParameterSymbol typeParameter)
            {
                foreach (var constraint in typeParameter.ConstraintTypes)
                {
                    if (MatchesType(constraint, targetSet))
                    {
                        return true;
                    }
                }

                return false;
            }

            for (var current = unwrapped; current is not null; current = current.BaseType)
            {
                if (targetSet.Contains(current.OriginalDefinition))
                {
                    return true;
                }
            }

            foreach (var iface in unwrapped.AllInterfaces)
            {
                if (targetSet.Contains(iface.OriginalDefinition))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
