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
                var captured = Reads(lambda).Select(static r => IsReactiveVar(r.Root) ? r.Root.Name : r.Needed).Distinct().ToArray();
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
        var known = input is null ? [] : Reads(input).ToArray();
        if (ChangingWithin(argument.Value, argument, known, new HashSet<ISymbol>(SymbolEqualityComparer.Default)).FirstOrDefault() is { } missing)
        {
            var advice = input is null
                ? $"add it to an input: LiveQuery((table, {missing.Needed}), static x => x.table, ...)"
                : "add it to the input";
            context.ReportDiagnostic(Diagnostic.Create(ArgumentNotInInput, argument.Value.Syntax.GetLocation(), argument.Parameter!.Name, missing.Needed, advice));
        }
    }

    /// <summary>What <paramref name="code"/> reads that may differ on a later call, and that isn't in the input.</summary>
    private static IEnumerable<Read> Changing(IOperation code, IOperation use, Read[] known) =>
        from read in Reads(code)
        where read.CanChange && !known.Any(read.IsCoveredBy)
        where read.Needed != read.Root.Name || !(IsReactiveVar(read.Root) || IsFixedLocal(read.Root, use, known))
        select read;

    /// <summary>
    /// <see cref="Changing"/>, also inside the computed properties and methods of the component that
    /// <paramref name="code"/> uses, as far as they are in the same file: <c>Order =&gt; _descending ? A : B</c> is about
    /// <c>_descending</c>.
    /// </summary>
    private static IEnumerable<Read> ChangingWithin(IOperation code, IOperation use, Read[] known, HashSet<ISymbol> visited)
    {
        foreach (var read in Changing(code, use, known))
        {
            yield return read;
        }

        foreach (var read in Reads(code))
        {
            if (!known.Any(read.IsCoveredBy) && Body(read.Root, use) is { } body && visited.Add(read.Root))
            {
                foreach (var inner in ChangingWithin(body, use, known, visited))
                {
                    yield return inner;
                }
            }
        }
    }

    private static IOperation? Body(ISymbol symbol, IOperation use)
    {
        if (symbol is not (IPropertySymbol { SetMethod: null } or IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.LocalFunction }) ||
            symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not { } declaration ||
            declaration.SyntaxTree != use.Syntax.SyntaxTree)
        {
            return null;
        }

        SyntaxNode? body = declaration switch
        {
            MethodDeclarationSyntax method => (SyntaxNode?)method.ExpressionBody ?? method.Body,
            LocalFunctionStatementSyntax local => (SyntaxNode?)local.ExpressionBody ?? local.Body,
            PropertyDeclarationSyntax { ExpressionBody: { } expression } => expression,
            PropertyDeclarationSyntax { AccessorList: { } accessors } when accessors.Accessors.FirstOrDefault() is { } getter => (SyntaxNode?)getter.ExpressionBody ?? getter.Body,
            _ => null,
        };
        return body is null ? null : use.SemanticModel?.GetOperation(body);
    }

    /// <summary>The locals, parameters and members of <c>this</c> that <paramref name="code"/> reads from outside itself.</summary>
    private static IEnumerable<Read> Reads(IOperation code)
    {
        foreach (var operation in code.DescendantsAndSelf())
        {
            var root = operation switch
            {
                ILocalReferenceOperation { Local.IsConst: false } local => local.Local,
                IParameterReferenceOperation parameter => parameter.Parameter,
                IMemberReferenceOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } member => member.Member,
                IInvocationOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } call => call.TargetMethod,
                IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction } call => call.TargetMethod,
                _ => (ISymbol?)null,
            };
            if (root is null || IsDeclaredIn(root, code.Syntax))
            {
                continue;
            }

            var (path, needed, canChange) = (root.Name, root.Name, CanChange(root));
            for (var member = MemberOf(operation); member is not null; member = MemberOf(member))
            {
                path += $".{member.Member.Name}";
                if (CanChange(member.Member))
                {
                    (needed, canChange) = (path, true);
                }
            }

            yield return new Read(root, path, needed, canChange);
        }
    }

    /// <summary>
    /// The property or field read from <paramref name="value"/>: <c>.Text</c> or <c>?.Text</c>, also when the value is one
    /// side of a <c>??</c> or <c>? :</c>, or cast.
    /// </summary>
    private static IMemberReferenceOperation? MemberOf(IOperation value) => value.Parent switch
    {
        IMethodReferenceOperation => null,
        IMemberReferenceOperation member when member.Instance == value => member,
        IConditionalAccessOperation access when access.Operation == value => access.WhenNotNull.DescendantsAndSelf()
            .OfType<IMemberReferenceOperation>()
            .FirstOrDefault(static member => member.Instance is IConditionalAccessInstanceOperation),
        IConversionOperation or IParenthesizedOperation or ICoalesceOperation => MemberOf(value.Parent),
        IConditionalOperation choice when choice.Condition != value => MemberOf(choice),
        _ => null,
    };

    private static bool CanChange(ISymbol symbol) => symbol switch
    {
        IFieldSymbol field => !field.IsReadOnly,
        IPropertySymbol property => property.SetMethod is { IsInitOnly: false },
        IMethodSymbol => false,
        _ => true,
    };

    private static bool IsReactiveVar(ISymbol symbol) => symbol switch
    {
        ILocalSymbol local => local.Type,
        IParameterSymbol parameter => parameter.Type,
        IFieldSymbol field => field.Type,
        IPropertySymbol property => property.Type,
        _ => null,
    } is { MetadataName: "ReactiveVar`1" };

    /// <summary>A local set once, from things that can't change or are in the input.</summary>
    private static bool IsFixedLocal(ISymbol symbol, IOperation use, Read[] known) =>
        Initializer(symbol, use) is { } value && !IsReassigned(symbol, use) && !ChangingWithin(value, use, known, new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Any();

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

    /// <summary>
    /// One value that is read, such as <c>Filter.Text.Length</c>: the variable or member of <c>this</c> it starts from, the
    /// whole path, and the part that has to be compared to notice a change (<c>Filter.Text</c>, because it can be set).
    /// </summary>
    private sealed class Read(ISymbol root, string path, string needed, bool canChange)
    {
        public ISymbol Root { get; } = root;

        public string Needed { get; } = needed;

        public bool CanChange { get; } = canChange;

        private string Path { get; } = path;

        /// <summary>Whether <paramref name="input"/> is this value, or lies between the part that can change and the whole path.</summary>
        public bool IsCoveredBy(Read input) =>
            SymbolEqualityComparer.Default.Equals(Root, input.Root) && StartsWith(input.Path, Needed) && StartsWith(Path, input.Path);

        private static bool StartsWith(string path, string start) => $"{path}.".StartsWith($"{start}.", StringComparison.Ordinal);
    }
}
