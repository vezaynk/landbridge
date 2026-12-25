using System.Net;
using System.Reactive.Subjects;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DynamicData;
using LiveSet.Fetch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LiveSet.Postgrest.Tests;

internal sealed record Todo(int Id, string? Title, int ProjectId = 0, bool Done = false, string? Note = null, int Version = 1);

internal sealed record Document(int Id, string Title, string? Owner);

internal sealed record TodoTag(int TodoId, Guid TagId, string? Note = null, int Version = 1);

internal sealed record RenameArguments(int Id, string Title);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(Todo))]
[JsonSerializable(typeof(Document))]
[JsonSerializable(typeof(TodoTag))]
[JsonSerializable(typeof(FilterRow))]
[JsonSerializable(typeof(RenameArguments))]
[JsonSerializable(typeof(Todo[]))]
internal sealed partial class TestJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Todo))]
internal sealed partial class IgnoringJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(Todo))]
internal sealed partial class IgnoringDefaultsJson : JsonSerializerContext;

/// <summary>Tables that read, poll and save through a PostgREST API.</summary>
public sealed class PostgrestTests
{
    [Fact]
    public async Task AQueryIsAnsweredByTheServer_WhateverItsRowCap()
    {
        await using var app = new App(t => t.OnDemand());
        app.Server.MaxRows = 2;
        app.Server.EstimatedRows = 1;
        Fill(app, 9);
        using var page = app.Todos.Where(t => t.ProjectId == 1).OrderByDescending(t => t.Id).Skip(1).Take(5).AsObservableCache();
        await Eventually(() => page.Keys.Order().SequenceEqual([4, 5, 6, 7, 8]));
        Assert.All(app.Server.Requests, r => Assert.Equal(("""(project_id.eq."1")""", "id.desc.nullslast"), (r.Filter, r.Query["order"])));

        var requests = app.Server.Requests.Count;
        using var none = app.Todos.Where(t => Array.Empty<int>().Contains(t.Id)).AsObservableCache();
        await Eventually(() => app.Server.Requests.Count == requests && none.Count == 0);
    }

    /// <summary>A join asks an on-demand table for all its parents by key, and servers refuse long URLs.</summary>
    [Fact]
    public async Task ManyKeysAreAskedForInSeveralRequests()
    {
        await using var app = new App(t => t.OnDemand());
        app.Server.Intercept = r => r.Url.Length > 8000 ? FakeSupabase.Error(HttpStatusCode.RequestUriTooLong, "PGRST100", "URI too long") : null;
        Fill(app, 3000);
        int[] ids = [.. Enumerable.Range(1, 2500)];
        using var some = app.Todos.Where(t => t.ProjectId == 1 && ids.Contains(t.Id)).AsObservableCache();
        await Eventually(() => some.Count == 2500 || app.Todos.Error is not null);
        Assert.Null(app.Todos.Error);
        Assert.Equal(2500, some.Count);

        // A page is cut from all of them.
        using var page = app.Todos.Where(t => ids.Contains(t.Id)).OrderByDescending(t => t.Id).Skip(1).Take(3).AsObservableCache();
        await Eventually(() => page.Keys.Order().SequenceEqual([2497, 2498, 2499]));
        Assert.All(app.Server.Requests, r => Assert.Equal(1, r.Query["and"].Split("in.(").Length - 1));
    }

    [Fact]
    public async Task AKeyOfSeveralColumns_IsReadAndSaved()
    {
        await using var app = new App();
        app.Server.KeyColumns["todo_tags"] = ["todo_id", "tag_id"];
        app.Server.Set("todo_tags", [.. Enumerable.Range(0, 20).Select(i => TagRow(i / 5, i % 5))]);
        app.Server.MaxRows = 3;
        var table = app.Tags;
        using var rows = table.Connect().AsObservableCache();
        await Eventually(() => rows.Count == 20);
        var tag = new Guid(3, 0, 0, new byte[8]);
        await table.Update((2, tag), t => t with { Note = "mine" });
        await table.Delete((1, tag));
        await table.Insert(new TodoTag(9, tag));
        Assert.Equal("mine", Assert.Single(rows.Items, r => r.Note is not null).Note);
        Assert.False(rows.Lookup((1, tag)).HasValue);
        Assert.Equal(20, rows.Count);
    }

    /// <summary>No event tells of a row that moves from a part still to be read into one that already was.</summary>
    [Fact]
    public async Task ARowThatMovesBetweenThePartsOfALongListIsNotMissed()
    {
        await using var app = new App(t => t.OnDemand());
        app.Server.Set("todos", [.. Enumerable.Range(1, 1200).Select(i => Row(i, "t" + i, i))]);
        var first = app.Server.Hold(r => r.IsRead);
        int[] projects = [.. Enumerable.Range(1, 1000)];
        using var some = app.Todos.Where(t => projects.Contains(t.ProjectId)).AsObservableCache();
        await first.Run();
        app.Server.Update("todos", 1000, r => r["project_id"] = 1);
        await first.Release();
        await Eventually(() => some.Count == 1000);
        Assert.Equal(1, some.Lookup(1000).Value.ProjectId);

        // A key can't move, so a list of keys is read once.
        app.Server.Requests.Clear();
        int[] ids = [.. Enumerable.Range(1, 1000)];
        using var byKey = app.Todos.Where(t => ids.Contains(t.Id)).AsObservableCache();
        await Eventually(() => byKey.Count == 1000);
        Assert.Equal(app.Server.Requests.Count, app.Server.Requests.Select(r => r.Url).Distinct().Count());
    }

    [Fact]
    public async Task ARowWhoseKeyChangesInOneOfItsColumnsIsNotMissed()
    {
        await using var app = new App(tags: t => t.OnDemand());
        app.Server.KeyColumns["todo_tags"] = ["todo_id", "tag_id"];
        app.Server.Set("todo_tags", [.. Enumerable.Range(1, 1000).Select(i => TagRow(i, i))]);
        var first = app.Server.Hold(r => r.IsRead);
        int[] todos = [.. Enumerable.Range(1, 1000)];
        using var some = app.Tags.Where(t => todos.Contains(t.TodoId)).AsObservableCache();
        await first.Run();
        app.Server.Update("todo_tags", r => r["todo_id"]!.GetValue<int>() == 1000, r => r["todo_id"] = 1);
        await first.Release();
        await Eventually(() => some.Count == 1000);
        Assert.True(some.Lookup((1, new Guid(1000, 0, 0, new byte[8]))).HasValue);
    }

    private static JsonObject TagRow(int todo, int tag) =>
        new() { ["todo_id"] = todo, ["tag_id"] = new Guid(tag, 0, 0, new byte[8]).ToString(), ["note"] = null, ["version"] = 1 };

    [Fact]
    public async Task ARowThatOnlyTheFirstPassSawIsLookedUp()
    {
        await using var app = new App(t => t.OnDemand());
        app.Server.Set("todos", [.. Enumerable.Range(1, 1000).Select(i => Row(i, "t" + i, i))]);
        var reads = 0;
        app.Server.Intercept = r =>
        {
            // The second pass starts with the first URL again, and the rows move once it has been answered.
            if (r.IsRead && r.Url == app.Server.Requests.First().Url && ++reads == 2)
            {
                app.Server.Update("todos", 1000, x => x["project_id"] = 1);
                app.Server.Update("todos", 999, x => x["project_id"] = 5000);
                var answer = FakeSupabase.Rows(app.Server.Read("todos", x => x["id"]!.GetValue<int>() < 100));
                answer.Content.Headers.TryAddWithoutValidation("Content-Range", "0-98/99");
                return answer;
            }

            return null;
        };
        int[] projects = [.. Enumerable.Range(1, 1000)];
        using var some = app.Todos.Where(t => projects.Contains(t.ProjectId)).AsObservableCache();
        await Eventually(() => some.Count > 0);
        Assert.Equal(2, reads);
        Assert.True(some.Lookup(1000).HasValue);
        Assert.False(some.Lookup(999).HasValue);
    }

    [Fact]
    public async Task AWholeTableIsReadInPages_AndPolled()
    {
        await using var app = new App(options: f => f.PollInterval = TimeSpan.FromSeconds(30));
        app.Server.MaxRows = 2;
        Fill(app, 5);
        using var all = app.Todos.Connect().AsObservableCache();
        await Eventually(() => all.Count == 5);
        app.Server.Update("todos", 3, r => r["title"] = "theirs");
        app.Time.Advance(TimeSpan.FromSeconds(30));
        await Eventually(() => all.Lookup(3).Value.Title == "theirs");
        app.Server.Delete("todos", 4);
        await app.Todos.RefreshAsync();
        Assert.Equal([1, 2, 3, 5], all.Keys.Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReturnedRowReplacesTheOptimisticOne_WithoutARead(bool onDemand)
    {
        await using var app = new App(t => _ = onDemand ? t.OnDemand() : t);
        Fill(app, 1);
        using var rows = app.Todos.Where(t => t.ProjectId == 1).AsObservableCache();
        await Eventually(() => rows.Count == 1);
        var reads = app.Server.Requests.Count(r => r.IsRead);

        // The database counts versions.
        await Saved(app.Todos.Update(1, t => t with { Title = "ours" }));
        Assert.Equal(new Todo(1, "ours", 1, Version: 2), rows.Lookup(1).Value);
        await Saved(app.Todos.Insert(new Todo(2, "new", 1, Version: 99)));
        Assert.Equal(1, rows.Lookup(2).Value.Version);
        await Saved(app.Todos.Delete(1));
        Assert.Equal([2], rows.Keys);
        await Saved(app.Todos.Update(2, t => t with { }));
        Assert.Equal(reads, app.Server.Requests.Count(r => r.IsRead));
        Assert.Equal("""{"title":"ours"}""", app.Server.Requests.Single(r => r.Method == "PATCH").Body!.ToJsonString());
    }

    [Fact]
    public async Task ARefusedWriteIsRolledBackWithTheDatabasesError()
    {
        await using var app = new App();
        Fill(app, 2);
        using var rows = app.Todos.Connect().AsObservableCache();
        await Eventually(() => rows.Count == 2);
        app.Server.Intercept = r => r.Method == "PATCH" ? FakeSupabase.Error(HttpStatusCode.BadRequest, "23514", "violates check constraint") : null;
        var error = await Assert.ThrowsAsync<PostgrestException>(() => Saved(app.Todos.Update(1, t => t with { Title = "x" })));
        Assert.Equal(("23514", HttpStatusCode.BadRequest), (error.Code, error.StatusCode));
        Assert.Contains("PostgREST answered 400", error.Message);
        Assert.Equal("t1", rows.Lookup(1).Value.Title);

        // Gone without us hearing of it: the update says so, and the row goes.
        app.Server.Intercept = null;
        app.Server.Delete("todos", 1);
        error = await Assert.ThrowsAsync<PostgrestException>(() => Saved(app.Todos.Update(1, t => t with { Title = "x" })));
        Assert.Contains("changed nothing", error.Message);
        Assert.Equal([2], rows.Keys);

        // A policy that lets the user see the row but not delete it answers with no rows.
        app.Server.Intercept = r => r.Method == "DELETE" ? FakeSupabase.Rows([]) : null;
        error = await Assert.ThrowsAsync<PostgrestException>(() => Saved(app.Todos.Delete(2)));
        Assert.Contains("left the row in place", error.Message);
        Assert.Equal([2], rows.Keys);

        // Deleted by someone else already is as good as deleted.
        app.Server.Intercept = null;
        app.Server.Delete("todos", 2);
        await Saved(app.Todos.Delete(2));
        Assert.Empty(rows.Keys);
    }

    [Fact]
    public async Task AWriteWhoseAnswerIsLost_ShowsWhatWasSaved()
    {
        await using var app = new App();
        using var rows = app.Todos.Connect().AsObservableCache();
        await app.Todos.RefreshAsync();
        app.Server.Intercept = r =>
        {
            if (r.Method != "POST")
            {
                return null;
            }

            app.Server.Set("todos", Row(1, "saved", 0));
            throw new HttpRequestException("The connection was reset.");
        };
        await Assert.ThrowsAsync<HttpRequestException>(() => Saved(app.Todos.Insert(new Todo(1, "new"))));
        Assert.Equal("saved", Assert.Single(rows.Items).Title);
    }

    [Fact]
    public async Task ABatchIsOneRequest_OrRefused()
    {
        await using var app = new App();
        using var rows = app.Todos.Connect().AsObservableCache();
        await app.Todos.RefreshAsync();
        await Saved(app.Todos.Batch(b =>
        {
            b.Insert(new Todo(1, "a"));
            b.Insert(new Todo(2, "b"));
        }));
        await Saved(app.Todos.Batch(b =>
        {
            b.Update(1, t => t with { Done = true });
            b.Update(2, t => t with { Done = true });
        }));
        Assert.All(rows.Items, t => Assert.Equal((true, 2), (t.Done, t.Version)));
        Assert.Equal(2, app.Server.Requests.Count(r => !r.IsRead));
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => Saved(app.Todos.Batch(b =>
        {
            b.Insert(new Todo(3, "c"));
            b.Delete(1);
        })));
        Assert.Contains("PostgrestRpc", error.Message);
        Assert.Equal(2, app.Server.Requests.Count(r => !r.IsRead));
        await Saved(app.Todos.Batch(b =>
        {
            b.Delete(1);
            b.Delete(2);
        }));
        Assert.Empty(rows.Items);
    }

    [Fact]
    public async Task AnUpsertAddsOrReplaces_WithoutARead()
    {
        await using var app = new App();
        Fill(app, 1);
        app.Server.KeyColumns["todo_tags"] = ["todo_id", "tag_id"];
        using var rows = app.Todos.Connect().AsObservableCache();
        await Eventually(() => rows.Count == 1);

        // Added by someone else since.
        Fill(app, 2);
        app.Server.Requests.Clear();
        await Saved(app.Todos.Upsert(new Todo(1, "one")));
        await Saved(app.Todos.Upsert(new Todo(2, "two")));
        await Saved(app.Todos.Upsert(new Todo(3, "three")));
        Assert.Equal([new Todo(1, "one", Version: 2), new Todo(2, "two", Version: 2), new Todo(3, "three")], rows.Items.OrderBy(t => t.Id));
        Assert.All(app.Server.Requests, r => Assert.Equal(("POST", "\"id\"", "return=representation,resolution=merge-duplicates"), (r.Method, r.Query["on_conflict"], r.Prefer)));

        using var tags = app.Tags.Connect().AsObservableCache();
        await app.Tags.RefreshAsync();
        await Saved(app.Tags.Upsert(new TodoTag(1, Guid.Empty)));
        await Saved(app.Tags.Upsert(new TodoTag(1, Guid.Empty, "again")));
        Assert.Equal(new TodoTag(1, Guid.Empty, "again", 2), Assert.Single(tags.Items));
    }

    [Fact]
    public async Task ABatchOfUpsertsIsOneRequest_WhateverElseItDoesToTheirRows()
    {
        await using var app = new App();
        Fill(app, 3);
        using var rows = app.Todos.Connect().AsObservableCache();
        await Eventually(() => rows.Count == 3);
        app.Server.Requests.Clear();
        await Saved(app.Todos.Batch(b =>
        {
            b.Upsert(new Todo(1, "one"));
            b.Update(1, t => t with { Done = true });
            b.Update(2, t => t with { Done = true });
            b.Upsert(new Todo(2, "two"));
            b.Delete(3);
            b.Upsert(new Todo(3, "three"));
            b.Upsert(new Todo(4, "four"));
        }));
        Assert.Equal(
            [new Todo(1, "one", Done: true, Version: 2), new Todo(2, "two", Version: 2), new Todo(3, "three", Version: 2), new Todo(4, "four")],
            rows.Items.OrderBy(t => t.Id));
        Assert.Single(app.Server.Requests);
        await Assert.ThrowsAsync<NotSupportedException>(() => Saved(app.Todos.Batch(b =>
        {
            b.Upsert(new Todo(1, "x"));
            b.Insert(new Todo(9, "x"));
        })));
        await Saved(app.Todos.Batch(b =>
        {
            b.Upsert(new Todo(1, "x"));
            b.Delete(1);
        }));
        Assert.Equal(["POST", "DELETE"], app.Server.Requests.Select(r => r.Method));
    }

    /// <summary>A column that isn't sent keeps its value, so one the contract leaves out has to be sent anyway.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUpsertClearsWhatTheRowHad_ThoughTheContractIgnoresNulls(bool isLoaded)
    {
        await using var app = new App(json: IgnoringJson.Default.Todo);
        using var rows = app.Todos.Connect().AsObservableCache();
        await app.Todos.RefreshAsync();
        Fill(app, 2);
        app.Server.Update("todos", _ => true, r => r["note"] = "x");
        if (isLoaded)
        {
            await app.Todos.RefreshAsync();
        }

        Assert.Equal(isLoaded, rows.Lookup(1).HasValue);
        await Saved(app.Todos.Upsert(new Todo(1, "one")));
        Assert.Equal(new Todo(1, "one", Version: 2), rows.Lookup(1).Value);

        // One request writes the same columns of every row.
        await Saved(app.Todos.Batch(b =>
        {
            b.Upsert(new Todo(1, "one", Note: "n"));
            b.Upsert(new Todo(2, "two"));
        }));
        Assert.Equal([new Todo(1, "one", Note: "n", Version: 3), new Todo(2, "two", Version: 2)], rows.Items.OrderBy(t => t.Id));
    }

    [Fact]
    public async Task ADefaultValueIsSavedAsItself_ThoughTheContractIgnoresIt()
    {
        await using var app = new App(json: IgnoringDefaultsJson.Default.Todo);
        app.Server.Set("todos", Row(1, "one", 1));
        app.Server.Update("todos", 1, r => r["done"] = true);
        using var rows = app.Todos.Connect().AsObservableCache();
        await Eventually(() => rows.Count == 1);
        await Saved(app.Todos.Update(1, t => t with { Done = false }));
        Assert.Equal("""{"done":false}""", app.Server.Requests.Single(r => r.Method == "PATCH").Body!.ToJsonString());
        await Saved(app.Todos.Upsert(new Todo(1, "one")));
        Assert.Equal(0, rows.Lookup(1).Value.ProjectId);
    }

    [Fact]
    public async Task AKeyTheDatabaseMakesUpCantBeUpserted()
    {
        await using var app = new App(options: o => o.ReadOnlyColumns(t => t.Id));
        using var rows = app.Todos.Connect().AsObservableCache();
        await app.Todos.RefreshAsync();
        Assert.Throws<LiveMissingHandlerException>(() => app.Todos.Upsert(new Todo(1, "one")));
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => Saved(app.Todos.Batch(b => b.Upsert(new Todo(1, "one")))));
        Assert.Contains("key is read-only", error.Message);
        Assert.Empty(rows.Items);
    }

    [Fact]
    public async Task ReadsAndWritesAreMadeAsTheUser()
    {
        await using var app = new App();
        app.Server.Set("documents", Doc(1, "a's", "ada"), Doc(2, "b's", "bob"));
        app.User.SignIn("ada");
        using var rows = app.Documents.Connect().AsObservableCache();
        await Eventually(() => rows.Keys.SequenceEqual([1]));
        app.User.SignIn("bob");
        await Eventually(() => rows.Keys.SequenceEqual([2]));
        await Saved(app.Documents.Update(2, d => d with { Title = "x" }));
        Assert.Equal(["ada", "bob", "bob"], app.Server.Requests.Select(r => r.User));
        Assert.All(app.Server.Requests, r => Assert.Null(r.ApiKey));
    }

    /// <summary>A policy can read any claim, so two sessions of one user may see different rows.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionsOfOneUserReadWithTheirOwnToken(bool isOnDemand)
    {
        await using var app = new App(documents: t =>
        {
            if (isOnDemand)
            {
                t.OnDemand();
            }
        });
        app.Server.Set("documents", Doc(1, "any", "ada"), Doc(2, "second factor only", "ada"));
        app.Server.Intercept = r =>
        {
            if (r.Bearer == Jwt.For("ada", extra: SecondFactor))
            {
                return null;
            }

            var answer = FakeSupabase.Rows([Doc(1, "any", "ada")]);
            answer.Content.Headers.TryAddWithoutValidation("Content-Range", "0-0/1");
            return answer;
        };
        app.User.SignIn("ada");
        using var rows = app.Documents.Where(d => d.Id > 0).AsObservableCache();
        await Eventually(() => rows.Keys.SequenceEqual([1]));

        await using var other = app.NewScope();
        other.ServiceProvider.GetRequiredService<SignedIn>().SignIn("ada", hasSecondFactor: true);
        var documents = other.ServiceProvider.GetRequiredService<ILiveTable<Document, int>>();
        using var otherRows = documents.Where(d => d.Id > 0).AsObservableCache();
        await Eventually(() => otherRows.Keys.Order().SequenceEqual([1, 2]));

        await app.Documents.RefreshAsync();
        await documents.RefreshAsync();
        Assert.Equal([1], rows.Keys);
        Assert.Equal([1, 2], otherRows.Keys.Order());
    }

    [Fact]
    public async Task APublicTableIsReadOnceForEveryone()
    {
        await using var app = new App(todos: t => t.Public());
        Fill(app, 3);
        using var rows = app.Todos.Connect().AsObservableCache();
        await Eventually(() => rows.Count == 3);
        await using var other = app.NewScope();
        other.ServiceProvider.GetRequiredService<SignedIn>().SignIn("bob");
        using var otherRows = other.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>().Connect().AsObservableCache();
        await Eventually(() => otherRows.Count == 3);
        Assert.Single(app.Server.Requests);
    }

    /// <summary>Everyone shares the rows, so none may enter that only the writer may see.</summary>
    [Fact]
    public async Task APublicTableIsReadWithoutAToken_AndNeverShowsWhatOnlyTheWriterMaySee()
    {
        await using var app = new App(documents: t => t.Public());
        app.Server.Set("documents", Doc(1, "a's", "ada"), new JsonObject { ["id"] = 2, ["title"] = "all", ["owner"] = null });
        app.User.SignIn("ada");
        using var rows = app.Documents.Connect().AsObservableCache();
        await Eventually(() => rows.Keys.SequenceEqual([2]));
        await Saved(app.Documents.Insert(new Document(3, "secret", "ada")));
        await Eventually(() => rows.Keys.SequenceEqual([2]));
        Assert.All(app.Server.Requests.Where(r => r.IsRead), r => Assert.Null(r.User));
        Assert.Equal("ada", app.Server.Requests.Single(r => r.Method == "POST").User);
    }

    [Fact]
    public async Task OwnHandlersCanCallAFunction()
    {
        await using var app = new App(t => t.OnUpdate(async ctx =>
        {
            var saved = await ctx.Services.GetRequiredService<PostgrestRpc>().CallAsync(
                "rename", new RenameArguments(ctx.Key, ctx.Row.Title!), TestJson.Default.RenameArguments, TestJson.Default.TodoArray, cancellationToken: ctx.CancellationToken);
            ctx.WriteUpsert(Assert.Single(saved!));
        }));
        Fill(app, 1);
        app.User.SignIn("ada");
        app.Server.Intercept = r => r.Path == "rpc/rename" ? FakeSupabase.Rows([Row(1, r.Body!["title"] + "!", 1)]) : null;
        using var rows = app.Todos.Connect().AsObservableCache();
        await Eventually(() => rows.Count == 1);
        await Saved(app.Todos.Update(1, t => t with { Title = "x" }));
        Assert.Equal("x!", rows.Lookup(1).Value.Title);
        Assert.Equal("ada", app.Server.Requests.Single(r => r.Path == "rpc/rename").User);

        // Deletes still go to the table.
        await Saved(app.Todos.Delete(1));
        Assert.Empty(rows.Keys);
    }

    [Fact]
    public async Task MissingSettingsAreNamed()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLiveSet().AddTable<Todo, (int, int)>(t => (t.Id, t.ProjectId + 1), t => t.Postgrest("todos", TestJson.Default.Todo)));
        Assert.Contains("made of columns", error.Message);

        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Postgrest("todos", TestJson.Default.Todo));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();
        using var changes = table.Connect().Subscribe(_ => { }, _ => { });
        await Eventually(() => table.Error is not null);
        Assert.Contains("AddPostgrest", table.Error!.Message);
    }

    private static Task Saved(LiveTransaction transaction) => transaction.AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    private static void Fill(App app, int count) =>
        app.Server.Set("todos", [.. Enumerable.Range(1, count).Select(i => Row(i, "t" + i, 1))]);

    private static JsonObject Row(int id, string title, int project) =>
        new() { ["id"] = id, ["title"] = title, ["project_id"] = project, ["done"] = false, ["note"] = null, ["version"] = 1 };

    private static JsonObject Doc(int id, string title, string owner) => new() { ["id"] = id, ["title"] = title, ["owner"] = owner };

    private static async Task Eventually(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 1000, $"Timed out waiting for: {what}");
            await Task.Delay(5);
        }
    }

    private const string SecondFactor = ",\"aal\":\"aal2\"";

    /// <summary>The user of one scope, and the token of their session.</summary>
    private sealed class SignedIn : ILiveUser
    {
        private readonly BehaviorSubject<ClaimsPrincipal> _user = new(new ClaimsPrincipal(new ClaimsIdentity()));

        public IObservable<ClaimsPrincipal> User => _user;

        public string? Token { get; private set; }

        public void SignIn(string name, bool hasSecondFactor = false)
        {
            Token = Jwt.For(name, extra: hasSecondFactor ? SecondFactor : "");
            _user.OnNext(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, name)], "test")));
        }
    }

    private sealed class App : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly AsyncServiceScope _scope;

        public App(
            Action<LiveTableBuilder<Todo, int>>? todos = null, Action<PostgrestTableOptions<Todo>>? options = null, Action<LiveTableBuilder<Document, int>>? documents = null,
            Action<LiveTableBuilder<TodoTag, (int TodoId, Guid TagId)>>? tags = null, JsonTypeInfo<Todo>? json = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(Time);
            services.AddScoped<SignedIn>();
            services.AddScoped<ILiveUser>(sp => sp.GetRequiredService<SignedIn>());
            services.AddHttpClient(PostgrestLiveSetExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Server);
            services.AddLiveSet()
                .AddPostgrest(o =>
                {
                    o.Url = new Uri("https://test.example/rest/v1");
                    o.AccessToken = (sp, _) => ValueTask.FromResult(sp.GetRequiredService<SignedIn>().Token);
                })
                .AddTable<Todo, int>(t => t.Id, t =>
                {
                    t.Postgrest("todos", json ?? TestJson.Default.Todo, o =>
                    {
                        o.ReadOnlyColumns(x => x.Version);
                        options?.Invoke(o);
                    });
                    todos?.Invoke(t);
                })
                .AddTable<Document, int>(d => d.Id, t =>
                {
                    t.Postgrest("documents", TestJson.Default.Document);
                    documents?.Invoke(t);
                })
                .AddTable<TodoTag, (int TodoId, Guid TagId)>(t => (t.TodoId, t.TagId), t =>
                {
                    t.Postgrest("todo_tags", TestJson.Default.TodoTag, o => o.ReadOnlyColumns(x => x.Version));
                    tags?.Invoke(t);
                });
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            _scope = _provider.CreateAsyncScope();
        }

        public FakeSupabase Server { get; } = new();

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        public AsyncServiceScope NewScope() => _provider.CreateAsyncScope();

        public SignedIn User => _scope.ServiceProvider.GetRequiredService<SignedIn>();

        public ILiveTable<Todo, int> Todos => _scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

        public ILiveTable<TodoTag, (int TodoId, Guid TagId)> Tags =>
            _scope.ServiceProvider.GetRequiredService<ILiveTable<TodoTag, (int TodoId, Guid TagId)>>();

        public ILiveTable<Document, int> Documents => _scope.ServiceProvider.GetRequiredService<ILiveTable<Document, int>>();

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
