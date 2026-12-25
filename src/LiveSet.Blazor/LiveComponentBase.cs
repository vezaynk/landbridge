using System.ComponentModel;
using System.Runtime.CompilerServices;
using DynamicData;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor;

/// <summary>
/// A component base with live queries (spec §8.1). Create them with <c>LiveQuery</c>, <c>LiveRow</c> and
/// <c>LiveValue</c> in <c>OnInitialized</c> or <c>OnParametersSet</c> and keep them in fields, or call them from markup,
/// hook style. The component re-renders only when a query's final output (or an observed table status) changes, and every
/// subscription is released synchronously on disposal.
/// </summary>
/// <remarks>
/// <para>Calls are keyed by call site (caller file and line) or an explicit <c>key</c>; see <see cref="LiveBinder"/>
/// for the rules. Components that can't inherit from this class use <see cref="LiveBinder"/> directly.</para>
/// <example>
/// <code>
/// @inherits LiveComponentBase
/// @inject ILiveTable&lt;Todo, Guid&gt; Todos
/// &lt;input @bind="_search.Value" @bind:event="oninput" /&gt;
/// @if (_todos?.Error is { } error) { &lt;p&gt;Couldn't load: @error.Message&lt;/p&gt; }
/// else if (_todos is null or { IsLoading: true }) { &lt;p&gt;Loading…&lt;/p&gt; }
/// else { @foreach (var todo in _todos) { &lt;TodoRow Todo="todo" /&gt; } }
/// @code {
///     [Parameter] public Guid ProjectId { get; set; }
///     private readonly ReactiveVar&lt;string&gt; _search = new("");
///     private LiveQuery&lt;Todo&gt;? _todos;
///     protected override void OnParametersSet() =&gt;
///         _todos = LiveQuery(
///             (Todos, ProjectId, _search),
///             static x =&gt; x.Todos.Where(t =&gt; t.ProjectId == x.ProjectId &amp;&amp; t.Title.Contains(x._search.Value)));
/// }
/// </code>
/// </example>
/// </remarks>
public abstract partial class LiveComponentBase : ComponentBase, IDisposable
{
    private LiveBinder? _binder;
    private LiveSeedState? _seeds;
    private bool _disposed;

    [Inject]
    private IServiceProvider Services { get; set; } = default!;

    private LiveBinder Binder
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_binder is null)
            {
                IgnoredSignIn.Check(Services);
                _binder = new LiveBinder(InvokeAsync, StateHasChanged);
            }

            return _binder;
        }
    }

    /// <inheritdoc cref="LiveBinder.MutationError"/>
    protected Exception? MutationError => _binder?.MutationError;

    /// <inheritdoc cref="LiveBinder.ClearMutationError"/>
    protected void ClearMutationError() => _binder?.ClearMutationError();

    /// <inheritdoc cref="LiveBinder.LiveQuery{TRow, TKey}(ILiveTable{TRow, TKey}, IComparer{TRow}?, int?, IEqualityComparer{TRow}?, string?, string, int, string?, string?, string?, string?)"/>
    protected LiveQuery<TRow> LiveQuery<TRow, TKey>(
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
        where TKey : notnull =>
        Binder.LiveQuery(table, order, limit, comparer, key, callerFile, callerLine, callerTable, callerOrder, callerLimit, callerComparer);

    /// <inheritdoc cref="LiveBinder.LiveQuery{TInput, TRow, TKey}(TInput, Func{TInput, ILiveTable{TRow, TKey}}, IComparer{TRow}?, int?, IEqualityComparer{TRow}?, string?, string, int, string?, string?, string?, string?, string?)"/>
    protected LiveQuery<TRow> LiveQuery<TInput, TRow, TKey>(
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
        where TKey : notnull =>
        Binder.LiveQuery(input, query, order, limit, comparer, key, callerFile, callerLine, callerInput, callerQuery, callerOrder, callerLimit, callerComparer);

    /// <summary>Not available: pass what the query uses first, <c>LiveQuery(Todos, static todos =&gt; todos.Where(...))</c>.</summary>
    [Obsolete(LiveBinder.QueryNeedsLambda, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected LiveQuery<TRow> LiveQuery<TRow, TKey>(
        Func<IObservable<IChangeSet<TRow, TKey>>> query,
        object? order = null,
        object? limit = null,
        IReadOnlyList<ILiveStatus>? waitFor = null,
        object? comparer = null,
        string? key = null)
        where TRow : notnull
        where TKey : notnull =>
        throw new NotSupportedException(LiveBinder.QueryNeedsLambda);

    /// <summary>Not available: pass what the value uses first, <c>LiveValue(Todos, static todos =&gt; ..., 0)</c>.</summary>
    [Obsolete(LiveBinder.ValueNeedsInput, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected LiveValue<T> LiveValue<T>(Func<IObservable<T>> value, T initial, string? key = null) =>
        throw new NotSupportedException(LiveBinder.ValueNeedsInput);

    /// <summary>Not available: a query has to be built by a lambda, <c>LiveQuery(Todos, static todos =&gt; todos.Where(...))</c>.</summary>
    [Obsolete(LiveBinder.QueryNeedsLambda, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected LiveQuery<TRow> LiveQuery<TRow, TKey>(
        IObservable<IChangeSet<TRow, TKey>> query,
        IComparer<TRow>? order = null,
        int? limit = null,
        IEqualityComparer<TRow>? comparer = null,
        string? key = null)
        where TRow : notnull
        where TKey : notnull =>
        throw new NotSupportedException(LiveBinder.QueryNeedsLambda);

    /// <inheritdoc cref="LiveBinder.LiveQuery{TInput, TView, TKey}(TInput, Func{TInput, LiveStream{TView, TKey}}, IComparer{TView}?, int?, IEqualityComparer{TView}?, string?, string, int, string?, string?, string?, string?, string?)"/>
    protected LiveQuery<TView> LiveQuery<TInput, TView, TKey>(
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
        where TKey : notnull =>
        Binder.LiveQuery(input, query, order, limit, comparer, key, callerFile, callerLine, callerInput, callerQuery, callerOrder, callerLimit, callerComparer);

    /// <inheritdoc cref="LiveBinder.LiveQuery{TInput, TView, TKey}(TInput, Func{TInput, IObservable{IChangeSet{TView, TKey}}}, IComparer{TView}?, IEqualityComparer{TView}?, string?, string, int, string?, string?, string?, string?)"/>
    protected LiveQuery<TView> LiveQuery<TInput, TView, TKey>(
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
        where TKey : notnull =>
        Binder.LiveQuery(input, pipeline, order, comparer, key, callerFile, callerLine, callerInput, callerPipeline, callerOrder, callerComparer);

    /// <inheritdoc cref="LiveBinder.LiveQuery{TInput, TView, TKey}(TInput, Func{TInput, IObservable{IChangeSet{TView, TKey}}}, IReadOnlyList{ILiveStatus}, IComparer{TView}?, IEqualityComparer{TView}?, string?, string, int, string?, string?, string?, string?, string?)"/>
    protected LiveQuery<TView> LiveQuery<TInput, TView, TKey>(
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
        where TKey : notnull =>
        Binder.LiveQuery(input, pipeline, waitFor, order, comparer, key, callerFile, callerLine, callerInput, callerPipeline, callerWaitFor, callerOrder, callerComparer);

    /// <inheritdoc cref="LiveBinder.LiveRow{TRow, TKey}(ILiveTable{TRow, TKey}, TKey, IEqualityComparer{TRow}?, string?, string, int, string?, string?, string?)"/>
    protected LiveRow<TRow> LiveRow<TRow, TKey>(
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
        where TKey : notnull =>
        Binder.LiveRow(table, rowKey, comparer, key, callerFile, callerLine, callerTable, callerRowKey, callerComparer);

    /// <inheritdoc cref="LiveBinder.LiveValue{TInput, T}(TInput, Func{TInput, IObservable{T}}, T, string?, string, int, string?, string?, string?)"/>
    protected LiveValue<T> LiveValue<TInput, T>(
        TInput input,
        Func<TInput, IObservable<T>> value,
        T initial,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(input))] string? callerInput = null,
        [CallerArgumentExpression(nameof(value))] string? callerValue = null,
        [CallerArgumentExpression(nameof(initial))] string? callerInitial = null) =>
        Binder.LiveValue(input, value, initial, key, callerFile, callerLine, callerInput, callerValue, callerInitial);

    /// <inheritdoc cref="LiveBinder.PacedMutations{TInput}(ILiveTransactions, Action{TInput, ILiveTransactionBuilder}, Func{LivePacedContext, Task}, LivePacingStrategy, string?, string, int, string?, string?, string?, string?)"/>
    protected LivePacedMutations<TInput> PacedMutations<TInput>(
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
        [CallerArgumentExpression(nameof(strategy))] string? callerStrategy = null) =>
        Binder.PacedMutations(transactions, onMutate, persist, strategy, key, callerFile, callerLine, callerTransactions, callerOnMutate, callerPersist, callerStrategy);

    /// <inheritdoc cref="LiveBinder.ReactiveVar{T}(T, IEqualityComparer{T}?, string?, string, int, string?, string?)"/>
    protected ReactiveVar<T> ReactiveVar<T>(
        T value,
        IEqualityComparer<T>? comparer = null,
        string? key = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerArgumentExpression(nameof(value))] string? callerValue = null,
        [CallerArgumentExpression(nameof(comparer))] string? callerComparer = null) =>
        Binder.ReactiveVar(value, comparer, key, callerFile, callerLine, callerValue, callerComparer);

    /// <inheritdoc cref="LiveBinder.TrackMutation(LiveTransaction, Action{Exception}?)"/>
    protected void TrackMutation(LiveTransaction transaction, Action<Exception>? onError = null) =>
        Binder.TrackMutation(transaction, onError);

    /// <inheritdoc cref="LiveBinder.ObserveStatus(ReadOnlySpan{ILiveStatus})"/>
    protected void ObserveStatus(params ReadOnlySpan<ILiveStatus> tables) => Binder.ObserveStatus(tables);

    /// <summary>
    /// Opts <paramref name="table"/> into prerender seeding (spec §8.3) through <see cref="LiveSeedState"/>: while
    /// prerendering, the table's synced rows are persisted with <see cref="PersistentComponentState"/> under this
    /// component's render mode; on the interactive side, the persisted seed is offered to the table before it first
    /// connects. Call it in <c>OnInitialized</c> of an interactive component (not a static shell on a multi-mode host,
    /// where Blazor drops callbacks with no render mode), before any query over the table. Requires
    /// <see cref="LiveSetBlazorExtensions.AddBlazor"/> and <c>LiveTableBuilder.PrerenderSeed(typeInfo)</c> on the table;
    /// without it (or on a static component whose host will not persist it) it returns <see langword="false"/>.
    /// </summary>
    /// <returns>Whether seeding is enabled for the table on this component.</returns>
    protected bool PrerenderSeed<TRow, TKey>(ILiveTable<TRow, TKey> table)
        where TRow : notnull
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var state = Services.GetService<LiveSeedState>()
            ?? throw new InvalidOperationException("PrerenderSeed requires services.AddLiveSet().AddBlazor().");
        if (!state.Persist(this, table))
        {
            return false;
        }

        _seeds = state;
        return true;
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
            _seeds?.Release(this);
            _seeds = null;
            _binder?.Dispose();
            _binder = null;
        }
    }
}
