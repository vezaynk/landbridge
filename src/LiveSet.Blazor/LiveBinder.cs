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
/// disposed or the same call site passes different <c>dependencies</c>, even if later renders stop calling it; for a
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
/// @foreach (var todo in Live.UseLiveQuery(() => Todos.Connect()).Items) { ... }
/// </code>
/// </example>
/// </remarks>
public sealed class LiveBinder : IDisposable
{
    private readonly Func<Action, Task> _invokeAsync;
    private readonly Action _stateHasChanged;
    private readonly Dictionary<string, ILiveBindingHolder> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<ILiveStatus, StatusBinding> _statuses = new(ReferenceEqualityComparer.Instance);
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

    /// <summary>Active subscriptions (query, value and status bindings). For diagnostics and tests.</summary>
    public int ActiveBindings => _slots.Count + _statuses.Count;

    /// <summary>
    /// Binds a query pipeline and returns its live result. The pipeline runs once per call site and is rebuilt only
    /// when <paramref name="dependencies"/> changes; pass reactive parameters through <see cref="ReactiveVar{T}"/>.
    /// The result applies <c>DistinctRecords</c> with <paramref name="comparer"/> after the pipeline, so updates that
    /// don't change the projected view never render.
    /// </summary>
    /// <param name="pipeline">Builds the change stream, for example <c>() =&gt; Todos.Connect().Filter(search, ...)</c>.</param>
    /// <param name="order">Orders <see cref="LiveQuery{TView}.Items"/>. Captured when the pipeline is built.</param>
    /// <param name="dependencies">Rebuilds the pipeline when this value changes (<see cref="object.Equals(object?, object?)"/>).</param>
    /// <param name="comparer">View equality for the post-projection <c>DistinctRecords</c> (spec §7.1). Captured when the pipeline is built.</param>
    /// <param name="key">Identifies the call site explicitly (loops).</param>
    /// <param name="callerFile">Filled in by the compiler.</param>
    /// <param name="callerLine">Filled in by the compiler.</param>
    public LiveQuery<TView> UseLiveQuery<TView, TKey>(
        Func<IObservable<IChangeSet<TView, TKey>>> pipeline,
        IComparer<TView>? order = null,
        object? dependencies = null,
        IEqualityComparer<TView>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
        where TView : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        return Bind<LiveQueryBinding<TView, TKey>>(
            SlotKey(key, callerFile, callerLine),
            dependencies,
            () => new LiveQueryBinding<TView, TKey>(pipeline, null, order, comparer, dependencies, _invokeAsync, _stateHasChanged));
    }

    /// <summary>
    /// Binds a query pipeline whose <see cref="LiveQuery{TView}.IsLoading"/> stays <see langword="true"/> until every
    /// table in <paramref name="waitFor"/> has reported <see cref="ILiveStatus.IsSynced"/> (it clears for empty tables
    /// too). <see cref="LiveQuery{TView}.Error"/> also reports those tables' errors.
    /// </summary>
    /// <param name="pipeline">Builds the change stream.</param>
    /// <param name="waitFor">The tables the result depends on, for example <c>[Db.Todos, Db.Projects]</c>. Captured when the pipeline is built.</param>
    /// <param name="order">Orders <see cref="LiveQuery{TView}.Items"/>. Captured when the pipeline is built.</param>
    /// <param name="dependencies">Rebuilds the pipeline when this value changes.</param>
    /// <param name="comparer">View equality for the post-projection <c>DistinctRecords</c>.</param>
    /// <param name="key">Identifies the call site explicitly (loops).</param>
    /// <param name="callerFile">Filled in by the compiler.</param>
    /// <param name="callerLine">Filled in by the compiler.</param>
    public LiveQuery<TView> UseLiveQuery<TView, TKey>(
        Func<IObservable<IChangeSet<TView, TKey>>> pipeline,
        IReadOnlyList<ILiveStatus> waitFor,
        IComparer<TView>? order = null,
        object? dependencies = null,
        IEqualityComparer<TView>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
        where TView : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(waitFor);
        return Bind<LiveQueryBinding<TView, TKey>>(
            SlotKey(key, callerFile, callerLine),
            dependencies,
            () => new LiveQueryBinding<TView, TKey>(pipeline, waitFor, order, comparer, dependencies, _invokeAsync, _stateHasChanged));
    }

    /// <summary>
    /// Binds an observable value, for example a DynamicData aggregate (<c>Todos.Connect().Count()</c>) or a status stream.
    /// Renders only when the value changes under <see cref="EqualityComparer{T}.Default"/>.
    /// </summary>
    /// <param name="value">Builds the observable. Runs once per call site; rebuilt only when <paramref name="dependencies"/> changes.</param>
    /// <param name="initial">The value until the observable emits.</param>
    /// <param name="dependencies">Rebuilds the observable when this value changes.</param>
    /// <param name="key">Identifies the call site explicitly (loops).</param>
    /// <param name="callerFile">Filled in by the compiler.</param>
    /// <param name="callerLine">Filled in by the compiler.</param>
    public LiveValue<T> UseLiveValue<T>(
        Func<IObservable<T>> value,
        T initial,
        object? dependencies = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Bind<LiveValueBinding<T>>(
            SlotKey(key, callerFile, callerLine),
            dependencies,
            () => new LiveValueBinding<T>(value, initial, dependencies, _invokeAsync, _stateHasChanged));
    }

    /// <summary>
    /// Re-renders when <see cref="ILiveStatus.IsSynced"/>, <see cref="ILiveStatus.Error"/> or
    /// <see cref="ILiveStatus.PendingCount"/> of any of <paramref name="tables"/> changes, including an empty table
    /// becoming synced. Each table is observed once (by reference) until the binder is disposed; read the values from
    /// the tables themselves.
    /// </summary>
    public void ObserveStatus(params ILiveStatus[] tables)
    {
        ArgumentNullException.ThrowIfNull(tables);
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

        _slots.Clear();
        _statuses.Clear();
        if (errors is not null)
        {
            throw new AggregateException("Disposing LiveSet subscriptions failed.", errors);
        }
    }

    private static void TryDispose(LiveBinding binding, ref List<Exception>? errors)
    {
        try
        {
            binding.Dispose();
        }
#pragma warning disable CA1031 // Every subscription must be released even if one throws; the errors are rethrown together.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            (errors ??= []).Add(ex);
        }
    }

    private static string SlotKey(string? key, string callerFile, int callerLine) =>
        key ?? string.Concat(callerFile, ":", callerLine.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private TBinding Bind<TBinding>(string slot, object? dependencies, Func<TBinding> create)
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

        // Subscribe the replacement before releasing the old binding, so the tables and pooled collections it reads
        // never drop to zero references in between (which would detach, clear and resync them).
        var created = create();
        created.Binding.Start();
        _slots[slot] = created;
        existing?.Binding.Dispose();
        return created;
    }
}
