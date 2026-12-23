using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace LiveSet.BrowserStorage;

/// <summary>The package's JS module, imported once per JS runtime (per WebAssembly app or Server circuit).</summary>
internal static class BrowserStorageModule
{
    private const string Path = "./_content/LiveSet.BrowserStorage/liveset-browser-storage.js";
    private static readonly ConditionalWeakTable<IJSRuntime, Task<IJSObjectReference>> Modules = [];

    public static Task<IJSObjectReference> ImportAsync(IJSRuntime js)
    {
        lock (Modules)
        {
            if (Modules.TryGetValue(js, out var module) && !module.IsFaulted && !module.IsCanceled)
            {
                return module;
            }

            module = js.InvokeAsync<IJSObjectReference>("import", Path).AsTask();
            Modules.AddOrUpdate(js, module);
            return module;
        }
    }
}

/// <summary>
/// A JS listener (<c>watchStorage</c> or <c>idbWatch</c>) that calls back into .NET when another tab changes the rows.
/// Starts in the background; a failure to start is logged and leaves the table working without cross-tab sync.
/// </summary>
internal sealed class StorageWatch : IDisposable
{
    private static readonly Action<ILogger, string, Exception?> LogWatchFailed = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(4, "WatchFailed"),
        "Couldn't watch {Target} for changes from other tabs; this tab won't see them until it reloads.");

    private static readonly Action<ILogger, string, Exception?> LogChangeFailed = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(5, "ChangeFailed"),
        "Couldn't apply a change another tab made to {Target}.");

    private abstract record WatchState
    {
        public sealed record Importing : WatchState;

        public sealed record Subscribing(DotNetObjectReference<StorageWatch> Self) : WatchState;

        public sealed record Active(DotNetObjectReference<StorageWatch> Self, IJSObjectReference Handle) : WatchState;

        public sealed record Inactive : WatchState;

        public sealed record Disposed : WatchState;
    }

    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _target;
    private readonly Func<string?, Task> _onChanged;
    private readonly ILogger _logger;
    private WatchState _state = new WatchState.Importing();

    private StorageWatch(string target, Func<string?, Task> onChanged, ILogger logger)
    {
        _target = target;
        _onChanged = onChanged;
        _logger = logger;
    }

    public static StorageWatch Start(IJSRuntime js, string function, string name, string target, Func<string?, Task> onChanged, ILogger logger)
    {
        var watch = new StorageWatch(target, onChanged, logger);
        _ = watch.StartAsync(js, function, name);
        return watch;
    }

    /// <summary>
    /// Completes once the JS listener is installed, or installing it failed or was abandoned (never faults). A store
    /// reads after this, so another tab's write is either in the read or reported to the listener.
    /// </summary>
    public Task Listening => _listening.Task;

    /// <summary>The installed listener's JS object, or null before it is installed, if installing failed, and once disposed.</summary>
    public IJSObjectReference? Handle
    {
        get
        {
            lock (_gate)
            {
                return (_state as WatchState.Active)?.Handle;
            }
        }
    }

    /// <summary>
    /// Called from JS with the changed row names as a JSON array, or null when anything may have changed. Returns at
    /// once: the answer tells JS that the message arrived, and a slow read must not look like a lost message.
    /// </summary>
    [JSInvokable("OnChanged")]
    public void Receive(string? names) => _ = OnChanged(names);

    /// <summary>Applies a change made elsewhere. Never faults; a failure is logged.</summary>
    public async Task OnChanged(string? names)
    {
        lock (_gate)
        {
            if (_state is WatchState.Disposed)
            {
                return;
            }
        }

        try
        {
            await _onChanged(names).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Reported here; JS can do nothing with it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogChangeFailed(_logger, _target, ex);
        }
    }

    public void Dispose()
    {
        IJSObjectReference? handle = null;
        DotNetObjectReference<StorageWatch>? self = null;
        lock (_gate)
        {
            switch (_state)
            {
                case WatchState.Disposed:
                    return;
                case WatchState.Active active:
                    handle = active.Handle;
                    self = active.Self;
                    break;
                case WatchState.Subscribing:
                    // StartAsync is mid-InvokeAsync and retains ownership of Self until InvokeAsync settles so JS
                    // interop never sees a disposed DotNetObjectReference mid-call; seeing Disposed afterwards,
                    // StartAsync releases (handle, self) or self itself.
                    break;
            }

            _state = new WatchState.Disposed();
            _listening.TrySetResult();
        }

        if (handle is not null)
        {
            _ = ReleaseAsync(handle, self);
        }
    }

    private async Task StartAsync(IJSRuntime js, string function, string name)
    {
        DotNetObjectReference<StorageWatch>? self = null;
        try
        {
            var module = await BrowserStorageModule.ImportAsync(js).ConfigureAwait(false);
            lock (_gate)
            {
                if (_state is WatchState.Disposed)
                {
                    return;
                }

                self = DotNetObjectReference.Create(this);
                _state = new WatchState.Subscribing(self);
            }

            var handle = await module.InvokeAsync<IJSObjectReference>(function, name, self).ConfigureAwait(false);
            var allocatedSelf = self;
            self = null;
            var releaseNow = false;
            lock (_gate)
            {
                if (_state is WatchState.Disposed)
                {
                    releaseNow = true;
                }
                else
                {
                    _state = new WatchState.Active(allocatedSelf, handle);
                }
            }

            if (releaseNow)
            {
                await ReleaseAsync(handle, allocatedSelf).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // No JS (prerendering, tests, a closed circuit): the table works without cross-tab sync.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // No listener was installed, so nothing in the page holds the reference: release it even if Dispose ran mid-Subscribing.
            lock (_gate)
            {
                if (_state is WatchState.Subscribing or WatchState.Importing)
                {
                    _state = new WatchState.Inactive();
                }
            }

            self?.Dispose();
            LogWatchFailed(_logger, _target, ex);
        }
        finally
        {
            _listening.TrySetResult();
        }
    }

    // Removes the JS listener, then the .NET reference it calls (in that order, so JS never calls a released reference).
    private static async Task ReleaseAsync(IJSObjectReference handle, DotNetObjectReference<StorageWatch>? self)
    {
        try
        {
            await handle.InvokeVoidAsync("dispose").ConfigureAwait(false);
            await handle.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The circuit or page is already gone.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        finally
        {
            self?.Dispose();
        }
    }
}
