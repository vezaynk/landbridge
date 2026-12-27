using System.Diagnostics.CodeAnalysis;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Claims;
using System.Text.Json.Serialization;
using DynamicData;
using DynamicData.Kernel;
using Microsoft.AspNetCore.Components.Authorization;

namespace LiveSet.Blazor.Tests;

public sealed record Row(int Id, string Title, bool Done = false, string Note = "");

public sealed record SecretRow(int Id, string Secret);

public sealed record RowView(int Id, string Title);

[JsonSerializable(typeof(Row))]
[JsonSerializable(typeof(SecretRow))]
public sealed partial class TestJson : JsonSerializerContext;

/// <summary>Counts live subscriptions to an observable.</summary>
public sealed class SubscriptionCounter
{
    private int _count;

    private int _min = int.MaxValue;

    public int Count => Volatile.Read(ref _count);

    /// <summary>The lowest count seen since the last <see cref="ResetMin"/>.</summary>
    public int Min => Volatile.Read(ref _min);

    public void ResetMin() => Volatile.Write(ref _min, Count);

    public IObservable<T> Wrap<T>(IObservable<T> source) => Observable.Create<T>(observer =>
    {
        Interlocked.Increment(ref _count);
        var inner = source.Subscribe(observer);
        return Disposable.Create(() =>
        {
            inner.Dispose();
            var now = Interlocked.Decrement(ref _count);
            int min;
            while (now < (min = Volatile.Read(ref _min)) && Interlocked.CompareExchange(ref _min, now, min) != min)
            {
            }
        });
    });
}

/// <summary>A status whose values tests set directly. Streams replay and emit on change.</summary>
public sealed class FakeStatus : ILiveStatus, IDisposable
{
    private readonly BehaviorSubject<bool> _synced;
    private readonly BehaviorSubject<Exception?> _error = new(null);
    private readonly BehaviorSubject<int> _pending = new(0);

    public FakeStatus(bool synced = false) => _synced = new BehaviorSubject<bool>(synced);

    public SubscriptionCounter Subscriptions { get; } = new();

    public bool IsSynced => _synced.Value;

    public IObservable<bool> IsSyncedChanged => Subscriptions.Wrap(_synced.DistinctUntilChanged());

    public Exception? Error => _error.Value;

    public IObservable<Exception?> ErrorChanged => Subscriptions.Wrap(_error.DistinctUntilChanged());

    public int PendingCount => _pending.Value;

    public IObservable<int> PendingCountChanged => Subscriptions.Wrap(_pending.DistinctUntilChanged());

    public void SetSynced(bool value = true) => _synced.OnNext(value);

    public void SetError(Exception? error) => _error.OnNext(error);

    public void SetPending(int count) => _pending.OnNext(count);

    public void Dispose()
    {
        _synced.Dispose();
        _error.Dispose();
        _pending.Dispose();
    }
}

/// <summary>
/// A stand-in for the core's scoped table (built on a DynamicData <see cref="SourceCache{TObject, TKey}"/>): rows,
/// status and seeding behave per the frozen contract, mutations apply directly.
/// </summary>
public sealed class FakeLiveTable<TRow, TKey> : ILiveTable<TRow, TKey>, ILiveTableSeeding<TRow>, IDisposable
    where TRow : notnull
    where TKey : notnull
{
    private readonly SourceCache<TRow, TKey> _cache;
    private readonly FakeStatus _status = new();
    private readonly Func<TRow, TKey> _keySelector;
    private readonly List<string> _log = [];
    private bool _connected;

    public FakeLiveTable(Func<TRow, TKey> keySelector, string sourceKey = "default")
    {
        _keySelector = keySelector;
        _cache = new SourceCache<TRow, TKey>(keySelector);
        SourceKey = sourceKey;
    }

    public string? Name { get; init; }

    public string? SourceKey { get; set; }

    public SubscriptionCounter RowSubscriptions { get; } = new();

    /// <summary>Row and status subscriptions together.</summary>
    public int SubscriberCount => RowSubscriptions.Count + _status.Subscriptions.Count;

    /// <summary>"connect", "seed:accepted", "seed:rejected" in call order.</summary>
    public IReadOnlyList<string> Log
    {
        get
        {
            lock (_log)
            {
                return [.. _log];
            }
        }
    }

    public bool IsSynced => _status.IsSynced;

    public IObservable<bool> IsSyncedChanged => _status.IsSyncedChanged;

    public Exception? Error => _status.Error;

    public IObservable<Exception?> ErrorChanged => _status.ErrorChanged;

    public int PendingCount => _status.PendingCount;

    public IObservable<int> PendingCountChanged => _status.PendingCountChanged;

    public IObservable<IReadOnlySet<TKey>> PendingKeys => Observable.Return<IReadOnlySet<TKey>>(new HashSet<TKey>());

    public IObservable<IChangeSet<TRow, TKey>> Connect() => RowSubscriptions.Wrap(Observable.Defer(() =>
    {
        lock (_log)
        {
            if (!_connected)
            {
                _connected = true;
                _log.Add("connect");
            }
        }

        return _cache.Connect().DistinctRecords();
    }));

    public IObservable<IChangeSet<LiveItem<TRow>, TKey>> ConnectWithMetadata() =>
        Connect().Transform(r => new LiveItem<TRow>(r, false));

    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TRow row)
    {
        var found = _cache.Lookup(key);
        row = found.HasValue ? found.Value : default;
        return found.HasValue;
    }

    public LiveTransaction Insert(TRow row) => throw new NotSupportedException("Use Upsert in tests.");

    LiveTransaction ILiveTable<TRow, TKey>.Upsert(TRow row) => throw new NotSupportedException("Use Upsert in tests.");

    public LiveTransaction Update(TKey key, Func<TRow, TRow> change) => throw new NotSupportedException("Use Upsert in tests.");

    public LiveTransaction Delete(TKey key) => throw new NotSupportedException("Use Remove in tests.");

    public bool TryDelete(TKey key, [NotNullWhen(true)] out LiveTransaction? transaction) => throw new NotSupportedException("Use Remove in tests.");

    public void Upsert(params TRow[] rows) => _cache.AddOrUpdate(rows);

    public void Remove(params TKey[] keys) => _cache.RemoveKeys(keys);

    /// <summary>Applies several changes as one change set.</summary>
    public void Edit(Action<ISourceUpdater<TRow, TKey>> edit) => _cache.Edit(edit);

    /// <summary>Signals that <paramref name="rows"/> changed in place (a <c>Refresh</c>).</summary>
    public void Refresh(params TRow[] rows) => _cache.Refresh(rows);

    public void SetSynced(bool value = true) => _status.SetSynced(value);

    public void SetError(Exception? error) => _status.SetError(error);

    public void SetPending(int count) => _status.SetPending(count);

    public LiveSeed<TRow>? CreateSeed() => IsSynced
        ? new LiveSeed<TRow>(SourceKey!, "token-1", [.. _cache.KeyValues.Select(p => new LiveSeedRow<TRow>(p.Key.ToString()!, p.Value))])
        : null;

    public bool TrySeed(LiveSeed<TRow> seed)
    {
        lock (_log)
        {
            var accepted = !_connected && seed.SourceKey == SourceKey;
            _log.Add(accepted ? "seed:accepted" : "seed:rejected");
            if (!accepted)
            {
                return false;
            }
        }

        _cache.AddOrUpdate(seed.Rows.Select(r => r.Row));
        return true;
    }

    public void Dispose()
    {
        _cache.Dispose();
        _status.Dispose();
    }
}

/// <summary>An auth state provider tests drive by hand.</summary>
public sealed class ManualAuthStateProvider : AuthenticationStateProvider
{
    private Task<AuthenticationState> _current;

    public ManualAuthStateProvider(Task<AuthenticationState>? initial = null) =>
        _current = initial ?? Task.FromResult(State(null));

    public int GetCalls { get; private set; }

    public static AuthenticationState State(string? name) => new(name is null
        ? new ClaimsPrincipal(new ClaimsIdentity())
        : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "test")));

    public override Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        GetCalls++;
        return _current;
    }

    public void Change(Task<AuthenticationState> state)
    {
        _current = state;
        NotifyAuthenticationStateChanged(state);
    }

    public void SignIn(string? name) => Change(Task.FromResult(State(name)));
}
