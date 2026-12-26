using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace LiveSet.Blazor.Analyzers;

/// <summary>
/// Reports <c>LIVESET005</c> when a <c>persist</c> callback that can span tables gets a transaction id (a <c>ulong</c>,
/// or a result with a <c>TxId</c>) and doesn't wait for it. A table's handlers wait for the id they return, but here it
/// doesn't say which table to wait on, so it is lost and the change can disappear until the server's row arrives.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IgnoredTxIdAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for ignored transaction ids.</summary>
    public const string DiagnosticId = "LIVESET005";

    /// <summary>Descriptor for <c>LIVESET005</c>.</summary>
    public static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Ignored transaction id",
        messageFormat: "'{0}' ignores this transaction id, since it can't tell which table to wait on; use 'await ctx.WaitForTxAsync(table, txid)'",
        category: "LiveSet.Blazor",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The handlers of a table and the persist of Batch wait for a transaction id they return. Callbacks that can span tables can't, so the unsaved change is dropped before the server's rows arrive.");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null) { throw new ArgumentNullException(nameof(context)); }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            if (start.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task") is not { } task
                || start.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1") is not { } taskOf)
            {
                return;
            }

            start.RegisterOperationAction(
                operation =>
                {
                    var argument = (IArgumentOperation)operation.Operation;
                    if (argument.Parameter is { Name: "persist", Type: INamedTypeSymbol callback, ContainingSymbol: IMethodSymbol method }
                        && method.Name != "Batch" // Its other overloads wait for an id.
                        && callback.DelegateInvokeMethod is { } invoke
                        && SymbolEqualityComparer.Default.Equals(invoke.ReturnType, task)
                        && method.ContainingNamespace is { Name: "LiveSet" or "Blazor" } space
                        && space.ToDisplayString() is "LiveSet" or "LiveSet.Blazor"
                        && FindTxId(argument.Value, taskOf) is { } found)
                    {
                        operation.ReportDiagnostic(Diagnostic.Create(Rule, found.GetLocation(), method.Name));
                    }
                },
                OperationKind.Argument);
        });
    }

    /// <summary>Where <paramref name="callback"/> returns a transaction id.</summary>
    private static SyntaxNode? FindTxId(IOperation callback, INamedTypeSymbol taskOf)
    {
        var value = Unwrap(callback);
        switch (value)
        {
            case IMethodReferenceOperation method:
                return IsTxIdTask(method.Method.ReturnType, taskOf) ? method.Syntax : null;
            case IAnonymousFunctionOperation lambda:
                return FindIgnoredTxId(lambda, taskOf);
            case var _ when value.Type is INamedTypeSymbol { DelegateInvokeMethod: { } invoke } && IsTxIdTask(invoke.ReturnType, taskOf):
                // A variable of type Func<..., Task<ulong>>.
                return value.Syntax;
            case ILocalReferenceOperation variable when AssignedOnce(variable) is { } assigned:
                return FindTxId(assigned, taskOf);
            default:
                return null;
        }
    }

    private static SyntaxNode? FindIgnoredTxId(IAnonymousFunctionOperation lambda, INamedTypeSymbol taskOf)
    {
        SyntaxNode? kept = null;
        foreach (var operation in Own(lambda.Body))
        {
            switch (operation)
            {
                // _ => SaveAsync()
                case IReturnOperation { ReturnedValue: { } returned } when IsTxIdTask(Unwrap(returned).Type, taskOf):
                    return returned.Syntax;

                // { await SaveAsync(); }, { _ = await SaveAsync(); } and async _ => SaveAsync()
                case IExpressionStatementOperation { Operation: var statement }:
                    var dropped = statement is ISimpleAssignmentOperation { Target: IDiscardOperation } discard ? Unwrap(discard.Value) : statement;
                    if (dropped is IAwaitOperation ? HasTxId(dropped.Type) : dropped is IInvocationOperation && IsTxIdTask(dropped.Type, taskOf))
                    {
                        return dropped.Syntax;
                    }

                    break;

                // var result = await SaveAsync();
                case IAwaitOperation awaited when HasTxId(awaited.Type):
                    kept ??= awaited.Syntax;
                    break;
            }
        }

        return kept is not null && !MayWait(lambda) ? kept : null;
    }

    /// <summary>Whether a callback waits for some transaction, or passes its context to a method that may.</summary>
    private static bool MayWait(IAnonymousFunctionOperation lambda)
    {
        foreach (var operation in lambda.Body.Descendants())
        {
            if (operation is IInvocationOperation { TargetMethod.Name: "WaitForTxAsync" }
                || (operation is IArgumentOperation argument
                    && Unwrap(argument.Value) is IParameterReferenceOperation reference
                    && lambda.Symbol.Parameters.Contains(reference.Parameter, SymbolEqualityComparer.Default)
                    && reference.Parameter.Type.Name is "LiveTransactionContext" or "LivePacedContext"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>What a local variable holds, when nothing assigns it after its declaration.</summary>
    private static IOperation? AssignedOnce(ILocalReferenceOperation variable)
    {
        IOperation root = variable;
        while (root.Parent is { } parent)
        {
            root = parent;
        }

        IOperation? value = null;
        foreach (var operation in root.Descendants())
        {
            if (operation is IVariableDeclaratorOperation declarator && Same(declarator.Symbol))
            {
                value = declarator.GetVariableInitializer()?.Value;
            }
            else if (operation is IAssignmentOperation { Target: ILocalReferenceOperation target } && Same(target.Local))
            {
                return null;
            }
        }

        return value;

        bool Same(ILocalSymbol local) => SymbolEqualityComparer.Default.Equals(local, variable.Local);
    }

    /// <summary>The operations of a lambda, without those of functions inside it.</summary>
    private static IEnumerable<IOperation> Own(IOperation body)
    {
        foreach (var child in body.ChildOperations)
        {
            if (child is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                continue;
            }

            yield return child;
            foreach (var inner in Own(child))
            {
                yield return inner;
            }
        }
    }

    private static IOperation Unwrap(IOperation operation)
    {
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation { IsImplicit: true } conversion:
                    operation = conversion.Operand;
                    break;
                case IDelegateCreationOperation creation:
                    operation = creation.Target;
                    break;
                default:
                    return operation;
            }
        }
    }

    private static bool IsTxIdTask(ITypeSymbol? type, INamedTypeSymbol taskOf) =>
        type is INamedTypeSymbol { IsGenericType: true } named
        && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, taskOf)
        && HasTxId(named.TypeArguments[0]);

    /// <summary>A transaction id, or a result with one: <c>result.TxId</c>.</summary>
    private static bool HasTxId(ITypeSymbol? type)
    {
        if (IsTxId(type))
        {
            return true;
        }

        for (; type is { SpecialType: SpecialType.None }; type = type.BaseType)
        {
            foreach (var member in type.GetMembers())
            {
                if (member is IPropertySymbol { DeclaredAccessibility: Accessibility.Public, IsStatic: false } property
                    && (string.Equals(property.Name, "TxId", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(property.Name, "TransactionId", StringComparison.OrdinalIgnoreCase))
                    && IsTxId(property.Type))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsTxId(ITypeSymbol? type) =>
        type is { SpecialType: SpecialType.System_UInt64 }
        || type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
        && nullable.TypeArguments[0].SpecialType == SpecialType.System_UInt64;
}
