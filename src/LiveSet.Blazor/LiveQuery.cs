using System.Collections;
using System.Diagnostics;
using System.Globalization;
using LiveSet.Blazor.Internal;

namespace LiveSet.Blazor;

/// <summary>
/// The live result of a query pipeline, kept up to date on the component's renderer (spec §8.1). Created by
/// <see cref="LiveComponentBase.LiveQuery{TInput, TView, TKey}(TInput, Func{TInput, IObservable{DynamicData.IChangeSet{TView, TKey}}}, IComparer{TView}?, IEqualityComparer{TView}?, string?, string, int, string?, string?, string?, string?)"/>
/// or <see cref="LiveBinder"/>.
/// </summary>
/// <remarks>
/// The query is a list of its current rows, so <c>@foreach (var row in query)</c> and LINQ work on it directly. To pass
/// rows to a component that compares its parameters by reference (a grid's items, say), pass <see cref="Items"/>: it is a
/// new instance whenever the rows change, whereas the query stays the same object.
/// </remarks>
/// <typeparam name="TView">The row or view type the pipeline produces.</typeparam>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
#pragma warning disable CA1710 // A query that can be read as a list, not a collection type.
public abstract class LiveQuery<TView> : IReadOnlyList<TView>
#pragma warning restore CA1710
    where TView : notnull
{
    private protected LiveQuery()
    {
    }

    // The last snapshot built: building one is left to the app, so looking doesn't change what it does.
    private string DebuggerDisplay => string.Create(
        CultureInfo.InvariantCulture, $"{_items.Count}{(_itemsStale ? "+ changes" : "")} rows{(IsLoading ? ", loading" : "")}{(Error is { } error ? $", {error.GetType().Name}: {error.Message}" : "")}");

    private readonly Lock _itemsGate = new();
    private IReadOnlyList<TView> _items = Array.Empty<TView>();
    private long _itemsVersion;
    private bool _itemsStale;

    /// <summary>
    /// The current rows: an immutable snapshot, replaced (never mutated) on the renderer's dispatcher, so
    /// <c>@foreach (var item in query.Items)</c> is safe while background changes arrive. Ordered by the query's
    /// <c>order</c> comparer; without one the order is unspecified but stable for unchanged rows.
    /// </summary>
    /// <remarks>
    /// The snapshot is built on first read after a change (O(rows)), not on every change, so several changes before a
    /// render cost one build, as in TanStack DB's <c>useLiveQuery</c>. Repeated reads return the same instance until the
    /// dispatcher applies the next change.
    /// </remarks>
    public IReadOnlyList<TView> Items
    {
        get
        {
            long version;
            lock (_itemsGate)
            {
                if (!_itemsStale)
                {
                    return _items;
                }

                version = _itemsVersion;
            }

            var built = Materialize();
            lock (_itemsGate)
            {
                if (_itemsVersion == version)
                {
                    _items = built;
                    _itemsStale = false;
                    return _items;
                }

                return _itemsStale ? built : _items;
            }
        }

        private protected set
        {
            lock (_itemsGate)
            {
                _itemsVersion++;
                _items = value;
                _itemsStale = false;
            }
        }
    }

    /// <summary>The number of rows in <see cref="Items"/>.</summary>
    public int Count => Items.Count;

    /// <summary>The row at <paramref name="index"/> in <see cref="Items"/>.</summary>
    public TView this[int index] => Items[index];

    /// <summary>Enumerates <see cref="Items"/> as it is now; later changes don't affect the enumeration.</summary>
    public IEnumerator<TView> GetEnumerator() => Items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The pipeline's error, or else the first error reported by a <c>waitFor</c> table, or <see langword="null"/>.</summary>
    public Exception? Error { get; private protected set; }

    /// <summary>
    /// <see langword="true"/> until every table or on-demand subset the query reads has loaded once (it clears for empty
    /// tables too, because it follows their status rather than the rows). Once cleared it stays cleared until
    /// <c>input</c> changes, which starts a new query: a <see cref="ReactiveVar{T}"/> parameter keeps the old rows
    /// while the new ones load, without setting it. Queries built from a raw change stream follow the tables in
    /// <c>waitFor</c>, and are never loading without it: a pipeline alone can't tell an empty source from one loading.
    /// </summary>
    public bool IsLoading { get; private protected set; }

    /// <summary>
    /// Completes when <see cref="IsLoading"/> clears, an <see cref="Error"/> arrives, the query is disposed or
    /// <paramref name="cancellationToken"/> is cancelled. Never throws for stream errors or cancellation. Await it in
    /// <c>OnInitializedAsync</c> to prerender (and seed, spec §8.3) synced content.
    /// </summary>
    public abstract Task WaitForLoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Marks <see cref="Items"/> for a rebuild on its next read. Called on the dispatcher.</summary>
    private protected void InvalidateItems()
    {
        lock (_itemsGate)
        {
            _itemsVersion++;
            _itemsStale = true;
        }
    }

    /// <summary>Builds the snapshot for <see cref="Items"/>.</summary>
    private protected virtual IReadOnlyList<TView> Materialize() => _items;
}

/// <summary>The value of an <see cref="IObservable{T}"/>, kept up to date on the component's renderer (spec §8.1).</summary>
/// <typeparam name="T">The value type.</typeparam>
[DebuggerDisplay("{Value}")]
public abstract class LiveValue<T>
{
    private protected LiveValue(T initial) => Value = initial;

    /// <summary>The latest value, or the initial value until the source emits.</summary>
    public T Value { get; private protected set; }

    /// <summary>True once the source has emitted a value.</summary>
    public bool HasValue { get; private protected set; }

    /// <summary><see langword="true"/> until the source has emitted a value or failed.</summary>
    public bool IsLoading => !HasValue && Error is null;

    /// <summary>The error that ended the source, or <see langword="null"/>.</summary>
    public Exception? Error { get; private protected set; }

    /// <summary>Returns <see cref="Value"/>.</summary>
    public override string? ToString() => Value?.ToString();
}

/// <summary>A query's binding: maintains the rows off the render thread and swaps snapshots on the dispatcher.</summary>
internal sealed class LiveQueryBinding<TView, TKey> : LiveQuery<TView>, ILiveBindingHolder
    where TView : notnull
    where TKey : notnull
{
    private readonly Binding _binding;

    public LiveQueryBinding(
        Func<IObservable<DynamicData.IChangeSet<TView, TKey>>> pipeline,
        IReadOnlyList<ILiveStatus>? waitFor,
        IComparer<TView>? order,
        IEqualityComparer<TView>? comparer,
        object? dependencies,
        Func<Action, Task> dispatch,
        Action changed,
        int? limit = null,
        IObservable<IComparer<TView>?>? orderChanges = null)
    {
        if (limit is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "The query limit must be positive.");
        }

        _binding = new Binding(this, pipeline, waitFor, order, comparer, dependencies, dispatch, changed, limit, orderChanges);
        IsLoading = waitFor is { Count: > 0 };
    }

    LiveBinding ILiveBindingHolder.Binding => _binding;

    public void Dispose() => _binding.Dispose();

    public override Task WaitForLoadAsync(CancellationToken cancellationToken = default) =>
        _binding.WaitForLoadAsync(cancellationToken);

    private protected override IReadOnlyList<TView> Materialize() => _binding.Materialize();

    private sealed class Binding(
        LiveQueryBinding<TView, TKey> owner,
        Func<IObservable<DynamicData.IChangeSet<TView, TKey>>> pipeline,
        IReadOnlyList<ILiveStatus>? waitFor,
        IComparer<TView>? initialOrder,
        IEqualityComparer<TView>? comparer,
        object? dependencies,
        Func<Action, Task> dispatch,
        Action changed,
        int? limit,
        IObservable<IComparer<TView>?>? orderChanges) : LiveBinding(dependencies, dispatch, changed)
    {
        private readonly ILiveStatus[] _waitFor = waitFor is null ? [] : [.. waitFor];
        private readonly IEqualityComparer<TView> _viewComparer = comparer ?? EqualityComparer<TView>.Default;
        private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Producer-side state (guarded by Gate).
        private readonly Dictionary<TKey, TView> _rows = [];
        private readonly List<(TKey Key, TView View)> _sorted = [];
        private readonly EqualityComparer<TKey> _keyComparer = EqualityComparer<TKey>.Default;
        private IComparer<TView>? order = initialOrder;
        private bool[] _synced = [];
        private Exception?[] _tableErrors = [];
        private TView[]? _lastLimitedSlice;
        private IReadOnlyList<TView>? _pendingItems;

        // Unlimited queries: the rows changed since the last snapshot. The snapshot is built lazily by Materialize.
        private bool _rowsDirty;
        private Exception? _pipelineError;
        private bool _loadedLatched;

        public async Task WaitForLoadAsync(CancellationToken cancellationToken)
        {
            if (_loaded.Task.IsCompleted)
            {
                return;
            }

            try
            {
                await _loaded.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancelled by the caller; documented as non-throwing.
            }
        }

        protected override void Subscribe()
        {
            _synced = new bool[_waitFor.Length];
            _tableErrors = new Exception?[_waitFor.Length];
            if (_waitFor.Length == 0)
            {
                _loadedLatched = true;
            }

            for (var i = 0; i < _waitFor.Length; i++)
            {
                var index = i;
                var status = _waitFor[i] ?? throw new ArgumentException("waitFor contains a null table.", nameof(waitFor));
                Track(status.IsSyncedChanged.Subscribe(new DelegateObserver<bool>(
                    synced =>
                    {
                        lock (Gate)
                        {
                            _synced[index] = synced;
                            if (!_loadedLatched && Array.TrueForAll(_synced, s => s))
                            {
                                _loadedLatched = true;
                            }
                        }

                        Publish();
                    },
                    OnTableStreamError)));
                Track(status.ErrorChanged.Subscribe(new DelegateObserver<Exception?>(
                    error =>
                    {
                        lock (Gate)
                        {
                            _tableErrors[index] = error;
                        }

                        Publish();
                    },
                    OnTableStreamError)));
            }

            if (orderChanges is not null)
            {
                Track(orderChanges.Subscribe(new DelegateObserver<IComparer<TView>?>(OnOrderChanged, OnPipelineError)));
            }

            var source = pipeline() ?? throw new InvalidOperationException("The query pipeline factory returned null.");
            var distinct = LiveQueryExtensions.DistinctRecords(source, comparer);
            Track(distinct.Subscribe(new DelegateObserver<DynamicData.IChangeSet<TView, TKey>>(OnChanges, OnPipelineError)));
        }

        private void OnOrderChanged(IComparer<TView>? nextOrder)
        {
            var shouldPublish = false;
            lock (Gate)
            {
                if (IsDisposed || ReferenceEquals(order, nextOrder))
                {
                    return;
                }

                order = nextOrder;
                _sorted.Clear();
                if (order is not null && _rows.Count > 0)
                {
                    foreach (var (k, v) in _rows)
                    {
                        InsertSorted(k, v);
                    }
                }

                if (_rows.Count > 0)
                {
                    if (limit is { } max)
                    {
                        var slice = BuildLimitedSlice(max);
                        if (_lastLimitedSlice is null || !SliceEquals(_lastLimitedSlice, slice, _viewComparer))
                        {
                            _lastLimitedSlice = slice;
                            _pendingItems = Array.AsReadOnly(slice);
                            shouldPublish = true;
                        }
                    }
                    else
                    {
                        _rowsDirty = true;
                        shouldPublish = true;
                    }
                }
            }

            if (shouldPublish)
            {
                Publish();
            }
        }

        protected override bool ApplyPending()
        {
            IReadOnlyList<TView>? items;
            Exception? error;
            bool loading;
            bool rowsDirty;
            lock (Gate)
            {
                items = _pendingItems;
                _pendingItems = null;
                rowsDirty = _rowsDirty;
                _rowsDirty = false;
                error = _pipelineError ?? FirstError(_tableErrors);
                loading = !_loadedLatched;
            }

            var changed = false;
            if (items is not null)
            {
                owner.Items = items;
                changed = true;
            }
            else if (rowsDirty)
            {
                owner.InvalidateItems();
                changed = true;
            }

            if (!ReferenceEquals(owner.Error, error))
            {
                owner.Error = error;
                changed = true;
            }

            if (owner.IsLoading != loading)
            {
                owner.IsLoading = loading;
                changed = true;
            }

            if (!loading || error is not null)
            {
                _loaded.TrySetResult();
            }

            return changed;
        }

        protected override void OnDisposed() => _loaded.TrySetResult();

        /// <summary>Builds the unlimited snapshot from the current rows (O(rows)); called on the first read after a change.</summary>
        public System.Collections.ObjectModel.ReadOnlyCollection<TView> Materialize()
        {
            lock (Gate)
            {
                _rowsDirty = false;
                if (order is null)
                {
                    return Array.AsReadOnly(_rows.Values.ToArray());
                }

                var sorted = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_sorted);
                var items = new TView[sorted.Length];
                var target = items.AsSpan(); // one covariance check here, none per element
                for (var i = 0; i < sorted.Length; i++)
                {
                    target[i] = sorted[i].View;
                }

                return Array.AsReadOnly(items);
            }
        }

        private static Exception? FirstError(Exception?[] errors)
        {
            foreach (var error in errors)
            {
                if (error is not null)
                {
                    return error;
                }
            }

            return null;
        }

        private void OnChanges(DynamicData.IChangeSet<TView, TKey> changes)
        {
            if (changes.Count == 0)
            {
                return;
            }

            lock (Gate)
            {
                if (IsDisposed)
                {
                    return;
                }

                var touched = order is not null && changes.Count > BatchMergeThreshold
                    ? ApplyBatchSorted(changes)
                    : ApplyEach(changes);

                if (!touched)
                {
                    return;
                }

                if (limit is { } max)
                {
                    var slice = BuildLimitedSlice(max);
                    if (_lastLimitedSlice is not null && SliceEquals(_lastLimitedSlice, slice, _viewComparer))
                    {
                        return;
                    }

                    _lastLimitedSlice = slice;
                    _pendingItems = Array.AsReadOnly(slice);
                }
                else
                {
                    _rowsDirty = true;
                }
            }

            Publish();
        }

        // Above this many changes in one change set, an ordered query re-places the moved rows with one merge
        // (O(rows + k log k)) instead of one O(rows) shift per row (TanStack DB's SortedMap.restoreOrder does the same).
        private const int BatchMergeThreshold = 16;

        private bool ApplyEach(DynamicData.IChangeSet<TView, TKey> changes)
        {
            var touched = false;
            foreach (var change in changes)
            {
                switch (change.Reason)
                {
                    case DynamicData.ChangeReason.Add:
                    case DynamicData.ChangeReason.Update:
                    case DynamicData.ChangeReason.Refresh:
                        if (order is not null && _rows.TryGetValue(change.Key, out var previous))
                        {
                            // A new instance at the same sort position replaces the old one in place, so an edit
                            // doesn't move the row within its ties. The same instance (a Refresh, or a mutated
                            // object) may have changed its sort key without comparing differently to itself: re-sort.
                            var at = !IsSameInstance(previous, change.Current) && order.Compare(previous, change.Current) == 0
                                ? IndexOfSorted(change.Key, previous)
                                : -1;
                            if (at >= 0)
                            {
                                _sorted[at] = (change.Key, change.Current);
                                _rows[change.Key] = change.Current;
                                touched = true;
                                break;
                            }

                            RemoveSorted(change.Key, previous);
                        }

                        _rows[change.Key] = change.Current;
                        if (order is not null)
                        {
                            InsertSorted(change.Key, change.Current);
                        }

                        touched = true;
                        break;
                    case DynamicData.ChangeReason.Remove:
                        if (_rows.Remove(change.Key, out var removed))
                        {
                            if (order is not null)
                            {
                                RemoveSorted(change.Key, removed);
                            }

                            touched = true;
                        }

                        break;
                    default:
                        break;
                }
            }

            return touched;
        }

        /// <summary>
        /// Applies a large change set to an ordered query: rows whose sort position can't have changed are replaced in
        /// place (as in <see cref="ApplyEach"/>, so an edit keeps its place among ties), every other added, moved or
        /// removed row is taken out, and the remaining moved rows are sorted and merged back in one pass.
        /// </summary>
        private bool ApplyBatchSorted(DynamicData.IChangeSet<TView, TKey> changes)
        {
            // Moved keys and their tie-break sequence: the order in which each took its current sort position, as
            // ApplyEach would place them one at a time (each re-placed row goes after the equal rows already there).
            var moved = new Dictionary<TKey, int>(_keyComparer);
            var nextSeq = 0;
            var touched = false;
            foreach (var change in changes)
            {
                switch (change.Reason)
                {
                    case DynamicData.ChangeReason.Add:
                    case DynamicData.ChangeReason.Update:
                    case DynamicData.ChangeReason.Refresh:
                        var hasPrevious = _rows.TryGetValue(change.Key, out var previous);
                        var keepsPlace = hasPrevious
                            && !IsSameInstance(previous!, change.Current)
                            && order!.Compare(previous!, change.Current) == 0;
                        if (moved.ContainsKey(change.Key))
                        {
                            // Already re-placed in this change set: an edit that keeps the sort key keeps the staged
                            // place among ties; anything else (another sort key, or re-added after a remove) goes last.
                            if (!keepsPlace)
                            {
                                moved[change.Key] = nextSeq++;
                            }

                            _rows[change.Key] = change.Current;
                            touched = true;
                            break;
                        }

                        if (keepsPlace)
                        {
                            var at = IndexOfSorted(change.Key, previous!);
                            if (at >= 0)
                            {
                                _sorted[at] = (change.Key, change.Current);
                                _rows[change.Key] = change.Current;
                                touched = true;
                                break;
                            }
                        }

                        _rows[change.Key] = change.Current;
                        moved[change.Key] = nextSeq++;
                        touched = true;
                        break;
                    case DynamicData.ChangeReason.Remove:
                        if (_rows.Remove(change.Key))
                        {
                            moved[change.Key] = nextSeq++;
                            touched = true;
                        }

                        break;
                    default:
                        break;
                }
            }

            if (moved.Count == 0)
            {
                return touched;
            }

            // Incoming rows in sort order; ties keep change-set order (stable), after existing equal rows.
            var incoming = new List<(TKey Key, TView View, int Seq)>(moved.Count);
            foreach (var (key, seq) in moved)
            {
                if (_rows.TryGetValue(key, out var view))
                {
                    incoming.Add((key, view, seq));
                }
            }

            incoming.Sort((a, b) =>
            {
                var c = order!.Compare(a.View, b.View);
                return c != 0 ? c : a.Seq.CompareTo(b.Seq);
            });

            var kept = _sorted.FindAll(e => !moved.ContainsKey(e.Key));
            _sorted.Clear();
            _sorted.Capacity = Math.Max(_sorted.Capacity, kept.Count + incoming.Count);
            var from = 0;
            foreach (var (key, view, _) in incoming)
            {
                // Upper bound in the kept rows from the current position: equal kept rows stay first.
                int lo = from, hi = kept.Count;
                while (lo < hi)
                {
                    var mid = lo + ((hi - lo) / 2);
                    if (order!.Compare(kept[mid].View, view) <= 0)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                _sorted.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(kept)[from..lo]);
                _sorted.Add((key, view));
                from = lo;
            }

            _sorted.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(kept)[from..]);
            return true;
        }

        private TView[] BuildLimitedSlice(int max)
        {
            if (order is null)
            {
                return _rows.Values.Take(max).ToArray();
            }

            var count = Math.Min(max, _sorted.Count);
            if (count == 0)
            {
                return [];
            }

            var result = new TView[count];
            for (var i = 0; i < count; i++)
            {
                result[i] = _sorted[i].View;
            }

            return result;
        }

        private static bool SliceEquals(TView[] a, TView[] b, IEqualityComparer<TView> comparer)
        {
            if (a.Length != b.Length)
            {
                return false;
            }

            for (var i = 0; i < a.Length; i++)
            {
                if (!comparer.Equals(a[i], b[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private void InsertSorted(TKey key, TView item)
        {
            // Upper bound: equal items keep arrival order.
            int lo = 0, hi = _sorted.Count;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) / 2);
                if (order!.Compare(_sorted[mid].View, item) <= 0)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            _sorted.Insert(lo, (key, item));
        }

        private void RemoveSorted(TKey key, TView item)
        {
            var index = IndexOfSorted(key, item);
            if (index >= 0)
            {
                _sorted.RemoveAt(index);
            }
        }

        /// <summary>The slot of the row under <paramref name="key"/>, whose current view is <paramref name="item"/>.</summary>
        private int IndexOfSorted(TKey key, TView item)
        {
            // Find the run of items comparing equal, then the slot by key: views can't tell rows apart (two value-equal
            // structs under different keys).
            int lo = 0, hi = _sorted.Count;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) / 2);
                if (order!.Compare(_sorted[mid].View, item) < 0)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            for (var i = lo; i < _sorted.Count && order!.Compare(_sorted[i].View, item) == 0; i++)
            {
                if (_keyComparer.Equals(_sorted[i].Key, key))
                {
                    return i;
                }
            }

            // The comparer isn't consistent for this item (it was mutated under us); fall back to a linear scan.
            for (var i = 0; i < _sorted.Count; i++)
            {
                if (_keyComparer.Equals(_sorted[i].Key, key))
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>The same object (so it may have been mutated, and comparing it to itself proves nothing).</summary>
        private static bool IsSameInstance(TView x, TView y) => !typeof(TView).IsValueType && ReferenceEquals(x, y);

        private void OnPipelineError(Exception error)
        {
            lock (Gate)
            {
                _pipelineError = error;
            }

            Publish();
        }

        private void OnTableStreamError(Exception error) => OnPipelineError(error);
    }
}
