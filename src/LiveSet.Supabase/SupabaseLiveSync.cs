using System.Diagnostics.CodeAnalysis;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using LiveSet.Postgrest;
using Microsoft.Extensions.Logging;

namespace LiveSet.Supabase;

/// <summary>What one <see cref="SupabaseLiveSync{TRow, TKey}"/> reads and how.</summary>
internal sealed record SupabaseSourceSettings<TRow, TKey>(
    PostgrestTable<TRow, TKey> Table,
    TimeSpan? PollInterval,
    bool IsPublic,
    LiveSyncMode Mode,
    IEqualityComparer<TRow> Comparer)
    where TRow : notnull
    where TKey : notnull;

/// <summary>
/// One table's rows, kept current from two channels that carry no common position: PostgREST responses and Realtime
/// events. Neither says which is newer, so the order comes from what this process can know for certain:
/// <list type="bullet">
/// <item>A response shows the row at some moment between sending the request and receiving the answer. One read is newer
/// than another only if it was sent after the other had been answered.</item>
/// <item>An event says that the row had this value at some moment before it arrived. A read sent after it arrived is at
/// least as new as the event.</item>
/// </list>
/// Whatever these two rules can't order is read again by key, which settles it. So rows only ever come from PostgREST,
/// an event is a notice that a row changed, and an event that repeats the row already held (the echo of an own write)
/// costs nothing. Nothing is read before the subscription is confirmed, and everything is read again after a gap in it.
/// </summary>
internal sealed class SupabaseLiveSync<TRow, TKey>
    : ILiveSync<TRow, TKey>, ILiveSubsetLoader<TRow, TKey>, IColumnAwareSubsetLoader<TRow>,
      ITxFence<LiveRefresh>, ITxFenceDeliveryProbe<LiveRefresh>, ILiveWriteTarget<TRow, TKey>, IRealtimeSink
    where TRow : notnull
    where TKey : notnull
{
    private const int KeysPerRead = 100;
    private const int KeyCharactersPerRead = 4000;
    private static readonly int[] RetrySeconds = [1, 2, 5, 10, 30];

    // Deliveries leave in the order their state changes were made. _delivery is taken before _gate, never inside it.
    private readonly Lock _delivery = new();
    private readonly Lock _gate = new();
    private readonly Queue<Action> _outbox = new();
    private bool _isDelivering;

    private readonly SupabaseSession _session;
    private readonly SupabaseSourceSettings<TRow, TKey> _settings;
    private readonly PostgrestReader<TRow, TKey> _reader;
    private readonly Dictionary<TKey, KeyState> _states = [];
    private readonly HashSet<TKey> _stale = [];
    private readonly Dictionary<LiveSubset, Load> _slots = [];
    private readonly List<Observer> _observers = [];
    private readonly IReadOnlyList<LiveSeedRow<TRow>>? _seed;
    private Load? _full;
    private LiveColumnResolver<TRow> _columns;

    // One connection, from the first subscriber to the last. Everything started under it stops with it.
    private CancellationTokenSource? _connected;
    private IDisposable? _subscription;
    private ITimer? _grace;
    private ITimer? _resync;
    private SupabaseToken? _token;
    private bool _isLive;
    private bool _graceOver;
    private bool _isReadingKeys;
    private bool _failureLogged;
    private bool _pruneWanted;
    private int _reads;
    private int _epoch;
    private bool _isDisposed;

    // Collected while _gate is held, and turned into one delivery.
    private readonly HashSet<TKey> _publish = [];
    private readonly HashSet<TKey> _moved = [];
    private readonly List<Ticket> _settled = [];
    private readonly List<RefreshWait> _refreshed = [];
    private readonly HashSet<Load> _toStart = [];
    private bool _resetWanted;
    private Load? _reloaded;

    public SupabaseLiveSync(SupabaseSession session, SupabaseSourceSettings<TRow, TKey> settings, LiveSeed<TRow>? seed)
    {
        _session = session;
        _settings = settings;
        _seed = seed?.Rows;
        _columns = settings.Table.Columns;
        _reader = new PostgrestReader<TRow, TKey>(session.Rest, settings.Table);
        Batches = Observable.Create<SyncBatch<TRow, TKey>>(Subscribe);
    }

    /// <summary>What is known about one key.</summary>
    private sealed class KeyState
    {
        /// <summary>Whether a response showed the row or its absence. Otherwise only an event named the key.</summary>
        public bool IsKnown;
        public bool Exists;
        public TRow? Row;

        /// <summary>The held value was current at some moment between these two.</summary>
        public long Start;
        public long End;

        /// <summary>When the last event for the key arrived, and what it said.</summary>
        public long EventAt;
        public bool EventIsDelete;
        public bool EventHasRow;
        public TRow? EventRow;

        /// <summary>Not zero: the value is settled only by a read sent at or after this.</summary>
        public long ReadAfter;

        /// <summary>Two responses overlapped and disagreed, so an event that confirms one of them doesn't settle it.</summary>
        public bool IsAmbiguous;

        public int Writes;
        public List<Ticket>? Tickets;
    }

    /// <summary>Someone waiting for keys to be settled and delivered.</summary>
    internal sealed class Ticket
    {
        private volatile bool _delivered;

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Remaining { get; set; }

        /// <summary>True from just before the delivery that carries the keys.</summary>
        public bool IsDelivered
        {
            get => _delivered;
            set => _delivered = value;
        }
    }

    private sealed class RefreshWait(LiveRefresh token)
    {
        public LiveRefresh Token => token;

        public int Remaining { get; set; }

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A query that is read, and read again when it may have changed: the whole table, or one subset.</summary>
    private sealed class Load(LiveSubset? subset)
    {
        /// <summary>Null for the whole table.</summary>
        public LiveSubset? Subset => subset;

        public bool IsSliced => subset is { Limit: not null } or { Offset: not null };

        public bool IsWanted;
        public bool IsRunning;
        public bool IsLoaded;
        public bool IsRemoved;
        public int Failures;
        public HashSet<TKey> Keys = [];
        public List<SlotSubscriber> Subscribers { get; } = [];
        public List<(long Since, RefreshWait Wait)> Waits { get; } = [];
    }

    private sealed class SlotSubscriber(Action<IReadOnlyList<TRow>> onSnapshot, Action<Exception> onError)
    {
        public volatile bool IsGone;

        public void Next(IReadOnlyList<TRow> rows)
        {
            if (!IsGone)
            {
                onSnapshot(rows);
            }
        }

        public void Error(Exception error)
        {
            if (!IsGone)
            {
                onError(error);
            }
        }
    }

    private sealed class Observer(IObserver<SyncBatch<TRow, TKey>> target)
    {
        public volatile bool IsGone;

        public IObserver<SyncBatch<TRow, TKey>> Target => target;
    }

    // ---- ILiveSync --------------------------------------------------------------------------------------------------

    public IObservable<SyncBatch<TRow, TKey>> Batches { get; }

    public bool IsTerminated { get; private set; }

    private bool KeepsAllRows => _settings.Mode != LiveSyncMode.OnDemand;

    private IDisposable Subscribe(IObserver<SyncBatch<TRow, TKey>> target)
    {
        var observer = new Observer(target);
        var connects = false;
        lock (_gate)
        {
            if (_isDisposed || IsTerminated)
            {
                _outbox.Enqueue(target.OnCompleted);
            }
            else
            {
                if (_connected is null)
                {
                    connects = true;
                    _connected = new CancellationTokenSource();
                    if (KeepsAllRows)
                    {
                        _full = new Load(null) { IsWanted = true };
                        foreach (var seeded in _seed ?? [])
                        {
                            // Older than anything read from now on.
                            _states[_settings.Table.KeySelector(seeded.Row)] = new KeyState { IsKnown = true, Exists = true, Row = seeded.Row };
                        }
                    }

                    _grace = _session.Time.CreateTimer(_ => EndGrace(), null, _session.Options.RealtimeGracePeriod, Timeout.InfiniteTimeSpan);
                    if (_settings.PollInterval is { } interval)
                    {
                        _resync = _session.Time.CreateTimer(_ => ReadEverything(), null, interval, interval);
                    }
                }

                _observers.Add(observer);

                // On demand there is no "whole table" to be behind on, so the stream itself is caught up from the start.
                var first = KeepsAllRows
                    ? new SyncBatch<TRow, TKey>(AllRows(), [], IsReset: true, IsSynced: _full!.IsLoaded)
                    : new SyncBatch<TRow, TKey>([], [], IsReset: true, IsSynced: true);
                _outbox.Enqueue(() => Send(observer, first));
            }
        }

        if (connects)
        {
            _session.TokenChanged += UseToken;
            var subscription = _session.Realtime.Subscribe(_settings.Table.Schema, _settings.Table.Name, this);
            lock (_gate)
            {
                _subscription = subscription;
            }
        }

        Deliver();
        return Disposable.Create(() => Unsubscribe(observer));
    }

    private void Unsubscribe(Observer observer)
    {
        observer.IsGone = true;
        var isLast = false;
        lock (_gate)
        {
            isLast = _observers.Remove(observer) && _observers.Count == 0;
        }

        if (isLast)
        {
            Disconnect(new ObjectDisposedException(nameof(SupabaseLiveSync<TRow, TKey>), "The table stopped reading from Supabase."));
        }
    }

    private void Disconnect(Exception reason)
    {
        CancellationTokenSource? connected;
        IDisposable? subscription;
        var waits = new List<TaskCompletionSource>();
        lock (_gate)
        {
            connected = _connected;
            subscription = _subscription;
            _connected = null;
            _subscription = null;
            _grace?.Dispose();
            _resync?.Dispose();
            _grace = _resync = null;
            _isLive = _graceOver = false;
            _token = null;
            _reads = 0;
            _epoch++;
            FailWaits(waits);
            _states.Clear();
            _stale.Clear();
            _full?.IsRemoved = true;
            _full = null;
            foreach (var slot in _slots.Values)
            {
                slot.IsLoaded = PostgrestFilter.IsAlwaysEmpty(slot.Subset!);
                slot.IsWanted = true;
                slot.Keys = [];
            }
        }

        _session.TokenChanged -= UseToken;
        subscription?.Dispose();
        connected?.Cancel();
        foreach (var wait in waits)
        {
            Fail(wait, reason);
        }
    }

    public ValueTask DisposeAsync()
    {
        List<Observer> observers;
        lock (_gate)
        {
            if (_isDisposed)
            {
                return ValueTask.CompletedTask;
            }

            _isDisposed = true;
            IsTerminated = true;
            observers = [.. _observers];
            _observers.Clear();
            foreach (var observer in observers)
            {
                _outbox.Enqueue(() => Complete(observer, null));
            }
        }

        Disconnect(new ObjectDisposedException(nameof(SupabaseLiveSync<TRow, TKey>), "The table stopped reading from Supabase."));
        Deliver();
        return ValueTask.CompletedTask;
    }

    /// <summary>The rows for a prerendered page to hand over. There is no position to resume from: the page reads again.</summary>
    public LiveSeed<TRow>? CreateSeed()
    {
        lock (_gate)
        {
            return _full is { IsLoaded: true }
                ? new LiveSeed<TRow>(string.Empty, null, [.. AllRows().Select(row => new LiveSeedRow<TRow>(string.Join('/', _settings.Table.Contract.FormatKey(_settings.Table.KeySelector(row))), row))])
                : null;
        }
    }

    // ---- ILiveSubsetLoader ------------------------------------------------------------------------------------------

    void IColumnAwareSubsetLoader<TRow>.SetColumnResolver(LiveColumnResolver<TRow> resolver)
    {
        lock (_gate)
        {
            _columns = resolver;
        }
    }

    public IDisposable SubscribeSubset(LiveSubset subset, Action<IReadOnlyList<TRow>> onSnapshot, Action<Exception> onError)
    {
        var subscriber = new SlotSubscriber(onSnapshot, onError);
        Load? slot;
        lock (_gate)
        {
            if (!_slots.TryGetValue(subset, out slot))
            {
                slot = new Load(subset) { IsWanted = true, IsLoaded = PostgrestFilter.IsAlwaysEmpty(subset) };
                _slots.Add(subset, slot);
            }

            slot.Subscribers.Add(subscriber);
            if (slot.IsLoaded)
            {
                var rows = SlotRows(slot);
                _outbox.Enqueue(() => subscriber.Next(rows));
            }
        }

        Start(slot);
        Deliver();
        return Disposable.Create(() =>
        {
            subscriber.IsGone = true;
            lock (_gate)
            {
                if (slot.Subscribers.Remove(subscriber) && slot.Subscribers.Count == 0)
                {
                    slot.IsRemoved = true;
                    _slots.Remove(subset);
                    _pruneWanted = true;
                    Prune();
                }
            }
        });
    }

    // ---- fences -----------------------------------------------------------------------------------------------------

    public Task WaitForTxAsync(LiveRefresh token, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        var wait = new RefreshWait(token);
        List<Load> loads;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed || IsTerminated, this);
            var now = PostgrestClock.Next();
            loads = Loads();
            foreach (var load in loads)
            {
                if (load.Subset is { } subset && PostgrestFilter.IsAlwaysEmpty(subset))
                {
                    continue;
                }

                load.IsWanted = true;
                load.Waits.Add((now, wait));
                wait.Remaining++;
            }

            if (wait.Remaining == 0)
            {
                token.IsDelivered = true;
                return Task.CompletedTask;
            }
        }

        loads.ForEach(Start);
        return wait.Done.Task.WaitAsync(timeout, _session.Time, cancellationToken);
    }

    public bool IsDeliveringOrSeen(LiveRefresh token) => token.IsDelivered;

    // ---- writes -----------------------------------------------------------------------------------------------------

    public TimeProvider Time => _session.Time;

    public Func<TRow, TKey> KeySelector => _settings.Table.KeySelector;

    public PostgrestTable<TRow, TKey> Table => _settings.Table;

    /// <summary>Rows are shared with everyone, so only what the API key alone can read may enter them.</summary>
    public bool IsPublic => _settings.IsPublic;

    public object? BeginHandler() => new SupabaseWriteStart(PostgrestClock.Next(), Subject);

    /// <summary>
    /// A handler's rows are shown if they are newer than what is held. Rows from elsewhere say neither when they were
    /// read nor by whom, so they are read again.
    /// </summary>
    public ILiveDirectWrite Prepare(IReadOnlyList<LiveWrite<TRow, TKey>> writes, object? origin, bool isAwaited) =>
        new SupabaseDirectWrite<TRow, TKey>(this, origin is SupabaseWriteStart start
            ? new(writes, true, start.Subject, start.At, PostgrestClock.Next(), null)
            : SupabaseWrites.Sent<TRow, TKey>.Unread(null, null, writes));

    /// <summary>
    /// Holds back re-reads of <paramref name="keys"/> while a write to them is under way: its echo usually arrives before
    /// its response, and the response then settles it. Dispose when the response is applied.
    /// </summary>
    public IDisposable BeginWrite(IReadOnlyCollection<TKey> keys)
    {
        lock (_gate)
        {
            foreach (var key in keys)
            {
                State(key).Writes++;
            }
        }

        return Disposable.Create(() =>
        {
            lock (_gate)
            {
                foreach (var key in keys)
                {
                    if (_states.TryGetValue(key, out var state) && state.Writes > 0)
                    {
                        state.Writes--;
                    }
                }

                _pruneWanted = true;
                Prune();
            }

            StartReadingKeys();
        });
    }

    /// <summary>
    /// Applies what a write's response showed: at once in the usual case, and after a read by key when the response can't be ordered against what is held.
    /// </summary>
    /// <param name="subject">Who made the write, or null when that isn't known.</param>
    /// <param name="writes">The rows returned and the keys deleted.</param>
    /// <param name="start">When the request was sent.</param>
    /// <param name="end">When it was answered.</param>
    /// <param name="ticket">Done when the rows, or newer ones, have been delivered.</param>
    public void ApplyWrite(string? subject, IReadOnlyList<LiveWrite<TRow, TKey>> writes, long start, long end, Ticket ticket)
    {
        Update(() =>
        {
            ThrowIfAnotherUser(subject);
            foreach (var write in writes)
            {
                Observe(write.Key, write.Exists, write.Row, start, end);
                Await(write.Key, ticket);
            }

            SettleIfDone(ticket);
        });
        StartReadingKeys();
    }

    /// <summary>Reads <paramref name="keys"/> again, because something may have changed them.</summary>
    public void ReadAgain(IEnumerable<TKey> keys, Ticket ticket)
    {
        Update(() =>
        {
            var now = PostgrestClock.Next();
            foreach (var key in keys)
            {
                RequireRead(key, State(key), now);
                Await(key, ticket);
            }

            SettleIfDone(ticket);
        });
        StartReadingKeys();
    }

    /// <summary>Reads <paramref name="keys"/> again without waiting for it.</summary>
    public void ReadAgain(IEnumerable<TKey> keys) => ReadAgain(keys, new Ticket());

    /// <summary>
    /// Shows a write the server accepted although reading it back failed. The key stays marked, so the next read that
    /// succeeds replaces it.
    /// </summary>
    public void KeepAccepted(string? subject, IReadOnlyList<LiveWrite<TRow, TKey>> writes) => Update(() =>
    {
        ThrowIfAnotherUser(subject);
        foreach (var write in writes)
        {
            var state = State(write.Key);
            Hold(write.Key, state, write.Exists, write.Row, state.Start, state.End, isNews: true);
            RequireRead(write.Key, state, PostgrestClock.Next());
            _publish.Add(write.Key);
        }
    });

    /// <summary>Who the rows were read as, or null when nothing was read yet.</summary>
    public string? Subject
    {
        get
        {
            lock (_gate)
            {
                return _token?.Subject;
            }
        }
    }

    public bool Contains(TKey key)
    {
        lock (_gate)
        {
            return _states.TryGetValue(key, out var state) && state is { IsKnown: true, Exists: true };
        }
    }

    // ---- IRealtimeSink ----------------------------------------------------------------------------------------------

    void IRealtimeSink.OnLive()
    {
        lock (_gate)
        {
            _isLive = true;
        }

        ReadEverything();
    }

    void IRealtimeSink.OnDown()
    {
        lock (_gate)
        {
            if (!_isLive || _connected is null)
            {
                return;
            }

            _isLive = false;
            _graceOver = false;
            _grace?.Change(_session.Options.RealtimeGracePeriod, Timeout.InfiniteTimeSpan);
        }
    }

    void IRealtimeSink.OnRefused(SupabaseException error)
    {
        lock (_gate)
        {
            if (_connected is null)
            {
                return;
            }

            if (!Loads().Exists(load => load.IsLoaded))
            {
                Terminate(error);
            }
            else
            {
                _graceOver = true;
                SupabaseLog.SubscriptionRefused(_session.Log, $"{_settings.Table.Schema}.{_settings.Table.Name}", error);
            }
        }

        StartAll();
        Deliver();
    }

    void IRealtimeSink.OnChange(JsonElement data)
    {
        var type = data.TryGetProperty("type", out var typeJson) ? typeJson.GetString() : null;
        data.TryGetProperty("record", out var record);
        data.TryGetProperty("old_record", out var old);
        var hasErrors = data.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0;
        var contract = _settings.Table.Contract;
        var hasOld = contract.TryReadKey(old, out var oldKey);
        if (type == "DELETE")
        {
            if (hasOld)
            {
                Update(() => OnEvent(oldKey, isDelete: true, hasRow: false, default));
                StartReadingKeys();
            }
            else
            {
                // Which row it was is unknown, so any of them may be gone.
                ReadEverything();
            }

            return;
        }

        if (!contract.TryReadKey(record, out var key))
        {
            ReadEverything();
            return;
        }

        var isComplete = false;
        var row = hasErrors ? default : contract.TryReadEventRow(record, out isComplete);
        Update(() =>
        {
            if (hasOld && !EqualityComparer<TKey>.Default.Equals(oldKey, key))
            {
                // The key itself was updated: the old one is gone.
                OnEvent(oldKey, isDelete: true, hasRow: false, default);
            }

            OnEvent(key, isDelete: false, isComplete, row);
        });
        StartReadingKeys();
    }

    private void OnEvent(TKey key, bool isDelete, bool hasRow, TRow? row)
    {
        foreach (var slot in _slots.Values)
        {
            // A row in front of the page isn't held, and its coming or going shifts the page.
            if (slot.Subset!.Offset is not null)
            {
                Want(slot);
            }
        }

        _states.TryGetValue(key, out var state);
        var isHeld = state is { IsKnown: true, Exists: true } || state is { Writes: > 0 };
        var isWanted = isHeld || (!isDelete && (KeepsAllRows || !hasRow || _slots.Values.Any(slot => Matches(slot, row!))));
        if (!isWanted && _reads == 0 && state is null)
        {
            return;
        }

        // Even a row that nobody wants is noted while a read is under way: the read may show it as it was before.
        var now = PostgrestClock.Next();
        state = State(key);
        state.EventAt = now;
        state.EventIsDelete = isDelete;
        state.EventHasRow = hasRow;
        state.EventRow = row;
        if (state.IsKnown && MatchesEvent(state, state.Exists, state.Row))
        {
            // Confirmed as of now. A read that is still under way may show an older value, so it no longer counts as newer.
            state.End = Math.Max(state.End, now);
            if (!state.IsAmbiguous && state.ReadAfter != 0)
            {
                Settle(key, state);
            }
        }
        else if (isWanted || state.IsKnown)
        {
            RequireRead(key, state, now);
        }
    }

    // ---- ordering ---------------------------------------------------------------------------------------------------

    /// <summary>Weighs a response that showed <paramref name="key"/> at some moment between <paramref name="start"/> and <paramref name="end"/>.</summary>
    private void Observe(TKey key, bool exists, TRow? row, long start, long end, bool isNews = true)
    {
        var state = State(key);
        if (state.IsKnown && start < state.End)
        {
            if (end <= state.Start)
            {
                return;
            }

            if (state.Exists != exists || (exists && !_settings.Comparer.Equals(state.Row!, row!)))
            {
                // Both were current at some point and nothing says which came last.
                state.IsAmbiguous = true;
                RequireRead(key, state, PostgrestClock.Next());
                return;
            }

            start = Math.Max(start, state.Start);
            end = Math.Max(end, state.End);
        }

        Hold(key, state, exists, row, start, end, isNews);
        var needed = Math.Max(state.ReadAfter, state.EventAt);
        if (start >= needed)
        {
            Settle(key, state);
        }
        else if (!state.IsAmbiguous && MatchesEvent(state, exists, row))
        {
            state.End = Math.Max(state.End, state.EventAt);
            if (state.ReadAfter <= state.EventAt)
            {
                Settle(key, state);
            }
        }
        else
        {
            RequireRead(key, state, needed);
        }
    }

    private bool MatchesEvent(KeyState state, bool exists, TRow? row) =>
        state.EventAt != 0
        && (state.EventIsDelete
            ? !exists
            : exists && state.EventHasRow && _settings.Comparer.Equals(state.EventRow!, row!));

    private void Hold(TKey key, KeyState state, bool exists, TRow? row, long start, long end, bool isNews)
    {
        var isSame = state.IsKnown && state.Exists == exists && (!exists || _settings.Comparer.Equals(state.Row!, row!));
        var wasKnown = state.IsKnown;
        state.IsKnown = true;
        state.Exists = exists;
        state.Row = isSame ? state.Row : row;
        state.Start = start;
        state.End = end;
        if (!isSame && (wasKnown || isNews) && (exists || wasKnown))
        {
            _publish.Add(key);
            _moved.Add(key);
        }
    }

    private void RequireRead(TKey key, KeyState state, long since)
    {
        state.ReadAfter = Math.Max(state.ReadAfter, since);
        _stale.Add(key);
    }

    private void Settle(TKey key, KeyState state)
    {
        state.ReadAfter = 0;
        state.IsAmbiguous = false;
        _stale.Remove(key);
        if (state.Tickets is { } tickets)
        {
            state.Tickets = null;
            _publish.Add(key);
            foreach (var ticket in tickets)
            {
                ticket.Remaining--;
                SettleIfDone(ticket);
            }
        }
    }

    private void Await(TKey key, Ticket ticket)
    {
        _publish.Add(key);
        var state = State(key);
        if (state.ReadAfter != 0)
        {
            ticket.Remaining++;
            (state.Tickets ??= []).Add(ticket);
        }
    }

    private void SettleIfDone(Ticket ticket)
    {
        if (ticket.Remaining == 0 && !_settled.Contains(ticket))
        {
            _settled.Add(ticket);
        }
    }

    private KeyState State(TKey key)
    {
        if (!_states.TryGetValue(key, out var state))
        {
            _states.Add(key, state = new KeyState());
        }

        return state;
    }

    private bool TryRow(TKey key, [MaybeNullWhen(false)] out TRow row)
    {
        var exists = _states.TryGetValue(key, out var state) && state is { IsKnown: true, Exists: true };
        row = exists ? state!.Row : default;
        return exists;
    }

    private List<TRow> SlotRows(Load slot)
    {
        var rows = new List<TRow>(slot.Keys.Count);
        foreach (var key in slot.Keys)
        {
            if (TryRow(key, out var row))
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    private List<TRow> AllRows() => [.. _states.Values.Where(static s => s is { IsKnown: true, Exists: true }).Select(static s => s.Row!)];

    private bool Matches(Load slot, TRow row) =>
        slot.Subset?.Where is not { } where || LiveSubsetEvaluator.EvaluateNode(row, where, _columns);

    // ---- reading ----------------------------------------------------------------------------------------------------

    private List<Load> Loads() => _full is null ? [.. _slots.Values] : [_full, .. _slots.Values];

    private void Want(Load load)
    {
        load.IsWanted = true;
        _toStart.Add(load);
    }

    private void EndGrace()
    {
        lock (_gate)
        {
            _graceOver = true;
        }

        StartAll();
    }

    /// <summary>Reads everything again: something may have been missed.</summary>
    private void ReadEverything()
    {
        lock (_gate)
        {
            foreach (var load in Loads())
            {
                load.IsWanted = true;
            }
        }

        StartAll();
    }

    private void StartAll()
    {
        List<Load> loads;
        lock (_gate)
        {
            loads = Loads();
        }

        loads.ForEach(Start);
        StartReadingKeys();
    }

    private void Start(Load load)
    {
        CancellationToken cancellationToken;
        lock (_gate)
        {
            if (load.IsRunning || !CanRead(load))
            {
                return;
            }

            load.IsRunning = true;
            cancellationToken = _connected!.Token;
        }

        _ = Task.Run(() => RunLoadAsync(load, cancellationToken), CancellationToken.None);
    }

    private bool CanRead(Load load) =>
        load is { IsWanted: true, IsRemoved: false }
        && _connected is not null
        && (_isLive || _graceOver)
        && !(load.Subset is { } subset && PostgrestFilter.IsAlwaysEmpty(subset));

    private async Task RunLoadAsync(Load load, CancellationToken cancellationToken)
    {
        while (true)
        {
            int epoch;
            LiveColumnResolver<TRow> columns;
            bool wasLive;
            var start = PostgrestClock.Next();
            lock (_gate)
            {
                if (!cancellationToken.IsCancellationRequested && !CanRead(load))
                {
                    load.IsRunning = false;
                    return;
                }

                load.IsWanted = false;
                epoch = _epoch;
                columns = _columns;
                wasLive = _isLive;
                _reads++;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var token = await _session.GetTokenAsync(cancellationToken).ConfigureAwait(false);
                UseToken(token);
                var rows = load.Subset is { } subset
                    ? await _reader.ReadSubsetAsync(subset, columns, () => wasLive && Volatile.Read(ref _isLive), token.Value, cancellationToken).ConfigureAwait(false)
                    : await _reader.ReadAllAsync(token.Value, cancellationToken).ConfigureAwait(false);
                var end = PostgrestClock.Next();
                Update(() =>
                {
                    if (epoch != _epoch)
                    {
                        // Read as another user, or for a connection that has ended.
                        load.IsWanted = true;
                        return;
                    }

                    _reads--;
                    _pruneWanted = true;
                    _failureLogged = false;
                    load.Failures = 0;
                    if (load.IsRemoved)
                    {
                        return;
                    }

                    if (load.Subset is null)
                    {
                        ApplyAll(load, rows, start, end);
                    }
                    else
                    {
                        ApplySlot(load, rows, start, end);
                    }
                });
                StartReadingKeys();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                lock (_gate)
                {
                    load.IsRunning = false;
                }

                // A new connection may have begun meanwhile and found the load still running.
                Start(load);
                return;
            }
#pragma warning disable CA1031 // Every failure is reported or retried.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (!OnLoadFailed(load, epoch, ex))
                {
                    return;
                }

                try
                {
                    await Task.Delay(Backoff(load.Failures++), _session.Time, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    /// <summary>Whether to try again.</summary>
    private bool OnLoadFailed(Load load, int epoch, Exception error)
    {
        var isFinal = error is PostgrestException { IsTransient: false } or JsonException or NotSupportedException;
        lock (_gate)
        {
            if (epoch == _epoch)
            {
                _reads--;
            }

            load.IsWanted = true;
            foreach (var (_, wait) in load.Waits)
            {
                Fail(wait.Done, error);
            }

            load.Waits.Clear();
            if (load.IsLoaded || !isFinal)
            {
                LogFailure(error);
                return true;
            }

            // Asking again would fail the same way. A subset is asked for again by the next query, or after a reconnect.
            load.IsRunning = false;
            if (load.Subset is null)
            {
                Terminate(error);
            }
            else
            {
                load.IsWanted = false;
                foreach (var subscriber in load.Subscribers)
                {
                    _outbox.Enqueue(() => subscriber.Error(error));
                }
            }
        }

        Deliver();
        return false;
    }

    private void ApplyAll(Load load, IReadOnlyList<PostgrestRead<TRow>> rows, long start, long end)
    {
        var seen = new HashSet<TKey>();
        foreach (var read in rows)
        {
            var key = _settings.Table.KeySelector(read.Row);
            seen.Add(key);
            Observe(key, true, read.Row, read.Start, read.End, isNews: load.IsLoaded);
        }

        foreach (var key in _states.Keys.ToArray())
        {
            if (!seen.Contains(key) && _states[key].IsKnown)
            {
                Observe(key, false, default, start, end);
            }
        }

        if (!load.IsLoaded)
        {
            load.IsLoaded = true;
            _resetWanted = true;
        }

        CompleteWaits(load, start);
    }

    private void ApplySlot(Load slot, IReadOnlyList<PostgrestRead<TRow>> rows, long start, long end)
    {
        // What was learned about other rows while this was being read. Weighed before the result is applied.
        var concurrent = _states
            .Where(s => s.Value.End > start || s.Value.EventAt > start || s.Value.ReadAfter > start)
            .Select(static s => s.Key)
            .ToHashSet();
        var result = new HashSet<TKey>();
        foreach (var read in rows)
        {
            var key = _settings.Table.KeySelector(read.Row);
            result.Add(key);
            Observe(key, true, read.Row, read.Start, read.End, isNews: false);
        }

        var next = new HashSet<TKey>();
        var delivered = new List<TRow>(rows.Count);
        var isUnsettled = false;
        foreach (var read in rows)
        {
            var key = _settings.Table.KeySelector(read.Row);

            // The database's idea of a match counts, unless something newer is held than what it returned. A page was then
            // cut by the older values: the row may still match, and belong elsewhere in the order.
            var isHeld = TryRow(key, out var row);
            var isSame = isHeld && _settings.Comparer.Equals(row!, read.Row);
            isUnsettled |= !isSame;
            if (isHeld && (isSame || Matches(slot, row!)) && next.Add(key))
            {
                delivered.Add(row!);
            }
        }

        foreach (var key in slot.Keys.Concat(concurrent).Distinct())
        {
            if (result.Contains(key))
            {
                continue;
            }

            var isMatch = TryRow(key, out var row) && Matches(slot, row);
            if (concurrent.Contains(key))
            {
                isUnsettled |= isMatch || slot.Keys.Contains(key);
                if (isMatch && !slot.IsSliced && next.Add(key))
                {
                    delivered.Add(row!);
                }
            }
            else if (isMatch && !slot.IsSliced)
            {
                // Held as a match, and the server no longer lists it: deleted or changed without an event.
                RequireRead(key, State(key), PostgrestClock.Next());
            }
        }

        slot.Keys = next;
        slot.IsLoaded = true;
        foreach (var subscriber in slot.Subscribers)
        {
            _outbox.Enqueue(() => subscriber.Next(delivered));
        }

        if (slot.IsSliced && isUnsettled)
        {
            // Which rows the page holds has to come from the server, and this answer may be from before the change.
            Want(slot);
        }

        _reloaded = slot;
        CompleteWaits(slot, start);
    }

    private void CompleteWaits(Load load, long start)
    {
        foreach (var (since, wait) in load.Waits)
        {
            if (since <= start && --wait.Remaining == 0)
            {
                _refreshed.Add(wait);
            }
        }

        load.Waits.RemoveAll(w => w.Since <= start);
        if (load.Waits.Count > 0)
        {
            Want(load);
        }
    }

    private void StartReadingKeys()
    {
        CancellationToken cancellationToken;
        lock (_gate)
        {
            if (_isReadingKeys || _connected is null || !_stale.Any(CanReadKey))
            {
                return;
            }

            _isReadingKeys = true;
            cancellationToken = _connected.Token;
        }

        _ = Task.Run(() => ReadKeysAsync(cancellationToken), CancellationToken.None);
    }

    private bool CanReadKey(TKey key) => _states.TryGetValue(key, out var state) && state.Writes == 0;

    /// <summary>One request at a time, so a burst of events costs one request per round trip.</summary>
    private async Task ReadKeysAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        while (true)
        {
            var keys = new List<TKey>();
            var texts = new List<string[]>();
            int epoch;
            var start = PostgrestClock.Next();
            lock (_gate)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    var characters = 0;
                    foreach (var key in _stale)
                    {
                        if (CanReadKey(key))
                        {
                            var text = _settings.Table.Contract.FormatKey(key);
                            keys.Add(key);
                            texts.Add(text);
                            characters += text.Sum(static part => part.Length);
                            if (text.Length > 1)
                            {
                                // A key of several columns is written with their names, encoded.
                                characters += _settings.Table.Contract.KeyColumns.Sum(static column => column.Length + 20);
                            }

                            if (keys.Count == KeysPerRead || characters >= KeyCharactersPerRead)
                            {
                                break;
                            }
                        }
                    }
                }

                if (keys.Count == 0)
                {
                    _isReadingKeys = false;
                    epoch = 0;
                }
                else
                {
                    epoch = _epoch;
                    _reads++;
                }
            }

            if (keys.Count == 0)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    StartReadingKeys();
                }

                return;
            }

            try
            {
                var token = await _session.GetTokenAsync(cancellationToken).ConfigureAwait(false);
                UseToken(token);
                var rows = await _reader.ReadKeysAsync(texts, token.Value, cancellationToken).ConfigureAwait(false);
                var end = PostgrestClock.Next();
                failures = 0;
                Update(() =>
                {
                    if (epoch != _epoch)
                    {
                        return;
                    }

                    _reads--;
                    _failureLogged = false;
                    var missing = keys.ToHashSet();
                    foreach (var read in rows)
                    {
                        var key = _settings.Table.KeySelector(read.Row);
                        missing.Remove(key);
                        Observe(key, true, read.Row, start, end);
                    }

                    foreach (var key in missing)
                    {
                        Observe(key, false, default, start, end);
                    }

                    _pruneWanted = true;
                });
            }
#pragma warning disable CA1031 // Every failure is reported to those who wait, and retried.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                var waiting = new List<Ticket>();
                lock (_gate)
                {
                    if (epoch == _epoch)
                    {
                        _reads--;
                        LogFailure(ex);
                    }

                    foreach (var key in keys)
                    {
                        if (_states.TryGetValue(key, out var state) && state.Tickets is { } tickets)
                        {
                            waiting.AddRange(tickets);
                            state.Tickets = null;
                        }
                    }
                }

                foreach (var ticket in waiting)
                {
                    Fail(ticket.Done, ex);
                }

                try
                {
                    await Task.Delay(Backoff(failures++), _session.Time, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    private TimeSpan Backoff(int failures) =>
        TimeSpan.FromSeconds(RetrySeconds[Math.Min(failures, RetrySeconds.Length - 1)] * (0.5 + (_session.Options.Jitter() / 2)));

    private void LogFailure(Exception error)
    {
        if (!_failureLogged && error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true, InnerException: null })
        {
            _failureLogged = true;
            LiveSetLog.RefreshFailed(_session.Log, $"{_settings.Table.Schema}.{_settings.Table.Name}", error);
        }
    }

    // ---- users ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Notes who the source now reads as. When that is someone else, every row is dropped at once, and whatever is still
    /// under way for the previous user is ignored when it arrives.
    /// </summary>
    private void UseToken(SupabaseToken token)
    {
        SupabaseToken? previous;
        var waits = new List<TaskCompletionSource>();
        lock (_gate)
        {
            previous = _token;
            if (_connected is null || token.Sequence <= (previous?.Sequence ?? -1))
            {
                return;
            }

            _token = token;
            if (previous is null || (previous.Subject == token.Subject && previous.Claims == token.Claims))
            {
                return;
            }

            if (previous.Subject != token.Subject)
            {
                _epoch++;
                _reads = 0;
                FailWaits(waits);
                var gone = _states.Where(static s => s.Value is { IsKnown: true, Exists: true }).Select(static s => s.Key).ToList();
                _states.Clear();
                _stale.Clear();
                foreach (var load in Loads())
                {
                    load.Keys = [];
                    load.IsLoaded = load.Subset is { } subset && PostgrestFilter.IsAlwaysEmpty(subset);
                }

                Broadcast(new SyncBatch<TRow, TKey>([], gone, IsReset: false, IsSynced: !KeepsAllRows));
            }
        }

        foreach (var wait in waits)
        {
            Fail(wait, new LiveContextChangedException());
        }

        Deliver();

        // The same user with other claims may see other rows too.
        ReadEverything();
    }

    private void ThrowIfAnotherUser(string? subject)
    {
        if (subject is not null && _token is { } current && current.Subject != subject)
        {
            throw new LiveContextChangedException();
        }
    }

    private static void Fail(TaskCompletionSource wait, Exception error)
    {
        wait.TrySetException(error);

        // Not every re-read has someone waiting for it. That is no unobserved failure: it was logged.
        _ = wait.Task.Exception;
    }

    private void FailWaits(List<TaskCompletionSource> waits)
    {
        foreach (var state in _states.Values)
        {
            waits.AddRange((state.Tickets ?? []).Select(static t => t.Done));
        }

        foreach (var load in Loads())
        {
            waits.AddRange(load.Waits.Select(static w => w.Wait.Done));
            load.Waits.Clear();
        }
    }

    // ---- delivery ---------------------------------------------------------------------------------------------------

    /// <summary>Changes the state and delivers what follows from it as one batch.</summary>
    private void Update(Action change)
    {
        lock (_gate)
        {
            try
            {
                change();
            }
            finally
            {
                Collect();
            }
        }

        Deliver();
        StartWanted();
    }

    private void StartWanted()
    {
        Load[] loads;
        lock (_gate)
        {
            if (_toStart.Count == 0)
            {
                return;
            }

            loads = [.. _toStart];
            _toStart.Clear();
        }

        foreach (var load in loads)
        {
            Start(load);
        }
    }

    /// <summary>Turns what <see cref="Update"/>'s change left behind into deliveries.</summary>
    private void Collect()
    {
        foreach (var key in _moved)
        {
            var exists = TryRow(key, out var row);
            foreach (var slot in _slots.Values)
            {
                var isMatch = exists && Matches(slot, row!);
                if (slot.IsSliced)
                {
                    if (!ReferenceEquals(slot, _reloaded) && slot.IsLoaded && (isMatch || slot.Keys.Contains(key)))
                    {
                        Want(slot);
                    }
                }
                else if (isMatch)
                {
                    slot.Keys.Add(key);
                }
                else
                {
                    slot.Keys.Remove(key);
                }
            }
        }

        SyncBatch<TRow, TKey>? batch = null;
        var isSynced = !KeepsAllRows || _full is { IsLoaded: true };
        if (_resetWanted)
        {
            batch = new SyncBatch<TRow, TKey>(AllRows(), [], IsReset: true, IsSynced: true);
        }
        else if (_publish.Count > 0)
        {
            var upserts = new List<TRow>(_publish.Count);
            var deletes = new List<TKey>();
            foreach (var key in _publish)
            {
                if (TryRow(key, out var row))
                {
                    upserts.Add(row);
                }
                else if (_states.TryGetValue(key, out var state) && state.IsKnown)
                {
                    deletes.Add(key);
                }
            }

            if (upserts.Count + deletes.Count > 0)
            {
                batch = new SyncBatch<TRow, TKey>(upserts, deletes, IsReset: false, isSynced);
            }
        }

        if (_settled.Count > 0 || _refreshed.Count > 0)
        {
            Ticket[] settled = [.. _settled];
            RefreshWait[] refreshed = [.. _refreshed];
            _outbox.Enqueue(() =>
            {
                foreach (var ticket in settled)
                {
                    ticket.IsDelivered = true;
                }

                foreach (var wait in refreshed)
                {
                    wait.Token.IsDelivered = true;
                }
            });
            Broadcast(batch);
            _outbox.Enqueue(() =>
            {
                foreach (var ticket in settled)
                {
                    ticket.Done.TrySetResult();
                }

                foreach (var wait in refreshed)
                {
                    wait.Done.TrySetResult();
                }
            });
        }
        else
        {
            Broadcast(batch);
        }

        _publish.Clear();
        _moved.Clear();
        _settled.Clear();
        _refreshed.Clear();
        _resetWanted = false;
        _reloaded = null;
        Prune();
    }

    /// <summary>Forgets keys that no query shows and no read or write is about.</summary>
    private void Prune()
    {
        if (!_pruneWanted || _reads > 0)
        {
            return;
        }

        _pruneWanted = false;
        List<TKey>? forgotten = null;
        foreach (var (key, state) in _states)
        {
            if (state is { Writes: 0, Tickets: null, ReadAfter: 0 }
                && !(state is { IsKnown: true, Exists: true } && (KeepsAllRows || _slots.Values.Any(slot => slot.Keys.Contains(key)))))
            {
                (forgotten ??= []).Add(key);
            }
        }

        forgotten?.ForEach(key => _states.Remove(key));
    }

    private void Broadcast(SyncBatch<TRow, TKey>? batch)
    {
        if (batch is null)
        {
            return;
        }

        foreach (var observer in _observers)
        {
            _outbox.Enqueue(() => Send(observer, batch));
        }
    }

    private void Terminate(Exception error)
    {
        IsTerminated = true;
        foreach (var observer in _observers)
        {
            _outbox.Enqueue(() => Complete(observer, error));
        }
    }

    private static void Send(Observer observer, SyncBatch<TRow, TKey> batch)
    {
        if (!observer.IsGone)
        {
            observer.Target.OnNext(batch);
        }
    }

    private static void Complete(Observer observer, Exception? error)
    {
        if (observer.IsGone)
        {
            return;
        }

        observer.IsGone = true;
        if (error is null)
        {
            observer.Target.OnCompleted();
        }
        else
        {
            observer.Target.OnError(error);
        }
    }

    [SuppressMessage("Design", "CA1031", Justification = "One subscriber that throws must not keep the others from their rows.")]
    private void Deliver()
    {
        lock (_delivery)
        {
            if (_isDelivering)
            {
                // Called from inside a delivery: the loop below it sends the rest, in order.
                return;
            }

            _isDelivering = true;
            try
            {
                while (true)
                {
                    Action? next;
                    lock (_gate)
                    {
                        if (!_outbox.TryDequeue(out next))
                        {
                            return;
                        }
                    }

                    try
                    {
                        next();
                    }
                    catch (Exception ex)
                    {
                        SupabaseLog.SubscriberFailed(_session.Log, $"{_settings.Table.Schema}.{_settings.Table.Name}", ex);
                    }
                }
            }
            finally
            {
                _isDelivering = false;
            }
        }
    }
}
