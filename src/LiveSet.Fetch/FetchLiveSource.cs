using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using LiveSet;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Fetch;

internal sealed class FetchLiveSource<TRow, TKey> : ILiveSourceFactory<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    /// <summary>Key prefix for one partition's pull. The rest is <see cref="LiveContext.PartitionKey"/>.</summary>
    internal const string PartitionKeyPrefix = "fetch:";

    /// <summary>Key prefix for a scope that has no partition key: it gets a pull of its own.</summary>
    internal const string PrivateKeyPrefix = "fetch:private:";

    /// <summary>What a <see cref="LiveTableBuilder{TRow, TKey}.Public"/> pull sees: no user, no context values.</summary>
    private static readonly LiveContext PublicContext = new(new ClaimsPrincipal(new ClaimsIdentity()));

    private static readonly ConditionalWeakTable<LiveContext, string> PrivateKeys = new();

    private readonly IServiceProvider _services;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> _fetch;
    private readonly LiveFetchOptions _options;
    private readonly TimeProvider _time;
    private readonly FetchShareMode _mode;
    private readonly FetchPartitions _partitions;
    private readonly LiveSyncMode _syncMode;
    private readonly LiveColumnResolver<TRow> _columnResolver;

    public FetchLiveSource(
        IServiceProvider services,
        Func<TRow, TKey> keySelector,
        Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        TimeProvider time,
        FetchShareMode mode,
        FetchPartitions partitions,
        LiveSyncMode syncMode = LiveSyncMode.Eager,
        LiveColumnResolver<TRow>? columnResolver = null)
    {
        _partitions = partitions;
        _services = services;
        _keySelector = keySelector;
        _fetch = fetch;
        _options = options;
        _time = time;
        _mode = mode;
        _syncMode = syncMode;
        _columnResolver = columnResolver ?? LiveColumnResolver<TRow>.Default;
    }

    public bool IsRequestDependent => _mode != FetchShareMode.Public;

    public LiveSourceRef Resolve(LiveSourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_mode == FetchShareMode.Public)
        {
            return new LiveSourceRef(FetchLiveSetExtensions.DefaultKey, PublicContext);
        }

        // Scopes share a pull only when they are the same partition: the same user in the same context. A scope
        // whose partition can't be told (an authenticated user with no stable id) shares with nobody.
        var context = request.Context;
        var key = context.PartitionKey is { } partition
            ? PartitionKeyPrefix + partition
            : PrivateKeys.GetValue(context, _ => PrivateKeyPrefix + Guid.NewGuid().ToString("N"));

        return new LiveSourceRef(key, context);
    }

    // The shared pull polls as the latest principal accepted into its partition: a token refresh or a role change keeps
    // the key (and so the pull), but its next poll must carry the new credentials. Only an accepted resolve counts: one a
    // newer context overtook must not put an older principal (or another user's) back on the pull.
    public void OnAccepted(LiveSourceRef source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_mode != FetchShareMode.Public && source.State is LiveContext context)
        {
            _partitions.Offer(source.Key, context);
        }
    }

    public void OnLeasing(LiveSourceRef source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_mode != FetchShareMode.Public && source.State is LiveContext context)
        {
            _partitions.Touch(source.Key, context);
        }
    }

    public LiveSource<TRow, TKey> Create(LiveSourceRef source, LiveSeed<TRow>? seed)
    {
        ArgumentNullException.ThrowIfNull(source);
        // A shared pull outlives the circuit that started it: a sibling scope, disposed with the shared sync.
        AsyncServiceScope? owned = _mode == FetchShareMode.PerScope ? null : _services.GetService<IServiceScopeFactory>() is { } scopeFactory
            ? scopeFactory.CreateAsyncScope()
            : null;
        try
        {
            var provider = owned?.ServiceProvider ?? _services;
            Func<FetchRequest> request;
            Action? release = null;
            if (_mode == FetchShareMode.Public)
            {
                var fixedRequest = new FetchRequest(provider, PublicContext);
                request = () => fixedRequest;
            }
            else
            {
                var registration = _partitions.Open(source.Key, source.State as LiveContext ?? PublicContext);
                request = () => new FetchRequest(provider, registration.Context);
                release = () => _partitions.Close(source.Key, registration);
            }

            if (_syncMode == LiveSyncMode.OnDemand)
            {
                var onDemandSync = new FetchOnDemandSync<TRow, TKey>(request, owned, release, _keySelector, _fetch, _options, _time, _columnResolver);
                owned = null;
                return new LiveSource<TRow, TKey>(onDemandSync, fence: onDemandSync, createSeed: null, subsetLoader: onDemandSync);
            }

            if (_syncMode == LiveSyncMode.Progressive)
            {
                var progressiveSync = new FetchProgressiveSync<TRow, TKey>(request, owned, release, _keySelector, _fetch, _options, _time, seed, _columnResolver);
                owned = null;
                return new LiveSource<TRow, TKey>(progressiveSync, fence: progressiveSync, createSeed: progressiveSync.CreateSeed, subsetLoader: progressiveSync);
            }

            var sync = new FetchLiveSync<TRow, TKey>(request, owned, release, _keySelector, _fetch, _options, _time, seed);
            owned = null;
            return new LiveSource<TRow, TKey>(sync, fence: sync, createSeed: sync.CreateSeed);
        }
        finally
        {
            if (owned is { } leftover)
            {
                var dispose = leftover.DisposeAsync();
                if (!dispose.IsCompletedSuccessfully)
                {
                    _ = ObserveDisposeAsync(dispose);
                }
            }
        }
    }

    private static async Task ObserveDisposeAsync(ValueTask dispose)
    {
        try
        {
            await dispose.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>
/// The latest context resolved into each partition key of one Fetch table, across scopes. A shared pull reads it for
/// every poll, so it runs as the partition's current principal rather than the one that happened to start it.
/// </summary>
/// <remarks>
/// Each pull holds its own registration on its key's entry, so a create that loses the share (disposed at once) or a
/// previous pull still closing never unregisters the live one. Every resolve is stamped in order, and an entry keeps the
/// newest: a resolve that arrives before the pull opens (a token refresh while the create runs) still reaches it, and
/// opening never replaces a newer context with the one that started the create. An entry with no pull is dropped,
/// unless it holds a resolve no pull has seen yet (a create about to open one); such an entry is forgotten after
/// <see cref="Grace"/>.
/// </remarks>
internal sealed class FetchPartitions(TimeProvider time)
{
    /// <summary>How long a resolve that no pull has picked up is kept for a create about to open one.</summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    // This instance's stamp per context, on this instance's clock (each table's partitions keep their own: a context is
    // shared by every Fetch table in its scope, and another table's clock means nothing here).
    private readonly ConditionalWeakTable<LiveContext, StrongBox<long>> _stamps = new();

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _clock;

    /// <summary>Keys tracked (tests).</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Records a resolve of <paramref name="key"/> as <paramref name="context"/>: the newest resolve wins.</summary>
    public void Offer(string key, LiveContext context)
    {
        lock (_gate)
        {
            var stamp = ++_clock;
            _stamps.AddOrUpdate(context, new StrongBox<long>(stamp));
            Sweep();
            if (!_entries.TryGetValue(key, out var entry))
            {
                _entries[key] = entry = new Entry(context, stamp);
            }
            else
            {
                entry.Take(context, stamp);
            }

            if (entry.Pulls == 0)
            {
                entry.IdleSince = time.GetTimestamp();
            }
        }
    }

    /// <summary>Updates an open partition entry when a previously accepted scope leases its shared pull.</summary>
    public void Touch(string key, LiveContext context)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry) && _stamps.TryGetValue(context, out var box))
            {
                entry.Take(context, box.Value);
                entry.Seen = Math.Max(entry.Seen, entry.Stamp);
            }
        }
    }

    /// <summary>Registers a new pull of <paramref name="key"/>, started for <paramref name="context"/>.</summary>
    public Registration Open(string key, LiveContext context)
    {
        lock (_gate)
        {
            var stamp = _stamps.TryGetValue(context, out var box) ? box.Value : 0;
            if (!_entries.TryGetValue(key, out var entry))
            {
                _entries[key] = entry = new Entry(context, stamp);
            }
            else
            {
                entry.Take(context, stamp);
            }

            entry.Pulls++;
            entry.Seen = Math.Max(entry.Seen, entry.Stamp);
            return new Registration(entry);
        }
    }

    /// <summary>The pull ended. Its registration only: other pulls of the key keep theirs.</summary>
    public void Close(string key, Registration registration)
    {
        lock (_gate)
        {
            if (registration.Closed)
            {
                return;
            }

            registration.Closed = true;
            var entry = registration.Entry;
            if (--entry.Pulls > 0 || !_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
            {
                return;
            }

            entry.IdleSince = time.GetTimestamp();
            if (entry.Stamp <= entry.Seen)
            {
                _entries.Remove(key);
            }
        }
    }

    // Under the gate. Forgets entries with no pull whose last resolve is older than the grace period.
    private void Sweep()
    {
        List<string>? stale = null;
        foreach (var (key, entry) in _entries)
        {
            if (entry.Pulls == 0 && time.GetElapsedTime(entry.IdleSince) > Grace)
            {
                (stale ??= []).Add(key);
            }
        }

        if (stale is not null)
        {
            foreach (var key in stale)
            {
                _entries.Remove(key);
            }
        }
    }

    /// <summary>One pull's hold on its partition. <see cref="Context"/> is what its next poll runs as.</summary>
    public sealed class Registration
    {
        internal Registration(Entry entry) => Entry = entry;

        internal Entry Entry { get; }

        internal bool Closed { get; set; }

        public LiveContext Context => Entry.Context;
    }

    internal sealed class Entry(LiveContext context, long stamp)
    {
        private LiveContext _context = context;

        public LiveContext Context => Volatile.Read(ref _context);

        public long Stamp { get; private set; } = stamp;

        /// <summary>The newest resolve a pull of this key has opened with. A newer one may be waiting for a pull.</summary>
        public long Seen { get; set; }

        public int Pulls { get; set; }

        public long IdleSince { get; set; }

        public void Take(LiveContext context, long stamp)
        {
            if (stamp >= Stamp)
            {
                Stamp = stamp;
                Volatile.Write(ref _context, context);
            }
        }
    }
}

/// <summary>Who shares a pull.</summary>
internal enum FetchShareMode
{
    PerPartition,
    PerScope,
    Public,
}

internal interface IFetchWriteTarget<TRow, TKey> : ILiveWriteTarget<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    bool IsDirectWriteDeliveredOrSeen(long writeSeq);

    Func<TimeSpan, CancellationToken, Task>? ApplyDirectWrite(
        long writeSeq,
        IReadOnlyList<LiveWrite<TRow, TKey>> orderedChanges,
        Dictionary<TKey, (bool HasRow, TRow? Row)> changeMap,
        bool createRefreshWaiter = false);

    object? ILiveWriteTarget<TRow, TKey>.BeginHandler() => null;

    ILiveDirectWrite ILiveWriteTarget<TRow, TKey>.Prepare(IReadOnlyList<LiveWrite<TRow, TKey>> writes, object? origin, bool isAwaited) =>
        new FetchDirectWrite<TRow, TKey>(this, writes, isAwaited);
}

/// <summary>A write that counts as a pull that started when it was prepared, so pulls started before it can't undo it.</summary>
internal sealed class FetchDirectWrite<TRow, TKey>(IFetchWriteTarget<TRow, TKey> target, IReadOnlyList<LiveWrite<TRow, TKey>> writes, bool isAwaited) : ILiveDirectWrite
    where TRow : notnull
    where TKey : notnull
{
    private readonly long _sequence = LiveRefresh.NextStart();

    public bool IsDelivered => target.IsDirectWriteDeliveredOrSeen(_sequence);

    public Func<TimeSpan, CancellationToken, Task>? Deliver() =>
        target.ApplyDirectWrite(_sequence, writes, writes.ToDictionary(static w => w.Key, static w => (w.Exists, w.Row)), isAwaited);
}

internal sealed class FetchLiveSync<TRow, TKey>
    : ILiveSync<TRow, TKey>,
      ITxFence<LiveRefresh>,
      ITxFenceDeliveryProbe<LiveRefresh>,
      IFetchWriteTarget<TRow, TKey>,
      IObservable<SyncBatch<TRow, TKey>>
    where TRow : notnull
    where TKey : notnull
{
    private readonly record struct DirectWriteOverride(long WriteSeq, bool HasRow, TRow? Row);

    private readonly Lock _gate = new();
    private readonly Lock _delivery = new();
    private readonly AsyncServiceScope? _scope;
    private readonly Action? _release;
    private readonly Func<FetchRequest> _request;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> _fetch;
    private readonly LiveFetchOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<List<TRow>, List<TRow>>? _windowSnapshot;
    private readonly bool _isOffsetPage;
    private readonly int? _subsetLimit;
    private readonly Func<TRow, TRow, bool>? _didSortKeyWorsen;
    private readonly Func<TRow, TRow, bool>? _didSortKeyChange;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly List<IObserver<SyncBatch<TRow, TKey>>> _observers = [];
    private readonly List<(long MinStart, TaskCompletionSource Tcs)> _waiters = [];
    private readonly Dictionary<TKey, DirectWriteOverride> _directWrites = new(EqualityComparer<TKey>.Default);
    private readonly bool _seeded;

    private const string FetchResumeToken = "fetch";

    private abstract record SyncLifecycle
    {
        public bool IsDisposed => this is Disposing or Disposed;

        public bool IsTerminated => this is Faulted or Disposing or Disposed;

        public Exception? TerminalError => this is Faulted f ? f.Error : null;

        public sealed record NotStarted : SyncLifecycle;

        public sealed record Starting : SyncLifecycle;

        public sealed record Running(Task Loop) : SyncLifecycle;

        public sealed record Faulted(Exception Error, bool LoopExited = false) : SyncLifecycle;

        public sealed record Disposing(Task? Loop = null) : SyncLifecycle;

        public sealed record Disposed : SyncLifecycle;
    }

    private IReadOnlyList<TRow>? _syncedRows;
    private HashSet<TKey>? _knownOffsetPageKeys;
    private bool _lastServerPageFull;
    private long _lastCompleted;
    private long _deliveringStart;
    private long _reservedNextStart;
    private long _lastDirectWriteSeq;
    private long _deliveringDirectWriteSeq;
    private long _pendingMin;
    private TaskCompletionSource<bool>? _wake;

    // A pull is running whose result every current subscriber will get (success or failure). Guarded by _gate.
    private bool _fetching;
    private bool _refreshFailureLogged;
    private SyncLifecycle _lifecycle = new SyncLifecycle.NotStarted();

    public FetchLiveSync(
        Func<FetchRequest> request,
        AsyncServiceScope? scope,
        Action? release,
        Func<TRow, TKey> keySelector,
        Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        TimeProvider time,
        LiveSeed<TRow>? seed,
        Func<List<TRow>, List<TRow>>? windowSnapshot = null,
        bool isOffsetPage = false,
        int? subsetLimit = null,
        Func<TRow, TRow, bool>? didSortKeyWorsen = null,
        Func<TRow, TRow, bool>? didSortKeyChange = null)
    {
        _request = request;
        _scope = scope;
        _release = release;
        _keySelector = keySelector;
        _fetch = fetch;
        _options = options;
        _time = time;
        _windowSnapshot = windowSnapshot;
        _isOffsetPage = isOffsetPage;
        _subsetLimit = subsetLimit;
        _didSortKeyWorsen = didSortKeyWorsen;
        _didSortKeyChange = didSortKeyChange;
        // The seed's rows are the seeding scope's own prerender state, often supplied by the browser: the seeding table
        // starts from them (its lease reports them synced), and this sync, which other scopes may share, publishes only rows
        // it fetched. A seed whose ResumeToken was stripped (e.g. VisibleWhen) must still fetch; otherwise it times the
        // first pull (RevalidateSeed), until a scope without one subscribes.
        // Whether a failed pull keeps a lease is decided per lease, by whether it holds a seed (HandleFailure), so a
        // scope that leased this sync later with its own seed counts too.
        _seeded = seed is { ResumeToken: not null };
    }

    public IObservable<SyncBatch<TRow, TKey>> Batches => this;

    public Func<TRow, TKey> KeySelector => _keySelector;

    public bool HasSyncedOnce
    {
        get
        {
            lock (_gate)
            {
                return _syncedRows is not null;
            }
        }
    }

    public bool IsTerminated
    {
        get
        {
            lock (_gate)
            {
                return _lifecycle.IsTerminated;
            }
        }
    }

    public bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _lifecycle.IsDisposed;
            }
        }
    }

    public bool HasPendingRefreshFor(long minStart)
    {
        lock (_gate)
        {
            return !_lifecycle.IsTerminated && _pendingMin >= minStart && _lastCompleted < minStart;
        }
    }

    public LiveSeed<TRow>? CreateSeed()
    {
        lock (_gate)
        {
            if (_lifecycle.IsTerminated || _syncedRows is not { } currentRows)
            {
                return null;
            }

            var rows = new List<LiveSeedRow<TRow>>(currentRows.Count);
            foreach (var row in currentRows)
            {
                var keyText = Convert.ToString(_keySelector(row), CultureInfo.InvariantCulture) ?? string.Empty;
                rows.Add(new LiveSeedRow<TRow>(keyText, row));
            }

            return new LiveSeed<TRow>(string.Empty, FetchResumeToken, rows);
        }
    }

    public bool IsDeliveringOrSeen(LiveRefresh token)
    {
        lock (_gate)
        {
            return token.Start > 0 && (_lastCompleted >= token.Start || _deliveringStart >= token.Start);
        }
    }

    public bool IsDirectWriteDeliveredOrSeen(long writeSeq)
    {
        lock (_gate)
        {
            return writeSeq > 0 && (_lastDirectWriteSeq >= writeSeq || _deliveringDirectWriteSeq >= writeSeq);
        }
    }

    internal IReadOnlyList<TRow>? GetPreSyncDirectUpserts()
    {
        lock (_gate)
        {
            if (_lifecycle.IsTerminated || _syncedRows is not null || _directWrites.Count == 0)
            {
                return null;
            }

            List<TRow>? rows = null;
            foreach (var (_, ov) in _directWrites)
            {
                if (ov.HasRow)
                {
                    (rows ??= []).Add(ov.Row!);
                }
            }

            if (rows is null || rows.Count == 0)
            {
                return null;
            }

            return _windowSnapshot is not null ? _windowSnapshot(rows) : rows;
        }
    }

    public Func<TimeSpan, CancellationToken, Task>? ApplyDirectWrite(
        long writeSeq,
        IReadOnlyList<LiveWrite<TRow, TKey>> orderedChanges,
        Dictionary<TKey, (bool HasRow, TRow? Row)> changeMap,
        bool createRefreshWaiter = false)
    {
        if (orderedChanges.Count == 0)
        {
            return null;
        }

        List<TRow>? upserts = null;
        List<TKey>? deletes = null;
        foreach (var change in orderedChanges)
        {
            if (change.Exists)
            {
                (upserts ??= []).Add(change.Row!);
            }
            else
            {
                (deletes ??= []).Add(change.Key);
            }
        }

        lock (_delivery)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            bool isSynced;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_lifecycle.IsDisposed, this);

                if (_lifecycle.TerminalError is { } err)
                {
                    throw new InvalidOperationException("The Fetch source has terminated.", err);
                }

                foreach (var change in orderedChanges)
                {
                    _directWrites[change.Key] = new DirectWriteOverride(writeSeq, change.Exists, change.Row);
                }

                if (_syncedRows is { } synced)
                {
                    _syncedRows = PatchRows(synced, orderedChanges, changeMap, _keySelector, _windowSnapshot);
                }

                isSynced = _syncedRows is not null;
                _deliveringDirectWriteSeq = writeSeq;
                observers = [.. _observers];
            }

            try
            {
                var batch = new SyncBatch<TRow, TKey>(upserts ?? [], deletes ?? [], IsReset: false, IsSynced: isSynced);
                SyncBatch<TRow, TKey>? seededBatch = null;
                foreach (var observer in observers)
                {
                    if (!isSynced && observer is ILeaseSubscriber { HoldsSeed: true })
                    {
                        observer.OnNext(seededBatch ??= batch with { IsSynced = true });
                    }
                    else
                    {
                        observer.OnNext(batch);
                    }
                }

                lock (_gate)
                {
                    if (_lastDirectWriteSeq < writeSeq)
                    {
                        _lastDirectWriteSeq = writeSeq;
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    if (_deliveringDirectWriteSeq == writeSeq)
                    {
                        _deliveringDirectWriteSeq = 0;
                    }
                }
            }
        }

        return null;
    }

    internal bool RecordDirectWriteOverrideQuietly(
        long writeSeq,
        IReadOnlyList<LiveWrite<TRow, TKey>> orderedChanges,
        Dictionary<TKey, (bool HasRow, TRow? Row)> changeMap)
    {
        if (orderedChanges.Count == 0)
        {
            return false;
        }

        var needsRefresh = false;
        TaskCompletionSource<bool>? wake = null;
        lock (_delivery)
        {
            lock (_gate)
            {
                if (_lifecycle.IsTerminated)
                {
                    return false;
                }

                foreach (var change in orderedChanges)
                {
                    _directWrites[change.Key] = new DirectWriteOverride(writeSeq, change.Exists, change.Row);
                }

                if (_syncedRows is { } currentRows)
                {
                    var mayHaveTruncatedServerRows = _subsetLimit is { } lim
                        && (_lastServerPageFull || currentRows.Count >= lim);
                    var sortKeyWorsened = false;
                    if (mayHaveTruncatedServerRows && _didSortKeyWorsen is { } checkWorsened)
                    {
                        foreach (var existing in currentRows)
                        {
                            if (changeMap.TryGetValue(_keySelector(existing), out var ch)
                                && ch.HasRow
                                && checkWorsened(existing, ch.Row!))
                            {
                                sortKeyWorsened = true;
                                break;
                            }
                        }
                    }

                    var patched = PatchRows(currentRows, orderedChanges, changeMap, _keySelector, _windowSnapshot);
                    _syncedRows = patched;
                    var shrankBelowLimit = mayHaveTruncatedServerRows && patched.Count < _subsetLimit!.Value;
                    if (shrankBelowLimit || sortKeyWorsened)
                    {
                        needsRefresh = true;
                        if (_pendingMin < writeSeq)
                        {
                            _pendingMin = writeSeq;
                        }

                        wake = _wake;
                    }
                }
                else if (_subsetLimit is not null)
                {
                    needsRefresh = true;
                    if (_pendingMin < writeSeq)
                    {
                        _pendingMin = writeSeq;
                    }

                    wake = _wake;
                }

                if (_lastDirectWriteSeq < writeSeq)
                {
                    _lastDirectWriteSeq = writeSeq;
                }
            }
        }

        wake?.TrySetResult(true);
        return needsRefresh;
    }

    internal bool RecordDirectWriteOverrideForOffsetPageQuietly(
        long writeSeq,
        IReadOnlyList<LiveWrite<TRow, TKey>> orderedChanges,
        Func<TRow, bool> matchesWhere)
    {
        if (orderedChanges.Count == 0)
        {
            return false;
        }

        var needsRefresh = false;
        TaskCompletionSource<bool>? wake = null;
        lock (_delivery)
        {
            lock (_gate)
            {
                if (_lifecycle.IsTerminated)
                {
                    return false;
                }

                Dictionary<TKey, TRow>? currentByKey = null;
                if (_syncedRows is { } currentRows)
                {
                    currentByKey = new Dictionary<TKey, TRow>(currentRows.Count, EqualityComparer<TKey>.Default);
                    foreach (var existing in currentRows)
                    {
                        currentByKey[_keySelector(existing)] = existing;
                    }
                }

                var hasWindowAffectingChange = false;
                List<LiveWrite<TRow, TKey>>? pageOrdered = null;
                Dictionary<TKey, (bool HasRow, TRow? Row)>? pageMap = null;
                foreach (var change in orderedChanges)
                {
                    TRow? existingRow = default;
                    var inCurrent = currentByKey is not null && currentByKey.TryGetValue(change.Key, out existingRow);
                    var knownOnPage = inCurrent || (_knownOffsetPageKeys is not null && _knownOffsetPageKeys.Contains(change.Key));
                    if (!change.Exists)
                    {
                        _directWrites[change.Key] = new DirectWriteOverride(writeSeq, false, default);
                        (pageOrdered ??= []).Add(new LiveWrite<TRow, TKey>(change.Key, false, default));
                        (pageMap ??= new(EqualityComparer<TKey>.Default))[change.Key] = (false, default);
                        hasWindowAffectingChange = true;
                    }
                    else if (!matchesWhere(change.Row!))
                    {
                        _directWrites[change.Key] = new DirectWriteOverride(writeSeq, false, default);
                        (pageOrdered ??= []).Add(new LiveWrite<TRow, TKey>(change.Key, false, default));
                        (pageMap ??= new(EqualityComparer<TKey>.Default))[change.Key] = (false, default);
                        if (knownOnPage || _syncedRows is null)
                        {
                            hasWindowAffectingChange = true;
                        }
                    }
                    else
                    {
                        _directWrites[change.Key] = new DirectWriteOverride(writeSeq, true, change.Row);
                        if (knownOnPage)
                        {
                            (pageOrdered ??= []).Add(change);
                            (pageMap ??= new(EqualityComparer<TKey>.Default))[change.Key] = (true, change.Row);
                            if (inCurrent && _didSortKeyChange?.Invoke(existingRow!, change.Row!) == true)
                            {
                                hasWindowAffectingChange = true;
                            }
                        }
                        else
                        {
                            hasWindowAffectingChange = true;
                        }
                    }
                }

                if (_syncedRows is { } syncedBeforePatch && pageOrdered is not null && pageMap is not null)
                {
                    _syncedRows = PatchRows(syncedBeforePatch, pageOrdered, pageMap, _keySelector, _windowSnapshot);
                }

                if (hasWindowAffectingChange)
                {
                    needsRefresh = true;
                    if (_pendingMin < writeSeq)
                    {
                        _pendingMin = writeSeq;
                    }

                    wake = _wake;
                }

                if (_lastDirectWriteSeq < writeSeq)
                {
                    _lastDirectWriteSeq = writeSeq;
                }
            }
        }

        wake?.TrySetResult(true);
        return needsRefresh;
    }

    public Task WaitForTxAsync(LiveRefresh token, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var minStart = token.Start > 0 ? token.Start : LiveRefresh.NextStart();
        TaskCompletionSource tcs;
        TaskCompletionSource<bool>? wake;
        lock (_gate)
        {
            if (_lifecycle.TerminalError is { } error)
            {
                return Task.FromException(error);
            }

            if (_lifecycle.IsDisposed)
            {
                return Task.FromException(new ObjectDisposedException(nameof(FetchLiveSync<TRow, TKey>)));
            }

            if (_lastCompleted >= minStart)
            {
                return Task.CompletedTask;
            }

            if (_pendingMin < minStart)
            {
                _pendingMin = minStart;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((minStart, tcs));
            wake = _wake;
        }

        wake?.TrySetResult(true);
        return AwaitWaiterAsync(tcs, timeout, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        List<TaskCompletionSource> waiters;
        TaskCompletionSource<bool>? wake;
        var cancel = false;
        var disposeCts = false;
        lock (_gate)
        {
            switch (_lifecycle)
            {
                case SyncLifecycle.Disposing or SyncLifecycle.Disposed:
                    return;
                case SyncLifecycle.NotStarted:
                    // Loop never started: we own _disposeCts outright.
                    _lifecycle = new SyncLifecycle.Disposed();
                    disposeCts = true;
                    break;
                case SyncLifecycle.Faulted { LoopExited: true }:
                    // RunLoopAsync already exited and disposed _disposeCts in its finally block.
                    _lifecycle = new SyncLifecycle.Disposed();
                    break;
                case SyncLifecycle.Faulted { LoopExited: false }:
                    // HandleFailure notified OnError before RunLoopAsync's finally ran; let finally transition to Disposed and dispose _disposeCts.
                    _lifecycle = new SyncLifecycle.Disposing();
                    break;
                case SyncLifecycle.Starting:
                    // Subscribe is between _gate and Task.Run: transition to Disposing(null); either Subscribe's
                    // post-start lock or RunLoopAsync's finally will transition to Disposed and dispose _disposeCts.
                    _lifecycle = new SyncLifecycle.Disposing();
                    cancel = true;
                    break;
                case SyncLifecycle.Running running:
                    _lifecycle = new SyncLifecycle.Disposing(running.Loop);
                    cancel = true;
                    break;
            }

            _observers.Clear();
            _directWrites.Clear();
            _knownOffsetPageKeys = null;
            waiters = _waiters.ConvertAll(w => w.Tcs);
            _waiters.Clear();
            wake = _wake;
        }

        if (cancel)
        {
            try
            {
                _disposeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException)
            {
            }
        }

        wake?.TrySetResult(false);
        var disposed = new ObjectDisposedException(nameof(FetchLiveSync<TRow, TKey>));
        foreach (var waiter in waiters)
        {
            waiter.TrySetException(disposed);
        }

        if (disposeCts)
        {
            _disposeCts.Dispose();
        }

        try
        {
            if (_scope is { } scope)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _release?.Invoke();
        }
    }

    public IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var startLoop = false;
        TaskCompletionSource<bool>? wakeForJoiner = null;
        lock (_delivery)
        {
            Exception? immediate = null;
            IReadOnlyList<TRow>? snapshot = null;
            SyncBatch<TRow, TKey>? preSyncDirectBatch = null;
            lock (_gate)
            {
                if (_lifecycle.IsDisposed)
                {
                    return new ActionDisposable(static () => { });
                }

                if (_lifecycle.TerminalError is { } error)
                {
                    immediate = error;
                }
                else
                {
                    _observers.Add(observer);
                    if (_syncedRows is { } currentRows)
                    {
                        snapshot = currentRows;
                    }
                    else
                    {
                        var isSeededLease = observer is ILeaseSubscriber { HoldsSeed: true };
                        if (_directWrites.Count > 0)
                        {
                            List<TRow>? upserts = null;
                            List<TKey>? deletes = null;
                            foreach (var (key, ov) in _directWrites)
                            {
                                if (ov.HasRow)
                                {
                                    (upserts ??= []).Add(ov.Row!);
                                }
                                else if (isSeededLease)
                                {
                                    (deletes ??= []).Add(key);
                                }
                            }

                            if (upserts is { Count: > 0 } || deletes is { Count: > 0 })
                            {
                                preSyncDirectBatch = new SyncBatch<TRow, TKey>(
                                    upserts ?? [],
                                    deletes ?? [],
                                    IsReset: false,
                                    IsSynced: isSeededLease);
                            }
                        }

                        if (!_fetching && !isSeededLease)
                        {
                            // Nothing to replay and no pull running that will answer it: a subscriber without its own seed must
                            // not wait out a seed's RevalidateSeed delay, or an unset poll interval, for a first pull. Reserve
                            // the pull's start sequence synchronously here so any direct write after Subscribe gets writeSeq > start.
                            if (_reservedNextStart == 0)
                            {
                                _reservedNextStart = LiveRefresh.NextStart();
                            }

                            _fetching = true;
                            _pendingMin = Math.Max(_pendingMin, _reservedNextStart);
                            wakeForJoiner = _wake;
                        }
                    }

                    if (_lifecycle is SyncLifecycle.NotStarted)
                    {
                        _lifecycle = new SyncLifecycle.Starting();
                        startLoop = true;
                        if (!(_seeded && !_options.RevalidateSeed) && _reservedNextStart == 0)
                        {
                            _reservedNextStart = LiveRefresh.NextStart();
                            _fetching = true;
                        }
                    }
                }
            }

            if (immediate is not null)
            {
                observer.OnError(immediate);
                return new ActionDisposable(static () => { });
            }

            if (snapshot is not null)
            {
                observer.OnNext(new SyncBatch<TRow, TKey>(snapshot, [], IsReset: true, IsSynced: true));
            }
            else if (preSyncDirectBatch is not null)
            {
                observer.OnNext(preSyncDirectBatch);
            }
        }

        wakeForJoiner?.TrySetResult(true);
        if (startLoop)
        {
            // The pull serves every scope on its key: it must not carry the first subscriber's execution context
            // (AsyncLocal values such as IHttpContextAccessor's) into every later poll.
            (CancellationTokenSource Cts, Task Delay)? initialSeedDelay = null;
            try
            {
                initialSeedDelay = _seeded && !_options.RevalidateSeed ? ArmPollDelay() : null;
                var token = _disposeCts.Token;
                Task running;
                if (ExecutionContext.IsFlowSuppressed())
                {
                    running = Task.Run(() => RunLoopAsync(initialSeedDelay, token));
                }
                else
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        running = Task.Run(() => RunLoopAsync(initialSeedDelay, token));
                    }
                }

                lock (_gate)
                {
                    _lifecycle = _lifecycle switch
                    {
                        SyncLifecycle.Starting => new SyncLifecycle.Running(running),
                        SyncLifecycle.Disposing d => d with { Loop = running },
                        _ => _lifecycle,
                    };
                }
            }
            catch
            {
                _ = DisposePollDelayAsync(initialSeedDelay);
                var disposeCtsOnStartFail = false;
                lock (_gate)
                {
                    if (_lifecycle is SyncLifecycle.Starting or SyncLifecycle.Disposing)
                    {
                        _lifecycle = new SyncLifecycle.Disposed();
                        disposeCtsOnStartFail = true;
                    }
                }

                if (disposeCtsOnStartFail)
                {
                    _disposeCts.Dispose();
                }

                throw;
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _observers.Remove(observer);
            }
        });
    }

    private (CancellationTokenSource Cts, Task Delay)? ArmPollDelay()
    {
        if (_options.PollInterval is not { } interval)
        {
            return null;
        }

        var delayCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        return (delayCts, Task.Delay(interval, _time, delayCts.Token));
    }

    private static async Task DisposePollDelayAsync((CancellationTokenSource Cts, Task Delay)? armed)
    {
        if (armed is not { } a)
        {
            return;
        }

        try
        {
            await a.Cts.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            a.Cts.Dispose();
        }
    }

    private async Task RunLoopAsync((CancellationTokenSource Cts, Task Delay)? initialSeedDelay, CancellationToken cancellationToken)
    {
        try
        {
            if (_seeded && !_options.RevalidateSeed && !await WaitForNextCycleAsync(initialSeedDelay, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                long start;
                lock (_gate)
                {
                    if (_lifecycle.IsTerminated)
                    {
                        return;
                    }

                    if (_reservedNextStart > 0)
                    {
                        start = _reservedNextStart;
                        _reservedNextStart = 0;
                    }
                    else
                    {
                        start = LiveRefresh.NextStart();
                    }

                    _fetching = true;
                }

                IReadOnlyList<TRow>? rows = null;
                Exception? fetchError = null;
                try
                {
                    rows = await InvokeFetchAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    fetchError = ex;
                }

                // Arm the next poll timer on TimeProvider before DeliverSuccess / HandleFailure notifies observers or
                // waiters, so FakeTimeProvider.Advance called immediately after observing IsSynced always fires it.
                var nextDelay = ArmPollDelay();
                if (fetchError is null)
                {
                    DeliverSuccess(start, rows ?? []);
                }
                else if (!HandleFailure(start, fetchError))
                {
                    await DisposePollDelayAsync(nextDelay).ConfigureAwait(false);
                    return;
                }

                if (!await WaitForNextCycleAsync(nextDelay, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        finally
        {
            var disposeCts = false;
            lock (_gate)
            {
                switch (_lifecycle)
                {
                    case SyncLifecycle.Disposing:
                        _lifecycle = new SyncLifecycle.Disposed();
                        disposeCts = true;
                        break;
                    case SyncLifecycle.Faulted faulted:
                        // Loop ended permanently due to terminal failure; release _disposeCts now and record that finally ran.
                        _lifecycle = faulted with { LoopExited = true };
                        disposeCts = true;
                        break;
                    case SyncLifecycle.Starting or SyncLifecycle.Running:
                        // Exited via cancellation before _lifecycle flipped, or completed cleanly.
                        _lifecycle = new SyncLifecycle.Disposed();
                        disposeCts = true;
                        break;
                }
            }

            if (disposeCts)
            {
                _disposeCts.Dispose();
            }
        }
    }

    private async Task<IReadOnlyList<TRow>> InvokeFetchAsync(CancellationToken cancellationToken)
    {
        var result = await _fetch(_request(), cancellationToken).ConfigureAwait(false);
        return result switch
        {
            // GetFromJsonAsync returns null for an empty body or JSON null. That is a failed pull, not an empty table.
            null => throw new InvalidOperationException(
                $"The Fetch delegate for {typeof(TRow).Name} returned null. Return an empty sequence for an empty table."),
            TRow[] array => array,
            List<TRow> list => list,
            _ => [.. result],
        };
    }

    private void DeliverSuccess(long start, IReadOnlyList<TRow> rows)
    {
        List<TaskCompletionSource> ready = [];
        TaskCompletionSource<bool>? wakeForFollowUp = null;
        lock (_delivery)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            IReadOnlyList<TRow> snapshot;
            lock (_gate)
            {
                _fetching = false;
                if (_lifecycle.IsTerminated)
                {
                    return;
                }

                snapshot = MergeAndPruneDirectWritesUnderGate(start, rows, out wakeForFollowUp);
                _syncedRows = snapshot;
                _refreshFailureLogged = false;
                _deliveringStart = start;
                observers = [.. _observers];
            }

            try
            {
                var batch = new SyncBatch<TRow, TKey>(snapshot, [], IsReset: true, IsSynced: true);
                foreach (var observer in observers)
                {
                    observer.OnNext(batch);
                }

                lock (_gate)
                {
                    _lastCompleted = start;
                    for (var i = _waiters.Count - 1; i >= 0; i--)
                    {
                        if (_waiters[i].MinStart <= start)
                        {
                            ready.Add(_waiters[i].Tcs);
                            _waiters.RemoveAt(i);
                        }
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    if (_deliveringStart == start)
                    {
                        _deliveringStart = 0;
                    }
                }
            }
        }

        wakeForFollowUp?.TrySetResult(true);
        foreach (var waiter in ready)
        {
            waiter.TrySetResult();
        }
    }

    private bool HandleFailure(long start, Exception error)
    {
        var keep = false;
        lock (_delivery)
        {
            List<IObserver<SyncBatch<TRow, TKey>>>? unserved = null;
            lock (_gate)
            {
                _fetching = false;
                if (_options.KeepStaleOnPollError)
                {
                    if (_syncedRows is not null)
                    {
                        // Every subscriber has the last snapshot (replayed on subscribe): keep it.
                        keep = true;
                    }
                    else if (_observers.Exists(static o => o is ILeaseSubscriber { HoldsSeed: true }))
                    {
                        // No snapshot yet, but a lease holds its own seed: the pull keeps running for it, and only the
                        // subscribers with nothing to keep fail (their leases, not the shared upstream).
                        keep = true;
                        unserved = _observers.FindAll(static o => o is not ILeaseSubscriber { HoldsSeed: true });
                        _observers.RemoveAll(static o => o is not ILeaseSubscriber { HoldsSeed: true });
                    }
                }
            }

            foreach (var observer in unserved ?? [])
            {
                if (observer is ILeaseSubscriber lease)
                {
                    lease.FailLease(error);
                }
                else
                {
                    observer.OnError(error);
                }
            }
        }

        if (keep)
        {
            List<TaskCompletionSource> failed = [];
            lock (_gate)
            {
                if (_pendingMin <= start)
                {
                    _pendingMin = 0;
                }

                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].MinStart <= start)
                    {
                        failed.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            try
            {
                if (_options.OnPollError is { } onPollError)
                {
                    onPollError(error);
                }
                else if (!_refreshFailureLogged)
                {
                    // Once per outage: nothing else shows that the rows are getting old.
                    _refreshFailureLogged = true;
                    LiveSetLog.RefreshFailed(LiveSetLog.Create(_request().Services), $"ILiveTable<{typeof(TRow).Name}, {typeof(TKey).Name}>", error);
                }
            }
            catch (Exception)
            {
                // A diagnostic callback must not stop the loop.
            }

            foreach (var waiter in failed)
            {
                waiter.TrySetException(error);
            }

            return true;
        }

        List<TaskCompletionSource> all;
        lock (_delivery)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            lock (_gate)
            {
                if (!_lifecycle.IsDisposed)
                {
                    _lifecycle = new SyncLifecycle.Faulted(error);
                }

                observers = [.. _observers];
                _observers.Clear();
                all = _waiters.ConvertAll(w => w.Tcs);
                _waiters.Clear();
            }

            foreach (var observer in observers)
            {
                observer.OnError(error);
            }
        }

        foreach (var waiter in all)
        {
            waiter.TrySetException(error);
        }

        return false;
    }

    private async Task<bool> WaitForNextCycleAsync((CancellationTokenSource Cts, Task Delay)? armedDelay, CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> wake;
        lock (_gate)
        {
            if (_lifecycle.IsTerminated || cancellationToken.IsCancellationRequested)
            {
                _ = DisposePollDelayAsync(armedDelay);
                return false;
            }

            if (_pendingMin > _lastCompleted)
            {
                _ = DisposePollDelayAsync(armedDelay);
                return true;
            }

            wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _wake = wake;
        }

        try
        {
            if (armedDelay is { } armed)
            {
                var finished = await Task.WhenAny(wake.Task, armed.Delay).ConfigureAwait(false);
                await DisposePollDelayAsync(armedDelay).ConfigureAwait(false);

                if (ReferenceEquals(finished, wake.Task))
                {
                    return await wake.Task.ConfigureAwait(false) && !cancellationToken.IsCancellationRequested;
                }

                return !cancellationToken.IsCancellationRequested;
            }

            return await wake.Task.WaitAsync(cancellationToken).ConfigureAwait(false) && !cancellationToken.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await DisposePollDelayAsync(armedDelay).ConfigureAwait(false);
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_wake, wake))
                {
                    _wake = null;
                }
            }
        }
    }

    private async Task AwaitWaiterAsync(TaskCompletionSource tcs, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await tcs.Task.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _waiters.RemoveAll(w => ReferenceEquals(w.Tcs, tcs));
            }
        }
    }

    private List<TRow> MergeAndPruneDirectWritesUnderGate(
        long start,
        IReadOnlyList<TRow> rows,
        out TaskCompletionSource<bool>? wakeForFollowUp)
    {
        wakeForFollowUp = null;
        _lastServerPageFull = _subsetLimit is { } fullLim && rows.Count >= fullLim;
        if (_directWrites.Count > 0)
        {
            List<TKey>? superseded = null;
            foreach (var (key, entry) in _directWrites)
            {
                if (entry.WriteSeq <= start)
                {
                    (superseded ??= []).Add(key);
                }
            }

            if (superseded is not null)
            {
                foreach (var key in superseded)
                {
                    _directWrites.Remove(key);
                }
            }
        }

        if (_isOffsetPage)
        {
            var nextKnown = new HashSet<TKey>(rows.Count, EqualityComparer<TKey>.Default);
            Dictionary<TKey, TRow>? fetchedByKey = _directWrites.Count > 0 && _didSortKeyChange is not null
                ? new Dictionary<TKey, TRow>(rows.Count, EqualityComparer<TKey>.Default)
                : null;
            foreach (var row in rows)
            {
                var k = _keySelector(row);
                nextKnown.Add(k);
                if (fetchedByKey is not null)
                {
                    fetchedByKey[k] = row;
                }
            }

            if (_knownOffsetPageKeys is not null && _directWrites.Count > 0)
            {
                foreach (var prevKey in _knownOffsetPageKeys)
                {
                    if (_directWrites.TryGetValue(prevKey, out var ov) && ov.HasRow)
                    {
                        nextKnown.Add(prevKey);
                    }
                }
            }

            _knownOffsetPageKeys = nextKnown;

            if (_directWrites.Count > 0)
            {
                long maxWindowAffectingWriteSeq = 0;
                foreach (var (key, ov) in _directWrites)
                {
                    var sortChanged = ov.HasRow
                        && fetchedByKey is not null
                        && fetchedByKey.TryGetValue(key, out var fetchedRow)
                        && _didSortKeyChange!(fetchedRow, ov.Row!);
                    if ((!ov.HasRow || !nextKnown.Contains(key) || sortChanged)
                        && ov.WriteSeq > maxWindowAffectingWriteSeq)
                    {
                        maxWindowAffectingWriteSeq = ov.WriteSeq;
                    }
                }

                if (maxWindowAffectingWriteSeq > 0 && _pendingMin < maxWindowAffectingWriteSeq)
                {
                    _pendingMin = maxWindowAffectingWriteSeq;
                    wakeForFollowUp = _wake;
                }
            }
        }

        if (_directWrites.Count == 0)
        {
            return rows.Count == 0 ? [] : [.. rows];
        }

        var sortWorsenedOnFullLimit = false;
        long maxDirectWriteSeq = 0;
        var merged = new List<TRow>(rows.Count + _directWrites.Count);
        var appliedUpserts = new HashSet<TKey>(EqualityComparer<TKey>.Default);
        foreach (var row in rows)
        {
            var key = _keySelector(row);
            if (_directWrites.TryGetValue(key, out var ov))
            {
                if (ov.WriteSeq > maxDirectWriteSeq)
                {
                    maxDirectWriteSeq = ov.WriteSeq;
                }

                if (ov.HasRow && appliedUpserts.Add(key))
                {
                    merged.Add(ov.Row!);
                    if (!_isOffsetPage && _lastServerPageFull && _didSortKeyWorsen?.Invoke(row, ov.Row!) == true)
                    {
                        sortWorsenedOnFullLimit = true;
                    }
                }
            }
            else
            {
                merged.Add(row);
            }
        }

        foreach (var (key, ov) in _directWrites)
        {
            if (ov.WriteSeq > maxDirectWriteSeq)
            {
                maxDirectWriteSeq = ov.WriteSeq;
            }

            if (ov.HasRow && (!_isOffsetPage || _knownOffsetPageKeys!.Contains(key)) && appliedUpserts.Add(key))
            {
                merged.Add(ov.Row!);
            }
        }

        var windowed = _windowSnapshot is not null ? _windowSnapshot(merged) : merged;
        if (!_isOffsetPage
            && _lastServerPageFull
            && (windowed.Count < _subsetLimit!.Value || sortWorsenedOnFullLimit)
            && maxDirectWriteSeq > 0
            && _pendingMin < maxDirectWriteSeq)
        {
            _pendingMin = maxDirectWriteSeq;
            wakeForFollowUp = _wake;
        }

        return windowed;
    }

    private static List<TRow> PatchRows(
        IReadOnlyList<TRow> currentRows,
        IReadOnlyList<LiveWrite<TRow, TKey>> orderedChanges,
        Dictionary<TKey, (bool HasRow, TRow? Row)> changeMap,
        Func<TRow, TKey> keySelector,
        Func<List<TRow>, List<TRow>>? windowSnapshot)
    {
        var next = new List<TRow>(currentRows.Count + orderedChanges.Count);
        var placed = new HashSet<TKey>(EqualityComparer<TKey>.Default);
        foreach (var existing in currentRows)
        {
            var key = keySelector(existing);
            if (changeMap.TryGetValue(key, out var change))
            {
                if (change.HasRow && placed.Add(key))
                {
                    next.Add(change.Row!);
                }
            }
            else if (placed.Add(key))
            {
                next.Add(existing);
            }
        }

        foreach (var change in orderedChanges)
        {
            if (change.Exists && placed.Add(change.Key))
            {
                next.Add(change.Row!);
            }
        }

        return windowSnapshot is not null ? windowSnapshot(next) : next;
    }

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}

/// <summary>
/// Reference-counted per-<see cref="LiveSubset"/> pull registry shared across scopes in one Fetch partition.
/// </summary>
internal sealed class FetchSubsetPool<TRow, TKey>(
    Func<FetchRequest> request,
    Func<TRow, TKey> keySelector,
    Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> fetch,
    LiveFetchOptions options,
    TimeProvider time,
    LiveColumnResolver<TRow> columnResolver) : ILiveSubsetLoader<TRow, TKey>, IPreSyncSubsetLoader<TRow>, IAsyncDisposable
    where TRow : notnull
    where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly Dictionary<LiveSubset, Slot> _slots = [];
    private bool _disposed;

    public IReadOnlyList<TRow>? TryGetPreSyncRows(LiveSubset subset)
    {
        if (subset.Offset is > 0)
        {
            return null;
        }

        FetchLiveSync<TRow, TKey>? pull = null;
        lock (_gate)
        {
            if (!_disposed && _slots.TryGetValue(subset, out var slot) && !slot.Pull.IsTerminated)
            {
                pull = slot.Pull;
            }
        }

        return pull?.GetPreSyncDirectUpserts();
    }

    public Func<TimeSpan, CancellationToken, Task>? RecordDirectWriteOverrides(
        long writeSeq,
        IReadOnlyList<LiveWrite<TRow, TKey>> orderedChanges,
        bool createRefreshWaiter = false)
    {
        if (orderedChanges.Count == 0)
        {
            return null;
        }

        (LiveSubset Subset, FetchLiveSync<TRow, TKey> Pull)[] active;
        lock (_gate)
        {
            if (_disposed || _slots.Count == 0)
            {
                return null;
            }

            active = new (LiveSubset, FetchLiveSync<TRow, TKey>)[_slots.Count];
            var i = 0;
            foreach (var s in _slots.Values)
            {
                active[i++] = (s.Subset, s.Pull);
            }
        }

        List<FetchLiveSync<TRow, TKey>>? refreshPulls = null;
        foreach (var (subset, pull) in active)
        {
            bool needsRefresh;
            if (subset.Offset is > 0)
            {
                needsRefresh = pull.RecordDirectWriteOverrideForOffsetPageQuietly(
                    writeSeq,
                    orderedChanges,
                    row => subset.Where is null || LiveSubsetEvaluator.EvaluateNode(row, subset.Where, columnResolver));
            }
            else
            {
                var subsetOrdered = new List<LiveWrite<TRow, TKey>>(orderedChanges.Count);
                var subsetMap = new Dictionary<TKey, (bool HasRow, TRow? Row)>(orderedChanges.Count, EqualityComparer<TKey>.Default);
                foreach (var change in orderedChanges)
                {
                    var include = change.Exists
                        && (subset.Where is null || LiveSubsetEvaluator.EvaluateNode(change.Row!, subset.Where, columnResolver));
                    var row = include ? change.Row : default;
                    subsetOrdered.Add(new LiveWrite<TRow, TKey>(change.Key, include, row));
                    subsetMap[change.Key] = (include, row);
                }

                needsRefresh = pull.RecordDirectWriteOverrideQuietly(
                    writeSeq,
                    subsetOrdered,
                    subsetMap);
            }

            if (needsRefresh && createRefreshWaiter)
            {
                (refreshPulls ??= []).Add(pull);
            }
        }

        if (!createRefreshWaiter || refreshPulls is not { Count: > 0 })
        {
            return null;
        }

        var pulls = refreshPulls.ToArray();
        return (timeout, ct) => WaitForDirectWriteSubsetRefreshesAsync(pulls, writeSeq, timeout, ct);
    }

    public IDisposable SubscribeSubset(
        LiveSubset subset,
        Action<IReadOnlyList<TRow>> onSnapshot,
        Action<Exception> onError)
    {
        ArgumentNullException.ThrowIfNull(subset);
        ArgumentNullException.ThrowIfNull(onSnapshot);
        ArgumentNullException.ThrowIfNull(onError);

        Slot? slot;
        lock (_gate)
        {
            if (_disposed)
            {
                onError(new ObjectDisposedException(nameof(FetchSubsetPool<TRow, TKey>)));
                return NoopDisposable.Instance;
            }

            if (!_slots.TryGetValue(subset, out slot) || slot.Pull.IsTerminated)
            {
                if (slot is not null)
                {
                    _slots.Remove(subset);
                }

                var isOffsetPage = subset.Offset is > 0;
                var localWindow = isOffsetPage
                    ? new LiveSubset(subset.Where, subset.OrderBy, subset.Limit, offset: null)
                    : subset;
                var keyTieBreaker = Comparer<TRow>.Create((a, b) =>
                    Comparer<TKey>.Default.Compare(keySelector(a), keySelector(b)));
                Func<List<TRow>, List<TRow>>? windowSnapshot = localWindow.OrderBy.Count > 0 || localWindow.Limit is not null
                    ? candidates => [.. LiveSubsetEvaluator.Evaluate(candidates, localWindow, columnResolver, keyTieBreaker)]
                    : null;
                Func<TRow, TRow, bool>? didSortKeyWorsen = !isOffsetPage && subset.Limit is not null && subset.OrderBy.Count > 0
                    ? (oldRow, newRow) =>
                    {
                        var cmp = LiveSubsetEvaluator.CompareOrder(oldRow, newRow, subset.OrderBy, columnResolver, out var unresolved);
                        return cmp < 0 || unresolved;
                    }
                    : null;
                Func<TRow, TRow, bool>? didSortKeyChange = isOffsetPage && subset.OrderBy.Count > 0
                    ? (oldRow, newRow) =>
                    {
                        var cmp = LiveSubsetEvaluator.CompareOrder(oldRow, newRow, subset.OrderBy, columnResolver, out var unresolved);
                        return cmp != 0 || unresolved;
                    }
                    : null;
                var pull = new FetchLiveSync<TRow, TKey>(
                    () => request() with { Subset = subset },
                    scope: null,
                    release: null,
                    keySelector,
                    fetch,
                    options,
                    time,
                    seed: null,
                    windowSnapshot: windowSnapshot,
                    isOffsetPage: isOffsetPage,
                    subsetLimit: subset.Limit,
                    didSortKeyWorsen: didSortKeyWorsen,
                    didSortKeyChange: didSortKeyChange);
                slot = new Slot(subset, pull);
                _slots[subset] = slot;
            }

            slot.Refs++;
        }

        var sub = slot.Pull.Subscribe(new SubsetBatchObserver(onSnapshot, onError));
        var released = 0;
        return new CallbackDisposable(() =>
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
            {
                return;
            }

            sub.Dispose();
            FetchLiveSync<TRow, TKey>? toDispose = null;
            lock (_gate)
            {
                slot.Refs--;
                if (slot.Refs <= 0)
                {
                    if (_slots.TryGetValue(subset, out var current) && ReferenceEquals(current, slot))
                    {
                        _slots.Remove(subset);
                    }

                    toDispose = slot.Pull;
                }
            }

            if (toDispose is not null)
            {
                DisposePullQuietly(toDispose);
            }
        });
    }

    public bool AreAllDeliveringOrSeen(LiveRefresh token)
    {
        FetchLiveSync<TRow, TKey>[] pulls;
        lock (_gate)
        {
            if (_slots.Count == 0)
            {
                return true;
            }

            pulls = new FetchLiveSync<TRow, TKey>[_slots.Count];
            var i = 0;
            foreach (var s in _slots.Values)
            {
                pulls[i++] = s.Pull;
            }
        }

        foreach (var pull in pulls)
        {
            if (!_disposed && pull.IsDisposed)
            {
                continue;
            }

            if (!pull.IsDeliveringOrSeen(token))
            {
                return false;
            }
        }

        return true;
    }

    public Task RefreshActiveSubsetsAsync(LiveRefresh token, TimeSpan timeout, CancellationToken cancellationToken)
    {
        FetchLiveSync<TRow, TKey>[] pulls;
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.FromException(new ObjectDisposedException(nameof(FetchSubsetPool<TRow, TKey>)));
            }

            if (_slots.Count == 0)
            {
                return Task.CompletedTask;
            }

            pulls = new FetchLiveSync<TRow, TKey>[_slots.Count];
            var i = 0;
            foreach (var s in _slots.Values)
            {
                pulls[i++] = s.Pull;
            }
        }

        if (pulls.Length == 1)
        {
            return WaitForSubsetPullCoreAsync(pulls[0], token, timeout, cancellationToken);
        }

        var tasks = new Task[pulls.Length];
        for (var i = 0; i < pulls.Length; i++)
        {
            tasks[i] = WaitForSubsetPullCoreAsync(pulls[i], token, timeout, cancellationToken);
        }

        return Task.WhenAll(tasks);
    }

    private async Task WaitForDirectWriteSubsetRefreshesAsync(
        FetchLiveSync<TRow, TKey>[] initialPulls,
        long writeSeq,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var token = new LiveRefresh(writeSeq);
        var anySuperseded = false;
        if (initialPulls.Length == 1)
        {
            anySuperseded = await WaitForSubsetPullCoreAsync(initialPulls[0], token, timeout, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var tasks = new Task<bool>[initialPulls.Length];
            for (var i = 0; i < initialPulls.Length; i++)
            {
                tasks[i] = WaitForSubsetPullCoreAsync(initialPulls[i], token, timeout, cancellationToken);
            }

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            for (var i = 0; i < results.Length; i++)
            {
                if (results[i])
                {
                    anySuperseded = true;
                    break;
                }
            }
        }

        if (!anySuperseded)
        {
            return;
        }

        // If a refreshing slot was superseded by a replacement subset (e.g. dynamic overlay window widening) whose
        // pre-write initial pull scheduled a follow-up refresh for writeSeq, wait for that replacement refresh too.
        List<FetchLiveSync<TRow, TKey>>? replacementPulls = null;
        lock (_gate)
        {
            if (!_disposed)
            {
                foreach (var s in _slots.Values)
                {
                    if (s.Pull.HasPendingRefreshFor(writeSeq))
                    {
                        (replacementPulls ??= []).Add(s.Pull);
                    }
                }
            }
        }

        if (replacementPulls is { Count: > 0 })
        {
            var tasks = new Task[replacementPulls.Count];
            for (var i = 0; i < replacementPulls.Count; i++)
            {
                tasks[i] = WaitForSubsetPullCoreAsync(replacementPulls[i], token, timeout, cancellationToken);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    private async Task<bool> WaitForSubsetPullCoreAsync(
        FetchLiveSync<TRow, TKey> pull,
        LiveRefresh token,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            await pull.WaitForTxAsync(token, timeout, cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (ObjectDisposedException) when (!_disposed && !cancellationToken.IsCancellationRequested)
        {
            // Subset slots are reference-counted per LiveSubset and are disposed dynamically whenever all queries
            // release that exact subset (for example when dynamic overlay window widening swaps to a newly loaded wider subset).
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        FetchLiveSync<TRow, TKey>[] pulls;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            pulls = [.. _slots.Values.Select(static s => s.Pull)];
            _slots.Clear();
        }

        foreach (var pull in pulls)
        {
            await pull.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void DisposePullQuietly(FetchLiveSync<TRow, TKey> pull)
    {
        var vt = pull.DisposeAsync();
        if (!vt.IsCompletedSuccessfully)
        {
            _ = ObserveAsync(vt);
        }

        static async Task ObserveAsync(ValueTask task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    private sealed class Slot(LiveSubset subset, FetchLiveSync<TRow, TKey> pull)
    {
        public LiveSubset Subset { get; } = subset;

        public FetchLiveSync<TRow, TKey> Pull { get; } = pull;

        public int Refs { get; set; }
    }

    private sealed class SubsetBatchObserver(Action<IReadOnlyList<TRow>> onSnapshot, Action<Exception> onError)
        : IObserver<SyncBatch<TRow, TKey>>
    {
        public void OnNext(SyncBatch<TRow, TKey> value)
        {
            if (value.IsReset)
            {
                onSnapshot(value.Upserts);
            }
        }

        public void OnError(Exception error) => onError(error);

        public void OnCompleted()
        {
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static NoopDisposable Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    private sealed class CallbackDisposable(Action action) : IDisposable
    {
        private Action? _action = action;

        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }
}

/// <summary>On-demand Fetch sync: never fetches the full table; pulls and caches only requested <see cref="LiveSubset"/>s.</summary>
internal sealed class FetchOnDemandSync<TRow, TKey>
    : ILiveSync<TRow, TKey>,
      ILiveSubsetLoader<TRow, TKey>,
      IPreSyncSubsetLoader<TRow>,
      ITxFence<LiveRefresh>,
      ITxFenceDeliveryProbe<LiveRefresh>,
      IFetchWriteTarget<TRow, TKey>,
      IObservable<SyncBatch<TRow, TKey>>
    where TRow : notnull
    where TKey : notnull
{
    private static readonly SyncBatch<TRow, TKey> ReadyEmpty = new([], [], IsReset: true, IsSynced: true);

    private readonly Lock _gate = new();
    private readonly Lock _delivery = new();
    private readonly AsyncServiceScope? _scope;
    private readonly Action? _release;
    private readonly Func<TRow, TKey> _keySelector;
    private readonly FetchSubsetPool<TRow, TKey> _pool;
    private readonly List<IObserver<SyncBatch<TRow, TKey>>> _observers = [];
    private long _lastDirectWriteSeq;
    private long _deliveringDirectWriteSeq;
    private bool _disposed;

    public FetchOnDemandSync(
        Func<FetchRequest> request,
        AsyncServiceScope? scope,
        Action? release,
        Func<TRow, TKey> keySelector,
        Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        TimeProvider time,
        LiveColumnResolver<TRow> columnResolver)
    {
        _scope = scope;
        _release = release;
        _keySelector = keySelector;
        _pool = new FetchSubsetPool<TRow, TKey>(request, keySelector, fetch, options, time, columnResolver);
    }

    public IObservable<SyncBatch<TRow, TKey>> Batches => this;

    public Func<TRow, TKey> KeySelector => _keySelector;

    public bool IsTerminated
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    public IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (_delivery)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return IdleDisposable.Instance;
                }

                _observers.Add(observer);
            }

            observer.OnNext(ReadyEmpty);
        }

        return new UnsubscribeDisposable(() =>
        {
            lock (_gate)
            {
                _observers.Remove(observer);
            }
        });
    }

    public IDisposable SubscribeSubset(
        LiveSubset subset,
        Action<IReadOnlyList<TRow>> onSnapshot,
        Action<Exception> onError) =>
        _pool.SubscribeSubset(subset, onSnapshot, onError);

    public IReadOnlyList<TRow>? TryGetPreSyncRows(LiveSubset subset) => _pool.TryGetPreSyncRows(subset);

    public bool IsDeliveringOrSeen(LiveRefresh token) => _pool.AreAllDeliveringOrSeen(token);

    public bool IsDirectWriteDeliveredOrSeen(long writeSeq)
    {
        lock (_gate)
        {
            return writeSeq > 0 && (_lastDirectWriteSeq >= writeSeq || _deliveringDirectWriteSeq >= writeSeq);
        }
    }

    public Func<TimeSpan, CancellationToken, Task>? ApplyDirectWrite(
        long writeSeq,
        IReadOnlyList<LiveWrite<TRow, TKey>> orderedChanges,
        Dictionary<TKey, (bool HasRow, TRow? Row)> changeMap,
        bool createRefreshWaiter = false)
    {
        if (orderedChanges.Count == 0)
        {
            return null;
        }

        var refresh = _pool.RecordDirectWriteOverrides(writeSeq, orderedChanges, createRefreshWaiter);

        List<TRow>? upserts = null;
        List<TKey>? deletes = null;
        foreach (var change in orderedChanges)
        {
            if (change.Exists)
            {
                (upserts ??= []).Add(change.Row!);
            }
            else
            {
                (deletes ??= []).Add(change.Key);
            }
        }

        lock (_delivery)
        {
            IObserver<SyncBatch<TRow, TKey>>[] observers;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                _deliveringDirectWriteSeq = writeSeq;
                observers = [.. _observers];
            }

            try
            {
                var batch = new SyncBatch<TRow, TKey>(upserts ?? [], deletes ?? [], IsReset: false, IsSynced: true);
                foreach (var observer in observers)
                {
                    observer.OnNext(batch);
                }

                lock (_gate)
                {
                    if (_lastDirectWriteSeq < writeSeq)
                    {
                        _lastDirectWriteSeq = writeSeq;
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    if (_deliveringDirectWriteSeq == writeSeq)
                    {
                        _deliveringDirectWriteSeq = 0;
                    }
                }
            }
        }

        return refresh;
    }

    public Task WaitForTxAsync(LiveRefresh token, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        _pool.RefreshActiveSubsetsAsync(token, timeout, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _observers.Clear();
        }

        try
        {
            await _pool.DisposeAsync().ConfigureAwait(false);
            if (_scope is { } scope)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _release?.Invoke();
        }
    }

    private sealed class IdleDisposable : IDisposable
    {
        public static IdleDisposable Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    private sealed class UnsubscribeDisposable(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}

/// <summary>
/// Progressive Fetch sync: runs the full-table <see cref="FetchLiveSync{TRow, TKey}"/> in the background while serving
/// active query subsets via <see cref="FetchSubsetPool{TRow, TKey}"/> until the first full snapshot arrives.
/// </summary>
internal sealed class FetchProgressiveSync<TRow, TKey>
    : ILiveSync<TRow, TKey>,
      ILiveSubsetLoader<TRow, TKey>,
      IPreSyncSubsetLoader<TRow>,
      ITxFence<LiveRefresh>,
      ITxFenceDeliveryProbe<LiveRefresh>,
      IFetchWriteTarget<TRow, TKey>
    where TRow : notnull
    where TKey : notnull
{
    private readonly FetchLiveSync<TRow, TKey> _full;
    private readonly FetchSubsetPool<TRow, TKey> _subsets;

    public FetchProgressiveSync(
        Func<FetchRequest> request,
        AsyncServiceScope? scope,
        Action? release,
        Func<TRow, TKey> keySelector,
        Func<FetchRequest, CancellationToken, Task<IEnumerable<TRow>>> fetch,
        LiveFetchOptions options,
        TimeProvider time,
        LiveSeed<TRow>? seed,
        LiveColumnResolver<TRow> columnResolver)
    {
        _full = new FetchLiveSync<TRow, TKey>(request, scope, release, keySelector, fetch, options, time, seed);
        _subsets = new FetchSubsetPool<TRow, TKey>(request, keySelector, fetch, options, time, columnResolver);
    }

    public IObservable<SyncBatch<TRow, TKey>> Batches => _full.Batches;

    public Func<TRow, TKey> KeySelector => _full.KeySelector;

    public bool IsTerminated => _full.IsTerminated;

    public LiveSeed<TRow>? CreateSeed() => _full.CreateSeed();

    public IDisposable SubscribeSubset(
        LiveSubset subset,
        Action<IReadOnlyList<TRow>> onSnapshot,
        Action<Exception> onError) =>
        _subsets.SubscribeSubset(subset, onSnapshot, onError);

    public IReadOnlyList<TRow>? TryGetPreSyncRows(LiveSubset subset) =>
        _full.HasSyncedOnce ? null : _subsets.TryGetPreSyncRows(subset);

    public bool IsDeliveringOrSeen(LiveRefresh token) =>
        _full.HasSyncedOnce
            ? _full.IsDeliveringOrSeen(token)
            : _full.IsDeliveringOrSeen(token) || _subsets.AreAllDeliveringOrSeen(token);

    public bool IsDirectWriteDeliveredOrSeen(long writeSeq) => _full.IsDirectWriteDeliveredOrSeen(writeSeq);

    public Func<TimeSpan, CancellationToken, Task>? ApplyDirectWrite(
        long writeSeq,
        IReadOnlyList<LiveWrite<TRow, TKey>> orderedChanges,
        Dictionary<TKey, (bool HasRow, TRow? Row)> changeMap,
        bool createRefreshWaiter = false)
    {
        Func<TimeSpan, CancellationToken, Task>? refresh = null;
        if (!_full.HasSyncedOnce)
        {
            refresh = _subsets.RecordDirectWriteOverrides(writeSeq, orderedChanges, createRefreshWaiter);
        }

        _full.ApplyDirectWrite(writeSeq, orderedChanges, changeMap, createRefreshWaiter);
        return refresh;
    }

    public Task WaitForTxAsync(LiveRefresh token, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        _full.HasSyncedOnce
            ? _full.WaitForTxAsync(token, timeout, cancellationToken)
            : Task.WhenAll(
                _full.WaitForTxAsync(token, timeout, cancellationToken),
                _subsets.RefreshActiveSubsetsAsync(token, timeout, cancellationToken));

    public async ValueTask DisposeAsync()
    {
        await _subsets.DisposeAsync().ConfigureAwait(false);
        await _full.DisposeAsync().ConfigureAwait(false);
    }
}
