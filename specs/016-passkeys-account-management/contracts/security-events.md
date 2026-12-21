# Contract: security events

All events are `[LoggerMessage]` methods in `RoleRadar.Observability.SecurityEvents` (the 5xxx family of feature 013, ADR 0041). They are logs only; nothing is stored. Each carries the request's correlation id from the logging scope. **No method takes a username, password, code, credential id, key, assertion, attestation, passkey name or authenticator key**, so none can be logged. `subject` is the account's id in "D" format and is present only when the account is known.

The ids 5005 to 5014 were checked free: every `EventId` in `src` is 1001 to 1003, 2001 to 2003, 3001 to 3002, 5001 to 5004, 6002 to 6004, 7001 to 7002. `EventIdUniquenessTests` fails on a repeated id with a different name.

| Id | Name | Level | Properties | Raised when |
|----|------|-------|------------|-------------|
| 5005 | `PasskeySignInSucceeded` | Information | `subject` | A passkey assertion is accepted and the session is created |
| 5006 | `PasskeySignInFailed` | Warning | `subject`, `reason` | A passkey sign-in is rejected for a known credential. `reason` is one of `AssertionInvalid`, `UserVerificationMissing`, `LockedOut`, `NotAllowed` |
| 5006 | `PasskeySignInFailed` (no subject) | Warning | `reason` | Rejected with no matching credential, or the assertion could not be read. `reason` is `UnknownCredential` or `Malformed`. Same id and name, a second class `UnmatchedAccountEvents` with no `subject` property at all, exactly as 5002 does today |
| 5007 | `PasskeyAdded` | Information | `subject` | A passkey was stored |
| 5008 | `PasskeyAddRefused` | Warning | `subject`, `reason` | `LimitReached`, `DeviceRefused`, `InvalidName`, `AttestationFailed`, `PasskeysUnavailable` |
| 5009 | `PasskeyRenamed` | Information | `subject` | A passkey name changed |
| 5010 | `PasskeyRemoved` | Information | `subject` | A passkey was removed |
| 5011 | `PasswordChanged` | Information | `subject` | The password changed |
| 5012 | `AuthenticatorReenrolled` | Information | `subject` | The authenticator key was replaced from the account area |
| 5013 | `CredentialChangeRefused` | Warning | `subject`, `action`, `reason` | A change was refused: `action` is `AddPasskey`, `RenamePasskey`, `RemovePasskey`, `ChangePassword`, `ReenrolAuthenticator`; `reason` is `ReauthenticationRequired`, `LastMethod`, `InvalidHandle`, `InvalidInput`, `WrongPassword`, `WrongCode`, `InvalidCandidate` (an expired or tampered authenticator candidate) |
| 5014 | `OwnerAccessRecovered` | Warning | `subject` | The CLI recovery command committed (written by the CLI to stderr, like its other output) |

Rules:
- One outcome, one event. The gate's redirect on a `GET` raises nothing; a `POST` refused by the gate raises 5013 once. A successful change raises exactly one of 5007, 5009, 5010, 5011, 5012, 5014.
- The existing 5001 `SignInSucceeded` still fires for password plus code sign-in, unchanged. A passkey sign-in raises 5005, not 5001.
- `reason`, `action` and the property names are constants in the source; none is built from input.
- Lockout from rejected passkey assertions raises the existing 5003 `AccountLockedOut` when the account becomes locked, as for passwords.

## `LogScrubber` additions

Sensitive key fragments: `credential`, `passkey`, `assertion`, `attestation`, `publickey`, `clientdata`, `authenticatordata`, `rawid`. Exact keys: `challenge`, `signature`. Mirrored in `web/app/lib/observability.ts` in the same change. Tests: new vectors in `LogScrubberTests` and `web/tests/unit/observability.test.ts`; `IdentityPasskeyLogCensusContractTests` runs every flow with fixture values and fails if the fixture credential id, key, passkey name, username, password or one-time code appears, in raw, base64, base64url or hex form, in any captured log record or trace attribute.
