using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace LiveSet.Blazor.Analyzers;

/// <summary>
/// Keeps everything a <c>LiveQuery</c> or <c>LiveValue</c> uses in its <c>input</c>, which is all LiveSet compares to see
/// that a query has to start over. The compiler does the hard part: a <c>static</c> lambda can't use anything else.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>LIVESET001</c>: the lambda isn't <c>static</c>. A method converted to a delegate has to be static too. A
/// delegate from a variable or a parameter is left alone, so that a helper can pass one on.</item>
/// <item><c>LIVESET003</c>: the input holds an object that stays the same when what it shows changes: the component
/// itself, or the result of another query.</item>
/// <item><c>LIVESET004</c>: <c>order</c> or <c>comparer</c>, which are read when the query is built, use a value that
/// isn't in the input.</item>
/// </list>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class QueryInputAnalyzer : DiagnosticAnalyzer
{
    private const string Category = "LiveSet.Blazor";

    /// <summary>Descriptor for <c>LIVESET001</c>.</summary>
    public static readonly DiagnosticDescriptor LambdaNotStatic = new(
        id: "LIVESET001",
        title: "Query lambda must be static",
        messageFormat: "The lambda must be static, so that it can't use a value LiveSet doesn't watch; {0}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "LiveSet builds a query once and starts it over when its input changes. A value the lambda captures would keep what it was at that time.");

    /// <summary>Descriptor for <c>LIVESET003</c>.</summary>
    public static readonly DiagnosticDescriptor InputHidesChanges = new(
        id: "LIVESET003",
        title: "Query input that hides changes",
        messageFormat: "'{0}' is the same object before and after a change, so the query wouldn't notice; pass {1} instead",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "LiveSet starts a query over when its input is no longer equal to the previous one.");

    /// <summary>Descriptor for <c>LIVESET004</c>.</summary>
    public static readonly DiagnosticDescriptor ArgumentNotInInput = new(
        id: "LIVESET004",
        title: "Order or comparer uses a value outside the query input",
        messageFormat: "'{0}' is read only when the query is built, so a later change of '{1}' does nothing; {2}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The order and comparer arguments are read when the query is built, not on every call.");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(LambdaNotStatic, InputHidesChanges, ArgumentNotInInput);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null) { throw new ArgumentNullException(nameof(context)); }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            var hosts = Types(start.Compilation, "LiveSet.Blazor.LiveComponentBase", "LiveSet.Blazor.LiveBinder");
            if (hosts.IsEmpty)
            {
                return;
            }

            var results = Types(start.Compilation, "LiveSet.Blazor.LiveQuery`1", "LiveSet.Blazor.LiveRow`1", "LiveSet.Blazor.LiveValue`1");
            start.RegisterOperationAction(operation => Analyze(operation, hosts, results), OperationKind.Invocation);
        });
    }

    private static ImmutableArray<INamedTypeSymbol> Types(Compilation compilation, params string[] names) =>
        names.Select(compilation.GetTypeByMetadataName).OfType<INamedTypeSymbol>().ToImmutableArray();

    private static bool Is(ITypeSymbol? type, ImmutableArray<INamedTypeSymbol> any) =>
        type is not null && any.Any(t => SymbolEqualityComparer.Default.Equals(t, type.OriginalDefinition));

    private static void Analyze(OperationAnalysisContext context, ImmutableArray<INamedTypeSymbol> hosts, ImmutableArray<INamedTypeSymbol> results)
    {
        var call = (IInvocationOperation)context.Operation;
        if (call.TargetMethod.Name is not ("LiveQuery" or "LiveValue") ||
            !Is(call.TargetMethod.ContainingType, hosts) ||
            Is(context.ContainingSymbol.ContainingType, hosts))
        {
            return;
        }

        var input = call.Arguments.FirstOrDefault(static a => a.Parameter?.Name == "input");
        foreach (var argument in call.Arguments)
        {
            if (argument.ArgumentKind == ArgumentKind.DefaultValue)
            {
                continue;
            }

            switch (argument.Parameter?.Name)
            {
                case "input":
                    CheckInput(context, argument.Value, results);
                    break;
                case "query" or "pipeline" or "value" when input is not null:
                    CheckLambda(context, argument.Value);
                    break;
                case "order" or "comparer":
                    CheckReadOnce(context, argument, input);
                    break;
            }
        }
    }

    private static void CheckLambda(OperationAnalysisContext context, IOperation value)
    {
        switch (Unwrap(value))
        {
            case IConditionalOperation { WhenFalse: { } whenFalse } choice:
                CheckLambda(context, choice.WhenTrue);
                CheckLambda(context, whenFalse);
                break;
            case IDelegateCreationOperation created:
                CheckLambda(context, created.Target);
                break;
            case IAnonymousFunctionOperation { Syntax: AnonymousFunctionExpressionSyntax syntax } lambda when !syntax.Modifiers.Any(SyntaxKind.StaticKeyword):
                var captured = Outside(lambda, static _ => true).Select(static r => r.Name).Distinct().ToArray();
                var advice = captured.Length == 0 ? "add 'static'" : $"pass {string.Join(", ", captured.Select(static n => $"'{n}'"))} in the input and use the lambda's parameter";
                context.ReportDiagnostic(Diagnostic.Create(LambdaNotStatic, syntax.GetLocation(), advice));
                break;
            case IMethodReferenceOperation { Method.IsStatic: false } method:
                context.ReportDiagnostic(Diagnostic.Create(LambdaNotStatic, method.Syntax.GetLocation(), $"make '{method.Method.Name}' static"));
                break;
        }
    }

    private static void CheckInput(OperationAnalysisContext context, IOperation value, ImmutableArray<INamedTypeSymbol> results)
    {
        value = Unwrap(value);
        switch (value)
        {
            case ITupleOperation tuple:
                foreach (var element in tuple.Elements)
                {
                    CheckInput(context, element, results);
                }

                break;
            case IAnonymousObjectCreationOperation created:
                foreach (var initializer in created.Initializers.OfType<ISimpleAssignmentOperation>())
                {
                    CheckInput(context, initializer.Value, results);
                }

                break;
            case IInstanceReferenceOperation:
                context.ReportDiagnostic(Diagnostic.Create(InputHidesChanges, value.Syntax.GetLocation(), "this", "the values the query uses"));
                break;
            case ILocalReferenceOperation local when Initializer(local.Local, value) is { } initializer && Unwrap(initializer) is IInstanceReferenceOperation:
                context.ReportDiagnostic(Diagnostic.Create(InputHidesChanges, value.Syntax.GetLocation(), local.Local.Name, "the values the query uses"));
                break;
            default:
                if (Is(value.Type, results))
                {
                    var text = value.Syntax.ToString();
                    context.ReportDiagnostic(Diagnostic.Create(InputHidesChanges, value.Syntax.GetLocation(), text, "the value you need from it"));
                }

                break;
        }
    }

    private static void CheckReadOnce(OperationAnalysisContext context, IArgumentOperation argument, IArgumentOperation? input)
    {
        var known = input is null
            ? new HashSet<ISymbol>(SymbolEqualityComparer.Default)
            : new HashSet<ISymbol>(input.Descendants().Select(Symbol).OfType<ISymbol>(), SymbolEqualityComparer.Default);
        var missing = Outside(argument.Value, symbol => CanChange(symbol) && !IsLeftAlone(symbol) && !known.Contains(symbol) && !IsFixedLocal(symbol, argument, known)).FirstOrDefault()?.Name;
        if (missing is null)
        {
            var values = input is null ? [] : ReactiveReads(input).ToArray();
            missing = ReactiveReads(argument.Value).FirstOrDefault(read => !values.Contains(read, SymbolEqualityComparer.Default)) is { } read ? $"{read.Name}.Value" : null;
        }

        if (missing is not null)
        {
            var advice = input is null
                ? $"add it to an input: LiveQuery((table, {missing}), static x => x.table, ...)"
                : "add it to the input";
            context.ReportDiagnostic(Diagnostic.Create(ArgumentNotInInput, argument.Value.Syntax.GetLocation(), argument.Parameter!.Name, missing, advice));
        }
    }

    /// <summary>The locals, parameters and members of <c>this</c> that <paramref name="code"/> uses from outside itself.</summary>
    private static IEnumerable<ISymbol> Outside(IOperation code, Func<ISymbol, bool> include) =>
        from reference in code.DescendantsAndSelf()
        let symbol = Symbol(reference)
        where symbol is not null && !IsDeclaredIn(symbol, code.Syntax) && include(symbol)
        select symbol;

    /// <summary>The variable or member of <c>this</c> an operation reads; null for constants, statics and members of other objects.</summary>
    private static ISymbol? Symbol(IOperation operation) => operation switch
    {
        ILocalReferenceOperation { Local.IsConst: false } local => local.Local,
        IParameterReferenceOperation parameter => parameter.Parameter,
        IMemberReferenceOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } member => member.Member,
        IInvocationOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } call => call.TargetMethod,
        _ => null,
    };

    private static bool CanChange(ISymbol symbol) => symbol switch
    {
        IFieldSymbol field => !field.IsReadOnly,
        IPropertySymbol property => property.SetMethod is { IsInitOnly: false },
        IMethodSymbol => false,
        _ => true,
    };

    /// <summary>
    /// A comparer that a helper method was given, which only its caller can judge, and a <c>ReactiveVar</c> itself, which
    /// stays the same object (reading its <c>Value</c> is another matter).
    /// </summary>
    private static bool IsLeftAlone(ISymbol symbol) => symbol switch
    {
        IParameterSymbol parameter => IsReactiveVar(parameter.Type) || IsComparer(parameter.Type) || parameter.Type.AllInterfaces.Any(IsComparer),
        ILocalSymbol local => IsReactiveVar(local.Type),
        IFieldSymbol field => IsReactiveVar(field.Type),
        IPropertySymbol property => IsReactiveVar(property.Type),
        _ => false,
    };

    private static bool IsComparer(ITypeSymbol type) => type.MetadataName is "IComparer`1" or "IEqualityComparer`1";

    private static bool IsReactiveVar(ITypeSymbol? type) => type?.MetadataName == "ReactiveVar`1";

    /// <summary>The variables whose <c>ReactiveVar.Value</c> <paramref name="code"/> reads.</summary>
    private static IEnumerable<ISymbol> ReactiveReads(IOperation code) => code.DescendantsAndSelf()
        .OfType<IPropertyReferenceOperation>()
        .Where(static read => read.Property.Name == "Value" && IsReactiveVar(read.Property.ContainingType))
        .Select(static read => read.Instance is { } instance ? (instance is IMemberReferenceOperation member ? member.Member : Symbol(instance)) : null)
        .OfType<ISymbol>();

    /// <summary>A local set once, from things that can't change or are in the input.</summary>
    private static bool IsFixedLocal(ISymbol symbol, IOperation use, HashSet<ISymbol> known) =>
        Initializer(symbol, use) is { } value &&
        !IsReassigned(symbol, use) &&
        !ReactiveReads(value).Any() &&
        !Outside(value, inner => CanChange(inner) && !IsLeftAlone(inner) && !known.Contains(inner) && !IsFixedLocal(inner, use, known)).Any();

    private static IOperation? Initializer(ISymbol symbol, IOperation use) =>
        symbol is ILocalSymbol && symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: { } initializer }
            ? use.SemanticModel?.GetOperation(initializer)
            : null;

    private static bool IsReassigned(ISymbol local, IOperation use)
    {
        var root = use;
        while (root.Parent is { } parent)
        {
            root = parent;
        }

        return root.Descendants().Any(operation => operation switch
        {
            IAssignmentOperation assignment => IsLocal(assignment.Target),
            IIncrementOrDecrementOperation increment => IsLocal(increment.Target),
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => IsLocal(argument.Value),
            _ => false,
        });

        bool IsLocal(IOperation target) => target is ILocalReferenceOperation reference && SymbolEqualityComparer.Default.Equals(reference.Local, local);
    }

    private static bool IsDeclaredIn(ISymbol symbol, SyntaxNode code) =>
        symbol is ILocalSymbol or IParameterSymbol &&
        symbol.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == code.SyntaxTree && code.FullSpan.Contains(r.Span));

    private static IOperation Unwrap(IOperation operation)
    {
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation conversion:
                    operation = conversion.Operand;
                    break;
                case IParenthesizedOperation parenthesized:
                    operation = parenthesized.Operand;
                    break;
                default:
                    return operation;
            }
        }
    }
}
