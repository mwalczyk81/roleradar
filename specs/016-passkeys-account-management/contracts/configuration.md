# Contract: configuration and derivations

## Inputs (existing)

| Setting | Source | Used for |
|---------|--------|----------|
| `Identity:IssuerUri` or `ROLERADAR_IDENTITY_ISSUER_URI` | configuration or environment (already read in `Program.cs`) | the relying party ID and the allowed origin |
| `Clients:*:RedirectUri`, `PostLogoutRedirectUri` | configuration | the Account CSP `form-action` origins (unchanged) |

## New setting

| Setting | Default | Valid | Purpose |
|---------|---------|-------|---------|
| `Identity:Account:RecentSignInWindowSeconds` | `600` | Bounded to 1 to 600 seconds; 0, negative, non-numeric or above 600 stops startup with a clear message | Shortens the recent sign-in window for the browser test of the gate. It cannot lengthen it (`RecentSignInWindowTests` proves a larger value never gives a window above 10 minutes). Not set in any compose file or deployment. |

## `PasskeyEnvironment` derivation

Input: the issuer URI string (may be unset) and, at request time, the request host.

| Issuer | `IsAvailable` | `IdentityPasskeyOptions.ServerDomain` | `ValidateOrigin` |
|--------|---------------|---------------------------------------|------------------|
| `https://identity:5001` | yes | `identity` | accept only `https://identity:5001`, `CrossOrigin` false |
| `https://identity.localhost:5101` | yes | `identity.localhost` | accept only `https://identity.localhost:5101` |
| `http://localhost:15001` | yes | `localhost` | accept only `http://localhost:15001` |
| `http://127.0.0.1:15001`, any IP literal | **no** | not set | not applicable. The pages say passkeys need a host name. |
| unset | yes unless the request host is an IP literal | null (the platform uses the request host) | platform default |

The comparison is exact on scheme, host (case-insensitive) and port. The origin is never hard-coded; the derivation is covered by `PasskeyEnvironmentTests` with the four values above.

## Other options set in code

| Option | Value | Why |
|--------|-------|-----|
| `IdentityOptions.Stores.SchemaVersion` | `IdentitySchemaVersions.Version3` | the `AspNetUserPasskeys` table |
| `IdentityPasskeyOptions.UserVerificationRequirement` | `"required"` | passkey satisfies both factors |
| `IdentityPasskeyOptions.ResidentKeyRequirement` | `"required"` | usernameless sign-in (browser hint; not enforced by the server) |
| `IdentityPasskeyOptions.AttestationConveyancePreference` | unchanged (null, meaning `none`) | no attestation is verified; a single-owner install gains nothing from it |
| `IdentityPasskeyOptions.AuthenticatorTimeout`, `ChallengeSize` | platform defaults (5 minutes, 32 bytes) | no reason to change |
| `SecurityStampValidatorOptions.ValidationInterval` | 1 minute | R7: the cookie tail below the access-token life |
| `SecurityStampValidatorOptions.TimeProvider` | the host's `TimeProvider` | tests control time |

## AppHost change

`AppHostSettings.IdentityIssuerUri` becomes `http://localhost:{IdentityHostPort}`. `ROLERADAR_IDENTITY_ISSUER_URI` (Identity and web) and `ROLERADAR_OIDC_AUTHORITY` (API) follow because they read that constant. The web redirect URIs, the API base URI and the web bind address stay on `127.0.0.1`. The architecture test that pins the old string is updated to the new one. Docs and the `LoopbackCookiePolicy` comment are corrected.
