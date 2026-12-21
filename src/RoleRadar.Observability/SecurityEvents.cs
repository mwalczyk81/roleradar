using Microsoft.Extensions.Logging;

namespace RoleRadar.Observability;

/// <summary>
/// Sign-in security events (feature 013, FR-018, FR-019, ADR 0041). Logs only: nothing is stored. Each event carries
/// the correlation id of the request from the logging scope and <c>subject</c>, the matched account's id. No method
/// takes a username, password or one-time code, so none of them can reach a log line.
/// </summary>
public static partial class SecurityEvents
{
    [LoggerMessage(EventId = 5001, EventName = "SignInSucceeded", Level = LogLevel.Information, Message = "Sign-in succeeded for subject {subject}")]
    public static partial void SignInSucceeded(ILogger logger, string subject);

    [LoggerMessage(EventId = 5002, EventName = "SignInFailed", Level = LogLevel.Warning, Message = "Sign-in failed for subject {subject}")]
    public static partial void SignInFailed(ILogger logger, string subject);

    [LoggerMessage(EventId = 5003, EventName = "AccountLockedOut", Level = LogLevel.Warning, Message = "Account locked out, subject {subject}")]
    public static partial void AccountLockedOut(ILogger logger, string subject);

    [LoggerMessage(EventId = 5004, EventName = "OneTimeCodeFailed", Level = LogLevel.Warning, Message = "One-time code failed for subject {subject}")]
    public static partial void OneTimeCodeFailed(ILogger logger, string subject);

    // Feature 016 (passkeys and account management, contracts/security-events.md). Properties are only the account's id when it is
    // known and a fixed-vocabulary reason or action from SecurityEventReasons and SecurityEventActions. No method takes a username,
    // password, code, credential id, key, assertion, attestation, passkey name or authenticator key, so none can be logged.
    [LoggerMessage(EventId = 5005, EventName = "PasskeySignInSucceeded", Level = LogLevel.Information, Message = "Passkey sign-in succeeded for subject {subject}")]
    public static partial void PasskeySignInSucceeded(ILogger logger, string subject);

    [LoggerMessage(EventId = 5006, EventName = "PasskeySignInFailed", Level = LogLevel.Warning, Message = "Passkey sign-in failed for subject {subject}, reason {reason}")]
    public static partial void PasskeySignInFailed(ILogger logger, string subject, string reason);

    [LoggerMessage(EventId = 5007, EventName = "PasskeyAdded", Level = LogLevel.Information, Message = "Passkey added for subject {subject}")]
    public static partial void PasskeyAdded(ILogger logger, string subject);

    [LoggerMessage(EventId = 5008, EventName = "PasskeyAddRefused", Level = LogLevel.Warning, Message = "Passkey add refused for subject {subject}, reason {reason}")]
    public static partial void PasskeyAddRefused(ILogger logger, string subject, string reason);

    [LoggerMessage(EventId = 5009, EventName = "PasskeyRenamed", Level = LogLevel.Information, Message = "Passkey renamed for subject {subject}")]
    public static partial void PasskeyRenamed(ILogger logger, string subject);

    [LoggerMessage(EventId = 5010, EventName = "PasskeyRemoved", Level = LogLevel.Information, Message = "Passkey removed for subject {subject}")]
    public static partial void PasskeyRemoved(ILogger logger, string subject);

    [LoggerMessage(EventId = 5011, EventName = "PasswordChanged", Level = LogLevel.Information, Message = "Password changed for subject {subject}")]
    public static partial void PasswordChanged(ILogger logger, string subject);

    [LoggerMessage(EventId = 5012, EventName = "AuthenticatorReenrolled", Level = LogLevel.Information, Message = "Authenticator re-enrolled for subject {subject}")]
    public static partial void AuthenticatorReenrolled(ILogger logger, string subject);

    [LoggerMessage(EventId = 5013, EventName = "CredentialChangeRefused", Level = LogLevel.Warning, Message = "Credential change refused for subject {subject}, action {action}, reason {reason}")]
    public static partial void CredentialChangeRefused(ILogger logger, string subject, string action, string reason);

    [LoggerMessage(EventId = 5014, EventName = "OwnerAccessRecovered", Level = LogLevel.Warning, Message = "Owner access recovered for subject {subject}")]
    public static partial void OwnerAccessRecovered(ILogger logger, string subject);
}

/// <summary>
/// The failed sign-in event for an attempt that matched no account. It has the same id and name as
/// <see cref="SecurityEvents.SignInFailed"/>, but no <c>subject</c> property at all, not even a null one. It is a
/// separate class only because the logging source generator rejects two methods with one event id in the same class.
/// </summary>
public static partial class UnmatchedAccountEvents
{
    [LoggerMessage(EventId = 5002, EventName = "SignInFailed", Level = LogLevel.Warning, Message = "Sign-in failed, no account matched")]
    public static partial void SignInFailed(ILogger logger);

    /// <summary>
    /// Feature 016: a passkey sign-in that matched no credential or could not be read. The same id and name as
    /// <see cref="SecurityEvents.PasskeySignInFailed"/>, with a reason and no <c>subject</c> property at all.
    /// </summary>
    [LoggerMessage(EventId = 5006, EventName = "PasskeySignInFailed", Level = LogLevel.Warning, Message = "Passkey sign-in failed, no account identified, reason {reason}")]
    public static partial void PasskeySignInFailed(ILogger logger, string reason);
}

/// <summary>The fixed vocabulary of the <c>reason</c> property of the passkey and credential-change events. Constants, never built from input.</summary>
public static class SecurityEventReasons
{
    // 5006 PasskeySignInFailed
    public const string AssertionInvalid = "AssertionInvalid";
    public const string UserVerificationMissing = "UserVerificationMissing";
    public const string LockedOut = "LockedOut";
    public const string NotAllowed = "NotAllowed";
    public const string UnknownCredential = "UnknownCredential";
    public const string Malformed = "Malformed";

    // 5008 PasskeyAddRefused
    public const string LimitReached = "LimitReached";
    public const string DeviceRefused = "DeviceRefused";
    public const string InvalidName = "InvalidName";
    public const string AttestationFailed = "AttestationFailed";
    public const string PasskeysUnavailable = "PasskeysUnavailable";

    // 5013 CredentialChangeRefused
    public const string ReauthenticationRequired = "ReauthenticationRequired";
    public const string LastMethod = "LastMethod";
    public const string InvalidHandle = "InvalidHandle";
    public const string InvalidInput = "InvalidInput";
    public const string WrongPassword = "WrongPassword";
    public const string WrongCode = "WrongCode";
    public const string InvalidCandidate = "InvalidCandidate";
}

/// <summary>The fixed vocabulary of the <c>action</c> property of <see cref="SecurityEvents.CredentialChangeRefused"/>.</summary>
public static class SecurityEventActions
{
    public const string AddPasskey = "AddPasskey";
    public const string RenamePasskey = "RenamePasskey";
    public const string RemovePasskey = "RemovePasskey";
    public const string ChangePassword = "ChangePassword";
    public const string ReenrolAuthenticator = "ReenrolAuthenticator";
}
