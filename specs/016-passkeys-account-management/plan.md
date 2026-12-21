# Implementation Plan: Passkeys and Account Management

**Branch**: `016-passkeys-account-management` | **Date**: 2026-12-09 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `/specs/016-passkeys-account-management/spec.md`

## Summary

Add passkeys as a second sign-in method to the Identity host, and a signed-in account area under `/Account/Manage` for changing the password, re-enrolling the authenticator and managing passkeys. Password plus authenticator code stays as the fallback and as the way to enrol the first passkey. A passkey with user verification is both factors.

The mechanism is the passkey support in ASP.NET Core Identity on .NET 10 (`SignInManager` ceremony methods, `IdentityPasskeyOptions`, schema version 3 and one EF migration). No WebAuthn or CBOR code is written. The repository adds only policy around it: the 10-passkey cap, the last-method guard, a 10-minute recent-sign-in gate, one coordinator that ends other sessions after any credential change, ten security events, a log-scrubber extension, a CLI recovery command, and docs.

The design decisions that the spec left open are settled in [research.md](research.md): the passkey script needs no `fetch` so the CSP does not change (R3); the Aspire loop's Identity address moves from `127.0.0.1` to `localhost` because browsers reject an IP address as a relying party (R2, measured); the stamp check interval becomes 1 minute (R7); the global rate limit is kept and a counting test guards it (R9); new events are 5005 to 5014 (R10); the context must see schema version 3 in all five places that build it or `Migrate` throws (R11); the recovery command verifies the new code before it opens its one transaction (R13).

## Technical Context

**Language/Version**: C# on .NET 10 (nullable on, warnings as errors, UTC). Browser script in plain ES2022 (one file). Web tests in TypeScript with Playwright 1.65.1.

**Primary Dependencies**: ASP.NET Core Identity 10.0.15 (`Microsoft.AspNetCore.Identity.EntityFrameworkCore`, already pinned), Duende IdentityServer 8.0.11 (existing), EF Core 10.0.15 with SQLite (existing), Otp.NET 1.4.1 (existing, enrolment URI only). **No new package.** The browser uses the platform WebAuthn API and the Chromium DevTools `WebAuthn` domain for tests.

**Storage**: Identity SQLite database. One new table, `AspNetUserPasskeys`, from the platform schema version 3. Passkeys are outside the encrypted backup archives (ADR 0015); see research R11. No MongoDB change.

**Testing**: xUnit (`Unit`, `Contract`, `Architecture`, `Integration`), Playwright (virtual authenticator) launched by an Integration class in lane `real-stack`. No new test project and no new script.

**Target Platform**: The Identity host in the real stack (Docker, https), the demo stack, the Aspire loop (loopback http), and the browser tests (loopback http).

**Project Type**: Existing multi-project .NET solution with a web app. This feature changes the Identity host, the CLI, Observability, AppHost settings and docs; `web/` gets test and config files only.

**Performance Goals**: None beyond "a flow fits inside the rate limit" (7 of 10 planned, 8 enforced by test).

**Constraints**: CSP unchanged (`script-src 'self'`, no `connect-src`); no certificate step anywhere; fictional data only; LF line endings; never touch `bin/`, `obj/`, `dist/`; never run against the developer's running stack; never commit.

**Scale/Scope**: One owner, at most 10 passkeys, a handful of new pages (six) and one CLI command.

**MCP and derived fields (AGENTS.md hand-off).** This feature touches no derived stored field, repository write path or MCP tool schema, so **no MCP republish, no Claude desktop restart and no `reconcile-read-models` run is needed**. The hand-off says so in one line.

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-checked after Phase 1 design: unchanged, all PASS.*

| Principle | Status | Evidence |
|-----------|--------|----------|
| I. Privacy first | PASS | Fictional owner, passwords, keys and credential ids everywhere. Events carry no username, credential id, key, name or code (contracts/security-events.md). A log census test fails on any form of a fixture secret. Screenshots, if any, use the fictional owner. |
| II. Test-first | PASS | Every task writes the failing test first (listed in research R14 and the delivery order). Integration tests use temp SQLite files and in-process hosts; none touches a developer's container. The browser tests start their own host on a free loopback port. |
| III. Layering | PASS | All new code is in `RoleRadar.Identity` (a host with no Application or Domain dependency, as today), `RoleRadar.Cli` (already references Identity) and `RoleRadar.Observability`. No Domain or Application change, so no handler-decorator question arises. |
| IV. Named seams only | PASS | No generic repository, mediator, event bus or factory. `PasskeyService`, `CredentialChangeCoordinator`, `PasskeyEnvironment` are concrete named classes. |
| V. Agent safety and audit | N/A (no MCP tool or posting text involved) | The Identity security events are the audit record for this feature, one per outcome (contracts/security-events.md). |
| VI. stdio hygiene | N/A (`Mcp.Stdio` untouched) | The CLI command writes results to stdout, and errors and the recovery event to stderr. |
| VII. Durability and safe recovery | PASS | `recover-owner` is destructive and needs an interactive terminal plus an exact typed token; nothing changes before the new code is verified; one transaction. It is a CLI command like `wipe`, not a script. The migration is rehearsed on a copy and never run against the developer's volume. Backup effect stated (R11, ADR 0015 addendum). |
| VIII. Recorded decisions, pinned deps | PASS | ADR 0055 (new) and addenda to 0015, 0017, 0034, 0049. No package or image tag added or changed. |
| IX. Baseline conventions | PASS with one noted exemption | .NET 10, nullable, warnings as errors, UTC times, `TimeProvider`. `AspNetUserPasskeys` is a **framework-owned** table without `owner_id`, exempt on the same ground as the other Identity tables (ADR 0042: "we do not create them and cannot add columns without forking the schema"). The owner-keyed rows we add (user tokens) belong to the framework's token table. No new table of ours. |
| X. Standards first | PASS | Every new mechanism has a row below; the hand-rolled parts are small, named and in ADR 0055. |

## Standards considered

Names below were read from the Microsoft Learn API reference (`aspnetcore-10.0` / `efcore-10.0` views) on 2026-12-09. Items not on Learn are marked.

| Mechanism | What was checked | What was chosen | Why (ADR if hand-rolled) |
|-----------|------------------|-----------------|--------------------------|
| Passkey registration and assertion (WebAuthn, FIDO2, CBOR, COSE) | W3C WebAuthn Level 3; ASP.NET Core Identity passkey support; third-party FIDO2 libraries | `SignInManager.MakePasskeyCreationOptionsAsync`, `PerformPasskeyAttestationAsync`, `MakePasskeyRequestOptionsAsync(null)`, `PerformPasskeyAssertionAsync` | Built in, no gap. Used instead of `PasskeySignInAsync` only so the sign-in marker, the user-verified rule and lockout wording are ours (R5). |
| Passkey options | `IdentityPasskeyOptions` (`ServerDomain`, `ValidateOrigin`, `UserVerificationRequirement`, `ResidentKeyRequirement`, `AuthenticatorTimeout`, `ChallengeSize`, `AttestationConveyancePreference`); `IdentityOptions.Passkey` | `services.Configure<IdentityPasskeyOptions>`. `IdentityOptions.Passkey` does not exist on Learn. | Built in. |
| Passkey storage | `IdentityUserPasskey<TKey>`, `IdentityPasskeyData`, `UserPasskeyInfo`, `UserManager.AddOrUpdatePasskeyAsync` / `GetPasskeysAsync` / `GetPasskeyAsync` / `RemovePasskeyAsync` / `FindByPasskeyIdAsync`; `IdentityOptions.Stores.SchemaVersion`, `IdentitySchemaVersions.Version3` (`StoreOptions`, not `IdentityStoreOptions`) | Platform table and manager methods; one EF migration | Built in. |
| Relying party ID and origin | W3C WebAuthn (RP ID must be a valid domain, so an IP literal is invalid, and Chromium returned "invalid domain" for `127.0.0.1` in a scratch run); Learn passkeys article (host-header inference); `PasskeyOriginValidationContext` | `ServerDomain` and `ValidateOrigin` derived from the issuer URI in `PasskeyEnvironment`; IP-literal issuers report passkeys unavailable | Thin policy over built-in options (ADR 0055). |
| Loopback HTTP | Learn says "All passkey operations require HTTPS" and names no loopback exception; W3C Secure Contexts treats `localhost` and `*.localhost` as potentially trustworthy; `CookieSecurePolicy.SameAsRequest` is the cookie default | Prove the ceremony over `http://localhost` first (T001); fallback is a `SameAsRequest` post-configure under the existing loopback condition | Proven by test before any page is built (R2). |
| Ending other sessions | `UserManager.UpdateSecurityStampAsync`, `SignInManager.RefreshSignInAsync`, `SecurityStampValidatorOptions.ValidationInterval` (documented default 30 minutes), `OnRefreshingPrincipal`, `TimeProvider` | Stamp bump, `RefreshSignInAsync` for the current browser, interval 1 minute; owner's `PersistedGrants` rows deleted | Platform stamp mechanism. Grant deletion is by table because the CLI has no Duende services and the delete must share the recovery transaction (ADR 0055, R8). In the account and web flows it deletes only grants whose `SessionId` differs from the current sign-in's session id, so the owner's own web session survives (corrected before tasks; recovery deletes all; when the current session id cannot be read, every grant of the owner is deleted, failing closed). Duende `PersistedGrant.SessionId` and `IPersistedGrantService` are not on Learn; read from the Duende reference and source, and the sid equality is proved by a gating contract test. |
| Recent sign-in (10 minutes) | OIDC `max_age` / `auth_time`, RFC 9470 step-up, ASP.NET Core authorization policies, cookie `IssuedUtc` | One item in `AuthenticationProperties` at sign-in plus a page filter | None applies to a first-party Razor Page (`IssuedUtc` resets on sliding renewal). Hand-rolled, about 40 lines (ADR 0055, R6). |
| CSP and the browser call | W3C CSP3 (`connect-src` falls back to `default-src`; `form-action` is separate); the Learn article's `fetch` examples | No `fetch`: options in a `data-options` attribute, result posted through a form | Keeps ADR 0034 unchanged (R3). |
| Rate limiting | ASP.NET Core rate limiting middleware (`RequireRateLimiting`, `AddPolicy`); ADR 0017 | The existing `auth-rate-limit` policy, unchanged. A counting test enforces a flow budget. | Built in. Static-file exemption is not stated on Learn, so it is tested. |
| Anti-forgery | ASP.NET Core anti-forgery (`@Html.AntiForgeryToken()`, Razor Pages validation) | Same as `Login` today | Built in. |
| Opaque form handles and the re-enrolment candidate | ASP.NET Core Data Protection (`IDataProtector`, time-limited) | Purpose-bound, time-limited protected values | Built in, no gap. |
| Authenticator candidate check | The platform authenticator provider (ADR 0042); Otp.NET as verifier (rejected in ADR 0042) | Same provider, over a throwaway in-memory store holding only the candidate | No TOTP maths written (R13). |
| Authenticator enrolment output | `create-owner` prints the Base32 secret and URI, and no QR code (ADR 0017 described an ASCII QR that was never built) | Same output; a QR image library is not added | Would need a new pinned package; left out and flagged. |
| Security events | `LoggerMessage` source generator, ADR 0041 scheme | `SecurityEvents` 5005 to 5014 | Existing scheme. |
| Log scrubbing | `LogScrubber` and the web mirror | Added key fragments; no blob pattern | Existing mechanism, extended (R10). |
| Migration | EF Core migrations; Learn: Identity model options must also apply at design time, and EF 9+ throws on pending model changes (`HasPendingModelChanges`, on `RelationalDatabaseFacadeExtensions`) | One migration plus one shared store setup used by all five composition roots | Built in. |
| Test clock | `Microsoft.Extensions.Time.Testing.FakeTimeProvider` (Learn shows package 11.0.0) | The in-repo `FakeClock` pattern (`AuthenticatorCodeGuardTests`) | A new pinned package for twenty lines of test code is not worth Principle VIII work. |
| Browser authenticator in tests | Chromium DevTools `WebAuthn.addVirtualAuthenticator`, `setUserVerified` | Used through Playwright's CDP session | Platform tool; measured working in the scratch run. |
| Concurrency for cap and last method | EF/SQLite transactions | One exclusive write transaction around count and write | Built in; the test, not an assumption, decides the exact lock mode (R12). |

## Project Structure

### Documentation (this feature)

```text
specs/016-passkeys-account-management/
├── plan.md              # This file
├── research.md          # Phase 0 (decisions R1 to R17)
├── data-model.md        # Phase 1
├── quickstart.md        # Phase 1
├── contracts/           # Phase 1
│   ├── identity-pages.md
│   ├── security-events.md
│   ├── cli-recover-owner.md
│   └── configuration.md
├── checklists/requirements.md
├── tasks.md             # Phase 2 (/speckit-tasks)
└── observations.md      # written at T079 (the Aspire loop sign-in), not created yet
```

### Source Code (repository root)

```text
src/RoleRadar.Identity/
├── Configuration/
│   ├── IdentityStoreSetup.cs            # NEW  schema version 3, shared by all five roots
│   └── LoopbackCookiePolicy.cs          # EDIT comment only (and the fallback if T001 needs it)
├── Data/
│   ├── IdentityAppDbContextFactory.cs   # EDIT design time sees schema version 3
│   └── Migrations/                      # NEW  <ts>_AddPasskeys (+ Designer), snapshot updated
├── Services/
│   ├── PasskeyEnvironment.cs            # NEW  RP ID, origin, availability
│   ├── PasskeyPolicy.cs                 # NEW  pure rules: cap, names, working methods
│   ├── PasskeyService.cs                # NEW  add, rename, remove in one exclusive transaction
│   ├── PasskeyHandle.cs                 # NEW  Data Protection handle for forms
│   ├── PasskeyLastUsedStore.cs          # NEW  last-used times in user tokens
│   ├── OwnerSignIn.cs                   # NEW  sign-in with the recent sign-in marker
│   ├── RecentSignIn.cs                  # NEW  marker, window, RequireRecentSignInAttribute
│   ├── CredentialChangeCoordinator.cs   # NEW  stamp, grants, RefreshSignInAsync, event
│   ├── AuthenticatorEnrolment.cs        # NEW  candidate key, verify over a throwaway store
│   ├── OwnerRecoveryService.cs          # NEW  the recovery transaction
│   ├── CurrentSessionId.cs              # NEW  the session id Duende stamps on grants (IUserSession), null when unknown
│   ├── OwnerGrantRevocation.cs          # NEW  PersistedGrants delete by table, sparing one session id or none
│   ├── PasskeyRegistration.cs           # NEW  shared add path for FirstPasskey and Passkeys
│   ├── PasskeySignInPolicy.cs           # NEW  user-verified, lockout and reason rules after an assertion
│   └── OwnerProvisioningService.cs      # EDIT Create() uses IdentityStoreSetup
├── Pages/Account/
│   ├── Login.cshtml(.cs)                # EDIT passkey form and handler, reauth, prompt redirect
│   └── Manage/                          # NEW  Index, Password, Authenticator, Passkeys, FirstPasskey
├── wwwroot/js/passkeys.js               # NEW  the only script besides theme.js
├── wwwroot/css/identity.css             # EDIT list and badge classes (kit tokens only)
└── Program.cs                           # EDIT options, stamp interval, services, window setting

src/RoleRadar.Observability/
├── SecurityEvents.cs                    # EDIT ids 5005 to 5014, unmatched passkey failure
└── LogScrubber.cs                       # EDIT sensitive key fragments

src/RoleRadar.Cli/Commands/Identity/
├── RecoverOwnerCommand.cs               # NEW
├── ITerminal.cs                         # NEW  interactive, input, output (so tests need no console)
├── IdentityCommand.cs                   # EDIT register the command
└── CreateOwnerCommand.cs                # EDIT only if the composition root change needs it

src/RoleRadar.AppHost/AppHostSettings.cs # EDIT IdentityIssuerUri host is localhost

web/
├── app/lib/observability.ts             # EDIT scrubber mirror (changes with LogScrubber)
├── playwright.config.ts                 # EDIT new project identity-passkeys, ignored by chromium
└── tests/
    ├── e2e/identity-passkeys.spec.ts    # NEW
    ├── e2e/support/virtual-authenticator.ts  # NEW  CDP helper
    └── unit/observability.test.ts       # EDIT new vectors

tests/
├── RoleRadar.Tests.Unit/Identity/       # NEW  the unit tests listed in research R14
├── RoleRadar.Tests.Contract/Identity/   # NEW  page, gate, session, census, budget, recovery host tests
├── RoleRadar.Tests.Integration/         # NEW  PasskeyMigrationRehearsalTests, OwnerRecoveryCommandTests (lane default),
│                                        #      IdentityPasskeyBrowserTests (lane real-stack), image test additions (lane images)
└── RoleRadar.Tests.Architecture/        # EDIT AppHost parity; NEW AccountPagesPolicyArchitectureTests

docs/
├── adr/0055-passkeys-on-the-platform-provider.md   # NEW
├── adr/0015, 0017, 0034, 0049                       # addenda
├── adr/README.md                                    # index row
├── threat-model.md                                  # Authentication, Secrets and backups, Logs
└── cli-reference.md                                 # recover-owner
```

**Structure Decision.** Everything lives where the sign-in code already lives. No project is added. `web/` receives test, config and mirror-scrubber changes only; its application code and `session.server.ts` are unchanged (research R8, R16).

## ADR work

| ADR | Kind | Content |
|-----|------|---------|
| 0055 (new) | Decision | Passkeys on the platform provider. Decisions: usernameless discoverable credentials (R4), cap of 10 (R12), 10-minute window with the test-only shortening seam (R6), passkey counts as both factors via `PerformPasskeyAssertionAsync` and our policy (R5), `PasskeyEnvironment` derivation and the IP-literal rule (R2), grants of other sessions removed by table, all grants in recovery (R8), 1-minute stamp interval (R7), `PerformPasskeyAssertionAsync` over `PasskeySignInAsync`, no QR image, framework-table `owner_id` exemption, and what each hand-rolled part lost to. Alternatives and consequences. |
| 0015 | Addendum | The identity data now includes passkeys. Still outside backup archives, so a restore brings none back and losing the volume loses them; `create-owner` plus re-adding is the recovery. Passkeys are also bound to the site address. |
| 0017 | Addendum | The `auth-rate-limit` policy now also covers the account and passkey pages and is unchanged; the measured flow budget (max 8, planned max 7); the contingency named policy if a test ever fails. The recovery command and recent sign-in gate are added to the "security controls" list. |
| 0034 | Addendum | The `/Account` policy is unchanged and now serves `passkeys.js`; `connect-src` was considered and not added because the script uses no `fetch`; the new architecture test that guards it. |
| 0049 | Addendum | The Aspire loop's Identity address is `http://localhost:15001` because a WebAuthn relying party must be a domain; the rest of the loop stays on `127.0.0.1`. |

## Delivery order

Tests first and shown failing before each implementation, as the repository requires.

1. **T001, the gate to everything else.** A throwaway Identity host on `http://localhost:<port>` and Chromium's virtual authenticator: create a passkey, sign in with it, with a user whose `TwoFactorEnabled` is true, and see that no code prompt appears. If the platform's state cookie is dropped over plain HTTP, apply the recorded fallback before going on (R2). Confirm `SignInManager` behaviour for R5.
2. **Foundations.** `IdentityStoreSetup` and its five roots with `SchemaVersionConsistencyTests`; the migration and `PasskeyMigrationRehearsalTests`; event ids and `EventIdUniquenessTests`; scrubber fragments with the web mirror.
3. **Policy and services.** `PasskeyEnvironment`, `PasskeyPolicy`, `PasskeyService` (with the concurrency test), `RecentSignIn` (with the 1 to 600 bound test), then the **session-id gate**: a contract test proving a grant's `SessionId` equals the id token's `sid` and the session id Duende reports, which must pass before `CredentialChangeCoordinator` is written; then `CredentialChangeCoordinator` and `OwnerGrantRevocation` (with the two-session tests: the current session's refresh token still refreshes and its web session continues, another session's is refused at `/connect/token`), `AuthenticatorEnrolment`. The gate also measures a **re-sign-in in the same cookie jar** (the path the recent sign-in gate takes): the session id must be unchanged. Duende's `DefaultUserSession` is read to reuse the id for the same subject, but that is unmeasured. **Contingency, not a decision:** if re-sign-in mints a new session id, the coordinator cannot spare the web session's grants by id alone, so the task stops and reports. The options for the owner to choose between are (1) `OwnerSignIn` carries the previous session id into the new sign-in so it stays stable, or (2) a gate re-sign-in counts as a new session and the owner's web session ends at its next refresh, which contradicts FR-022 and would need a spec edit. Nothing is built for either until the owner chooses.
4. **Pages.** Login passkey form and handler; `FirstPasskey`; `Manage` pages; `passkeys.js`; the architecture test for the CSP; the request-budget test.
5. **Recovery.** `OwnerRecoveryService`, the command, its tests.
6. **Browser tests.** The Playwright project, the helper, the spec, `IdentityPasskeyBrowserTests`.
7. **AppHost and docs.** The issuer host change and its parity test, the `LoopbackCookiePolicy` comment correction (Identity on `localhost`, web and API on `127.0.0.1` are different sites), a sign-in through the full Aspire loop with the web app and a note of what was observed (no certificate step), ADR 0055 and the addenda, threat model, CLI reference, ADR index, quickstart run-through.
8. **Gate.** `dotnet build RoleRadar.sln -c Release -v q --nologo -warnaserror`, `pwsh ./scripts/test-fast.ps1`, the web typecheck, lint, tests and build, `bash scripts/linux-web-check.sh`, `pre-commit run --all-files`, and at the end `pwsh ./scripts/review-gate.ps1` from Git Bash. Numbers are reported from command output only.

## Complexity Tracking

No Constitution violation. These are the parts that are our own code where a reader might expect a library; each has an ADR 0055 entry naming what it lost to.

| Part | Why needed | Simpler or standard alternative rejected because |
|------|------------|--------------------------------------------------|
| Recent sign-in marker and page filter | No platform "signed in within N minutes" for a first-party page | Cookie `IssuedUtc` resets on sliding renewal; `max_age`/RFC 9470 are for relying parties and APIs |
| Grant deletion by table, sparing the current session | CLI has no Duende services and the delete must share the recovery transaction; the owner's own web session must survive their own change | `IPersistedGrantService` works only in the host and would give two behaviours; deleting every grant ended the owner's own web session |
| `Identity:Account:RecentSignInWindowSeconds` (shorten only) | A browser cannot move the server's clock, and waiting 10 minutes per run is not acceptable | A hidden clock endpoint or a production time override; or leaving the gate unproven in a browser |
| `PasskeyService` exclusive transaction | The cap and last-method rules must hold under concurrent requests | Count-then-write without a lock can exceed 10 or remove the last method |
| AppHost issuer host change | An IP literal cannot be a relying party | Leaving passkeys unavailable in the loop, which the spec forbids (FR-032) |
