using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;

namespace RoleRadar.Identity.Services;

/// <summary>
/// Feature 016 (data-model.md "Note on date last used", research R15). The platform's passkey data has no last-used time, so it is kept
/// in a user token: provider <see cref="LoginProvider"/>, name <c>LastUsed:</c> plus the base64url SHA-256 of the credential id (the raw
/// id never reaches a name), value an ISO 8601 UTC time. No schema change. Removed with the passkey.
/// </summary>
public sealed class PasskeyLastUsedStore(UserManager<IdentityUser<Guid>> users, TimeProvider clock)
{
    public const string LoginProvider = "RoleRadar.Passkeys";

    public static string TokenName(byte[] credentialId)
    {
        ArgumentNullException.ThrowIfNull(credentialId);
        return "LastUsed:" + WebEncoders.Base64UrlEncode(SHA256.HashData(credentialId));
    }

    public async Task RecordAsync(IdentityUser<Guid> user, byte[] credentialId)
    {
        var value = clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var result = await users.SetAuthenticationTokenAsync(user, LoginProvider, TokenName(credentialId), value);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("The last-used time of a passkey could not be stored.");
        }
    }

    /// <summary>The recorded time, or null when the passkey was never used to sign in.</summary>
    public async Task<DateTimeOffset?> GetAsync(IdentityUser<Guid> user, byte[] credentialId)
    {
        var value = await users.GetAuthenticationTokenAsync(user, LoginProvider, TokenName(credentialId));
        return value is not null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time
            : null;
    }

    public async Task RemoveAsync(IdentityUser<Guid> user, byte[] credentialId)
    {
        var result = await users.RemoveAuthenticationTokenAsync(user, LoginProvider, TokenName(credentialId));
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("The last-used time of a passkey could not be removed.");
        }
    }
}
