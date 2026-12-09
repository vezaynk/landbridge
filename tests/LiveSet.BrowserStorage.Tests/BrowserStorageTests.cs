using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace LiveSet.BrowserStorage.Tests;

public sealed record Note(int Id, string Text);

public sealed record Big(long Id, decimal Amount);

[JsonSerializable(typeof(Note))]
[JsonSerializable(typeof(Big))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class TestJson : JsonSerializerContext;

public sealed class BrowserStorageTests
{
    [Fact]
    public async Task RoundTrips_ThroughLocalStorage()
    {
        var js = new FakeStorage();
        using (var app = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note)))
        {
            await app.Loaded();
            await app.Table.Insert(new Note(1, "one")).IsPersisted;
            await app.Table.Insert(new Note(2, "two")).IsPersisted;
            await app.Table.Delete(1).IsPersisted;
        }

        using var stored = JsonDocument.Parse(js.Local["notes"]);
        Assert.Equal("two", stored.RootElement.GetProperty("2").GetProperty("Text").GetString());
        Assert.False(stored.RootElement.TryGetProperty("1", out _));

        using var reopened = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note));
        await reopened.Loaded();
        Assert.Equal("two", Assert.Single(reopened.Cache.Items).Text);
    }

    [Fact]
    public async Task LoadsExistingJson()
    {
        var js = new FakeStorage();
        js.Local["notes"] = """{"5":{"Id":5,"Text":"five"},"6":{"Id":6,"Text":"six"}}""";
        using var app = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        Assert.Equal([5, 6], app.Cache.Keys.Order());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    public async Task UnreadableData_LoadsEmpty_AndIsSetAsideBeforeAnySave(string stored)
    {
        var js = new FakeStorage();
        js.Local["notes"] = stored;
        using var app = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        Assert.Empty(app.Cache.Items);
        Assert.Null(((ILiveStatus)app.Table).Error);
        Assert.Equal(stored, js.Local["notes.unreadable"]);

        await app.Table.Insert(new Note(1, "new")).IsPersisted;
        Assert.Equal(stored, js.Local["notes.unreadable"]);
    }

    [Fact]
    public async Task UnreadableRow_IsSkipped_AndKeptOnSave()
    {
        // Cursor on #400: one bad row used to drop every row, and the next save wrote the empty set back.
        var js = new FakeStorage();
        js.Local["notes"] = """{"1":{"Id":1,"Text":"good"},"2":{"Id":"oops","Text":5}}""";
        using var app = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        Assert.Equal("good", Assert.Single(app.Cache.Items).Text);

        await app.Table.Insert(new Note(3, "three")).IsPersisted;

        using var saved = JsonDocument.Parse(js.Local["notes"]);
        Assert.Equal("good", saved.RootElement.GetProperty("1").GetProperty("Text").GetString());
        Assert.Equal("oops", saved.RootElement.GetProperty("2").GetProperty("Id").GetString());
        Assert.Equal("three", saved.RootElement.GetProperty("3").GetProperty("Text").GetString());
    }

    // Cursor on #400 (BrowserStorageStore.cs:124): a row whose key doesn't format to its property name was loaded,
    // and the next save wrote it under another name, replacing or deleting stored rows.
    [Theory]
    [InlineData("""{"1":{"Text":"a"},"2":{"Text":"b"}}""", new[] { "1", "2" })]                          // no Id
    [InlineData("""{"1":{"id":1,"text":"camel"},"2":{"id":2,"text":"case"}}""", new[] { "1", "2" })]      // key field not bound
    [InlineData("""{"10":{"Id":1,"Text":"only"},"1":{"Id":"bad","Text":"raw"}}""", new[] { "10", "1" })] // wrong name beside a bad row
    public async Task RowNotStoredUnderItsOwnKey_IsKeptVerbatim_AndNotLoaded(string stored, string[] keptNames)
    {
        var js = new FakeStorage();
        js.Local["notes"] = stored;
        using var app = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        Assert.Empty(app.Cache.Items);

        await app.Table.Insert(new Note(4, "four")).IsPersisted;

        using var original = JsonDocument.Parse(stored);
        using var saved = JsonDocument.Parse(js.Local["notes"]);
        foreach (var name in keptNames)
        {
            Assert.Equal(original.RootElement.GetProperty(name).GetRawText(), saved.RootElement.GetProperty(name).GetRawText());
        }

        Assert.Equal("four", saved.RootElement.GetProperty("4").GetProperty("Text").GetString());
    }

    // Cursor on #400 (BrowserStorageStore.cs:127): a null key reached the key format and threw, failing the table.
    // Here the key is Note.Text, which a missing, null or unbound field leaves null.
    [Theory]
    [InlineData("""{"a":{"Id":1,"Text":"a"},"b":{"Id":2}}""")]
    [InlineData("""{"a":{"Id":1,"Text":"a"},"b":{"id":2,"text":"b"}}""")]
    [InlineData("""{"a":{"Id":1,"Text":"a"},"b":{"Id":2,"Text":null}}""")]
    public async Task RowWithANullStringKey_IsKeptVerbatim_AndItsSiblingLoads(string stored)
    {
        var js = new FakeStorage();
        js.Local["notes"] = stored;
        using var app = App<string>.Start(js, n => n.Text, t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        Assert.Equal("a", Assert.Single(app.Cache.Items).Text);

        await app.Table.Insert(new Note(4, "d")).IsPersisted;

        using var original = JsonDocument.Parse(stored);
        using var saved = JsonDocument.Parse(js.Local["notes"]);
        Assert.Equal(original.RootElement.GetProperty("b").GetRawText(), saved.RootElement.GetProperty("b").GetRawText());
        Assert.Equal(["a", "b", "d"], saved.RootElement.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public async Task RowWithANullClassKey_IsKeptVerbatim_AndItsSiblingLoads()
    {
        const string stored = """{"x":{"Id":5},"k1":{"Id":1,"Text":"good"}}""";
        var js = new FakeStorage();
        js.Local["notes"] = stored;
        using var app = App<OpaqueKey>.Start(
            js,
            n => n.Text is null ? null! : new OpaqueKey(n.Id),
            t => t.LocalStorage("notes", TestJson.Default.Note, key => $"k{key.Value}"));
        await app.Loaded();
        Assert.Equal("good", Assert.Single(app.Cache.Items).Text);

        await app.Table.Insert(new Note(2, "two")).IsPersisted;

        using var saved = JsonDocument.Parse(js.Local["notes"]);
        Assert.Equal("""{"Id":5}""", saved.RootElement.GetProperty("x").GetRawText());
        Assert.Equal(["k1", "k2", "x"], saved.RootElement.EnumerateObject().Select(p => p.Name).Order());
    }

    // Cursor on #400 (BrowserStorageStore.cs:130): a repeated name loaded one occurrence and saved another, and an
    // unreadable repeat was dropped by the next save.
    [Theory]
    [InlineData("""{"1":{"Id":1,"Text":"first"},"1":{"Id":1,"Text":"second"},"3":{"Id":3,"Text":"third"}}""", "first")]
    [InlineData("""{"1":{"Id":1,"Text":"keep"},"1":{"Id":"bad","Text":"raw"}}""", "keep")]
    public async Task RepeatedName_LoadsAndSavesTheFirst_AndSetsTheOriginalAside(string stored, string loaded)
    {
        var js = new FakeStorage();
        js.Local["notes"] = stored;
        using var app = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        Assert.Equal(loaded, app.Cache.Lookup(1).Value.Text);

        await app.Table.Insert(new Note(4, "four")).IsPersisted;

        using var saved = JsonDocument.Parse(js.Local["notes"]);
        Assert.Equal(loaded, saved.RootElement.GetProperty("1").GetProperty("Text").GetString());
        Assert.Equal(stored, js.Local["notes.unreadable"]);
    }

    [Fact]
    public async Task TwoRowsWithTheSameKey_LoadOnlyTheOneUnderItsOwnName()
    {
        var js = new FakeStorage();
        js.Local["notes"] = """{"1":{"Id":1,"Text":"keep"},"2":{"Id":1,"Text":"other"}}""";
        using var app = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        Assert.Equal("keep", Assert.Single(app.Cache.Items).Text);

        await app.Table.Insert(new Note(3, "three")).IsPersisted;

        using var saved = JsonDocument.Parse(js.Local["notes"]);
        Assert.Equal("keep", saved.RootElement.GetProperty("1").GetProperty("Text").GetString());
        Assert.Equal("other", saved.RootElement.GetProperty("2").GetProperty("Text").GetString());
    }

    [Fact]
    public async Task KeysWithTheSameStoredName_FailInsteadOfOverwriting()
    {
        // Cursor on #400: a key type without its own ToString() stored every row under the type name.
        var js = new FakeStorage();
        using var app = App<OpaqueKey>.Start(js, n => new OpaqueKey(n.Id), t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        await app.Table.Insert(new Note(1, "one")).IsPersisted;

        var clash = app.Table.Insert(new Note(2, "two"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => clash.IsPersisted);
        Assert.Equal("one", Assert.Single(app.Cache.Items).Text);
        Assert.Contains("\"one\"", js.Local["notes"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeyFormat_StoresEachKeyUnderItsOwnName()
    {
        var js = new FakeStorage();
        using var app = App<OpaqueKey>.Start(js, n => new OpaqueKey(n.Id), t => t.LocalStorage("notes", TestJson.Default.Note, key => $"k{key.Value}"));
        await app.Loaded();
        await app.Table.Insert(new Note(1, "one")).IsPersisted;
        await app.Table.Insert(new Note(2, "two")).IsPersisted;

        using var saved = JsonDocument.Parse(js.Local["notes"]);
        Assert.Equal(["k1", "k2"], saved.RootElement.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public async Task SessionStorage_IsSeparate()
    {
        var js = new FakeStorage();
        using var app = App.Start(js, t => t.SessionStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        await app.Table.Insert(new Note(1, "one")).IsPersisted;
        Assert.True(js.Session.ContainsKey("notes"));
        Assert.False(js.Local.ContainsKey("notes"));
    }

    [Fact]
    public async Task WriteFailure_RollsBack()
    {
        var js = new FakeStorage();
        using var app = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        await app.Table.Insert(new Note(1, "kept")).IsPersisted;

        js.FailWrites = true;
        var tx = app.Table.Update(1, n => n with { Text = "lost" });
        await Assert.ThrowsAsync<JSException>(() => tx.IsPersisted);
        Assert.Equal("kept", Assert.Single(app.Cache.Items).Text);
        Assert.Contains("kept", js.Local["notes"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_WritesLocalStorageOnce_AndRollsBackAllOnFailure()
    {
        var js = new FakeStorage();
        using var app = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();

        await app.Table.Batch(b =>
        {
            b.Insert(new Note(1, "one"));
            b.Insert(new Note(2, "two"));
            b.Insert(new Note(3, "three"));
            b.Update(2, n => n with { Text = "TWO" });
        }).IsPersisted;

        Assert.Equal(1, js.WriteCount);
        Assert.Equal(["one", "three", "TWO"], app.Cache.Items.Select(n => n.Text).Order());

        js.FailWrites = true;
        var failed = app.Table.Batch(b =>
        {
            b.Delete(1);
            b.Delete(2);
            b.Update(3, n => n with { Text = "THREE" });
        });
        await Assert.ThrowsAsync<JSException>(() => failed.IsPersisted);
        Assert.Equal(1, js.WriteCount);
        Assert.Equal(["one", "three", "TWO"], app.Cache.Items.Select(n => n.Text).Order());
    }

    private sealed class App : IDisposable
    {
        private readonly ServiceProvider _root;
        private readonly IServiceScope _scope;

        private App(ServiceProvider root)
        {
            _root = root;
            _scope = root.CreateScope();
            Table = _scope.ServiceProvider.GetRequiredService<ILiveTable<Note, int>>();
            Cache = Table.Connect().AsObservableCache();
        }

        public ILiveTable<Note, int> Table { get; }

        public IObservableCache<Note, int> Cache { get; }

        public static App Start(FakeStorage js, Action<LiveTableBuilder<Note, int>> configure)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IJSRuntime>(js);
            services.AddLiveSet().AddTable<Note, int>(n => n.Id, configure);
            return new App(services.BuildServiceProvider());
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

    /// <summary>A key with value equality but no ToString() of its own.</summary>
    private sealed class OpaqueKey(int value) : IEquatable<OpaqueKey>
    {
        public int Value { get; } = value;

        public bool Equals(OpaqueKey? other) => other is not null && other.Value == Value;

        public override bool Equals(object? obj) => Equals(obj as OpaqueKey);

        public override int GetHashCode() => Value;
    }

    private sealed class App<TKey> : IDisposable
        where TKey : notnull
    {
        private readonly ServiceProvider _root;
        private readonly IServiceScope _scope;

        private App(ServiceProvider root)
        {
            _root = root;
            _scope = root.CreateScope();
            Table = _scope.ServiceProvider.GetRequiredService<ILiveTable<Note, TKey>>();
            Cache = Table.Connect().AsObservableCache();
        }

        public ILiveTable<Note, TKey> Table { get; }

        public IObservableCache<Note, TKey> Cache { get; }

        public static App<TKey> Start(FakeStorage js, Func<Note, TKey> key, Action<LiveTableBuilder<Note, TKey>> configure)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IJSRuntime>(js);
            services.AddLiveSet().AddTable(key, configure);
            return new App<TKey>(services.BuildServiceProvider());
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

    private sealed class FakeStorage : IJSRuntime
    {
        public Dictionary<string, string> Local { get; } = [];

        public Dictionary<string, string> Session { get; } = [];

        public bool FailWrites { get; set; }

        public int WriteCount { get; private set; }

        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            await Task.Yield();
            var (area, method) = identifier.Split('.') is [var a, var m] ? (a, m) : throw new InvalidOperationException(identifier);
            var store = area switch
            {
                "localStorage" => Local,
                "sessionStorage" => Session,
                _ => throw new InvalidOperationException(identifier),
            };
            var key = (string)args![0]!;
            switch (method)
            {
                case "getItem":
                    return (TValue)(object?)store.GetValueOrDefault(key)!;
                case "setItem":
                    if (FailWrites)
                    {
                        throw new JSException("QuotaExceededError");
                    }

                    store[key] = (string)args[1]!;
                    WriteCount++;
                    return default!;
                default:
                    throw new InvalidOperationException(identifier);
            }
        }
    }
}
