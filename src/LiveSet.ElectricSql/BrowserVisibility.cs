using ElectricSql;
using Microsoft.JSInterop;

namespace LiveSet.ElectricSql;

/// <summary>
/// Reports the browser tab's visibility so Electric streams pause in background tabs and catch up when shown, matching
/// the TypeScript client in browsers. For Blazor WebAssembly; register it with
/// <see cref="ElectricLiveSetExtensions.AddElectricBrowserVisibility(Microsoft.Extensions.DependencyInjection.IServiceCollection)"/>.
/// </summary>
public sealed class BrowserVisibility : IRuntimeVisibility, IAsyncDisposable
{
    private const string ModulePath = "./_content/LiveSet.ElectricSql/electric-visibility.js";

    private readonly IJSRuntime _js;
    private readonly Lock _gate = new();
    private Action<RuntimeVisibilityState>[] _callbacks = [];
    private Task? _start;
    private IJSObjectReference? _module;
    private DotNetObjectReference<BrowserVisibility>? _reference;
    private int _listenerId;
    private volatile bool _hidden;
    private bool _disposed;

    /// <summary>Creates the browser visibility adapter backed by <paramref name="js"/>.</summary>
    public BrowserVisibility(IJSRuntime js)
    {
        ArgumentNullException.ThrowIfNull(js);
        _js = js;
    }

    /// <inheritdoc />
    public RuntimeVisibilityState CurrentState => _hidden ? RuntimeVisibilityState.Hidden : RuntimeVisibilityState.Visible;

    /// <inheritdoc />
    public IDisposable Subscribe(Action<RuntimeVisibilityState> onChange)
    {
        ArgumentNullException.ThrowIfNull(onChange);
        lock (_gate)
        {
            _callbacks = [.. _callbacks, onChange];
            if (!_disposed)
            {
                _start ??= StartAsync();
            }
        }

        return new Unsubscriber(this, onChange);
    }

    /// <summary>Called from JavaScript when the tab's visibility changes.</summary>
    [JSInvokable]
    public void OnVisibilityChanged(bool hidden)
    {
        if (_hidden == hidden)
        {
            return;
        }

        _hidden = hidden;
        var state = CurrentState;
        foreach (var callback in Volatile.Read(ref _callbacks))
        {
            callback(state);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Task? start;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            start = _start;
        }

        // Let an in-flight subscription finish so the DOM listener it registers is removed below rather than leaked.
        if (start is not null)
        {
            await start.ConfigureAwait(false);
        }

        IJSObjectReference? module;
        DotNetObjectReference<BrowserVisibility>? reference;
        int listenerId;
        lock (_gate)
        {
            module = _module;
            reference = _reference;
            listenerId = _listenerId;
            _module = null;
            _reference = null;
            _listenerId = 0;
        }

        if (module is not null)
        {
            try
            {
                if (listenerId > 0)
                {
                    await module.InvokeVoidAsync("unsubscribe", listenerId).ConfigureAwait(false);
                }

                await module.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
            {
            }
        }

        reference?.Dispose();
    }

    private async Task StartAsync()
    {
        DotNetObjectReference<BrowserVisibility>? createdRef = null;
        try
        {
            var module = await _js.InvokeAsync<IJSObjectReference>("import", ModulePath).ConfigureAwait(false);
            createdRef = DotNetObjectReference.Create(this);
            var code = await module.InvokeAsync<int>("subscribe", createdRef).ConfigureAwait(false);
            lock (_gate)
            {
                _module = module;
                _reference = createdRef;
                _listenerId = Math.Abs(code);
            }

            createdRef = null;
            OnVisibilityChanged(code < 0);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            // No usable JS runtime (no DOM, prerendering, or the circuit went away): stay visible.
            createdRef?.Dispose();
        }
    }

    private void Remove(Action<RuntimeVisibilityState> callback)
    {
        lock (_gate)
        {
            _callbacks = [.. _callbacks.Where(c => c != callback)];
        }
    }

    private sealed class Unsubscriber(BrowserVisibility owner, Action<RuntimeVisibilityState> callback) : IDisposable
    {
        public void Dispose() => owner.Remove(callback);
    }
}
