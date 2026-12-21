# Observations: sign-in through the full Aspire loop (T079)

**Run**: 2026-12-10, by the agent, on Windows, `dotnet run --project src/RoleRadar.AppHost`, driven by headless Chromium (Playwright) with a virtual authenticator. No person looked at the screens. Fictional owner only. No certificate was installed, trusted or ignored.

## What the run touched

Only data made for it. The loop's usual data already existed on the machine (the volume `roleradar-apphost-mongo-data` and an identity database under `%TEMP%`), so neither was used:

- the Identity database was made in a fresh folder, by running the loop with `TEMP` and `TMP` pointing there;
- the Mongo volume was a new `roleradar-apphost-mongo-data-t079`, through a one-line edit of `AppHostSettings.MongoDataVolumeName` that was reverted as soon as the AppHost had built.

The owner was seeded with `OwnerProvisioningService` and two-factor switched on directly, because `create-owner` needs a real console. Afterwards the run's container and its two volumes were removed. Containers, volumes, the four Windows certificate stores (current user and machine, Root and My) and the existing identity database files were identical before and after.

## Observed

1. **Identity address.** The Dashboard links Identity as `http://localhost:15001` (it writes the API and web links with `localhost` too). Identity listened on both `127.0.0.1` and `[::1]`. The web server's connection to Identity used `[::1]`, so the dual-stack note of ADR 0049 matters: binding `127.0.0.1` alone would not be enough.
2. **Password and code sign-in.** `http://127.0.0.1:15003/postings` redirected to `http://localhost:15001/connect/authorize`, then the sign-in page, the code step, the "Add a passkey" step, `/auth/callback` and back to the postings page, signed in. The Identity cookies on `localhost` were `SameSite=Lax` (the anti-forgery cookie `Strict`), all without `Secure`, and were sent. Chromium reported no cookie issue. It listed two informational issues (bounce tracking and performance).
3. **Add a passkey.** Added at the "Add a passkey" step; the sign-in then continued to the web app.
4. **Passkey sign-in.** With every cookie cleared (see 6), the sign-in page showed "Sign in with a passkey" and one click reached the web app signed in. This part used a second browser session and a second passkey, added from the account area.
5. **Own change, own session.** After renaming a passkey (which ends other sessions), the postings page was reloaded 660 seconds after sign-in, past the 10-minute access token. It answered `200` with no redirect to Identity, so the web app had refreshed with the refresh token it already held.
6. **Surprise: the web app's Sign out does not sign out of Identity here.** The browser blocked it: `web/server.ts` sends a fixed `form-action 'self' https://identity:5001 https://localhost:5001`, and the sign-out redirect goes to the loop's issuer, `http://localhost:15001`. The web app's own session cookie was removed, the Identity session was not, and the next page signed straight back in with no prompt.
   - This predates feature 016 (the policy line dates from 2026-11-06 and is not changed on this branch). It was not fixed here: the feature changes no web application code.
   - The compose stack's issuer `https://identity:5001` is in the list. The demo stack's `https://identity.localhost:5101` is not, so the demo is probably affected too. That was read from the code, not tested.
7. **Noise.** The AppHost logged "Failed to enable orchestration logging" once at start. Nothing depended on it.
