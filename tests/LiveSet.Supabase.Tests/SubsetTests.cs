using System.Net;
using DynamicData;
using static LiveSet.Supabase.Tests.SupabaseApp;

namespace LiveSet.Supabase.Tests;

/// <summary>Queries that load only what they show stay right although a filtered change feed would not.</summary>
public sealed class SubsetTests
{
    private static SupabaseApp OnDemand(Action<SupabaseTableOptions<Todo>>? options = null) => WithTodos(t => t.OnDemand(), options);

    [Fact]
    public async Task AQueryLoadsOnlyItsRows_AndFollowsThemInAndOut()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", Row(1, "a", 1), Row(2, "b", 1), Row(3, "c", 2));
        using var screen = new Screen<Todo>(app.Todos.Where(t => t.ProjectId == 1));
        await Eventually(() => screen.Keys is [1, 2]);
        Assert.Equal("""(project_id.eq."1")""", Assert.Single(app.Server.Requests).Filter);

        // In, out, away, new, and someone else's business.
        app.Server.Update("todos", 3, r => r["project_id"] = 1);
        await Eventually(() => screen.Keys is [1, 2, 3]);
        app.Server.Update("todos", 1, r => r["project_id"] = 2);
        await Eventually(() => screen.Keys is [2, 3]);
        app.Server.Delete("todos", 2);
        await Eventually(() => screen.Keys is [3]);
        app.Server.Insert("todos", Row(4, "d", 1));
        await Eventually(() => screen.Keys is [3, 4]);
        var requests = app.Server.Requests.Count;
        app.Server.Insert("todos", Row(5, "e", 2));
        app.Server.Update("todos", 5, r => r["title"] = "f");
        app.Server.Delete("todos", 5);
        await Settle();
        Assert.Equal(requests, app.Server.Requests.Count);
    }

    [Fact]
    public async Task ARowThatLeavesTheFilterWhileTheQueryLoadsIsNotShown()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", Row(1, "a", 1), Row(2, "b", 1));
        var load = app.Server.Hold(r => r.IsRead);
        using var screen = new Screen<Todo>(app.Todos.Where(t => t.ProjectId == 1));
        await load.Run();

        // The event names a row that no query matches any more, but the answer under way still has it.
        app.Server.Update("todos", 1, r => r["project_id"] = 2);
        app.Server.Insert("todos", Row(3, "c", 1));
        await Settle();
        await load.Release();
        await Eventually(() => screen.Keys is [2, 3]);
    }

    [Fact]
    public async Task ALongListOfKeysIsReadInParts_AndChangesInBetweenAreSeen()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", [.. Enumerable.Range(1, 1200).Select(i => Row(i, "t" + i, i))]);
        var first = app.Server.Hold(r => r.IsRead);
        int[] projects = [.. Enumerable.Range(1, 1000)];
        using var screen = new Screen<Todo>(app.Todos.Where(t => projects.Contains(t.ProjectId)));
        await first.Run();

        // The first part is answered already. One row moves out of the parts still to come and into it, one the other way.
        app.Server.Update("todos", 1000, r => r["project_id"] = 1);
        app.Server.Update("todos", 1, r => r["project_id"] = 1000);
        app.Server.Update("todos", 999, r => r["project_id"] = 1200);
        await Settle();
        await first.Release();
        await Eventually(() => screen.Rows.Count == 999);
        Assert.Equal(1000, screen.Rows.Single(t => t.Id == 1).ProjectId);
        Assert.Equal(1, screen.Rows.Single(t => t.Id == 1000).ProjectId);
        Assert.All(app.Server.Requests, r => Assert.True(r.Url.Length < 8000));
        Assert.True(app.Server.Requests.Count > 1);
    }

    [Fact]
    public async Task WithoutRealtimeAReadInPartsMissesNoRowThatMoves()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", [.. Enumerable.Range(1, 1000).Select(i => Row(i, "t" + i, i))]);
        app.Server.RefusesConnections = true;
        var first = app.Server.Hold(r => r.IsRead);
        int[] projects = [.. Enumerable.Range(1, 1000)];
        using var screen = new Screen<Todo>(app.Todos.Where(t => projects.Contains(t.ProjectId)));
        await Eventually(() => app.Server.Connections > 0);
        await Settle();
        app.Time.Advance(TimeSpan.FromSeconds(10));
        await first.Run();
        app.Server.Update("todos", 1000, r => r["project_id"] = 1);
        await first.Release();
        await Eventually(() => screen.Rows.Count == 1000);
    }

    [Fact]
    public async Task AReadInPartsMissesNoRowThatMovesAfterRealtimeDrops()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", [.. Enumerable.Range(1, 1000).Select(i => Row(i, "t" + i, i))]);
        var first = app.Server.Hold(r => r.IsRead);
        int[] projects = [.. Enumerable.Range(1, 1000)];
        using var screen = new Screen<Todo>(app.Todos.Where(t => projects.Contains(t.ProjectId)));
        await first.Run();
        app.Server.RefusesConnections = true;
        app.Server.Socket.Drop();
        app.Server.Update("todos", 1000, r => r["project_id"] = 1);
        await Settle();
        await first.Release();
        await Eventually(() => screen.Rows.Count == 1000);
    }

    [Fact]
    public async Task ALimitedQueryIsRefilledFromTheServer()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", Row(1, "a"), Row(2, "b"), Row(3, "c"), Row(4, "d"));
        using var screen = new Screen<Todo>(app.Todos.OrderBy(t => t.Id).Limit(2));
        await Eventually(() => screen.Keys is [1, 2]);
        var request = Assert.Single(app.Server.Requests);
        Assert.Equal(("id.asc.nullsfirst", "2"), (request.Query["order"], request.Query["limit"]));

        app.Server.Delete("todos", 1);
        await Eventually(() => screen.Keys is [2, 3]);
        app.Server.Insert("todos", Row(0, "z"));
        await Eventually(() => screen.Keys is [0, 2]);

        // A row that stays in the window by what is known here, but not by what the server knows.
        app.Server.Update("todos", 0, r => r["id"] = 9);
        await Eventually(() => screen.Keys is [2, 3]);
    }

    [Fact]
    public async Task APageAfterAnOffsetMovesWithRowsBeforeIt()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", Row(1, "a"), Row(2, "b"), Row(3, "c"), Row(4, "d"));
        using var screen = new Screen<Todo>(app.Todos.OrderBy(t => t.Id).Offset(1).Limit(2));
        await Eventually(() => screen.Keys is [2, 3]);
        app.Server.Delete("todos", 1);
        await Eventually(() => screen.Keys is [3, 4]);
    }

    [Fact]
    public async Task QueriesAreReadAgainAfterADrop()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", Row(1, "a", 1), Row(2, "b", 1), Row(3, "c", 2));
        using var screen = new Screen<Todo>(app.Todos.Where(t => t.ProjectId == 1));
        await Eventually(() => screen.Keys is [1, 2]);
        app.Server.Socket.Drop();
        app.Server.Delete("todos", 1);
        app.Server.Update("todos", 2, r => r["title"] = "missed");
        app.Server.Update("todos", 3, r => r["project_id"] = 1);
        await app.AdvanceUntil(() => screen.Keys is [2, 3] && screen[2]!.Title == "missed");
    }

    [Fact]
    public async Task AWriteShowsInTheQueriesItMatches()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", Row(1, "a", 1));
        using var one = new Screen<Todo>(app.Todos.Where(t => t.ProjectId == 1));
        using var two = new Screen<Todo>(app.Todos.Where(t => t.ProjectId == 2));
        await Eventually(() => one.Keys is [1]);
        await app.Todos.Update(1, t => t with { ProjectId = 2 }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(one.Keys);
        Assert.Equal([1], two.Keys);
        await app.Todos.Insert(new Todo(2, "b", 1)).IsPersisted.WaitAsync(TimeSpan.FromSeconds(10));
        await Settle();
        Assert.Equal([2], one.Keys);
        Assert.Equal(["b"], one.History(2).Select(r => r?.Title).Distinct());
    }

    [Fact]
    public async Task AFilterThatHasNoEquivalentLoadsMoreAndCutsThePageHere()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", Row(1, "a*b"), Row(2, "axb"), Row(3, "c"), Row(4, "za*b"));
        using var screen = new Screen<Todo>(app.Todos.Where(t => t.Title!.Contains("a*b")).OrderByDescending(t => t.Id).Limit(1));
        await Eventually(() => screen.Keys is [4]);
        var request = app.Server.Requests.First();
        Assert.Equal("""(title.like."%a_b%")""", request.Filter);
        Assert.Equal("1000", request.Query["limit"]);
    }

    [Fact]
    public async Task ARefusedQueryReportsItsError()
    {
        await using var app = OnDemand();
        app.Server.Intercept = _ => FakeSupabase.Error(HttpStatusCode.BadRequest, "42703", "column todos.project_id does not exist");
        var query = app.Todos.Where(t => t.ProjectId == 1);
        using var changes = query.Subscribe(_ => { }, _ => { });
        await Eventually(() => query.Sources.Single().Error is not null);
        Assert.Equal("42703", Assert.IsType<SupabaseException>(query.Sources.Single().Error).Code);
        Assert.Single(app.Server.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACappedResponseIsNotTheWholeTable(bool serverCounts)
    {
        await using var app = WithTodos(options: o => o.PageSize = 5);
        app.Server.MaxRows = 2;
        app.Server.CountsRows = serverCounts;
        for (var i = 1; i <= 7; i++)
        {
            app.Server.Set("todos", Row(i, "t" + i));
        }

        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], screen.Keys);
        Assert.Equal(serverCounts ? 4 : 5, app.Server.Requests.Count);
    }

    [Fact]
    public async Task ACappedPageOfAQueryIsCompleted()
    {
        await using var app = OnDemand();
        app.Server.MaxRows = 2;
        for (var i = 1; i <= 9; i++)
        {
            app.Server.Set("todos", Row(i, "t" + i, project: 1));
        }

        using var page = new Screen<Todo>(app.Todos.Where(t => t.ProjectId == 1).OrderByDescending(t => t.Id).Offset(1).Limit(5));
        await Eventually(() => page.Keys is [4, 5, 6, 7, 8]);
        using var past = new Screen<Todo>(app.Todos.OrderBy(t => t.Id).Offset(50).Limit(5));
        await Settle();
        Assert.Empty(past.Keys);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task ATotalEstimatedTooLow_DoesNotCutAResultShort(int offset)
    {
        await using var app = OnDemand();
        app.Server.MaxRows = 2;
        app.Server.EstimatedRows = 1;
        for (var i = 1; i <= 12; i++)
        {
            app.Server.Set("todos", Row(i, "t" + i, project: 1));
        }

        using var page = new Screen<Todo>(app.Todos.OrderBy(t => t.Id).Offset(offset).Limit(5));
        await Eventually(() => page.Keys.SequenceEqual(Enumerable.Range(offset + 1, 5)));
        using var all = new Screen<Todo>(app.Todos.Where(t => t.ProjectId == 1));
        await Eventually(() => all.Keys.Count() == 12);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARowThatMovesOutOfAPageWhileItLoads_IsReplaced(bool isReload)
    {
        await using var app = OnDemand();
        app.Server.Set("todos", Row(1, "a", 1), Row(2, "b", 2), Row(3, "c", 3), Row(4, "d", 20));
        HeldRequest? held = null;
        if (!isReload)
        {
            held = app.Server.Hold(r => r.Query.GetValueOrDefault("limit") == "2");
        }

        using var page = new Screen<Todo>(app.Todos.OrderBy(t => t.ProjectId).Limit(2));
        using var watch = new Screen<Todo>(app.Todos.Where(t => t.Id == 1));
        await Eventually(() => watch.Keys is [1]);
        if (isReload)
        {
            await Eventually(() => page.Keys is [1, 2]);
            held = app.Server.Hold(r => r.Query.GetValueOrDefault("limit") == "2");
            app.Server.Insert("todos", Row(5, "e", 15));
        }

        // The page is read as it is now, and arrives after the change to its first row is known.
        await held!.Arrived;
        await held.Run();
        app.Server.Update("todos", 1, r => r["project_id"] = 10);
        await Eventually(() => watch[1]?.ProjectId == 10);
        await held.Release();
        await Eventually(() => page.Keys is [2, 3]);
    }

    [Fact]
    public async Task APageThatHoldsEverythingTakesOneRequest()
    {
        await using var app = OnDemand();
        app.Server.Set("todos", Row(1, "a"), Row(2, "b"));
        using var page = new Screen<Todo>(app.Todos.OrderBy(t => t.Id).Limit(5));
        await Eventually(() => page.Keys is [1, 2]);
        Assert.Single(app.Server.Requests);
    }

    [Fact]
    public async Task RowsInsertedWhilePagingAreNeitherLostNorDoubled()
    {
        await using var app = WithTodos(options: o => o.PageSize = 2);
        app.Server.Set("todos", Row(10, "a"), Row(20, "b"), Row(30, "c"), Row(40, "d"));
        var second = app.Server.Hold(r => r.Filter is not null);
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await second.Arrived;
        app.Server.Insert("todos", Row(5, "early"));
        app.Server.Delete("todos", 10);
        app.Server.Insert("todos", Row(25, "late"));
        await second.Release();
        await Eventually(() => app.Todos.IsSynced && screen.Keys is [5, 20, 25, 30, 40]);
    }

    [Fact]
    public async Task ProgressiveShowsAQueryFirstAndThenEverything()
    {
        await using var app = WithTodos(t => t.Progressive());
        app.Server.Set("todos", Row(1, "a", 1), Row(2, "b", 2));
        var full = app.Server.Hold(r => r.Filter is null);
        using var screen = new Screen<Todo>(app.Todos.Where(t => t.ProjectId == 1));
        await Eventually(() => screen.Keys is [1]);
        app.Server.Insert("todos", Row(3, "c", 1));
        await Eventually(() => screen.Keys is [1, 3]);
        await full.Release();
        await Eventually(() => app.Todos.IsSynced);
        using var two = new Screen<Todo>(app.Todos.Where(t => t.ProjectId == 2));
        Assert.Equal([2], two.Keys);
        app.Server.Update("todos", 2, r => r["project_id"] = 1);
        await Eventually(() => screen.Keys is [1, 2, 3]);
    }
}
