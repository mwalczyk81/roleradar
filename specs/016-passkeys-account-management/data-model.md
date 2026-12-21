# Data Model: Passkeys and Account Management

All storage is the Identity SQLite database (`IdentityAppDbContext`). Nothing is added to MongoDB, and no domain entity, derived field, repository write path or MCP tool schema changes.

## New table: `AspNetUserPasskeys` (framework-owned, schema version 3)

Created by the EF migration `AddPasskeys` from the platform entity `IdentityUserPasskey<Guid>`. The columns are the platform's, not ours. We add nothing to the table.

| Column | Type | Notes |
|--------|------|-------|
| `CredentialId` | blob, part of the key | The credential id. Never displayed, never logged. |
| `UserId` | guid, foreign key to `AspNetUsers` | Cascade delete, as the platform maps it. |
| `Data` | JSON (`IdentityPasskeyData`) | Public key, signature counter, flags (user verified, backup eligible, backed up), transports, attestation object, client data, AAGUID, `Name`, `CreatedAt`. |

Rules that live in our code, not in the schema:

| Rule | Where | Spec |
|------|-------|------|
| At most 10 passkeys per user | `PasskeyPolicy`, inside the exclusive write transaction | FR-025 |
| `Name` is trimmed, 1 to 40 characters, no control characters, shown as plain text | `PasskeyPolicy.ValidateName` | FR-017 |
| Last working method may not be removed | `PasskeyPolicy.CanRemove` | FR-019 |
| One credential id per device (the device refuses a duplicate, the platform rejects a repeated id) | platform and authenticator | FR-012 |
| "Date last used" is shown for each passkey | `PasskeyLastUsedStore` over user tokens | FR-016 |

**Note on "date last used".** `IdentityPasskeyData` has `CreatedAt` and `SignCount` but no last-used time (Learn API reference, checked 2026-12-09). Options: (a) add a column, which forks the platform schema; (b) store the time in a user token; (c) drop "last used" from the list, which the spec requires. Decision: (b). A row in `AspNetUserTokens` with `LoginProvider = "RoleRadar.Passkeys"`, `Name = "LastUsed:" + base64url(SHA-256(credential id))`, and an ISO 8601 UTC value, written at each successful passkey sign-in and deleted when the passkey is removed or the owner is recovered. The hash keeps the raw credential id out of the token name. No schema fork and no new table. See research R15.

## Existing tables used, unchanged in shape

| Table | Use in this feature |
|-------|---------------------|
| `AspNetUsers` | Security stamp bump on every credential change; lockout counters; `TwoFactorEnabled`. |
| `AspNetUserTokens` | Authenticator key (`[AspNetUserStore]` / `AuthenticatorKey`, replaced on re-enrolment and recovery); the "Add a passkey offered" flag (`RoleRadar.Passkeys` / `PromptOffered`); passkey last-used times. |
| `UsedAuthenticatorCodes` (ADR 0042) | Rows for the owner are deleted when the key is replaced (re-enrolment and recovery), so the replay record always belongs to the current key. The confirming code of the new key is recorded as used. |
| `PersistedGrants` (Duende) | On a credential change in the account or web flows, the owner's rows (refresh tokens, authorization codes, consent) whose `SessionId` is null or differs from the current sign-in's session id are deleted; the current session's rows stay, so the owner's own web session keeps refreshing. When the current session id cannot be read, all of the owner's rows are deleted (fail closed). The recovery command deletes all of the owner's rows. |

## State held outside the database

| State | Where | Lifetime |
|-------|-------|----------|
| Recent sign-in marker | `AuthenticationProperties.Items["rr.signed_in_utc"]` of the Identity application cookie, UTC ISO 8601 | Set at each sign-in by either method and at re-sign-in. Survives sliding cookie renewal and `RefreshSignInAsync`. |
| Passkey ceremony challenge | the platform's protected cookie state, created by `MakePasskeyCreationOptionsAsync` / `MakePasskeyRequestOptionsAsync` | `AuthenticatorTimeout` (5 minutes, the platform default) |
| Form handle for a passkey | ASP.NET Core Data Protection, purpose `RoleRadar.Passkeys.Handle`, bound to the user id, time limited to 15 minutes | One page view |

## Entities from the spec, mapped

| Spec entity | Realised as |
|-------------|-------------|
| Owner account | `IdentityUser<Guid>` (existing) |
| Passkey | `AspNetUserPasskeys` row plus its last-used token |
| Authenticator enrolment | authenticator key token plus the owner's `UsedAuthenticatorCodes` rows |
| Sign-in method | computed by `PasskeyPolicy.WorkingMethods(user)`: each passkey, plus "password and authenticator" while a key exists |
| Recent sign-in marker | cookie property above |
| Security event | `[LoggerMessage]` methods in `SecurityEvents` (ids 5005 to 5014), see [contracts/security-events.md](contracts/security-events.md) |

## State transitions

```text
Owner (no passkey, prompt not offered)
  --password+code sign-in-->  prompt shown (flag set on display)
        --skip-->      Owner (no passkey, prompt offered)
        --add-->       Owner (1 passkey)
Owner (n passkeys, 1<=n<10) --add--> n+1       (refused at 10)
Owner (n passkeys)          --remove--> n-1    (refused if it leaves no working method)
Owner (any)  --change/re-enrol-->  stamp bumped, grants of other sessions deleted, replay rows reset (key changes only)
Owner (any)  --recover-->           stamp bumped, all grants deleted, replay rows reset, passkeys removed
```

## Migration facts

- Schema version 3 is chosen with `IdentityOptions.Stores.SchemaVersion = IdentitySchemaVersions.Version3` in every place that builds the context (see research R11). The migration adds one table and touches nothing else.
- The startup migration (`Database.Migrate()` in `Program.CreateApp`) applies it. The CLI's `create-owner` and the new recovery command also call `MigrateAsync`.
- Downgrade is not supported; rolling back means restoring the previous image and ignoring the extra table.
- Backup: the identity database is outside the encrypted backup archives (ADR 0015), so passkeys are neither backed up nor restored. See ADR 0015 addendum in research R11.
