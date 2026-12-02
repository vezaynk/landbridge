using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace ElectricSql.Blazor;

/// <summary>
/// A component base with hook-style subscriptions, the Blazor counterpart of <c>useShape</c>.
/// Call <see cref="UseShape{TRow}(ShapeDefinition{TRow}, string?, string, int)"/>,
/// <see cref="UseShapeIndex{TRow, TKey}(ShapeDefinition{TRow}, Func{TRow, TKey}, IEqualityComparer{TKey}?, object?, string?, string, int)"/>,
/// or <see cref="UseObservable{T}(IObservable{T}, object?, string?, string, int)"/> from markup or lifecycle methods;
/// the component re-renders when the data changes and unsubscribes when it is disposed.
/// </summary>
/// <remarks>
/// <para>Each call site owns one subscription (identified by caller file and line, or by an explicit <c>key</c>).
/// A subscription lasts until the component is disposed, even if later renders stop calling it, so don't use
/// <c>key</c> to subscribe per item of a list that changes: render a <c>&lt;ShapeView @key="item.Id" .../&gt;</c> (or a
/// child component) per item instead, and removed items unsubscribe with their component. Calling again with equal arguments reuses the subscription;
/// calling with different arguments replaces it. Because shapes are cached by
/// <see cref="IElectricClient"/>, components showing the same shape share one stream.</para>
/// <example>
/// <code>
/// @inherits ElectricComponentBase
/// @{
///     var runners = UseShape(Shapes.Runners);
///     var sessions = UseShape(Shapes.SessionsFor(RunnerId));
/// }
/// @if (runners is { IsUpToDate: true } &amp;&amp; sessions is { IsUpToDate: true }) { ... }
/// </code>
/// </example>
/// </remarks>
public abstract class ElectricComponentBase : ComponentBase, IDisposable
{
    private readonly Dictionary<string, IDisposable> _bindings = new(StringComparer.Ordinal);
    private bool _disposed;

    private IElectricClient? _electric;

    /// <summary>The Electric client, resolved on first use so components that only observe other sources don't need it registered.</summary>
    protected IElectricClient Electric => _electric ??= Services.GetRequiredService<IElectricClient>();

    [Inject]
    private IServiceProvider Services { get; set; } = default!;

    /// <summary>
    /// Subscribes this component to a cached shape and returns its latest state, or <see langword="null"/> before the
    /// first sync. Errors are reported through <see cref="ShapeState{TRow}.Error"/>.
    /// </summary>
    protected ShapeState<TRow>? UseShape<TRow>(
        ShapeStreamOptions options,
        JsonTypeInfo<TRow>? typeInfo = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(options);
        var resolved = Electric.ResolveTypeInfo(typeInfo);
        var binding = Bind(
            key ?? $"{callerFile}:{callerLine}",
            (options, resolved),
            () => Electric.GetShape(options, resolved));
        return binding.Value;
    }

    /// <summary>
    /// Subscribes this component to <paramref name="shape"/> and returns its latest state, or <see langword="null"/> before the first sync.
    /// </summary>
    protected ShapeState<TRow>? UseShape<TRow>(
        ShapeDefinition<TRow> shape,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        UseShape(shape.Options, shape.TypeInfo, key, callerFile, callerLine);

    /// <summary>
    /// Subscribes this component to a projection of a cached shape, re-rendering only when the projected value changes
    /// according to <paramref name="comparer"/> (<see cref="EqualityComparer{T}.Default"/> when <see langword="null"/>).
    /// The latest <paramref name="selector"/> delegate is applied on every render (like React's <c>useShape</c>), so
    /// closures over component parameters never go stale.
    /// </summary>
    protected LiveValue<TResult> UseShape<TRow, TResult>(
        ShapeStreamOptions options,
        JsonTypeInfo<TRow>? typeInfo,
        Func<ShapeState<TRow>, TResult> selector,
        IEqualityComparer<TResult>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(selector);
        var resolved = Electric.ResolveTypeInfo(typeInfo);
        var slotKey = key ?? $"{callerFile}:{callerLine}";
        var deps = (options, resolved);

        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_bindings.TryGetValue(slotKey, out var existing))
        {
            if (existing is LiveValue<TResult, (ShapeStreamOptions, JsonTypeInfo<TRow>)> live &&
                live.HasDependencies(deps) &&
                live.Source is ProjectedShapeObservable<TRow, TResult> projected)
            {
                projected.RefreshOnRender(selector, comparer, live);
                return live;
            }

            existing.Dispose();
        }

        var source = new ProjectedShapeObservable<TRow, TResult>(Electric.GetShape(options, resolved), selector, comparer);
        var created = new LiveValue<TResult, (ShapeStreamOptions, JsonTypeInfo<TRow>)>(source, deps, InvokeAsync, StateHasChanged);
        _bindings[slotKey] = created;
        return created;
    }

    /// <summary>
    /// Subscribes this component to a projection of <paramref name="shape"/>, re-rendering only when the projected value changes.
    /// </summary>
    protected LiveValue<TResult> UseShape<TRow, TResult>(
        ShapeDefinition<TRow> shape,
        Func<ShapeState<TRow>, TResult> selector,
        IEqualityComparer<TResult>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0) =>
        UseShape(shape.Options, shape.TypeInfo, selector, comparer, key, callerFile, callerLine);

    /// <summary>
    /// Subscribes this component to an incrementally maintained dictionary of a cached shape's rows keyed by
    /// <paramref name="keySelector"/>, or <see langword="null"/> before the first sync.
    /// </summary>
    /// <remarks>
    /// To avoid rebuilding the index on every render when <paramref name="keySelector"/> is a closure, the delegate
    /// instance itself is not compared; pass <paramref name="dependencies"/> if the key projection depends on a
    /// component value that can change across renders.
    /// </remarks>
    protected ImmutableDictionary<TKey, TRow>? UseShapeIndex<TRow, TKey>(
        ShapeStreamOptions options,
        JsonTypeInfo<TRow>? typeInfo,
        Func<TRow, TKey> keySelector,
        IEqualityComparer<TKey>? keyComparer = null,
        object? dependencies = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(keySelector);
        var resolved = Electric.ResolveTypeInfo(typeInfo);
        var binding = Bind(
            key ?? $"{callerFile}:{callerLine}",
            (options, resolved, keyComparer, dependencies),
            () => Electric.GetShape(options, resolved).IndexBy(keySelector, keyComparer));
        return binding.Value;
    }

    /// <summary>
    /// Subscribes this component to an incrementally maintained dictionary of <paramref name="shape"/>'s rows keyed by
    /// <paramref name="keySelector"/>, or <see langword="null"/> before the first sync.
    /// </summary>
    protected ImmutableDictionary<TKey, TRow>? UseShapeIndex<TRow, TKey>(
        ShapeDefinition<TRow> shape,
        Func<TRow, TKey> keySelector,
        IEqualityComparer<TKey>? keyComparer = null,
        object? dependencies = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
        where TKey : notnull =>
        UseShapeIndex(shape.Options, shape.TypeInfo, keySelector, keyComparer, dependencies, key, callerFile, callerLine);

    /// <summary>
    /// Subscribes this component to <paramref name="source"/> and returns its latest value.
    /// </summary>
    /// <param name="source">The observable. A new instance on every render is fine when <paramref name="dependencies"/> is given.</param>
    /// <param name="dependencies">
    /// Resubscribe only when this value changes (compared with <see cref="object.Equals(object?)"/>), like the dependency
    /// list of a React hook. When <see langword="null"/>, resubscribes whenever <paramref name="source"/> is a different instance.
    /// </param>
    /// <param name="key">
    /// Identifies the subscription when one call site serves a fixed set of sources. For a changing list, use a child
    /// component per item instead: keyed subscriptions here are only released when this component is disposed.
    /// </param>
    /// <param name="callerFile">Filled in by the compiler.</param>
    /// <param name="callerLine">Filled in by the compiler.</param>
    protected LiveValue<T> UseObservable<T>(
        IObservable<T> source,
        object? dependencies = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Bind<T, object>(key ?? $"{callerFile}:{callerLine}", dependencies ?? source, () => source);
    }

    /// <summary>
    /// Subscribes this component to <paramref name="source"/>, comparing <typeparamref name="TDeps"/> without boxing.
    /// </summary>
    protected LiveValue<T> UseObservable<T, TDeps>(
        IObservable<T> source,
        TDeps dependencies,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Bind(key ?? $"{callerFile}:{callerLine}", dependencies, () => source);
    }

    private LiveValue<T> Bind<T, TDeps>(string key, TDeps dependencies, Func<IObservable<T>> factory)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_bindings.TryGetValue(key, out var existing))
        {
            if (existing is LiveValue<T, TDeps> live && live.HasDependencies(dependencies))
            {
                return live;
            }

            existing.Dispose();
        }

        var created = new LiveValue<T, TDeps>(factory(), dependencies, InvokeAsync, StateHasChanged);
        _bindings[key] = created;
        return created;
    }

    /// <summary>Unsubscribes every binding.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Unsubscribes every binding. Override to release other resources; call the base implementation.</summary>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (disposing)
        {
            foreach (var binding in _bindings.Values)
            {
                binding.Dispose();
            }

            _bindings.Clear();
        }
    }

    private sealed class ProjectedShapeObservable<TRow, TResult>(
        Shape<TRow> shape,
        Func<ShapeState<TRow>, TResult> initialSelector,
        IEqualityComparer<TResult>? initialComparer) : IObservable<TResult>
    {
        private readonly object _gate = new();
        private Func<ShapeState<TRow>, TResult> _selector = initialSelector;
        private IEqualityComparer<TResult> _comparer = initialComparer ?? EqualityComparer<TResult>.Default;
        private TResult? _lastEmitted;
        private bool _hasEmitted;
        private bool _failed;

        public IDisposable Subscribe(IObserver<TResult> observer) =>
            shape.Subscribe(new Subscription(this, observer));

        public void RefreshOnRender(
            Func<ShapeState<TRow>, TResult> selector,
            IEqualityComparer<TResult>? comparer,
            LiveValue<TResult> live)
        {
            var effectiveComparer = comparer ?? EqualityComparer<TResult>.Default;
            lock (_gate)
            {
                _selector = selector;
                _comparer = effectiveComparer;
                if (_failed || live.Error is not null)
                {
                    return;
                }
            }

            var current = shape.Current;
            if (current.Error is not null || (!current.IsUpToDate && !(current.Version > 0 && live.HasValue)))
            {
                return;
            }

            TResult next;
            try
            {
                next = selector(current);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _failed = true;
                }

                live.SetErrorSynchronously(ex);
                return;
            }

            bool changed;
            lock (_gate)
            {
                changed = !_hasEmitted || !_comparer.Equals(_lastEmitted!, next);
                if (changed)
                {
                    _hasEmitted = true;
                    _lastEmitted = next;
                }
            }

            if (changed || !live.HasValue)
            {
                live.SetValueSynchronously(next);
            }
        }

        private sealed class Subscription(
            ProjectedShapeObservable<TRow, TResult> owner,
            IObserver<TResult> observer) : IObserver<ShapeState<TRow>>
        {
            public void OnCompleted() => observer.OnCompleted();

            public void OnError(Exception error)
            {
                lock (owner._gate)
                {
                    owner._failed = true;
                }

                observer.OnError(error);
            }

            public void OnNext(ShapeState<TRow> state)
            {
                if (state.Error is { } err)
                {
                    OnError(err);
                    return;
                }

                if (!state.IsUpToDate && (state.Version == 0 || state.IsReset))
                {
                    return;
                }

                Func<ShapeState<TRow>, TResult> selector;
                lock (owner._gate)
                {
                    if (owner._failed)
                    {
                        return;
                    }

                    selector = owner._selector;
                }

                TResult next;
                try
                {
                    next = selector(state);
                }
                catch (Exception ex)
                {
                    OnError(ex);
                    return;
                }

                bool emit;
                lock (owner._gate)
                {
                    if (owner._failed)
                    {
                        return;
                    }

                    emit = !owner._hasEmitted || !owner._comparer.Equals(owner._lastEmitted!, next);
                    if (emit)
                    {
                        owner._hasEmitted = true;
                        owner._lastEmitted = next;
                    }
                }

                if (emit)
                {
                    observer.OnNext(next);
                }
            }
        }
    }
}
