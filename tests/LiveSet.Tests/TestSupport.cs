using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Claims;
using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LiveSet.Tests;

public sealed record Todo(int Id, string Title, bool Done = false, int ProjectId = 0, bool Secret = false, int Value = 0);

/// <summary>
/// A <see cref="Todo"/> without setters. What an update changed can't be put on another row, so LiveSet has to run the
/// update again for each new one.
/// </summary>
public sealed record FixedTodo(int Id, string Title, bool Done = false, int Value = 0)
{
    public int Id { get; } = Id;

    public string Title { get; } = Title;

    public bool Done { get; } = Done;

    public int Value { get; } = Value;

    public FixedTodo With(int? id = null, string? title = null, bool? done = null, int? value = null) =>
        new(id ?? Id, title ?? Title, done ?? Done, value ?? Value);
}

public sealed record Project(int Id, string Name);

/// <summary>
/// A scoped user tests drive by hand. Emits nothing until <see cref="Set"/> is called. Registered as
/// <see cref="ILiveUser"/> so <see cref="ILiveContext"/> still composes <c>WithContext</c> values; <see cref="Context"/>
/// is the user alone, for rigs that pass this straight to a table.
/// </summary>
public sealed class TestIdentity : ILiveUser, ILiveContext, IDisposable
{
    private readonly ReplaySubject<ClaimsPrincipal> _subject = new(1);

    public IObservable<ClaimsPrincipal> User => _subject;

    public IObservable<LiveContext> Context => User.Select(user => new LiveContext(user));

    public void Set(ClaimsPrincipal user) => _subject.OnNext(user);

    public static ClaimsPrincipal Principal(string name, bool admin = false)
    {
        List<Claim> claims = [new(ClaimTypes.Name, name)];
        if (admin)
        {
            claims.Add(new Claim("admin", "1"));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    public void Dispose() => _subject.Dispose();
}

/// <summary>DI host with an in-memory Todo table (and optionally a Project table).</summary>
internal sealed class Host : IDisposable
{
    private Host(ServiceProvider root, InMemoryLiveSource<Todo, int> todos, InMemoryLiveSource<Project, int> projects, FakeTimeProvider time)
    {
        Root = root;
        Todos = todos;
        Projects = projects;
        Time = time;
    }

    public ServiceProvider Root { get; }

    public InMemoryLiveSource<Todo, int> Todos { get; }

    public InMemoryLiveSource<Project, int> Projects { get; }

    public FakeTimeProvider Time { get; }

    public static Host Create(
        Action<LiveTableBuilder<Todo, int>>? configure = null,
        bool userDependent = false,
        bool manualIdentity = false,
        Action<IServiceCollection>? services = null,
        Func<LiveSourceRequest, string>? keyForRequest = null,
        Action<LiveSetBuilder>? contexts = null,
        Action<LiveTableBuilder<Project, int>>? configureProjects = null)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Func<LiveSourceRequest, string>? key = keyForRequest
            ?? (userDependent ? request => request.Context.User.Identity?.Name ?? "anonymous" : null);
        var todos = new InMemoryLiveSource<Todo, int>(t => t.Id, key, time);
        var projects = new InMemoryLiveSource<Project, int>(p => p.Id, null, time);
        var collection = new ServiceCollection();
        collection.AddSingleton<TimeProvider>(time);
        if (manualIdentity)
        {
            collection.AddScoped<TestIdentity>();
            collection.AddScoped<ILiveUser>(sp => sp.GetRequiredService<TestIdentity>());
        }

        services?.Invoke(collection);
        var set = collection.AddLiveSet()
            .AddTable<Todo, int>(t => t.Id, t =>
            {
                configure?.Invoke(t);
                if (t.Options.SourceFactory is null)
                {
                    t.InMemory(todos);
                }
            })
            .AddTable<Project, int>(p => p.Id, t =>
            {
                t.InMemory(projects);
                configureProjects?.Invoke(t);
            });
        contexts?.Invoke(set);
        var root = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        return new Host(root, todos, projects, time);
    }

    public Scope CreateScope() => new(Root.CreateScope());

    /// <summary>How many tables are subscribed to <paramref name="key"/>'s sync.</summary>
    public int RefCount(string key) => Todos[key].SubscriberCount;

    public void Dispose() => Root.Dispose();
}

internal sealed class Scope(IServiceScope scope) : IDisposable
{
    public IServiceProvider Services => scope.ServiceProvider;

    public ILiveTable<Todo, int> Todos => Services.GetRequiredService<ILiveTable<Todo, int>>();

    public ILiveTable<Project, int> Projects => Services.GetRequiredService<ILiveTable<Project, int>>();

    public TestIdentity Identity => Services.GetRequiredService<TestIdentity>();

    public void Dispose() => scope.Dispose();
}

/// <summary>Records change sets and materializes them, checking an invariant after each.</summary>
public sealed class Recorder<T, TKey> : IDisposable
    where T : notnull
    where TKey : notnull
{
    private readonly IDisposable _subscription;

    public Recorder(IObservable<IChangeSet<T, TKey>> source, Action<IReadOnlyDictionary<TKey, T>>? afterEach = null) =>
        _subscription = source.Subscribe(changes =>
        {
            ChangeSets.Add(changes);
            foreach (var change in changes)
            {
                if (change.Reason == ChangeReason.Remove)
                {
                    Items.Remove(change.Key);
                }
                else
                {
                    Items[change.Key] = change.Current;
                }
            }

            afterEach?.Invoke(Items);
        }, ex => Error = ex);

    public List<IChangeSet<T, TKey>> ChangeSets { get; } = [];

    public Dictionary<TKey, T> Items { get; } = [];

    public Exception? Error { get; private set; }

    public int Changes => ChangeSets.Sum(c => c.Count);

    public void Clear() => ChangeSets.Clear();

    public void Dispose() => _subscription.Dispose();
}

public static class AsyncAssert
{
    /// <summary>Awaits a task that is expected to complete soon (continuations run on the thread pool).</summary>
    public static async Task Within(Task task, int milliseconds = 5000)
    {
        var finished = await Task.WhenAny(task, Task.Delay(milliseconds)).ConfigureAwait(false);
        Assert.True(finished == task, "Timed out waiting for the task.");
        await task.ConfigureAwait(false);
    }

    /// <summary>Waits until <paramref name="task"/> finishes, whatever its outcome.</summary>
    public static async Task Settled(Task task, int milliseconds = 5000)
    {
        var finished = await Task.WhenAny(task, Task.Delay(milliseconds)).ConfigureAwait(false);
        Assert.True(finished == task, "Timed out waiting for the task.");
    }
}
