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
        var lifecycle = BuildLifecycleContext(invocation, known, context);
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
                context);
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
                if (TryExtractMemberChain(current, scopeMethod: null, parameterSubstitutions: null, rootInvocation, known, context.Compilation, out var chain, out _, context.CancellationToken))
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

        if (node is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IPropertyReferenceOperation)
        {
            if (!IsPrefixOfLargerMemberChain(node) &&
                TryExtractMemberChain(node, scopeMethod: null, parameterSubstitutions: null, rootInvocation, known, compilation, out var chain, out _, cancellationToken) &&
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
        OperationAnalysisContext context)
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
                context);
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
                    context);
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
                    context);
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
                    context);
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
                    context);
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
                        context);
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
                    context);
            }

            if (!IsPureWriteOrStatementCounter(operation) &&
                !IsPrefixOfLargerMemberChain(operation))
            {
                if (TryExtractMemberChain(operation, scopeMethod, parameterSubstitutions, rootInvocation, known, context.Compilation, out var chain, out var chainLocation, context.CancellationToken))
                {
                    if (!known.IsExemptChain(chain) &&
                        !IsSatisfiedByDependencies(chain, dependencyPaths, rootInvocation, context.Compilation, known, depth: 0, context.CancellationToken))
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
                        context);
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
                    context);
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
                    context);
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
                context);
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

    private sealed class LifecycleContext
    {
        public LifecycleContext(HashSet<IMethodSymbol> renderExecutionMethods, HashSet<IMethodSymbol> preRenderRebuildMethods)
        {
            RenderExecutionMethods = renderExecutionMethods;
            PreRenderRebuildMethods = preRenderRebuildMethods;
        }

        public HashSet<IMethodSymbol> RenderExecutionMethods { get; }

        public HashSet<IMethodSymbol> PreRenderRebuildMethods { get; }

        public bool IsRenderExecutionMethod(IMethodSymbol? method) =>
            method is not null && RenderExecutionMethods.Contains(method.OriginalDefinition);

        public bool IsPreRenderRebuildMethod(IMethodSymbol? method) =>
            method is not null && PreRenderRebuildMethods.Contains(method.OriginalDefinition);
    }

    private static LifecycleContext BuildLifecycleContext(
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context)
    {
        var renderSet = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var preRenderSet = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);

        var rootMethod = GetOwningMethodSymbol(context.ContainingSymbol);
        if (rootMethod is not null)
        {
            renderSet.Add(rootMethod.OriginalDefinition);
            preRenderSet.Add(rootMethod.OriginalDefinition);
        }

        var containingType = context.ContainingSymbol?.ContainingType;
        if (containingType is not null)
        {
            var hierarchyTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            for (var t = containingType;
                 t is not null && t.SpecialType != SpecialType.System_Object && !known.IsHookHost(t);
                 t = t.BaseType)
            {
                hierarchyTypes.Add(t.OriginalDefinition);
            }

            foreach (var derived in known.GetStrictlyDerivedTypes(containingType.OriginalDefinition))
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
                        renderSet.Add(def);
                        preRenderSet.Add(def);
                    }
                    else if (def.Name is "OnParametersSet" or "OnParametersSetAsync" or "SetParametersAsync")
                    {
                        preRenderSet.Add(def);
                    }
                }
            }
        }

        ExpandCalledHelpersTransitively(renderSet, rootInvocation, known, context);
        foreach (var rm in renderSet)
        {
            preRenderSet.Add(rm);
        }

        ExpandCalledHelpersTransitively(preRenderSet, rootInvocation, known, context);
        return new LifecycleContext(renderSet, preRenderSet);
    }

    private static void ExpandCalledHelpersTransitively(
        HashSet<IMethodSymbol> methodSet,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context)
    {
        var queue = new Queue<IMethodSymbol>(methodSet);
        var rootModel = rootInvocation.SemanticModel;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current.IsAbstract || current.IsImplicitlyDeclared)
            {
                continue;
            }

            foreach (var syntaxRef in current.DeclaringSyntaxReferences)
            {
                var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                var model = GetSemanticModelForTree(context.Compilation, rootModel, syntaxRef.SyntaxTree);
                foreach (var op in GetOperationsForSyntax(syntax, model, context.CancellationToken))
                {
                    CollectDirectCalledHelpers(op, rootInvocation, known, context, methodSet, queue);
                }
            }
        }
    }

    private static void CollectDirectCalledHelpers(
        IOperation node,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        HashSet<IMethodSymbol> methodSet,
        Queue<IMethodSymbol> queue)
    {
        if (node == rootInvocation || node is IAnonymousFunctionOperation)
        {
            return;
        }

        if (node is IInvocationOperation call &&
            !call.TargetMethod.IsStatic &&
            ShouldInspectHelperMethod(call.TargetMethod, call.Instance, scopeMethod: null) &&
            (!SameOutermostOperationRoot(call, rootInvocation) || call.Syntax.SpanStart < rootInvocation.Syntax.SpanStart))
        {
            var def = call.TargetMethod.OriginalDefinition;
            if (def.MethodKind == MethodKind.LocalFunction)
            {
                var localFunc = FindEnclosingLocalFunctionOperation(call, def);
                if (localFunc?.Body is not null && methodSet.Add(def))
                {
                    CollectDirectCalledHelpers(localFunc.Body, rootInvocation, known, context, methodSet, queue);
                }
            }
            else
            {
                if (methodSet.Add(def))
                {
                    queue.Enqueue(def);
                }

                if (def.IsAbstract || def.IsVirtual || def.IsOverride)
                {
                    var receiverType = call.Instance?.Type as INamedTypeSymbol ?? context.ContainingSymbol?.ContainingType;
                    if (receiverType is not null)
                    {
                        foreach (var ov in known.GetOverridingMethods(def, receiverType))
                        {
                            if (methodSet.Add(ov))
                            {
                                queue.Enqueue(ov);
                            }
                        }
                    }
                }
            }
        }

        foreach (var child in node.ChildOperations)
        {
            CollectDirectCalledHelpers(child, rootInvocation, known, context, methodSet, queue);
        }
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
        OperationAnalysisContext context)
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
        var assignedExpressions = new List<AssignedValueEntry>();
        CollectLocalAssignedValues(outermostRoot, outermostRoot, local, localOwner, outerSubstitutions, rootInvocation, lifecycle, known, context, assignedExpressions);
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
                context);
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
            IPropertySymbol? setterProperty = null)
        {
            Expression = expression;
            ScopeMethod = scopeMethod;
            DerivedReportLocation = derivedReportLocation;
            ParameterSubstitutions = parameterSubstitutions;
            ReEvaluatesOnRebuild = reEvaluatesOnRebuild;
            SetterProperty = setterProperty;
        }

        public IOperation Expression { get; }

        public IMethodSymbol? ScopeMethod { get; }

        public Location? DerivedReportLocation { get; }

        public ImmutableDictionary<IParameterSymbol, IOperation>? ParameterSubstitutions { get; }

        public bool ReEvaluatesOnRebuild { get; }

        public IPropertySymbol? SetterProperty { get; }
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
            !IsRenderSiteUseReactiveVarCall(initValue, enclosingMethod, rootInvocation, lifecycle, known, context))
        {
            results.Add(new AssignedValueEntry(initValue, scopeMethod: null, derivedReportLocation: null, outerSubstitutions, reEvaluatesOnRebuild: true));
        }
        else if (node is IAssignmentOperation assignment and not IDeconstructionAssignmentOperation and not ISimpleAssignmentOperation { IsRef: true })
        {
            var resolvedTargets = new List<IOperation>();
            ResolveEffectiveWriteTargets(
                assignment.Target,
                methodRootOp,
                rootInvocation,
                context,
                resolvedTargets,
                new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
            foreach (var effTarget in resolvedTargets)
            {
                if (effTarget is ILocalReferenceOperation localTarget &&
                    SymbolEqualityComparer.Default.Equals(localTarget.Local, target) &&
                    !(assignment is ISimpleAssignmentOperation && IsRenderSiteUseReactiveVarCall(assignment.Value, enclosingMethod, rootInvocation, lifecycle, known, context)))
                {
                    results.Add(new AssignedValueEntry(assignment.Value, scopeMethod: null, derivedReportLocation: null, outerSubstitutions, reEvaluatesOnRebuild: true));
                }
            }
        }
        else if (node is IDeconstructionAssignmentOperation deconstruction)
        {
            CollectDeconstructionWrites(
                deconstruction,
                methodRootOp,
                enclosingMethod,
                reEvaluatesOnRebuild: true,
                setterProperty: null,
                insideFactoryHelper: false,
                isStrictlyDerived: false,
                outerSubstitutions,
                targetMatcher: effTarget => effTarget is ILocalReferenceOperation localLeaf && SymbolEqualityComparer.Default.Equals(localLeaf.Local, target),
                derivedLocationSelector: null,
                rootInvocation,
                lifecycle,
                known,
                context,
                results);
        }
        else if (node is IInvocationOperation call)
        {
            foreach (var arg in call.Arguments)
            {
                if (arg.Parameter is { RefKind: RefKind.Out or RefKind.Ref } outParam)
                {
                    var resolvedTargets = new List<IOperation>();
                    ResolveEffectiveWriteTargets(arg.Value, methodRootOp, resolvedTargets, new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
                    foreach (var effTarget in resolvedTargets)
                    {
                        if (effTarget is ILocalReferenceOperation outLocal &&
                            SymbolEqualityComparer.Default.Equals(outLocal.Local, target))
                        {
                            CollectOutParameterAssignedValues(
                                call,
                                outParam,
                                derivedReportLocation: null,
                                reEvaluatesOnRebuild: true,
                                setterProperty: null,
                                outerSubstitutions,
                                rootInvocation,
                                known,
                                context,
                                results);
                        }
                    }
                }
            }
        }

        foreach (var child in node.ChildOperations)
        {
            CollectLocalAssignedValues(child, methodRootOp, target, enclosingMethod, outerSubstitutions, rootInvocation, lifecycle, known, context, results);
        }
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
        OperationAnalysisContext context)
    {
        if (!visitedMembers.Add(member) || member.ContainingType is not { } declaringType)
        {
            return;
        }

        var rootModel = rootInvocation.SemanticModel;
        var baseReceiverDef = (receiverType ?? declaringType).OriginalDefinition;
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
                var insideFactoryHelper = visitedMethods.Contains(methodDef);
                var methodReEvaluates = insideFactoryHelper || lifecycle.IsPreRenderRebuildMethod(methodDef);
                var setterProp = methodDef is { MethodKind: MethodKind.PropertySet, AssociatedSymbol: IPropertySymbol sp } && !sp.IsStatic && !sp.IsIndexer
                    ? sp
                    : null;

                foreach (var syntaxRef in methodDef.DeclaringSyntaxReferences)
                {
                    var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                    var targetModel = GetSemanticModelForTree(context.Compilation, rootModel, syntaxRef.SyntaxTree);
                    foreach (var rootOp in GetOperationsForSyntax(syntax, targetModel, context.CancellationToken))
                    {
                        CollectMemberAssignedValuesInOperation(
                            rootOp,
                            rootOp,
                            methodDef,
                            member,
                            insideFactoryHelper,
                            isStrictlyDerived,
                            methodReEvaluates,
                            setterProp,
                            rootInvocation,
                            lifecycle,
                            known,
                            context,
                            assignedExpressions);
                    }
                }
            }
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
                context);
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
        IMethodSymbol enclosingMethod,
        ISymbol targetMember,
        bool insideFactoryHelper,
        bool isStrictlyDerived,
        bool methodReEvaluates,
        IPropertySymbol? setterProp,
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
                context,
                resolvedTargets,
                new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default),
                new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
            foreach (var effTarget in resolvedTargets)
            {
                if (IsMatchingInstanceMemberTarget(effTarget, targetMember))
                {
                    var occursBeforeHook = !SameOutermostOperationRoot(assignment, rootInvocation) ||
                                           IsDescendantOf(assignment, rootInvocation) ||
                                           assignment.Syntax.SpanStart < rootInvocation.Syntax.SpanStart;
                    var isExemptRenderHook = !insideFactoryHelper &&
                                             occursBeforeHook &&
                                             assignment is ISimpleAssignmentOperation &&
                                             IsRenderSiteUseReactiveVarCall(assignment.Value, enclosingMethod, rootInvocation, lifecycle, known, context);
                    if (!isExemptRenderHook)
                    {
                        var derivedLoc = isStrictlyDerived ? assignment.Target.Syntax.GetLocation() : null;
                        var canRebuild = (insideFactoryHelper || (methodReEvaluates && occursBeforeHook)) && assignment is not ICoalesceAssignmentOperation;
                        var activeSetter = assignment is not ICoalesceAssignmentOperation ? setterProp : null;
                        results.Add(new AssignedValueEntry(assignment.Value, scopeMethod: null, derivedLoc, parameterSubstitutions: null, canRebuild, activeSetter));
                    }
                }
            }
        }
        else if (node is IDeconstructionAssignmentOperation deconstruction)
        {
            CollectDeconstructionWrites(
                deconstruction,
                methodRootOp,
                enclosingMethod,
                reEvaluatesOnRebuild: insideFactoryHelper || methodReEvaluates,
                setterProperty: setterProp,
                insideFactoryHelper,
                isStrictlyDerived,
                outerSubstitutions: null,
                targetMatcher: effTarget => IsMatchingInstanceMemberTarget(effTarget, targetMember),
                derivedLocationSelector: rawLeaf => isStrictlyDerived ? rawLeaf.Syntax.GetLocation() : null,
                rootInvocation,
                lifecycle,
                known,
                context,
                results);
        }
        else if (node is IEventAssignmentOperation { Adds: true } eventAssignment)
        {
            var evTarget = UnwrapParentheses(eventAssignment.EventReference);
            if (IsMatchingInstanceMemberTarget(evTarget, targetMember))
            {
                var derivedLoc = isStrictlyDerived ? evTarget!.Syntax.GetLocation() : null;
                results.Add(new AssignedValueEntry(eventAssignment.HandlerValue, scopeMethod: null, derivedLoc, parameterSubstitutions: null, reEvaluatesOnRebuild: insideFactoryHelper));
            }
        }
        else if (node is IInvocationOperation call)
        {
            foreach (var arg in call.Arguments)
            {
                if (arg.Parameter is { RefKind: RefKind.Out or RefKind.Ref } outParam)
                {
                    var resolvedTargets = new List<IOperation>();
                    ResolveEffectiveWriteTargets(arg.Value, methodRootOp, resolvedTargets, new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
                    foreach (var effTarget in resolvedTargets)
                    {
                        if (IsMatchingInstanceMemberTarget(effTarget, targetMember))
                        {
                            var derivedLoc = isStrictlyDerived ? arg.Value.Syntax.GetLocation() : null;
                            CollectOutParameterAssignedValues(
                                call,
                                outParam,
                                derivedLoc,
                                reEvaluatesOnRebuild: insideFactoryHelper || methodReEvaluates,
                                setterProperty: setterProp,
                                outerSubstitutions: null,
                                rootInvocation,
                                known,
                                context,
                                results);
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
                enclosingMethod,
                targetMember,
                insideFactoryHelper,
                isStrictlyDerived,
                methodReEvaluates,
                setterProp,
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
            ResolveEffectiveWriteTargets(conditional.WhenTrue, methodRootOp, rootInvocation, context, resolvedTargets, visitedRefLocals, visitedRefMethods);
            ResolveEffectiveWriteTargets(conditional.WhenFalse, methodRootOp, rootInvocation, context, resolvedTargets, visitedRefLocals, visitedRefMethods);
            return;
        }

        if (unwrapped is ILocalReferenceOperation { Local: { IsRef: true } refLocal })
        {
            if (!visitedRefLocals.Add(refLocal))
            {
                return;
            }

            var refBindings = new List<IOperation>();
            CollectRefLocalBindings(methodRootOp, refLocal, refBindings);
            foreach (var binding in refBindings)
            {
                ResolveEffectiveWriteTargets(binding, methodRootOp, rootInvocation, context, resolvedTargets, visitedRefLocals, visitedRefMethods);
            }

            return;
        }

        if (unwrapped is IInvocationOperation { TargetMethod.ReturnsByRef: true } refCall &&
            ShouldInspectHelperMethod(refCall.TargetMethod, refCall.Instance, scopeMethod: null))
        {
            var refDef = refCall.TargetMethod.OriginalDefinition;
            if (visitedRefMethods.Add(refDef))
            {
                if (refDef.MethodKind == MethodKind.LocalFunction)
                {
                    var lf = FindEnclosingLocalFunctionOperation(refCall, refDef);
                    if (lf?.Body is not null)
                    {
                        var returns = new List<IOperation>();
                        CollectBodyReturnValues(lf.Body, returns);
                        foreach (var ret in returns)
                        {
                            ResolveEffectiveWriteTargets(ret, lf.Body, rootInvocation, context, resolvedTargets, visitedRefLocals, visitedRefMethods);
                        }
                    }
                }
                else
                {
                    foreach (var syntaxRef in refDef.DeclaringSyntaxReferences)
                    {
                        var syntax = syntaxRef.GetSyntax(context.CancellationToken);
                        var model = GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, syntaxRef.SyntaxTree);
                        foreach (var bodyOp in GetOperationsForSyntax(syntax, model, context.CancellationToken))
                        {
                            var returns = new List<IOperation>();
                            CollectBodyReturnValues(bodyOp, returns);
                            foreach (var ret in returns)
                            {
                                ResolveEffectiveWriteTargets(ret, bodyOp, rootInvocation, context, resolvedTargets, visitedRefLocals, visitedRefMethods);
                            }
                        }
                    }
                }
            }

            return;
        }

        resolvedTargets.Add(unwrapped);
    }

    private static void ResolveEffectiveWriteTargets(
        IOperation? rawTarget,
        IOperation methodRootOp,
        List<IOperation> resolvedTargets,
        HashSet<ILocalSymbol> visitedRefLocals)
    {
        var unwrapped = UnwrapDeconstructionTarget(rawTarget);
        if (unwrapped is null)
        {
            return;
        }

        if (unwrapped is IConditionalOperation conditional)
        {
            ResolveEffectiveWriteTargets(conditional.WhenTrue, methodRootOp, resolvedTargets, visitedRefLocals);
            ResolveEffectiveWriteTargets(conditional.WhenFalse, methodRootOp, resolvedTargets, visitedRefLocals);
            return;
        }

        if (unwrapped is ILocalReferenceOperation { Local: { IsRef: true } refLocal })
        {
            if (!visitedRefLocals.Add(refLocal))
            {
                return;
            }

            var refBindings = new List<IOperation>();
            CollectRefLocalBindings(methodRootOp, refLocal, refBindings);
            foreach (var binding in refBindings)
            {
                ResolveEffectiveWriteTargets(binding, methodRootOp, resolvedTargets, visitedRefLocals);
            }

            return;
        }

        resolvedTargets.Add(unwrapped);
    }

    private static void CollectRefLocalBindings(IOperation node, ILocalSymbol refLocal, List<IOperation> bindings)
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
            CollectRefLocalBindings(child, refLocal, bindings);
        }
    }

    private static void CollectDeconstructionWrites(
        IDeconstructionAssignmentOperation deconstruction,
        IOperation methodRootOp,
        IMethodSymbol? enclosingMethod,
        bool reEvaluatesOnRebuild,
        IPropertySymbol? setterProperty,
        bool insideFactoryHelper,
        bool isStrictlyDerived,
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
            var model = deconstruction.SemanticModel ?? GetSemanticModelForTree(context.Compilation, rootInvocation.SemanticModel, assignSyntax.SyntaxTree);
            deconInfo = model.GetDeconstructionInfo(assignSyntax);
        }

        CollectDeconstructionLevel(
            deconstruction.Target,
            deconstruction.Value,
            deconInfo,
            methodRootOp,
            enclosingMethod,
            reEvaluatesOnRebuild,
            setterProperty,
            insideFactoryHelper,
            isStrictlyDerived,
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
        IMethodSymbol? enclosingMethod,
        bool reEvaluatesOnRebuild,
        IPropertySymbol? setterProperty,
        bool insideFactoryHelper,
        bool isStrictlyDerived,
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
                        enclosingMethod,
                        reEvaluatesOnRebuild,
                        setterProperty,
                        insideFactoryHelper,
                        isStrictlyDerived,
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
                    ResolveEffectiveWriteTargets(elem, methodRootOp, resolvedTargets, new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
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
                                outerSubstitutions,
                                rootInvocation,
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
                    enclosingMethod,
                    reEvaluatesOnRebuild,
                    setterProperty,
                    insideFactoryHelper,
                    isStrictlyDerived,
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
        ResolveEffectiveWriteTargets(unwrappedTarget, methodRootOp, leafResolved, new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
        foreach (var effTarget in leafResolved)
        {
            if (targetMatcher(effTarget))
            {
                var isExemptRenderHook = !insideFactoryHelper &&
                                         IsRenderSiteUseReactiveVarCall(unwrappedValue, enclosingMethod, rootInvocation, lifecycle, known, context);
                if (!isExemptRenderHook)
                {
                    var derivedLoc = derivedLocationSelector?.Invoke(unwrappedTarget);
                    results.Add(new AssignedValueEntry(unwrappedValue, scopeMethod: null, derivedLoc, outerSubstitutions, reEvaluatesOnRebuild, setterProperty));
                }
            }
        }
    }

    private static void CollectDeconstructMethodParameterWrites(
        IMethodSymbol deconstructMethod,
        IParameterSymbol outParameter,
        IOperation receiverValue,
        Location? derivedReportLocation,
        bool reEvaluatesOnRebuild,
        IPropertySymbol? setterProperty,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results)
    {
        var definition = deconstructMethod.OriginalDefinition;
        if (definition.DeclaringSyntaxReferences.IsEmpty)
        {
            results.Add(new AssignedValueEntry(receiverValue, scopeMethod: null, derivedReportLocation, outerSubstitutions, reEvaluatesOnRebuild, setterProperty));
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
                        subst,
                        rootInvocation,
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
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results)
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
                        subst,
                        rootInvocation,
                        known,
                        context,
                        results);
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
                            subst,
                            rootInvocation,
                            known,
                            context,
                            results);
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
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        OperationAnalysisContext context,
        List<AssignedValueEntry> results)
    {
        if (node is IAssignmentOperation assignment and not IDeconstructionAssignmentOperation and not ISimpleAssignmentOperation { IsRef: true })
        {
            var resolvedTargets = new List<IOperation>();
            ResolveEffectiveWriteTargets(assignment.Target, bodyRootOp, resolvedTargets, new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
            foreach (var effTarget in resolvedTargets)
            {
                if (effTarget is IParameterReferenceOperation paramTarget &&
                    SymbolEqualityComparer.Default.Equals(paramTarget.Parameter.OriginalDefinition, targetParam))
                {
                    results.Add(new AssignedValueEntry(assignment.Value, scopeMethod: null, derivedReportLocation, parameterSubstitutions, reEvaluatesOnRebuild, setterProperty));
                }
            }
        }
        else if (node is IDeconstructionAssignmentOperation deconstruction)
        {
            var pairs = new List<(IOperation TargetLeaf, IOperation ValueExpr)>();
            CollectDeconstructionPairs(deconstruction.Target, deconstruction.Value, pairs);
            foreach (var pair in pairs)
            {
                var resolvedTargets = new List<IOperation>();
                ResolveEffectiveWriteTargets(pair.TargetLeaf, bodyRootOp, resolvedTargets, new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
                foreach (var effTarget in resolvedTargets)
                {
                    if (effTarget is IParameterReferenceOperation paramLeaf &&
                        SymbolEqualityComparer.Default.Equals(paramLeaf.Parameter.OriginalDefinition, targetParam))
                    {
                        results.Add(new AssignedValueEntry(pair.ValueExpr, scopeMethod: null, derivedReportLocation, parameterSubstitutions, reEvaluatesOnRebuild, setterProperty));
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
                    ResolveEffectiveWriteTargets(arg.Value, bodyRootOp, resolvedTargets, new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
                    foreach (var effTarget in resolvedTargets)
                    {
                        if (effTarget is IParameterReferenceOperation forwardedParam &&
                            SymbolEqualityComparer.Default.Equals(forwardedParam.Parameter.OriginalDefinition, targetParam))
                        {
                            CollectOutParameterAssignedValues(
                                nestedCall,
                                nestedOut,
                                derivedReportLocation,
                                reEvaluatesOnRebuild,
                                setterProperty,
                                parameterSubstitutions,
                                rootInvocation,
                                known,
                                context,
                                results);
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
                parameterSubstitutions,
                rootInvocation,
                known,
                context,
                results);
        }
    }

    private static bool IsRenderSiteUseReactiveVarCall(
        IOperation expr,
        IMethodSymbol? enclosingMethod,
        IInvocationOperation rootInvocation,
        LifecycleContext lifecycle,
        KnownSymbols known,
        OperationAnalysisContext context)
    {
        for (IOperation? current = expr; current is not null; current = current.Parent)
        {
            if (current == rootInvocation)
            {
                return false;
            }
        }

        if (!SameOutermostOperationRoot(expr, rootInvocation) && !lifecycle.IsRenderExecutionMethod(enclosingMethod))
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
        OperationAnalysisContext context)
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
                    context);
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
                        context);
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
                                context);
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
        CancellationToken cancellationToken)
    {
        chain = default;
        location = operation.Syntax.GetLocation();

        var reversed = new List<ISymbol>(capacity: 4);
        IOperation? current = UnwrapParentheses(operation);
        IConditionalAccessOperation? outermostConditional = null;
        HashSet<ILocalSymbol>? expandedLocals = null;
        HashSet<IParameterSymbol>? expandedParams = null;

        while (current is not null)
        {
            switch (current)
            {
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
            if (unwrappedRhs is not null && TryExtractMemberChain(unwrappedRhs, scopeMethod: null, parameterSubstitutions: null, rootInvocation, known, compilation, out var aliasChain, out _, cancellationToken))
            {
                var builder = ImmutableArray.CreateBuilder<ISymbol>(aliasChain.Length + capturedChain.Length - 1);
                builder.AddRange(aliasChain);
                for (var i = 1; i < capturedChain.Length; i++)
                {
                    builder.Add(capturedChain[i]);
                }

                return IsSatisfiedByDependencies(builder.ToImmutable(), dependencies, rootInvocation, compilation, known, depth + 1, cancellationToken);
            }

            if (capturedChain.Length == 1 && unwrappedRhs is not null && IsPureDeterministicExpression(unwrappedRhs))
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

    private static bool IsPureDeterministicExpression(IOperation operation)
    {
        if (operation is IInvocationOperation or IObjectCreationOperation or IDynamicInvocationOperation or IAwaitOperation)
        {
            return false;
        }

        foreach (var child in operation.ChildOperations)
        {
            if (!IsPureDeterministicExpression(child))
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
