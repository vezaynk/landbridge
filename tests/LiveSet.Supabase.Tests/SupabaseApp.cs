using System.Reactive.Subjects;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DynamicData;
using LiveSet.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace LiveSet.Supabase.Tests;

internal sealed record Todo(int Id, string? Title, int ProjectId = 0, bool Done = false, string? Note = null, int Version = 1)
{
    public string Label => $"{Id}: {Title}";
}

internal sealed record Document(int Id, string Title, string Owner);

/// <summary>A join table: its key is two columns.</summary>
internal sealed record TodoTag(int TodoId, Guid TagId, string? Note = null, int Version = 1);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(Todo))]
[JsonSerializable(typeof(Document))]
[JsonSerializable(typeof(TodoTag))]
[JsonSerializable(typeof(FilterRow))]
[JsonSerializable(typeof(RenameArguments))]
[JsonSerializable(typeof(Todo[]))]
internal sealed partial class TestJson : JsonSerializerContext;

internal sealed record RenameArguments(int[] Ids, string Title);

/// <summary>The user LiveSet sees in a scope.</summary>
internal sealed class ScopeUser : ILiveUser
{
    private readonly BehaviorSubject<ClaimsPrincipal> _user = new(new ClaimsPrincipal(new ClaimsIdentity()));

    public IObservable<ClaimsPrincipal> User => _user;

    public string? Token { get; set; }

    public void SignIn(string name)
    {
        Token = Jwt.For(name);
        _user.OnNext(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, name)], "test")));
    }
}

/// <summary>An app with one Supabase project, and the clock and server in the test's hands.</summary>
internal sealed class SupabaseApp : IAsyncDisposable
{
    public const string ApiKey = "sb_publishable_test-key";

    public SupabaseApp(Action<LiveSetBuilder> tables, Action<SupabaseOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning).AddProvider(Log));
        services.AddSingleton<TimeProvider>(Time);
        services.AddScoped<ScopeUser>();
        services.AddScoped<ILiveUser>(sp => sp.GetRequiredService<ScopeUser>());
        var live = services.AddLiveSet().AddSupabase(o =>
        {
            o.Url = new Uri("https://test.supabase.co");
            o.ApiKey = ApiKey;
            o.AccessToken = (sp, _) => ValueTask.FromResult(sp.GetRequiredService<ScopeUser>().Token);
            o.ConnectWebSocket = Server.ConnectAsync;
            o.Jitter = () => 1;
            configure?.Invoke(o);
        });
        services.AddHttpClient(SupabaseLiveSetExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Server);
        tables(live);
        Provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Scope = Provider.CreateScope();
    }

    public FakeSupabase Server { get; } = new();

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public LogCapture Log { get; } = new();

    public ServiceProvider Provider { get; }

    public IServiceScope Scope { get; }

    public ScopeUser User => Scope.ServiceProvider.GetRequiredService<ScopeUser>();

    public ILiveTable<Todo, int> Todos => Scope.ServiceProvider.GetRequiredService<ILiveTable<Todo, int>>();

    public ILiveTable<Document, int> Documents => Scope.ServiceProvider.GetRequiredService<ILiveTable<Document, int>>();

    /// <summary>An app with a <c>todos</c> table.</summary>
    public static SupabaseApp WithTodos(
        Action<LiveTableBuilder<Todo, int>>? table = null, Action<SupabaseTableOptions<Todo>>? options = null, Action<SupabaseOptions>? configure = null) =>
        new(
            live => live.AddTable<Todo, int>(t => t.Id, t =>
            {
                t.Supabase("todos", TestJson.Default.Todo, o =>
                {
                    o.ReadOnlyColumns(x => x.Version);
                    options?.Invoke(o);
                });
                table?.Invoke(t);
            }),
            configure);

    public static JsonObject Row(int id, string? title, int project = 0, bool done = false, string? note = null, int version = 1) => new()
    {
        ["id"] = id,
        ["title"] = title,
        ["project_id"] = project,
        ["done"] = done,
        ["note"] = note,
        ["version"] = version,
    };

    public static JsonObject Doc(int id, string title, string owner) => new() { ["id"] = id, ["title"] = title, ["owner"] = owner };

    /// <summary>Moves the clock in steps until <paramref name="condition"/> holds, for work that waits on timers behind background work.</summary>
    public async Task AdvanceUntil(Func<bool> condition, int maxSeconds = 120)
    {
        for (var i = 0; i < maxSeconds && !condition(); i++)
        {
            Time.Advance(TimeSpan.FromSeconds(1));
            await Settle();
        }

        await Eventually(condition);
    }

    public static async Task Eventually(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 2000, $"Timed out waiting for: {what}");
            await Task.Delay(5);
        }
    }

    /// <summary>Lets background work that is ready to run do so, to show that something does not happen.</summary>
    public static async Task Settle()
    {
        for (var i = 0; i < 5; i++)
        {
            await Task.Delay(2);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Scope.Dispose();
        await Provider.DisposeAsync();
    }
}

/// <summary>What a screen showed: every value of every key, in order.</summary>
internal sealed class Screen<TRow> : IDisposable
    where TRow : notnull
{
    private readonly Lock _gate = new();
    private readonly List<(int Key, TRow? Row)> _history = [];
    private readonly Dictionary<int, TRow> _rows = [];
    private readonly IDisposable _subscription;

    public Screen(IObservable<IChangeSet<TRow, int>> changes) => _subscription = changes.Subscribe(set =>
    {
        lock (_gate)
        {
            foreach (var change in set)
            {
                if (change.Reason == ChangeReason.Remove)
                {
                    _rows.Remove(change.Key);
                    _history.Add((change.Key, default));
                }
                else if (change.Reason is ChangeReason.Add or ChangeReason.Update)
                {
                    _rows[change.Key] = change.Current;
                    _history.Add((change.Key, change.Current));
                }
            }
        }
    });

    public IReadOnlyList<TRow> Rows
    {
        get
        {
            lock (_gate)
            {
                return [.. _rows.OrderBy(r => r.Key).Select(r => r.Value)];
            }
        }
    }

    public int[] Keys
    {
        get
        {
            lock (_gate)
            {
                return [.. _rows.Keys.Order()];
            }
        }
    }

    public TRow? this[int key]
    {
        get
        {
            lock (_gate)
            {
                return _rows.GetValueOrDefault(key);
            }
        }
    }

    /// <summary>Null stands for "not there".</summary>
    public TRow?[] History(int key)
    {
        lock (_gate)
        {
            return [.. _history.Where(h => h.Key == key).Select(h => h.Row)];
        }
    }

    public void Dispose() => _subscription.Dispose();
}
