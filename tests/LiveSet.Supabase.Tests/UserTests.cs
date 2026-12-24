using Microsoft.Extensions.DependencyInjection;
using static LiveSet.Supabase.Tests.SupabaseApp;

namespace LiveSet.Supabase.Tests;

/// <summary>Rows read as one user are never shown to another.</summary>
public sealed class UserTests
{
    private static SupabaseApp WithDocuments(Action<SupabaseTableOptions<Document>>? options = null, Action<LiveTableBuilder<Document, int>>? table = null)
    {
        var app = new SupabaseApp(live => live.AddTable<Document, int>(d => d.Id, t =>
        {
            t.Supabase("documents", TestJson.Default.Document, options);
            table?.Invoke(t);
        }));
        app.Server.Set("documents", Doc(1, "ada's", "ada"), Doc(2, "bob's", "bob"));
        return app;
    }

    [Fact]
    public async Task RequestsAndSubscriptionsCarryTheUsersToken()
    {
        await using var app = WithDocuments();
        app.User.SignIn("ada");
        using var screen = new Screen<Document>(app.Documents.Connect());
        await Eventually(() => app.Documents.IsSynced);
        Assert.Equal([1], screen.Keys);
        var request = Assert.Single(app.Server.Requests);
        Assert.Equal((ApiKey, "ada"), (request.ApiKey, request.User));
        Assert.Equal("ada", app.Server.Socket.Joins.Values.Single().User);
        Assert.Contains("apikey=", app.Server.Socket.Uri.Query);
        Assert.DoesNotContain(app.User.Token!, app.Server.Socket.Uri.Query);
    }

    [Theory]
    [InlineData(ApiKey, null)]
    [InlineData("legacy.anon.key", "legacy.anon.key")]
    public async Task WithoutAUser_OnlyALegacyKeyIsSentAsAToken(string apiKey, string? expected)
    {
        await using var app = SupabaseApp.WithTodos(configure: o => o.ApiKey = apiKey);
        string? sent = "none";
        app.Server.Intercept = request =>
        {
            sent = request.Bearer;
            return new HttpResponseMessage { Content = new StringContent("[]") };
        };
        using var screen = new Screen<Todo>(app.Todos.Connect());
        await Eventually(() => sent != "none");
        Assert.Equal(expected, sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AUserSwitchLeavesNothingBehind(bool liveSetKnowsTheUser)
    {
        await using var app = WithDocuments();
        Switch("ada");
        using var screen = new Screen<Document>(app.Documents.Connect());
        await Eventually(() => app.Documents.IsSynced);
        Assert.Equal([1], screen.Keys);

        // A read made as ada is still under way when bob signs in.
        var late = app.Server.Hold(r => r.User == "ada");
        var resync = app.Documents.RefreshAsync();
        await late.Run();
        var bobs = app.Server.Hold(r => r.User == "bob");
        Switch("bob");

        // Without a LiveSet user, the next heartbeat notices the new token.
        await app.AdvanceUntil(() => screen.Keys is []);
        await late.Release();
        await Settle();
        Assert.Empty(screen.Keys);
        await bobs.Release();
        await Eventually(() => screen.Keys is [2]);
        await app.AdvanceUntil(() => app.Server.OpenSockets.Count == 1 && app.Server.Socket.Joins.Values.SingleOrDefault()?.User == "bob");

        // Nothing of ada's comes back later.
        app.Server.Update("documents", 1, r => r["title"] = "changed");
        await Settle();
        Assert.Equal([2], screen.Keys);
        await Record.ExceptionAsync(() => resync);

        void Switch(string name)
        {
            if (liveSetKnowsTheUser)
            {
                app.User.SignIn(name);
            }
            else
            {
                app.User.Token = Jwt.For(name);
            }
        }
    }

    [Fact]
    public async Task AWriteOfThePreviousUserIsNotMadeAsTheNext()
    {
        await using var app = WithDocuments();
        app.User.Token = Jwt.For("ada");
        using var screen = new Screen<Document>(app.Documents.Connect());
        await Eventually(() => app.Documents.IsSynced);

        // The change is made on ada's screen; the token is already bob's.
        app.User.Token = Jwt.For("bob");
        var transaction = app.Documents.Update(1, d => d with { Title = "x" });
        await Assert.ThrowsAsync<LiveContextChangedException>(() => transaction.IsPersisted.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.All(app.Server.Requests, r => Assert.True(r.IsRead));
        await Eventually(() => screen.Keys is [2]);
    }

    [Fact]
    public async Task ARefreshedTokenIsPushedToTheChannel_WithoutStartingOver()
    {
        await using var app = WithDocuments();
        app.User.Token = Jwt.For("ada");
        using var screen = new Screen<Document>(app.Documents.Connect());
        await Eventually(() => app.Documents.IsSynced);
        var refreshed = app.User.Token = Jwt.For("ada", version: 2);
        app.Time.Advance(RealtimeConnection.HeartbeatInterval);
        await Eventually(() => app.Server.Socket.Received.Any(m => m.Event == "access_token"));
        Assert.Equal(refreshed, app.Server.Socket.Received.Single(m => m.Event == "access_token").Payload["access_token"]!.GetValue<string>());
        await Settle();
        Assert.Equal(1, app.Server.Connections);
        Assert.Single(screen.History(1));
    }

    [Fact]
    public async Task NewClaimsReadTheTableAgain()
    {
        await using var app = WithDocuments();
        app.User.Token = Jwt.For("ada");
        using var screen = new Screen<Document>(app.Documents.Connect());
        await Eventually(() => app.Documents.IsSynced);
        app.Server.Set("documents", Doc(3, "team", "ada"));
        app.User.Token = Jwt.For("ada", 2, ""","app_metadata":{"team":1}""");
        app.Time.Advance(RealtimeConnection.HeartbeatInterval);
        await Eventually(() => screen.Keys is [1, 3]);
        Assert.Single(screen.History(1));
    }

    [Fact]
    public async Task ScopesShareNothing_EvenForTheSameUser()
    {
        await using var app = WithDocuments();
        app.User.SignIn("ada");
        using var other = app.Provider.CreateScope();
        other.ServiceProvider.GetRequiredService<ScopeUser>().SignIn("ada");
        var otherTable = other.ServiceProvider.GetRequiredService<ILiveTable<Document, int>>();
        using var one = new Screen<Document>(app.Documents.Connect());
        using var two = new Screen<Document>(otherTable.Connect());
        await Eventually(() => app.Documents.IsSynced && otherTable.IsSynced);
        Assert.Equal((2, 2), (app.Server.OpenSockets.Count, app.Server.Requests.Count));
    }

    [Fact]
    public async Task APublicTableIsReadOnceForEveryone_AndOnlyWithTheApiKey()
    {
        await using var app = WithDocuments(table: t => t.Public());
        app.Server.Set("documents", new System.Text.Json.Nodes.JsonObject { ["id"] = 3, ["title"] = "public", ["owner"] = null });
        app.Server.Intercept = null;
        app.User.SignIn("ada");
        using var other = app.Provider.CreateScope();
        other.ServiceProvider.GetRequiredService<ScopeUser>().SignIn("bob");
        var otherTable = other.ServiceProvider.GetRequiredService<ILiveTable<Document, int>>();
        using var one = new Screen<Document>(app.Documents.Connect());
        using var two = new Screen<Document>(otherTable.Connect());
        await Eventually(() => app.Documents.IsSynced && otherTable.IsSynced);
        Assert.Equal([3], one.Keys);
        Assert.Equal([3], two.Keys);
        Assert.Null(Assert.Single(app.Server.Requests).User);
        Assert.Null(Assert.Single(app.Server.OpenSockets).Joins.Values.Single().User);

        // Ada may write a row that only she can read. The answer must not enter the shared rows.
        await app.Documents.Insert(new Document(4, "secret", "ada")).IsPersisted.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("ada", app.Server.Requests.Single(r => r.Method == "POST").User);
        await Settle();
        Assert.Equal([3], two.Keys);
        Assert.Empty(two.History(4));
        Assert.Equal([3], one.Keys);
    }

    [Fact]
    public async Task AnExpiredTokenIsAskedForAgain()
    {
        await using var app = WithDocuments();
        app.User.Token = Jwt.For("ada");
        app.Server.Intercept = r => FakeSupabase.Error(System.Net.HttpStatusCode.Unauthorized, "PGRST303", "JWT expired");
        using var screen = new Screen<Document>(app.Documents.Connect());
        await Eventually(() => !app.Server.Requests.IsEmpty);
        await Settle();
        app.Server.Intercept = null;
        app.User.Token = Jwt.For("ada", 2);
        await app.AdvanceUntil(() => screen.Keys is [1]);
        Assert.Null(app.Documents.Error);
        var log = await app.Log.NextAsync();
        Assert.DoesNotContain(app.User.Token, log.Message + log.Error);
    }

    [Fact]
    public async Task APrerenderedPageStartsWithItsRows_AndReadsThemAgain()
    {
        await using var app = WithDocuments(table: t => t.PrerenderSeed(TestJson.Default.Document));
        app.User.SignIn("ada");
        LiveSeed<Document>? seed;
        using (new Screen<Document>(app.Documents.Connect()))
        {
            await Eventually(() => app.Documents.IsSynced);
            seed = ((ILiveTableSeeding<Document>)app.Documents).CreateSeed();
        }

        Assert.NotNull(seed);
        Assert.DoesNotContain("ada", seed.SourceKey);
        app.Server.Update("documents", 1, r => r["title"] = "newer");
        using var page = app.Provider.CreateScope();
        page.ServiceProvider.GetRequiredService<ScopeUser>().SignIn("ada");
        var table = page.ServiceProvider.GetRequiredService<ILiveTable<Document, int>>();
        Assert.True(((ILiveTableSeeding<Document>)table).TrySeed(seed));
        var read = app.Server.Hold(r => r.IsRead);
        using var screen = new Screen<Document>(table.Connect());
        await read.Arrived;
        Assert.Equal("ada's", screen[1]!.Title);
        Assert.False(table.IsSynced);
        await read.Release();
        await Eventually(() => screen[1]?.Title == "newer");
        Assert.Equal(["ada's", "newer"], screen.History(1).Select(d => d?.Title));
    }
}
