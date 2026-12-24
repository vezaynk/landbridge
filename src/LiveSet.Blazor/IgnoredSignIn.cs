using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor;

/// <summary>
/// Logs when the app forgot <see cref="LiveSetBlazorExtensions.AddBlazor"/> and has a signed-in user: every table then
/// loads as if nobody were signed in, and nothing else says so.
/// </summary>
internal static class IgnoredSignIn
{
    public static void Check(IServiceProvider services)
    {
        if (services.GetService<LiveScope>() is not { SignInChecked: false } scope)
        {
            return;
        }

        scope.SignInChecked = true;
        if (services.GetService<ILiveUser>() is AnonymousLiveUser
            && services.GetService<AuthenticationStateProvider>() is { } provider)
        {
            _ = CheckAsync(provider, scope);
        }
    }

    private static async Task CheckAsync(AuthenticationStateProvider provider, LiveScope scope)
    {
        try
        {
            var state = await provider.GetAuthenticationStateAsync().ConfigureAwait(false);
            if (state.User.Identity?.IsAuthenticated == true)
            {
                LiveSetLog.SignedInUserIgnored(scope.Log);
            }
        }
#pragma warning disable CA1031 // Only a hint: a provider that isn't ready or fails is the app's business, not this check's.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
