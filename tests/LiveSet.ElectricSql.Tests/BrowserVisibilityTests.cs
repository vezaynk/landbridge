using System.Diagnostics.CodeAnalysis;
using ElectricSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace LiveSet.ElectricSql.Tests;

public sealed class BrowserVisibilityTests
{
    [Fact]
    public async Task Subscribe_AppliesInitialState_AndForwardsTransitionsUntilUnsubscribed()
    {
        var js = new FakeVisibilityJsRuntime(initialCode: -7); // negative => initially hidden, listenerId = 7
        await using var visibility = new BrowserVisibility(js);

        var statesA = new List<RuntimeVisibilityState>();
        var statesB = new List<RuntimeVisibilityState>();

        using var subA = visibility.Subscribe(statesA.Add);
        await js.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("./_content/LiveSet.ElectricSql/electric-visibility.js", js.ImportedPath);
        Assert.Equal(RuntimeVisibilityState.Hidden, visibility.CurrentState);
        Assert.Equal([RuntimeVisibilityState.Hidden], statesA);

        var subB = visibility.Subscribe(statesB.Add);
        Assert.Equal(1, js.SubscribeCalls); // module imported & subscribed once across multiple listeners

        // Duplicate hidden notification is ignored.
        visibility.OnVisibilityChanged(true);
        Assert.Single(statesA);
        Assert.Empty(statesB);

        // Transition to visible reaches both subscribers.
        js.SimulateDomVisibilityChange(hidden: false);
        Assert.Equal(RuntimeVisibilityState.Visible, visibility.CurrentState);
        Assert.Equal([RuntimeVisibilityState.Hidden, RuntimeVisibilityState.Visible], statesA);
        Assert.Equal([RuntimeVisibilityState.Visible], statesB);

        // Unsubscribing B stops notifications to B only.
        subB.Dispose();
        js.SimulateDomVisibilityChange(hidden: true);
        Assert.Equal([RuntimeVisibilityState.Hidden, RuntimeVisibilityState.Visible, RuntimeVisibilityState.Hidden], statesA);
        Assert.Equal([RuntimeVisibilityState.Visible], statesB);

        await visibility.DisposeAsync();
        Assert.Equal([7], js.UnsubscribedIds);
        Assert.True(js.ModuleDisposed);
    }

    [Fact]
    public async Task DisposeAsync_WaitsForInFlightStart_AndRemovesDomListener()
    {
        var subscribeGate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var js = new FakeVisibilityJsRuntime(initialCode: 42, subscribeGate: subscribeGate.Task);
        var visibility = new BrowserVisibility(js);

        using var sub = visibility.Subscribe(_ => { });
        var disposeTask = visibility.DisposeAsync().AsTask();
        Assert.False(disposeTask.IsCompleted);

        subscribeGate.SetResult(42);
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([42], js.UnsubscribedIds);
        Assert.True(js.ModuleDisposed);
    }

    [Fact]
    public async Task StartFailure_StaysVisible_WithoutThrowing()
    {
        var js = new FakeVisibilityJsRuntime(initialCode: 1, failImport: true);
        await using var visibility = new BrowserVisibility(js);

        var notified = false;
        using var sub = visibility.Subscribe(_ => notified = true);
        await js.ImportAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RuntimeVisibilityState.Visible, visibility.CurrentState);
        Assert.False(notified);
    }

    [Fact]
    public async Task AddElectricBrowserVisibility_RegistersOnlyInBrowser_AndPreservesExplicitAdapter()
    {
        var serverServices = new ServiceCollection();
        serverServices.AddSingleton<IJSRuntime>(new FakeVisibilityJsRuntime(initialCode: 1));
        serverServices.AddElectricSql(o => o.BaseUri = new Uri("http://localhost:3000"));
        serverServices.AddElectricBrowserVisibilityCore(isBrowser: false);

        await using (var serverProvider = serverServices.BuildServiceProvider())
        {
            var opts = serverProvider.GetRequiredService<IOptions<ElectricClientOptions>>().Value;
            Assert.Null(opts.RuntimeVisibility);
            Assert.Null(serverProvider.GetService<BrowserVisibility>());
        }

        var browserServices = new ServiceCollection();
        browserServices.AddSingleton<IJSRuntime>(new FakeVisibilityJsRuntime(initialCode: 1));
        browserServices.AddElectricSql(o => o.BaseUri = new Uri("http://localhost:3000"));
        browserServices.AddElectricBrowserVisibilityCore(isBrowser: true);

        await using (var browserProvider = browserServices.BuildServiceProvider())
        {
            var opts = browserProvider.GetRequiredService<IOptions<ElectricClientOptions>>().Value;
            var adapter = browserProvider.GetRequiredService<BrowserVisibility>();
            Assert.Same(adapter, opts.RuntimeVisibility);
        }

        var custom = new CustomVisibility();
        var overrideServices = new ServiceCollection();
        overrideServices.AddSingleton<IJSRuntime>(new FakeVisibilityJsRuntime(initialCode: 1));
        overrideServices.AddElectricSql(o =>
        {
            o.BaseUri = new Uri("http://localhost:3000");
            o.RuntimeVisibility = custom;
        });
        overrideServices.AddElectricBrowserVisibilityCore(isBrowser: true);

        await using (var overrideProvider = overrideServices.BuildServiceProvider())
        {
            var opts = overrideProvider.GetRequiredService<IOptions<ElectricClientOptions>>().Value;
            Assert.Same(custom, opts.RuntimeVisibility);
        }
    }

    private sealed class CustomVisibility : IRuntimeVisibility
    {
        public RuntimeVisibilityState CurrentState => RuntimeVisibilityState.Visible;

        public IDisposable Subscribe(Action<RuntimeVisibilityState> onChange) => EmptyDisposable.Instance;

        private sealed class EmptyDisposable : IDisposable
        {
            public static readonly EmptyDisposable Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class FakeVisibilityJsRuntime(int initialCode, Task<int>? subscribeGate = null, bool failImport = false) : IJSRuntime
    {
        private readonly FakeModule _module = new(initialCode, subscribeGate);

        public string? ImportedPath { get; private set; }

        public int SubscribeCalls => _module.SubscribeCalls;

        public List<int> UnsubscribedIds => _module.UnsubscribedIds;

        public bool ModuleDisposed => _module.Disposed;

        public TaskCompletionSource ImportAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Subscribed => _module.Subscribed;

        public void SimulateDomVisibilityChange(bool hidden) => _module.LastReference?.Value.OnVisibilityChanged(hidden);

        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "import")
            {
                ImportedPath = (string?)args?[0];
                ImportAttempted.TrySetResult();
                if (failImport)
                {
                    throw new InvalidOperationException("Prerendering without JS interop.");
                }

                return new((TValue)(object)_module);
            }

            throw new NotSupportedException(identifier);
        }

        private sealed class FakeModule(int initialCode, Task<int>? subscribeGate) : IJSObjectReference
        {
            public int SubscribeCalls { get; private set; }

            public List<int> UnsubscribedIds { get; } = [];

            public bool Disposed { get; private set; }

            public DotNetObjectReference<BrowserVisibility>? LastReference { get; private set; }

            public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, object?[]? args) =>
                InvokeAsync<TValue>(identifier, CancellationToken.None, args);

            public async ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            {
                switch (identifier)
                {
                    case "subscribe":
                        SubscribeCalls++;
                        LastReference = (DotNetObjectReference<BrowserVisibility>?)args?[0];
                        var code = subscribeGate is not null ? await subscribeGate.ConfigureAwait(false) : initialCode;
                        Subscribed.TrySetResult();
                        return (TValue)(object)code;

                    case "unsubscribe":
                        UnsubscribedIds.Add((int)args![0]!);
                        return default!;

                    default:
                        throw new NotSupportedException(identifier);
                }
            }

            public ValueTask DisposeAsync()
            {
                Disposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }
}
