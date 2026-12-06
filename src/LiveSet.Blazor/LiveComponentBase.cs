using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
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
    private List<LiveSeedState.ArmedTable>? _armed;
    private HashSet<object>? _armedTables;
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
    /// prerendering, the table's synced rows are persisted with <see cref="PersistentComponentState"/> under this
    /// component's render mode; on the interactive side, the persisted seed is offered to the table before it first
    /// connects. Call it in <c>OnInitialized</c> of an interactive component (not a static shell on a multi-mode host,
    /// where Blazor drops callbacks with no render mode), before any query over the table. Requires
    /// <see cref="LiveSetBlazorExtensions.AddBlazor"/> and <c>LiveTableBuilder.Persist(typeInfo)</c> on the table;
    /// without <c>Persist</c> (or on a static component whose host will not persist it) it returns <see langword="false"/>.
    /// </summary>
    /// <returns>Whether seeding is enabled for the table on this component.</returns>
    [RequiresUnreferencedCode(LiveSeedState.SeedingRequirement)]
    [RequiresDynamicCode(LiveSeedState.SeedingRequirement)]
    protected bool UsePersistedTable<TRow, TKey>(ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var state = Services.GetService<LiveSeedState>()
            ?? throw new InvalidOperationException("UsePersistedTable requires services.AddLiveSet().AddBlazor().");
        var persistent = Services.GetService<PersistentComponentState>();
        if (persistent is null || !TryResolvePersistenceMode(out var mode))
        {
            return false;
        }

        var armed = state.Arm(table, mode);
        if (armed is null)
        {
            return false;
        }

        if ((_armedTables ??= new(ReferenceEqualityComparer.Instance)).Add(table))
        {
            (_armed ??= []).Add(armed);
        }
        else
        {
            armed.Dispose();
        }

        // Instance method, not a closure: Blazor infers the render mode from the component. A closure's target is the
        // compiler display class, which a Blazor Web App rejects while persisting.
        if (!_persistingRegistered)
        {
            _persisting = persistent.RegisterOnPersisting(PersistCaptured);
            _persistingRegistered = true;
        }

        return true;
    }

    private Task PersistCaptured()
    {
        if (_armed is { } armed)
        {
            foreach (var item in armed)
            {
                item.Save();
            }
        }

        return Task.CompletedTask;
    }

    [RequiresUnreferencedCode(LiveSeedState.SeedingRequirement)]
    [RequiresDynamicCode(LiveSeedState.SeedingRequirement)]
    private bool TryResolvePersistenceMode(out LiveSeedState.SeedRenderMode mode)
    {
#if NET9_0_OR_GREATER
        var assigned = AssignedRenderMode;
#else
        IComponentRenderMode? assigned = null;
#endif
        var renderer = GetRenderer();
        if (renderer is not null
            && string.Equals(renderer.GetType().FullName, "Microsoft.AspNetCore.Components.Endpoints.EndpointHtmlRenderer", StringComparison.Ordinal))
        {
#if !NET9_0_OR_GREATER
            assigned = renderer.GetType()
                .GetMethod("GetComponentRenderMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.Invoke(renderer, [this]) as IComponentRenderMode;
#endif
            var configured = GetConfiguredRenderModeCount(renderer);
            if (configured == 0)
            {
                mode = default;
                return false;
            }

            if (assigned is null && configured != 1)
            {
                // On a multi-mode host (or without endpoint metadata), ComponentStatePersistenceManager.InferRenderModes
                // clears callbacks whose component has no render mode. Only a single-mode endpoint skips inference.
                mode = default;
                return false;
            }
        }

        mode = LiveSeedState.ClassifyMode(assigned);
        return true;
    }

    [RequiresUnreferencedCode(LiveSeedState.SeedingRequirement)]
    private object? GetRenderer()
    {
        var handle = typeof(ComponentBase)
            .GetField("_renderHandle", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(this);
        return handle?.GetType()
            .GetField("_renderer", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(handle);
    }

    [RequiresUnreferencedCode(LiveSeedState.SeedingRequirement)]
    private static int GetConfiguredRenderModeCount(object endpointHtmlRenderer)
    {
        var httpContext = endpointHtmlRenderer.GetType()
            .GetProperty("HttpContext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(endpointHtmlRenderer);
        if (httpContext is null)
        {
            return -1;
        }

        var features = httpContext.GetType().GetProperty("Features")?.GetValue(httpContext);
        var featureType = Type.GetType("Microsoft.AspNetCore.Http.Features.IEndpointFeature, Microsoft.AspNetCore.Http.Abstractions");
        var endpointFeature = featureType is not null
            ? features?.GetType().GetProperty("Item", [typeof(Type)])?.GetValue(features, [featureType])
            : null;
        var endpoint = endpointFeature?.GetType().GetProperty("Endpoint")?.GetValue(endpointFeature);
        if (endpoint?.GetType().GetProperty("Metadata")?.GetValue(endpoint) is not IEnumerable metadata)
        {
            return -1;
        }

        object? configuredMetadata = null;
        foreach (var item in metadata)
        {
            if (item is not null
                && string.Equals(item.GetType().FullName, "Microsoft.AspNetCore.Components.Endpoints.ConfiguredRenderModesMetadata", StringComparison.Ordinal))
            {
                configuredMetadata = item;
            }
        }

        if (configuredMetadata?.GetType().GetProperty("ConfiguredRenderModes")?.GetValue(configuredMetadata) is Array modes)
        {
            return modes.Length;
        }

        return -1;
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

            if (_armed is { } armed)
            {
                foreach (var item in armed)
                {
                    item.Dispose();
                }

                _armed = null;
            }

            _armedTables = null;
            _binder?.Dispose();
            _binder = null;
        }
    }
}
