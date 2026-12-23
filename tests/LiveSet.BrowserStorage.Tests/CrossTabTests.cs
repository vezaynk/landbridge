using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicData;
using LiveSet.BrowserStorage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace LiveSet.BrowserStorage.Tests;

/// <summary>Cross-tab sync and IndexedDB, against a fake browser whose tabs share storage like a real origin does.</summary>
public sealed class CrossTabTests
{
    [Fact]
    public async Task LocalStorage_AnotherTabsWrites_AppearAsSyncedRows()
    {
        var browser = new FakeBrowser();
        using var a = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        using var b = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        await a.Loaded();
        await b.Loaded();
        await browser.Watching(2);

        await a.Table.Insert(new Note(1, "from A")).IsPersisted;
        await browser.Settled();
        // The other tab applies the batch on its scope gate, after the store notification returns.
        await WaitUntil(() => b.Cache.Lookup(1).HasValue && b.Cache.Lookup(1).Value.Text == "from A");
        Assert.Equal("from A", b.Cache.Lookup(1).Value.Text);

        // B's next save now includes A's row instead of overwriting it.
        await b.Table.Insert(new Note(2, "from B")).IsPersisted;
        await browser.Settled();
        await WaitUntil(() => a.Cache.Count == 2);
        Assert.Equal([1, 2], a.Cache.Keys.Order());
        Assert.Equal(["1", "2"], JsonNode.Parse(browser.Local["notes"])!.AsObject().Select(p => p.Key).Order());

        await a.Table.Delete(1).IsPersisted;
        await browser.Settled();
        await WaitUntil(() => b.Cache.Count == 1);
        Assert.Equal([2], b.Cache.Keys);
    }

    [Fact]
    public async Task LocalStorage_AMissedEvent_LosesNoRows_AndTheNextSaveShowsThem()
    {
        var browser = new FakeBrowser();
        using var a = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        using var b = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        await a.Loaded();
        await b.Loaded();
        await browser.Watching(2);

        // B's circuit is reconnecting (or its page is frozen): A's writes reach storage, but no event reaches B.
        browser.DropEvents = true;
        for (var id = 1; id <= 5; id++)
        {
            await a.Table.Insert(new Note(id, "from A")).IsPersisted;
        }

        browser.DropEvents = false;
        Assert.Empty(b.Cache.Items);

        await b.Table.Insert(new Note(6, "from B")).IsPersisted;

        Assert.Equal(["1", "2", "3", "4", "5", "6"], browser.LocalNames("notes"));
        await WaitUntil(() => a.Cache.Count == 6 && b.Cache.Count == 6);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalStorage_TabsSavingAtOnce_KeepEveryRow(bool withModule)
    {
        // Without the module there is no lock, but a save still starts from what is stored; the fake runs one JS call at a
        // time, so without the module the tabs take turns here.
        var browser = new FakeBrowser { NoModule = !withModule };
        using var a = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        using var b = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        await a.Loaded();
        await b.Loaded();

        async Task Add(Tab tab, int from)
        {
            for (var id = from; id < from + 10; id++)
            {
                await tab.Table.Insert(new Note(id, "x")).IsPersisted;
            }
        }

        if (withModule)
        {
            await Task.WhenAll(Add(a, 1), Add(b, 11));
        }
        else
        {
            await Add(a, 1);
            await Add(b, 11);
            await a.Table.Update(1, n => n with { Text = "edited" }).IsPersisted;
        }

        Assert.Equal(20, browser.LocalNames("notes").Length);
    }

    [Fact]
    public async Task LocalStorage_ARowAnotherTabDeleted_DoesNotComeBack()
    {
        var browser = new FakeBrowser();
        browser.Local["notes"] = """{"1":{"Id":1,"Text":"one"},"2":{"Id":2,"Text":"two"}}""";
        using var a = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        using var b = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        await a.Loaded();
        await b.Loaded();
        await browser.Watching(2);

        browser.DropEvents = true;
        await a.Table.Delete(1).IsPersisted;
        browser.DropEvents = false;
        await b.Table.Update(2, n => n with { Text = "TWO" }).IsPersisted;

        Assert.Equal(["2"], browser.LocalNames("notes"));
        await WaitUntil(() => b.Cache.Count == 1);
    }

    [Fact]
    public async Task LocalStorage_AnOlderTab_KeepsTheFieldsItDoesNotKnow_OnRowsItDoesNotEdit()
    {
        var browser = new FakeBrowser();
        browser.Local["notes"] = """{"1":{"Id":1,"Text":"one","Color":"red"},"2":{"Id":2,"Text":"two","Size":9007199254740993}}""";
        using var a = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        await a.Loaded();

        await a.Table.Update(1, n => n with { Text = "ONE" }).IsPersisted;

        Assert.Equal("""{"1":{"Id":1,"Text":"ONE"},"2":{"Id":2,"Text":"two","Size":9007199254740993}}""", browser.Local["notes"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalStorage_AReplyThatNeverArrived_IsNotTakenAsSeen(bool read)
    {
        // The page ran the call, but its reply was lost with the connection. The store must not go on as if it knew what
        // the page then held.
        var browser = new FakeBrowser();
        using var a = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        await a.Loaded();
        await browser.Watching(1);

        if (read)
        {
            browser.Local["notes"] = """{"1":{"Id":1,"Text":"other tab"}}""";
            browser.LoseNextReply = "read";
            browser.Raise(new FakeTab(browser), "storage", "notes", null);
            await browser.Settled();
        }
        else
        {
            browser.LoseNextReply = "write";
            await Assert.ThrowsAsync<JSException>(() => a.Table.Insert(new Note(1, "landed")).IsPersisted);
        }

        await a.Table.Insert(new Note(2, "two")).IsPersisted;
        Assert.Equal(["1", "2"], browser.LocalNames("notes"));
        await WaitUntil(() => a.Cache.Count == 2);
    }

    [Fact]
    public async Task AChangeMessage_IsAnsweredBeforeTheRowsAreRead()
    {
        // The page sends a message again when it gets no answer in time, so a slow read must not hold the answer back.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var js = new FakeTab(new FakeBrowser());
        using var watch = StorageWatch.Start(js, "watchStorage", "notes", "notes", _ => { reads++; return hold.Task; }, NullLogger.Instance);
        await watch.Listening;

        watch.Receive(null);

        Assert.Equal(1, reads);
        Assert.False(hold.Task.IsCompleted);
        hold.SetResult();
    }

    [Fact]
    public async Task LocalStorage_ValueReplacedByAnUnreadableOne_IsSetAsideBeforeTheSave()
    {
        var browser = new FakeBrowser();
        using var a = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        await a.Loaded();
        browser.Local["notes"] = "not json";

        await a.Table.Insert(new Note(1, "one")).IsPersisted;

        Assert.Equal("not json", browser.Local["notes.unreadable"]);
        Assert.Equal(["1"], browser.LocalNames("notes"));
    }

    [Fact]
    public async Task SessionStorage_IsNotWatched()
    {
        var browser = new FakeBrowser();
        using var a = Tab.Open(browser, t => t.SessionStorage("notes", TestJson.Default.Note));
        await a.Loaded();
        await Task.Delay(50);
        Assert.Equal(0, browser.Listeners);
    }

    [Fact]
    public async Task IndexedDB_WritesOnlyChangedRows_AndAnotherTabReadsOnlyThose()
    {
        var browser = new FakeBrowser();
        browser.Database("notes")["1"] = """{"Id":1,"Text":"one"}""";
        browser.Database("notes")["2"] = """{"Id":2,"Text":"two"}""";
        using var a = Tab.Open(browser, t => t.IndexedDB("notes", TestJson.Default.Note));
        using var b = Tab.Open(browser, t => t.IndexedDB("notes", TestJson.Default.Note));
        await a.Loaded();
        await b.Loaded();
        await browser.Watching(2);
        Assert.Equal(["one", "two"], b.Cache.Items.OrderBy(n => n.Id).Select(n => n.Text));

        await a.Table.Update(2, n => n with { Text = "TWO" }).IsPersisted;
        await a.Table.Insert(new Note(3, "three")).IsPersisted;
        await a.Table.Delete(1).IsPersisted;
        await browser.Settled();
        await WaitUntil(() => b.Cache.Count == 2 && b.Cache.Lookup(2).HasValue && b.Cache.Lookup(2).Value.Text == "TWO");

        Assert.Equal(["2", "3", "-1"], browser.Applies.Select(x => x.Tab == a.Js ? x.Summary : "other"));
        Assert.Equal(["2", "3", "1"], browser.Reads.Where(r => r.Tab == b.Js).Select(r => string.Join(',', r.Names)));
        Assert.Equal([2, 3], b.Cache.Keys.Order());
        Assert.Equal("TWO", b.Cache.Lookup(2).Value.Text);
        Assert.Equal(["2", "3"], browser.Database("notes").Keys.Order());
    }

    [Fact]
    public async Task IndexedDB_FailedWrite_RollsBack_AndOtherTabsHearNothing()
    {
        var browser = new FakeBrowser();
        using var a = Tab.Open(browser, t => t.IndexedDB("notes", TestJson.Default.Note));
        using var b = Tab.Open(browser, t => t.IndexedDB("notes", TestJson.Default.Note));
        await a.Loaded();
        await b.Loaded();
        await browser.Watching(2);

        browser.FailWrites = true;
        var tx = a.Table.Insert(new Note(1, "lost"));
        await Assert.ThrowsAsync<JSException>(() => tx.IsPersisted);
        await browser.Settled();

        Assert.Empty(a.Cache.Items);
        Assert.Empty(b.Cache.Items);
        Assert.Empty(browser.Database("notes"));
    }

    [Fact]
    public async Task IndexedDB_UnreadableRecords_AreSkippedAndLeftAlone()
    {
        var browser = new FakeBrowser();
        browser.Database("notes")["1"] = """{"Id":1,"Text":"ok"}""";
        browser.Database("notes")["2"] = """{"Id":"not a number"}""";
        using var a = Tab.Open(browser, t => t.IndexedDB("notes", TestJson.Default.Note));
        await a.Loaded();

        await a.Table.Update(1, n => n with { Text = "OK" }).IsPersisted;

        Assert.Equal([1], a.Cache.Keys);
        Assert.Equal("""{"Id":"not a number"}""", browser.Database("notes")["2"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteBeforeTheListenerIsInstalled_IsInTheFirstRead(bool indexedDb)
    {
        var browser = new FakeBrowser();
        var install = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.ListenerInstall = install.Task;
        using var b = Tab.Open(browser, t =>
        {
            if (indexedDb)
            {
                t.IndexedDB("notes", TestJson.Default.Note);
            }
            else
            {
                t.LocalStorage("notes", TestJson.Default.Note);
            }
        });

        await Task.Delay(50);
        Assert.Equal(0, browser.SnapshotReads); // B doesn't read before it can hear other tabs

        // Another tab writes while B's listener isn't up yet: no event reaches B.
        if (indexedDb)
        {
            browser.Database("notes")["1"] = """{"Id":1,"Text":"early"}""";
        }
        else
        {
            browser.Local["notes"] = """{"1":{"Id":1,"Text":"early"}}""";
        }

        install.SetResult();
        await b.Loaded();
        Assert.Equal("early", b.Cache.Lookup(1).Value.Text);
    }

    [Fact]
    public async Task IndexedDB_NumbersBeyondJsPrecision_SurviveAReload()
    {
        var browser = new FakeBrowser();
        var row = new Big(9007199254740993, 1234567890.123456789012345m);
        using (var a = BigTab.Open(browser))
        {
            await a.Loaded();
            await a.Table.Insert(row).IsPersisted;
        }

        using var reopened = BigTab.Open(browser);
        await reopened.Loaded();
        Assert.Equal(row, reopened.Table.Lookup(9007199254740993).Value);
    }

    [Fact]
    public async Task IndexedDB_AnotherTabsRecordThisTabCantRead_LeavesTheTable_AndStaysStored()
    {
        var browser = new FakeBrowser();
        browser.Database("notes")["1"] = """{"Id":1,"Text":"one"}""";
        browser.Database("notes")["2"] = """{"Id":2,"Text":"two"}""";
        using var b = Tab.Open(browser, t => t.IndexedDB("notes", TestJson.Default.Note));
        await b.Loaded();
        await browser.Watching(1);

        // A newer tab writes record 1 in a shape this tab can't read.
        browser.Database("notes")["1"] = """{"Id":1,"Text":{"rich":true}}""";
        browser.Raise(new FakeTab(browser), "idb", "notes", """["1"]""");
        await browser.Settled();
        await WaitUntil(() => b.Cache.Count == 1);

        Assert.Equal([2], b.Cache.Keys);
        await b.Table.Update(2, n => n with { Text = "TWO" }).IsPersisted;
        Assert.Equal("""{"Id":1,"Text":{"rich":true}}""", browser.Database("notes")["1"]);
    }

    [Fact]
    public async Task IndexedDB_AWriteThatInsertsAndDeletesAKey_LeavesARecordItCantRead_Alone()
    {
        var browser = new FakeBrowser();
        browser.Database("notes")["1"] = """{"Id":1,"Text":"one"}""";
        browser.Database("notes")["5"] = """{"Id":5,"Text":{"rich":true}}"""; // another tab's shape; this tab skips it
        using var a = Tab.Open(browser, t => t.IndexedDB("notes", TestJson.Default.Note));
        await a.Loaded();
        Assert.Equal([1], a.Cache.Keys);

        // One write: insert 5 and delete it again (a net no-op for key 5), and update 1.
        var transactions = a.Services.GetRequiredService<ILiveTransactions>();
        await transactions.Execute(b =>
        {
            b.Insert(a.Table, new Note(5, "five"));
            b.Delete(a.Table, 5);
            b.Update(a.Table, 1, n => n with { Text = "ONE" });
        }).IsPersisted;

        Assert.Equal("""{"Id":5,"Text":{"rich":true}}""", browser.Database("notes")["5"]);
        Assert.Contains("ONE", browser.Database("notes")["1"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task IndexedDB_CancellingAWriteInFlight_WaitsForIt_SoItCanBeUndoneAfterIt()
    {
        var browser = new FakeBrowser();
        var store = new IndexedDbStore<Note, int>(new FakeTab(browser), "notes", TestJson.Default.Note, n => n.Id);
        await store.LoadAsync(CancellationToken.None);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.HoldApply = hold.Task;

        using var cancel = new CancellationTokenSource();
        var apply = store.ApplyAsync([new Note(5, "five")], [], cancel.Token).AsTask();
        await Task.Delay(20);
        await cancel.CancelAsync();
        await Task.Delay(20);

        // Abandoning the call would let an undo race the write it undoes; the store waits for the page instead.
        Assert.False(apply.IsCompleted);
        hold.SetResult();
        await apply;
        Assert.True(browser.Database("notes").ContainsKey("5"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AListenerThatFailsToInstall_ReleasesItsDotNetReference(bool indexedDb)
    {
        var browser = new FakeBrowser { FailListen = true };
        using var tab = Tab.Open(browser, t =>
        {
            if (indexedDb)
            {
                t.IndexedDB("notes", TestJson.Default.Note);
            }
            else
            {
                t.LocalStorage("notes", TestJson.Default.Note);
            }
        });
        await tab.Loaded();

        var reference = Assert.Single(browser.ListenerReferences);
        Assert.Throws<ObjectDisposedException>(() => reference.Value);
    }

    [Fact]
    public async Task LocalStorage_FailedReload_KeepsTheUnreadableRowsItPreserves()
    {
        var browser = new FakeBrowser();
        browser.Local["notes"] = """{"1":{"Id":1,"Text":"ok"},"2":{"Id":"not a number"}}""";
        using var a = Tab.Open(browser, t => t.LocalStorage("notes", TestJson.Default.Note));
        await a.Loaded();
        await browser.Watching(1);

        browser.FailNextGetItem = true;
        browser.Raise(new FakeTab(browser), "storage", "notes", null); // the reload's read fails
        await browser.Settled();

        await a.Table.Insert(new Note(3, "three")).IsPersisted;
        var saved = JsonNode.Parse(browser.Local["notes"])!.AsObject();
        Assert.Equal(["1", "2", "3"], saved.Select(p => p.Key).Order());
        Assert.Equal("""{"Id":"not a number"}""", saved["2"]!.ToJsonString());
    }

    [Fact]
    public async Task ClosingATab_RemovesItsListener()
    {
        var browser = new FakeBrowser();
        var a = Tab.Open(browser, t => t.IndexedDB("notes", TestJson.Default.Note));
        await a.Loaded();
        await browser.Watching(1);

        a.Dispose();
        for (var i = 0; i < 200 && browser.Listeners > 0; i++)
        {
            await Task.Delay(5);
        }

        Assert.Equal(0, browser.Listeners);
    }

    private sealed class Tab : IDisposable
    {
        private readonly ServiceProvider _root;
        private readonly IServiceScope _scope;

        private Tab(ServiceProvider root, FakeTab js)
        {
            _root = root;
            Js = js;
            _scope = root.CreateScope();
            Table = _scope.ServiceProvider.GetRequiredService<ILiveTable<Note, int>>();
            Cache = Table.Connect().AsObservableCache();
        }

        public FakeTab Js { get; }

        public ILiveTable<Note, int> Table { get; }

        public IObservableCache<Note, int> Cache { get; }

        public IServiceProvider Services => _scope.ServiceProvider;

        public static Tab Open(FakeBrowser browser, Action<LiveTableBuilder<Note, int>> configure)
        {
            var js = new FakeTab(browser);
            var services = new ServiceCollection();
            services.AddSingleton<IJSRuntime>(js);
            services.AddLiveSet().AddTable<Note, int>(n => n.Id, configure);
            return new Tab(services.BuildServiceProvider(), js);
        }

        public async Task Loaded()
        {
            for (var i = 0; i < 200 && !((ILiveStatus)Table).IsSynced; i++)
            {
                await Task.Delay(10);
            }

            Assert.True(((ILiveStatus)Table).IsSynced);
        }

        public void Dispose()
        {
            Cache.Dispose();
            _scope.Dispose();
            _root.Dispose();
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(5);
        }
    }

    private sealed class BigTab : IDisposable
    {
        private readonly ServiceProvider _root;
        private readonly IServiceScope _scope;

        private BigTab(ServiceProvider root)
        {
            _root = root;
            _scope = root.CreateScope();
            Table = _scope.ServiceProvider.GetRequiredService<ILiveTable<Big, long>>();
        }

        public ILiveTable<Big, long> Table { get; }

        public static BigTab Open(FakeBrowser browser)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IJSRuntime>(new FakeTab(browser));
            services.AddLiveSet().AddTable<Big, long>(n => n.Id, t => t.IndexedDB("big", TestJson.Default.Big));
            return new BigTab(services.BuildServiceProvider());
        }

        public async Task Loaded()
        {
            using var watch = Table.Connect().Subscribe(_ => { });
            for (var i = 0; i < 200 && !((ILiveStatus)Table).IsSynced; i++)
            {
                await Task.Delay(10);
            }

            Assert.True(((ILiveStatus)Table).IsSynced);
        }

        public void Dispose()
        {
            _scope.Dispose();
            _root.Dispose();
        }
    }

    /// <summary>One origin: localStorage and IndexedDB shared by its tabs, with storage events and broadcast channels.</summary>
    private sealed class FakeBrowser
    {
        private readonly Lock _gate = new();
        private readonly List<Task> _deliveries = [];

        // Each listener hears messages in the order they were posted, as with a real storage event or BroadcastChannel.
        private readonly Dictionary<DotNetObjectReference<StorageWatch>, Task> _lastDelivery = [];
        private readonly Dictionary<string, Dictionary<string, string>> _databases = [];
        private readonly List<(FakeTab Tab, string Kind, string Name, DotNetObjectReference<StorageWatch> Listener)> _listeners = [];

        public Dictionary<string, string> Local { get; } = [];

        /// <summary>The names of the rows stored under a localStorage key.</summary>
        public string[] LocalNames(string key) => [.. JsonNode.Parse(Local[key])!.AsObject().Select(p => p.Key).Order()];

        /// <summary>While set, other tabs don't hear about writes (a circuit reconnecting, a frozen page).</summary>
        public bool DropEvents { get; set; }

        /// <summary>The module can't be loaded.</summary>
        public bool NoModule { get; set; }

        /// <summary>The next call of this function on a localStorage handle runs, but its reply is lost.</summary>
        public string? LoseNextReply { get; set; }

        public List<(FakeTab Tab, string Summary)> Applies { get; } = [];

        public List<(FakeTab Tab, string[] Names)> Reads { get; } = [];

        public bool FailWrites { get; set; }

        public bool FailNextGetItem { get; set; }

        /// <summary>When set, <c>idbApply</c> waits for it before writing (a slow IndexedDB transaction).</summary>
        public Task? HoldApply { get; set; }

        /// <summary>The <c>watchStorage</c>/<c>idbWatch</c> listener references passed in, kept even when installing fails.</summary>
        public List<DotNetObjectReference<StorageWatch>> ListenerReferences { get; } = [];

        /// <summary>When set, installing a listener throws (no BroadcastChannel, a closed circuit).</summary>
        public bool FailListen { get; set; }

        /// <summary>Listener installs wait for this (a slow module import or JS call).</summary>
        public Task ListenerInstall { get; set; } = Task.CompletedTask;

        /// <summary>Full reads of stored rows (<c>getItem</c>, <c>idbReadAll</c>).</summary>
        public int SnapshotReads;

        public int Listeners
        {
            get
            {
                lock (_gate)
                {
                    return _listeners.Count;
                }
            }
        }

        public Dictionary<string, string> Database(string name)
        {
            lock (_gate)
            {
                if (!_databases.TryGetValue(name, out var database))
                {
                    _databases[name] = database = [];
                }

                return database;
            }
        }

        public async Task Watching(int count)
        {
            for (var i = 0; i < 200 && Listeners < count; i++)
            {
                await Task.Delay(5);
            }

            Assert.Equal(count, Listeners);
        }

        public async Task Settled()
        {
            while (true)
            {
                Task[] pending;
                lock (_gate)
                {
                    pending = [.. _deliveries];
                    _deliveries.Clear();
                }

                if (pending.Length == 0)
                {
                    return;
                }

                await Task.WhenAll(pending);
            }
        }

        public IJSObjectReference Listen(FakeTab tab, string kind, string name, DotNetObjectReference<StorageWatch> listener)
        {
            var entry = (tab, kind, name, listener);
            lock (_gate)
            {
                _listeners.Add(entry);
            }

            return new Handle(this, tab, name, () =>
            {
                lock (_gate)
                {
                    _listeners.Remove(entry);
                }
            });
        }

        // Like the storage event and BroadcastChannel: every other tab listening to the same target hears it.
        public void Raise(FakeTab writer, string kind, string name, string? names)
        {
            if (DropEvents)
            {
                return;
            }

            lock (_gate)
            {
                foreach (var (tab, listenerKind, listenerName, listener) in _listeners)
                {
                    if (tab != writer && listenerKind == kind && listenerName == name)
                    {
                        var previous = _lastDelivery.GetValueOrDefault(listener, Task.CompletedTask);
                        var delivery = previous.ContinueWith(_ => listener.Value.OnChanged(names), TaskScheduler.Default).Unwrap();
                        _lastDelivery[listener] = delivery;
                        _deliveries.Add(delivery);
                    }
                }
            }
        }

        // What watchStorage returns: read, write and dispose, as in liveset-browser-storage.js.
        private sealed class Handle(FakeBrowser browser, FakeTab tab, string key, Action dispose) : IJSObjectReference
        {
            private (int Version, string? Text)? _seen;

            public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) =>
                InvokeAsync<TValue>(identifier, CancellationToken.None, args);

            public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            {
                if (identifier == "dispose")
                {
                    dispose();
                    return ValueTask.FromResult(default(TValue)!);
                }

                return new ValueTask<TValue>(RunAsync<TValue>(identifier, args!));
            }

            private async Task<TValue> RunAsync<TValue>(string identifier, object?[] args)
            {
                await Task.Yield();
                string? reply;
                lock (browser._gate)
                {
                    reply = identifier switch
                    {
                        "read" => Read((int)args[0]!),
                        "write" => Write((int)args[0]!, (string)args[1]!, (int)args[2]!),
                        _ => throw new InvalidOperationException(identifier),
                    };
                    if (browser.LoseNextReply == identifier)
                    {
                        browser.LoseNextReply = null;
                        throw new JSException("The connection was lost.");
                    }
                }

                return (TValue)(object?)reply!;
            }

            private string? Read(int version)
            {
                Interlocked.Increment(ref browser.SnapshotReads);
                if (browser.FailNextGetItem)
                {
                    browser.FailNextGetItem = false;
                    throw new JSException("SecurityError");
                }

                var text = browser.Local.GetValueOrDefault(key);
                _seen = (version, text);
                return text;
            }

            private string? Write(int held, string text, int version)
            {
                var current = browser.Local.GetValueOrDefault(key);
                if (_seen != (held, current))
                {
                    _seen = (version, current);
                    return current ?? "";
                }

                browser.Local[key] = text;
                _seen = (version, text);
                browser.Raise(tab, "storage", key, null);
                return null;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeTab(FakeBrowser browser) : IJSRuntime, IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        // Like JSRuntime: a cancelled token fails the call before it starts, and cancelling later fails the .NET task
        // while the page goes on running the call.
        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<TValue>(cancellationToken);
            }

            var call = RunAsync<TValue>(identifier, args);
            return cancellationToken.CanBeCanceled ? new ValueTask<TValue>(call.WaitAsync(cancellationToken)) : new ValueTask<TValue>(call);
        }

        private async Task<TValue> RunAsync<TValue>(string identifier, object?[]? args)
        {
            await Task.Yield();
            args ??= [];
            object? result;
            switch (identifier)
            {
                case "import":
                    if (browser.NoModule)
                    {
                        throw new JSException("Failed to fetch dynamically imported module");
                    }

                    Assert.Equal("./_content/LiveSet.BrowserStorage/liveset-browser-storage.js", args[0]);
                    result = this;
                    break;
                case "localStorage.getItem":
                    Interlocked.Increment(ref browser.SnapshotReads);
                    if (browser.FailNextGetItem)
                    {
                        browser.FailNextGetItem = false;
                        throw new JSException("SecurityError");
                    }

                    result = browser.Local.GetValueOrDefault((string)args[0]!);
                    break;
                case "localStorage.setItem":
                    browser.Local[(string)args[0]!] = (string)args[1]!;
                    browser.Raise(this, "storage", (string)args[0]!, null);
                    result = null;
                    break;
                case "sessionStorage.getItem":
                    result = null;
                    break;
                case "watchStorage":
                    await browser.ListenerInstall;
                    browser.ListenerReferences.Add((DotNetObjectReference<StorageWatch>)args[1]!);
                    if (browser.FailListen)
                    {
                        throw new JSException("BroadcastChannel is not defined");
                    }

                    result = browser.Listen(this, "storage", (string)args[0]!, (DotNetObjectReference<StorageWatch>)args[1]!);
                    break;
                case "idbWatch":
                    await browser.ListenerInstall;
                    browser.ListenerReferences.Add((DotNetObjectReference<StorageWatch>)args[1]!);
                    if (browser.FailListen)
                    {
                        throw new JSException("BroadcastChannel is not defined");
                    }

                    result = browser.Listen(this, "idb", (string)args[0]!, (DotNetObjectReference<StorageWatch>)args[1]!);
                    break;
                case "idbReadAll":
                    Interlocked.Increment(ref browser.SnapshotReads);
                    result = Serialize(browser.Database((string)args[0]!));
                    break;
                case "idbRead":
                {
                    var names = (string[])args[1]!;
                    browser.Reads.Add((this, names));
                    var database = browser.Database((string)args[0]!);
                    result = Serialize(names.Where(database.ContainsKey).ToDictionary(n => n, n => database[n]));
                    break;
                }

                case "idbApply":
                {
                    if (browser.HoldApply is { } hold)
                    {
                        await hold;
                    }

                    if (browser.FailWrites)
                    {
                        throw new JSException("QuotaExceededError");
                    }

                    var name = (string)args[0]!;
                    var puts = JsonNode.Parse((string)args[1]!)!.AsObject();
                    var deletes = (string[])args[2]!;
                    var database = browser.Database(name);
                    foreach (var key in deletes)
                    {
                        database.Remove(key);
                    }

                    foreach (var (key, row) in puts)
                    {
                        // Records hold the row's JSON text; anything else would be parsed by JS and lose precision.
                        database[key] = row!.GetValue<string>();
                    }

                    browser.Applies.Add((this, string.Join(' ', puts.Select(p => p.Key).Concat(deletes.Select(d => "-" + d)))));
                    browser.Raise(this, "idb", name, JsonSerializer.Serialize([.. puts.Select(p => p.Key), .. deletes], TestJson.Default.StringArray));
                    result = null;
                    break;
                }

                default:
                    throw new InvalidOperationException(identifier);
            }

            return (TValue)result!;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static string Serialize(Dictionary<string, string> rows) =>
            new JsonObject(rows.Select(r => KeyValuePair.Create(r.Key, (JsonNode?)JsonValue.Create(r.Value)))).ToJsonString();
    }
}
