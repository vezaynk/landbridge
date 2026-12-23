using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

/// <summary>An open draft survives a token refresh (spec §4.4) and still ends when the user really changes.</summary>
public sealed class DraftContextTests
{
    [Theory]
    [InlineData("ann", true)]
    [InlineData("bob", false)]
    public async Task A_draft_outlives_a_new_principal_only_for_the_same_user(string next, bool survives)
    {
        List<string> saved = [];
        using var host = Host.Create(userDependent: true, manualIdentity: true);
        host.Todos["ann"].Reset([new Todo(1, "server")]);
        host.Todos["bob"].Reset([new Todo(1, "bob's")]);
        using var scope = host.CreateScope();
        scope.Identity.Set(TestIdentity.Principal("ann"));
        using var subscription = scope.Todos.Connect().Subscribe();
        var transactions = scope.Services.GetRequiredService<ILiveTransactions>();
        using var draft = transactions.BeginDraft(ctx =>
        {
            saved.AddRange(ctx.MutationsFor(scope.Todos).Select(m => m.Modified!.Title));
            return Task.CompletedTask;
        });
        draft.Mutate(tx => tx.Update(scope.Todos, 1, t => t with { Title = "typed" }));

        scope.Identity.Set(TestIdentity.Principal(next));

        if (!survives)
        {
            Assert.ThrowsAny<InvalidOperationException>(() => draft.Mutate(tx => tx.Update(scope.Todos, 1, t => t with { Title = t.Title + " more" })));
            Assert.Equal("bob's", scope.Todos.Lookup(1).Value.Title);
            return;
        }

        draft.Mutate(tx => tx.Update(scope.Todos, 1, t => t with { Title = t.Title + " more" }));
        Assert.Equal("typed more", scope.Todos.Lookup(1).Value.Title);
        await draft.CommitAsync();
        Assert.Equal("typed more", saved[^1]);
    }
}
