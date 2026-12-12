using System.Collections.Concurrent;
using DynamicData;
using DynamicData.Aggregation;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;

namespace LiveSet.Blazor.Tests;

/// <summary>Renders whatever query <see cref="Query"/> builds, and records every render.</summary>
public sealed class QueryProbe<TView> : LiveComponentBase
    where TView : notnull
{
    [Parameter]
    public Func<QueryProbe<TView>, LiveQuery<TView>> Query { get; set; } = default!;

    [Parameter]
    public Func<TView, string> Format { get; set; } = v => v.ToString()!;

    public int Renders { get; private set; }

    public LiveQuery<TView>? Last { get; private set; }

    public ConcurrentQueue<Exception> RenderErrors { get; } = new();

    public int LastEnumerated { get; private set; }

#pragma warning disable LIVESET001 // Test probe methods forward caller-supplied arguments + dependencies.
    public LiveQuery<TView> Live<TKey>(
        Func<IObservable<IChangeSet<TView, TKey>>> pipeline,
        IReadOnlyList<ILiveStatus>? waitFor = null,
        IComparer<TView>? order = null,
        object? dependencies = null,
        IEqualityComparer<TView>? comparer = null)
        where TKey : notnull =>
        waitFor is null
            ? UseLiveQuery(pipeline, order, dependencies, comparer, key: "probe")
            : UseLiveQuery(pipeline, waitFor, order, dependencies, comparer, key: "probe");

    public LiveQuery<TView> Stream<TKey>(
        Func<LiveStream<TView, TKey>> query,
        IComparer<TView>? order = null,
        int? limit = null)
        where TKey : notnull =>
        UseLiveQuery(query, order, limit, key: "probe");

    public LiveValue<T> Value<T>(Func<IObservable<T>> value, T initial, object? dependencies = null) =>
        UseLiveValue(value, initial, dependencies, key: "value");
#pragma warning restore LIVESET001

    public void Status(params ReadOnlySpan<ILiveStatus> tables) => ObserveStatus(tables);

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        Renders++;
        var query = Last = Query(this);
        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "class", query.IsLoading ? "loading" : "ready");
        if (query.Error is { } error)
        {
            builder.AddContent(2, $"error:{error.Message}");
        }

        var count = 0;
        try
        {
            foreach (var item in query.Items)
            {
                builder.OpenElement(3, "span");
                builder.AddContent(4, Format(item));
                builder.CloseElement();
                count++;
                Thread.SpinWait(20); // widen the window for concurrent producers
            }
        }
        catch (InvalidOperationException ex)
        {
            RenderErrors.Enqueue(ex);
        }

        LastEnumerated = count;
        builder.CloseElement();
    }
}

/// <summary>Updates a row from a click handler.</summary>
public sealed class ClickProbe : LiveComponentBase
{
    [Parameter]
    public FakeLiveTable<Row, int> Table { get; set; } = default!;

    public int Renders { get; private set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        Renders++;
        var rows = UseLiveQuery(() => Table.Connect(), SortById.Instance);
        builder.OpenElement(0, "button");
        builder.AddAttribute(1, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => Table.Upsert(new Row(1, "clicked"))));
        builder.AddContent(2, string.Join(",", rows.Items.Select(r => r.Title)));
        builder.CloseElement();
    }
}

/// <summary>Shows or hides a child (to exercise disposal through the renderer).</summary>
public sealed class Toggle : ComponentBase
{
    [Parameter]
    public bool Show { get; set; } = true;

    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        if (Show)
        {
            builder.AddContent(0, ChildContent);
        }
    }
}

/// <summary>Persists a table and then queries it, as a page would.</summary>
public sealed class SeededPage : LiveComponentBase
{
    [Inject]
    private ILiveTable<Row, int> Table { get; set; } = default!;

    public bool SeedingEnabled { get; private set; }

    protected override void OnInitialized() => SeedingEnabled = UsePersistedTable(Table);

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        var rows = UseLiveQuery(() => Table.Connect(), [Table], SortById.Instance);
        builder.AddContent(0, $"{(rows.IsLoading ? "loading" : "ready")}:{string.Join(",", rows.Items.Select(r => r.Title))}");
    }
}

/// <summary>A component that can't inherit LiveComponentBase.</summary>
public sealed class BinderProbe : ComponentBase, IDisposable
{
    private LiveBinder? _live;

    [Parameter]
    public FakeLiveTable<Row, int> Table { get; set; } = default!;

    public LiveBinder Live => _live ??= new LiveBinder(InvokeAsync, StateHasChanged);

    public void Dispose() => _live?.Dispose();

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        var count = Live.UseLiveValue(() => Table.Connect().Count(), 0);
        builder.AddContent(0, $"count:{count.Value}");
    }
}

public sealed class SortById : IComparer<Row>
{
    public static readonly SortById Instance = new();

    public int Compare(Row? x, Row? y) => (x?.Id ?? 0).CompareTo(y?.Id ?? 0);
}
