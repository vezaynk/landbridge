using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicData;
using LiveSet.Postgrest;
using LiveSet.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace LiveSet.Supabase.Tests;

internal sealed record DockerTodo(int Id, string Title, int ProjectId, decimal Price, DateTimeOffset UpdatedAt, string? Owner = null, string[]? Tags = null);

internal sealed record DockerPlan(int Id, string Title, string Team);

internal sealed record DockerMember(int Id, string Team, string Name);

internal sealed record DockerTag(int TodoId, Guid TagId, string? Note = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(DockerTodo))]
[JsonSerializable(typeof(DockerTag))]
[JsonSerializable(typeof(DockerPlan))]
[JsonSerializable(typeof(DockerMember))]
internal sealed partial class DockerJson : JsonSerializerContext;

/// <summary>Supabase's own Postgres, PostgREST and Realtime images, for this run only.</summary>
public sealed class SupabaseContainers : IAsyncLifetime
{
    private const string Secret = "a-secret-for-this-test-with-at-least-32-characters";
    private const int MaxRows = 50;
    private readonly string _name = $"ls-supa-{Guid.NewGuid():N}"[..20];
    private int _postgres;
    private int _rest;
    private int _realtime;

    public static bool IsEnabled => Environment.GetEnvironmentVariable("SUPABASE_DOCKER_TESTS") == "1";

    internal string Connection => $"Host=127.0.0.1;Port={_postgres};Username=supabase_admin;Password=postgres;Database=postgres";

    internal Uri Rest => new($"http://127.0.0.1:{_rest}/");

    internal static string Token(string? user)
    {
        static string Encode(ReadOnlySpan<byte> bytes) => Base64Url.EncodeToString(bytes);
        var claims = user is null ? """{"role":"anon","exp":1999999999}""" : $$"""{"role":"authenticated","sub":"{{user}}","exp":1999999999}""";
        var body = Encode("""{"alg":"HS256","typ":"JWT"}"""u8) + "." + Encode(Encoding.UTF8.GetBytes(claims));
        return body + "." + Encode(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(body)));
    }

    internal async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();

        // A self-hosted Realtime finds the project by the first part of the host name.
        socket.Options.SetRequestHeader("Host", "realtime-dev.localhost");
        socket.Options.Proxy = null;
        await socket.ConnectAsync(uri, cancellationToken);
        return socket;
    }

    internal Uri RealtimeSocket => new($"ws://127.0.0.1:{_realtime}/socket/websocket");

    public async Task InitializeAsync()
    {
        if (!IsEnabled)
        {
            return;
        }

        (_postgres, _rest, _realtime) = (FreePort(), FreePort(), FreePort());
        await DockerAsync("network", "create", _name);
        await DockerAsync(
            "run", "-d", "--rm", "--name", _name + "-pg", "--network", _name, "-e", "POSTGRES_PASSWORD=postgres", "-p", $"127.0.0.1:{_postgres}:5432",
            "supabase/postgres:17.6.1.063", "postgres", "-c", "config_file=/etc/postgresql/postgresql.conf", "-c", "wal_level=logical");
        await RetryAsync(() => ExecuteAsync("select 1"));
        await ExecuteAsync("""
            create schema if not exists _realtime;
            alter role authenticator with login password 'postgres';
            create table public.todos (
                id int primary key, title text not null, project_id int not null default 0, price numeric(10,2) not null default 1.50,
                updated_at timestamptz not null default now(), owner text, tags text[]);
            create table public.documents (id int primary key, title text not null, owner text not null);
            alter table public.documents enable row level security;
            create policy own on public.documents for all to authenticated
                using (owner = (select current_setting('request.jwt.claims', true)::jsonb ->> 'sub')) with check (owner = (select current_setting('request.jwt.claims', true)::jsonb ->> 'sub'));
            create table public.members (id int primary key, team text not null, name text not null);
            alter table public.members enable row level security;
            create policy own on public.members for select to authenticated using (name = (select current_setting('request.jwt.claims', true)::jsonb ->> 'sub'));
            create table public.plans (id int primary key, title text not null, team text not null);
            alter table public.plans enable row level security;
            create policy team on public.plans for all to authenticated
                using (exists (select from public.members m where m.team = plans.team and m.name = (select current_setting('request.jwt.claims', true)::jsonb ->> 'sub')));
            create table public.todo_tags (todo_id int not null, tag_id uuid not null, note text, primary key (todo_id, tag_id));
            create table public.filters (
                id int primary key, name text, rank int, done boolean not null, at timestamptz not null, kind int not null, code uuid not null, price numeric not null);
            create function public.touch() returns trigger language plpgsql as $$ begin new.updated_at := clock_timestamp(); return new; end $$;
            create trigger touch before insert or update on public.todos for each row execute function public.touch();
            grant all on public.members, public.plans, public.todos, public.todo_tags, public.documents, public.filters to anon, authenticated;
            alter publication supabase_realtime add table public.members, public.plans, public.todos, public.todo_tags, public.documents;
            """);
        await DockerAsync(
            "run", "-d", "--rm", "--name", _name + "-rest", "--network", _name, "-p", $"127.0.0.1:{_rest}:3000",
            "-e", $"PGRST_DB_URI=postgres://authenticator:postgres@{_name}-pg:5432/postgres", "-e", "PGRST_DB_SCHEMAS=public", "-e", "PGRST_DB_ANON_ROLE=anon",
            "-e", "PGRST_JWT_SECRET=" + Secret, "-e", $"PGRST_DB_MAX_ROWS={MaxRows}", "postgrest/postgrest:v13.0.4");
        await DockerAsync(
            "run", "-d", "--name", _name + "-rt", "--network", _name, "-p", $"127.0.0.1:{_realtime}:4000",
            "-e", "PORT=4000", "-e", $"DB_HOST={_name}-pg", "-e", "DB_PORT=5432", "-e", "DB_USER=supabase_admin", "-e", "DB_PASSWORD=postgres", "-e", "DB_NAME=postgres",
            "-e", "DB_AFTER_CONNECT_QUERY=SET search_path TO _realtime", "-e", "DB_ENC_KEY=supabaserealtime", "-e", "API_JWT_SECRET=" + Secret,
            "-e", "METRICS_JWT_SECRET=" + Secret, "-e", "SECRET_KEY_BASE=" + new string('k', 64), "-e", "ERL_AFLAGS=-proto_dist inet_tcp", "-e", "DNS_NODES=''",
            "-e", "RLIMIT_NOFILE=10000", "-e", "APP_NAME=realtime", "-e", "SEED_SELF_HOST=true", "-e", "RUN_JANITOR=true", "supabase/realtime:v2.86.3");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        await RetryAsync(async () => (await http.GetAsync(new Uri(Rest, "todos?limit=1"))).EnsureSuccessStatusCode());
        await RetryAsync(async () => (await ConnectAsync(new Uri(RealtimeSocket + "?apikey=" + Token(null) + "&vsn=1.0.0"), CancellationToken.None)).Dispose());
    }

    public async Task DisposeAsync()
    {
        if (IsEnabled)
        {
            foreach (var container in (string[])["-rt", "-rest", "-pg"])
            {
                await DockerAsync("rm", "-f", _name + container);
            }

            await DockerAsync("network", "rm", _name);
        }
    }

    internal Task RestartRealtimeAsync() => DockerAsync("restart", "-t", "1", _name + "-rt");

    internal async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(Connection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task RetryAsync(Func<Task> action)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                await action();
                return;
            }
            catch (Exception ex) when (i < 120 && ex is not OutOfMemoryException)
            {
                await Task.Delay(500);
            }
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task DockerAsync(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("docker", arguments) { RedirectStandardError = true, RedirectStandardOutput = true })!;
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {arguments[0]} failed: {await error}");
        }
    }
}

/// <summary>The connector against the real servers. Set <c>SUPABASE_DOCKER_TESTS=1</c>.</summary>
public sealed class SupabaseDockerTests(SupabaseContainers containers) : IClassFixture<SupabaseContainers>
{
    private sealed class User
    {
        public string? Token { get; set; }
    }

    private sealed class App : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly AsyncServiceScope _scope;

        public App(SupabaseContainers containers, Action<LiveSetBuilder> tables, string? user = null)
        {
            Skip.IfNot(SupabaseContainers.IsEnabled, "Set SUPABASE_DOCKER_TESTS=1 to run against Supabase's Docker images.");
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning).AddProvider(Log));
            services.AddSingleton(new User { Token = user is null ? null : SupabaseContainers.Token(user) });
            tables(services.AddLiveSet().AddSupabase(o =>
            {
                o.RestUrl = containers.Rest;
                o.RealtimeUrl = containers.RealtimeSocket;
                o.ApiKey = SupabaseContainers.Token(null);
                o.ConnectWebSocket = containers.ConnectAsync;
                o.RealtimeGracePeriod = TimeSpan.FromSeconds(60);
                o.AccessToken = (sp, _) => ValueTask.FromResult(sp.GetRequiredService<User>().Token);
            }));
            services.AddHttpClient(SupabaseLiveSetExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseProxy = false })
                .AddHttpMessageHandler(() => new RequestLog(Requests));
            _provider = services.BuildServiceProvider();
            _scope = _provider.CreateAsyncScope();
        }

        public LogCapture Log { get; } = new();

        public ConcurrentQueue<string> Requests { get; } = [];

        public string? UserName
        {
            set => _provider.GetRequiredService<User>().Token = value is null ? null : SupabaseContainers.Token(value);
        }

        public ILiveTable<T, int> Table<T>()
            where T : notnull => _scope.ServiceProvider.GetRequiredService<ILiveTable<T, int>>();

        public ILiveTable<DockerTag, (int TodoId, Guid TagId)> Tags => _scope.ServiceProvider.GetRequiredService<ILiveTable<DockerTag, (int TodoId, Guid TagId)>>();

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class RequestLog(ConcurrentQueue<string> seen) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            seen.Enqueue(request.Method + " " + Uri.UnescapeDataString(request.RequestUri!.PathAndQuery));
            return base.SendAsync(request, cancellationToken);
        }
    }

    private App Todos(Action<LiveTableBuilder<DockerTodo, int>>? configure = null) =>
        new(containers, live => live.AddTable<DockerTodo, int>(t => t.Id, t =>
        {
            t.Supabase("todos", DockerJson.Default.DockerTodo, o => o.ReadOnlyColumns(x => x.UpdatedAt));
            configure?.Invoke(t);
        }));

    private static async Task Until(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(90), $"Timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }

    [SkippableFact]
    public async Task ReadsPastTheRowCap_AndFollowsChanges()
    {
        await using var app = Todos();
        await containers.ExecuteAsync("truncate todos; insert into todos (id, title) select i, 't' || i from generate_series(1, 130) i;");
        using var screen = new Screen<DockerTodo>(app.Table<DockerTodo>().Connect());
        await Until(() => app.Table<DockerTodo>().IsSynced);
        Assert.Equal(130, screen.Rows.Count);

        await containers.ExecuteAsync("insert into todos (id, title, tags) values (200, 'new', '{a,\"b c\"}'); update todos set title = 'x' where id = 1; delete from todos where id = 2;");
        await Until(() => screen[200] is not null && screen[1]!.Title == "x" && screen[2] is null);
        Assert.Equal(["a", "b c"], screen[200]!.Tags!);
    }

    [SkippableFact]
    public async Task AWriteShowsTheDatabasesRow_AndItsEchoCostsNoRead()
    {
        await using var app = Todos();
        await containers.ExecuteAsync("truncate todos;");
        var todos = app.Table<DockerTodo>();
        using var screen = new Screen<DockerTodo>(todos.Connect());
        await Until(() => todos.IsSynced);
        app.Requests.Clear();
        for (var i = 1; i <= 5; i++)
        {
            await todos.Insert(new DockerTodo(i, "one \"" + i, 7, 2.5m, default)).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotEqual(default, screen[i]!.UpdatedAt);
        }

        await EchoesPassed(98);
        for (var i = 1; i <= 5; i++)
        {
            await todos.Update(i, t => t with { Title = "two" }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.DoesNotContain(null, screen.History(i).Select(r => r?.Title));
        }

        await EchoesPassed(99);
        Assert.All(Enumerable.Range(1, 5), i => Assert.Equal("two", screen[i]!.Title));

        await todos.Delete(1).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
        await todos.Batch(b =>
        {
            b.Insert(new DockerTodo(11, "a", 1, 1, default));
            b.Insert(new DockerTodo(12, "b", 1, 1, default, Tags: ["x"]));
        }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
        await todos.Batch(b =>
        {
            b.Delete(11);
            b.Delete(12);
        }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal([2, 3, 4, 5, 98, 99], screen.Keys);
        var error = await Assert.ThrowsAsync<SupabaseException>(() => todos.Insert(new DockerTodo(100, null!, 1, 1, default)).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal("23502", error.Code);

        // Someone else's row after them is the only thing that was read: the events are in commit order.
        async Task EchoesPassed(int marker)
        {
            await containers.ExecuteAsync($"insert into todos (id, title) values ({marker}, 'marker');");
            await Until(() => screen[marker] is not null);
            var reads = app.Requests.Where(r => r.StartsWith("GET", StringComparison.Ordinal)).ToList();
            Assert.True(reads is [var read] && read.Contains($"\"{marker}\"", StringComparison.Ordinal), string.Join('\n', reads));
            app.Requests.Clear();
        }
    }

    [SkippableFact]
    public async Task ManyConcurrentWritersEndInTheDatabasesState()
    {
        await using var app = Todos();
        await containers.ExecuteAsync("truncate todos; insert into todos (id, title) select i, '0' from generate_series(1, 20) i;");
        var todos = app.Table<DockerTodo>();
        using var all = new Screen<DockerTodo>(todos.Connect());
        await using var other = Todos(t => t.OnDemand());
        using var some = new Screen<DockerTodo>(other.Table<DockerTodo>().Where(t => t.ProjectId == 1));
        await Until(() => todos.IsSynced);
        await Task.WhenAll(Enumerable.Range(1, 4).Select(async writer =>
        {
            var random = new Random(writer);
            for (var i = 0; i < 60; i++)
            {
                var id = random.Next(1, 21);
                await containers.ExecuteAsync(random.Next(6) switch
                {
                    0 => $"delete from todos where id = {id};",
                    1 or 2 => $"insert into todos (id, title, project_id) values ({id}, 'w{writer}-{i}', {random.Next(2)}) on conflict (id) do nothing;",
                    _ => $"update todos set title = 'w{writer}-{i}', project_id = {random.Next(2)} where id = {id};",
                });
                if (writer == 1 && todos.Lookup(id).HasValue)
                {
                    await Record.ExceptionAsync(() => todos.Update(id, t => t with { Title = "app-" + i }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20)));
                }
            }
        }));
        var expected = new List<(int, string, int)>();
        await using (var connection = new NpgsqlConnection(containers.Connection))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("select id, title, project_id from todos order by id", connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                expected.Add((reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2)));
            }
        }

        await Until(() => all.Rows.Select(t => (t.Id, t.Title, t.ProjectId)).SequenceEqual(expected));
        await Until(() => some.Rows.Select(t => (t.Id, t.Title, t.ProjectId)).SequenceEqual(expected.Where(e => e.Item3 == 1)));
    }

    [SkippableFact]
    public async Task RowLevelSecurityHolds_AndAUserSwitchLeavesNothing()
    {
        await using var app = new App(containers, live => live.AddTable<Document, int>(d => d.Id, t => t.Supabase("documents", TestJson.Default.Document)), "ada");
        await containers.ExecuteAsync("truncate documents; insert into documents values (1, 'a', 'ada'), (2, 'b', 'bob'), (3, 'c', 'ada');");
        var documents = app.Table<Document>();
        using var screen = new Screen<Document>(documents.Connect());
        await Until(() => documents.IsSynced);
        Assert.Equal([1, 3], screen.Keys);

        // The delete event names only the key, whoever's row it was.
        await containers.ExecuteAsync("delete from documents where id = 3; update documents set title = 'bb' where id = 2; insert into documents values (4, 'd', 'ada');");
        await Until(() => screen.Keys is [1, 4]);
        var refused = await Assert.ThrowsAsync<SupabaseException>(() => documents.Insert(new Document(9, "x", "bob")).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal("42501", refused.Code);

        app.UserName = "bob";
        await documents.RefreshAsync().ContinueWith(_ => { }, TaskScheduler.Default);
        await Until(() => screen.Keys is [2] && screen[2]!.Title == "bb");
        await containers.ExecuteAsync("insert into documents values (5, 'e', 'ada'), (6, 'f', 'bob');");
        await Until(() => screen.Keys is [2, 6]);
    }

    /// <summary>What a user may see depends on another table, which LiveSet knows nothing about.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APolicyOverAnotherTableHolds(bool isOnDemand)
    {
        await using var app = new App(containers, live => live
            .AddTable<DockerMember, int>(m => m.Id, t => t.Supabase("members", DockerJson.Default.DockerMember))
            .AddTable<DockerPlan, int>(p => p.Id, t =>
            {
                t.Supabase("plans", DockerJson.Default.DockerPlan);
                if (isOnDemand)
                {
                    t.OnDemand();
                }
            }), "ada");
        await containers.ExecuteAsync(
            "truncate plans, members; insert into members values (1, 'red', 'ada'), (2, 'blue', 'bob'); insert into plans values (1, 'r', 'red'), (2, 'b', 'blue');");
        var plans = app.Table<DockerPlan>();
        using var screen = plans.Where(p => p.Id > 0).AsObservableCache();
        await Until(() => screen.Keys.Order().SequenceEqual([1]));

        await containers.ExecuteAsync("insert into plans values (3, 'b', 'blue'), (4, 'r', 'red');");
        await Until(() => screen.Keys.Order().SequenceEqual([1, 4]));
        await Assert.ThrowsAsync<SupabaseException>(() => plans.Insert(new DockerPlan(9, "x", "blue")).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal([1, 4], screen.Keys.Order());

        // Joining or leaving a team changes no plan, so only a read shows it.
        await containers.ExecuteAsync("insert into members values (3, 'blue', 'ada');");
        await Task.Delay(1500);
        Assert.Equal([1, 4], screen.Keys.Order());
        await plans.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(20));
        await Until(() => screen.Keys.Order().SequenceEqual([1, 2, 3, 4]));

        // The guide's example: read again when the memberships change.
        using var memberships = app.Table<DockerMember>().Connect().Skip(1).Subscribe(changes => plans.RefreshAsync());
        await Until(() => app.Table<DockerMember>().IsSynced);
        await containers.ExecuteAsync("delete from members where id = 1;");
        await Until(() => screen.Keys.Order().SequenceEqual([2, 3]));
        await containers.ExecuteAsync("insert into members values (4, 'red', 'ada');");
        await Until(() => screen.Keys.Order().SequenceEqual([1, 2, 3, 4]));
    }

    [SkippableFact]
    public async Task ARestartOfRealtimeLosesNothing()
    {
        await using var app = Todos();
        await containers.ExecuteAsync("truncate todos; insert into todos (id, title) values (1, 'a'), (2, 'b');");
        var todos = app.Table<DockerTodo>();
        using var screen = new Screen<DockerTodo>(todos.Connect());
        await Until(() => todos.IsSynced);
        var restart = containers.RestartRealtimeAsync();
        await containers.ExecuteAsync("delete from todos where id = 1; update todos set title = 'missed' where id = 2;");
        await restart;
        await Until(() => screen.Keys is [2] && screen[2]!.Title == "missed");
        await containers.ExecuteAsync("insert into todos (id, title) values (3, 'live again');");
        await Until(() => screen.Keys is [2, 3]);
    }

    /// <summary><c>LiveSet.Postgrest</c> alone, against the same PostgREST.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AKeyOfTwoColumnsWorks(bool isOnDemand)
    {
        await using var app = new App(containers, live => live.AddTable<DockerTag, (int TodoId, Guid TagId)>(t => (t.TodoId, t.TagId), t =>
        {
            t.Supabase("todo_tags", DockerJson.Default.DockerTag);
            if (isOnDemand)
            {
                t.OnDemand();
            }
        }));
        await containers.ExecuteAsync(
            "truncate todo_tags; insert into todo_tags(todo_id, tag_id) select i / 40, ('00000000-0000-0000-0000-' || lpad((i % 40)::text, 12, '0'))::uuid from generate_series(0, 199) i");
        static Guid Tag(int i) => new($"00000000-0000-0000-0000-{i:D12}");
        using var rows = app.Tags.Where(t => t.TodoId >= 0).AsObservableCache();

        // More than the server returns at once.
        await Until(() => rows.Count == 200);
        await containers.ExecuteAsync($"""
            delete from todo_tags where todo_id = 1 and tag_id = '{Tag(2)}';
            update todo_tags set note = 'theirs' where todo_id = 2 and tag_id = '{Tag(2)}';
            insert into todo_tags values (7, '{Tag(2)}', 'new');
            """);
        await Until(() => !rows.Lookup((1, Tag(2))).HasValue && rows.Lookup((2, Tag(2))).Value.Note == "theirs" && rows.Lookup((7, Tag(2))).HasValue);

        await app.Tags.Update((3, Tag(5)), t => t with { Note = "ours" }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
        await app.Tags.Insert(new DockerTag(8, Tag(1))).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
        await app.Tags.Batch(b =>
        {
            b.Delete((0, Tag(0)));
            b.Delete((4, Tag(39)));
        }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(["new", "ours", "theirs"], rows.Items.Select(t => t.Note).Where(n => n is not null).Order());
        Assert.Equal(199, rows.Count);
    }

    [SkippableFact]
    public async Task ThePostgrestConnectorReadsAndSaves()
    {
        Skip.IfNot(SupabaseContainers.IsEnabled, "Set SUPABASE_DOCKER_TESTS=1 to run against Supabase's Docker images.");
        await containers.ExecuteAsync("truncate todos; insert into todos(id, title, project_id) select i, 't' || i, i % 2 from generate_series(1, 130) i");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient(PostgrestLiveSetExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler { UseProxy = false });
        services.AddLiveSet()
            .AddPostgrest(o =>
            {
                o.Url = containers.Rest;
                o.AccessToken = static (_, _) => ValueTask.FromResult<string?>(SupabaseContainers.Token("ada"));
            })
            .AddTable<DockerTodo, int>(t => t.Id, t => t
                .Postgrest("todos", DockerJson.Default.DockerTodo, o => o.ReadOnlyColumns(x => x.UpdatedAt))
                .OnDemand());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var todos = scope.ServiceProvider.GetRequiredService<ILiveTable<DockerTodo, int>>();
        using var odd = new Screen<DockerTodo>(todos.Where(t => t.ProjectId == 1));
        await Until(() => odd.Rows.Count == 65);

        // More keys than fit in one URL.
        int[] ids = [.. Enumerable.Range(100, 20_000)];
        using var listed = new Screen<DockerTodo>(todos.Where(t => ids.Contains(t.Id)));
        await Until(() => listed.Rows.Count == 31);

        await todos.Update(1, t => t with { Title = "ours" }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(odd.Rows.Single(t => t.Id == 1) is { Title: "ours" } updated && updated.UpdatedAt > DateTimeOffset.UnixEpoch);
        await todos.Batch(b =>
        {
            b.Insert(new DockerTodo(201, "a", 1, 1.25m, default));
            b.Insert(new DockerTodo(203, "b", 1, 1, default, Tags: ["x"]));
        }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(odd.Rows.Single(t => t.Id == 201).UpdatedAt > DateTimeOffset.UnixEpoch);
        await todos.Delete(3).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(66, odd.Rows.Count);

        var error = await Assert.ThrowsAsync<PostgrestException>(
            () => todos.Insert(new DockerTodo(5, "duplicate", 1, 1, default)).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal("23505", error.Code);
        Assert.Equal("t5", odd.Rows.Single(t => t.Id == 5).Title);

        // Deleted elsewhere: the update says so, and the row goes.
        await containers.ExecuteAsync("delete from todos where id = 7");
        await Assert.ThrowsAsync<PostgrestException>(() => todos.Update(7, t => t with { Title = "x" }).IsPersisted.WaitAsync(TimeSpan.FromSeconds(20)));
        await Until(() => odd.Rows.All(t => t.Id != 7));
    }

    [SkippableFact]
    public async Task PostgrestReadsFiltersAsIntended()
    {
        Skip.IfNot(SupabaseContainers.IsEnabled, "Set SUPABASE_DOCKER_TESTS=1 to run against Supabase's Docker images.");
        var random = new RandomFilters(7);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = containers.Rest };
        await containers.ExecuteAsync("truncate filters;");
        using (var insert = await http.PostAsync("filters", new StringContent(
            JsonSerializer.Serialize(random.Rows.ToArray(), DockerFilterJson.Default.FilterRowArray), Encoding.UTF8, "application/json")))
        {
            Assert.True(insert.IsSuccessStatusCode, await insert.Content.ReadAsStringAsync());
        }

        for (var i = 0; i < 1500; i++)
        {
            var node = random.Next();
            var filter = PostgrestFilter.Render(node, TestJson.Default.FilterRow);
            if (filter.Text is null)
            {
                continue;
            }

            using var response = await http.GetAsync($"filters?select=id&order=id&limit=50&and=({Uri.EscapeDataString(filter.Text)})");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, filter.Text + "\n" + body);
            var ids = Ids(body);
            while (ids.Count % 50 == 0 && ids.Count > 0)
            {
                var page = Ids(await http.GetStringAsync($"filters?select=id&order=id&limit=50&offset={ids.Count}&and=({Uri.EscapeDataString(filter.Text)})"));
                if (page.Count == 0)
                {
                    break;
                }

                ids.AddRange(page);
            }

            random.AssertCovers(node, filter, ids);
        }

        static List<int> Ids(string json)
        {
            using var document = JsonDocument.Parse(json);
            return [.. document.RootElement.EnumerateArray().Select(r => r.GetProperty("id").GetInt32())];
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(FilterRow[]))]
internal sealed partial class DockerFilterJson : JsonSerializerContext;
