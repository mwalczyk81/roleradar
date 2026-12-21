using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using RoleRadar.Identity.Data;

namespace RoleRadar.Identity.Services;

/// <summary>
/// Feature 016 (FR-020, ADR 0042). Writes a confirmed authenticator key: the stored key, the replay memory (cleared, then the confirming
/// code recorded as used under the new key) and two-factor on. All of it commits together or not at all; it joins the caller's
/// transaction when one is open (the recovery command), and otherwise opens its own. The platform can only store a key it generated
/// itself (<c>ResetAuthenticatorKeyAsync</c>), and this key was shown to the owner and confirmed first, so the token row is written
/// directly, as <see cref="OwnerProvisioningService"/> does. Checking the code is <see cref="AuthenticatorEnrolment"/>'s job and must
/// have happened before this is called.
/// </summary>
public sealed class AuthenticatorKeyReplacement(IdentityAppDbContext db, TimeProvider clock)
{
    private const string StoreProvider = "[AspNetUserStore]";
    private const string KeyName = "AuthenticatorKey";

    public async Task ReplaceAsync(Guid userId, string newKey, string confirmingCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmingCode);

        await using var own = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var token = await db.UserTokens.FirstOrDefaultAsync(
            t => t.UserId == userId && t.LoginProvider == StoreProvider && t.Name == KeyName,
            cancellationToken);
        if (token is null)
        {
            db.UserTokens.Add(new IdentityUserToken<Guid> { UserId = userId, LoginProvider = StoreProvider, Name = KeyName, Value = newKey });
        }
        else
        {
            token.Value = newKey;
        }

        var user = await db.Users.SingleAsync(u => u.Id == userId, cancellationToken);
        user.TwoFactorEnabled = true;
        await db.SaveChangesAsync(cancellationToken);

        await db.UsedAuthenticatorCodes.Where(used => used.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        if (!await new AuthenticatorCodeGuard(db, clock).TryRecordAsync(userId, newKey, confirmingCode, cancellationToken))
        {
            throw new InvalidOperationException("The confirming code could not be recorded as used.");
        }

        if (own is not null)
        {
            await own.CommitAsync(cancellationToken);
        }
    }
}
