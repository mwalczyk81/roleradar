# ADR 0055: Passkeys and Account Management on the Platform Provider

- **Status**: Accepted
- **Date**: 2026-12-10
- **Feature**: `016-passkeys-account-management`
- **See also**: [ADR 0015](0015-identity-operational-store-selection.md) (where passkeys are stored), [ADR 0017](0017-owner-credential-and-security-controls.md) (lockout, rate limit, token lifetimes), [ADR 0034](0034-identity-serves-kit-assets-and-csp.md) (the `/Account` policy), [ADR 0042](0042-authenticator-provider-and-replay-guard.md) (one-time codes), [ADR 0049](0049-local-observability-apphost-and-dashboard.md) (the local dev loop).

## Context and Problem Statement

The owner signed in with a password and a one-time code, and could change neither from the browser. There was no way back in if the authenticator was lost short of recreating the account. Feature 016 adds passkeys, an account area and a recovery command. Principle X asks for the platform first: ASP.NET Core Identity on .NET 10 has passkey registration, assertion checking and storage, so no WebAuthn, CBOR or COSE code is written here. The measurements behind each point are in `specs/016-passkeys-account-management/research.md` (R1 to R17).

## Decisions

### Passkeys

- **Usernameless, discoverable credentials.** One "Sign in with a passkey" button that asks for no username (`MakePasskeyRequestOptionsAsync(null)`), with resident key and user verification required at registration. `ResidentKeyRequirement` is a browser hint that the server does not enforce: a hand-modified client could register a credential the button never offers, which costs that person a failed sign-in and bypasses nothing.
- **A passkey counts as both factors.** The page calls `PerformPasskeyAssertionAsync` and then applies this repository's policy (`PasskeySignInPolicy`): succeeded, user verified, account not locked and allowed to sign in. `PasskeySignInAsync` is not used, because the sign-in time has to go on the cookie, the user-verified rule and the lockout wording are ours, and its two-factor behaviour is not documented. A refused assertion for a known credential counts toward the existing lockout. Every refusal shows one message, a locked account included.
- **A cap of 10 passkeys**, and the last working sign-in method cannot be removed (passkeys plus one for an enrolled authenticator). Both rules are checked and written inside one SQLite transaction that holds the write lock before it counts (`PasskeyService`).
- **The relying party comes from the issuer address** (`PasskeyEnvironment`): the relying party id is the issuer's host, and the one allowed origin is its scheme, host and port. A relying party must be a domain, so with an IP-literal issuer passkeys are reported as unavailable (measured: `127.0.0.1` gives "invalid domain"; `localhost` works).
- **No fallback was needed over loopback HTTP.** The first task of the feature ran the whole ceremony on `http://localhost` in Chromium. The platform keeps the ceremony state in the `Identity.TwoFactorUserId` cookie with `Secure` set per request, so it is accepted over plain HTTP. That cookie is shared with the password-then-code step, and asking for passkey options drops a pending two-factor user, so the options are rendered only on the first sign-in page and never on the code step.
- **Names, handles and last use.** A passkey name is 1 to 40 characters and is only ever shown as text. No page renders a credential id: forms carry a short-lived protected handle bound to the user. Last use and the "prompt shown once" flag are Identity user tokens, so they need no table.

### Changing credentials

- **A recent sign-in of 10 minutes** is needed to add, rename or remove a passkey, change the password or replace the authenticator. The sign-in time is an item in the cookie's authentication properties, checked by a page filter (`RequireRecentSignInAttribute`). `Identity:Account:RecentSignInWindowSeconds` may only shorten the window (1 to 600; anything else stops startup). It is a deliberate seam so the browser test of the gate runs in seconds.
- **A web change is two steps.** The credential is committed first. `CredentialChangeCoordinator` then ends the other sessions: new security stamp, delete of the owner's grants, re-issue of the current cookie, one security event. **The cost:** if the second step fails, the new credential stands, the other sessions survive and no event is raised for that change, until the owner makes another change that completes. The failing request does not report success. Other sessions' refresh tokens survive unless the grant delete ran; other Identity cookies end anyway once the security stamp has changed, which a password change does by itself in its first step. **Only recovery puts the credential and the session ending in one transaction.**
- **The owner's own session is spared.** Grants are deleted from the table, keeping those whose `SessionId` equals the current sign-in's session id; when that id cannot be read, all of them go. Recovery deletes all, because no session is current in the CLI. The session id was verified by a contract test that gated the coordinator (`SessionIdGateContractTests`): the stored refresh token's `SessionId`, the id token's `sid` and Duende's `IUserSession` agree, and signing in again in the same browser keeps the id. Duende is not on Microsoft Learn; the sources are the `PersistedGrant` reference and `DefaultUserSession`, `DefaultRefreshTokenService` and `DefaultRefreshTokenStore` in `DuendeSoftware/products`.
- **The security stamp is checked every minute** (`SecurityStampValidatorOptions.ValidationInterval`; the platform default is 30 minutes), with the host's `TimeProvider`.
- **Access tokens already issued run out by themselves** (10 minutes, ADR 0017), and another web session ends at its next refresh. No back-channel logout is added.
- **One accepted case where the own session is not spared.** If the Identity cookie is gone while the web app's session is still alive, signing in again creates a new session id, and the next credential change revokes that web session's refresh token. The cost is that the web session ends at its next refresh and the owner signs in again. There is no security consequence.
- **Re-enrolling the authenticator.** The platform provider checks a code only against a stored key, so the candidate key is checked by the same provider over a throwaway in-memory store (`AuthenticatorEnrolment`); the old key keeps working until the new key's code is accepted. No QR image is drawn, as `create-owner` draws none: it needs a new pinned library.

### Recovery

`identity recover-owner` needs an interactive terminal and the exact token `RECOVER-OWNER-ACCESS`; there is no `--yes`. It can set a new password (asked twice, not echoed, an empty first entry keeps the current one), judged before anything is written by the platform's password validators with the same rules the host uses (`OwnerPasswordRules`). It then enrols a new authenticator and, in one transaction: stores the password hash if one was given, replaces the key, removes every passkey, sets a new stamp, clears any lockout and deletes every grant. A new key is always required, so the account is never left with a password alone.

### Schema

One EF migration adds the platform's `AspNetUserPasskeys` table (schema version 3), selected in one place (`IdentityStoreSetup`) for every way the context is built. The table carries no `owner_id`: ADR 0042 already exempts framework-owned ASP.NET Identity tables from that rule. No new rule is added here and the constitution is unchanged.

## What Our Own Code Lost To

| Part | Compared with | Why it is ours |
| --- | --- | --- |
| Sign-in time item and page filter | Cookie `IssuedUtc`; OIDC `max_age` and RFC 9470; an authorization policy | `IssuedUtc` resets on sliding renewal; `max_age` and RFC 9470 are for relying parties and APIs; a policy needs the same lines and does not give the redirect back |
| Grant deletion by table, with an optional session to keep | Duende `IPersistedGrantService` | It exists only in the host, and recovery in the CLI must delete in its own transaction; two paths would be two behaviours. Deleting every grant ended the owner's own web session |
| `ExpiringProtector` | `ITimeLimitedDataProtector` | That one always reads the system clock, so a test driven by `TimeProvider` can never pass the limit. Data Protection still does the protection; only the expiry check moves into the payload |
| `PasskeyEnvironment` | The platform's defaults (host header, subdomains allowed) | One exact origin from the configured issuer, and an honest "unavailable" for an IP address |
| Exclusive transaction around cap and last method | Count, then write | Two requests could exceed the cap or remove the last method |
| Shorten-only window setting | A clock endpoint, or no browser test | A browser cannot move the server's clock |

## Alternatives Considered

- **A third-party FIDO2 library or a hand-written verifier.** The platform covers it.
- **`connect-src 'self'` and `fetch`.** The options go in a `data-options` attribute and the result is posted through a form, so ADR 0034's policy is unchanged.
- **Keeping the AppHost on `127.0.0.1`.** Passkeys could not work in the dev loop.
- **One transaction for web changes too.** The platform's own managers save as they go, and the cookie re-issue cannot be part of a database transaction. The owner accepted the cost stated above.
- **A back-channel logout.** More surface for a single owner, to shorten a tail of at most 10 minutes.

## Consequences

- **Good**: phishing-resistant sign-in with no WebAuthn code of our own; the owner can change every credential without the CLI; losing the authenticator no longer means recreating the account.
- **Bad**: passkeys are bound to the site address and are not backed up (ADR 0015 addendum); renaming a passkey ends the other sessions too, because one rule for "any change" is simpler to prove; the two-step cost above.
- **Operational**: no new package and no certificate step.
