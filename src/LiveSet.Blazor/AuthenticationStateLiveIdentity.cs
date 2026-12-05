using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace LiveSet.Blazor;

/// <summary>
/// An <see cref="ILiveIdentity"/> backed by <see cref="AuthenticationStateProvider"/> (spec §4.4), registered scoped by
/// <see cref="LiveSetBlazorExtensions.AddBlazor"/>. On first subscription it listens to
/// <see cref="AuthenticationStateProvider.AuthenticationStateChanged"/> and requests
/// <see cref="AuthenticationStateProvider.GetAuthenticationStateAsync"/>; it never blocks, so resolving a table from DI
/// never waits for authentication. <see cref="User"/> replays the latest principal once known and emits each new
/// principal instance; a state that fails or is cancelled is skipped. Without a provider the user is anonymous.
/// </summary>
public sealed class AuthenticationStateLiveIdentity : ILiveIdentity, IDisposable
{
    private readonly AuthenticationStateProvider? _provider;
    private readonly ReplaySubject<ClaimsPrincipal> _users = new(1);
    private readonly object _gate = new();
    private ClaimsPrincipal? _current;
    private int _version;
    private bool _started;
    private bool _disposed;

    /// <summary>Creates the identity over <paramref name="provider"/>, or an anonymous one when it is <see langword="null"/>.</summary>
    public AuthenticationStateLiveIdentity(AuthenticationStateProvider? provider)
    {
        _provider = provider;
        User = Observable.Defer(() =>
        {
            EnsureStarted();
            return _users.AsObservable();
        });
    }

    /// <inheritdoc />
    public IObservable<ClaimsPrincipal> User { get; }

    /// <summary>Stops listening to the provider and completes subscribers.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        if (_provider is not null)
        {
            _provider.AuthenticationStateChanged -= OnChanged;
        }

        _users.OnCompleted();
        _users.Dispose();
    }

    private void EnsureStarted()
    {
        int version;
        lock (_gate)
        {
            if (_started || _disposed)
            {
                return;
            }

            _started = true;
            version = _version;
        }

        if (_provider is null)
        {
            Emit(new ClaimsPrincipal(new ClaimsIdentity()), version);
            return;
        }

        _provider.AuthenticationStateChanged += OnChanged;
        Task<AuthenticationState> initial;
        try
        {
            initial = _provider.GetAuthenticationStateAsync();
        }
        catch (InvalidOperationException)
        {
            // Server: the state isn't set yet for this scope; AuthenticationStateChanged delivers it.
            return;
        }

        Observe(initial, version);
    }

    private void OnChanged(Task<AuthenticationState> task)
    {
        int version;
        lock (_gate)
        {
            version = ++_version;
        }

        Observe(task, version);
    }

    private void Observe(Task<AuthenticationState> task, int version)
    {
        if (task.IsCompletedSuccessfully)
        {
            Emit(task.Result.User, version);
            return;
        }

        _ = task.ContinueWith(
            (t, state) =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    ((AuthenticationStateLiveIdentity)state!).Emit(t.Result.User, version);
                }
                else
                {
                    _ = t.Exception; // observed; a failed state is skipped
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Emit(ClaimsPrincipal? user, int version)
    {
        user ??= new ClaimsPrincipal(new ClaimsIdentity());
        lock (_gate)
        {
            // A newer AuthenticationStateChanged supersedes a slower, older state.
            if (_disposed || version != _version || ReferenceEquals(user, _current))
            {
                return;
            }

            _current = user;

            // Emitting under the gate keeps principals in order; ReplaySubject delivers synchronously.
            _users.OnNext(user);
        }
    }
}
