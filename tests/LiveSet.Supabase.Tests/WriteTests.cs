using System.Net;
using System.Text.Json.Nodes;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using static LiveSet.Supabase.Tests.SupabaseApp;

namespace LiveSet.Supabase.Tests;

/// <summary>An optimistic row gives way to the server's row without a gap, and an accepted write is never undone on screen.</summary>
public sealed class WriteTests
{
    private static async Task<Screen<Todo>> OpenAsync(SupabaseApp app)
    {
        var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        return screen;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInsertBecomesTheReturnedRow_WhicheverComesFirst_WithoutAnotherRead(bool echoComesFirst)
    {
        await using var app = WithTodos();
        using var screen = await OpenAsync(app);
        app.Server.HoldEvents = !echoComesFirst;
        var post = app.Server.Hold(r => r.Method == "POST");
        app.Server.Intercept = r =>
        {
            // A trigger changes what was sent.
            if (r.Method == "POST")
            {
                r.Body!["title"] = "Milk";
            }

            return null;
        };
        var transaction = app.Todos.Insert(new Todo(1, "milk"));
        Assert.Equal("milk", screen[1]!.Title);
        await post.Run();
        await Settle();
        await post.Release();
        await transaction.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Milk", screen[1]!.Title);
        app.Server.SendEvents();
        await Settle();

        Assert.Equal(["milk", "Milk"], screen.History(1).Select(r => r?.Title));
        Assert.DoesNotContain(app.Server.Requests, r => r.ReadsKeys);
        var request = app.Server.Requests.Single(r => r.Method == "POST");
        Assert.Contains("return=representation", request.Prefer);

        // Neither the column the database fills in nor the one computed in .NET is sent.
        Assert.Equal(["id", "title", "project_id", "done", "note"], request.Body!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public async Task AnUpdateSendsOnlyWhatChanged()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one", note: "x"));
        using var screen = await OpenAsync(app);
        var transaction = app.Todos.Update(1, t => t with { Done = true, Note = null });
        await transaction.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var request = app.Server.Requests.Single(r => r.Method == "PATCH");
        Assert.Equal("""{"done":true,"note":null}""", request.Body!.ToJsonString());
        Assert.Equal(new Todo(1, "one", 0, true, null, Version: 2), screen[1]);

        // Nothing to save, nothing to send.
        await app.Todos.Update(1, t => t with { }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(app.Server.Requests, r => r.Method == "PATCH");
    }

    [Fact]
    public async Task ADeleteRemovesTheRowForGood()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);
        app.Server.HoldEvents = true;
        await app.Todos.Delete(1).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        app.Server.SendEvents();
        await Settle();
        Assert.Equal(["one", null], screen.History(1).Select(r => r?.Title));
    }

    [Fact]
    public async Task AnOlderEventDoesNotReplaceTheWrittenRow()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);
        app.Server.HoldEvents = true;

        // Someone else's commit, ours on top of it, and only then both events.
        app.Server.Update("todos", 1, r => r["title"] = "theirs");
        await app.Todos.Update(1, t => t with { Title = "ours" }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        app.Server.SendEvents(1);
        await Settle();
        app.Server.SendEvents();
        await Settle();
        Assert.Equal("ours", screen[1]!.Title);
        Assert.DoesNotContain("theirs", screen.History(1).Select(r => r?.Title));
    }

    [Fact]
    public async Task ASnapshotFromBeforeTheWriteDoesNotUndoIt()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);
        app.Server.HoldEvents = true;
        var read = app.Server.Hold(r => r.IsRead && !r.ReadsKeys);
        var resync = app.Todos.RefreshAsync();
        await read.Run();
        await app.Todos.Update(1, t => t with { Title = "ours" }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await app.Todos.Insert(new Todo(2, "new")).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await read.Release();
        await resync;
        await Settle();
        app.Server.SendEvents();
        await Settle();
        Assert.Equal(["ours", "new"], screen.Rows.Select(r => r.Title));
        Assert.DoesNotContain("one", screen.History(1).Skip(1).Select(r => r?.Title));
        Assert.DoesNotContain(null, screen.History(2).Select(r => r?.Title));
    }

    [Fact]
    public async Task AResponseThatCannotBeOrderedIsReadAgainBeforeTheOptimisticRowGoes()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);

        // Our write commits, someone writes on top of it, and a full read returns that before our answer arrives.
        var patch = app.Server.Hold(r => r.Method == "PATCH");
        var transaction = app.Todos.Update(1, t => t with { Title = "ours" });
        await patch.Run();
        app.Server.Update("todos", 1, r => r["title"] = "newer", isReported: false);
        await app.Todos.RefreshAsync();
        var confirm = app.Server.Hold(r => r.ReadsKeys);
        await patch.Release();
        await confirm.Arrived;
        Assert.False(transaction.AsTask().IsCompleted);
        await confirm.Release();
        await transaction.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["one", "ours", "newer"], screen.History(1).Select(r => r!.Title).Distinct());
    }

    [Fact]
    public async Task ARefusedWriteIsRolledBack()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);
        app.Server.Intercept = r => r.IsRead ? null : FakeSupabase.Error(HttpStatusCode.Forbidden, "42501", "new row violates row-level security policy");
        var error = await Assert.ThrowsAsync<SupabaseException>(() => app.Todos.Insert(new Todo(9, "no")).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(("42501", HttpStatusCode.Forbidden), (error.Code, error.StatusCode!.Value));
        await Eventually(() => screen[9] is null);
    }

    [Fact]
    public async Task AWriteThatChangedNothingFails()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"), Row(2, "two"));
        using var screen = await OpenAsync(app);
        app.Server.Delete("todos", 1, isReported: false);
        var error = await Assert.ThrowsAsync<SupabaseException>(() => app.Todos.Update(1, t => t with { Title = "x" }).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("changed nothing", error.Message);

        // And the missed delete is noticed.
        await Eventually(() => screen.Keys is [2]);

        // PostgREST answers a delete that a policy blocks with success and no rows.
        app.Server.Intercept = r => r.Method == "DELETE" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") } : null;
        error = await Assert.ThrowsAsync<SupabaseException>(() => app.Todos.Delete(2).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("policy", error.Message);
        await Eventually(() => screen.Keys is [2]);
    }

    [Fact]
    public async Task ALostAnswerIsLookedUp()
    {
        await using var app = WithTodos();
        using var screen = await OpenAsync(app);
        app.Server.HoldEvents = true;
        app.Server.Intercept = r =>
        {
            if (r.Method != "POST")
            {
                return null;
            }

            app.Server.Insert("todos", Row(1, "saved"));
            throw new HttpRequestException("The response ended prematurely.");
        };
        await Assert.ThrowsAsync<HttpRequestException>(() => app.Todos.Insert(new Todo(1, "saved")).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        await Eventually(() => screen[1]?.Title == "saved");
    }

    [Fact]
    public async Task AnOwnHandlerKeepsTheOptimisticRowUntilTheSavedOneIsRead()
    {
        SupabaseApp app = null!;
        await using var _ = app = WithTodos(t => t.OnUpdate(ctx =>
        {
            app.Server.Update("todos", ctx.Key, r => r["title"] = ctx.Row.Title + "!");
            return Task.CompletedTask;
        }));
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);
        await app.Todos.Update(1, t => t with { Title = "two" }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["one", "two", "two!"], screen.History(1).Select(r => r!.Title));
        Assert.Single(app.Server.Requests, r => r.ReadsKeys);
    }

    [Fact]
    public async Task AnOlderReadArrivingMeanwhileDoesNotTakeTheOptimisticRowAway()
    {
        SupabaseApp app = null!;
        await using var _ = app = WithTodos(t => t.OnUpdate(ctx =>
        {
            app.Server.HoldEvents = true;
            app.Server.Update("todos", ctx.Key, r => r["title"] = ctx.Row.Title + "!");
            return Task.CompletedTask;
        }));
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);
        app.Server.Update("todos", 1, r => r["title"] = "theirs", isReported: false);
        var older = app.Server.Hold(r => !r.ReadsKeys);
        var resync = app.Todos.RefreshAsync();
        await older.Run();
        var read = app.Server.Hold(r => r.ReadsKeys);
        var update = app.Todos.Update(1, t => t with { Title = "two" });
        await read.Arrived;
        await older.Release();
        await resync;
        Assert.Equal("two", screen[1]!.Title);
        await read.Release();
        await update.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["one", "two", "two!"], screen.History(1).Select(r => r!.Title).Distinct());
    }

    [Fact]
    public async Task AnOwnHandlerCanPassOnTheServersRow()
    {
        SupabaseApp app = null!;
        await using var _ = app = WithTodos(t => t.OnInsert(ctx =>
        {
            app.Server.Insert("todos", Row(ctx.Key, ctx.Row.Title + "!"));
            ctx.WriteUpsert(ctx.Row with { Title = ctx.Row.Title + "!" });
            return Task.CompletedTask;
        }));
        using var screen = await OpenAsync(app);
        await app.Todos.Insert(new Todo(1, "one")).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Settle();
        Assert.Equal(["one", "one!"], screen.History(1).Select(r => r!.Title).Distinct());
        Assert.Equal("one!", screen[1]!.Title);
        Assert.DoesNotContain(app.Server.Requests, r => r.ReadsKeys);
    }

    [Fact]
    public async Task AnAcceptedWriteStaysWhenReadingItBackFails()
    {
        SupabaseApp app = null!;
        await using var _ = app = WithTodos(t => t.OnUpdate(ctx =>
        {
            app.Server.HoldEvents = true;
            app.Server.Update("todos", ctx.Key, r => r["title"] = ctx.Row.Title + "!");
            app.Server.Intercept = _ => FakeSupabase.Error(HttpStatusCode.BadGateway, "x", "down");
            return Task.CompletedTask;
        }));
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);
        await app.Todos.Update(1, t => t with { Title = "two" }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("two", screen[1]!.Title);

        app.Server.Intercept = null;
        await app.AdvanceUntil(() => screen[1]!.Title == "two!");
        Assert.Equal(["one", "two", "two!"], screen.History(1).Select(r => r!.Title));
    }

    [Fact]
    public async Task ABatchOfOneKindIsOneRequest()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"), Row(2, "two"), Row(3, "three"));
        using var screen = await OpenAsync(app);
        await app.Todos.Batch(b =>
        {
            b.Insert(new Todo(4, "four"));
            b.Insert(new Todo(5, "five", Note: "n"));
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, Assert.IsType<JsonArray>(app.Server.Requests.Single(r => r.Method == "POST").Body).Count);
        Assert.Equal(5, screen.Rows.Count);

        await app.Todos.Batch(b =>
        {
            b.Update(1, t => t with { Done = true });
            b.Update(2, t => t with { Done = true });
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("""(id.in.("1","2"))""", app.Server.Requests.Single(r => r.Method == "PATCH").Filter);
        Assert.Equal((2, 2), (screen[1]!.Version, screen[2]!.Version));

        // The updates' own events, which would otherwise arrive after the delete and need a look.
        await Settle();

        await app.Todos.Batch(b =>
        {
            b.Delete(1);
            b.Delete(2);
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(app.Server.Requests, r => r.Method == "DELETE");
        Assert.Equal([3, 4, 5], screen.Keys);
        Assert.DoesNotContain(app.Server.Requests, r => r.ReadsKeys);
    }

    [Fact]
    public async Task AnUpsertAddsOrReplaces_AndBecomesTheReturnedRow()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one", done: true, note: "x"));
        using var screen = await OpenAsync(app);
        await app.Todos.Upsert(new Todo(1, "ONE")).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await app.Todos.Upsert(new Todo(2, "two")).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([new Todo(1, "ONE", Version: 2), new Todo(2, "two")], screen.Rows.OrderBy(t => t.Id));

        // Someone else added the row, and we haven't heard of it.
        app.Server.HoldEvents = true;
        app.Server.Set("todos", Row(1, "ONE", version: 2), Row(2, "two"), Row(3, "theirs"));
        await app.Todos.Batch(b =>
        {
            b.Upsert(new Todo(3, "ours"));
            b.Upsert(new Todo(4, "four"));
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        app.Server.SendEvents();
        await Settle();
        Assert.Equal((2, "ours"), (screen[3]!.Version, screen[3]!.Title));
        Assert.Equal([1, 2, 3, 4], screen.Keys);
        var posts = app.Server.Requests.Where(r => r.Method == "POST").ToList();
        Assert.Equal(3, posts.Count);
        Assert.All(posts, r => Assert.Contains("resolution=merge-duplicates", r.Prefer));
    }

    [Fact]
    public async Task AnUpsertRunsTheAppsOwnHandler_AndThenReadsTheRow()
    {
        FakeSupabase? server = null;
        await using var app = WithTodos(t => t.OnUpsert(ctx =>
        {
            server!.Set("todos", Row(ctx.Key, ctx.Row.Title + "!"));
            return Task.CompletedTask;
        }));
        server = app.Server;
        using var screen = await OpenAsync(app);
        await app.Todos.Upsert(new Todo(1, "one")).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("one!", screen[1]!.Title);
    }

    [Fact]
    public async Task AMixedBatchIsRefusedBeforeAnythingIsSent()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"), Row(2, "two"));
        using var screen = await OpenAsync(app);
        foreach (var edit in (Action<ILiveTableBatch<Todo, int>>[])
        [
            b => { b.Insert(new Todo(3, "three")); b.Delete(1); },
            b => { b.Update(1, t => t with { Title = "x" }); b.Update(2, t => t with { Title = "y" }); },
        ])
        {
            var error = await Assert.ThrowsAsync<NotSupportedException>(() => app.Todos.Batch(edit).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("Postgres function", error.Message);
        }

        Assert.All(app.Server.Requests, r => Assert.True(r.IsRead));
        Assert.Equal(["one", "two"], screen.Rows.Select(r => r.Title));
    }

    [Fact]
    public async Task ABatchHandlerCanCallAFunction()
    {
        await using var app = WithTodos(t => t.OnBatch(async batch =>
        {
            var rows = await batch.Services.GetRequiredService<SupabaseRpc>().CallAsync(
                "rename", new RenameArguments([.. batch.Mutations.Select(m => m.Key)], "renamed"), TestJson.Default.RenameArguments, TestJson.Default.TodoArray, cancellationToken: batch.CancellationToken);
            batch.WriteBatch(b => b.UpsertRange(rows!));
        }));
        app.Server.Set("todos", Row(1, "one"), Row(2, "two"));
        using var screen = await OpenAsync(app);
        app.Server.Intercept = r => r.Path != "rpc/rename" ? null : new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new JsonArray(r.Body!["ids"]!.AsArray().Select(id => (JsonNode)Row(id!.GetValue<int>(), "renamed", version: 2)).ToArray()).ToJsonString()),
        };
        await app.Todos.Batch(b =>
        {
            b.Update(1, t => t with { Title = "a" });
            b.Update(2, t => t with { Title = "b" });
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(screen.Rows, r => Assert.Equal(("renamed", 2), (r.Title, r.Version)));
        Assert.DoesNotContain(app.Server.Requests, r => r.ReadsKeys);
    }

    [Fact]
    public async Task ABatchsPersistCallbackShowsTheRowItsServerReturned()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);
        app.Server.HoldEvents = true;
        await app.Todos.Batch(
            b => b.Update(1, t => t with { Title = "mine" }),
            batch =>
            {
                batch.WriteUpsert(screen.Rows.Single() with { Title = "server's" });
                return Task.CompletedTask;
            }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["one", "mine", "server's"], screen.History(1).Select(r => r!.Title));
        Assert.DoesNotContain(app.Server.Requests, r => r.ReadsKeys);
    }

    [Fact]
    public async Task AMultiTableTransactionCanWaitForARefresh()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);
        var transactions = app.Scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        await transactions.Execute(
            tx => tx.Update(app.Todos, 1, t => t with { Title = "two" }),
            async tx =>
            {
                app.Server.HoldEvents = true;
                app.Server.Update("todos", 1, r => r["title"] = "TWO");
                await tx.RefreshAsync(app.Todos);
            }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["one", "two", "TWO"], screen.History(1).Select(r => r!.Title));
    }

    [Fact]
    public async Task AMultiTableTransactionShowsTheRowsItsServerReturned()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"), Row(2, "two"));
        using var screen = await OpenAsync(app);
        app.Server.Requests.Clear();
        app.Server.HoldEvents = true;
        await app.Scope.ServiceProvider.GetRequiredService<ILiveTransactions>().Execute(
            tx =>
            {
                tx.Update(app.Todos, 1, t => t with { Title = "mine" });
                tx.Delete(app.Todos, 2);
            },
            tx =>
            {
                tx.WriteBatch(app.Todos, b =>
                {
                    b.Upsert(screen.Rows.Single(r => r.Id == 1) with { Title = "server's" });
                    b.Delete(2);
                });
                return Task.CompletedTask;
            }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["one", "mine", "server's"], screen.History(1).Select(r => r!.Title));
        Assert.Equal([1], screen.Keys);
        Assert.DoesNotContain(app.Server.Requests, r => r.ReadsKeys);
    }

    /// <summary>Nothing says whose row it is or how old, so the server is asked.</summary>
    [Fact]
    public async Task ARowPushedFromOutsideAHandlerIsReadAgain()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = await OpenAsync(app);
        app.Server.HoldEvents = true;
        app.Server.Update("todos", 1, r => r["title"] = "current");
        app.Todos.WriteUpsert(screen.Rows.Single() with { Title = "stale" });
        await Eventually(() => screen.Rows.Single().Title == "current");
        Assert.Equal(["one", "current"], screen.History(1).Select(r => r!.Title));
    }
}
