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
    [InlineData("System.Func<System.Threading.Tasks.Task> save = async () => await System.Threading.Tasks.Task.Yield(); Todos.Delete(1);")]
    public async Task IgnoredTransaction_IsReported(string statement)
    {
        var (reported, compiler) = await AnalyzeAsync(statement, async: false);
        Assert.Empty(compiler);
        var diagnostic = Assert.Single(reported);
        Assert.Equal(IgnoredTransactionAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
    }

    /// <summary>A transaction can be awaited, so the compiler has its own warning there. One is enough.</summary>
    [Theory]
    [InlineData("Todos.Insert(new Todo(1));")]
    [InlineData("Transactions.Execute(tx => tx.Delete(Todos, 1));")]
    [InlineData("System.Func<System.Threading.Tasks.Task> save = async () => { Todos.Delete(1); await System.Threading.Tasks.Task.Yield(); };")]
    public async Task InAsyncCode_TheCompilerReportsIt(string statement)
    {
        var (reported, compiler) = await AnalyzeAsync(statement, async: true);
        Assert.Empty(reported);
        Assert.Equal("CS4014", Assert.Single(compiler).Id);
    }

    [Fact]
    public async Task InAsyncCode_AConditionalCallIsStillReported()
    {
        var (reported, compiler) = await AnalyzeAsync("Maybe?.Delete(1);", async: true);
        Assert.Single(reported);
        Assert.Empty(compiler);
    }

    [Theory]
    [InlineData("Todos.TryDelete(1, out var tx);")]
    [InlineData("if (Todos.TryDelete(1, out var tx)) { System.Console.WriteLine(); }")]
    [InlineData("LiveTransaction? tx; Todos.TryDelete(1, out tx); tx = null;")]
    [InlineData("Maybe?.TryDelete(1, out var tx);")]
    [InlineData("System.Action save = () => Todos.TryDelete(1, out var tx);")]
    public async Task IgnoredTransactionOfTryDelete_IsReported(string statement)
    {
        foreach (var isAsync in new[] { false, true })
        {
            var (reported, _) = await AnalyzeAsync(statement, isAsync);
            Assert.Contains("'TryDelete'", Assert.Single(reported).GetMessage());
        }
    }

    [Theory]
    [InlineData("Todos.TryDelete(1, out _);")]
    [InlineData("if (Todos.TryDelete(1, out var tx)) { await tx; }")]
    [InlineData("if (Todos.TryDelete(1, out var tx)) { TrackMutation(tx); }")]
    [InlineData("LiveTransaction? tx; if (Todos.TryDelete(1, out tx)) { await tx; }")]
    [InlineData("Todos.TryDelete(1, out var tx); System.Action log = () => System.Console.WriteLine(tx?.State);")]
    [InlineData("_ = Todos.Delete(1);")]
    [InlineData("TrackMutation(Todos.Delete(1));")]
    [InlineData("var tx = Todos.Delete(1); System.Console.WriteLine(tx.State);")]
    [InlineData("await Todos.Delete(1);")]
    [InlineData("await Todos.Delete(1).AsTask();")]
    [InlineData("Transactions.Execute(tx => tx.Delete(Todos, 1)).AsTask().GetAwaiter();")]
    [InlineData("System.Func<LiveTransaction> save = () => Todos.Delete(1);")]
    public async Task UsedOrDiscardedTransaction_IsNotReported(string statement)
    {
        var (reported, compiler) = await AnalyzeAsync(statement, async: true);
        Assert.Empty(reported);
        Assert.Empty(compiler);
    }

    private static async Task<(IReadOnlyList<Diagnostic> Analyzer, IReadOnlyList<Diagnostic> Compiler)> AnalyzeAsync(string statement, bool async)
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
                public {{(async ? "async System.Threading.Tasks.Task" : "void")}} Run()
                {
                    {{(async ? "await System.Threading.Tasks.Task.Yield();" : "")}}
                    {{statement}}
                }
            }
            """;
        var compilation = CSharpCompilation.Create(
            "IgnoredTransactionTest",
            [CSharpSyntaxTree.ParseText(source)],
            TestReferences.All,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var compiler = compilation.GetDiagnostics();
        Assert.Empty(compiler.Where(d => d.Severity == DiagnosticSeverity.Error));
        return (
            await compilation.WithAnalyzers([new IgnoredTransactionAnalyzer()]).GetAnalyzerDiagnosticsAsync(),
            [.. compiler.Where(d => d.Severity == DiagnosticSeverity.Warning)]);
    }
}
