# Quickstart: validating passkeys and account management

A run guide for proving the feature. It repeats no code. Details are in [contracts/](contracts/) and [data-model.md](data-model.md). Everything an agent runs uses fictional data and its own throwaway hosts, ports and files. **Agents never run against the developer's running stack, never touch `roleradar-identity-data`, and never run a certificate trust or import step.** Steps marked **Owner** are for Matt only.

## Prerequisites

- .NET 10 SDK, Node 22 and pnpm, Git Bash for the review gate.
- Playwright's Chromium installed for the web project (`pnpm --filter web exec playwright install chromium`, only if it is missing).
- Docker is needed only for the image-lane tests (`Lane=images`), not for the passkey browser tests.
- No certificate is trusted or created at any point. Passkeys work on `http://localhost` and `*.localhost`.

## 1. Fast loop while working

```bash
dotnet build RoleRadar.sln -c Release -v q --nologo -warnaserror
pwsh ./scripts/test-fast.ps1
```

Expected: build clean; Architecture, Unit and Contract tests pass, including the new classes listed in research R14.

One class or test:

```bash
dotnet test tests/RoleRadar.Tests.Unit -c Release --filter "FullyQualifiedName~PasskeyPolicy"
dotnet test tests/RoleRadar.Tests.Contract -c Release --filter "FullyQualifiedName~IdentityPasskey"
```

## 2. The migration on a copy (isolated, no running stack)

```bash
dotnet test tests/RoleRadar.Tests.Integration -c Release --filter "FullyQualifiedName~PasskeyMigrationRehearsal"
```

Expected: a throwaway SQLite file at the previous migration gets the new migration on a copy; `AspNetUserPasskeys` exists, the fictional owner, used-code row and grant are unchanged, and a second run changes nothing. `SchemaVersionConsistencyTests` (Unit) shows no pending model changes in all five roots.

## 3. The browser scenarios (Chromium virtual authenticator)

```bash
dotnet test tests/RoleRadar.Tests.Integration -c Release --filter "Lane=real-stack&FullyQualifiedName~IdentityPasskeyBrowser"
```

The class starts one in-process Identity host per scenario on `http://localhost:<free port>` with a throwaway database and fictional secrets, seeds the fictional owner, and runs the `identity-passkeys` Playwright project. Expected scenarios:

| Scenario | Expected |
|----------|----------|
| Add and sign in | Password plus code, the "Add a passkey" step appears, add it; sign out; "Sign in with a passkey" with one gesture reaches the destination, no username, password or code field shown |
| Rejected assertion | With user verification denied, then with an authenticator holding no credential: no session, the generic message, no cookie, one event |
| Last-method guard | In a database where the authenticator key is cleared, removing the only passkey is refused and the list is unchanged |
| The gate | With the window shortened to a few seconds, a change after the window sends the owner to sign in again and returns to the page; nothing changed before that |
| Cap | With nine passkeys seeded, the tenth is added and the eleventh is refused |
| Prompt once | Skipping the first-sign-in step shows the note with a link to the account area, and the step does not return at the next sign-in |

Recovery is not a browser scenario because the command refuses non-interactive input by design (research R13). It is covered by `OwnerRecoveryCommandTests` and `OwnerRecoveryHostContractTests`.

## 4. The CSP and static file guards

```bash
dotnet test tests/RoleRadar.Tests.Architecture -c Release --filter "FullyQualifiedName~AccountPagesPolicy"
dotnet test tests/RoleRadar.Tests.Unit -c Release --filter "FullyQualifiedName~AccountSecurityHeaders"
```

Expected: no inline script, `style=` or `on*=` in any Account page, no `connect-src`, and the policy string is byte for byte what ADR 0034 records.

## 5. The web gate (only when `web/` files changed)

```bash
pnpm --filter web run typecheck
pnpm --filter web run lint
pnpm --filter web run test
pnpm --filter web run build
bash scripts/linux-web-check.sh
```

Expected: all exit 0. The new Playwright project is ignored by the `chromium` project, so the Linux gate (no .NET) does not need it. Re-run the web unit suite once after the AppHost issuer change (`loopback-dev-loop.test.ts` must still pass unchanged).

## 6. End of phase

```bash
pre-commit run --all-files
bash -c "pwsh ./scripts/review-gate.ps1"
```

Run the review gate from Git Bash, not PowerShell. Report numbers from its output only, and say what could not run.

## 7. Owner checks

These need your machine, your browser and a real or realistic setup. Agents do not run them, with one exception: the Aspire loop of check 1 may be run by an agent when every database and volume it touches is throwaway.

1. **Aspire loop.** An agent ran it on 2026-12-10 with a virtual authenticator; see [observations.md](observations.md). Sign-in with password and code, adding a passkey, passkey sign-in and keeping your own web session after a passkey change all worked, and the Dashboard shows Identity as `localhost`. One defect predates the feature: the web app's Sign out is blocked by its own content security policy there and leaves you signed in to Identity. What is left for you is the same flow with your own platform authenticator, if you want it: `dotnet run --project src/RoleRadar.AppHost`, open `http://127.0.0.1:15003`.
2. **Recovery rehearsal in a throwaway container with a real terminal.** Use a scratch Identity volume (never `roleradar-identity-data`): run `create-owner`, add a passkey, then run `recover-owner`, type the token, type a new password twice and check that nothing appears as you type, enter a code from a fresh authenticator entry, and confirm the old passkey, old password and old code stop working and the new password and code sign in. Confirm abandoning at the code prompt changes nothing.
3. **Demo stack and real stack.** Sign in once with a passkey in each. The real stack needs the dev certificate trust you already have for Chromium; nothing new is asked.
4. **Authenticator app.** Re-enrol once from the account area and scan or type the new key into your real app, as ADR 0042 asked for the enrolment URI.
5. **MCP and the identity volume.** Nothing to do: no MCP republish, no Claude desktop restart and no `reconcile-read-models` run is needed (this feature touches no derived field, repository write path or tool schema). The new migration runs by itself at the next Identity start; take a copy of the identity volume first if you want a rollback point.

## Troubleshooting

| Symptom | Cause | Fix |
|---------|-------|-----|
| "This is an invalid domain" in the browser | The page was opened on an IP address such as `127.0.0.1` | Use `localhost` or the configured host name; passkeys need a domain |
| Passkey button missing | The issuer is an IP literal, or the browser lacks WebAuthn | The page says which; fix the issuer host |
| `429` during a manual run | More than 10 page requests in a minute from one address | Wait a minute; the budget test keeps a normal flow under it |
| `Migrate` throws "pending model changes" | A composition root builds the context without `IdentityStoreSetup` | Make that root call it; `SchemaVersionConsistencyTests` names the root |
