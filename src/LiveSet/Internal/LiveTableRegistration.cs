using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Security.Claims;
using DynamicData;
using DynamicData.Kernel;

namespace LiveSet;

/// <summary>One table registration: its options, its source factory (resolved once from the root provider) and the pool.</summary>
internal sealed class LiveTableRegistration<TRow, TKey> : IDisposable
    where TRow : notnull
    where TKey : notnull
{
    public LiveTableRegistration(LiveTableOptions<TRow, TKey> options, ILiveSourceFactory<TRow, TKey> factory, LiveCollectionPool pool)
    {
        Options = options;
        Factory = factory;
        Pool = pool;
    }

    public LiveTableOptions<TRow, TKey> Options { get; }

    public ILiveSourceFactory<TRow, TKey> Factory { get; }

    public LiveCollectionPool Pool { get; }

    public PoolLease<TRow, TKey> Acquire(LiveSourceRef source, LiveSeed<TRow>? seed = null) => Pool.Acquire(this, source, seed);

    /// <summary>
    /// Disposes a factory LiveSet itself created (a local source, when its scope ends). Factories from app code may be
    /// shared DI services, so they are left to their owner.
    /// </summary>
    public void Dispose() => (Factory as LocalLiveSource<TRow, TKey>)?.Dispose();
}

/// <summary>Singleton read-only access to a fixed-source table's pooled collection (spec §4.2).</summary>
internal sealed class PooledLiveCollection<TRow, TKey> : ILiveCollection<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());
    private readonly LiveTableRegistration<TRow, TKey> _registration;

    public PooledLiveCollection(LiveTableRegistration<TRow, TKey> registration)
    {
        if (registration.Factory.IsUserDependent)
        {
            throw new InvalidOperationException(
                $"The LiveSet table for {typeof(TRow).Name} has a user-dependent source; resolve ILiveCollectionSource<{typeof(TRow).Name}, {typeof(TKey).Name}> instead.");
        }

        _registration = registration;
        SourceRef = registration.Factory.Resolve(Anonymous);
    }

    public LiveSourceRef SourceRef { get; }

    public bool IsSynced => Find()?.IsSynced ?? false;

    public IObservable<bool> IsSyncedChanged => Leased(c => c.IsSyncedChanged);

    public Exception? Error => Find()?.Error;

    public IObservable<Exception?> ErrorChanged => Leased(c => c.ErrorChanged);

    public int PendingCount => 0;

    public IObservable<int> PendingCountChanged { get; } = Observable.Return(0).Concat(Observable.Never<int>());

    public IObservable<IChangeSet<TRow, TKey>> Connect() => Leased(c => c.Connect());

    public Optional<TRow> Lookup(TKey key) => Find() is { } c ? c.Lookup(key) : Optional<TRow>.None;

    private LiveCollection<TRow, TKey>? Find() => _registration.Pool.Find(_registration, SourceRef);

    private IObservable<T> Leased<T>(Func<LiveCollection<TRow, TKey>, IObservable<T>> select) =>
        Observable.Create<T>(observer =>
        {
            var lease = _registration.Acquire(SourceRef);
            try
            {
                // Guarded like LiveTable.Held: a throwing subscriber must not throw back into the shared cache and
                // starve the subscribers after it (other tables included).
                return new CompositeDisposable(select(lease.Collection).Subscribe(GuardedSubscriber.Wrap(observer)), lease);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        });
}

/// <summary>A lease on a pooled collection (spec §4.2).</summary>
internal sealed class LiveCollectionLease<TRow, TKey> : ILiveCollectionLease<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly PoolLease<TRow, TKey> _lease;

    public LiveCollectionLease(PoolLease<TRow, TKey> lease) => _lease = lease;

    public LiveSourceRef Source => _lease.Collection.SourceRef;

    public bool IsSynced => _lease.Collection.IsSynced;

    public IObservable<bool> IsSyncedChanged => Checked(_lease.Collection.IsSyncedChanged);

    public Exception? Error => _lease.Collection.Error;

    public IObservable<Exception?> ErrorChanged => Checked(_lease.Collection.ErrorChanged);

    public int PendingCount => 0;

    public IObservable<int> PendingCountChanged { get; } = Observable.Return(0).Concat(Observable.Never<int>());

    public IObservable<IChangeSet<TRow, TKey>> Connect() => Checked(_lease.Collection.Connect());

    public Optional<TRow> Lookup(TKey key) => _lease.Collection.Lookup(key);

    public void Dispose() => _lease.Dispose();

    private IObservable<T> Checked<T>(IObservable<T> source) =>
        Observable.Defer(() =>
        {
            ObjectDisposedException.ThrowIf(_lease.IsDisposed, this);
            return Observable.Create<T>(observer => source.Subscribe(GuardedSubscriber.Wrap(observer)));
        });
}

/// <summary>Singleton access to a user-dependent table's collections (spec §4.2).</summary>
internal sealed class LiveCollectionSource<TRow, TKey> : ILiveCollectionSource<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly LiveTableRegistration<TRow, TKey> _registration;

    public LiveCollectionSource(LiveTableRegistration<TRow, TKey> registration)
    {
        if (!registration.Factory.IsUserDependent)
        {
            throw new InvalidOperationException(
                $"The LiveSet table for {typeof(TRow).Name} has a fixed source; resolve ILiveCollection<{typeof(TRow).Name}, {typeof(TKey).Name}> instead.");
        }

        _registration = registration;
    }

    public ILiveCollectionLease<TRow, TKey> Acquire(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return Acquire(_registration.Factory.Resolve(user));
    }

    public ILiveCollectionLease<TRow, TKey> Acquire(LiveSourceRef source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new LiveCollectionLease<TRow, TKey>(_registration.Acquire(source));
    }
}
