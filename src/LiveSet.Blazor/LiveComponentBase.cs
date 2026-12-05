using System.Runtime.CompilerServices;
using DynamicData;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor;

/// <summary>
/// A component base with hook-style live queries (spec §8.1). Call <c>UseLiveQuery</c>, <c>UseLiveValue</c> and
/// <c>ObserveStatus</c> from markup or lifecycle methods; the component re-renders only when a query's final output (or
/// an observed table status) changes, and every subscription is released synchronously on disposal.
/// </summary>
/// <remarks>
/// <para>Hooks are keyed by call site (caller file and line) or an explicit <c>key</c>; see <see cref="LiveBinder"/>
/// for the rules. Components that can't inherit from this class use <see cref="LiveBinder"/> directly.</para>
/// <example>
/// <code>
/// @inherits LiveComponentBase
/// @inject ILiveTable&lt;Todo, Guid&gt; Todos
/// @{
///     var todos = UseLiveQuery(() =&gt; Todos.Connect().Filter(search, (t, s) =&gt; t.Title.Contains(s)),
///                              waitFor: [Todos], order: TodoOrder.ByTitle);
/// }
/// @if (todos.IsLoading) { &lt;p&gt;Loading…&lt;/p&gt; }
/// else { @foreach (var todo in todos.Items) { &lt;TodoRow Todo="todo" /&gt; } }
/// @code { private readonly ReactiveVar&lt;string&gt; search = new(""); }
/// </code>
/// </example>
/// </remarks>
public abstract class LiveComponentBase : ComponentBase, IDisposable
{
    private LiveBinder? _binder;
    private LiveSeedState? _seeds;
    private PersistingComponentStateSubscription _persisting;
    private bool _persistingRegistered;
    private bool _disposed;

    [Inject]
    private IServiceProvider Services { get; set; } = default!;

    private LiveBinder Binder
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _binder ??= new LiveBinder(InvokeAsync, StateHasChanged);
        }
    }

    /// <inheritdoc cref="LiveBinder.UseLiveQuery{TView, TKey}(Func{IObservable{IChangeSet{TView, TKey}}}, IComparer{TView}?, object?, IEqualityComparer{TView}?, string?, string, int)"/>
    protected LiveQuery<TView> UseLiveQuery<TView, TKey>(
        Func<IObservable<IChangeSet<TView, TKey>>> pipeline,
        IComparer<TView>? order = null,
        object? dependencies = null,
        IEqualityComparer<TView>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
        where TView : notnull
        where TKey : notnull =>
        Binder.UseLiveQuery(pipeline, order, dependencies, comparer, key, callerFile, callerLine);

    /// <inheritdoc cref="LiveBinder.UseLiveQuery{TView, TKey}(Func{IObservable{IChangeSet{TView, TKey}}}, IReadOnlyList{ILiveStatus}, IComparer{TView}?, object?, IEqualityComparer{TView}?, string?, string, int)"/>
    protected LiveQuery<TView> UseLiveQuery<TView, TKey>(
        Func<IObservable<IChangeSet<TView, TKey>>> pipeline,
        IReadOnlyList<ILiveStatus> waitFor,
        IComparer<TView>? order = null,
        object? dependencies = null,
        IEqualityComparer<TView>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
        where TView : notnull
        where TKey : notnull =>
        Binder.UseLiveQuery(pipeline, waitFor, order, dependencies, comparer, key, callerFile, callerLine);

    /// <inheritdoc cref="LiveBinder.UseLiveValue{T}(Func{IObservable{T}}, T, object?, string?, string, int)"/>
    protected LiveValue<T> UseLiveValue<T>(
        Func<IObservable<T>> value,
        T initial,
        object? dependencies = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        Binder.UseLiveValue(value, initial, dependencies, key, callerFile, callerLine);

    /// <inheritdoc cref="LiveBinder.ObserveStatus(ILiveStatus[])"/>
    protected void ObserveStatus(params ILiveStatus[] tables) => Binder.ObserveStatus(tables);

    /// <summary>
    /// Opts <paramref name="table"/> into prerender seeding (spec §8.3) through <see cref="LiveSeedState"/>: while
    /// prerendering, the table's synced rows are persisted with <see cref="PersistentComponentState"/>; on the
    /// interactive side, the persisted seed is offered to the table before it first connects. Call it in
    /// <c>OnInitialized</c>, before any query over the table. Requires <see cref="LiveSetBlazorExtensions.AddBlazor"/>
    /// and <c>LiveTableBuilder.Persist(typeInfo)</c> on the table; without <c>Persist</c> it does nothing.
    /// </summary>
    /// <returns>Whether seeding is enabled for the table.</returns>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(LiveSeedState.SeedingRequirement)]
    [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(LiveSeedState.SeedingRequirement)]
    protected bool UsePersistedTable<TRow, TKey>(ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var state = Services.GetService<LiveSeedState>()
            ?? throw new InvalidOperationException("UsePersistedTable requires services.AddLiveSet().AddBlazor().");
        if (!state.Persist(table))
        {
            return false;
        }

        // Instance method, not a closure: Blazor infers the render mode from the component. A closure's target is the
        // compiler display class, which a Blazor Web App rejects while persisting.
        _seeds = state;
        if (!_persistingRegistered)
        {
            var persistent = Services.GetService<PersistentComponentState>()
                ?? throw new InvalidOperationException("UsePersistedTable requires PersistentComponentState.");
            _persisting = persistent.RegisterOnPersisting(PersistCaptured);
            _persistingRegistered = true;
        }

        return true;
    }

    private Task PersistCaptured()
    {
        _seeds?.Save();
        return Task.CompletedTask;
    }

    /// <summary>Releases every subscription synchronously.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases every subscription synchronously. Override to release other resources; call the base implementation.</summary>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (disposing)
        {
            if (_persistingRegistered)
            {
                _persisting.Dispose();
                _persistingRegistered = false;
            }

            _binder?.Dispose();
            _binder = null;
            _seeds = null;
        }
    }
}
