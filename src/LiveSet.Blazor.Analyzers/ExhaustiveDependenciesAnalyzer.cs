using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace LiveSet.Blazor.Analyzers;

/// <summary>
/// Reports <c>LIVESET001</c> when a <c>UseLiveQuery</c> or <c>UseLiveValue</c> factory closure captures an untracked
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
        if (targetMethod.Name is not ("UseLiveQuery" or "UseLiveValue"))
        {
            return;
        }

        if (!known.IsHookHost(targetMethod.ContainingType))
        {
            return;
        }

        var factoryArg = FindFactoryArgument(invocation);
        if (factoryArg is null)
        {
            return;
        }

        var factoryTarget = UnwrapDelegateTarget(factoryArg.Value);
        if (factoryTarget is null)
        {
            return;
        }

        var dependencyPaths = ExtractDependencies(invocation, known);
        var reportedPaths = new HashSet<CapturePath>();
        var visitedMethods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);

        if (factoryTarget is IAnonymousFunctionOperation anonymousFunc)
        {
            WalkOperation(
                anonymousFunc.Body,
                anonymousFunc.Symbol,
                locationOverride: null,
                invocation,
                known,
                dependencyPaths,
                reportedPaths,
                visitedMethods,
                context);
        }
        else if (factoryTarget is IMethodReferenceOperation methodRef && !methodRef.Method.IsStatic)
        {
            TryAnalyzeReferencedMethod(
                methodRef.Method,
                methodRef.Instance,
                methodRef.Syntax.GetLocation(),
                invocation,
                known,
                dependencyPaths,
                reportedPaths,
                visitedMethods,
                context);
        }
    }

    private static IArgumentOperation? FindFactoryArgument(IInvocationOperation invocation)
    {
        var methodName = invocation.TargetMethod.Name;
        foreach (var argument in invocation.Arguments)
        {
            var paramName = argument.Parameter?.Name;
            if (methodName == "UseLiveQuery" && paramName is "query" or "pipeline")
            {
                return argument;
            }

            if (methodName == "UseLiveValue" && paramName == "value")
            {
                return argument;
            }
        }

        return null;
    }

    private static IOperation? UnwrapDelegateTarget(IOperation operation)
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
                case IDelegateCreationOperation delegateCreation:
                    current = delegateCreation.Target;
                    break;
                default:
                    return current;
            }
        }

        return null;
    }

    private static List<CapturePath> ExtractDependencies(IInvocationOperation invocation, KnownSymbols known)
    {
        var paths = new List<CapturePath>();
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter?.Name == "dependencies")
            {
                CollectDependencyPaths(argument.Value, known, paths);
                break;
            }
        }

        return paths;
    }

    private static void CollectDependencyPaths(IOperation? operation, KnownSymbols known, List<CapturePath> results)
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
                    CollectDependencyPaths(element, known, results);
                }

                return;

            case IAnonymousObjectCreationOperation anonymousObject:
                foreach (var initializer in anonymousObject.Initializers)
                {
                    if (initializer is ISimpleAssignmentOperation assignment)
                    {
                        CollectDependencyPaths(assignment.Value, known, results);
                    }
                    else
                    {
                        CollectDependencyPaths(initializer, known, results);
                    }
                }

                return;

            case IObjectCreationOperation objectCreation when KnownSymbols.IsTupleConstruction(objectCreation.Type):
                foreach (var arg in objectCreation.Arguments)
                {
                    CollectDependencyPaths(arg.Value, known, results);
                }

                return;

            case IInvocationOperation tupleCreate when known.IsTupleFactoryMethod(tupleCreate.TargetMethod):
                foreach (var arg in tupleCreate.Arguments)
                {
                    CollectDependencyPaths(arg.Value, known, results);
                }

                return;

            case IConditionalAccessOperation conditionalAccess:
                CollectDependencyPaths(conditionalAccess.WhenNotNull, known, results);
                return;

            default:
                if (TryExtractMemberChain(current, scopeMethod: null, out var chain, out _))
                {
                    results.Add(new CapturePath(chain));
                }

                return;
        }
    }

    private static void WalkOperation(
        IOperation? operation,
        IMethodSymbol scopeMethod,
        Location? locationOverride,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        List<CapturePath> dependencyPaths,
        HashSet<CapturePath> reportedPaths,
        HashSet<IMethodSymbol> visitedMethods,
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

        if (operation is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IPropertyReferenceOperation)
        {
            if (!IsPureWriteOrStatementCounter(operation) &&
                !IsPrefixOfLargerMemberChain(operation) &&
                TryExtractMemberChain(operation, scopeMethod, out var chain, out var chainLocation))
            {
                if (!known.IsExemptChain(chain) && !IsSatisfiedByDependencies(chain, dependencyPaths))
                {
                    var capturePath = new CapturePath(chain);
                    if (reportedPaths.Add(capturePath))
                    {
                        var reportLocation = locationOverride ?? chainLocation;
                        context.ReportDiagnostic(Diagnostic.Create(Rule, reportLocation, capturePath.DisplayName));
                    }
                }
            }
        }
        else if (operation is IInvocationOperation innerCall && !innerCall.TargetMethod.IsStatic)
        {
            if (ShouldInspectHelperMethod(innerCall.TargetMethod, innerCall.Instance, scopeMethod))
            {
                TryAnalyzeReferencedMethod(
                    innerCall.TargetMethod,
                    innerCall.Instance,
                    locationOverride ?? innerCall.Syntax.GetLocation(),
                    rootInvocation,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    context);
            }
        }
        else if (operation is IMethodReferenceOperation innerMethodRef && !innerMethodRef.Method.IsStatic)
        {
            if (ShouldInspectHelperMethod(innerMethodRef.Method, innerMethodRef.Instance, scopeMethod))
            {
                TryAnalyzeReferencedMethod(
                    innerMethodRef.Method,
                    innerMethodRef.Instance,
                    locationOverride ?? innerMethodRef.Syntax.GetLocation(),
                    rootInvocation,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    context);
            }
        }

        foreach (var child in operation.ChildOperations)
        {
            WalkOperation(
                child,
                scopeMethod,
                locationOverride,
                rootInvocation,
                known,
                dependencyPaths,
                reportedPaths,
                visitedMethods,
                context);
        }
    }

    private static bool ShouldInspectHelperMethod(IMethodSymbol method, IOperation? instance, IMethodSymbol scopeMethod)
    {
        if (method.MethodKind == MethodKind.LocalFunction)
        {
            return !IsDeclaredWithin(method, scopeMethod);
        }

        if (method.MethodKind == MethodKind.Ordinary)
        {
            return instance is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };
        }

        return false;
    }

    private static void TryAnalyzeReferencedMethod(
        IMethodSymbol method,
        IOperation? instance,
        Location reportLocation,
        IInvocationOperation rootInvocation,
        KnownSymbols known,
        List<CapturePath> dependencyPaths,
        HashSet<CapturePath> reportedPaths,
        HashSet<IMethodSymbol> visitedMethods,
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
            var localFuncOp = FindEnclosingLocalFunctionOperation(rootInvocation, definition);
            if (localFuncOp?.Body is not null)
            {
                WalkOperation(
                    localFuncOp.Body,
                    definition,
                    reportLocation,
                    rootInvocation,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    context);
            }

            return;
        }

        var semanticModel = rootInvocation.SemanticModel;
        if (semanticModel is null)
        {
            return;
        }

        foreach (var syntaxRef in definition.DeclaringSyntaxReferences)
        {
            if (syntaxRef.SyntaxTree != semanticModel.SyntaxTree)
            {
                continue;
            }

            var syntax = syntaxRef.GetSyntax(context.CancellationToken);
            var bodyOp = semanticModel.GetOperation(syntax, context.CancellationToken);
            if (bodyOp is not null)
            {
                WalkOperation(
                    bodyOp,
                    definition,
                    reportLocation,
                    rootInvocation,
                    known,
                    dependencyPaths,
                    reportedPaths,
                    visitedMethods,
                    context);
            }
        }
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
        out ImmutableArray<ISymbol> chain,
        out Location location)
    {
        chain = default;
        location = operation.Syntax.GetLocation();

        var reversed = new List<ISymbol>(capacity: 4);
        IOperation? current = UnwrapParentheses(operation);
        IConditionalAccessOperation? outermostConditional = null;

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

                    reversed.Add(localRef.Local);
                    current = null;
                    break;

                case IParameterReferenceOperation paramRef:
                    if (scopeMethod is not null && IsDeclaredWithin(paramRef.Parameter, scopeMethod))
                    {
                        return false;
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

    private static bool IsSatisfiedByDependencies(ImmutableArray<ISymbol> capturedChain, List<CapturePath> dependencies)
    {
        foreach (var dep in dependencies)
        {
            // A dependency prefix satisfies any deeper member access on it (e.g. dependencies: FilterModel
            // satisfies FilterModel.CategoryId, and dependencies: FilterModel.CategoryId satisfies FilterModel.CategoryId).
            if (dep.Symbols.Length <= capturedChain.Length && IsPrefixMatch(dep.Symbols, capturedChain))
            {
                return true;
            }
        }

        return false;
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

    private static bool AreEquivalentMemberSymbols(ISymbol left, ISymbol right)
    {
        if (SymbolEqualityComparer.Default.Equals(left, right))
        {
            return true;
        }

        if (left is IPropertySymbol leftProp && right is IPropertySymbol rightProp)
        {
            return SymbolEqualityComparer.Default.Equals(GetRootPropertyDefinition(leftProp), GetRootPropertyDefinition(rightProp));
        }

        return false;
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
                    var canonical = symbol is IPropertySymbol prop ? GetRootPropertyDefinition(prop) : symbol;
                    hash = (hash * 31) + SymbolEqualityComparer.Default.GetHashCode(canonical);
                }

                return hash;
            }
        }
    }

    private sealed class KnownSymbols
    {
        private static readonly string[] ExemptMetadataNames =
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
            "Microsoft.Extensions.Logging.ILogger",
            "Microsoft.Extensions.Logging.ILogger`1",
            "System.IServiceProvider",
        ];

        private readonly INamedTypeSymbol? _liveComponentBase;
        private readonly INamedTypeSymbol? _liveBinder;
        private readonly INamedTypeSymbol? _injectAttribute;
        private readonly INamedTypeSymbol? _tupleStatic;
        private readonly INamedTypeSymbol? _valueTupleStatic;
        private readonly ImmutableHashSet<ISymbol> _exemptTypes;

        private KnownSymbols(
            INamedTypeSymbol? liveComponentBase,
            INamedTypeSymbol? liveBinder,
            INamedTypeSymbol? injectAttribute,
            INamedTypeSymbol? tupleStatic,
            INamedTypeSymbol? valueTupleStatic,
            ImmutableHashSet<ISymbol> exemptTypes)
        {
            _liveComponentBase = liveComponentBase;
            _liveBinder = liveBinder;
            _injectAttribute = injectAttribute;
            _tupleStatic = tupleStatic;
            _valueTupleStatic = valueTupleStatic;
            _exemptTypes = exemptTypes;
        }

        public static KnownSymbols? TryCreate(Compilation compilation)
        {
            var liveComponentBase = compilation.GetTypeByMetadataName("LiveSet.Blazor.LiveComponentBase");
            var liveBinder = compilation.GetTypeByMetadataName("LiveSet.Blazor.LiveBinder");
            if (liveComponentBase is null && liveBinder is null)
            {
                return null;
            }

            var builder = ImmutableHashSet.CreateBuilder<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var metadataName in ExemptMetadataNames)
            {
                var type = compilation.GetTypeByMetadataName(metadataName);
                if (type is not null)
                {
                    builder.Add(type.OriginalDefinition);
                }
            }

            return new KnownSymbols(
                liveComponentBase,
                liveBinder,
                compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.InjectAttribute"),
                compilation.GetTypeByMetadataName("System.Tuple"),
                compilation.GetTypeByMetadataName("System.ValueTuple"),
                builder.ToImmutable());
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

        public bool IsExemptChain(ImmutableArray<ISymbol> chain)
        {
            foreach (var symbol in chain)
            {
                if (IsExemptSymbol(symbol))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsExemptSymbol(ISymbol symbol)
        {
            if (symbol.IsStatic)
            {
                return true;
            }

            switch (symbol)
            {
                case ILocalSymbol local:
                    return local.IsConst || IsExemptType(local.Type);

                case IParameterSymbol parameter:
                    return IsExemptType(parameter.Type);

                case IFieldSymbol field:
                    return field.IsConst ||
                           field.IsReadOnly ||
                           HasInjectAttribute(field) ||
                           IsExemptType(field.Type);

                case IPropertySymbol property:
                    return HasInjectAttributeWithOverrides(property) ||
                           IsExemptType(property.Type);

                default:
                    return false;
            }
        }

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

        private bool IsExemptType(ITypeSymbol? type)
        {
            if (type is null || type.TypeKind == TypeKind.Error)
            {
                // Avoid cascading false positives when the user's code already has an unresolved symbol/type error.
                return true;
            }

            if (type is INamedTypeSymbol
                {
                    OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
                    TypeArguments.Length: 1
                } nullable)
            {
                type = nullable.TypeArguments[0];
            }

            if (type.TypeKind == TypeKind.Delegate)
            {
                return true;
            }

            if (type is ITypeParameterSymbol typeParameter)
            {
                foreach (var constraint in typeParameter.ConstraintTypes)
                {
                    if (IsExemptType(constraint))
                    {
                        return true;
                    }
                }

                return false;
            }

            for (var current = type; current is not null; current = current.BaseType)
            {
                if (_exemptTypes.Contains(current.OriginalDefinition))
                {
                    return true;
                }
            }

            foreach (var iface in type.AllInterfaces)
            {
                if (_exemptTypes.Contains(iface.OriginalDefinition))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
