using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using RoleRadar.Observability;

namespace RoleRadar.Identity.Services;

/// <summary>The outcome of a passkey sign-in attempt: allowed, or ONE fixed reason from <see cref="SecurityEventReasons"/>.</summary>
/// <param name="User">The account, when the credential is known; null when no account can be named (so no subject is ever logged for it).</param>
/// <param name="LockedOutNow">True when this very refusal tipped the account into lockout (the existing 5003 event follows).</param>
public sealed record PasskeySignInDecision(bool Allowed, string? Reason, IdentityUser<Guid>? User, bool LockedOutNow);

/// <summary>
/// Feature 016 (research R4 and R5, FR-002 to FR-005). The repository's own rules applied to the platform's assertion result instead of
/// <c>PasskeySignInAsync</c>: the assertion must have succeeded; the device must have verified the user whatever the configuration says;
/// a locked-out account or one that may not sign in is refused. A refusal for a credential we know counts as a failed attempt under the
/// existing lockout rules; for an unknown or unreadable one it counts against no account. A success resets the failure count, stores the
/// new signature counter and records the last-used time. The platform's failure result carries no user, so the credential id is read from
/// the posted JSON's id field only to find the account.
/// </summary>
public sealed class PasskeySignInPolicy(
    UserManager<IdentityUser<Guid>> users,
    SignInManager<IdentityUser<Guid>> signIn,
    PasskeyLastUsedStore lastUsed)
{
    public async Task<PasskeySignInDecision> EvaluateAsync(PasskeyAssertionResult<IdentityUser<Guid>> result, string? credentialJson)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (!result.Succeeded)
        {
            return await RefuseFailedAssertionAsync(credentialJson);
        }

        var user = result.User;
        if (await users.IsLockedOutAsync(user))
        {
            return Refuse(SecurityEventReasons.LockedOut, user);
        }

        if (!await signIn.CanSignInAsync(user))
        {
            return Refuse(SecurityEventReasons.NotAllowed, user);
        }

        if (!result.Passkey.IsUserVerified)
        {
            return await RefuseAndCountAsync(SecurityEventReasons.UserVerificationMissing, user);
        }

        Require(await users.AddOrUpdatePasskeyAsync(user, result.Passkey));
        await lastUsed.RecordAsync(user, result.Passkey.CredentialId);
        Require(await users.ResetAccessFailedCountAsync(user));
        return new PasskeySignInDecision(true, null, user, false);
    }

    private async Task<PasskeySignInDecision> RefuseFailedAssertionAsync(string? credentialJson)
    {
        if (!TryReadCredentialId(credentialJson, out var credentialId))
        {
            return Refuse(SecurityEventReasons.Malformed, null);
        }

        var user = await users.FindByPasskeyIdAsync(credentialId);
        if (user is null)
        {
            return Refuse(SecurityEventReasons.UnknownCredential, null);
        }

        // An account that is already locked out is not counted again; it is refused for being locked out.
        return await users.IsLockedOutAsync(user)
            ? Refuse(SecurityEventReasons.LockedOut, user)
            : await RefuseAndCountAsync(SecurityEventReasons.AssertionInvalid, user);
    }

    private async Task<PasskeySignInDecision> RefuseAndCountAsync(string reason, IdentityUser<Guid> user)
    {
        Require(await users.AccessFailedAsync(user));
        return new PasskeySignInDecision(false, reason, user, await users.IsLockedOutAsync(user));
    }

    private static PasskeySignInDecision Refuse(string reason, IdentityUser<Guid>? user) => new(false, reason, user, false);

    private static bool TryReadCredentialId(string? json, out byte[] credentialId)
    {
        credentialId = [];
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("rawId", out var raw)
                || raw.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(raw.GetString()))
            {
                return false;
            }

            credentialId = WebEncoders.Base64UrlDecode(raw.GetString()!);
            return credentialId.Length > 0;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return false;
        }
    }

    private static void Require(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("A passkey sign-in step could not be stored.");
        }
    }
}
