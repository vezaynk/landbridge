using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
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
/// Modeled after React's <c>react-hooks/exhaustive-deps</c>, this analyzer inspects hook arguments (including Razor
/// <c>#line</c>-mapped <c>.razor.g.cs</c> output) and stays deliberately conservative whenever control or data flow is
/// ambiguous so that it produces zero false positives and runs instantaneously in the IDE:
/// </para>
/// <list type="bullet">
/// <item>Single-assigned outer locals initialized at declaration are traced into their initializer; multi-assigned or
/// <c>ref</c>/<c>out</c> reactive stream locals stay silent, whereas mutable value locals report unless listed in <c>dependencies</c>.</item>
/// <item>Non-overridable computed property getters and private reactive-stream fields or auto-properties written exclusively in
/// one-time initialization sites (field/property initializers, constructors, <c>OnInitialized</c>, <c>OnInitializedAsync</c>) are
/// walked; stream members written anywhere else or settable outside the declaring component stay silent.</item>
/// <item>Direct calls and same-instance method groups targeting non-overridable/sealed/static methods or outer local functions in
/// source are inlined; virtual/interface calls, delegate invocations, and indexed collection delegates stay silent on callee bodies.</item>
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

    private const int MaxInlineDepth = 16;

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null) { throw new ArgumentNullException(nameof(context)); }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static startContext =>
        {
            if (KnownSymbols.TryCreate(startContext.Compilation) is { } known)
            {
                startContext.RegisterOperationAction(opContext => AnalyzeInvocation(opContext, known), OperationKind.Invocation);
            }
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, KnownSymbols known)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var targetMethod = invocation.TargetMethod;
        if (targetMethod.Name is not ("UseLiveQuery" or "UseLiveValue" or "UseLiveRow") ||
            !known.IsHookHost(targetMethod.ContainingType) ||
            known.IsHookHost(context.ContainingSymbol?.ContainingType))
        {
            return;
        }

        var inspectedArgs = FindInspectedArguments(invocation);
        if (inspectedArgs.Count == 0) { return; }

        var state = new WalkState(invocation, known, context);
        CollectDependencies(invocation, state);
        foreach (var arg in inspectedArgs)
        {
            WalkOperation(arg.Value, arg.Syntax, scopeMethod: null, insideDeferredFactory: false, locationOverride: null, parameterSubstitutions: null, inlineDepth: 0, state);
        }
    }

    private static List<IArgumentOperation> FindInspectedArguments(IInvocationOperation invocation)
    {
        var results = new List<IArgumentOperation>(capacity: 3);
        var methodName = invocation.TargetMethod.Name;
        foreach (var arg in invocation.Arguments)
        {
            if (arg.ArgumentKind == ArgumentKind.DefaultValue) { continue; }
            var paramName = arg.Parameter?.Name;
            if ((methodName == "UseLiveQuery" && paramName is "query" or "pipeline" or "waitFor" or "order" or "comparer") ||
                (methodName == "UseLiveValue" && paramName is "value" or "initial") ||
                (methodName == "UseLiveRow" && paramName == "comparer"))
            {
                results.Add(arg);
            }
        }

        return results;
    }

    private static void CollectDependencies(IInvocationOperation invocation, WalkState state)
    {
        var activeLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        foreach (var arg in invocation.Arguments)
        {
            if (arg.ArgumentKind != ArgumentKind.DefaultValue && arg.Parameter?.Name is "dependencies" or "limit" or "table" or "rowKey")
            {
                CollectDependencyPaths(arg.Value, state, activeLocals);
            }
        }
    }

    private static void CollectDependencyPaths(IOperation? operation, WalkState state, HashSet<ILocalSymbol> activeLocals)
    {
        var current = UnwrapValueConversions(operation);
        if (current is null || (current.ConstantValue.HasValue && current.ConstantValue.Value is null)) { return; }

        switch (current)
        {
            case ITupleOperation tuple:
                foreach (var element in tuple.Elements) { CollectDependencyPaths(element, state, activeLocals); }
                return;

            case IAnonymousObjectCreationOperation anonymousObject:
                foreach (var init in anonymousObject.Initializers)
                {
                    CollectDependencyPaths(init is ISimpleAssignmentOperation a ? a.Value : init, state, activeLocals);
                }
                return;

            case IObjectCreationOperation objectCreation when KnownSymbols.IsTupleConstruction(objectCreation.Type):
                foreach (var arg in objectCreation.Arguments) { CollectDependencyPaths(arg.Value, state, activeLocals); }
                return;

            case IInvocationOperation tupleCreate when state.Known.IsTupleFactoryMethod(tupleCreate.TargetMethod):
                foreach (var arg in tupleCreate.Arguments) { CollectDependencyPaths(arg.Value, state, activeLocals); }
                return;

            case IConditionalAccessOperation conditionalAccess:
                CollectDependencyPaths(conditionalAccess.WhenNotNull, state, activeLocals);
                return;

            default:
                if (TryExtractMemberChain(current, rootArgSyntax: null, scopeMethod: null, parameterSubstitutions: null, state, out var chain, out _))
                {
                    AddDependencyChainWithLocalAliases(chain, state, activeLocals);
                    return;
                }

                var innerCandidates = new HashSet<CapturePath>();
                CollectCandidateChainsInExpression(current, state, innerCandidates);
                if (innerCandidates.Count == 1)
                {
                    foreach (var single in innerCandidates) { AddDependencyChainWithLocalAliases(single.Symbols, state, activeLocals); }
                }
                return;
        }
    }

    private static void AddDependencyChainWithLocalAliases(ImmutableArray<ISymbol> chain, WalkState state, HashSet<ILocalSymbol> activeLocals)
    {
        state.DependencyPaths.Add(new CapturePath(chain));
        if (chain.Length == 0 || chain[0] is not ILocalSymbol depLocal || !activeLocals.Add(depLocal) || activeLocals.Count > 8) { return; }

        try
        {
            if (TryGetSingleDeclarationInitializer(depLocal, state, out var localRhs) && localRhs is not null)
            {
                if (chain.Length == 1)
                {
                    CollectDependencyPaths(localRhs, state, activeLocals);
                }
                else if (UnwrapValueConversions(localRhs) is { } unwrappedRhs &&
                         TryExtractMemberChain(unwrappedRhs, rootArgSyntax: null, scopeMethod: null, parameterSubstitutions: null, state, out var aliasRootChain, out _))
                {
                    AddDependencyChainWithLocalAliases(ReplaceChainRoot(aliasRootChain, chain), state, activeLocals);
                }
            }
        }
        finally
        {
            activeLocals.Remove(depLocal);
        }
    }

    private static void CollectCandidateChainsInExpression(IOperation? node, WalkState state, HashSet<CapturePath> candidates)
    {
        if (node is null || node.ConstantValue.HasValue || node is INameOfOperation or ITypeOfOperation or ISizeOfOperation) { return; }

        if (node is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IPropertyReferenceOperation &&
            !IsPrefixOfLargerMemberChain(node) &&
            TryExtractMemberChain(node, rootArgSyntax: null, scopeMethod: null, parameterSubstitutions: null, state, out var chain, out _) &&
            !IsExemptChainWithLocalAliases(chain, state, depth: 0))
        {
            candidates.Add(new CapturePath(chain));
        }

        foreach (var child in node.ChildOperations) { CollectCandidateChainsInExpression(child, state, candidates); }
    }

    private static void WalkOperation(
        IOperation? operation,
        SyntaxNode? rootArgSyntax,
        IMethodSymbol? scopeMethod,
        bool insideDeferredFactory,
        Location? locationOverride,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions,
        int inlineDepth,
        WalkState state)
    {
        if (operation is null) { return; }
        state.Context.CancellationToken.ThrowIfCancellationRequested();
        if (operation.ConstantValue.HasValue || operation is INameOfOperation or ITypeOfOperation or ISizeOfOperation) { return; }

        if (!insideDeferredFactory &&
            operation is IInvocationOperation { TargetMethod.Name: "UseReactiveVar" } reactiveVarCall &&
            state.Known.IsHookHost(reactiveVarCall.TargetMethod.ContainingType))
        {
            return;
        }

        if (operation is IAnonymousFunctionOperation anonymousFunc)
        {
            WalkOperation(anonymousFunc.Body, rootArgSyntax, scopeMethod ?? anonymousFunc.Symbol, insideDeferredFactory: true, locationOverride, parameterSubstitutions, inlineDepth, state);
            return;
        }

        if (operation is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IPropertyReferenceOperation)
        {
            if (operation is IParameterReferenceOperation substParamRef &&
                parameterSubstitutions is not null &&
                parameterSubstitutions.TryGetValue(substParamRef.Parameter.OriginalDefinition, out var substitutedExpr) &&
                !IsPrefixOfLargerMemberChain(operation, state, parameterSubstitutions))
            {
                WalkOperation(substitutedExpr, rootArgSyntax: null, scopeMethod: null, insideDeferredFactory, locationOverride ?? substParamRef.Syntax.GetLocation(), parameterSubstitutions.Remove(substParamRef.Parameter.OriginalDefinition), inlineDepth + 1, state);
                return;
            }

            if (operation is ILocalReferenceOperation localRef &&
                !localRef.Local.IsConst &&
                !IsDeclaredWithinInspectedScope(localRef.Local, rootArgSyntax, scopeMethod) &&
                state.Known.ShouldInspectLocalInitializer(localRef.Local.Type))
            {
                if (!IsLocalDirectlyInDependencies(localRef.Local, state.DependencyPaths) &&
                    state.VisitedLocals.Add(localRef.Local) &&
                    TryGetSingleDeclarationInitializer(localRef.Local, state, out var localInit) &&
                    localInit is not null)
                {
                    WalkOperation(localInit, rootArgSyntax: null, scopeMethod: null, insideDeferredFactory: false, locationOverride ?? localRef.Syntax.GetLocation(), parameterSubstitutions: null, inlineDepth + 1, state);
                }
            }
            else if (operation is IFieldReferenceOperation fieldRef &&
                     !fieldRef.Field.IsStatic && !fieldRef.Field.IsConst &&
                     MayBeThisInstance(fieldRef.Instance, state, parameterSubstitutions) &&
                     !state.Known.HasInjectAttribute(fieldRef.Field) &&
                     state.Known.IsStoredStreamMemberType(fieldRef.Field.Type))
            {
                TryAnalyzeOneTimeInitializedStreamMember(fieldRef.Field.OriginalDefinition, locationOverride ?? fieldRef.Syntax.GetLocation(), inlineDepth + 1, state);
            }
            else if (operation is IPropertyReferenceOperation propRef &&
                     !propRef.Property.IsStatic && !propRef.Property.IsIndexer && propRef.Arguments.IsEmpty &&
                     MayBeThisInstance(propRef.Instance, state, parameterSubstitutions) &&
                     !state.Known.HasInjectAttributeWithOverrides(propRef.Property) &&
                     !KnownSymbols.IsComponentParameterSymbol(propRef.Property))
            {
                var propReportLocation = locationOverride ?? propRef.Syntax.GetLocation();
                var canonicalProp = CanonicalizeMemberSymbol(propRef.Property);

                if (KnownSymbols.IsAutoProperty(propRef.Property))
                {
                    if (!propRef.Property.IsVirtual && !propRef.Property.IsAbstract && !propRef.Property.IsOverride &&
                        state.Known.IsStoredStreamMemberType(propRef.Property.Type))
                    {
                        TryAnalyzeOneTimeInitializedStreamMember(canonicalProp, propReportLocation, inlineDepth + 1, state);
                    }
                }
                else if (propRef.Property.GetMethod is { IsAbstract: false, IsExtern: false } getter && IsNonOverridableMethod(getter))
                {
                    if (propRef.Property.SetMethod is null && !IsPrefixOfLargerMemberChain(propRef, state, parameterSubstitutions))
                    {
                        var propChain = ImmutableArray.Create<ISymbol>(propRef.Property);
                        if ((state.Known.EndsOnDirectOnlyExemptObject(propChain) || !IsSatisfiedByDependencies(propChain, state, depth: 0)) &&
                            state.VisitedMembers.Add(canonicalProp))
                        {
                            TryAnalyzeReferencedMethod(getter, propRef, propReportLocation, calleeSubstitutions: null, insideDeferredFactory, inlineDepth + 1, state);
                        }
                        foreach (var child in operation.ChildOperations)
                        {
                            WalkOperation(child, rootArgSyntax, scopeMethod, insideDeferredFactory, locationOverride, parameterSubstitutions, inlineDepth, state);
                        }
                        return;
                    }

                    if (state.Known.ShouldInspectLocalInitializer(propRef.Property.Type) && state.VisitedMembers.Add(canonicalProp))
                    {
                        TryAnalyzeReferencedMethod(getter, propRef, propReportLocation, calleeSubstitutions: null, insideDeferredFactory, inlineDepth + 1, state);
                    }
                }
            }

            if (!IsPureWriteOrStatementCounter(operation) &&
                !IsPrefixOfLargerMemberChain(operation, state, parameterSubstitutions) &&
                TryExtractMemberChain(operation, rootArgSyntax, scopeMethod, parameterSubstitutions, state, out var chain, out var chainLocation, allowPartialThisReceiver: true) &&
                !IsExemptChainWithLocalAliases(chain, state, depth: 0) &&
                !IsSatisfiedByDependencies(chain, state, depth: 0) &&
                state.ReportedPaths.Add(new CapturePath(chain)))
            {
                state.Context.ReportDiagnostic(Diagnostic.Create(Rule, locationOverride ?? chainLocation, new CapturePath(chain).DisplayName));
            }
        }
        else if (operation is IInvocationOperation innerCall && inlineDepth < MaxInlineDepth)
        {
            var resolved = innerCall.TargetMethod.ReducedFrom ?? innerCall.TargetMethod;
            var instance = innerCall.TargetMethod.ReducedFrom is not null ? null : innerCall.Instance;
            if (ShouldInspectHelperMethod(resolved, instance, rootArgSyntax, scopeMethod, state, parameterSubstitutions))
            {
                var subst = BuildParameterSubstitutions(innerCall, resolved, parameterSubstitutions, rootArgSyntax, scopeMethod, state);
                TryAnalyzeReferencedMethod(resolved, innerCall, locationOverride ?? innerCall.Syntax.GetLocation(), subst, insideDeferredFactory, inlineDepth + 1, state);
            }
        }
        else if (operation is IMethodReferenceOperation innerMethodRef && inlineDepth < MaxInlineDepth)
        {
            var resolved = innerMethodRef.Method.ReducedFrom ?? innerMethodRef.Method;
            var instance = innerMethodRef.Method.ReducedFrom is not null ? null : innerMethodRef.Instance;
            if (ShouldInspectHelperMethod(resolved, instance, rootArgSyntax, scopeMethod, state, parameterSubstitutions))
            {
                TryAnalyzeReferencedMethod(resolved, innerMethodRef, locationOverride ?? innerMethodRef.Syntax.GetLocation(), calleeSubstitutions: null, insideDeferredFactory: true, inlineDepth + 1, state);
            }
        }

        foreach (var child in operation.ChildOperations)
        {
            WalkOperation(child, rootArgSyntax, scopeMethod, insideDeferredFactory, locationOverride, parameterSubstitutions, inlineDepth, state);
        }
    }

    private static bool ShouldInspectHelperMethod(
        IMethodSymbol method,
        IOperation? instance,
        SyntaxNode? rootArgSyntax,
        IMethodSymbol? scopeMethod,
        WalkState state,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions)
    {
        var def = method.OriginalDefinition;
        if (def.IsImplicitlyDeclared || def.IsExtern || def.IsAbstract || BodyReferences(def).IsEmpty) { return false; }
        if (def.MethodKind == MethodKind.LocalFunction) { return !IsDeclaredWithinInspectedScope(def, rootArgSyntax, scopeMethod); }
        return def.MethodKind == MethodKind.Ordinary &&
               def.ContainingType?.TypeKind != TypeKind.Interface &&
               IsNonOverridableMethod(def) &&
               (def.IsStatic || MayBeThisInstance(instance, state, parameterSubstitutions));
    }

    private static bool IsNonOverridableMethod(IMethodSymbol method) =>
        method.IsStatic || (!method.IsAbstract && ((!method.IsVirtual && !method.IsOverride) || method.IsSealed || method.ContainingType?.IsSealed == true));

    private static ImmutableDictionary<IParameterSymbol, IOperation>? BuildParameterSubstitutions(
        IInvocationOperation call,
        IMethodSymbol resolvedMethod,
        ImmutableDictionary<IParameterSymbol, IOperation>? outerSubstitutions,
        SyntaxNode? rootArgSyntax,
        IMethodSymbol? scopeMethod,
        WalkState state)
    {
        var def = resolvedMethod.OriginalDefinition;
        if (def.Parameters.IsEmpty) { return null; }

        ImmutableDictionary<IParameterSymbol, IOperation>.Builder? builder = null;
        void TryBind(IParameterSymbol param, IOperation value)
        {
            var unwrapped = UnwrapValueConversions(value);
            var canSubst = MayBeThisInstance(unwrapped, state, outerSubstitutions) ||
                           (unwrapped is not null &&
                            TryExtractMemberChain(unwrapped, rootArgSyntax, scopeMethod, outerSubstitutions, state, out var chain, out _) &&
                            IsExemptChainWithLocalAliases(chain, state, depth: 0));
            if (param.RefKind == RefKind.None && canSubst && !IsParameterMutatedInMethod(param, def, state))
            {
                builder ??= ImmutableDictionary.CreateBuilder<IParameterSymbol, IOperation>(SymbolEqualityComparer.Default);
                builder[param] = value;
            }
        }

        if (call.TargetMethod.ReducedFrom is not null && call.Instance is { } reducedReceiver) { TryBind(def.Parameters[0], reducedReceiver); }

        var offset = call.TargetMethod.ReducedFrom is not null ? 1 : 0;
        foreach (var arg in call.Arguments)
        {
            if (arg.ArgumentKind != ArgumentKind.DefaultValue && arg.Parameter is { RefKind: RefKind.None } p &&
                (uint)(p.Ordinal + offset) < (uint)def.Parameters.Length)
            {
                TryBind(def.Parameters[p.Ordinal + offset], arg.Value);
            }
        }

        return builder?.ToImmutable();
    }

    private static bool IsParameterMutatedInMethod(IParameterSymbol parameter, IMethodSymbol methodDef, WalkState state)
    {
        foreach (var syntaxRef in BodyReferences(methodDef))
        {
            var syntax = syntaxRef.GetSyntax(state.Context.CancellationToken);
            var model = state.GetSemanticModel(syntaxRef.SyntaxTree);
            if (HasAnyWriteOrRefToSymbol(syntax, parameter, model, ignoreNode: null, state.Context.CancellationToken)) { return true; }
        }

        return false;
    }

    private static void TryAnalyzeReferencedMethod(
        IMethodSymbol method,
        IOperation callSiteOperation,
        Location reportLocation,
        ImmutableDictionary<IParameterSymbol, IOperation>? calleeSubstitutions,
        bool insideDeferredFactory,
        int inlineDepth,
        WalkState state)
    {
        var def = method.OriginalDefinition;
        if (!state.ActiveMethodStack.Add(def)) { return; }
        if (calleeSubstitutions is not { IsEmpty: false } && !state.VisitedNoSubstMethods.Add(def))
        {
            state.ActiveMethodStack.Remove(def);
            return;
        }

        try
        {
            if (def.MethodKind == MethodKind.LocalFunction)
            {
                if (FindEnclosingLocalFunctionOperation(callSiteOperation, def)?.Body is { } localBody)
                {
                    WalkOperation(localBody, rootArgSyntax: null, def, insideDeferredFactory, reportLocation, calleeSubstitutions, inlineDepth, state);
                }
                return;
            }

            foreach (var syntaxRef in BodyReferences(def))
            {
                var syntax = syntaxRef.GetSyntax(state.Context.CancellationToken);
                var model = state.GetSemanticModel(syntaxRef.SyntaxTree);
                foreach (var bodyOp in GetOperationsForSyntax(syntax, model, state.Context.CancellationToken))
                {
                    WalkOperation(bodyOp, rootArgSyntax: null, def, insideDeferredFactory, reportLocation, calleeSubstitutions, inlineDepth, state);
                }
            }
        }
        finally
        {
            state.ActiveMethodStack.Remove(def);
        }
    }

    private static bool TryGetSingleDeclarationInitializer(ILocalSymbol local, WalkState state, out IOperation? initializer)
    {
        initializer = null;
        var ct = state.Context.CancellationToken;
        if (local.IsRef || local.DeclaringSyntaxReferences.Length != 1 ||
            local.DeclaringSyntaxReferences[0].GetSyntax(ct) is not VariableDeclaratorSyntax { Initializer: not null } declSyntax)
        {
            return false;
        }

        var model = state.GetSemanticModel(declSyntax.SyntaxTree);
        if (model.GetOperation(declSyntax, ct) is not IVariableDeclaratorOperation { Initializer.Value: { } initOp }) { return false; }

        SyntaxNode bodySyntax = declSyntax;
        while (bodySyntax.Parent is not null &&
               bodySyntax is not (BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or CompilationUnitSyntax) &&
               bodySyntax.Parent is not (TypeDeclarationSyntax or NamespaceDeclarationSyntax or FileScopedNamespaceDeclarationSyntax or CompilationUnitSyntax))
        {
            bodySyntax = bodySyntax.Parent;
        }

        if (HasAnyWriteOrRefToSymbol(bodySyntax, local, model, ignoreNode: declSyntax, ct)) { return false; }
        initializer = initOp;
        return true;
    }

    private static void TryAnalyzeOneTimeInitializedStreamMember(ISymbol member, Location reportLocation, int inlineDepth, WalkState state)
    {
        if (!state.VisitedMembers.Add(member) || member.ContainingType is not { } declaringType) { return; }

        var isReactiveVarMember = state.Known.IsReactiveVarType(KnownSymbols.GetSymbolType(member));
        var privatelyOwned = member switch
        {
            IFieldSymbol field => field.DeclaredAccessibility == Accessibility.Private || (!isReactiveVarMember && field.IsReadOnly),
            IPropertySymbol prop => (!isReactiveVarMember || prop.DeclaredAccessibility == Accessibility.Private) &&
                                    (prop.SetMethod is null || prop.SetMethod.DeclaredAccessibility == Accessibility.Private),
            _ => false,
        };
        if (!privatelyOwned) { return; }

        var ct = state.Context.CancellationToken;
        var oneTimeWrites = new List<(IOperation Value, IMethodSymbol? EnclosingMethod)>();
        foreach (var syntaxRef in member.DeclaringSyntaxReferences)
        {
            var syntax = syntaxRef.GetSyntax(ct);
            CollectMemberDeclarationInitializers(syntax, state.GetSemanticModel(syntaxRef.SyntaxTree), oneTimeWrites, ct);
        }

        foreach (var typeRef in declaringType.DeclaringSyntaxReferences)
        {
            SemanticModel? model = null;
            foreach (var id in typeRef.GetSyntax(ct).DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (!string.Equals(id.Identifier.ValueText, member.Name, StringComparison.Ordinal)) { continue; }
                model ??= state.GetSemanticModel(typeRef.SyntaxTree);
                var op = GetOperationForIdentifier(model, id, ct);
                if (!MatchesDirectMember(op, member, state, out var onThis)) { continue; }

                if (isReactiveVarMember &&
                    UnwrapValueConversionsParent(op!) is IPropertyReferenceOperation { Property.Name: "Value" } valueProp &&
                    IsWriteOrRefOperation(valueProp, out _))
                {
                    return;
                }

                if (!IsWriteOrRefOperation(op!, out var assignedRhs)) { continue; }
                if (assignedRhs is null || !onThis ||
                    model.GetEnclosingSymbol(id.SpanStart, ct) is not IMethodSymbol enclosingMethod ||
                    !IsOneTimeInitializationMethod(enclosingMethod, declaringType))
                {
                    return;
                }

                oneTimeWrites.Add((assignedRhs, enclosingMethod.OriginalDefinition));
            }
        }

        foreach (var (rhs, enclosingMethod) in oneTimeWrites)
        {
            WalkOperation(rhs, rootArgSyntax: null, enclosingMethod, insideDeferredFactory: true, reportLocation, parameterSubstitutions: null, inlineDepth, state);
        }
    }

    private static bool IsOneTimeInitializationMethod(IMethodSymbol method, INamedTypeSymbol declaringType) =>
        !method.IsStatic &&
        SymbolEqualityComparer.Default.Equals(method.ContainingType, declaringType) &&
        (method.MethodKind == MethodKind.Constructor ||
         (method.MethodKind == MethodKind.Ordinary && method.Parameters.IsEmpty && method.Name is "OnInitialized" or "OnInitializedAsync"));

    private static void CollectMemberDeclarationInitializers(
        SyntaxNode syntax,
        SemanticModel model,
        List<(IOperation Value, IMethodSymbol? EnclosingMethod)> results,
        CancellationToken ct)
    {
        var op = model.GetOperation(syntax, ct);
        if (op is ISymbolInitializerOperation initializer) { results.Add((initializer.Value, null)); return; }
        if (op is IVariableDeclaratorOperation { Initializer.Value: { } varInit }) { results.Add((varInit, null)); return; }
        foreach (var child in syntax.ChildNodes()) { CollectMemberDeclarationInitializers(child, model, results, ct); }
    }

    private static IOperation? GetOperationForIdentifier(SemanticModel model, IdentifierNameSyntax id, CancellationToken ct)
    {
        SyntaxNode target = id.Parent switch
        {
            MemberAccessExpressionSyntax ma when ma.Name == id => ma,
            MemberBindingExpressionSyntax mb when mb.Name == id => mb,
            _ => id,
        };
        return model.GetOperation(target, ct);
    }

    private static bool HasAnyWriteOrRefToSymbol(
        SyntaxNode scopeSyntax,
        ISymbol targetSymbol,
        SemanticModel? precomputedModel,
        SyntaxNode? ignoreNode,
        CancellationToken ct,
        Compilation? compilation = null)
    {
        SemanticModel? model = precomputedModel;
        foreach (var id in scopeSyntax.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (id == ignoreNode || !string.Equals(id.Identifier.ValueText, targetSymbol.Name, StringComparison.Ordinal)) { continue; }
#pragma warning disable RS1030
            model ??= compilation!.GetSemanticModel(scopeSyntax.SyntaxTree);
#pragma warning restore RS1030
            var op = model.GetOperation(id, ct);
            var matched = (op is ILocalReferenceOperation l && SymbolEqualityComparer.Default.Equals(l.Local, targetSymbol)) ||
                          (op is IParameterReferenceOperation p && SymbolEqualityComparer.Default.Equals(p.Parameter.OriginalDefinition, targetSymbol));
            if (matched && IsWriteOrRefOperation(op!, out _)) { return true; }
        }

        return false;
    }

    private static bool IsWriteOrRefOperation(IOperation referenceOp, out IOperation? simpleOrCoalesceRhs)
    {
        simpleOrCoalesceRhs = null;
        var current = referenceOp;
        while (current.Parent is IParenthesizedOperation paren) { current = paren; }

        switch (current.Parent)
        {
            case ISimpleAssignmentOperation simple when simple.Target == current:
                simpleOrCoalesceRhs = simple.IsRef ? null : simple.Value;
                return true;
            case ICoalesceAssignmentOperation coalesce when coalesce.Target == current:
                simpleOrCoalesceRhs = coalesce.Value;
                return true;
            case IAssignmentOperation assign when assign.Target == current:
            case IIncrementOrDecrementOperation incDec when incDec.Target == current:
            case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out }:
                return true;
        }

        for (var anc = current; anc.Parent is not null; anc = anc.Parent)
        {
            if (anc.Parent is IParenthesizedOperation or IConversionOperation or ITupleOperation) { continue; }
            if ((anc.Parent is IDeconstructionAssignmentOperation d && d.Target == anc) ||
                (anc.Parent is IForEachLoopOperation fe && fe.LoopControlVariable == anc))
            {
                return true;
            }
            break;
        }

        for (var refAnc = current; refAnc.Parent is not null; refAnc = refAnc.Parent)
        {
            if (refAnc.Parent is IParenthesizedOperation or IConditionalOperation or ISwitchExpressionOperation or ISwitchExpressionArmOperation or IVariableInitializerOperation)
            {
                continue;
            }

            if (refAnc.Parent is IVariableDeclaratorOperation { Symbol.IsRef: true } or ISimpleAssignmentOperation { IsRef: true } or IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out })
            {
                return true;
            }

            if (refAnc.Parent is IReturnOperation ret) { return IsInsideRefReturningCallable(ret); }
            break;
        }

        return false;
    }

    private static bool IsInsideRefReturningCallable(IOperation op)
    {
        for (var current = op.Parent; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation anon) { return anon.Symbol.ReturnsByRef || anon.Symbol.ReturnsByRefReadonly; }
            if (current is ILocalFunctionOperation localFunc) { return localFunc.Symbol.ReturnsByRef || localFunc.Symbol.ReturnsByRefReadonly; }
        }

        return op.SemanticModel?.GetEnclosingSymbol(op.Syntax.SpanStart) is IMethodSymbol m && (m.ReturnsByRef || m.ReturnsByRefReadonly);
    }

    private static bool MatchesDirectMember(IOperation? op, ISymbol targetMember, WalkState state, out bool receiverIsThis)
    {
        receiverIsThis = false;
        var unwrapped = UnwrapParentheses(op);
        if (unwrapped is IFieldReferenceOperation f && SymbolEqualityComparer.Default.Equals(f.Field.OriginalDefinition, targetMember))
        {
            receiverIsThis = IsThisInstance(f.Instance, state);
            return true;
        }

        if (unwrapped is IPropertyReferenceOperation p && AreEquivalentMemberSymbols(p.Property, targetMember))
        {
            receiverIsThis = IsThisInstance(p.Instance, state);
            return true;
        }

        return false;
    }

    private static bool IsLocalDirectlyInDependencies(ILocalSymbol local, List<CapturePath> dependencies) =>
        dependencies.Any(dep => dep.Symbols.Length == 1 && SymbolEqualityComparer.Default.Equals(dep.Symbols[0], local));

    private static bool IsExemptChainWithLocalAliases(ImmutableArray<ISymbol> chain, WalkState state, int depth) =>
        state.Known.IsExemptChain(chain) ||
        (depth < 6 && chain.Length > 0 && chain[0] is ILocalSymbol local &&
         TryGetSingleDeclarationInitializer(local, state, out var rhs) &&
         UnwrapValueConversions(rhs) is { } unwrappedRhs &&
         ((chain.Length == 1 && IsThisInstance(unwrappedRhs, state)) ||
          (TryExtractMemberChain(unwrappedRhs, rootArgSyntax: null, scopeMethod: null, parameterSubstitutions: null, state, out var aliasChain, out _) &&
           IsExemptChainWithLocalAliases(ReplaceChainRoot(aliasChain, chain), state, depth + 1))));

    private static bool IsSatisfiedByDependencies(ImmutableArray<ISymbol> capturedChain, WalkState state, int depth)
    {
        if (state.DependencyPaths.Count == 0) { return false; }

        foreach (var dep in state.DependencyPaths)
        {
            if (dep.Symbols.Length <= capturedChain.Length &&
                IsPrefixMatch(dep.Symbols, capturedChain) &&
                !(dep.Symbols.Length < capturedChain.Length &&
                  state.Known.EndsOnDirectOnlyExemptObject(dep.Symbols) &&
                  !state.Known.IsValueEqualStructMemberCoveredByPrefix(dep.Symbols, capturedChain)))
            {
                return true;
            }
        }

        if (depth < 6 && capturedChain.Length > 0 && capturedChain[0] is ILocalSymbol local &&
            TryGetSingleDeclarationInitializer(local, state, out var rhs) &&
            UnwrapValueConversions(rhs) is { } unwrappedRhs)
        {
            if (TryExtractMemberChain(unwrappedRhs, rootArgSyntax: null, scopeMethod: null, parameterSubstitutions: null, state, out var aliasChain, out _))
            {
                return IsSatisfiedByDependencies(ReplaceChainRoot(aliasChain, capturedChain), state, depth + 1);
            }

            if (capturedChain.Length == 1 && IsPureDeterministicExpression(unwrappedRhs))
            {
                var innerCandidates = new HashSet<CapturePath>();
                CollectCandidateChainsInExpression(unwrappedRhs, state, innerCandidates);
                return innerCandidates.Count > 0 && innerCandidates.All(c => IsSatisfiedByDependencies(c.Symbols, state, depth + 1));
            }
        }

        return false;
    }

    private static ImmutableArray<ISymbol> ReplaceChainRoot(ImmutableArray<ISymbol> newRoot, ImmutableArray<ISymbol> original) =>
        newRoot.AddRange(original.RemoveAt(0));

    private static bool IsPureDeterministicExpression(IOperation operation) =>
        operation is not (IInvocationOperation or IObjectCreationOperation or IDynamicInvocationOperation or IAwaitOperation) &&
        operation.ChildOperations.All(IsPureDeterministicExpression);

    private static bool TryExtractMemberChain(
        IOperation operation,
        SyntaxNode? rootArgSyntax,
        IMethodSymbol? scopeMethod,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions,
        WalkState state,
        out ImmutableArray<ISymbol> chain,
        out Location location,
        bool allowPartialThisReceiver = false)
    {
        chain = default;
        location = operation.Syntax.GetLocation();

        var reversed = new List<ISymbol>(capacity: 4);
        var current = UnwrapValueConversions(operation);
        IConditionalAccessOperation? outermostConditional = null;
        HashSet<IParameterSymbol>? expandedParams = null;
        HashSet<ILocalSymbol>? expandedInnerLocals = null;
        HashSet<IOperation>? visitedOps = null;

        while (current is not null)
        {
            if (!(visitedOps ??= []).Add(current) || visitedOps.Count > 32) { return false; }

            switch (current)
            {
                case not null when reversed.Count > 0 && MatchesThisReceiver(current, allowPartialThisReceiver, state, parameterSubstitutions):
                    current = null;
                    break;

                case IConditionalAccessOperation nestedCond:
                    if (outermostConditional is null || nestedCond.Syntax.Span.Contains(outermostConditional.Syntax.Span))
                    {
                        outermostConditional = nestedCond;
                    }
                    current = UnwrapValueConversions(nestedCond.WhenNotNull);
                    break;

                case ILocalReferenceOperation localRef:
                    if (localRef.Local.IsConst) { return false; }
                    if (IsDeclaredWithinInspectedScope(localRef.Local, rootArgSyntax, scopeMethod))
                    {
                        if (reversed.Count > 0 &&
                            (expandedInnerLocals ??= new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default)).Add(localRef.Local) &&
                            expandedInnerLocals.Count <= 8 &&
                            TryGetSingleDeclarationInitializer(localRef.Local, state, out var innerRhs) &&
                            innerRhs is not null)
                        {
                            current = UnwrapValueConversions(innerRhs);
                            continue;
                        }
                        return false;
                    }

                    reversed.Add(localRef.Local);
                    current = null;
                    break;

                case IParameterReferenceOperation paramRef:
                    if (parameterSubstitutions is not null &&
                        parameterSubstitutions.TryGetValue(paramRef.Parameter.OriginalDefinition, out var substitutedArg) &&
                        (expandedParams ??= new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default)).Add(paramRef.Parameter.OriginalDefinition) &&
                        expandedParams.Count <= 8)
                    {
                        current = UnwrapValueConversions(substitutedArg);
                        continue;
                    }

                    if (IsDeclaredWithinInspectedScope(paramRef.Parameter, rootArgSyntax, scopeMethod)) { return false; }
                    reversed.Add(
                        paramRef.Parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.PropertySet, AssociatedSymbol: IPropertySymbol setterProp } &&
                        !setterProp.IsStatic && !setterProp.IsIndexer && setterProp.Parameters.IsEmpty
                            ? setterProp
                            : paramRef.Parameter);
                    current = null;
                    break;

                case IFieldReferenceOperation fieldRef when !fieldRef.Field.IsStatic && !fieldRef.Field.IsConst:
                    reversed.Add(fieldRef.Field);
                    if (!TryAdvanceInstanceReceiver(fieldRef.Instance, allowPartialThisReceiver, state, parameterSubstitutions, ref outermostConditional, out current)) { return false; }
                    break;

                case IPropertyReferenceOperation propRef when !propRef.Property.IsStatic && !propRef.Property.IsIndexer && propRef.Arguments.IsEmpty:
                    reversed.Add(propRef.Property);
                    if (!TryAdvanceInstanceReceiver(propRef.Instance, allowPartialThisReceiver, state, parameterSubstitutions, ref outermostConditional, out current)) { return false; }
                    break;

                default:
                    return false;
            }
        }

        if (reversed.Count == 0) { return false; }
        reversed.Reverse();
        chain = reversed.ToImmutableArray();
        if (outermostConditional is not null && outermostConditional.Syntax.Span.Contains(operation.Syntax.Span))
        {
            location = outermostConditional.Syntax.GetLocation();
        }
        return true;
    }

    private static bool TryAdvanceInstanceReceiver(
        IOperation? rawInstance,
        bool allowPartialThisReceiver,
        WalkState state,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions,
        ref IConditionalAccessOperation? outermostConditional,
        out IOperation? next)
    {
        next = null;
        var instance = UnwrapValueConversions(rawInstance);
        if (MatchesThisReceiver(instance, allowPartialThisReceiver, state, parameterSubstitutions)) { return true; }
        if (instance is IConditionalAccessInstanceOperation condInstance && FindEnclosingConditionalAccess(condInstance) is { } enclosingCond)
        {
            if (outermostConditional is null || enclosingCond.Syntax.Span.Contains(outermostConditional.Syntax.Span))
            {
                outermostConditional = enclosingCond;
            }
            next = UnwrapValueConversions(enclosingCond.Operation);
            return true;
        }

        if (instance is IConditionalAccessOperation nestedCond)
        {
            if (outermostConditional is null || nestedCond.Syntax.Span.Contains(outermostConditional.Syntax.Span))
            {
                outermostConditional = nestedCond;
            }
            next = UnwrapValueConversions(nestedCond.WhenNotNull);
            return next is not null;
        }

        if (instance is not null and not IInstanceReferenceOperation) { next = instance; return true; }
        return false;
    }

    private static bool IsDeclaredWithinInspectedScope(ISymbol symbol, SyntaxNode? rootArgSyntax, IMethodSymbol? scopeMethod) =>
        (scopeMethod is not null && IsDeclaredWithin(symbol, scopeMethod)) ||
        (rootArgSyntax is not null &&
         symbol is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or IMethodSymbol &&
         symbol.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == rootArgSyntax.SyntaxTree && rootArgSyntax.FullSpan.Contains(r.Span)));

    private static bool IsDeclaredWithin(ISymbol symbol, IMethodSymbol scopeMethod)
    {
        for (ISymbol? current = symbol; current is not null and not INamedTypeSymbol and not INamespaceSymbol; current = current.ContainingSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(current, scopeMethod)) { return true; }
        }

        return false;
    }

    private static IEnumerable<IOperation> GetOperationsForSyntax(SyntaxNode syntax, SemanticModel model, CancellationToken ct)
    {
        if (model.GetOperation(syntax, ct) is { } direct) { yield return direct; yield break; }
        foreach (var child in syntax.ChildNodes())
        {
            if (model.GetOperation(child, ct) is { } childOp) { yield return childOp; }
        }
    }

    private static ImmutableArray<SyntaxReference> BodyReferences(ISymbol symbol) =>
        (symbol is IMethodSymbol method ? (method.PartialImplementationPart ?? method) : symbol).DeclaringSyntaxReferences;

    private static ILocalFunctionOperation? FindEnclosingLocalFunctionOperation(IOperation start, IMethodSymbol targetLocalFunction)
    {
        var root = start;
        while (root.Parent is not null) { root = root.Parent; }
        return SearchLocalFunction(root, targetLocalFunction);
    }

    private static ILocalFunctionOperation? SearchLocalFunction(IOperation node, IMethodSymbol target)
    {
        if (node is ILocalFunctionOperation localFunc && SymbolEqualityComparer.Default.Equals(localFunc.Symbol.OriginalDefinition, target))
        {
            return localFunc;
        }

        foreach (var child in node.ChildOperations)
        {
            if (SearchLocalFunction(child, target) is { } found) { return found; }
        }

        return null;
    }

    private static bool IsPureWriteOrStatementCounter(IOperation operation)
    {
        var parent = UnwrapParenthesesParent(operation);
        return (parent is ISimpleAssignmentOperation a && UnwrapParentheses(a.Target) == operation && a.Parent is IExpressionStatementOperation) ||
               (parent is IIncrementOrDecrementOperation i && UnwrapParentheses(i.Target) == operation && i.Parent is IExpressionStatementOperation);
    }

    private static bool IsPrefixOfLargerMemberChain(
        IOperation operation,
        WalkState? state = null,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions = null)
    {
        var unwrapped = UnwrapValueConversions(operation);
        if (state is not null &&
            unwrapped is ILocalReferenceOperation or IParameterReferenceOperation &&
            MayBeThisInstance(unwrapped, state, parameterSubstitutions) &&
            !IsThisInstance(unwrapped, state, parameterSubstitutions))
        {
            return false;
        }

        var parent = UnwrapValueConversionsParent(operation);
        if (parent is IConditionalAccessOperation enclosingCond && UnwrapValueConversions(enclosingCond.WhenNotNull) == unwrapped)
        {
            return IsPrefixOfLargerMemberChain(enclosingCond, state, parameterSubstitutions);
        }

        return (parent is IFieldReferenceOperation { Field.IsStatic: false } f && UnwrapValueConversions(f.Instance) == unwrapped) ||
               (parent is IPropertyReferenceOperation { Property: { IsStatic: false, IsIndexer: false }, Arguments.IsEmpty: true } p && UnwrapValueConversions(p.Instance) == unwrapped) ||
               (parent is IConditionalAccessOperation cond && UnwrapValueConversions(cond.Operation) == unwrapped && ContainsMemberAccessDirectlyOnConditionalInstance(cond.WhenNotNull, cond));
    }

    private static bool ContainsMemberAccessDirectlyOnConditionalInstance(IOperation? node, IConditionalAccessOperation targetConditional) =>
        node is not null &&
        ((node is IFieldReferenceOperation { Field.IsStatic: false } f && IsConditionalInstanceOf(f.Instance, targetConditional)) ||
         (node is IPropertyReferenceOperation { Property: { IsStatic: false, IsIndexer: false }, Arguments.IsEmpty: true } p && IsConditionalInstanceOf(p.Instance, targetConditional)) ||
         node.ChildOperations.Any(child => ContainsMemberAccessDirectlyOnConditionalInstance(child, targetConditional)));

    private static bool IsConditionalInstanceOf(IOperation? instance, IConditionalAccessOperation targetConditional) =>
        UnwrapValueConversions(instance) is IConditionalAccessInstanceOperation condInstance &&
        FindEnclosingConditionalAccess(condInstance) == targetConditional;

    private static IConditionalAccessOperation? FindEnclosingConditionalAccess(IConditionalAccessInstanceOperation condInstance)
    {
        IOperation child = condInstance;
        for (var parent = child.Parent; parent is not null; child = parent, parent = parent.Parent)
        {
            if (parent is IConditionalAccessOperation conditionalAccess && conditionalAccess.WhenNotNull == child)
            {
                return conditionalAccess;
            }
        }

        return null;
    }

    private static bool IsPrefixMatch(ImmutableArray<ISymbol> prefix, ImmutableArray<ISymbol> full)
    {
        for (var i = 0; i < prefix.Length; i++)
        {
            if (!AreEquivalentMemberSymbols(prefix[i], full[i])) { return false; }
        }

        return true;
    }

    private static ISymbol CanonicalizeMemberSymbol(ISymbol symbol) =>
        symbol is IPropertySymbol prop ? GetRootPropertyDefinition(prop) : symbol.OriginalDefinition;

    private static bool AreEquivalentMemberSymbols(ISymbol left, ISymbol right) =>
        SymbolEqualityComparer.Default.Equals(left, right) ||
        SymbolEqualityComparer.Default.Equals(CanonicalizeMemberSymbol(left), CanonicalizeMemberSymbol(right));

    private static IPropertySymbol GetRootPropertyDefinition(IPropertySymbol property)
    {
        while (property.OverriddenProperty is not null) { property = property.OverriddenProperty; }
        return property.OriginalDefinition;
    }

    private static bool MatchesThisReceiver(
        IOperation? operation,
        bool allowPartialThisReceiver,
        WalkState state,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions) =>
        allowPartialThisReceiver
            ? MayBeThisInstance(operation, state, parameterSubstitutions)
            : IsThisInstance(operation, state, parameterSubstitutions);

    private static bool IsThisInstance(
        IOperation? operation,
        WalkState? state = null,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions = null,
        int depth = 0) =>
        depth <= 8 && UnwrapValueConversions(operation) switch
        {
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => true,
            ILocalReferenceOperation { Local.IsConst: false } l when state is not null &&
                TryGetSingleDeclarationInitializer(l.Local, state, out var init) =>
                IsThisInstance(init, state, parameterSubstitutions: null, depth + 1),
            IParameterReferenceOperation p when parameterSubstitutions is not null &&
                parameterSubstitutions.TryGetValue(p.Parameter.OriginalDefinition, out var subst) =>
                IsThisInstance(subst, state, parameterSubstitutions, depth + 1),
            IConditionalOperation cond => IsThisInstance(cond.WhenTrue, state, parameterSubstitutions, depth + 1) &&
                                          IsThisInstance(cond.WhenFalse, state, parameterSubstitutions, depth + 1),
            ICoalesceOperation coalesce => IsThisInstance(coalesce.Value, state, parameterSubstitutions, depth + 1) &&
                                           IsThisInstance(coalesce.WhenNull, state, parameterSubstitutions, depth + 1),
            ISwitchExpressionOperation sw => !sw.Arms.IsEmpty && sw.Arms.All(arm => IsThisInstance(arm.Value, state, parameterSubstitutions, depth + 1)),
            _ => false,
        };

    private static bool MayBeThisInstance(
        IOperation? operation,
        WalkState? state = null,
        ImmutableDictionary<IParameterSymbol, IOperation>? parameterSubstitutions = null,
        int depth = 0) =>
        depth <= 8 && UnwrapValueConversions(operation) switch
        {
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => true,
            ILocalReferenceOperation { Local.IsConst: false } l when state is not null &&
                TryGetSingleDeclarationInitializer(l.Local, state, out var init) =>
                MayBeThisInstance(init, state, parameterSubstitutions: null, depth + 1),
            IParameterReferenceOperation p when parameterSubstitutions is not null &&
                parameterSubstitutions.TryGetValue(p.Parameter.OriginalDefinition, out var subst) =>
                MayBeThisInstance(subst, state, parameterSubstitutions, depth + 1),
            IConditionalOperation cond =>
                (cond.Condition.ConstantValue is not { HasValue: true, Value: false } && MayBeThisInstance(cond.WhenTrue, state, parameterSubstitutions, depth + 1)) ||
                (cond.Condition.ConstantValue is not { HasValue: true, Value: true } && MayBeThisInstance(cond.WhenFalse, state, parameterSubstitutions, depth + 1)),
            ICoalesceOperation coalesce =>
                MayBeThisInstance(coalesce.Value, state, parameterSubstitutions, depth + 1) ||
                (!IsThisInstance(coalesce.Value, state, parameterSubstitutions, depth + 1) && coalesce.Value.ConstantValue is not { HasValue: true, Value: not null } && MayBeThisInstance(coalesce.WhenNull, state, parameterSubstitutions, depth + 1)),
            ISwitchExpressionOperation sw => sw.Arms.Any(arm =>
                arm.Guard?.ConstantValue is not { HasValue: true, Value: false } && MayBeThisInstance(arm.Value, state, parameterSubstitutions, depth + 1)),
            _ => false,
        };

    private static IOperation? UnwrapValueConversions(IOperation? operation)
    {
        while (operation is IConversionOperation { Conversion.IsUserDefined: false } or IParenthesizedOperation)
        {
            operation = operation is IConversionOperation conv ? conv.Operand : ((IParenthesizedOperation)operation).Operand;
        }

        return operation;
    }

    private static IOperation? UnwrapValueConversionsParent(IOperation operation)
    {
        while (operation.Parent is IConversionOperation { Conversion.IsUserDefined: false } or IParenthesizedOperation)
        {
            operation = operation.Parent;
        }

        return operation.Parent;
    }

    private static IOperation? UnwrapParentheses(IOperation? operation)
    {
        while (operation is IParenthesizedOperation parenthesized) { operation = parenthesized.Operand; }
        return operation;
    }

    private static IOperation? UnwrapParenthesesParent(IOperation operation)
    {
        while (operation.Parent is IParenthesizedOperation parenthesized) { operation = parenthesized; }
        return operation.Parent;
    }

    private sealed class WalkState(IInvocationOperation rootInvocation, KnownSymbols known, OperationAnalysisContext context)
    {
        public IInvocationOperation RootInvocation { get; } = rootInvocation;
        public KnownSymbols Known { get; } = known;
        public OperationAnalysisContext Context { get; } = context;
        public List<CapturePath> DependencyPaths { get; } = [];
        public HashSet<CapturePath> ReportedPaths { get; } = [];
        public HashSet<IMethodSymbol> ActiveMethodStack { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<IMethodSymbol> VisitedNoSubstMethods { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<ILocalSymbol> VisitedLocals { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<ISymbol> VisitedMembers { get; } = new(SymbolEqualityComparer.Default);

        public SemanticModel GetSemanticModel(SyntaxTree tree)
        {
            if (RootInvocation.SemanticModel is { } hint && hint.SyntaxTree == tree) { return hint; }
#pragma warning disable RS1030 // Partial components (.razor + .razor.cs) declare members across syntax trees in the same compilation.
            return Context.Compilation.GetSemanticModel(tree);
#pragma warning restore RS1030
        }
    }

    private readonly struct CapturePath(ImmutableArray<ISymbol> symbols) : IEquatable<CapturePath>
    {
        public ImmutableArray<ISymbol> Symbols { get; } = symbols;
        public string DisplayName => Symbols.Length == 1 ? Symbols[0].Name : string.Join(".", Symbols.Select(static s => s.Name));
        public bool Equals(CapturePath other) => Symbols.Length == other.Symbols.Length && IsPrefixMatch(Symbols, other.Symbols);
        public override bool Equals(object? obj) => obj is CapturePath other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = 17;
                foreach (var s in Symbols) { hash = (hash * 31) + SymbolEqualityComparer.Default.GetHashCode(CanonicalizeMemberSymbol(s)); }
                return hash;
            }
        }
    }

    private sealed class KnownSymbols(Compilation compilation, INamedTypeSymbol? liveComponentBase, INamedTypeSymbol? liveBinder, ImmutableHashSet<ISymbol> localBuilderTypes)
    {
        private static readonly string[] LocalBuilderInspectMetadataNames =
        [
            "LiveSet.ILiveTable`2", "LiveSet.ILiveSet", "LiveSet.ILiveStatus", "LiveSet.LiveStream`2",
            "LiveSet.ILiveQuery", "LiveSet.ILiveQuery`1", "LiveSet.ILiveQuery`2", "LiveSet.ILiveValue`1",
            "LiveSet.LiveIndex`2", "LiveSet.LiveIndexMatch`2", "LiveSet.ILiveContext", "LiveSet.ILiveUser",
            "LiveSet.ReactiveVar`1", "LiveSet.LiveOrder`1", "System.IObservable`1",
            "DynamicData.ISourceCache`2", "DynamicData.IObservableCache`2", "DynamicData.ISourceList`1", "DynamicData.IObservableList`1",
            "System.Collections.Generic.IComparer`1", "System.Collections.Generic.IEqualityComparer`1",
            "System.Collections.IComparer", "System.Collections.IEqualityComparer",
        ];

        private static readonly string[] ExtraDirectOnlyExemptMetadataNames =
        [
            "LiveSet.Blazor.LiveQuery`1", "LiveSet.Blazor.LiveValue`1", "LiveSet.Blazor.LiveRow`1",
            "System.Delegate", "System.MulticastDelegate",
            "Microsoft.AspNetCore.Components.EventCallback", "Microsoft.AspNetCore.Components.EventCallback`1",
            "System.Threading.CancellationToken",
        ];

        private static readonly string[] LiveStreamPropertyMetadataNames =
        [
            "System.IObservable`1", "LiveSet.LiveStream`2",
            "LiveSet.ILiveQuery", "LiveSet.ILiveQuery`1", "LiveSet.ILiveQuery`2",
            "LiveSet.LiveIndex`2", "LiveSet.LiveIndexMatch`2", "LiveSet.ReactiveVar`1",
        ];

        private static readonly string[] StoredStreamMemberMetadataNames =
        [
            "LiveSet.LiveStream`2", "LiveSet.ILiveQuery", "LiveSet.ILiveQuery`1", "LiveSet.ILiveQuery`2",
            "LiveSet.LiveIndexMatch`2", "LiveSet.ReactiveVar`1", "System.IObservable`1",
            "DynamicData.IObservableCache`2", "DynamicData.IObservableList`1",
        ];

        private static readonly string[] AmbientServiceMetadataNames =
        [
            "Microsoft.Extensions.Logging.ILogger", "Microsoft.Extensions.Logging.ILogger`1",
            "System.IServiceProvider", "Microsoft.Extensions.DependencyInjection.IServiceScope",
            "Microsoft.Extensions.DependencyInjection.AsyncServiceScope",
        ];

        private readonly INamedTypeSymbol? _injectAttribute = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.InjectAttribute");
        private readonly INamedTypeSymbol? _reactiveVar = compilation.GetTypeByMetadataName("LiveSet.ReactiveVar`1")?.OriginalDefinition;
        private readonly INamedTypeSymbol? _cancellationToken = compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
        private readonly INamedTypeSymbol? _eventCallback = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.EventCallback");
        private readonly INamedTypeSymbol? _eventCallbackGeneric = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.EventCallback`1")?.OriginalDefinition;
        private readonly INamedTypeSymbol? _tupleStatic = compilation.GetTypeByMetadataName("System.Tuple");
        private readonly INamedTypeSymbol? _valueTupleStatic = compilation.GetTypeByMetadataName("System.ValueTuple");
        private readonly ImmutableHashSet<ISymbol> _directOnlyExemptTypes = localBuilderTypes.Union(ResolveTypeSet(compilation, ExtraDirectOnlyExemptMetadataNames));
        private readonly ImmutableHashSet<ISymbol> _liveStreamPropertyTypes = ResolveTypeSet(compilation, LiveStreamPropertyMetadataNames);
        private readonly ImmutableHashSet<ISymbol> _storedStreamMemberTypes = ResolveTypeSet(compilation, StoredStreamMemberMetadataNames);
        private readonly ImmutableHashSet<ISymbol> _ambientServiceTypes = ResolveTypeSet(compilation, AmbientServiceMetadataNames);
        private readonly ConcurrentDictionary<IParameterSymbol, bool> _primaryCtorCache = new(SymbolEqualityComparer.Default);

        public static KnownSymbols? TryCreate(Compilation compilation)
        {
            var liveComponentBase = compilation.GetTypeByMetadataName("LiveSet.Blazor.LiveComponentBase");
            var liveBinder = compilation.GetTypeByMetadataName("LiveSet.Blazor.LiveBinder");
            return liveComponentBase is null && liveBinder is null
                ? null
                : new KnownSymbols(compilation, liveComponentBase, liveBinder, ResolveTypeSet(compilation, LocalBuilderInspectMetadataNames));
        }

        private static ImmutableHashSet<ISymbol> ResolveTypeSet(Compilation compilation, string[] metadataNames)
        {
            var builder = ImmutableHashSet.CreateBuilder<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var name in metadataNames)
            {
                if (compilation.GetTypeByMetadataName(name) is { } type) { builder.Add(type.OriginalDefinition); }
            }

            return builder.ToImmutable();
        }

        public bool IsHookHost(INamedTypeSymbol? containingType) =>
            containingType?.OriginalDefinition is { } original &&
            ((liveComponentBase is not null && SymbolEqualityComparer.Default.Equals(original, liveComponentBase)) ||
             (liveBinder is not null && SymbolEqualityComparer.Default.Equals(original, liveBinder)));

        public bool IsReactiveVarType(ITypeSymbol? type) =>
            type is not null && type.TypeKind != TypeKind.Error && _reactiveVar is not null &&
            SymbolEqualityComparer.Default.Equals(UnwrapNullable(type).OriginalDefinition, _reactiveVar);

        public static bool IsTupleConstruction(ITypeSymbol? type) =>
            type is INamedTypeSymbol named &&
            (named.IsTupleType || (named.ContainingNamespace?.ToDisplayString() == "System" && named.Name is "Tuple" or "ValueTuple"));

        public bool IsTupleFactoryMethod(IMethodSymbol method) =>
            method is { Name: "Create", IsStatic: true, ContainingType: { } containing } &&
            ((_tupleStatic is not null && SymbolEqualityComparer.Default.Equals(containing, _tupleStatic)) ||
             (_valueTupleStatic is not null && SymbolEqualityComparer.Default.Equals(containing, _valueTupleStatic)));

        public bool ShouldInspectLocalInitializer(ITypeSymbol? type) =>
            type is { TypeKind: not TypeKind.Error } &&
            (UnwrapNullable(type).TypeKind == TypeKind.Delegate || MatchesType(type, localBuilderTypes));

        public bool IsStoredStreamMemberType(ITypeSymbol? type) =>
            type is { TypeKind: not TypeKind.Error } && MatchesType(type, _storedStreamMemberTypes);

        public bool IsValueEqualStructMemberCoveredByPrefix(ImmutableArray<ISymbol> prefix, ImmutableArray<ISymbol> capturedChain)
        {
            if (capturedChain.Length != prefix.Length + 1 || GetSymbolType(prefix[prefix.Length - 1]) is not { } prefixType) { return false; }
            var unwrapped = UnwrapNullable(prefixType);
            var leafName = capturedChain[capturedChain.Length - 1].Name;
            if (_cancellationToken is not null && SymbolEqualityComparer.Default.Equals(unwrapped, _cancellationToken)) { return leafName == "CanBeCanceled"; }
            return ((_eventCallback is not null && SymbolEqualityComparer.Default.Equals(unwrapped, _eventCallback)) ||
                    (_eventCallbackGeneric is not null && SymbolEqualityComparer.Default.Equals(unwrapped.OriginalDefinition, _eventCallbackGeneric))) &&
                   leafName == "HasDelegate";
        }

        public bool EndsOnDirectOnlyExemptObject(ImmutableArray<ISymbol> symbols) =>
            !symbols.IsEmpty && GetSymbolType(symbols[symbols.Length - 1]) is { TypeKind: not TypeKind.Error } lastType && IsDirectOnlyExemptType(lastType);

        public bool IsExemptChain(ImmutableArray<ISymbol> chain)
        {
            if (chain.IsEmpty || GetSymbolType(chain[0]) is not { TypeKind: not TypeKind.Error } rootType) { return true; }

            var rootIsIntrinsicOrAmbient = IsIntrinsicRootExempt(chain[0]) || MatchesType(rootType, _ambientServiceTypes);
            var rootIsDirectOnly = IsDirectOnlyExemptType(rootType);
            if (chain.Length == 1) { return rootIsIntrinsicOrAmbient || rootIsDirectOnly; }
            if (!rootIsIntrinsicOrAmbient && !rootIsDirectOnly) { return false; }

            for (var i = 0; i < chain.Length - 1; i++)
            {
                if (GetSymbolType(chain[i]) is not { TypeKind: not TypeKind.Error } receiverType) { return true; }
                if (IsDirectOnlyExemptType(receiverType))
                {
                    if (GetSymbolType(chain[i + 1]) is not { TypeKind: not TypeKind.Error } nextType) { return true; }
                    if (!MatchesType(nextType, _liveStreamPropertyTypes)) { return false; }
                }
            }

            return true;
        }

        public static bool IsAutoProperty(IPropertySymbol property)
        {
            var original = property.OriginalDefinition;
            if (original.ContainingType is { } containing)
            {
                foreach (var member in containing.GetMembers())
                {
                    if (member is IFieldSymbol { IsImplicitlyDeclared: true } field &&
                        SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, original))
                    {
                        return true;
                    }
                }
            }

            return original.GetMethod is { IsImplicitlyDeclared: true, IsAbstract: false };
        }

        public static bool IsComponentParameterSymbol(IPropertySymbol prop)
        {
            for (var current = prop; current is not null; current = current.OverriddenProperty)
            {
                foreach (var attr in current.GetAttributes())
                {
                    if (attr.AttributeClass is { } attrClass &&
                        attrClass.ContainingNamespace?.ToDisplayString() == "Microsoft.AspNetCore.Components" &&
                        (attrClass.Name is "ParameterAttribute" or "CascadingParameterAttribute" ||
                         attrClass.Name.StartsWith("SupplyParameterFrom", StringComparison.Ordinal)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public bool HasInjectAttributeWithOverrides(IPropertySymbol property)
        {
            for (var current = property; current is not null; current = current.OverriddenProperty)
            {
                if (HasInjectAttribute(current)) { return true; }
            }

            return false;
        }

        public bool HasInjectAttribute(ISymbol symbol) =>
            _injectAttribute is not null &&
            symbol.GetAttributes().Any(a => a.AttributeClass is { } c && SymbolEqualityComparer.Default.Equals(c.OriginalDefinition, _injectAttribute));

        public static ITypeSymbol? GetSymbolType(ISymbol symbol) => symbol switch
        {
            ILocalSymbol local => local.Type,
            IParameterSymbol parameter => parameter.Type,
            IFieldSymbol field => field.Type,
            IPropertySymbol property => property.Type,
            _ => null,
        };

        private bool IsIntrinsicRootExempt(ISymbol symbol) =>
            symbol.IsStatic || symbol switch
            {
                ILocalSymbol local => local.IsConst,
                IFieldSymbol field => field.IsConst || field.IsReadOnly || HasInjectAttribute(field),
                IPropertySymbol property => HasInjectAttributeWithOverrides(property) || IsReadOnlyNonParameterAutoOrInitProperty(property),
                IParameterSymbol parameter => _primaryCtorCache.GetOrAdd(parameter, IsUnmutatedPrimaryConstructorParameterCore),
                _ => false,
            };

        private static bool IsReadOnlyNonParameterAutoOrInitProperty(IPropertySymbol property) =>
            !IsComponentParameterSymbol(property) &&
            (property.SetMethod is { IsInitOnly: true } || (property.SetMethod is null && IsAutoProperty(property)));

        private bool IsUnmutatedPrimaryConstructorParameterCore(IParameterSymbol parameter) =>
            parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { } containingType } ctor &&
            ctor.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is TypeDeclarationSyntax) &&
            !containingType.DeclaringSyntaxReferences.Any(r =>
                HasAnyWriteOrRefToSymbol(r.GetSyntax(), parameter, precomputedModel: null, ignoreNode: null, CancellationToken.None, compilation));

        private bool IsDirectOnlyExemptType(ITypeSymbol type) =>
            UnwrapNullable(type).TypeKind == TypeKind.Delegate || MatchesType(type, _directOnlyExemptTypes);

        private static ITypeSymbol UnwrapNullable(ITypeSymbol type) =>
            type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable
                ? nullable.TypeArguments[0]
                : type;

        private static bool MatchesType(ITypeSymbol type, ImmutableHashSet<ISymbol> targetSet)
        {
            var unwrapped = UnwrapNullable(type);
            if (unwrapped is ITypeParameterSymbol typeParameter) { return typeParameter.ConstraintTypes.Any(c => MatchesType(c, targetSet)); }
            for (var current = unwrapped; current is not null; current = current.BaseType)
            {
                if (targetSet.Contains(current.OriginalDefinition)) { return true; }
            }

            return unwrapped.AllInterfaces.Any(iface => targetSet.Contains(iface.OriginalDefinition));
        }
    }
}
