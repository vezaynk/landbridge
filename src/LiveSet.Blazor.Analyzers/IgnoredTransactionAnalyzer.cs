using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace LiveSet.Blazor.Analyzers;

/// <summary>
/// Reports <c>LIVESET002</c> when the <c>LiveTransaction</c> a mutation returns is ignored: if the save fails, the change
/// disappears from the screen and the component can't say why. Assigning it to a discard (<c>_ = table.Update(...)</c>)
/// says that is intended. The same goes for the one <c>TryDelete</c> gives (<c>out _</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IgnoredTransactionAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for ignored transactions.</summary>
    public const string DiagnosticId = "LIVESET002";

    /// <summary>Descriptor for <c>LIVESET002</c>.</summary>
    public static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Ignored LiveSet transaction",
        messageFormat: "If '{0}' can't be saved, the change disappears without the user seeing why; pass the transaction to TrackMutation(...), await it, or discard it with '_'",
        category: "LiveSet.Blazor",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: "A mutation shows at once and is rolled back if saving it fails. The transaction it returns is the only way for the component to learn of the failure (it is also logged).");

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
            if (start.Compilation.GetTypeByMetadataName("LiveSet.LiveTransaction") is not { } transaction)
            {
                return;
            }

            start.RegisterOperationAction(
                operation =>
                {
                    var expression = ((IExpressionStatementOperation)operation.Operation).Operation;
                    var isConditional = false;
                    if (expression is IConditionalAccessOperation conditional)
                    {
                        isConditional = true;
                        expression = conditional.WhenNotNull;
                    }

                    if (expression is IInvocationOperation call && SymbolEqualityComparer.Default.Equals(call.Type, transaction) && (isConditional || !IsInAsyncCode(operation.Operation, operation.ContainingSymbol)))
                    {
                        operation.ReportDiagnostic(Diagnostic.Create(Rule, call.Syntax.GetLocation(), call.TargetMethod.Name));
                    }
                },
                OperationKind.ExpressionStatement);

            // TryDelete returns whether there was a row, so the compiler never warns about its transaction.
            start.RegisterOperationAction(
                operation =>
                {
                    var argument = (IArgumentOperation)operation.Operation;
                    if (argument is { Parameter: { RefKind: RefKind.Out } parameter, Parent: IInvocationOperation call }
                        && SymbolEqualityComparer.Default.Equals(parameter.Type, transaction)
                        && SymbolEqualityComparer.Default.Equals(parameter.ContainingAssembly, transaction.ContainingAssembly)
                        && (argument.Value is IDeclarationExpressionOperation declaration ? declaration.Expression : argument.Value) is ILocalReferenceOperation variable
                        && !IsRead(variable))
                    {
                        operation.ReportDiagnostic(Diagnostic.Create(Rule, call.Syntax.GetLocation(), call.TargetMethod.Name));
                    }
                },
                OperationKind.Argument);
        });
    }

    /// <summary>Whether something uses a local variable, rather than only sets it.</summary>
    private static bool IsRead(ILocalReferenceOperation variable)
    {
        IOperation root = variable;
        while (root.Parent is { } parent)
        {
            root = parent;
        }

        foreach (var operation in root.Descendants())
        {
            if (operation is ILocalReferenceOperation { IsDeclaration: false } reference
                && SymbolEqualityComparer.Default.Equals(reference.Local, variable.Local)
                && reference.Parent is not IArgumentOperation { Parameter.RefKind: RefKind.Out }
                && !(reference.Parent is ISimpleAssignmentOperation assignment && assignment.Target == reference))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>There the compiler warns already, because a transaction can be awaited (CS4014). It overlooks <c>a?.B()</c>.</summary>
    private static bool IsInAsyncCode(IOperation operation, ISymbol containing)
    {
        for (var parent = operation.Parent; parent is not null; parent = parent.Parent)
        {
            switch (parent)
            {
                case IAnonymousFunctionOperation lambda:
                    return lambda.Symbol.IsAsync;
                case ILocalFunctionOperation local:
                    return local.Symbol.IsAsync;
            }
        }

        return containing is IMethodSymbol { IsAsync: true };
    }
}
