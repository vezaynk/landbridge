using System.Text.Json.Nodes;
using static LiveSet.Supabase.Tests.SupabaseApp;

namespace LiveSet.Supabase.Tests;

/// <summary>A snapshot and a stream without a common position: nothing is lost between them and nothing old wins.</summary>
public sealed class OrderingTests
{
    [Fact]
    public async Task ReadsOnlyAfterTheServerConfirmsTheSubscription()
    {
        await using var app = WithTodos();
        app.Server.ConfirmsJoins = false;
        app.Server.Set("todos", Row(1, "one"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Server.OpenSockets.Count == 1 && app.Server.Socket.Joins.Count == 1);
        await Settle();
        Assert.Empty(app.Server.Requests);
        Assert.False(app.Todos.IsSynced);

        app.Server.Socket.Confirm("todos");
        await Eventually(() => app.Todos.IsSynced);
        Assert.Equal("one", screen[1]!.Title);
    }

    [Fact]
    public async Task ChangesDuringTheSnapshotSurviveIt()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"), Row(2, "two"), Row(3, "three"));
        var snapshot = app.Server.Hold(r => r.IsRead);
        using var screen = new Screen<Todo>(app.Todos.Connect());

        // The database has answered with the old rows, but the answer is still on its way.
        await snapshot.Run();
        app.Server.Update("todos", 1, r => r["title"] = "changed");
        app.Server.Delete("todos", 2);
        app.Server.Insert("todos", Row(4, "four"));
        await snapshot.Release();

        await Eventually(() => app.Todos.IsSynced && screen.Keys is [1, 3, 4] && screen[1]!.Title == "changed");
        Assert.Equal("changed", screen.History(1)[^1]!.Title);
    }

    [Fact]
    public async Task ALateEventNeverPutsAnOlderRowBack()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "v1"));
        app.Server.HoldEvents = true;
        app.Server.Update("todos", 1, _ => { });
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);

        // Two commits whose events are late. The re-read for the first already sees the second.
        app.Server.Update("todos", 1, r => r["title"] = "v2");
        app.Server.Update("todos", 1, r => r["title"] = "v3");
        app.Server.SendEvents(2);
        await Eventually(() => screen[1]!.Title == "v3");
        app.Server.SendEvents();
        await Settle();
        Assert.Equal(["v1", "v3"], screen.History(1).Select(r => r!.Title));
    }

    [Fact]
    public async Task AReadFromBeforeAnEventDoesNotUndoIt()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "a"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);

        // a -> b -> a. The read for "b" sees b, but by the time it arrives the row is known to be a again.
        var read = app.Server.Hold(r => r.ReadsKeys);
        app.Server.Update("todos", 1, r => r["title"] = "b");
        await read.Run();
        app.Server.Update("todos", 1, r => r["title"] = "a");
        await Settle();
        await read.Release();
        await Eventually(() => app.Server.Requests.Count(r => r.ReadsKeys) >= 2);
        await Settle();
        Assert.Equal("a", screen[1]!.Title);
    }

    [Fact]
    public async Task ADeleteThatNamesOnlyTheKeyRemovesTheRow()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"), Row(2, "two"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        app.Server.Delete("todos", 1);
        await Eventually(() => screen.Keys is [2]);
    }

    [Fact]
    public async Task ALateDeleteDoesNotRemoveARowThatWasInsertedAgain()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "first"));
        app.Server.HoldEvents = true;
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        app.Server.Delete("todos", 1);
        app.Server.Insert("todos", Row(1, "second"));
        app.Server.SendEvents(1);
        await Eventually(() => screen[1]?.Title == "second");
        app.Server.SendEvents();
        await Settle();
        Assert.Equal(["first", "second"], screen.History(1).Select(r => r?.Title));
    }

    [Fact]
    public async Task AChangedKeyMovesTheRow()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        app.Server.Update("todos", 1, r => r["id"] = 7);
        await Eventually(() => screen.Keys is [7]);
    }

    [Fact]
    public async Task ADroppedConnectionIsFollowedByANewSnapshot()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"), Row(2, "two"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);

        app.Server.Socket.Drop();
        app.Server.Update("todos", 1, r => r["title"] = "missed");
        app.Server.Delete("todos", 2);
        app.Server.Insert("todos", Row(3, "three"));
        await app.AdvanceUntil(() => screen.Keys is [1, 3] && screen[1]!.Title == "missed");
        Assert.Equal(2, app.Server.Connections);

        // The rows stayed on screen meanwhile.
        Assert.All(screen.History(1), Assert.NotNull);
        Assert.Contains("connection was lost", (await app.Log.NextAsync()).Message);
    }

    [Fact]
    public async Task ReconnectsBackOffAndAreLoggedOnce()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        app.Server.RefusesConnections = true;
        app.Server.Socket.Drop();
        await app.AdvanceUntil(() => app.Server.Connections == 5);
        Assert.Contains("connection was lost", (await app.Log.NextAsync()).Message);
        await app.Log.AssertNoMoreAsync();

        app.Server.Update("todos", 1, r => r["title"] = "missed");
        app.Server.RefusesConnections = false;
        await app.AdvanceUntil(() => screen[1]!.Title == "missed");
    }

    [Theory]
    [InlineData("phx_error")]
    [InlineData("phx_close")]
    public async Task AClosedChannelIsJoinedAndReadAgain(string name)
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        var socket = app.Server.Socket;
        var topic = socket.Joins.Keys.Single();
        app.Server.Update("todos", 1, r => r["title"] = "missed", isReported: false);
        socket.Push(topic, name, new JsonObject());
        await app.AdvanceUntil(() => screen[1]!.Title == "missed");
        Assert.Equal(1, app.Server.Connections);
        Assert.NotEqual(topic, socket.Joins.Keys.Single());
    }

    [Fact]
    public async Task AServerThatSubscribedAnewMayHaveMissedChanges()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        app.Server.Update("todos", 1, r => r["title"] = "missed", isReported: false);
        app.Server.Socket.Confirm("todos");
        await Eventually(() => screen[1]!.Title == "missed");
    }

    [Fact]
    public async Task ASilentServerIsLeftForANewConnection()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        app.Time.Advance(RealtimeConnection.HeartbeatInterval);
        await Eventually(() => app.Server.Socket.Received.Any(m => m.Event == "heartbeat"));
        await Settle();
        app.Time.Advance(RealtimeConnection.HeartbeatInterval);
        await Eventually(() => app.Server.Socket.Received.Count(m => m.Event == "heartbeat") == 2);
        Assert.Equal(1, app.Server.Connections);

        app.Server.AnswersHeartbeats = false;
        await app.AdvanceUntil(() => app.Server.Connections == 2);
    }

    [Fact]
    public async Task AnEventThatDoesNotCarryTheRowIsReadInstead()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"), Row(2, "two"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);

        // A record over 1 MB arrives cut down to its small columns.
        app.Server.Update("todos", 1, r => r["title"] = "large", isReported: false);
        app.Server.Send("todos", new JsonObject
        {
            ["type"] = "UPDATE",
            ["record"] = new JsonObject { ["id"] = 1 },
            ["old_record"] = new JsonObject { ["id"] = 1 },
            ["errors"] = new JsonArray("Error 413: Payload Too Large"),
        });
        await Eventually(() => screen[1]!.Title == "large");

        // Without a key there is no telling which row it was.
        app.Server.Delete("todos", 2, isReported: false);
        app.Server.Send("todos", new JsonObject { ["type"] = "DELETE", ["record"] = null, ["old_record"] = new JsonObject() });
        await Eventually(() => screen.Keys is [1]);
    }

    [Fact]
    public async Task ABurstOfEventsIsReadInBatches()
    {
        await using var app = WithTodos();
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        var first = app.Server.Hold(r => r.ReadsKeys);
        for (var i = 1; i <= 150; i++)
        {
            app.Server.Insert("todos", Row(i, "t" + i));
        }

        await first.Release();
        await Eventually(() => screen.Rows.Count == 150);

        // At least two, since one names at most 100 keys. How many more depends on how fast the events come in.
        Assert.InRange(app.Server.Requests.Count(r => r.ReadsKeys), 2, 30);
    }

    [Fact]
    public async Task ATableThatIsNotPublishedSaysSo()
    {
        await using var app = WithTodos();
        app.Server.Unpublished.Add("todos");
        using var changes = app.Todos.Connect().Subscribe(_ => { }, _ => { });
        await Eventually(() => app.Todos.Error is not null);
        var error = Assert.IsType<SupabaseException>(app.Todos.Error);
        Assert.Contains("alter publication supabase_realtime add table public.todos", error.Message);
        Assert.DoesNotContain(ApiKey, error.ToString());
    }

    [Fact]
    public async Task WithoutRealtimeTheRowsAreReadAfterAWhile_AndAgainOnceItIsThere()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        app.Server.RefusesConnections = true;
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Server.Connections > 0);
        await Settle();
        Assert.Empty(app.Server.Requests);
        app.Time.Advance(TimeSpan.FromSeconds(10));
        await Eventually(() => app.Todos.IsSynced);

        app.Server.Update("todos", 1, r => r["title"] = "changed");
        app.Server.RefusesConnections = false;
        await app.AdvanceUntil(() => screen[1]!.Title == "changed");
    }

    [Fact]
    public async Task AFailedReadIsRetried_AndAFinalErrorIsReported()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        app.Server.Intercept = _ => FakeSupabase.Error(System.Net.HttpStatusCode.ServiceUnavailable, "PGRST002", "Could not query the database for the schema cache. Retrying.");
        using (var screen = new Screen<Todo>(app.Todos.Connect()))
        {
            await Eventually(() => !app.Server.Requests.IsEmpty);
            await Settle();
            app.Server.Intercept = null;
            await app.AdvanceUntil(() => app.Todos.IsSynced);
            Assert.Null(app.Todos.Error);
        }

        await using var broken = WithTodos();
        broken.Server.Intercept = _ => FakeSupabase.Error(System.Net.HttpStatusCode.NotFound, "PGRST205", "Could not find the table 'public.todos' in the schema cache");
        using var changes = broken.Todos.Connect().Subscribe(_ => { }, _ => { });
        await Eventually(() => broken.Todos.Error is not null);
        Assert.Equal("PGRST205", Assert.IsType<SupabaseException>(broken.Todos.Error).Code);
    }

    [Fact]
    public async Task ResyncReadsWhatRealtimeDoesNotReport()
    {
        await using var app = WithTodos(options: o => o.ResyncInterval = TimeSpan.FromMinutes(5));
        app.Server.Set("todos", Row(1, "one"), Row(2, "two"));
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        app.Server.Delete("todos", 1, isReported: false);
        await app.Todos.ResyncAsync();
        Assert.Equal([2], screen.Keys);

        app.Server.Delete("todos", 2, isReported: false);
        await app.AdvanceUntil(() => screen.Keys is [], maxSeconds: 310);
        Assert.Equal(1, app.Server.Connections);
    }

    [Fact]
    public async Task TheLastSubscriberClosesTheSocketAfterAWhile()
    {
        await using var app = WithTodos();
        app.Server.Set("todos", Row(1, "one"));
        var first = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => app.Todos.IsSynced);
        first.Dispose();
        app.Scope.Dispose();
        await Eventually(() => app.Server.OpenSockets.Count == 0);
    }
}
