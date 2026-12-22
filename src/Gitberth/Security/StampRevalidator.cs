using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace Gitberth.Security;

/// <summary>
/// An open page's sign-in, checked against its user's password stamp every 15 seconds (and their still being here) (the cookie is only checked on a
/// request, and an open page makes none). Once the password changed in another browser, the page goes to the sign-in
/// page. It reads the kept stamp (<see cref="AdminAuthService.StampAsync"/>), never the database.
/// </summary>
public sealed class StampRevalidator(ILoggerFactory loggers, AdminAuthService auth, Guests.GuestPasses guests) : RevalidatingServerAuthenticationStateProvider(loggers)
{
    // Often, as a guest's sign-in ends with its pass (GuestWatch boots the guest at once; this is the check behind it). It
    // reads the kept stamp and, for a guest, its pass's state kept a few seconds: nothing for the database to do most times.
    protected override TimeSpan RevalidationInterval => TimeSpan.FromSeconds(15);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken cancellationToken) =>
        state.User.Identity?.IsAuthenticated != true
        || (await auth.IsCurrentAsync(state.User, cancellationToken) && await guests.AllowsAsync(state.User, cancellationToken));
}
