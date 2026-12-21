using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace RoleRadar.Identity.Services;

/// <summary>
/// Feature 016 (research R6). The one way the owner is signed in once a sign-in has been accepted, by password and code or by passkey: it
/// stamps the recent sign-in marker into the Identity cookie's properties, so the 10-minute window for credential changes starts here, and
/// then signs in. A passkey sign-in never involves a two-factor cookie: the passkey already satisfied both factors.
/// </summary>
public sealed class OwnerSignIn(SignInManager<IdentityUser<Guid>> signIn, RecentSignIn recentSignIn)
{
    /// <param name="authenticationMethod">The <c>amr</c> value to record, or null to leave the claim as the platform sets it for a password sign-in.</param>
    public async Task SignInAsync(IdentityUser<Guid> user, string? authenticationMethod = null)
    {
        ArgumentNullException.ThrowIfNull(user);

        var properties = new AuthenticationProperties();
        recentSignIn.Stamp(properties);
        await signIn.SignInAsync(user, properties, authenticationMethod);
    }
}
