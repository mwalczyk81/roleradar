using Microsoft.AspNetCore.Identity;

namespace RoleRadar.Identity.Services;

/// <summary>
/// Feature 016 (FR-008, research R15). The skippable "Add a passkey" step is offered ONCE, on the first successful web sign-in of an owner
/// who has no passkey. "Offered" is a user token set when the step is first displayed, so it counts as shown even if the tab is closed.
/// The recovery command clears it. No schema change.
/// </summary>
public sealed class FirstPasskeyPrompt(UserManager<IdentityUser<Guid>> users)
{
    public const string FlagName = "PromptOffered";

    public async Task<bool> ShouldOfferAsync(IdentityUser<Guid> user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return await users.GetAuthenticationTokenAsync(user, PasskeyLastUsedStore.LoginProvider, FlagName) is null
            && (await users.GetPasskeysAsync(user)).Count == 0;
    }

    public async Task MarkOfferedAsync(IdentityUser<Guid> user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var result = await users.SetAuthenticationTokenAsync(user, PasskeyLastUsedStore.LoginProvider, FlagName, "true");
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("The 'Add a passkey' step could not be marked as offered.");
        }
    }
}
