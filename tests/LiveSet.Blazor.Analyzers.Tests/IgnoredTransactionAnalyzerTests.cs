using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace LiveSet.Blazor.Analyzers.Tests;

public sealed class IgnoredTransactionAnalyzerTests
{
    [Theory]
    [InlineData("Todos.Insert(new Todo(1));")]
    [InlineData("Todos.Update(1, t => t);")]
    [InlineData("Todos.Batch(b => b.Delete(1));")]
    [InlineData("Transactions.Execute(tx => tx.Delete(Todos, 1));")]
    [InlineData("Maybe?.Delete(1);")]
    [InlineData("System.Action save = () => Todos.Delete(1);")]
    public async Task IgnoredTransaction_IsReported(string statement)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(statement));
        Assert.Equal(IgnoredTransactionAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
    }

    [Theory]
    [InlineData("_ = Todos.Delete(1);")]
    [InlineData("TrackMutation(Todos.Delete(1));")]
    [InlineData("var tx = Todos.Delete(1); System.Console.WriteLine(tx.State);")]
    [InlineData("await Todos.Delete(1).IsPersisted;")]
    [InlineData("await Todos.Delete(1).WaitForPersistAsync();")]
    [InlineData("Transactions.Execute(tx => tx.Delete(Todos, 1)).IsPersisted.GetAwaiter();")]
    [InlineData("System.Func<LiveTransaction> save = () => Todos.Delete(1);")]
    public async Task UsedOrDiscardedTransaction_IsNotReported(string statement) =>
        Assert.Empty(await AnalyzeAsync(statement));

    private static async Task<IReadOnlyList<Diagnostic>> AnalyzeAsync(string statement)
    {
        var source = $$"""
            #nullable enable
            using LiveSet;
            using LiveSet.Blazor;

            public sealed record Todo(int Id);
            public sealed class Page : LiveComponentBase
            {
                public ILiveTable<Todo, int> Todos { get; set; } = default!;
                public ILiveTable<Todo, int>? Maybe { get; set; }
                public ILiveTransactions Transactions { get; set; } = default!;
                public async System.Threading.Tasks.Task Run()
                {
                    await System.Threading.Tasks.Task.Yield();
                    {{statement}}
                }
            }
            """;
        var compilation = CSharpCompilation.Create(
            "IgnoredTransactionTest",
            [CSharpSyntaxTree.ParseText(source)],
            ExhaustiveDependenciesAnalyzerTests.BuildMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return await compilation.WithAnalyzers([new IgnoredTransactionAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    }
}
