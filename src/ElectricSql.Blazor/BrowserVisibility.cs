using Microsoft.JSInterop;

namespace ElectricSql.Blazor;

/// <summary>
/// Reports the browser tab's visibility so streams pause in background tabs and catch up when shown, like the
/// TypeScript client does in browsers. For Blazor WebAssembly; register it with
/// <see cref="ElectricBlazorServiceCollectionExtensions.AddElectricBrowserVisibility"/>.
/// </summary>
public sealed class BrowserVisibility : IRuntimeVisibility, IAsyncDisposable
{
    private readonly IJSRuntime _js;
    private readonly object _gate = new();
    private Action<RuntimeVisibilityState>[] _callbacks = [];
    private Task? _start;
    private IJSObjectReference? _module;
    private DotNetObjectReference<BrowserVisibility>? _reference;
    private int _listenerId;
    private volatile bool _hidden;
    private bool _disposed;

    /// <summary>Creates the adapter.</summary>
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

        // Let a subscription in progress finish, so the listener it registers is removed below rather than leaked.
        if (start is not null)
        {
            await start.ConfigureAwait(false);
        }

        if (_module is not null)
        {
            try
            {
                await _module.InvokeVoidAsync("unsubscribe", _listenerId).ConfigureAwait(false);
                await _module.DisposeAsync().ConfigureAwait(false);
            }
            catch (JSDisconnectedException)
            {
            }
        }

        _reference?.Dispose();
    }

    private async Task StartAsync()
    {
        try
        {
            _module = await _js.InvokeAsync<IJSObjectReference>("import", "./_content/ElectricSql.Blazor/electric-visibility.js").ConfigureAwait(false);
            _reference = DotNetObjectReference.Create(this);
            var result = await _module.InvokeAsync<SubscribeResult>("subscribe", _reference).ConfigureAwait(false);
            _listenerId = result.Id;
            OnVisibilityChanged(result.Hidden);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            // No usable JS runtime (no DOM, prerendering, or the circuit went away): stay visible.
        }
    }

    private void Remove(Action<RuntimeVisibilityState> callback)
    {
        lock (_gate)
        {
            _callbacks = [.. _callbacks.Where(c => c != callback)];
        }
    }

    private sealed record SubscribeResult(int Id, bool Hidden);

    private sealed class Unsubscriber(BrowserVisibility owner, Action<RuntimeVisibilityState> callback) : IDisposable
    {
        public void Dispose() => owner.Remove(callback);
    }
}
