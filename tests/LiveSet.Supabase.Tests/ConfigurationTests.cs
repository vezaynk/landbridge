using System.Text.Json;
using LiveSet.Fetch;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Supabase.Tests;

public sealed class ConfigurationTests
{
    private static void Add(Action<LiveTableBuilder<Todo, int>> table) =>
        new ServiceCollection().AddLiveSet().AddTable<Todo, int>(t => t.Id, table);

    /// <summary>Fetch's Public() compiles on any table.</summary>
    [Fact]
    public void FetchsPublicNamesTheOptionToUse() =>
        Assert.Contains("o => o.Public()", Assert.Throws<InvalidOperationException>(
            () => Add(t => FetchLiveSetExtensions.Public(t.Supabase("todos", TestJson.Default.Todo)))).Message);

    [Fact]
    public void AMissingProjectIsNamed()
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Todo, int>(t => t.Id, t => t.Supabase("todos", TestJson.Default.Todo));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.Contains("AddSupabase", Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>()).Message);
    }

    [Fact]
    public void AKeyThatIsNoColumnIsRefused()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLiveSet().AddTable<Todo, (int, int)>(t => (t.Id, t.ProjectId + 1), t => t.Supabase("todos", TestJson.Default.Todo)));
        Assert.Contains("made of columns", error.Message);
    }

    [Fact]
    public void AColumnMappingThatJsonDoesNotKnowIsRefused()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Add(t => t.Supabase("todos", TestJson.Default.Todo).Column(x => x.Title, "heading")));
        Assert.Contains("JsonPropertyName(\"heading\")", error.Message);
        Add(t => t.Supabase("todos", TestJson.Default.Todo).Column(x => x.ProjectId, "project_id"));
    }

    [Fact]
    public void EndpointsFollowTheProject()
    {
        var options = new SupabaseOptions { Url = new Uri("https://abc.supabase.co"), ApiKey = "a+b" };
        Assert.Equal("https://abc.supabase.co/rest/v1/", options.ResolveRest().AbsoluteUri);
        Assert.Equal("wss://abc.supabase.co/realtime/v1/websocket?apikey=a%2Bb&vsn=1.0.0", options.ResolveRealtime().AbsoluteUri);
        options.RealtimeUrl = new Uri("http://localhost:4000/socket/websocket");
        Assert.StartsWith("ws://localhost:4000/socket/websocket?", options.ResolveRealtime().AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public void ATokenIsKnownByItsSubject()
    {
        var first = SupabaseToken.Create(Jwt.For("ada"));
        var refreshed = SupabaseToken.Create(Jwt.For("ada", 2));
        Assert.Equal((first.Subject, first.Claims), (refreshed.Subject, refreshed.Claims));
        Assert.NotEqual(first.Subject, SupabaseToken.Create(Jwt.For("bob")).Subject);
        Assert.NotEqual(first.Subject, SupabaseToken.Create(null).Subject);

        // Tokens that say nothing are each somebody else's.
        Assert.NotEqual(SupabaseToken.Create("opaque-1").Subject, SupabaseToken.Create("opaque-2").Subject);
        Assert.Equal("a.b.c", SupabaseToken.Create("a.b.c").Value);
    }
}
