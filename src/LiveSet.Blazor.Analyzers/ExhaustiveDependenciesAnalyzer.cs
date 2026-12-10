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
                    fieldRef);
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
                    eventRef);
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
                    propRef);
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
    private const int MaxSetParamsGotoPasses = 16;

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
            Dictionary<SyntaxTree, SemanticModel> models)
        {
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
            _setParamsSurvivingStaleLocalLeafWrites.TryGetValue(local, out var set) && set.Count > 0;

        public bool WasLocalObservedStaleMidBody(ILocalSymbol local) =>
            _midBodyStaleObservedLocals.Contains(local);

        public bool IsStaleParameterOperation(IOperation? operation) =>
            operation?.Syntax is { } syntax && StaleParameterSyntaxNodes.Contains(syntax);

        public bool WasCallEnteredWithStaleParameters(IOperation? operation) =>
            operation?.Syntax is { } syntax && _staleEnteredCallSyntaxNodes.Contains(syntax);

        public bool IsFactoryOperation(IOperation? operation) =>
            operation?.Syntax is { } syntax && FactorySyntaxNodes.Contains(syntax);

        public bool ReEvaluatesOnRebuild(IOperation? operation) =>
            IsPreHookOperation(operation) || IsFactoryOperation(operation);

        public bool ReEvaluatesMemberWriteOnRebuild(ISymbol targetMember, IOperation? writeOperation) =>
            IsPreHookMemberWrite(targetMember, writeOperation) || IsFactoryOperation(writeOperation);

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
            models);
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
                    foreach (var syntaxRef in member.DeclaringSyntaxReferences)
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
    /// <c>: this(…)</c> / <c>: base(…)</c> target (an implicit or initializer-less constructor chains to the base type's
    /// parameterless one), up to the hook host. A base constructor no chain reaches never runs for this type.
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

    private static IMethodSymbol? ChainedConstructor(IMethodSymbol ctor, IInvocationOperation rootInvocation, OperationAnalysisContext context)
    {
        foreach (var syntaxRef in ctor.DeclaringSyntaxReferences)
        {
            var syntax = syntaxRef.GetSyntax(context.CancellationToken);
            var model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
            if (syntax is ConstructorDeclarationSyntax { Initializer: { } initializer })
            {
                return model.GetSymbolInfo(initializer, context.CancellationToken).Symbol as IMethodSymbol;
            }

            if (syntax is TypeDeclarationSyntax { BaseList.Types: var baseTypes } &&
                baseTypes.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault() is { } primaryBase)
            {
                return model.GetSymbolInfo(primaryBase, context.CancellationToken).Symbol as IMethodSymbol;
            }
        }

        // No initializer (or an implicit constructor): the implicit `base()`.
        return ImplicitBaseConstructor(ctor.ContainingType, context.Compilation);
    }

    /// <summary>
    /// The base constructor an implicit <c>base()</c> binds to, by overload resolution with no arguments: among the
    /// accessible constructors applicable to an empty argument list, a parameterless one beats one that substitutes
    /// defaults, which beats one applicable only in its expanded <c>params</c> form (more declared parameters first).
    /// Declaration order plays no part.
    /// </summary>
    private static IMethodSymbol? ImplicitBaseConstructor(INamedTypeSymbol derived, Compilation compilation)
    {
        IMethodSymbol? best = null;
        (int Form, int Declared) bestRank = default;
        foreach (var candidate in derived.BaseType?.InstanceConstructors ?? ImmutableArray<IMethodSymbol>.Empty)
        {
            if (!candidate.Parameters.All(static p => p.IsOptional || p.IsParams) ||
                !compilation.IsSymbolAccessibleWithin(candidate, derived))
            {
                continue;
            }

            var rank = (
                Form: candidate.Parameters.Length == 0 ? 0 : candidate.Parameters.Any(static p => p.IsParams) ? 2 : 1,
                Declared: -candidate.Parameters.Length);
            if (best is null || rank.Form < bestRank.Form || (rank.Form == bestRank.Form && rank.Form == 2 && rank.Declared < bestRank.Declared))
            {
                best = candidate;
                bestRank = rank;
            }
        }

        return best;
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
                    !m.DeclaringSyntaxReferences.IsEmpty &&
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
        foreach (var syntaxRef in methodDef.DeclaringSyntaxReferences)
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

    private static bool ContainsPendingBranchTarget(
        IOperation? node,
        Dictionary<ILabelSymbol, List<SetParamsTracePath>> pendingBranches)
    {
        if (node is null || pendingBranches.Count == 0 || node is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return false;
        }

        if (node is ILabeledOperation labeled && pendingBranches.ContainsKey(labeled.Label))
        {
            return true;
        }

        if (node is ICaseClauseOperation { Label: { } clauseLabel } && pendingBranches.ContainsKey(clauseLabel))
        {
            return true;
        }

        foreach (var child in node.ChildOperations)
        {
            if (ContainsPendingBranchTarget(child, pendingBranches))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectPendingBranchTargetsInNode(
        IOperation? node,
        Dictionary<ILabelSymbol, List<SetParamsTracePath>> pendingBranches,
        List<ILabelSymbol> matchedLabels)
    {
        if (node is null || pendingBranches.Count == 0 || node is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return;
        }

        if (node is ILabeledOperation labeled && pendingBranches.ContainsKey(labeled.Label) && !matchedLabels.Contains(labeled.Label))
        {
            matchedLabels.Add(labeled.Label);
        }

        if (node is ICaseClauseOperation { Label: { } clauseLabel } && pendingBranches.ContainsKey(clauseLabel) && !matchedLabels.Contains(clauseLabel))
        {
            matchedLabels.Add(clauseLabel);
        }

        foreach (var child in node.ChildOperations)
        {
            CollectPendingBranchTargetsInNode(child, pendingBranches, matchedLabels);
        }
    }

    private static void DrainUnresolvedPendingBranchesInSubtree(
        IOperation subtree,
        SetParamsCallFrame frame,
        SetParamsTraceContext traceCtx,
        bool stopAtRootInvocation,
        List<SetParamsTracePath> exitPaths)
    {
        if (frame.PendingBranches.Count == 0)
        {
            return;
        }

        var matched = new List<ILabelSymbol>();
        CollectPendingBranchTargetsInNode(subtree, frame.PendingBranches, matched);
        foreach (var label in matched)
        {
            if (frame.PendingBranches.TryGetValue(label, out var unresolved))
            {
                frame.PendingBranches.Remove(label);
                foreach (var path in unresolved)
                {
                    traceCtx.ReachedBase.Record(path);
                    if (stopAtRootInvocation)
                    {
                        traceCtx.ReachedRoot.Record(path);
                    }
                }

                exitPaths.AddRange(CloneSetParamsPaths(unresolved));
            }
        }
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
        if (node is null ||
            (frame.OpenPaths.Count == 0 && !ContainsPendingBranchTarget(node, frame.PendingBranches)))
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

        if (node is ILabeledOperation labeledOp)
        {
            if (frame.PendingBranches.TryGetValue(labeledOp.Label, out var arriving))
            {
                frame.PendingBranches.Remove(labeledOp.Label);
                frame.OpenPaths.AddRange(arriving);
                CompactOpenPaths(frame.OpenPaths);
            }

            TraceSetParametersOperation(
                labeledOp.Operation,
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
            RecordSyntaxOnOpenPaths(labeledOp.Syntax, frame.OpenPaths, staleParamNodes);
            return;
        }

        if (node is IBlockOperation blockOp)
        {
            var hasYieldingAsyncUsingDecl = false;
            var blockExitPaths = new List<SetParamsTracePath>();
            for (var pass = 0; pass < MaxSetParamsGotoPasses; pass++)
            {
                foreach (var stmt in blockOp.Operations)
                {
                    if (frame.OpenPaths.Count == 0 && frame.PendingBranches.Count == 0)
                    {
                        break;
                    }

                    if (frame.OpenPaths.Count == 0 && !ContainsPendingBranchTarget(stmt, frame.PendingBranches))
                    {
                        continue;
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

                blockExitPaths.AddRange(frame.OpenPaths);
                frame.OpenPaths = [];
                if (!ContainsPendingBranchTarget(blockOp, frame.PendingBranches))
                {
                    break;
                }
            }

            if (ContainsPendingBranchTarget(blockOp, frame.PendingBranches))
            {
                DrainUnresolvedPendingBranchesInSubtree(blockOp, frame, traceCtx, stopAtRootInvocation, blockExitPaths);
            }

            CompactOpenPaths(blockExitPaths);
            frame.OpenPaths = blockExitPaths;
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
            if (frame.OpenPaths.Count == 0)
            {
                var mergedLabeledOpen = new List<SetParamsTracePath>();
                if (ContainsPendingBranchTarget(conditional.WhenTrue, frame.PendingBranches))
                {
                    frame.OpenPaths = [];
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
                    mergedLabeledOpen.AddRange(frame.OpenPaths);
                }

                if (conditional.WhenFalse is not null && ContainsPendingBranchTarget(conditional.WhenFalse, frame.PendingBranches))
                {
                    frame.OpenPaths = [];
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
                    mergedLabeledOpen.AddRange(frame.OpenPaths);
                }

                CompactOpenPaths(mergedLabeledOpen);
                frame.OpenPaths = mergedLabeledOpen;
                RecordSyntaxOnOpenPaths(conditional.Syntax, frame.OpenPaths, staleParamNodes);
                return;
            }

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
                if (frame.OpenPaths.Count == 0 && !ContainsPendingBranchTarget(switchOp, frame.PendingBranches))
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
                            if (frame.OpenPaths.Count == 0 && frame.PendingBranches.Count == 0)
                            {
                                break;
                            }

                            if (frame.OpenPaths.Count == 0 && !ContainsPendingBranchTarget(bodyStmt, frame.PendingBranches))
                            {
                                continue;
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

            for (var pass = 0; pass < MaxSetParamsGotoPasses && ContainsPendingBranchTarget(switchOp, frame.PendingBranches); pass++)
            {
                foreach (var switchCase in switchOp.Cases)
                {
                    var caseEntryPaths = new List<SetParamsTracePath>();
                    foreach (var clause in switchCase.Clauses)
                    {
                        if (clause.Label is { } clLabel && frame.PendingBranches.TryGetValue(clLabel, out var gotoCasePaths))
                        {
                            frame.PendingBranches.Remove(clLabel);
                            caseEntryPaths.AddRange(gotoCasePaths);
                        }
                    }

                    var bodyHasPending = false;
                    if (caseEntryPaths.Count == 0)
                    {
                        foreach (var bodyStmt in switchCase.Body)
                        {
                            if (ContainsPendingBranchTarget(bodyStmt, frame.PendingBranches))
                            {
                                bodyHasPending = true;
                                break;
                            }
                        }

                        if (!bodyHasPending)
                        {
                            continue;
                        }
                    }

                    CompactOpenPaths(caseEntryPaths);
                    frame.OpenPaths = caseEntryPaths;
                    foreach (var bodyStmt in switchCase.Body)
                    {
                        if (frame.OpenPaths.Count == 0 && frame.PendingBranches.Count == 0)
                        {
                            break;
                        }

                        if (frame.OpenPaths.Count == 0 && !ContainsPendingBranchTarget(bodyStmt, frame.PendingBranches))
                        {
                            continue;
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
                    if (frame.PendingBranches.TryGetValue(switchOp.ExitLabel, out var passBreakPaths))
                    {
                        frame.PendingBranches.Remove(switchOp.ExitLabel);
                        postSwitchPaths.AddRange(passBreakPaths);
                    }
                }
            }

            if (ContainsPendingBranchTarget(switchOp, frame.PendingBranches))
            {
                DrainUnresolvedPendingBranchesInSubtree(switchOp, frame, traceCtx, stopAtRootInvocation, postSwitchPaths);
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

                var alwaysEnters = IsProvablyNonEmptyForEachCollection(forEachLoop.Collection, rootInvocation, context, models);
                var zeroIterPaths = alwaysEnters ? null : CloneSetParamsPaths(frame.OpenPaths);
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

                if (zeroIterPaths is not null)
                {
                    frame.OpenPaths.AddRange(zeroIterPaths);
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

                    var alwaysEnters = whileLoop.Condition?.ConstantValue is { HasValue: true, Value: true };
                    var postWhilePaths = alwaysEnters ? new List<SetParamsTracePath>() : CloneSetParamsPaths(frame.OpenPaths);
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

                    if (!alwaysEnters)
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

                // An infinite loop leaves only through break. A loop whose first test holds still leaves when its test
                // turns false, but never skips the body (no zero-iteration path).
                var neverExits = forLoop.Condition is null || forLoop.Condition.ConstantValue is { HasValue: true, Value: true };
                var entersAtLeastOnce = neverExits || ForLoopFirstTestHolds(forLoop);
                var postForPaths = entersAtLeastOnce ? new List<SetParamsTracePath>() : CloneSetParamsPaths(frame.OpenPaths);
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
                    !baseDef.DeclaringSyntaxReferences.IsEmpty &&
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
                (hasOutOrRefArg && !call.TargetMethod.OriginalDefinition.DeclaringSyntaxReferences.IsEmpty);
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
        if (!def.IsAbstract && !def.IsImplicitlyDeclared && !def.DeclaringSyntaxReferences.IsEmpty)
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
                    if (!ovDef.IsAbstract && !ovDef.IsImplicitlyDeclared && !ovDef.DeclaringSyntaxReferences.IsEmpty &&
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
            !call.TargetMethod.OriginalDefinition.DeclaringSyntaxReferences.IsEmpty)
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

    private static bool TryGetPositiveConstantLength(Optional<object?> constantValue, out long positiveValue)
    {
        positiveValue = 0;
        if (!constantValue.HasValue || constantValue.Value is null)
        {
            return false;
        }

        switch (constantValue.Value)
        {
            case int i when i > 0:
                positiveValue = i;
                return true;
            case long l when l > 0:
                positiveValue = l;
                return true;
            case short s when s > 0:
                positiveValue = s;
                return true;
            case byte b when b > 0:
                positiveValue = b;
                return true;
            case uint ui when ui > 0:
                positiveValue = ui;
                return true;
            case ushort us when us > 0:
                positiveValue = us;
                return true;
            case sbyte sb when sb > 0:
                positiveValue = sb;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether a <c>for</c> loop's first test is provably true: a loop variable that the header initializes to a
    /// constant, compared with a constant (<c>for (var i = 0; i &lt; n; i++)</c> with <c>const int n = 1</c>). The first
    /// test runs right after the header, so only the initializer matters.
    /// </summary>
    private static bool ForLoopFirstTestHolds(IForLoopOperation forLoop)
    {
        if (forLoop.Condition is not IBinaryOperation comparison)
        {
            return false;
        }

        var initial = new Dictionary<ILocalSymbol, object?>(SymbolEqualityComparer.Default);
        foreach (var before in forLoop.Before)
        {
            CollectForInitializers(before, initial);
        }

        if (!TryForOperand(comparison.LeftOperand, initial, out var left)
            || !TryForOperand(comparison.RightOperand, initial, out var right))
        {
            return false;
        }

        var order = left.CompareTo(right);
        return comparison.OperatorKind switch
        {
            BinaryOperatorKind.LessThan => order < 0,
            BinaryOperatorKind.LessThanOrEqual => order <= 0,
            BinaryOperatorKind.GreaterThan => order > 0,
            BinaryOperatorKind.GreaterThanOrEqual => order >= 0,
            BinaryOperatorKind.NotEquals => order != 0,
            BinaryOperatorKind.Equals => order == 0,
            _ => false,
        };
    }

    /// <summary>
    /// Applies one header element in order. Only a constant initializer or assignment leaves a known value; anything else
    /// that writes a local (a non-constant assignment, <c>i = ProjectId</c>) forgets it, and any other element forgets the
    /// locals it may write (<see cref="MayWriteLocal"/>); a call that cannot write a local leaves its constant in place.
    /// </summary>
    private static void CollectForInitializers(IOperation before, Dictionary<ILocalSymbol, object?> initial)
    {
        switch (before)
        {
            case IVariableDeclarationGroupOperation group:
                foreach (var declaration in group.Declarations)
                {
                    foreach (var declarator in declaration.Declarators)
                    {
                        var value = declarator.Initializer?.Value ?? declaration.Initializer?.Value;
                        if (value?.ConstantValue is { HasValue: true } constant)
                        {
                            initial[declarator.Symbol] = constant.Value;
                        }
                        else
                        {
                            initial.Remove(declarator.Symbol);
                        }
                    }
                }

                break;
            case IExpressionStatementOperation { Operation: ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment }:
                if (assignment.Value.ConstantValue is { HasValue: true } assigned)
                {
                    initial[target.Local] = assigned.Value;
                }
                else
                {
                    initial.Remove(target.Local);
                }

                break;
            default:
                foreach (var local in initial.Keys.Where(local => MayWriteLocal(before, local)).ToList())
                {
                    initial.Remove(local);
                }

                break;
        }
    }

    /// <summary>
    /// Whether a header element may write <paramref name="local"/>: it assigns it, passes it by <c>ref</c>/<c>out</c>, or
    /// writes a ref local that may alias it; or it makes a call and a lambda or local function captures the local.
    /// </summary>
    private static bool MayWriteLocal(IOperation element, ILocalSymbol local)
    {
        var syntax = element.Syntax is ExpressionStatementSyntax statement ? statement.Expression : element.Syntax;
        if (element.SemanticModel is not { } model || syntax is not ExpressionSyntax expression)
        {
            return true;
        }

        var flow = model.AnalyzeDataFlow(expression);
        if (flow is not { Succeeded: true } ||
            flow.WrittenInside.Any(written => SymbolEqualityComparer.Default.Equals(written, local) || written is ILocalSymbol { IsRef: true }))
        {
            return true;
        }

        if (!element.DescendantsAndSelf().Any(static op => op is IInvocationOperation or IObjectCreationOperation))
        {
            return false;
        }

        var function = syntax.Ancestors().FirstOrDefault(IsFunctionSyntax);
        return function is null || IsCapturedByNestedFunction(local, function, model, CancellationToken.None);
    }

    /// <summary>A comparison operand's value before the first iteration: a constant, or a header-initialized local.</summary>
    private static bool TryForOperand(IOperation operand, Dictionary<ILocalSymbol, object?> initial, out decimal value)
    {
        value = 0;
        while (operand is IConversionOperation { IsImplicit: true } conversion)
        {
            operand = conversion.Operand;
        }

        object? raw;
        if (operand.ConstantValue is { HasValue: true } constant)
        {
            raw = constant.Value;
        }
        else if (operand is ILocalReferenceOperation local && initial.TryGetValue(local.Local, out var start))
        {
            raw = start;
        }
        else
        {
            return false;
        }

        switch (raw)
        {
            case sbyte or byte or short or ushort or int or uint or long or ulong or char:
                value = Convert.ToDecimal(raw, System.Globalization.CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }

    /// <summary>A write every path to a read passes through, so earlier writes it replaces are dead at the read.</summary>
    private sealed class KillingWrite(StatementSyntax statement, bool afterConstruction)
    {
        public StatementSyntax Statement { get; } = statement;

        /// <summary>The kill only runs once the instance is constructed (in the SetParametersAsync override, or a helper only it calls).</summary>
        public bool AfterConstruction { get; } = afterConstruction;
    }

    /// <summary>The nearest write to a symbol that every path to a later point passes through: the statement, and its value.</summary>
    private readonly struct DominatingWrite(StatementSyntax statement, ExpressionSyntax value)
    {
        public StatementSyntax Statement { get; } = statement;

        public ExpressionSyntax Value { get; } = value;
    }

    /// <summary>
    /// The nearest statement <c>member = …;</c> that precedes <paramref name="reference"/> in a block enclosing it (or in
    /// a nested statement whose body always runs), within the same function. Every path to the reference passes through
    /// it, unless the function jumps (<c>goto</c>, labels), so then there is none. A nearest write whose value may still
    /// hold the earlier one is not a kill, and stops the search; whether it may is decided from the value at that write.
    /// </summary>
    private static KillingWrite? FindKillingWriteBefore(
        SyntaxNode reference,
        ISymbol member,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context)
    {
        var function = reference.AncestorsAndSelf().FirstOrDefault(IsFunctionSyntax);
        if (function is null ||
            function.DescendantNodes().Any(static n => n is LabeledStatementSyntax or GotoStatementSyntax))
        {
            return null;
        }

        var model = lifecycle.GetSemanticModel(context.Compilation, reference.SyntaxTree);
        var canonical = CanonicalizeMemberSymbol(member);
        if (FindDominatingWrite(reference, canonical, function, model, strict: false, context.CancellationToken) is not { } write)
        {
            return null;
        }

        HashSet<ISymbol>? carriers = null;
        if (MayCarry(write.Value, new HashSet<StatementSyntax>()))
        {
            return null;
        }

        var afterConstruction = OnlyRunsWithin(
            function,
            (_, f) => f is not null &&
                      lifecycle.GetSemanticModel(context.Compilation, f.SyntaxTree).GetDeclaredSymbol(f, context.CancellationToken) is IMethodSymbol method &&
                      known.IsComponentSetParametersMethod(method.OriginalDefinition),
            synchronously: false,
            lifecycle,
            context);
        return new KillingWrite(write.Statement, afterConstruction);

        // Whether a value may hold the member's earlier value. Reading the member does. A local, or a field of this
        // instance, read outside a nested function is followed to its own dominating write and judged by that value;
        // anything else (or one with no such write) may hold it if it is a carrier anywhere in the type.
        bool MayCarry(ExpressionSyntax value, HashSet<StatementSyntax> visiting)
        {
            foreach (var name in value.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
            {
                if (model.GetSymbolInfo(name, context.CancellationToken).Symbol is not { } read)
                {
                    continue;
                }

                var node = CarrierNode(read);
                if (SymbolEqualityComparer.Default.Equals(node, canonical))
                {
                    return true;
                }

                var flowSensitive = read is ILocalSymbol { IsRef: false } or IFieldSymbol { IsStatic: false } &&
                                    (read is ILocalSymbol || IsThisMemberAccess(name.Parent is MemberAccessExpressionSyntax { Name: var n } access && n == name ? access : name)) &&
                                    !name.AncestorsAndSelf().TakeWhile(a => a != value).Any(IsFunctionSyntax);
                if (flowSensitive &&
                    FindDominatingWrite(name, node, function, model, strict: true, context.CancellationToken) is { } earlier)
                {
                    if (!visiting.Add(earlier.Statement) || MayCarry(earlier.Value, visiting))
                    {
                        return true;
                    }

                    continue;
                }

                carriers ??= CarriersOf(canonical, function, lifecycle, context);
                if (carriers.Contains(node))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The nearest write <c>target = …;</c> (or <c>var target = …;</c>) before <paramref name="from"/> that every path to it
    /// passes through: in a block enclosing it, or in a statement before it whose body always runs. With
    /// <paramref name="strict"/>, any other statement in between that may write the target (an <c>out</c> argument, a
    /// deconstruction, or, for a field or a captured local, a call) means there is none.
    /// </summary>
    private static DominatingWrite? FindDominatingWrite(
        SyntaxNode from,
        ISymbol target,
        SyntaxNode function,
        SemanticModel model,
        bool strict,
        CancellationToken cancellationToken)
    {
        var writtenByCalls = strict && (target is not ILocalSymbol || IsCapturedByNestedFunction(target, function, model, cancellationToken));
        for (var node = from; node is not null && node != function; node = node.Parent)
        {
            if (node is not StatementSyntax statement || statement.Parent is not BlockSyntax block)
            {
                continue;
            }

            for (var i = block.Statements.IndexOf(statement) - 1; i >= 0; i--)
            {
                switch (Backward(block.Statements[i]))
                {
                    case (true, var found):
                        return found;
                    case (false, { }):
                        return null;
                }
            }
        }

        return null;

        // (true, write) when the statement ends with a recognized write to the target; (false, non-null) when it is
        // opaque (strict, and it may write the target some other way); (false, null) when it leaves the target alone.
        (bool Found, DominatingWrite? Write) Backward(StatementSyntax candidate)
        {
            var parts = AlwaysRunParts(candidate);
            for (var k = parts.Count - 1; k >= 0; k--)
            {
                var result = Backward(parts[k]);
                if (result.Found || result.Write is not null)
                {
                    return result;
                }
            }

            switch (candidate)
            {
                case ExpressionStatementSyntax
                {
                    Expression: AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } assignment,
                } when (target is ILocalSymbol ? assignment.Left is IdentifierNameSyntax : IsThisMemberAccess(assignment.Left)) &&
                       model.GetSymbolInfo(assignment.Left, cancellationToken).Symbol is { } written &&
                       SymbolEqualityComparer.Default.Equals(CarrierNode(written), target):
                    return (true, new DominatingWrite(candidate, assignment.Right));
                case LocalDeclarationStatementSyntax { Declaration.Variables: var declarators }:
                    foreach (var declarator in declarators)
                    {
                        if (SymbolEqualityComparer.Default.Equals(model.GetDeclaredSymbol(declarator, cancellationToken), target))
                        {
                            return declarator.Initializer?.Value is { } init
                                ? (true, new DominatingWrite(candidate, init))
                                : (false, default(DominatingWrite));
                        }
                    }

                    break;
            }

            return strict && MayWrite(candidate) ? (false, default(DominatingWrite)) : (false, null);
        }

        bool MayWrite(SyntaxNode candidate) =>
            candidate.DescendantNodesAndSelf().Any(n => n switch
            {
                InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax or AwaitExpressionSyntax => writtenByCalls,
                SimpleNameSyntax name => IsWritePosition(name) &&
                                         model.GetSymbolInfo(name, cancellationToken).Symbol is { } s &&
                                         SymbolEqualityComparer.Default.Equals(CarrierNode(s), target),
                _ => false,
            });
    }

    /// <summary>The statements nested in <paramref name="statement"/> that run, in order, whenever it completes normally.</summary>
    private static List<StatementSyntax> AlwaysRunParts(StatementSyntax statement) => statement switch
    {
        BlockSyntax block => [.. block.Statements],
        LockStatementSyntax @lock => [@lock.Statement],
        CheckedStatementSyntax @checked => [@checked.Block],
        UnsafeStatementSyntax @unsafe => [@unsafe.Block],
        FixedStatementSyntax @fixed => [@fixed.Statement],
        UsingStatementSyntax @using => [@using.Statement],
        // Without a catch, completing the try statement means the try block completed; a catch can resume after a
        // partial try block, so then only the finally block is sure to have run.
        TryStatementSyntax { Catches.Count: 0 } @try => @try.Finally is { } fin ? [@try.Block, fin.Block] : [@try.Block],
        TryStatementSyntax { Finally: { } fin } => [fin.Block],
        _ => [],
    };

    /// <summary>Whether a name is written where it stands: assigned, deconstructed into, incremented, or passed by ref/out.</summary>
    private static bool IsWritePosition(SimpleNameSyntax name)
    {
        SyntaxNode current = name.Parent is MemberAccessExpressionSyntax { Name: var n } access && n == name ? access : name;
        while (current.Parent is ParenthesizedExpressionSyntax or TupleExpressionSyntax or ArgumentSyntax { Parent: TupleExpressionSyntax })
        {
            current = current.Parent;
        }

        return current.Parent switch
        {
            AssignmentExpressionSyntax assignment => assignment.Left == current,
            PrefixUnaryExpressionSyntax prefix => prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression),
            PostfixUnaryExpressionSyntax => true,
            ArgumentSyntax argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None) && !argument.RefKindKeyword.IsKind(SyntaxKind.InKeyword),
            RefExpressionSyntax => true,
            _ => false,
        };
    }

    private static bool IsCapturedByNestedFunction(ISymbol local, SyntaxNode function, SemanticModel model, CancellationToken cancellationToken) =>
        function.DescendantNodes().Where(IsFunctionSyntax).Any(nested =>
            nested.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id =>
                id.Identifier.ValueText == local.Name &&
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id, cancellationToken).Symbol, local)));

    private static bool IsFunctionSyntax(SyntaxNode n) =>
        n is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax;

    /// <summary>
    /// The node a value flows into when it is stored in (or returned by) <paramref name="symbol"/>: a local or parameter
    /// itself, a method by its root definition, any other member by its canonical definition.
    /// </summary>
    private static ISymbol CarrierNode(ISymbol symbol)
    {
        switch (symbol)
        {
            case ILocalSymbol:
                return symbol;
            case IParameterSymbol parameter:
                return parameter.OriginalDefinition;
            case IMethodSymbol method:
                method = method.ReducedFrom ?? method;
                while (method.OverriddenMethod is { } overridden)
                {
                    method = overridden;
                }

                return method.OriginalDefinition;
            default:
                return CanonicalizeMemberSymbol(symbol);
        }
    }

    /// <summary>
    /// The member and everything that may hold its value, anywhere in the member's type or the reading function: whatever
    /// a value that reads one of them flows into. Values flow by assignment (deconstruction included) and initialization,
    /// into a parameter from its argument and back out of a <c>ref</c>/<c>out</c> one, into a pattern or <c>foreach</c>
    /// variable from what it matches or iterates, and into a method, local function or property from what it returns.
    /// Over-approximate on purpose: a write whose value reads a carrier is never treated as replacing the earlier value.
    /// </summary>
    private static HashSet<ISymbol> CarriersOf(
        ISymbol canonicalMember,
        SyntaxNode function,
        LifecycleContext lifecycle,
        OperationAnalysisContext context)
    {
        var cancellationToken = context.CancellationToken;
        var carriers = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { canonicalMember };
        var roots = new List<SyntaxNode> { function };
        foreach (var syntaxRef in canonicalMember.ContainingType.DeclaringSyntaxReferences)
        {
            roots.Add(syntaxRef.GetSyntax(cancellationToken));
        }

        var flows = new List<(ISymbol Target, List<ISymbol> Reads)>();
        foreach (var root in roots)
        {
            var model = lifecycle.GetSemanticModel(context.Compilation, root.SyntaxTree);
            foreach (var node in root.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax assignment:
                        AddFlow(Written(assignment.Left, model), Reads(assignment.Right, model));
                        break;
                    case VariableDeclaratorSyntax { Initializer.Value: { } value }:
                        AddFlow(Declared(node, model), Reads(value, model));
                        break;
                    case PropertyDeclarationSyntax { Initializer.Value: { } propertyValue }:
                        AddFlow(Declared(node, model), Reads(propertyValue, model));
                        break;
                    case ReturnStatementSyntax { Expression: { } returned }:
                        AddFlow(Owner(node, model), Reads(returned, model));
                        break;
                    case YieldStatementSyntax { Expression: { } yielded }:
                        AddFlow(Owner(node, model), Reads(yielded, model));
                        break;
                    case ArrowExpressionClauseSyntax arrow:
                        AddFlow(Owner(node, model), Reads(arrow.Expression, model));
                        break;
                    case ArgumentSyntax argument
                        when model.GetOperation(argument, cancellationToken) is IArgumentOperation { Parameter: { } parameter }:
                        var parameterNode = CarrierNode(parameter);
                        AddFlow([parameterNode], Reads(argument.Expression, model));
                        if (parameter.RefKind is RefKind.Ref or RefKind.Out)
                        {
                            AddFlow(Written(argument.Expression, model), [parameterNode]);
                        }

                        break;
                    case SingleVariableDesignationSyntax designation
                        when designation.Ancestors().TakeWhile(static a => a is not StatementSyntax).Any(static a => a is PatternSyntax) &&
                             MatchedExpression(designation) is { } matched:
                        AddFlow(Declared(designation, model), Reads(matched, model));
                        break;
                    case ForEachStatementSyntax forEach:
                        AddFlow(Declared(forEach, model), Reads(forEach.Expression, model));
                        break;
                    case ForEachVariableStatementSyntax forEachVariable:
                        AddFlow(Written(forEachVariable.Variable, model), Reads(forEachVariable.Expression, model));
                        break;
                }
            }
        }

        bool changed;
        do
        {
            changed = false;
            foreach (var (target, reads) in flows)
            {
                if (!carriers.Contains(target) && reads.Any(carriers.Contains))
                {
                    carriers.Add(target);
                    changed = true;
                }
            }
        }
        while (changed);

        return carriers;

        void AddFlow(IEnumerable<ISymbol> targets, List<ISymbol> reads)
        {
            if (reads.Count == 0)
            {
                return;
            }

            foreach (var target in targets)
            {
                flows.Add((target, reads));
            }
        }

        List<ISymbol> Reads(SyntaxNode value, SemanticModel model)
        {
            var reads = new List<ISymbol>();
            foreach (var name in value.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
            {
                if (model.GetSymbolInfo(name, cancellationToken).Symbol is { } read)
                {
                    reads.Add(CarrierNode(read));
                }
            }

            return reads;
        }

        IEnumerable<ISymbol> Declared(SyntaxNode node, SemanticModel model) =>
            model.GetDeclaredSymbol(node, cancellationToken) is { } declared ? [CarrierNode(declared)] : [];

        IEnumerable<ISymbol> Written(ExpressionSyntax target, SemanticModel model)
        {
            switch (target)
            {
                case DeclarationExpressionSyntax declaration:
                    return declaration.Designation.DescendantNodesAndSelf().OfType<SingleVariableDesignationSyntax>()
                        .SelectMany(d => Declared(d, model)).ToList();
                case TupleExpressionSyntax tuple:
                    return tuple.Arguments.SelectMany(a => Written(a.Expression, model)).ToList();
                case ParenthesizedExpressionSyntax parenthesized:
                    return Written(parenthesized.Expression, model);
                case ElementAccessExpressionSyntax elementAccess:
                    return Written(elementAccess.Expression, model);
                default:
                    return model.GetSymbolInfo(target, cancellationToken).Symbol is { } symbol ? [CarrierNode(symbol)] : [];
            }
        }

        // The method, local function or property a returned value leaves through; a lambda's value is read where the
        // lambda itself appears, so it has none.
        IEnumerable<ISymbol> Owner(SyntaxNode node, SemanticModel model)
        {
            var owner = node.Ancestors().FirstOrDefault(static a =>
                IsFunctionSyntax(a) || a is BasePropertyDeclarationSyntax);
            var symbol = owner is null or AnonymousFunctionExpressionSyntax ? null : model.GetDeclaredSymbol(owner, cancellationToken);
            return symbol switch
            {
                IMethodSymbol { AssociatedSymbol: { } associated } => [CarrierNode(associated)],
                { } declared => [CarrierNode(declared)],
                null => [],
            };
        }

        static ExpressionSyntax? MatchedExpression(SyntaxNode designation)
        {
            foreach (var ancestor in designation.Ancestors())
            {
                switch (ancestor)
                {
                    case IsPatternExpressionSyntax isPattern:
                        return isPattern.Expression;
                    case SwitchExpressionSyntax switchExpression:
                        return switchExpression.GoverningExpression;
                    case SwitchStatementSyntax switchStatement:
                        return switchStatement.Expression;
                }
            }

            return null;
        }
    }

    private static bool IsThisMemberAccess(ExpressionSyntax target) => target switch
    {
        IdentifierNameSyntax => true,
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } => true,
        _ => false,
    };

    /// <summary>
    /// Whether every run of <paramref name="function"/> happens inside a root (<paramref name="isRoot"/>, given a site
    /// and its function): it is one, or it is a private non-virtual method or a local function that is only ever called
    /// directly (not as a method group, and not from a lambda) from functions that are. With
    /// <paramref name="synchronously"/>, an async or iterator helper, whose body may run later, is not.
    /// </summary>
    private static bool OnlyRunsWithin(
        SyntaxNode? function,
        Func<SyntaxNode?, SyntaxNode?, bool> isRoot,
        bool synchronously,
        LifecycleContext lifecycle,
        OperationAnalysisContext context,
        SyntaxNode? site = null,
        HashSet<SyntaxNode>? visiting = null)
    {
        if (isRoot(site, function))
        {
            return true;
        }

        if (function is not (MethodDeclarationSyntax or LocalFunctionStatementSyntax) ||
            !(visiting ??= []).Add(function) ||
            lifecycle.GetSemanticModel(context.Compilation, function.SyntaxTree).GetDeclaredSymbol(function, context.CancellationToken) is not IMethodSymbol method)
        {
            return false;
        }

        if (synchronously &&
            (method.IsAsync || function.DescendantNodes(n => n == function || !IsFunctionSyntax(n)).OfType<YieldStatementSyntax>().Any()))
        {
            return false;
        }

        IEnumerable<SyntaxNode> scopes;
        if (method.MethodKind == MethodKind.LocalFunction)
        {
            scopes = function.Ancestors().FirstOrDefault(IsFunctionSyntax) is { } enclosing ? [enclosing] : [];
        }
        else if (method is { MethodKind: MethodKind.Ordinary, DeclaredAccessibility: Accessibility.Private, IsVirtual: false, IsOverride: false, IsAbstract: false })
        {
            scopes = method.ContainingType.DeclaringSyntaxReferences.Select(r => r.GetSyntax(context.CancellationToken));
        }
        else
        {
            return false;
        }

        var called = false;
        foreach (var scope in scopes)
        {
            var model = lifecycle.GetSemanticModel(context.Compilation, scope.SyntaxTree);
            foreach (var name in scope.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (name.Identifier.ValueText != method.Name ||
                    model.GetSymbolInfo(name, context.CancellationToken).Symbol is not IMethodSymbol reference ||
                    !SymbolEqualityComparer.Default.Equals(reference.OriginalDefinition, method.OriginalDefinition))
                {
                    continue;
                }

                ExpressionSyntax callee = name.Parent is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: var n } access && n == name
                    ? access
                    : name;
                if (callee.Parent is not InvocationExpressionSyntax invocation || invocation.Expression != callee ||
                    !OnlyRunsWithin(invocation.Ancestors().FirstOrDefault(IsFunctionSyntax), isRoot, synchronously, lifecycle, context, invocation, visiting))
                {
                    return false;
                }

                called = true;
            }
        }

        return called;
    }

    /// <summary>
    /// Whether a write's value is dead at a read behind <paramref name="kill"/>: it lies in the kill's function before it
    /// (not in a nested lambda or local function, which could run later), or, when the kill only runs after
    /// construction, it only runs during construction: in a constructor body, a field or property initializer, or a
    /// synchronous helper only they call.
    /// </summary>
    private static bool IsDeadBeforeKill(SyntaxNode value, KillingWrite kill, LifecycleContext lifecycle, OperationAnalysisContext context)
    {
        var valueFunction = value.Ancestors().FirstOrDefault(IsFunctionSyntax);
        if (kill.AfterConstruction &&
            OnlyRunsWithin(valueFunction, IsConstruction, synchronously: true, lifecycle, context, value))
        {
            return true;
        }

        if (value.SyntaxTree != kill.Statement.SyntaxTree || value.SpanStart >= kill.Statement.SpanStart)
        {
            return false;
        }

        return valueFunction is { } function && function == kill.Statement.Ancestors().FirstOrDefault(IsFunctionSyntax);

        static bool IsConstruction(SyntaxNode? site, SyntaxNode? function)
        {
            if (function is not null)
            {
                return function is ConstructorDeclarationSyntax ctor && !ctor.Modifiers.Any(SyntaxKind.StaticKeyword);
            }

            return site?.Ancestors().OfType<EqualsValueClauseSyntax>().FirstOrDefault() switch
            {
                { Parent: VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax field } } => !field.Modifiers.Any(SyntaxKind.StaticKeyword),
                { Parent: PropertyDeclarationSyntax property } => !property.Modifiers.Any(SyntaxKind.StaticKeyword),
                _ => false,
            };
        }
    }

    private static bool AddsAnElement(IOperation entry) => entry switch
    {
        IInvocationOperation => true,
        IDynamicInvocationOperation => true,
        ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Property.IsIndexer: true } } => true,
        ISimpleAssignmentOperation { Target: IArrayElementReferenceOperation or IImplicitIndexerReferenceOperation } => true,
        _ => false,
    };

    private static bool IsProvablyNonEmptyForEachCollection(
        IOperation? collectionOperation,
        IInvocationOperation rootInvocation,
        OperationAnalysisContext context,
        Dictionary<SyntaxTree, SemanticModel> models,
        int depth = 0)
    {
        if (collectionOperation is null || depth > 5)
        {
            return false;
        }

        var unwrapped = UnwrapValueConversions(collectionOperation);
        if (unwrapped is null)
        {
            return false;
        }

        if (unwrapped.ConstantValue is { HasValue: true, Value: string { Length: > 0 } })
        {
            return true;
        }

        if (unwrapped is IArrayCreationOperation arrayCreation)
        {
            if (arrayCreation.Initializer is { ElementValues.Length: > 0 } arrInit)
            {
                if (arrayCreation.DimensionSizes.Length <= 1)
                {
                    return true;
                }

                var allPositive = true;
                foreach (var dim in arrayCreation.DimensionSizes)
                {
                    if (!TryGetPositiveConstantLength(dim.ConstantValue, out _))
                    {
                        allPositive = false;
                        break;
                    }
                }

                return allPositive && arrInit.ElementValues.Length > 0;
            }

            if (!arrayCreation.DimensionSizes.IsEmpty)
            {
                foreach (var dim in arrayCreation.DimensionSizes)
                {
                    if (!TryGetPositiveConstantLength(dim.ConstantValue, out _))
                    {
                        return false;
                    }
                }

                return true;
            }

            return false;
        }

        if (unwrapped is IObjectCreationOperation objCreation)
        {
            // Only an entry that adds an element: a collection initializer's Add, or an indexer assignment. A property
            // assignment (`{ Capacity = 1 }`) adds nothing.
            if (objCreation.Initializer is { } initializer && initializer.Initializers.Any(AddsAnElement))
            {
                return true;
            }

            if (objCreation.Arguments.Length == 1 &&
                objCreation.Type is INamedTypeSymbol { Name: "List" or "HashSet" or "Queue" or "Stack" or "LinkedList" or "ReadOnlyCollection" or "Collection" or "Span" or "ReadOnlySpan" or "Memory" or "ReadOnlyMemory" or "ArraySegment" })
            {
                return IsProvablyNonEmptyForEachCollection(objCreation.Arguments[0].Value, rootInvocation, context, models, depth + 1);
            }
        }

        if (unwrapped is IInvocationOperation inv)
        {
            var methodName = inv.TargetMethod.Name;
            var containingName = inv.TargetMethod.ContainingType?.Name;
            if (containingName == "Enumerable")
            {
                if (methodName is "Repeat" or "Range" &&
                    inv.Arguments.Length == 2 &&
                    TryGetPositiveConstantLength(inv.Arguments[1].Value.ConstantValue, out _))
                {
                    return true;
                }

                if (methodName is "Append" or "Prepend" && inv.Arguments.Length == 2)
                {
                    return true;
                }

                if (methodName is "ToArray" or "ToList" or "AsEnumerable" && inv.Arguments.Length == 1)
                {
                    return IsProvablyNonEmptyForEachCollection(inv.Arguments[0].Value, rootInvocation, context, models, depth + 1);
                }
            }
            else if (containingName is "ImmutableArray" or "ImmutableList" or "ImmutableHashSet" &&
                     methodName == "Create" &&
                     !inv.Arguments.IsEmpty)
            {
                if (inv.Arguments.Length == 1 &&
                    inv.Arguments[0].Parameter is { IsParams: false } singleParam &&
                    inv.TargetMethod.TypeArguments.Length == 1 &&
                    !SymbolEqualityComparer.Default.Equals(singleParam.Type, inv.TargetMethod.TypeArguments[0]))
                {
                    return IsProvablyNonEmptyForEachCollection(inv.Arguments[0].Value, rootInvocation, context, models, depth + 1);
                }

                return true;
            }
            else if (methodName is "ToArray" or "ToList" or "AsEnumerable" or "AsSpan" or "AsMemory")
            {
                if (inv.Instance is not null && inv.Arguments.IsEmpty)
                {
                    return IsProvablyNonEmptyForEachCollection(inv.Instance, rootInvocation, context, models, depth + 1);
                }

                if (inv.Instance is null && inv.Arguments.Length == 1)
                {
                    return IsProvablyNonEmptyForEachCollection(inv.Arguments[0].Value, rootInvocation, context, models, depth + 1);
                }
            }
        }

        if (unwrapped is ILocalReferenceOperation { Local.IsRef: false } localRef &&
            TryGetSingleAssignedLocalExpression(localRef.Local, rootInvocation.SemanticModel, context.Compilation, out var localExpr, context.CancellationToken) &&
            localExpr is not null)
        {
            return IsProvablyNonEmptyForEachCollection(localExpr, rootInvocation, context, models, depth + 1);
        }

        if (unwrapped.Syntax is CollectionExpressionSyntax colExprSyntax)
        {
            foreach (var elem in colExprSyntax.Elements)
            {
                if (elem is ExpressionElementSyntax)
                {
                    return true;
                }

                if (elem is SpreadElementSyntax spread)
                {
                    if (!models.TryGetValue(spread.SyntaxTree, out var spreadModel))
                    {
                        spreadModel = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, spread.SyntaxTree);
                        models[spread.SyntaxTree] = spreadModel;
                    }

                    if (spreadModel.GetOperation(spread.Expression, context.CancellationToken) is { } spreadOp &&
                        IsProvablyNonEmptyForEachCollection(spreadOp, rootInvocation, context, models, depth + 1))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        if (unwrapped.Syntax is StackAllocArrayCreationExpressionSyntax { Initializer.Expressions.Count: > 0 } or
            ImplicitStackAllocArrayCreationExpressionSyntax { Initializer.Expressions.Count: > 0 })
        {
            return true;
        }

        return false;
    }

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
            foreach (var syntaxRef in methodDef.DeclaringSyntaxReferences)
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

        if (def.IsAbstract || def.IsImplicitlyDeclared || def.DeclaringSyntaxReferences.IsEmpty)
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
        foreach (var syntaxRef in methodDef.DeclaringSyntaxReferences)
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
            foreach (var syntaxRef in methodDef.DeclaringSyntaxReferences)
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
        foreach (var syntaxRef in concreteDef.DeclaringSyntaxReferences)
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

        if (!exactTypeKnown || concreteType is null || concreteType.DeclaringSyntaxReferences.IsEmpty)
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

        if (disposeMethod is null || disposeMethod.IsAbstract || disposeMethod.DeclaringSyntaxReferences.IsEmpty)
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
        if (local.IsRef || local.DeclaringSyntaxReferences.IsEmpty || lifecycle.StaleParameterSyntaxNodes.Count == 0)
        {
            return false;
        }

        var declSyntax = local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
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
        IOperation? referenceSite = null)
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

        foreach (var syntaxRef in member.DeclaringSyntaxReferences)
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
                    foreach (var syntaxRef in typeMember.DeclaringSyntaxReferences)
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
                foreach (var syntaxRef in methodDef.DeclaringSyntaxReferences)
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

        // A read inside the method body sees only the writes that reach it: one that an earlier unconditional write in an
        // enclosing block overwrites (a pre-apply write, before `_copy = _src` re-reads `_src`) is dead there.
        if (referenceSite is not null &&
            FindKillingWriteBefore(referenceSite.Syntax, member, lifecycle, known, context) is { } kill)
        {
            assignedExpressions.RemoveAll(entry => IsDeadBeforeKill(entry.Expression.Syntax, kill, lifecycle, context));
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

            foreach (var syntaxRef in candidate.DeclaringSyntaxReferences)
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
                 (deconInfo.Method.OriginalDefinition.DeclaringSyntaxReferences.IsEmpty && KnownSymbols.IsTupleConstruction(unwrappedValue.Type))) &&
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

            if (candidate.IsImplicitlyDeclared || candidate.DeclaringSyntaxReferences.IsEmpty)
            {
                return false;
            }

            var candSubst = BuildCallParameterSubstitutions(candidate, arguments, outerSubstitutions);
            var foundBody = false;
            foreach (var syntaxRef in candidate.DeclaringSyntaxReferences)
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
        if (definition.DeclaringSyntaxReferences.IsEmpty)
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
            foreach (var syntaxRef in candidateMethod.DeclaringSyntaxReferences)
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
        if (definition.DeclaringSyntaxReferences.IsEmpty)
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
                foreach (var syntaxRef in candidateMethod.DeclaringSyntaxReferences)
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
            foreach (var syntaxRef in definition.DeclaringSyntaxReferences)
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
            foreach (var syntaxRef in definition.DeclaringSyntaxReferences)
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

                    foreach (var syntaxRef in overrideDef.DeclaringSyntaxReferences)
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
        if (local.IsRef || local.DeclaringSyntaxReferences.IsEmpty)
        {
            return false;
        }

        var declSyntax = local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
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
        if (local.IsRef || local.DeclaringSyntaxReferences.IsEmpty)
        {
            return false;
        }

        var declSyntax = local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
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
            if (!type.DeclaringSyntaxReferences.IsEmpty)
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
