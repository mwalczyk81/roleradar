using Microsoft.AspNetCore.Identity;
using RoleRadar.Observability;

namespace RoleRadar.Identity.Services;

public enum PasskeyRegistrationOutcome
{
    Added,
    LimitReached,
    DeviceRefused,
    InvalidName,
    AttestationFailed,
    PasskeysUnavailable,
}

/// <summary>
/// Feature 016 (FR-009 to FR-012, FR-025). The one add path, shared by the first-passkey step and the passkeys page: the platform checks
/// the attestation (a discoverable credential that verifies the user, for this site only), then <see cref="PasskeyService"/> stores it in
/// one transaction that holds the cap and the name rules, then <see cref="CredentialChangeCoordinator"/> ends the other sessions. A refusal
/// raises exactly one 5008 event with a fixed reason; a success raises exactly one 5007 (from the coordinator). Nothing of the credential
/// or the name is logged.
/// </summary>
public sealed class PasskeyRegistration(
    UserManager<IdentityUser<Guid>> users,
    SignInManager<IdentityUser<Guid>> signIn,
    PasskeyService passkeys,
    CredentialChangeCoordinator coordinator,
    CurrentSessionId currentSession,
    PasskeyEnvironment environment,
    TimeProvider clock,
    ILogger<PasskeyRegistration> logger)
{
    public async Task<PasskeyRegistrationOutcome> AddAsync(IdentityUser<Guid> user, string? requestHost, string? credentialJson, string? name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var subject = user.Id.ToString("D");

        if (!environment.IsAvailableForRequestHost(requestHost))
        {
            return Refused(subject, PasskeyRegistrationOutcome.PasskeysUnavailable, SecurityEventReasons.PasskeysUnavailable);
        }

        // The cap is checked before the ceremony is read, so an owner at 10 gets the precise refusal; the transaction in PasskeyService holds it again.
        if (!PasskeyPolicy.CanAdd((await users.GetPasskeysAsync(user)).Count))
        {
            return Refused(subject, PasskeyRegistrationOutcome.LimitReached, SecurityEventReasons.LimitReached);
        }

        PasskeyAttestationResult attestation;
        try
        {
            attestation = await signIn.PerformPasskeyAttestationAsync(credentialJson ?? string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The platform may throw for JSON it cannot read; that is a refused credential, not a server error.
            attestation = PasskeyAttestationResult.Fail(new PasskeyException("The credential could not be read."));
        }

        if (!attestation.Succeeded)
        {
            return Refused(subject, PasskeyRegistrationOutcome.AttestationFailed, SecurityEventReasons.AttestationFailed);
        }

        var chosenName = string.IsNullOrWhiteSpace(name) ? DefaultName() : name;
        var outcome = await passkeys.AddAsync(user, attestation.Passkey, chosenName, cancellationToken);
        switch (outcome)
        {
            case PasskeyAddOutcome.Added:
                await coordinator.CompleteAsync(user, CredentialChange.PasskeyAdded, await currentSession.GetAsync(cancellationToken), cancellationToken);
                return PasskeyRegistrationOutcome.Added;
            case PasskeyAddOutcome.LimitReached:
                return Refused(subject, PasskeyRegistrationOutcome.LimitReached, SecurityEventReasons.LimitReached);
            case PasskeyAddOutcome.DeviceRefused:
                return Refused(subject, PasskeyRegistrationOutcome.DeviceRefused, SecurityEventReasons.DeviceRefused);
            default:
                return Refused(subject, PasskeyRegistrationOutcome.InvalidName, SecurityEventReasons.InvalidName);
        }
    }

    /// <summary>"Passkey" plus the date it is added, offered when the owner gives no name.</summary>
    public string DefaultName() => $"Passkey {clock.GetUtcNow():yyyy-MM-dd}";

    private PasskeyRegistrationOutcome Refused(string subject, PasskeyRegistrationOutcome outcome, string reason)
    {
        SecurityEvents.PasskeyAddRefused(logger, subject, reason);
        return outcome;
    }
}
