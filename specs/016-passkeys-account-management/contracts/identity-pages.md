# Contract: Identity pages for passkeys and the account area

The Identity host serves Razor Pages under `/Account`. Nothing here is a JSON API: the browser submits forms, and the only script is `/js/passkeys.js`. Every route below is a Razor Page endpoint, so each is inside the existing `auth-rate-limit` policy (10 requests per minute per remote address) with no extra wiring (FR-037).

Common to every page under `/Account`:
- The response carries the unchanged ADR 0034 policy: `default-src 'none'; style-src 'self'; font-src 'self'; script-src 'self'; img-src 'self' data:; base-uri 'none'; object-src 'none'; frame-ancestors 'none'; form-action 'self' <client origins>`, plus `X-Content-Type-Options: nosniff` and `Referrer-Policy: no-referrer`. No `connect-src`, no inline script, no `style=` attribute, no `on*=` attribute.
- Every `POST` validates the anti-forgery token (`@Html.AntiForgeryToken()` in each form, as `Login` does today). A missing or wrong token is a `400` and changes nothing.
- All user-supplied text (passkey names, the username) is rendered as an HTML text node.

## `/Account/Login` (changed)

| Method and handler | Input | Behaviour |
|--------------------|-------|-----------|
| `GET` | `returnUrl`, `reauth` (`1` or absent) | Renders the existing username-and-password form, and, when passkeys are available (`PasskeyEnvironment.IsAvailable`), a second form: a "Sign in with a passkey" button inside an element carrying `data-passkey-mode="get"` and `data-options="<request options JSON>"`, made by `MakePasskeyRequestOptionsAsync(null)`. With `reauth=1` the heading says "Confirm it is you", and `returnUrl` is kept only if it is a local path starting `/Account/Manage`. |
| `POST` (default handler, unchanged fields) | `Input.Username`, `Input.Password`, `RequiresTwoFactor`, `TwoFactorInput.Code`, `ReturnUrl` | Unchanged password and code behaviour (ADR 0042 guard, lockout). On success it sets the recent sign-in marker. When the owner has no passkey and the prompt flag is unset and `reauth` is not `1`, it redirects to `/Account/Manage/FirstPasskey?returnUrl=...`; otherwise to the validated return URL. |
| `POST ?handler=Passkey` | `PasskeyCredentialJson` (hidden field filled by the script), `ReturnUrl` | `PerformPasskeyAssertionAsync`, then the policy of research R5. Success: sets the marker, writes the last-used time, signs in with method `passkey`, redirects to the validated return URL. Any failure: no session, the same page with the single message "Passkey sign-in failed. Try again or sign in another way.", one event. A locked-out account gets the same single message as every other failure (FR-004, US2 scenario 4); the page never says the account is locked. |

Never returned to the client: whether the credential existed, whether verification failed, whether the account is locked.

## `/Account/Manage/FirstPasskey` (new, requires sign-in)

The one-time "Add a passkey" step. Not gated by the recent-sign-in window (it follows a sign-in).

| Method | Behaviour |
|--------|-----------|
| `GET` | If the owner already has a passkey or the flag is set: redirect to the return URL. Otherwise set the flag (so it is shown once) and render the offer with "Add a passkey" (`data-passkey-mode="create"`, `data-options` from `MakePasskeyCreationOptionsAsync`) and "Skip". |
| `POST ?handler=Add` | Fields `PasskeyCredentialJson`, `Name`. Same add path as `/Account/Manage/Passkeys`, then redirect to the return URL. |
| `POST ?handler=Skip` | Renders a short note "You can add a passkey later from the account area" with a link to `/Account/Manage` and a "Continue" button to the validated return URL. This is the skip path of SC-002. |

## `/Account/Manage` (new, requires sign-in, not gated)

Overview. Shows the sign-in methods in plain words (number of passkeys, "password and authenticator code"), and links to the three pages below. No credential material. Links to a gated page are plain links; the gate is enforced on the target.

## `/Account/Manage/Password` (new, requires sign-in and a recent sign-in)

| Method | Fields | Behaviour |
|--------|--------|-----------|
| `GET` | none | The form. |
| `POST` | `CurrentPassword`, `NewPassword`, `ConfirmNewPassword` | `UserManager.ChangePasswordAsync`. Wrong current password or a new password that breaks the existing rules: the same page with field errors, nothing changes, one `CredentialChangeRefused` event. The rules are ASP.NET Core Identity's default composition rules (upper case, lower case, digit, symbol) with `RequiredLength = 8`, so the page accepts nothing that either the host's defaults or `create-owner` (8 characters) would refuse. Success: `CredentialChangeCoordinator.CompleteAsync`, redirect to `/Account/Manage` with a status message, event `PasswordChanged`. |

## `/Account/Manage/Authenticator` (new, requires sign-in and a recent sign-in)

| Method | Fields | Behaviour |
|--------|--------|-----------|
| `GET` | none | Generates a candidate key in memory and shows it once as the Base32 text and the enrolment URI, with a code field (no QR image: `create-owner` prints none and a QR needs a new pinned library). The candidate is carried in a Data Protection field (`Candidate`) valid 10 minutes. The old key is untouched. |
| `POST` | `Candidate`, `Code` | Verifies the code with the platform provider over a throwaway store holding only the candidate. Wrong code (or the old key's code): the same page with a message, old key untouched, one `CredentialChangeRefused` (`WrongCode`). Expired candidate or tampered field: the same, reason `InvalidCandidate`. Good code: one transaction replaces the key, resets the owner's replay rows, records the confirming code as used, then `CompleteAsync`; event `AuthenticatorReenrolled`. |

## `/Account/Manage/Passkeys` (new, requires sign-in and a recent sign-in)

| Method and handler | Fields | Behaviour |
|--------|--------|-----------|
| `GET` | none | Lists each passkey: name, added date, last used date (or "never"), and a `Handle` used by the rename and remove forms. Shows the add form (`data-passkey-mode="create"`, `data-options`) unless the owner has 10, in which case it explains the cap. If passkeys are unavailable (IP-literal issuer) it says why and shows no form. |
| `POST ?handler=Add` | `PasskeyCredentialJson`, `Name` | `PerformPasskeyAttestationAsync`, then inside one exclusive transaction: count (refuse at 10), validate the name, `AddOrUpdatePasskeyAsync`. Then `CompleteAsync`. Events `PasskeyAdded` or `PasskeyAddRefused` (reason `LimitReached`, `DeviceRefused`, `InvalidName`, `AttestationFailed`, `PasskeysUnavailable`). |
| `POST ?handler=Rename` | `Handle`, `Name` | Validates the name, updates it, `CompleteAsync`. Event `PasskeyRenamed`. A wrong or expired handle is `CredentialChangeRefused` (`InvalidHandle`). |
| `POST ?handler=Remove` | `Handle` | Inside one exclusive transaction: refuse if no working method would remain, else `RemovePasskeyAsync` and delete its last-used token, then `CompleteAsync`. Events `PasskeyRemoved` or `CredentialChangeRefused` (`LastMethod`). |

## The recent sign-in gate (`RequireRecentSignInAttribute`)

Applied to every page above marked gated, for both `GET` and `POST`.

| Situation | Result |
|-----------|--------|
| Not signed in | Challenge: redirect to `/Account/Login?returnUrl=<local path>` (existing behaviour). Account data is not rendered. |
| Signed in, marker missing or older than the window | `GET`: redirect `302` to `/Account/Login?reauth=1&returnUrl=<the page>`. `POST`: nothing is changed, one `CredentialChangeRefused` event (`ReauthenticationRequired`), and the same redirect. |
| Signed in, marker within the window | The page runs. |

The window is 10 minutes, measured from the marker. The setting `Identity:Account:RecentSignInWindowSeconds` can only shorten it (1 to 600).

## Static assets

| Path | Content |
|------|---------|
| `/js/passkeys.js` | Committed static file. Defines a handler for elements carrying `data-passkey-mode` (`create` or `get`). Uses `PublicKeyCredential.parseCreationOptionsFromJSON` or `parseRequestOptionsFromJSON` on the `data-options` text, `navigator.credentials.create` or `get`, writes `JSON.stringify(credential)` into the form's hidden field, and submits the form. Shows failures in an existing `[role=alert]` element by `textContent`. Calls no `fetch` and no `XMLHttpRequest`. Contains no credential or option values of its own. |
| `/css/identity.css` | Extended with classes for the list and the badge, using kit tokens only. |

The Chromium test fetches `/js/passkeys.js` from the running host and fails on a 404 (the ADR 0034 ignore-file defect cannot recur).
