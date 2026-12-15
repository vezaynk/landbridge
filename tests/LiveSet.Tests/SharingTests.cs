using DynamicData;
using LiveSet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Tests;

public sealed class SharingTests
{
    [Fact]
    public async Task ByKey_SharesOneUpstream_AndTheLastLeaseDisposesIt()
    {
        var sync = new FanSync();
        var creates = 0;
        var sharing = LiveSourceSharing.ByKey<string, int>();
        var factory = sharing.Share(new CountingFactory(() =>
        {
            creates++;
            return new LiveSource<string, int>(sync);
        }));
        var key = new LiveSourceRef("same");

        var first = factory.Create(key, null);
        var second = factory.Create(key, null);
        Assert.Equal(1, creates);

        var seen = new List<string>();
        using var left = first.Sync.Batches.Subscribe(batch => seen.Add("left:" + batch.Upserts[0]));
        using var right = second.Sync.Batches.Subscribe(batch => seen.Add("right:" + batch.Upserts[0]));
        sync.Push(new SyncBatch<string, int>(["row"], [], IsReset: true, IsSynced: true));
        Assert.Equal(["left:row", "right:row"], seen);
        Assert.Equal(0, sync.Disposes);

        await first.DisposeAsync();
        Assert.Equal(0, sync.Disposes);
        await second.DisposeAsync();
        Assert.Equal(1, sync.Disposes);
    }

    [Fact]
    public async Task ByKey_AThrowingSubscriberDoesNotStopTheOtherScope()
    {
        var sync = new FanSync();
        var sharing = LiveSourceSharing.ByKey<string, int>();
        var factory = sharing.Share(new CountingFactory(() => new LiveSource<string, int>(sync)));
        var key = new LiveSourceRef("same");
        var first = factory.Create(key, null);
        var second = factory.Create(key, null);

        var seen = 0;
        using var left = first.Sync.Batches.Subscribe(_ => throw new InvalidOperationException("boom"));
        using var right = second.Sync.Batches.Subscribe(_ => seen++);
        sync.Push(new SyncBatch<string, int>(["row"], [], IsReset: true, IsSynced: true));
        Assert.Equal(1, seen);

        await first.DisposeAsync();
        await second.DisposeAsync();
    }

    [Fact]
    public async Task ByKey_ASubscriberThatThrows_GetsOneOnError_AndNothingAfterIt()
    {
        var sync = new FanSync();
        var sharing = LiveSourceSharing.ByKey<string, int>();
        var factory = sharing.Share(new CountingFactory(() => new LiveSource<string, int>(sync)));
        var key = new LiveSourceRef("same");
        var first = factory.Create(key, null);
        var second = factory.Create(key, null);

        var log = new List<string>();
        using var left = first.Sync.Batches.Subscribe(new LoggingObserver(log, throwOnNext: true));
        var seen = 0;
        using var right = second.Sync.Batches.Subscribe(_ => seen++);
        sync.Push(new SyncBatch<string, int>(["one"], [], IsReset: true, IsSynced: true));
        sync.Push(new SyncBatch<string, int>(["two"], [], IsReset: false, IsSynced: true));

        Assert.Equal(["next:one", "error:boom"], log);
        Assert.Equal(2, seen);

        await first.DisposeAsync();
        await second.DisposeAsync();
    }

    private sealed class LoggingObserver(List<string> log, bool throwOnNext) : IObserver<SyncBatch<string, int>>
    {
        public void OnNext(SyncBatch<string, int> value)
        {
            log.Add("next:" + value.Upserts[0]);
            if (throwOnNext)
            {
                throw new InvalidOperationException("boom");
            }
        }

        public void OnError(Exception error) => log.Add("error:" + error.Message);

        public void OnCompleted() => log.Add("completed");
    }

    [Fact]
    public async Task ByKey_ATerminatedUpstreamIsNotReused()
    {
        var firstSync = new FanSync();
        var secondSync = new FanSync();
        var syncs = new Queue<FanSync>([firstSync, secondSync]);
        var creates = 0;
        var sharing = LiveSourceSharing.ByKey<string, int>();
        var factory = sharing.Share(new CountingFactory(() =>
        {
            creates++;
            return new LiveSource<string, int>(syncs.Dequeue());
        }));
        var key = new LiveSourceRef("same");
        var first = factory.Create(key, null);
        Exception? error = null;
        using var sub = first.Sync.Batches.Subscribe(_ => { }, ex => error = ex);
        firstSync.Fail(new InvalidOperationException("down"));
        Assert.Equal("down", error?.Message);

        var second = factory.Create(key, null);
        Assert.Equal(2, creates);
        var seen = 0;
        using var again = second.Sync.Batches.Subscribe(_ => seen++);
        secondSync.Push(new SyncBatch<string, int>(["row"], [], IsReset: true, IsSynced: true));
        Assert.Equal(1, seen);

        await first.DisposeAsync();
        await second.DisposeAsync();
    }

    [Fact]
    public async Task SourceKey_IsTheResolvedPartition()
    {
        var source = new InMemoryLiveSource<string, string>(row => row);
        source.Default.Reset(["a"]);
        var services = new ServiceCollection();
        services.AddLiveSet().AddTable<string, string>(row => row, table => table.InMemory(source));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var table = scope.ServiceProvider.GetRequiredService<ILiveTable<string, string>>();
        using var cache = table.Connect().AsObservableCache();
        Assert.Equal("a", cache.Lookup("a").Value);
        Assert.Equal(InMemoryLiveSource<string, string>.DefaultKey, table.SourceKey);
    }

    [Fact]
    public async Task ByKey_DisposingLease_UnsubscribesActiveObservers()
    {
        var sync = new FanSync();
        var sharing = LiveSourceSharing.ByKey<string, int>();
        var factory = sharing.Share(new CountingFactory(() => new LiveSource<string, int>(sync)));
        var key = new LiveSourceRef("same");

        var first = factory.Create(key, null);
        var second = factory.Create(key, null);
        var firstSeen = 0;
        var secondSeen = 0;
        using var sub1 = first.Sync.Batches.Subscribe(_ => firstSeen++);
        using var sub2 = second.Sync.Batches.Subscribe(_ => secondSeen++);

        await first.DisposeAsync();
        sync.Push(new SyncBatch<string, int>(["row"], [], IsReset: true, IsSynced: true));
        Assert.Equal(0, firstSeen);
        Assert.Equal(1, secondSeen);

        await second.DisposeAsync();
    }

    private sealed class CountingFactory(Func<LiveSource<string, int>> create) : ILiveSourceFactory<string, int>
    {
        public bool IsRequestDependent => false;

        public LiveSourceRef Resolve(LiveSourceRequest request) => new("same");

        public LiveSource<string, int> Create(LiveSourceRef source, LiveSeed<string>? seed) => create();
    }

    private sealed class FanSync : ILiveSync<string, int>, IObservable<SyncBatch<string, int>>
    {
        private readonly List<IObserver<SyncBatch<string, int>>> _observers = [];

        public int Disposes { get; private set; }

        public IObservable<SyncBatch<string, int>> Batches => this;

        public IDisposable Subscribe(IObserver<SyncBatch<string, int>> observer)
        {
            _observers.Add(observer);
            return new Subscription(() => _observers.Remove(observer));
        }

        public void Push(SyncBatch<string, int> batch)
        {
            foreach (var observer in _observers.ToArray())
            {
                observer.OnNext(batch);
            }
        }

        public void Fail(Exception error)
        {
            foreach (var observer in _observers.ToArray())
            {
                observer.OnError(error);
            }
        }

        public ValueTask DisposeAsync()
        {
            Disposes++;
            return ValueTask.CompletedTask;
        }

        private sealed class Subscription(Action dispose) : IDisposable
        {
            private Action? _dispose = dispose;

            public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
        }
    }
}
