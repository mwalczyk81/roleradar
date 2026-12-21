using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using RoleRadar.Observability;

namespace RoleRadar.Identity.Services;

/// <summary>What the owner changed. Each value raises exactly one security event when the change completes.</summary>
public enum CredentialChange
{
    PasskeyAdded,
    PasskeyRenamed,
    PasskeyRemoved,
    PasswordChanged,
    AuthenticatorReenrolled,
}

/// <summary>
/// Feature 016 (research R7 and R8, FR-022). The one place that ends other sessions after a credential change, and the only caller of
/// <c>RefreshSignInAsync</c> (a source scan pins that). In order: (1) bump the security stamp, so every other Identity cookie fails its
/// next stamp check; (2) delete the owner's grants except the current session's (<paramref name="currentSessionId"/> from
/// <see cref="CurrentSessionId"/>, read before anything changed; unknown means all grants), so other sessions' refresh tokens stop
/// working while the owner's own web session keeps refreshing; (3) re-issue the CURRENT browser's cookie with the new stamp and the
/// preserved properties, or it would fail its own next stamp check; (4) raise the single event. An exception in a step propagates and no
/// event is raised. Steps 1 and 2 are not one transaction: the credential change itself has already been committed by the caller.
/// </summary>
public sealed class CredentialChangeCoordinator(
    UserManager<IdentityUser<Guid>> users,
    SignInManager<IdentityUser<Guid>> signIn,
    OwnerGrantRevocation grants,
    ILogger<CredentialChangeCoordinator> logger)
{
    public async Task CompleteAsync(IdentityUser<Guid> user, CredentialChange change, string? currentSessionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        var stamp = await users.UpdateSecurityStampAsync(user);
        if (!stamp.Succeeded)
        {
            throw new InvalidOperationException("The security stamp could not be updated.");
        }

        await grants.RevokeAsync(user.Id, currentSessionId, cancellationToken);
        await signIn.RefreshSignInAsync(user);

        var subject = user.Id.ToString("D");
        switch (change)
        {
            case CredentialChange.PasskeyAdded:
                SecurityEvents.PasskeyAdded(logger, subject);
                break;
            case CredentialChange.PasskeyRenamed:
                SecurityEvents.PasskeyRenamed(logger, subject);
                break;
            case CredentialChange.PasskeyRemoved:
                SecurityEvents.PasskeyRemoved(logger, subject);
                break;
            case CredentialChange.PasswordChanged:
                SecurityEvents.PasswordChanged(logger, subject);
                break;
            case CredentialChange.AuthenticatorReenrolled:
                SecurityEvents.AuthenticatorReenrolled(logger, subject);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }
    }
}
