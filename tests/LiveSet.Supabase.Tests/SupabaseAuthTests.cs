using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using DynamicData;
using LiveSet.Blazor;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Supabase.Gotrue;
using Supabase.Gotrue.Interfaces;
using static LiveSet.Supabase.Tests.SupabaseApp;
using SupabaseClient = Supabase.Client;

namespace LiveSet.Supabase.Tests;

/// <summary>The guide's example: sign-in with Supabase's own client.</summary>
public sealed class SupabaseAuthTests
{
    [Fact]
    public async Task SignInWithSupabasesClientIsFollowed()
    {
        var auth = new FakeAuth();
        var stored = new StoredSession();
        var server = new FakeSupabase();
        server.Set("documents", Doc(1, "ada"), Doc(2, "bob"));
        var url = new Uri("https://test.supabase.co");

        var services = new ServiceCollection();
        services.AddScoped(_ => new SupabaseClient(url.ToString().TrimEnd('/'), ApiKey, new global::Supabase.SupabaseOptions { HttpClient = new HttpClient(auth), SessionHandler = stored }));
        services.AddScoped<AuthenticationStateProvider, SupabaseAuthenticationState>();
        services.AddLiveSet()
            .AddBlazor()
            .AddSupabase(o =>
            {
                o.Url = url;
                o.ApiKey = ApiKey;
                o.AccessToken = (sp, ct) => ValueTask.FromResult(sp.GetRequiredService<SupabaseClient>().Auth.CurrentSession?.AccessToken);
                o.ConnectWebSocket = server.ConnectAsync;
            })
            .AddTable<Document, int>(d => d.Id, t => t.Supabase("documents", TestJson.Default.Document));
        services.AddHttpClient(SupabaseLiveSetExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => server);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using var scope = provider.CreateAsyncScope();
        await using var other = provider.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<SupabaseClient>();
        var documents = scope.ServiceProvider.GetRequiredService<ILiveTable<Document, int>>();
        using var rows = documents.Connect().AsObservableCache();
        await Eventually(() => documents.IsSynced);
        Assert.Empty(rows.Items);

        await client.Auth.SignIn("ada", "password");
        await Eventually(() => rows.Keys.SequenceEqual([1]));
        server.Insert("documents", Doc(3, "ada"));
        await Eventually(() => rows.Keys.Order().SequenceEqual([1, 3]));

        // A refreshed token is used from the next request on.
        await client.Auth.RefreshSession();
        Assert.Equal(2, auth.Tokens);
        await documents.Update(1, d => d with { Title = "mine" }).IsPersisted;
        Assert.Equal(client.Auth.CurrentSession!.AccessToken, server.Requests.Last(r => r.Method == "PATCH").Bearer);

        // Nobody else is signed in by this.
        var others = other.ServiceProvider.GetRequiredService<ILiveTable<Document, int>>();
        using var otherRows = others.Connect().AsObservableCache();
        await Eventually(() => others.IsSynced);
        Assert.Empty(otherRows.Items);

        // After a reload, the stored session is restored.
        await using (var reloaded = provider.CreateAsyncScope())
        {
            var again = reloaded.ServiceProvider.GetRequiredService<ILiveTable<Document, int>>();
            using var againRows = again.Connect().AsObservableCache();
            await Eventually(() => again.IsSynced);
            Assert.Empty(againRows.Items);
            await reloaded.ServiceProvider.GetRequiredService<SupabaseClient>().InitializeAsync();
            await Eventually(() => againRows.Keys.Order().SequenceEqual([1, 3]));
        }

        await client.Auth.SignOut();
        await Eventually(() => rows.Count == 0);
        await client.Auth.SignIn("bob", "password");
        await Eventually(() => rows.Keys.SequenceEqual([2]));
    }

    private static JsonObject Doc(int id, string owner) => new() { ["id"] = id, ["title"] = "t" + id, ["owner"] = owner };

    private sealed class StoredSession : IGotrueSessionPersistence<Session>
    {
        private Session? _session;

        public void SaveSession(Session session) => _session = session;

        public void DestroySession() => _session = null;

        public Session? LoadSession() => _session;
    }

    /// <summary>Supabase Auth, as far as signing in and out goes. The email is the user.</summary>
    private sealed class FakeAuth : HttpMessageHandler
    {
        public int Tokens { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth/v1/user": return Json(User(Jwt.User(request.Headers.Authorization!.Parameter)!));
                case "/auth/v1/logout": return new HttpResponseMessage(HttpStatusCode.NoContent);
                case "/auth/v1/token": break;
                default: throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
            }

            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            var user = (body["email"] ?? body["refresh_token"])!.GetValue<string>();
            return Json(new JsonObject
            {
                ["access_token"] = Jwt.For(user, ++Tokens), ["refresh_token"] = user, ["token_type"] = "bearer", ["expires_in"] = 3600,
                ["user"] = User(user),
            });
        }

        // Bob's email isn't confirmed: Supabase's client then has a session but doesn't announce the sign-in.
        private static JsonObject User(string user) =>
            new() { ["id"] = user, ["email"] = user, ["email_confirmed_at"] = user == "ada" ? "2026-01-01T00:00:00Z" : null };

        private static HttpResponseMessage Json(JsonObject body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}

/// <summary>Tells Blazor, and so LiveSet, who is signed in.</summary>
internal sealed class SupabaseAuthenticationState : AuthenticationStateProvider, IDisposable
{
    private readonly SupabaseClient _supabase;
    private string? _userId;

    public SupabaseAuthenticationState(SupabaseClient supabase)
    {
        _supabase = supabase;
        _userId = supabase.Auth.CurrentUser?.Id;
        _supabase.Auth.AddStateChangedListener(OnChanged);
    }

    public override Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        var identity = _supabase.Auth.CurrentUser?.Id is { } id
            ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "Supabase")
            : new ClaimsIdentity();
        return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identity)));
    }

    public void Dispose() => _supabase.Auth.RemoveStateChangedListener(OnChanged);

    private void OnChanged(IGotrueClient<User, Session> sender, global::Supabase.Gotrue.Constants.AuthState state)
    {
        // Also raised when a token is refreshed, which changes nothing here.
        if (sender.CurrentUser?.Id != _userId)
        {
            _userId = sender.CurrentUser?.Id;
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }
    }
}
