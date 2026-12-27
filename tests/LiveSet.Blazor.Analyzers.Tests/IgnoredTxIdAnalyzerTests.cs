using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace LiveSet.Blazor.Analyzers.Tests;

public sealed class IgnoredTxIdAnalyzerTests
{
    [Theory]
    [InlineData("_ = Transactions.Execute(Change, persist: _ => Save());", "Save()")]
    [InlineData("_ = Transactions.Execute(Change, _ => SaveOrNull());", "SaveOrNull()")]
    [InlineData("_ = Transactions.Execute(Change, async _ => await Save());", "await Save()")]
    [InlineData("_ = Transactions.Execute(Change, async _ => await Save().ConfigureAwait(false));", "await Save().ConfigureAwait(false)")]
    [InlineData("_ = Transactions.Execute(Change, _ => { if (Flag) { return Save(); } return Task.CompletedTask; });", "Save()")]
    [InlineData("_ = Transactions.Execute(Change, SaveWith);", "SaveWith")]
    [InlineData("Func<LiveTransactionContext, Task<ulong>> save = SaveWith; _ = Transactions.Execute(Change, save);", "save")]
    [InlineData("_ = Transactions.Execute(Change, async _ => { await Save(); });", "await Save()")]
    [InlineData("_ = Transactions.Execute(Change, async ctx => { _ = await Save(); });", "await Save()")]
    [InlineData("_ = Transactions.Execute(Change, async _ => Save());", "Save()")]
    [InlineData("_ = Transactions.Execute(Change, async ctx => { var id = await Save(); });", "await Save()")]
    [InlineData("_ = Transactions.Execute(Change, async ctx => { await Save(); await ctx.WaitForTxAsync(Todos, await Save()); });", "await Save()")]
    [InlineData("_ = Transactions.Execute(Change, async ctx => { var result = await Close(ctx.CancellationToken); });", "await Close(ctx.CancellationToken)")]
    [InlineData("_ = Transactions.Execute(Change, _ => Close(default));", "Close(default)")]
    [InlineData("_ = Transactions.Execute(Change, async delegate { await Save(); });", "await Save()")]
    [InlineData("Func<LiveTransactionContext, Task> save = _ => Save(); _ = Transactions.Execute(Change, save);", "Save()")]
    [InlineData("Func<LiveTransactionContext, Task> save = SaveWith; _ = Transactions.Execute(Change, save);", "SaveWith")]
    [InlineData("using var draft = Transactions.BeginDraft(); _ = draft.Commit(async _ => { await Save(); });", "await Save()")]
    [InlineData("Builder.AddAction<int>((_, tx) => Change(tx), async (_, _) => { await Save(); });", "await Save()")]
    [InlineData("using var draft = Transactions.BeginDraft(_ => Save());", "Save()")]
    [InlineData("using var draft = Transactions.BeginDraft(); _ = draft.Commit(_ => Save());", "Save()")]
    [InlineData("using var draft = Transactions.BeginDraft(); _ = draft.CommitAsync(_ => Save());", "Save()")]
    [InlineData("_ = Transactions.CreatePacedMutations<int>((_, tx) => Change(tx), _ => Save(), LivePacingStrategy.Debounce(TimeSpan.FromSeconds(1)));", "Save()")]
    [InlineData("_ = PacedMutations<int>(Transactions, (_, tx) => Change(tx), _ => Save(), LivePacingStrategy.Debounce(TimeSpan.FromSeconds(1)));", "Save()")]
    [InlineData("Builder.AddAction<int>((_, tx) => Change(tx), (_, _) => Save());", "Save()")]
    public async Task IdFromACallbackThatCanSpanTables_IsReported(string statement, string at)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(statement));
        Assert.Equal(IgnoredTxIdAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(at, diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan));
    }

    [Theory]
    [InlineData("_ = Todos.Batch(b => b.Delete(1), persist: async _ => { await Save(); });")]
    [InlineData("Func<BatchMutationContext<Todo, int>, Task> save = _ => Save(); _ = Todos.Batch(b => b.Delete(1), save);")]
    [InlineData("Table.OnInsert(async _ => { await Save(); });")]
    [InlineData("Table.OnUpsert(async _ => { await Save(); });")]
    [InlineData("Table.OnUpdate(async _ => { var id = await Save(); });")]
    [InlineData("Table.OnDelete(async ctx => { _ = await Close(default); });")]
    [InlineData("Table.OnBatch(async _ => { await Save(); });")]
    public async Task IdACallbackOfOneTableDrops_IsReported(string statement)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(statement));
        Assert.Equal(IgnoredTxIdAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Contains("return it, or use 'await ctx.WaitForTxAsync(txid)'", diagnostic.GetMessage());
    }

    [Theory]
    [InlineData("_ = Transactions.Execute(Change, async ctx => await ctx.WaitForTxAsync(Todos, await Save()));")]
    [InlineData("_ = Transactions.Execute(Change, async ctx => { var id = await Save(); await ctx.WaitForTxAsync(Todos, id); });")]
    [InlineData("_ = Transactions.Execute(Change, async ctx => { Func<Task<ulong>> save = () => Save(); await ctx.WaitForTxAsync(Todos, await save()); });")]
    [InlineData("_ = Transactions.Execute(Change, async ctx => { var result = await Close(default); await ctx.WaitForTxAsync(Todos, result.TxId); });")]
    [InlineData("_ = Transactions.Execute(Change, async ctx => { var id = await Save(); await Wait(ctx, id); });")] // may wait
    [InlineData("_ = Transactions.CreatePacedMutations<int>((_, tx) => Change(tx), async ctx => { var id = await Save(); await Wait(ctx, id); }, LivePacingStrategy.Debounce(TimeSpan.FromSeconds(1)));")]
    [InlineData("Func<LiveTransactionContext, Task> save = _ => Save(); save = _ => Task.CompletedTask; _ = Transactions.Execute(Change, save);")]
    [InlineData("_ = Transactions.Execute(Change, async _ => { await SaveChangesAsync(); });")]
    [InlineData("_ = Todos.Batch(b => b.Delete(1), async ctx => { await ctx.WaitForTxAsync(await Save()); });")]
    [InlineData("Table.OnUpdate(_ => Save());")]
    [InlineData("Table.OnUpdate(async _ => await SaveOrNull());")]
    [InlineData("Table.OnUpdate(async ctx => { var id = await Save(); await ctx.WaitForTxAsync(id); });")]
    [InlineData("Table.OnUpdate(async ctx => { var id = await Save(); await Wait(ctx, id); });")]
    [InlineData("Table.OnUpdate(async _ => { await SaveChangesAsync(); });")]
    [InlineData("_ = Transactions.Execute(Change, _ => SaveChangesAsync());")]
    [InlineData("_ = Transactions.Execute(Change, async _ => await SaveChangesAsync());")]
    [InlineData("_ = Transactions.Execute(Change, _ => Task.CompletedTask);")]
    [InlineData("_ = Transactions.Execute(Change, _ => throw new NotSupportedException());")]
    [InlineData("_ = Transactions.Execute(Change, persist: null);")]
    [InlineData("_ = Transactions.Execute(Change);")]
    [InlineData("_ = Todos.Batch(b => b.Delete(1), persist: _ => Save());")] // this one waits
    [InlineData("_ = Todos.Batch(b => b.Delete(1), persist: async _ => await SaveOrNull());")]
    [InlineData("Other(persist: _ => Save());")]
    public async Task OtherCallbacks_AreNotReported(string statement) => Assert.Empty(await AnalyzeAsync(statement));

    private static async Task<IReadOnlyList<Diagnostic>> AnalyzeAsync(string statement)
    {
        var source = $$"""
            #nullable enable
            using System;
            using System.Threading.Tasks;
            using LiveSet;
            using LiveSet.Blazor;

            public sealed record Todo(int Id);
            public sealed record Closed(ulong TxId);
            public sealed class Page : LiveComponentBase
            {
                public ILiveTable<Todo, int> Todos { get; set; } = default!;
                public ILiveTransactions Transactions { get; set; } = default!;
                public LiveSetBuilder Builder { get; set; } = default!;
                public LiveTableBuilder<Todo, int> Table { get; set; } = default!;
                public bool Flag { get; set; }
                private void Change(ILiveTransactionBuilder tx) => tx.Delete(Todos, 1);
                private static Task<ulong> Save() => Task.FromResult(7UL);
                private static Task<ulong> SaveWith(LiveTransactionContext context) => Save();
                private static Task<ulong?> SaveOrNull() => Task.FromResult<ulong?>(null);
                private static Task<Closed> Close(System.Threading.CancellationToken ct) => Task.FromResult(new Closed(7));
                private static Task Wait(LiveTransactionContext context, ulong id) => Task.CompletedTask;
                private static Task Wait(MutationContext<Todo, int> context, ulong id) => Task.CompletedTask;
                private static Task Wait(LivePacedContext context, ulong id) => Task.CompletedTask;
                private static Task<int> SaveChangesAsync() => Task.FromResult(1);
                private static void Other(Func<int, Task> persist) { }
                public void Run()
                {
                    {{statement}}
                }
            }
            """;
        var compilation = CSharpCompilation.Create(
            "IgnoredTxIdTest",
            [CSharpSyntaxTree.ParseText(source)],
            TestReferences.All,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return await compilation.WithAnalyzers([new IgnoredTxIdAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    }
}
