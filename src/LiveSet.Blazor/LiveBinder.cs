using System.ComponentModel;
using System.Runtime.CompilerServices;
using DynamicData;
using LiveSet.Blazor.Internal;

namespace LiveSet.Blazor;

/// <summary>
/// The hooks of <see cref="LiveComponentBase"/> for components that can't inherit from it (spec §8.1). Construct one per
/// component with the component's <c>InvokeAsync</c> and <c>StateHasChanged</c>, call the hooks from rendering or
/// lifecycle methods, and dispose it with the component.
/// </summary>
/// <remarks>
/// <para>Each call site owns one subscription, identified by the caller's file and line, or by an explicit
/// <c>key</c> when one call site serves several queries (a fixed loop). A subscription lasts until the binder is
/// disposed or the same call site passes a different <c>input</c>, even if later renders stop calling it; for a
/// changing list, render a child component per item instead.</para>
/// <para>Rendering follows spec §8.2: results are immutable snapshots swapped on the renderer's dispatcher; a change
/// raised on the dispatcher (an event handler, a synchronously replaying source) shows in the same render; background
/// changes coalesce into one queued render; a disposed renderer is ignored. Call the hooks on the dispatcher only.</para>
/// <example>
/// <code>
/// @implements IDisposable
/// @code {
///     private LiveBinder? _live;
///     private LiveBinder Live => _live ??= new LiveBinder(InvokeAsync, StateHasChanged);
///     public void Dispose() => _live?.Dispose();
/// }
/// @foreach (var todo in Live.LiveQuery(Todos).Items) { ... }
/// </code>
/// </example>
/// </remarks>
public sealed partial class LiveBinder : IDisposable
{
    private readonly Func<Action, Task> _invokeAsync;
    private readonly Action _stateHasChanged;
    private readonly Dictionary<HookSlot, ILiveBindingHolder> _slots = [];
    private readonly Dictionary<HookSlot, IDisposable> _vars = [];
    private readonly Dictionary<ILiveStatus, StatusBinding> _statuses = new(ReferenceEqualityComparer.Instance);
    private long _mutationSeq;
    private long _settledMutationSeq;
    private bool _disposed;

    /// <summary>Creates a binder for one component.</summary>
    /// <param name="invokeAsync">The component's <c>InvokeAsync(Action)</c>.</param>
    /// <param name="stateHasChanged">The component's <c>StateHasChanged</c>.</param>
    public LiveBinder(Func<Action, Task> invokeAsync, Action stateHasChanged)
    {
        ArgumentNullException.ThrowIfNull(invokeAsync);
        ArgumentNullException.ThrowIfNull(stateHasChanged);
        _invokeAsync = invokeAsync;
        _stateHasChanged = stateHasChanged;
    }

    /// <summary>Active subscriptions (query, row, value and status bindings). For diagnostics and tests.</summary>
    public int ActiveBindings => _slots.Count + _statuses.Count;

    internal const string QueryNeedsLambda =
        "Pass what the query uses, then a static lambda that builds it: LiveQuery(Todos, static todos => todos.Where(...)), or LiveQuery((Todos, projectId), static x => x.Todos.Where(t => t.ProjectId == x.projectId)). The query is rebuilt when an input changes.";

    internal const string ValueNeedsInput =
        "Pass what the value uses, then a static lambda that builds it: LiveValue(Todos, static todos => todos.Connect().Count(), 0). The value is rebuilt when an input changes.";

    /// <summary>The error from the most recent faulted mutation passed to <see cref="TrackMutation"/>, or <see langword="null"/>.</summary>
    public Exception? MutationError { get; private set; }

    /// <summary>Clears <see cref="MutationError"/> and ignores completions from earlier in-flight mutations.</summary>
    public void ClearMutationError()
    {
        _settledMutationSeq = ++_mutationSeq;
        MutationError = null;
    }

    /// <summary>
    /// Binds all visible rows of <paramref name="table"/> directly, tracking <paramref name="table"/>'s loading and
    /// error status automatically.
    /// </summary>
    public LiveQuery<TRow> LiveQuery<TRow, TKey>(
        ILiveTable<TRow, TKey> table,
        IComparer<TRow>? order = null,
        int? limit = null,
        IEqualityComparer<TRow>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(table))] string? callerTable = null,
        [CallerArgumentExpression(nameof(order))] string? callerOrder = null,
        [CallerArgumentExpression(nameof(limit))] string? callerLimit = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        object bindingDeps = (table, limit);
        return Bind<LiveQueryBinding<TRow, TKey>>(
            new HookSlot(typeof(LiveQueryBinding<TRow, TKey>), key, callerFile, callerLine, callerTable, callerOrder, callerLimit, callerComparer),
            bindingDeps,
            () =>
            {
                if (table is ILiveSubsetTable<TRow, TKey> { SyncMode: not LiveSyncMode.Eager })
                {
                    var q = order is null && limit is { } max ? table.Take(max) : table.Query();
                    return new LiveQueryBinding<TRow, TKey>(() => q.Changes, q.Sources, order, comparer, bindingDeps, _invokeAsync, _stateHasChanged, limit);
                }

                return new LiveQueryBinding<TRow, TKey>(table.Connect, [table], order, comparer, bindingDeps, _invokeAsync, _stateHasChanged, limit);
            });
    }

    /// <summary>
    /// Binds all visible rows of the table that <paramref name="query"/> returns, for rows whose
    /// <paramref name="order"/> or <paramref name="limit"/> depends on <paramref name="input"/>. Otherwise use
    /// <c>LiveQuery(Todos)</c>.
    /// </summary>
    public LiveQuery<TRow> LiveQuery<TInput, TRow, TKey>(
        TInput input,
        Func<TInput, ILiveTable<TRow, TKey>> query,
        IComparer<TRow>? order = null,
        int? limit = null,
        IEqualityComparer<TRow>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(input))] string? callerInput = null,
        [CallerArgumentExpression(nameof(query))] string? callerQuery = null,
        [CallerArgumentExpression(nameof(order))] string? callerOrder = null,
        [CallerArgumentExpression(nameof(limit))] string? callerLimit = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(query);
        return LiveQuery(
            input,
            input =>
            {
                var source = query(input) ?? throw new InvalidOperationException("The query factory returned null.");
                return order is null && limit is { } max && source is ILiveSubsetTable<TRow, TKey> { SyncMode: not LiveSyncMode.Eager }
                    ? source.Take(max)
                    : source.Query();
            },
            order, limit, comparer, key, callerFile, callerLine, callerInput, callerQuery, callerOrder, callerLimit, callerComparer);
    }

    /// <summary>Not available: pass what the query uses first, <c>LiveQuery(Todos, static todos =&gt; todos.Where(...))</c>.</summary>
    [Obsolete(QueryNeedsLambda, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public LiveQuery<TRow> LiveQuery<TRow, TKey>(
        Func<IObservable<IChangeSet<TRow, TKey>>> query,
        object? order = null,
        object? limit = null,
        IReadOnlyList<ILiveStatus>? waitFor = null,
        object? comparer = null,
        string? key = null)
        where TRow : notnull
        where TKey : notnull =>
        throw new NotSupportedException(QueryNeedsLambda);

    /// <summary>Not available: pass what the value uses first, <c>LiveValue(Todos, static todos =&gt; ..., 0)</c>.</summary>
    [Obsolete(ValueNeedsInput, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public LiveValue<T> LiveValue<T>(Func<IObservable<T>> value, T initial, string? key = null) =>
        throw new NotSupportedException(ValueNeedsInput);

    /// <summary>Not available: a query has to be built by a lambda, <c>LiveQuery(Todos, static todos =&gt; todos.Where(...))</c>.</summary>
    [Obsolete(QueryNeedsLambda, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public LiveQuery<TRow> LiveQuery<TRow, TKey>(
        IObservable<IChangeSet<TRow, TKey>> query,
        IComparer<TRow>? order = null,
        int? limit = null,
        IEqualityComparer<TRow>? comparer = null,
        string? key = null)
        where TRow : notnull
        where TKey : notnull =>
        throw new NotSupportedException(QueryNeedsLambda);

    /// <summary>
    /// Binds a source-tracked <see cref="LiveStream{T, TKey}"/> query (built with <c>Where</c>, <c>Select</c>,
    /// <c>LeftJoin</c>, <c>InnerJoin</c> or <c>Query()</c>), automatically wiring <see cref="LiveQuery{TView}.IsLoading"/>
    /// and <see cref="LiveQuery{TView}.Error"/> to every table the query touches.
    /// </summary>
    /// <param name="input">Everything the query uses: a table, or a tuple such as <c>(Todos, projectId, _search)</c>. When a
    /// later call passes a different input (<see cref="object.Equals(object?, object?)"/>), the query starts over. A
    /// <see cref="ReactiveVar{T}"/> in it updates the running query instead. Pass values, not an object that is changed in place
    /// or a new list on every render.</param>
    /// <param name="query">A <c>static</c> lambda that builds the query from <paramref name="input"/>.</param>
    /// <param name="order">Orders <see cref="LiveQuery{TView}.Items"/>. Read when the query is built, so what it depends on belongs in <paramref name="input"/>.</param>
    /// <param name="limit">The most rows to keep.</param>
    /// <param name="comparer">View equality: an update that leaves the view equal doesn't render. Read when the query is built.</param>
    /// <param name="key">Identifies the call site explicitly (loops).</param>
    /// <param name="callerFile">Filled in by the compiler.</param>
    /// <param name="callerLine">Filled in by the compiler.</param>
    /// <param name="callerInput">Filled in by the compiler.</param>
    /// <param name="callerQuery">Filled in by the compiler.</param>
    /// <param name="callerOrder">Filled in by the compiler.</param>
    /// <param name="callerLimit">Filled in by the compiler.</param>
    /// <param name="callerComparer">Filled in by the compiler.</param>
    public LiveQuery<TView> LiveQuery<TInput, TView, TKey>(
        TInput input,
        Func<TInput, LiveStream<TView, TKey>> query,
        IComparer<TView>? order = null,
        int? limit = null,
        IEqualityComparer<TView>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(input))] string? callerInput = null,
        [CallerArgumentExpression(nameof(query))] string? callerQuery = null,
        [CallerArgumentExpression(nameof(order))] string? callerOrder = null,
        [CallerArgumentExpression(nameof(limit))] string? callerLimit = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TView : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(query);
        object bindingDeps = (limit, input);
        return Bind<LiveQueryBinding<TView, TKey>>(
            new HookSlot(typeof(LiveQueryBinding<TView, TKey>), key, callerFile, callerLine, callerInput, callerQuery, callerOrder, callerLimit, callerComparer),
            bindingDeps,
            () =>
            {
                var stream = query(input) ?? throw new InvalidOperationException("The query factory returned null.");
                return new LiveQueryBinding<TView, TKey>(
                    () => stream.Changes,
                    stream.Sources,
                    order ?? stream.Order,
                    comparer,
                    bindingDeps,
                    _invokeAsync,
                    _stateHasChanged,
                    limit,
                    order is null ? stream.OrderChanges : null);
            });
    }

    /// <summary>
    /// Binds a query pipeline and returns its live result. The pipeline runs once per call site and is rebuilt only
    /// when <paramref name="input"/> changes; pass reactive parameters through <see cref="ReactiveVar{T}"/>.
    /// The result applies <c>DistinctRecords</c> with <paramref name="comparer"/> after the pipeline, so updates that
    /// don't change the projected view never render.
    /// </summary>
    /// <param name="input">Everything the pipeline uses. The pipeline is rebuilt when it changes (<see cref="object.Equals(object?, object?)"/>).</param>
    /// <param name="pipeline">Builds the change stream, for example <c>static todos =&gt; todos.Connect().Filter(...)</c>.</param>
    /// <param name="order">Orders <see cref="LiveQuery{TView}.Items"/>. Captured when the pipeline is built.</param>
    /// <param name="comparer">View equality for the post-projection <c>DistinctRecords</c> (spec §7.1). Captured when the pipeline is built.</param>
    /// <param name="key">Identifies the call site explicitly (loops).</param>
    /// <param name="callerFile">Filled in by the compiler.</param>
    /// <param name="callerLine">Filled in by the compiler.</param>
    public LiveQuery<TView> LiveQuery<TInput, TView, TKey>(
        TInput input,
        Func<TInput, IObservable<IChangeSet<TView, TKey>>> pipeline,
        IComparer<TView>? order = null,
        IEqualityComparer<TView>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(input))] string? callerInput = null,
        [CallerArgumentExpression(nameof(pipeline))] string? callerPipeline = null,
        [CallerArgumentExpression(nameof(order))] string? callerOrder = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TView : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        return Bind<LiveQueryBinding<TView, TKey>>(
            new HookSlot(typeof(LiveQueryBinding<TView, TKey>), key, callerFile, callerLine, callerInput, callerPipeline, callerOrder, callerComparer),
            input,
            () => new LiveQueryBinding<TView, TKey>(() => pipeline(input), null, order, comparer, input, _invokeAsync, _stateHasChanged));
    }

    /// <summary>
    /// Binds a query pipeline whose <see cref="LiveQuery{TView}.IsLoading"/> stays <see langword="true"/> until every
    /// table in <paramref name="waitFor"/> has reported <see cref="ILiveStatus.IsSynced"/> (it clears for empty tables
    /// too). <see cref="LiveQuery{TView}.Error"/> also reports those tables' errors.
    /// </summary>
    /// <param name="input">Everything the pipeline uses. The pipeline is rebuilt when it changes.</param>
    /// <param name="pipeline">A <c>static</c> lambda that builds the change stream.</param>
    /// <param name="waitFor">The tables the result depends on, for example <c>[Db.Todos, Db.Projects]</c>. Captured when the pipeline is built.</param>
    /// <param name="order">Orders <see cref="LiveQuery{TView}.Items"/>. Captured when the pipeline is built.</param>
    /// <param name="comparer">View equality for the post-projection <c>DistinctRecords</c>.</param>
    /// <param name="key">Identifies the call site explicitly (loops).</param>
    /// <param name="callerFile">Filled in by the compiler.</param>
    /// <param name="callerLine">Filled in by the compiler.</param>
    public LiveQuery<TView> LiveQuery<TInput, TView, TKey>(
        TInput input,
        Func<TInput, IObservable<IChangeSet<TView, TKey>>> pipeline,
        IReadOnlyList<ILiveStatus> waitFor,
        IComparer<TView>? order = null,
        IEqualityComparer<TView>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(input))] string? callerInput = null,
        [CallerArgumentExpression(nameof(pipeline))] string? callerPipeline = null,
        [CallerArgumentExpression(nameof(waitFor))] string? callerWaitFor = null,
        [CallerArgumentExpression(nameof(order))] string? callerOrder = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TView : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(waitFor);
        return Bind<LiveQueryBinding<TView, TKey>>(
            new HookSlot(typeof(LiveQueryBinding<TView, TKey>), key, callerFile, callerLine, callerInput, callerPipeline, callerWaitFor, callerOrder, callerComparer),
            input,
            () => new LiveQueryBinding<TView, TKey>(() => pipeline(input), waitFor, order, comparer, input, _invokeAsync, _stateHasChanged));
    }

    /// <summary>
    /// Binds a single row in <paramref name="table"/> by <paramref name="rowKey"/> (TanStack DB's <c>findOne</c>).
    /// Rebinds automatically if <paramref name="rowKey"/> changes across renders.
    /// </summary>
    public LiveRow<TRow> LiveRow<TRow, TKey>(
        ILiveTable<TRow, TKey> table,
        TKey rowKey,
        IEqualityComparer<TRow>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(table))] string? callerTable = null,
        [CallerArgumentExpression(nameof(rowKey))] string? callerRowKey = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(rowKey);
        object deps = (table, rowKey);
        return Bind<LiveRowBinding<TRow, TKey>>(
            new HookSlot(typeof(LiveRowBinding<TRow, TKey>), key, callerFile, callerLine, callerTable, callerRowKey, callerComparer),
            deps,
            () => new LiveRowBinding<TRow, TKey>(table, rowKey, comparer, deps, _invokeAsync, _stateHasChanged));
    }

    /// <summary>
    /// Binds an observable value, for example a DynamicData aggregate (<c>Todos.Connect().Count()</c>) or a status stream.
    /// Renders only when the value changes under <see cref="EqualityComparer{T}.Default"/>.
    /// </summary>
    /// <param name="input">Everything the observable uses: a table, or a tuple of values.</param>
    /// <param name="value">A <c>static</c> lambda that builds the observable. Runs once per call site; rebuilt only when <paramref name="input"/> changes.</param>
    /// <param name="initial">The value until the observable emits.</param>
    /// <param name="key">Identifies the call site explicitly (loops).</param>
    /// <param name="callerFile">Filled in by the compiler.</param>
    /// <param name="callerLine">Filled in by the compiler.</param>
    public LiveValue<T> LiveValue<TInput, T>(
        TInput input,
        Func<TInput, IObservable<T>> value,
        T initial,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(input))] string? callerInput = null,
        [CallerArgumentExpression(nameof(value))] string? callerValue = null,
        [CallerArgumentExpression(nameof(initial))] string? callerInitial = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Bind<LiveValueBinding<T>>(
            new HookSlot(typeof(LiveValueBinding<T>), key, callerFile, callerLine, callerInput, callerValue, callerInitial),
            input,
            () => new LiveValueBinding<T>(() => value(input), initial, input, _invokeAsync, _stateHasChanged));
    }

    /// <summary>
    /// Creates or updates a call-site-scoped <see cref="ReactiveVar{T}"/> from a component parameter or state expression,
    /// so queries can react to parameter changes inline without <c>OnParametersSet</c> boilerplate.
    /// </summary>
    public ReactiveVar<T> ReactiveVar<T>(
        T value,
        IEqualityComparer<T>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(value))] string? callerValue = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var slot = new HookSlot(typeof(ReactiveVar<T>), key, callerFile, callerLine, callerValue, callerComparer);
        if (_vars.TryGetValue(slot, out var existing) && existing is ReactiveVar<T> typed)
        {
            typed.Value = value;
            return typed;
        }

        existing?.Dispose();
        var created = new ReactiveVar<T>(value, comparer);
        _vars[slot] = created;
        return created;
    }

    /// <summary>
    /// Creates, once per call site, paced optimistic mutations (TanStack DB's <c>usePacedMutations</c>) that are
    /// disposed with the component, which persists anything still pending. Each <see cref="LivePacedMutations{TInput}.Mutate"/>
    /// applies its changes at once; <paramref name="strategy"/> paces the persist. Later calls and persists use the
    /// latest render's <paramref name="onMutate"/> and <paramref name="persist"/>; a different strategy disposes the
    /// instance (persisting what's pending) and starts a new one.
    /// </summary>
    public LivePacedMutations<TInput> PacedMutations<TInput>(
        ILiveTransactions transactions,
        Action<TInput, ILiveTransactionBuilder> onMutate,
        Func<LivePacedContext, Task> persist,
        LivePacingStrategy strategy,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(transactions))] string? callerTransactions = null,
        [CallerArgumentExpression(nameof(onMutate))] string? callerOnMutate = null,
        [CallerArgumentExpression(nameof(persist))] string? callerPersist = null,
        [CallerArgumentExpression(nameof(strategy))] string? callerStrategy = null)
    {
        ArgumentNullException.ThrowIfNull(transactions);
        ArgumentNullException.ThrowIfNull(onMutate);
        ArgumentNullException.ThrowIfNull(persist);
        ArgumentNullException.ThrowIfNull(strategy);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var slot = new HookSlot(typeof(LivePacedMutations<TInput>), key, callerFile, callerLine, callerTransactions, callerOnMutate, callerPersist, callerStrategy);
        if (_vars.TryGetValue(slot, out var existing) && existing is LivePacedMutations<TInput> typed && typed.Uses(transactions, strategy))
        {
            // One instance per call site, following the latest render's callbacks (like React's usePacedMutations),
            // so a lambda that closes over a parameter persists the current value. A different strategy starts over.
            typed.UpdateCallbacks(onMutate, persist);
            return typed;
        }

        existing?.Dispose();
        var created = transactions.CreatePacedMutations(onMutate, persist, strategy);
        _vars[slot] = created;
        return created;
    }

    /// <summary>
    /// Waits for <paramref name="transaction"/> without <c>async void</c>:
    /// clears <see cref="MutationError"/> now, and if persistence faults, sets <see cref="MutationError"/>, invokes
    /// <paramref name="onError"/> (if provided), and triggers a component re-render.
    /// </summary>
    public void TrackMutation(LiveTransaction transaction, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var seq = ++_mutationSeq;
        MutationError = null;
        if (transaction.State == LiveTransactionState.Completed)
        {
            _settledMutationSeq = seq;
            return;
        }

        _ = ObserveMutationAsync(transaction.AsTask(), seq, onError);
    }

    /// <summary>
    /// Re-renders when <see cref="ILiveStatus.IsSynced"/>, <see cref="ILiveStatus.Error"/> or
    /// <see cref="ILiveStatus.PendingCount"/> of any of <paramref name="tables"/> changes, including an empty table
    /// becoming synced. Each table is observed once (by reference) until the binder is disposed; read the values from
    /// the tables themselves.
    /// </summary>
    public void ObserveStatus(params ReadOnlySpan<ILiveStatus> tables)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var table in tables)
        {
            ArgumentNullException.ThrowIfNull(table, nameof(tables));
            if (_statuses.ContainsKey(table))
            {
                continue;
            }

            var binding = new StatusBinding(table, _invokeAsync, _stateHasChanged);
            _statuses[table] = binding;
            binding.Start();
        }
    }

    /// <summary>Disposes every subscription synchronously.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        List<Exception>? errors = null;
        foreach (var slot in _slots.Values)
        {
            TryDispose(slot.Binding, ref errors);
        }

        foreach (var status in _statuses.Values)
        {
            TryDispose(status, ref errors);
        }

        foreach (var variable in _vars.Values)
        {
            TryDisposeDisposable(variable, ref errors);
        }

        _slots.Clear();
        _statuses.Clear();
        _vars.Clear();
        if (errors is not null)
        {
            throw new AggregateException("Disposing LiveSet subscriptions failed.", errors);
        }
    }

    private async Task ObserveMutationAsync(Task persisted, long seq, Action<Exception>? onError)
    {
        try
        {
            await persisted.ConfigureAwait(false);
            if (_disposed)
            {
                return;
            }

            try
            {
                await _invokeAsync(() =>
                {
                    if (_disposed || seq <= _settledMutationSeq)
                    {
                        return;
                    }

                    _settledMutationSeq = seq;
                    if (MutationError is not null)
                    {
                        MutationError = null;
                        RenderSafe();
                    }
                }).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }
#pragma warning disable CA1031 // Surfaced through MutationError and optional callback on the component's dispatcher.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                await _invokeAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (seq > _settledMutationSeq)
                    {
                        _settledMutationSeq = seq;
                        MutationError = ex;
                        RenderSafe();
                    }

                    if (onError is not null)
                    {
                        try
                        {
                            onError(ex);
                        }
#pragma warning disable CA1031 // User callback exceptions must not fault an unobserved background task.
                        catch (Exception)
#pragma warning restore CA1031
                        {
                        }
                    }
                }).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void RenderSafe()
    {
        try
        {
            _stateHasChanged();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void TryDispose(LiveBinding binding, ref List<Exception>? errors) =>
        TryDisposeDisposable(binding, ref errors);

    private static void TryDisposeDisposable(IDisposable resource, ref List<Exception>? errors)
    {
        try
        {
            resource.Dispose();
        }
#pragma warning disable CA1031 // Every subscription must be released even if one throws; the errors are rethrown together.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            (errors ??= []).Add(ex);
        }
    }

    private TBinding Bind<TBinding>(HookSlot slot, object? dependencies, Func<TBinding> create)
        where TBinding : class, ILiveBindingHolder
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_slots.TryGetValue(slot, out var existing))
        {
            if (existing is TBinding same && Equals(existing.Binding.Dependencies, dependencies))
            {
                return same;
            }
        }

        // Subscribe the replacement before releasing the old binding, so the tables it reads never drop to zero
        // subscribers in between (which would detach, clear and resync them).
        var created = create();
        created.Binding.Start();
        _slots[slot] = created;
        existing?.Binding.Dispose();
        return created;
    }

    /// <summary>
    /// Identifies a hook call: which hook, where it is, the caller's key, and the text of every argument in order. The
    /// text tells apart calls on one source line; it is not the values, which may change between renders. The key tells
    /// apart repeats of one call, as in a loop, and adds to the call site rather than replacing it, so two hooks in a
    /// loop body can use the same item key.
    /// </summary>
    private readonly record struct HookSlot(
        Type Kind,
        string? Key,
        string File,
        int Line,
        string? Arg1,
        string? Arg2 = null,
        string? Arg3 = null,
        string? Arg4 = null,
        string? Arg5 = null,
        string? Arg6 = null);
}
