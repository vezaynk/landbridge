using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace LiveSet.BrowserStorage.Tests;

public sealed record Note(int Id, string Text);

[JsonSerializable(typeof(Note))]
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
    public async Task UnreadableData_LoadsEmpty(string stored)
    {
        var js = new FakeStorage();
        js.Local["notes"] = stored;
        using var app = App.Start(js, t => t.LocalStorage("notes", TestJson.Default.Note));
        await app.Loaded();
        Assert.Empty(app.Cache.Items);
        Assert.Null(((ILiveStatus)app.Table).Error);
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

    private sealed class FakeStorage : IJSRuntime
    {
        public Dictionary<string, string> Local { get; } = [];

        public Dictionary<string, string> Session { get; } = [];

        public bool FailWrites { get; set; }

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
                    return default!;
                default:
                    throw new InvalidOperationException(identifier);
            }
        }
    }
}
