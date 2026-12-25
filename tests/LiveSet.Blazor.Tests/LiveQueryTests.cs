using System.Reactive.Linq;
using System.Reactive.Subjects;
using Bunit;
using DynamicData;
using DynamicData.Aggregation;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor.Tests;

/// <summary>Spec §8.1, §8.2 and §12.4 against stub tables.</summary>
public sealed class LiveQueryTests : IAsyncDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly FakeLiveTable<Row, int> _table = new(r => r.Id);

    public async ValueTask DisposeAsync()
    {
        await _ctx.DisposeAsync();
        _table.Dispose();
    }

    private IRenderedComponent<QueryProbe<TView>> Render<TView>(Func<QueryProbe<TView>, LiveQuery<TView>> query, Func<TView, string>? format = null)
        where TView : notnull =>
        _ctx.Render<QueryProbe<TView>>(p =>
        {
            p.Add(x => x.Query, query);
            if (format is not null)
            {
                p.Add(x => x.Format, format);
            }
        });

    [Fact]
    public void ReplayingSource_ShowsRowsInTheFirstRender_WithoutASecondRender()
    {
        _table.Upsert(new Row(1, "a"), new Row(2, "b"));

        var cut = Render<Row>(p => p.Live(() => _table.Connect(), order: SortById.Instance), r => r.Title);

        Assert.Equal(1, cut.Instance.Renders);
        Assert.Equal(["a", "b"], cut.FindAll("span").Select(e => e.TextContent));
    }

    [Fact]
    public async Task FilteredOutChange_RendersZeroTimes_VisibleChange_RendersOnce()
    {
        _table.Upsert(new Row(1, "a"));
        var cut = Render<Row>(p => p.Live(() => _table.Connect().Filter(r => !r.Done), order: SortById.Instance), r => r.Title);
        Assert.Equal(1, cut.Instance.Renders);

        // Background producer, filtered out.
        await Task.Run(() => _table.Upsert(new Row(2, "hidden", Done: true)));
        await DispatcherIdle(cut);
        Assert.Equal(1, cut.Instance.Renders);

        await Task.Run(() => _table.Upsert(new Row(3, "shown")));
        cut.WaitForAssertion(() => Assert.Equal(["a", "shown"], cut.FindAll("span").Select(e => e.TextContent)));
        await DispatcherIdle(cut);
        Assert.Equal(2, cut.Instance.Renders);
    }

    [Fact]
    public async Task UnprojectedColumnChange_RendersZeroTimes()
    {
        _table.Upsert(new Row(1, "a", Note: "n1"));
        var cut = Render<RowView>(p => p.Live(() => _table.Connect().Transform(r => new RowView(r.Id, r.Title))), v => v.Title);
        Assert.Equal(1, cut.Instance.Renders);

        await Task.Run(() => _table.Upsert(new Row(1, "a", Note: "n2")));
        await DispatcherIdle(cut);
        Assert.Equal(1, cut.Instance.Renders);

        await Task.Run(() => _table.Upsert(new Row(1, "A", Note: "n2")));
        cut.WaitForAssertion(() => Assert.Equal("A", cut.Find("span").TextContent));
        await DispatcherIdle(cut);
        Assert.Equal(2, cut.Instance.Renders);
    }

    [Fact]
    public async Task PerQueryComparer_SuppressesUpdatesItConsidersEqual()
    {
        _table.Upsert(new Row(1, "a"));
        var byId = EqualityComparer<Row>.Create((x, y) => x?.Id == y?.Id, r => r.Id);
        var cut = Render<Row>(p => p.Live(() => _table.Connect(), comparer: byId), r => r.Title);

        await Task.Run(() => _table.Upsert(new Row(1, "changed")));
        await DispatcherIdle(cut);

        Assert.Equal(1, cut.Instance.Renders);
        Assert.Equal("a", cut.Find("span").TextContent);
    }

    [Fact]
    public async Task EmptyTableBecomingSynced_RendersOnce_AndWaitForClearsIsLoading()
    {
        var cut = Render<Row>(p => p.Live(() => _table.Connect(), waitFor: [_table]));
        Assert.True(cut.Instance.Last!.IsLoading);
        Assert.Contains("loading", cut.Markup);
        Assert.Equal(1, cut.Instance.Renders);

        await Task.Run(() => _table.SetSynced());

        cut.WaitForAssertion(() => Assert.Contains("ready", cut.Markup));
        Assert.False(cut.Instance.Last!.IsLoading);
        Assert.Empty(cut.Instance.Last.Items);
        await DispatcherIdle(cut);
        Assert.Equal(2, cut.Instance.Renders);
    }

    [Fact]
    public async Task ObserveStatus_RendersOnEmptyTableSynced_ErrorAndPendingCount_Once_Each()
    {
        var cut = Render<Row>(p =>
        {
            p.Status(_table, _table); // observed once
            return p.Live(() => Observable.Never<IChangeSet<Row, int>>());
        });
        Assert.Equal(1, cut.Instance.Renders);

        await Task.Run(() => _table.SetSynced());
        cut.WaitForAssertion(() => Assert.Equal(2, cut.Instance.Renders));

        await Task.Run(() => _table.SetPending(1));
        cut.WaitForAssertion(() => Assert.Equal(3, cut.Instance.Renders));

        await Task.Run(() => _table.SetError(new InvalidOperationException("x")));
        cut.WaitForAssertion(() => Assert.Equal(4, cut.Instance.Renders));

        // Re-observing the same table across renders doesn't add subscriptions.
        Assert.Equal(3, _table.SubscriberCount - _table.RowSubscriptions.Count);
    }

    [Fact]
    public void WaitFor_IsLoadingStaysUntilEveryTableSynced_AndSurfacesTableErrors()
    {
        var other = new FakeStatus();
        var cut = Render<Row>(p => p.Live(() => _table.Connect(), waitFor: [_table, other]));

        _table.SetSynced();
        cut.WaitForAssertion(() => Assert.Equal(1, cut.Instance.Renders));
        Assert.True(cut.Instance.Last!.IsLoading);

        other.SetSynced();
        cut.WaitForAssertion(() => Assert.False(cut.Instance.Last!.IsLoading));

        // Latched: a table going back to not-synced doesn't flash loading.
        other.SetSynced(false);
        Assert.False(cut.Instance.Last!.IsLoading);

        other.SetError(new InvalidOperationException("table down"));
        cut.WaitForAssertion(() => Assert.Contains("error:table down", cut.Markup));
        other.Dispose();
    }

    [Fact]
    public async Task WaitForLoadAsync_CompletesWhenSynced()
    {
        var cut = Render<Row>(p => p.Live(() => _table.Connect(), waitFor: [_table]));
        var wait = cut.Instance.Last!.WaitForLoadAsync();
        Assert.False(wait.IsCompleted);

        _table.SetSynced();

        await wait.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void PipelineError_IsReported()
    {
        var subject = new Subject<IChangeSet<Row, int>>();
        var cut = Render<Row>(p => p.Live(() => subject));

        subject.OnError(new InvalidOperationException("pipeline broke"));

        cut.WaitForAssertion(() => Assert.Contains("error:pipeline broke", cut.Markup));
    }

    // Cursor (PR #394, LiveQuery.cs:259): the same instance compares equal to itself, so a mutated object whose sort key
    // changed (a Refresh) stayed put.
    [Fact]
    public void Order_MutatedInstanceWithANewSortKey_Moves()
    {
        using var table = new FakeLiveTable<Ranked, int>(r => r.Id);
        var (a, b, c) = (new Ranked(1) { Rank = 1 }, new Ranked(2) { Rank = 2 }, new Ranked(3) { Rank = 3 });
        table.Upsert(a, b, c);
        var byRank = Comparer<Ranked>.Create((x, y) => x!.Rank.CompareTo(y!.Rank));
        var cut = Render<Ranked>(p => p.Live(() => table.Connect(), order: byRank), r => r.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(["1", "2", "3"], cut.FindAll("span").Select(e => e.TextContent));

        a.Rank = 9;
        table.Refresh(a);

        cut.WaitForAssertion(() => Assert.Equal(["2", "3", "1"], cut.FindAll("span").Select(e => e.TextContent)));
    }

    // Cursor (PR #394, LiveQuery.cs:259): value-equal views under different keys were confused for each other.
    [Fact]
    public void Order_ValueEqualViewsUnderDifferentKeys_AreNeverConfused()
    {
        _table.Upsert(new Row(1, "Ann"), new Row(2, "Ann"));
        var byCity = Comparer<CityView>.Create((x, y) => string.CompareOrdinal(x!.City, y!.City));
        var cut = Render<CityView>(
            p => p.Live(() => _table.Connect().Transform(r => new CityView("Paris", r.Title, r.Id)), order: byCity),
            v => $"{v.Id}:{v.Name}");
        Assert.Equal(["1:Ann", "2:Ann"], cut.FindAll("span").Select(e => e.TextContent));

        _table.Upsert(new Row(2, "Bea"));
        cut.WaitForAssertion(() => Assert.Equal(["1:Ann", "2:Bea"], cut.FindAll("span").Select(e => e.TextContent)));

        _table.Remove(1);
        cut.WaitForAssertion(() => Assert.Equal(["2:Bea"], cut.FindAll("span").Select(e => e.TextContent)));
    }

    // Cursor (PR #394, LiveQuery.cs:382): equal struct views have no identity, so slots must be found by key.
    [Fact]
    public void Order_EqualStructViewsUnderDifferentKeys_AreTrackedByKey()
    {
        _table.Upsert(new Row(1, "Ann"), new Row(2, "Ann"));
        var byCity = Comparer<CityStruct>.Create((x, y) => string.CompareOrdinal(x.City, y.City));
        var cut = Render<CityStruct>(
            p => p.Live(() => _table.Connect().Transform(r => new CityStruct(r.Done ? "Athens" : "Paris", r.Title)), order: byCity),
            v => $"{v.City}:{v.Name}");
        Assert.Equal(["Paris:Ann", "Paris:Ann"], cut.FindAll("span").Select(e => e.TextContent));

        _table.Upsert(new Row(2, "Bea"));
        cut.WaitForAssertion(() => Assert.Equal(["Paris:Ann", "Paris:Bea"], cut.FindAll("span").Select(e => e.TextContent)));

        _table.Upsert(new Row(1, "Ann", Done: true));
        cut.WaitForAssertion(() => Assert.Equal(["Athens:Ann", "Paris:Bea"], cut.FindAll("span").Select(e => e.TextContent)));

        _table.Remove(2);
        cut.WaitForAssertion(() => Assert.Equal(["Athens:Ann"], cut.FindAll("span").Select(e => e.TextContent)));
    }

    public readonly record struct CityStruct(string City, string Name);

    // Cursor (PR #394, LiveQueryTests.cs:53): a render the change queued may not have run yet; flush the dispatcher (it
    // runs work in order) before asserting that none was requested.
    internal static async Task DispatcherIdle<T>(IRenderedComponent<T> cut)
        where T : Microsoft.AspNetCore.Components.IComponent
    {
        await cut.InvokeAsync(() => { });
        await cut.InvokeAsync(() => { });
    }

    public sealed class Ranked(int id)
    {
        public int Id { get; } = id;

        public int Rank { get; set; }
    }

    // Value equality ignores Id on purpose: two keys can hold equal views.
    public sealed record CityView(string City, string Name, int Id)
    {
        public bool Equals(CityView? other) => other is not null && City == other.City && Name == other.Name;

        public override int GetHashCode() => HashCode.Combine(City, Name);
    }

    [Fact]
    public void Order_UpdateThatKeepsTheSortKey_KeepsTheRowsPlaceAmongTies()
    {
        var byDone = Comparer<Row>.Create((x, y) => x!.Done.CompareTo(y!.Done));
        _table.Upsert(new Row(1, "a"), new Row(2, "b"), new Row(3, "c"));
        var cut = Render<Row>(p => p.Live(() => _table.Connect(), order: byDone), r => r.Title);
        Assert.Equal(["a", "b", "c"], cut.FindAll("span").Select(e => e.TextContent));

        _table.Upsert(new Row(1, "a2"));

        cut.WaitForAssertion(() => Assert.Equal(["a2", "b", "c"], cut.FindAll("span").Select(e => e.TextContent)));

        // A sort-key change still moves it.
        _table.Upsert(new Row(1, "a3", Done: true));
        cut.WaitForAssertion(() => Assert.Equal(["b", "c", "a3"], cut.FindAll("span").Select(e => e.TextContent)));
    }

    [Fact]
    public void Order_KeepsItemsSorted_ThroughUpdatesAndRemoves()
    {
        var byTitle = Comparer<Row>.Create((x, y) => string.CompareOrdinal(x!.Title, y!.Title));
        _table.Upsert(new Row(1, "c"), new Row(2, "a"), new Row(3, "b"));
        var cut = Render<Row>(p => p.Live(() => _table.Connect(), order: byTitle), r => r.Title);
        Assert.Equal(["a", "b", "c"], cut.FindAll("span").Select(e => e.TextContent));

        _table.Upsert(new Row(2, "z"));
        _table.Remove(3);
        _table.Upsert(new Row(4, "b"));

        cut.WaitForAssertion(() => Assert.Equal(["b", "c", "z"], cut.FindAll("span").Select(e => e.TextContent)));
    }

    [Fact]
    public void Pipeline_IsBuiltOncePerCallSite_AndRebuiltOnlyWhenTheInputChanges()
    {
        var builds = 0;
        var deps = "a";
        var cut = Render<Row>(p => p.Live(
            () =>
            {
                builds++;
                return _table.Connect();
            },
            input: deps));

        cut.Render();
        cut.Render();
        Assert.Equal(1, builds);
        Assert.Equal(1, _table.RowSubscriptions.Count);

        deps = "b";
        cut.Render();
        Assert.Equal(2, builds);
        Assert.Equal(1, _table.RowSubscriptions.Count); // the old pipeline was released
    }

    [Fact]
    public void InputChange_SubscribesTheNewPipelineBeforeReleasingTheOld_WithNoEmptyRender()
    {
        _table.Upsert(new Row(1, "a"), new Row(2, "b"));
        var deps = "x";
        var counts = new List<int>();
        var cut = Render<Row>(p =>
        {
            var q = p.Live(() => _table.Connect(), input: deps);
            counts.Add(q.Items.Count);
            return q;
        });
        Assert.Equal(1, _table.RowSubscriptions.Count);
        _table.RowSubscriptions.ResetMin();

        deps = "y";
        cut.Render();

        Assert.Equal(1, _table.RowSubscriptions.Min); // never dropped to 0
        Assert.Equal(1, _table.RowSubscriptions.Count);
        Assert.All(counts, c => Assert.Equal(2, c));
    }

    [Fact]
    public async Task ReactiveVar_SetFromTheDispatcher_ShowsInTheSameRender()
    {
        _table.Upsert(new Row(1, "apple"), new Row(2, "banana"));
        using var search = new ReactiveVar<string>("");
        var cut = Render<Row>(
            p => p.Live(() => _table.Connect().Filter(search, (r, s) => r.Title.Contains(s, StringComparison.Ordinal)), order: SortById.Instance),
            r => r.Title);
        var before = cut.Instance.Renders;

        await cut.InvokeAsync(() => search.Value = "ban");

        Assert.Equal(["banana"], cut.FindAll("span").Select(e => e.TextContent));
        Assert.Equal(before + 1, cut.Instance.Renders);
    }

    [Fact]
    public void EventHandlerChange_IsAppliedInline_InTheHandlersSingleRender()
    {
        _table.Upsert(new Row(1, "before"));
        var cut = _ctx.Render<ClickProbe>(p => p.Add(x => x.Table, _table));
        Assert.Equal(1, cut.Instance.Renders);

        cut.Find("button").Click();

        // No WaitForAssertion: the change is visible as soon as the handler returns, after exactly one render.
        Assert.Equal("clicked", cut.Find("button").TextContent);
        Assert.Equal(2, cut.Instance.Renders);
    }

    [Fact]
    public async Task BackgroundChanges_WhileTheDispatcherIsBusy_CoalesceIntoOneRender()
    {
        var cut = Render<Row>(p => p.Live(() => _table.Connect()));
        var before = cut.Instance.Renders;

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var busy = Task.Run(() => cut.InvokeAsync(() =>
        {
            entered.Set();
            release.Wait();
        }));
        entered.Wait();

        for (var i = 1; i <= 50; i++)
        {
            _table.Upsert(new Row(i, $"r{i}"));
        }

        release.Set();
        await busy;
        cut.WaitForAssertion(() => Assert.Equal(50, cut.Instance.Last!.Items.Count));
        await DispatcherIdle(cut);

        Assert.Equal(before + 1, cut.Instance.Renders);
    }

    [Fact]
    public async Task ConcurrentBackgroundUpdates_DuringRendering_NeverMutateTheRenderedSnapshot()
    {
        var cut = Render<Row>(p => p.Live(() => _table.Connect(), order: SortById.Instance));

        const int producers = 4;
        const int perProducer = 300;
        var produce = Enumerable.Range(0, producers).Select(p => Task.Run(() =>
        {
            for (var i = 0; i < perProducer; i++)
            {
                var id = (p * perProducer) + i;
                _table.Upsert(new Row(id, $"r{id}"));
                if (i % 7 == 0)
                {
                    _table.Remove(id);
                    _table.Upsert(new Row(id, $"r{id}"));
                }
            }
        })).ToArray();

        // Meanwhile, force renders that enumerate Items.
        var renders = Task.Run(async () =>
        {
            while (!produce.All(t => t.IsCompleted))
            {
                await cut.InvokeAsync(() => cut.Render());
            }
        });

        await Task.WhenAll(produce);
        await renders;

        cut.WaitForAssertion(() => Assert.Equal(producers * perProducer, cut.Instance.LastEnumerated), TimeSpan.FromSeconds(10));
        Assert.Empty(cut.Instance.RenderErrors);
        var ids = cut.Instance.Last!.Items.Select(r => r.Id).ToArray();
        Assert.Equal(ids.Order(), ids);
    }

    [Fact]
    public void Disposal_ReleasesEverySubscriptionSynchronously()
    {
        var other = new FakeStatus();
        var cut = _ctx.Render<Toggle>(p => p.AddChildContent<QueryProbe<Row>>(c => c.Add(x => x.Query, probe =>
        {
            probe.Status(other);
            probe.Value(() => _table.Connect().Count(), 0);
            return probe.Live(() => _table.Connect(), waitFor: [_table]);
        })));
        Assert.True(_table.SubscriberCount > 0);
        Assert.True(other.Subscriptions.Count > 0);

        cut.Render(p => p.Add(x => x.Show, false));

        // Synchronous: no WaitForAssertion.
        Assert.Equal(0, _table.SubscriberCount);
        Assert.Equal(0, other.Subscriptions.Count);

        // Late producers are ignored.
        _table.Upsert(new Row(1, "late"));
        _table.SetSynced();
        other.Dispose();
    }

    [Fact]
    public async Task LiveValue_GatesOnEquality()
    {
        var subject = new BehaviorSubject<int>(1);
        var cut = _ctx.Render<QueryProbe<Row>>(p => p.Add(x => x.Query, probe =>
        {
            var value = probe.Value(() => subject, 0);
            return probe.Live(() => Observable.Return(new ChangeSet<Row, int>([new Change<Row, int>(ChangeReason.Add, value.Value, new Row(value.Value, "v"))])), input: value.Value);
        }));
        Assert.Equal(1, cut.Instance.Renders);

        await Task.Run(() => subject.OnNext(1));
        await DispatcherIdle(cut);
        Assert.Equal(1, cut.Instance.Renders);

        await Task.Run(() => subject.OnNext(2));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.Instance.Renders));
    }

    [Fact]
    public async Task LiveBinder_WorksForComponentsThatCantInherit()
    {
        var cut = _ctx.Render<BinderProbe>(p => p.Add(x => x.Table, _table));
        Assert.Equal("count:0", cut.Markup);

        await Task.Run(() => _table.Upsert(new Row(1, "a"), new Row(2, "b")));
        cut.WaitForAssertion(() => Assert.Equal("count:2", cut.Markup));

        cut.Instance.Dispose();
        Assert.Equal(0, _table.SubscriberCount);
    }

    [Fact]
    public void LiveBinder_DisposedRenderer_IsSwallowed_AndFaultsAreObserved()
    {
        var disposedRenderer = new LiveBinder(_ => throw new ObjectDisposedException("renderer"), () => { });
        var faulting = new LiveBinder(_ => Task.FromException(new InvalidOperationException("dispatch failed")), () => { });
        var q1 = disposedRenderer.LiveQuery(_table, static t => t.Connect());
        var q2 = faulting.LiveQuery(_table, static t => t.Connect());

        _table.Upsert(new Row(1, "a")); // must not throw
        _table.Upsert(new Row(2, "b"));

        Assert.Empty(q1.Items);
        Assert.Empty(q2.Items);
        disposedRenderer.Dispose();
        faulting.Dispose();
        Assert.Equal(0, _table.SubscriberCount);
    }

    [Fact]
    public void LiveBinder_HooksOnOneLineAreIndependent_AndAKeyAddsToTheCallSite()
    {
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        var one = new ReactiveVar<int>(1);
        var two = new ReactiveVar<int>(2);

        // Two hooks on one line.
        var (a, b) = (binder.LiveValue(one, static v => v, 0), binder.LiveValue(two, static v => v, 0));
        Assert.Equal((1, 2), (a.Value, b.Value));

        // A one-line conditional switches with its condition.
        int Pick(bool first) => (first ? binder.LiveValue(one, static v => v, 0) : binder.LiveValue(two, static v => v, 0)).Value;
        Assert.Equal((1, 2, 1), (Pick(true), Pick(false), Pick(true)));

        // Two hooks in a loop body can share the item's key, and each item keeps its own.
        foreach (var item in new[] { "x", "y" })
        {
            var left = binder.LiveValue(one, static v => v, 0, key: item);
            var right = binder.LiveValue(two, static v => v, 0, key: item);
            Assert.Equal((1, 2), (left.Value, right.Value));
        }

        // Rows of two tables with the same key expression, on one line and over several renders.
        using var other = new FakeLiveTable<Row, int>(r => r.Id);
        const int id = 1;
        (LiveRow<Row> First, LiveRow<Row> Second) Rows() => (binder.LiveRow(_table, id), binder.LiveRow(other, id));
        var rows = Rows();
        Assert.NotSame(rows.First, rows.Second);
        Assert.Equal(rows, Rows());

        // The same query with different limits or inputs, on one line: both stay live over several renders.
        (LiveQuery<Row> One, LiveQuery<Row> Two) Limits() => (binder.LiveQuery(_table, limit: 1), binder.LiveQuery(_table, limit: 2));
        (LiveValue<int> X, LiveValue<int> Y) Deps() => (binder.LiveValue((one, "x"), static x => x.one, 0), binder.LiveValue((one, "y"), static x => x.one, 0));
        var limits = Limits();
        var deps = Deps();
        Assert.Equal(limits, Limits());
        Assert.Equal(deps, Deps());
        _table.Upsert(new Row(1, "a"), new Row(2, "b"), new Row(3, "c"));
        one.Value = 7;
        Assert.Equal((1, 2), (limits.One.Count, limits.Two.Count));
        Assert.Equal((7, 7), (deps.X.Value, deps.Y.Value));

        // The same call again, as on the next render, is the same binding.
        var before = binder.ActiveBindings;
        LiveValue<int> Again() => binder.LiveValue(one, static v => v, 0);
        Assert.Same(Again(), Again());
        Assert.Equal(before + 1, binder.ActiveBindings);
    }

    [Fact]
    public void AnInputIsComparedByValue_AndAReactiveVarInItUpdatesTheRunningQuery()
    {
        _table.Upsert(new Row(1, "a"), new Row(2, "b"), new Row(3, "ab"));
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        using var search = new ReactiveVar<string>("a");
        LiveQuery<Row> Query(int minId) => binder.LiveQuery((_table, minId, search), static x => x._table.Query().Filter(r => r.Id >= x.minId).Filter(x.search, static (r, s) => r.Title.Contains(s, StringComparison.Ordinal)));
        LiveValue<int> Count(int minId) => binder.LiveValue((_table, minId), static x => x._table.Connect().Filter(r => r.Id >= x.minId).QueryWhenChanged(static q => q.Count), 0);

        var (first, count) = (Query(1), Count(1));
        Assert.Same(first, Query(1));
        Assert.Same(count, Count(1));
        Assert.Equal([1, 3], first.Select(r => r.Id).Order());

        search.Value = "b";
        Assert.Same(first, Query(1));
        Assert.Equal([2, 3], first.Select(r => r.Id).Order());

        Assert.NotSame(first, Query(3));
        Assert.NotSame(count, Count(3));
        Assert.Equal([3], Query(3).Select(r => r.Id));
        Assert.Equal((3, 1), (count.Value, Count(3).Value));
        Assert.Equal(2, binder.ActiveBindings);
    }

    [Fact]
    public void AnOrderInTheInput_SortsAgainWhenItChanges()
    {
        _table.Upsert(new Row(1, "b"), new Row(2, "a"), new Row(3, "c"));
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        var ascending = LiveOrder.By((Row r) => r.Title);
        var descending = LiveOrder.ByDescending((Row r) => r.Title);
        LiveQuery<Row> Query(IComparer<Row> order) => binder.LiveQuery((_table, order), static x => x._table.Query(), order);

        Assert.Equal(["a", "b", "c"], Query(ascending).Select(r => r.Title));
        Assert.Equal(["c", "b", "a"], Query(descending).Select(r => r.Title));
    }

    [Fact]
    public void SameLineHooks_ThatDifferInOneArgument_AreIndependent()
    {
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        using var synced = new FakeLiveTable<Row, int>(r => r.Id);
        using var unsynced = new FakeLiveTable<Row, int>(r => r.Id);
        synced.SetSynced(true);
        _table.Upsert(new Row(1, "a", Note: "old"));
        var byTitle = EqualityComparer<Row>.Create((x, y) => x?.Title == y?.Title, r => r.Title.GetHashCode(StringComparison.Ordinal));
        var all = EqualityComparer<Row>.Default;
        var never = new ReactiveVar<int>(0).Skip(1);

        (LiveQuery<Row> A, LiveQuery<Row> B) Waits() => (binder.LiveQuery(_table, static t => t.Connect(), waitFor: [synced]), binder.LiveQuery(_table, static t => t.Connect(), waitFor: [unsynced]));
        (LiveQuery<Row> A, LiveQuery<Row> B) Queries() => (binder.LiveQuery(_table, comparer: byTitle), binder.LiveQuery(_table, comparer: all));
        (LiveRow<Row> A, LiveRow<Row> B) Rows() => (binder.LiveRow(_table, 1, byTitle), binder.LiveRow(_table, 1, all));
        (LiveValue<int> A, LiveValue<int> B) Values() => (binder.LiveValue(never, static v => v, 1), binder.LiveValue(never, static v => v, 2));
        (ReactiveVar<Row> A, ReactiveVar<Row> B) Vars(Row row) => (binder.ReactiveVar(row, byTitle), binder.ReactiveVar(row, all));

        var (waits, queries, rows, values) = (Waits(), Queries(), Rows(), Values());
        Vars(new Row(1, "a", Note: "old"));
        Assert.Equal((waits, queries, rows, values), (Waits(), Queries(), Rows(), Values()));

        var edited = new Row(1, "a", Note: "new");
        _table.Upsert(edited);
        var vars = Vars(edited);

        Assert.Equal((false, true), (waits.A.IsLoading, waits.B.IsLoading));
        Assert.Equal(("old", "new"), (queries.A.Items[0].Note, queries.B.Items[0].Note));
        Assert.Equal(("old", "new"), (rows.A.Value!.Note, rows.B.Value!.Note));
        Assert.Equal((1, 2), (values.A.Value, values.B.Value));
        Assert.Equal(("old", "new"), (vars.A.Value.Note, vars.B.Value.Note));
    }

    [Fact]
    public void LiveBinder_CallSitesAreIndependent_AndKeysTellRepeatsApart()
    {
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });
        var a = binder.LiveQuery(_table, static t => t.Connect());
        var b = binder.LiveQuery(_table, static t => t.Connect());
        Assert.NotSame(a, b);
        Assert.Equal(2, binder.ActiveBindings);

        for (var i = 0; i < 3; i++)
        {
            binder.LiveQuery(_table, static t => t.Connect(), key: $"k{i % 2}");
        }

        Assert.Equal(4, binder.ActiveBindings);
        binder.Dispose();
        Assert.Equal(0, _table.SubscriberCount);
        Assert.Throws<ObjectDisposedException>(() => binder.LiveQuery(_table, static t => t.Connect()));
    }

    [Fact]
    public void Services_AreNotRequired_ForHooks()
    {
        // LiveComponentBase resolves services lazily: hooks work without AddLiveSet().
        Assert.Null(_ctx.Services.GetService<LiveSeedState>());
        _table.Upsert(new Row(1, "a"));
        var cut = Render<Row>(p => p.Live(() => _table.Connect()), r => r.Title);
        Assert.Equal("a", cut.Find("span").TextContent);
    }

    [Fact]
    public void UnreadItems_DoNotCauseSpuriousRendersOnSubsequentStatusTicks()
    {
        var renders = 0;
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => renders++);
        var query = binder.LiveQuery(_table, static t => t.Connect(), waitFor: [_table]);
        Assert.True(query.IsLoading);

        // Latch IsLoading off first so a subsequent SetSynced(false) genuinely emits through IsSyncedChanged
        // and runs ApplyPending() without changing IsLoading or Error.
        _table.SetSynced(true);
        Assert.False(query.IsLoading);

        _table.Upsert(new Row(1, "a"));
        var rendersAfterRows = renders;
        Assert.True(rendersAfterRows >= 2);

        // Do not read query.Items; an unchanged status tick must not re-trigger StateHasChanged from a stuck _rowsDirty flag.
        _table.SetSynced(false);
        Assert.False(query.IsLoading);
        Assert.Equal(rendersAfterRows, renders);

        Assert.Equal("a", Assert.Single(query.Items).Title);
    }

    [Fact]
    public void PacedMutations_ValidatesNullArgumentsOnRerender()
    {
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<Row, int>(r => r.Id, b => b.Local([new Row(1, "a")]));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var tx = scope.ServiceProvider.GetRequiredService<ILiveTransactions>();
        using var binder = new LiveBinder(a => { a(); return Task.CompletedTask; }, () => { });

        var strategy = LivePacingStrategy.Debounce(TimeSpan.FromMilliseconds(50));
        _ = binder.PacedMutations<string>(tx, (_, _) => { }, _ => Task.CompletedTask, strategy, key: "p");

        Assert.Throws<ArgumentNullException>(() => binder.PacedMutations<string>(tx, null!, _ => Task.CompletedTask, strategy, key: "p"));
        Assert.Throws<ArgumentNullException>(() => binder.PacedMutations<string>(tx, (_, _) => { }, null!, strategy, key: "p"));
        Assert.Throws<ArgumentNullException>(() => binder.PacedMutations<string>(tx, (_, _) => { }, _ => Task.CompletedTask, null!, key: "p"));
    }
}
