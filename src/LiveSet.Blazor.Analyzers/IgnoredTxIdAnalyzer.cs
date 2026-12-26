using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace LiveSet.Blazor.Analyzers;

/// <summary>
/// Reports <c>LIVESET005</c> when a <c>persist</c> callback that can span tables returns a transaction id (a
/// <c>ulong</c>). A table's handlers wait for it, but here it doesn't say which table to wait on, so it is lost and the
/// change can disappear until the server's row arrives.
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
        messageFormat: "'{0}' ignores the transaction id this returns, since it can't tell which table to wait on; use 'await ctx.WaitForTxAsync(table, txid)'",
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
                foreach (var operation in Own(lambda.Body))
                {
                    // async ctx => await SaveAsync()
                    if (operation is IExpressionStatementOperation { Operation: IAwaitOperation awaited }
                        && lambda.Syntax is LambdaExpressionSyntax { ExpressionBody: not null }
                        && IsTxId(awaited.Type))
                    {
                        return awaited.Syntax;
                    }

                    if (operation is IReturnOperation { ReturnedValue: { } returned } && IsTxIdTask(Unwrap(returned).Type, taskOf))
                    {
                        return returned.Syntax;
                    }
                }

                return null;
            default:
                // A variable of type Func<..., Task<ulong>>.
                return value.Type is INamedTypeSymbol { DelegateInvokeMethod: { } invoke } && IsTxIdTask(invoke.ReturnType, taskOf) ? value.Syntax : null;
        }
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
        && IsTxId(named.TypeArguments[0]);

    private static bool IsTxId(ITypeSymbol? type) =>
        type is { SpecialType: SpecialType.System_UInt64 }
        || type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
        && nullable.TypeArguments[0].SpecialType == SpecialType.System_UInt64;
}
