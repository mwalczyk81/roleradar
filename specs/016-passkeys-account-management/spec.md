# Feature Specification: Passkeys and Account Management

**Feature Branch**: `016-passkeys-account-management`

**Created**: 2026-12-09

**Status**: Draft

**Input**: User description: "Add passkeys to the identity service and a signed-in account area, as one feature. Passkeys are an additional sign-in method alongside password plus authenticator code; nothing is removed."

## Clarifications

### Session 2026-12-09

- Q: How recent must a sign-in be for a credential change, and does it vary by action? → A: One 10-minute window for every credential change, measured from the moment of the most recent sign-in, with no per-action variation.
- Q: May the owner sign in with a passkey without typing a username? → A: Yes. Passkeys are created as discoverable credentials (resident key required) and one "Sign in with a passkey" button needs no username. Password plus authenticator keeps the username form.
- Q: How many passkeys may the owner hold? → A: At most 10.
- Q: What must the recovery command do about the authenticator? → A: Run authenticator enrolment itself in the terminal, the same flow as `identity create-owner` (new key and enrolment URI, as it prints them today, then the confirming code; it prints no QR code), and only then finish. The account is never left password-only. There is no web-side forced enrolment; the one-time "Add a passkey" offer after recovery stays.
- Q: What does "ends other sessions" mean exactly? → A: Revoke the owner's refresh tokens and persisted grants, and invalidate Identity cookie sessions through the security stamp. Access tokens already issued live up to 10 minutes (ADR 0017), and the web app's own session ends at its next refresh. That tail is accepted and no back-channel logout is added (FR-022).
- Q: How are the timing and percentage claims in SC-001 and SC-002 to be replaced? → A: With testable behaviour: one gesture and no further prompt for passkey sign-in, and an account-area link on the first-sign-in step's skip path.
- Q: Which rate limit covers the new endpoints? → A: The existing auth rate-limit policy (ADR 0017) (FR-037).
- Q: When does the state "no authenticator enrolled" arise? → A: Only by direct test setup. Recovery now always ends with an enrolled authenticator, so it does not arise after recovery.
- Q: Does the owner's own web session end when they change a credential? → A: No (correction applied before task generation). The account and web flows revoke only the owner's grants whose session id differs from the current sign-in's session id, so the current session's refresh token still refreshes and its web session continues. Every other session ends. The recovery command has no current session, so it revokes all of the owner's grants (FR-022, FR-030).

### Session 2026-12-10

- Q: May recovery also set a new password? → A: Yes (added after the command was first built). After the confirmation and before the new authenticator's code, it asks for a new password twice with nothing echoed. An empty first entry keeps the current one. The rules are the account area's password rules, checked by the platform's validators before anything is written. The password is stored in the same single step as everything else, and is never printed or logged (FR-030).

## User Scenarios & Testing *(mandatory)*

The only user is the owner, the single person who owns this RoleRadar install. The owner account is created from the command line, so there is no web sign-up. Today the owner signs in with a password and a six-digit authenticator code, and has no screen to change either one.

### User Story 1 - Add a passkey (Priority: P1)

The owner signs in the usual way (password, then authenticator code). On that first successful web sign-in, if the owner has no passkey, a skippable "Add a passkey" step is offered before the owner continues to where they were going. The owner can add a passkey there, or skip it. The step is shown once. After that, the same action stays available in the account area.

**Why this priority**: Nothing else in this feature works until a passkey exists. It is also the smallest slice that delivers value: the owner can enrol a device-bound or synced credential and see it listed.

**Independent Test**: Sign in as a fictional owner with no passkey, accept the offered step, complete it with a virtual authenticator, and see the passkey listed in the account area.

**Acceptance Scenarios**:

1. **Given** an owner with no passkey who has never been offered the step, **When** they complete a password and authenticator-code sign-in, **Then** they see the "Add a passkey" step before reaching their original destination.
2. **Given** the "Add a passkey" step is showing, **When** the owner skips it, **Then** they see a short note that a passkey can be added later from the account area, with a link to it and a button to continue to their original destination, and the step is not shown on any later sign-in.
3. **Given** the "Add a passkey" step is showing, **When** the owner completes it, **Then** the passkey is saved with a name the owner can recognise, the owner continues to their original destination, and the passkey appears in the account area list.
4. **Given** an owner who already has a passkey, **When** they sign in with password and authenticator code, **Then** the step is not shown.
5. **Given** the owner cancels the browser's passkey prompt, or the browser or device cannot create a passkey, **When** the step fails, **Then** no passkey is saved, the owner sees a plain message with the option to retry or skip, and their sign-in is unaffected.
6. **Given** a device that cannot store a discoverable credential (one that can be found without typing a username), **When** the owner tries to add a passkey on it, **Then** no passkey is saved and the owner is told this device cannot be used.

---

### User Story 2 - Sign in with a passkey (Priority: P1)

An owner with a passkey chooses to sign in with it. A single "Sign in with a passkey" button on the sign-in page needs no username: the device offers the owner's passkey and one gesture on the device (a fingerprint, face scan or device PIN, which proves who is present) completes sign-in. The owner is not asked for an authenticator code afterwards, because a passkey used with that check satisfies both the "something you have" and "something you are or know" factors. Password plus authenticator code remains available on the same page as a fallback, and keeps the username form.

**Why this priority**: This is the reason the feature exists. It is P1 together with Story 1 because a passkey nobody can sign in with has no value.

**Independent Test**: With a passkey already enrolled on a virtual authenticator, sign in using it and reach the original destination with no code prompt. Then sign in with password and code and see that still work.

**Acceptance Scenarios**:

1. **Given** an owner with an enrolled passkey, **When** they press "Sign in with a passkey" without typing anything and approve it on the device, **Then** they are signed in with that one gesture and no further prompt (no username, password or authenticator code) and continue to their original destination.
2. **Given** a passkey sign-in where the device did not verify the person (no fingerprint, face or PIN check), **When** the sign-in is submitted, **Then** it is rejected and the owner is told to use a passkey with verification or sign in another way.
3. **Given** a passkey assertion that is invalid, replayed, for an unknown credential or for another site, **When** it is submitted, **Then** sign-in is rejected with a generic message that does not reveal why, no session is created, and the owner can still sign in with password and code.
4. **Given** an owner whose account is locked out from failed attempts, **When** they present a valid passkey, **Then** sign-in is still refused until the lockout ends, with the same generic message as any other rejection.
5. **Given** the owner cancels the browser prompt, or the browser does not support passkeys, **When** they return to the sign-in page, **Then** password and authenticator code still work and nothing else about the page changes.
6. **Given** an owner who signs in with password and authenticator code, **When** they do so after this feature ships, **Then** the experience is the same as today, including that a used authenticator code cannot be used again.

---

### User Story 3 - See and manage passkeys (Priority: P2)

In the account area the owner sees every passkey with its name, when it was added and when it was last used. They can add another, rename one, or remove one. The owner can never remove or break their last working way to sign in.

**Why this priority**: Owners need to retire a lost laptop's passkey and keep the list understandable. It depends on Story 1.

**Independent Test**: With two passkeys enrolled, rename one, remove one, then (on a test database with the authenticator key cleared) attempt to remove the other and see the removal refused. Separately, with 10 passkeys enrolled, attempt to add an 11th and see it refused.

**Acceptance Scenarios**:

1. **Given** an owner with passkeys, **When** they open the passkeys page, **Then** each passkey shows its owner-chosen name, date added and date last used, and no credential material.
2. **Given** a listed passkey, **When** the owner renames it, **Then** the new name is shown and the passkey still signs in.
3. **Given** a listed passkey and another working sign-in method, **When** the owner removes it, **Then** it is gone from the list and can no longer sign in.
4. **Given** the owner's only working sign-in method is one passkey because no authenticator is enrolled, **When** they try to remove it, **Then** the removal is refused with a plain explanation, and nothing changes. This state does not arise in normal use: `create-owner` enrols an authenticator, re-enrolment replaces it, and recovery ends with a new one. It exists only by direct test setup, so the guard is proved by tests that create it.
5. **Given** a name that is empty, too long or contains markup, **When** the owner saves it, **Then** it is rejected or stored and shown as plain text only.
6. **Given** a second passkey being added with an authenticator that already holds one of the owner's passkeys, **When** the device refuses the duplicate, **Then** the owner is told the device is already registered and nothing is added.
7. **Given** the owner already holds 10 passkeys, **When** they try to add another, **Then** it is refused with a message telling them to remove one first, and nothing is added.

---

### User Story 4 - Change password and re-enrol the authenticator (Priority: P2)

In the account area the owner can change their password and replace their authenticator app's key, for example after a phone is lost. Re-enrolling shows a new key and an enrolment link as text (no QR image, as `identity create-owner` shows none) to type or open in the authenticator app, and confirms it with a first code. The used-code protection from ADR 0042 is reset together with the key, so codes from the old key never carry over and the first code of the new key is not mistaken for a replay.

**Why this priority**: These are the missing maintenance actions for the existing fallback. They need the account area and the re-authentication gate, so they follow Stories 1 to 3.

**Independent Test**: Change the password and sign in with the new one. Re-enrol the authenticator, confirm with a code from the new key, and see that a code from the old key is refused.

**Acceptance Scenarios**:

1. **Given** a recent sign-in, **When** the owner enters the correct current password and a new password that meets the existing password rules, **Then** the password changes and the owner is told so.
2. **Given** the current password is wrong or the new password breaks the rules, **When** the owner submits, **Then** nothing changes and the form shows what to fix.
3. **Given** a recent sign-in, **When** the owner starts re-enrolment, **Then** they see a new key and an enrolment link, both as text and with no QR image, and the old key keeps working until the new key is confirmed with a valid code.
4. **Given** re-enrolment is confirmed with a valid code from the new key, **When** the owner next signs in with a code, **Then** only codes from the new key work, and the first valid code from the new key is accepted once.
5. **Given** re-enrolment is abandoned or confirmed with a wrong code, **When** the owner leaves the page, **Then** the old key is unchanged and still works.

---

### User Story 5 - Recent sign-in required, and other sessions end (Priority: P2)

Every credential change (add, rename, remove a passkey; change password; re-enrol authenticator) requires a sign-in within the last 10 minutes, the same for every action. If the owner's last sign-in is older, they are asked to sign in again, then returned to what they were doing. Whenever a credential changes, the refresh tokens and persisted grants of every other session are revoked and other Identity cookie sessions are invalidated, so a stolen session cannot be renewed after a change. The owner's own session is not ended by their own change: their Identity session, and the web app session that came from it, carry on and keep refreshing. Access tokens already issued to other sessions run out within 10 minutes and those web sessions end at their next refresh; that tail is accepted (FR-022).

**Why this priority**: These are the safeguards that make the account area safe to ship. They are separate from the change screens so each can be tested alone.

**Independent Test**: Age the sign-in past 10 minutes and attempt a change (it asks for sign-in); sign in again and finish the change; confirm a second Identity cookie session and a refresh token issued to another session before the change no longer work, and that the current session's own refresh token still refreshes and its web session continues.

**Acceptance Scenarios**:

1. **Given** a sign-in older than 10 minutes, **When** the owner opens a change action or submits one, **Then** they are asked to sign in again and nothing is changed until they do.
2. **Given** the owner signs in again, **When** they finish, **Then** they return to the action they started, and the change completes without re-entering unrelated data lost to the detour.
3. **Given** a recent sign-in, **When** the owner completes any credential change (including a rename, and including the first passkey added right after sign-in), **Then** every refresh token and persisted grant whose session id differs from the current sign-in's session id is revoked, every other Identity cookie session is invalidated, and the owner's current Identity session keeps working. The current session's own refresh token still refreshes at `/connect/token`, and the web app session that came from it continues.
4. **Given** a credential change just completed, **When** the web app of another session (a session id different from the current one) next refreshes its access token (within the last minute of that token's up to 10-minute life), **Then** the refresh is refused and that web app session ends, and that session's owner signs in again.
5. **Given** a signed-out visitor, **When** they request any account page, **Then** they are sent to sign in and see no account information.
6. **Given** a state-changing request without a valid anti-forgery token, **When** it is submitted, **Then** it is refused and nothing changes.

---

### User Story 6 - Audited security events with clean logs (Priority: P2)

Every passkey sign-in outcome and every credential change raises a security event in the existing numbered sign-in event scheme, so the owner can see what happened from the logs and health tooling. No event, log line or error carries credential material, credential ids, public keys, passkey names or usernames.

**Why this priority**: The project's privacy rule (Principle I) and threat model make this a release gate, not an extra.

**Independent Test**: Run each flow (success and failure) with the log scrubber's tests and see one event per outcome with the expected fields and none of the forbidden values.

**Acceptance Scenarios**:

1. **Given** any passkey sign-in, successful or not, **When** it completes, **Then** exactly one event records the outcome with the account's subject id when the account is known, and never the username that was typed.
2. **Given** any credential change (passkey added, renamed, removed; password changed; authenticator re-enrolled; recovery used), **When** it completes or is refused, **Then** exactly one event records what happened.
3. **Given** the events and logs from every flow in this feature, **When** they are scanned, **Then** none contains a credential id, key material, assertion or attestation data, a passkey name, a password, an authenticator key or code, or a username.
4. **Given** the threat model, **When** this feature ships, **Then** it describes passkeys, the account area, the recovery command and the new events.

---

### User Story 7 - Recover from the command line (Priority: P3)

If the owner has lost every passkey and the authenticator app, they run a command-line recovery command on the machine that hosts the install. It asks for explicit interactive confirmation, like the other destructive commands. It then offers to set a new password, typed twice and not shown, or to keep the current one. It then runs authenticator enrolment itself in the terminal, the same flow as `identity create-owner`: a new key and enrolment URI printed in the terminal, and a confirming code from the new authenticator. Only when that code is accepted does it clear the old passkeys and the old authenticator and finish. The account is never left with a password alone. The owner then signs in with their password (the new one if they set one) and a code from the new authenticator, and is offered the "Add a passkey" step once.

**Why this priority**: It is the escape hatch for a rare lockout. Without it, losing both factors would force recreating the owner.

**Independent Test**: Enrol a passkey and an authenticator, run the recovery command, answer the confirmation and the enrolment prompts with a code from the new key, and see that the old passkey and old code no longer work, the new code does, and the web sign-in does not ask for enrolment.

**Acceptance Scenarios**:

1. **Given** the recovery command runs without an interactive terminal, or without the exact confirmation, **When** it starts, **Then** it changes nothing and exits with a clear message.
2. **Given** the owner confirms, **When** the command shows the new key and enrolment URI, **Then** nothing has been changed yet, and entering a wrong code, or abandoning the command, leaves the old passkeys, old authenticator and sessions exactly as they were.
3. **Given** the owner enters a valid confirming code, **When** the command finishes, **Then** all old passkeys are removed, the authenticator key is replaced and its used-code record reset, all of the owner's refresh tokens and persisted grants are revoked (no session is current) and every Identity cookie session is invalidated, and an event records that recovery happened.
4. **Given** recovery has completed, **When** the owner next signs in on the web, **Then** they sign in with their password and a code from the new authenticator, are not sent through any enrolment step, and are offered the "Add a passkey" step once.
5. **Given** the command prints its result, **When** the output is read, **Then** it shows no credential material beyond the new key and enrolment URI that enrolment shows by design, and no usernames beyond what `create-owner` prints today.
6. **Given** the owner has confirmed, **When** they type a new password twice and then a valid confirming code, **Then** the new password is stored in the same step as the new authenticator key, the old password no longer signs in, and neither password is shown or logged. **When** they leave the first entry empty, **Then** the password stays as it was.
7. **Given** the two password entries differ, or the password breaks a rule of the account area's password page, **When** the command checks them, **Then** it says why and exits with nothing changed, before it shows a new authenticator key.

---

### Edge Cases

- The owner opens the account area in a browser with no passkey support: passkey actions explain this and are not offered; password, authenticator and recovery actions still work.
- The issuer address changes (for example from the dev loop to the demo stack): passkeys are tied to the site they were created for and stop working there. Password plus authenticator code still works, and the owner can add new passkeys for the new address.
- The identity database is lost or replaced: passkeys are gone with it (they are not in backup archives, see Assumptions). `identity create-owner` restores access, and the owner adds passkeys again.
- Two passkey enrolments or two removals are submitted at once: exactly one wins, and the last-method guard still holds afterwards.
- The owner removes a passkey while signed in with that passkey: the current Identity session and its web session continue, as for any credential change, and other Identity cookie sessions and the refresh tokens of other sessions are cut off.
- A grant has no session id, or the current sign-in's session id cannot be read: the grant counts as another session and is revoked, and if the current id is unknown every grant of the owner is revoked (the change fails closed toward ending sessions, never toward leaving a stale one).
- Re-signing in for the gate inside the same browser keeps that browser's session id, so the owner's web session survives the re-sign-in as well as the change.
- A device offers more than one passkey on the "Sign in with a passkey" button: the owner picks one, and only one of the owner's registered passkeys can succeed.
- A passkey assertion arrives with no matching registered credential (for example from a device that holds a passkey for a removed entry): rejected like any invalid assertion, with no account identified and so no subject id in the event.
- Several rapid requests hit the sign-in or account pages: over the auth rate limit they are refused (FR-037) and have no side effects. A normal add-passkey or sign-in flow stays inside the limit.
- The recovery command is interrupted after showing the new key: nothing has changed, and running it again shows a new key.
- A passkey assertion arrives for a credential the owner already removed: rejected like any invalid assertion.
- Re-authentication expires while the owner is part-way through re-enrolment: the pending new key is discarded, the old key stays, and the owner starts again.
- A re-authentication detour loses form input: the owner re-enters it, but sees no partial change applied.
- The owner enters the authenticator code for the new key twice during confirmation: the second use is refused as a replay, as for any sign-in.
- The sign-in page is opened from a link with a return destination that is not local to this site: the destination is ignored, as it is today.

## Requirements *(mandatory)*

### Functional Requirements

**Sign-in methods**

- **FR-001**: The system MUST offer passkey sign-in as an additional method on the sign-in page, alongside password plus authenticator code, and MUST NOT remove or weaken the existing method.
- **FR-002**: A passkey sign-in that included device user verification MUST complete sign-in without asking for an authenticator code.
- **FR-003**: A passkey sign-in without device user verification MUST be rejected.
- **FR-004**: A rejected passkey sign-in MUST show a generic message that does not say whether the credential, the account or the verification was at fault, and MUST create no session.
- **FR-005**: A locked-out account MUST NOT be able to sign in with a passkey until the lockout ends.
- **FR-006**: Password plus authenticator code sign-in MUST behave as it does today, including the single-use rule for authenticator codes from ADR 0042 and the existing lockout rules.
- **FR-007**: A return destination on sign-in MUST still be honoured only when it is local to the site, for both methods.

**Adding a passkey**

- **FR-008**: On the first successful web sign-in by an owner with no passkey, the system MUST offer a skippable "Add a passkey" step before continuing to the original destination, and MUST NOT show it again after it has been completed or skipped.
- **FR-009**: Adding a passkey MUST be possible from the account area at any time, and the owner MUST give or accept a name for it. A passkey MUST be created as a discoverable credential that requires user verification; a device that cannot store one MUST be refused with a plain message and nothing saved.
- **FR-010**: Adding a passkey MUST require a recent sign-in (FR-021), and the first passkey MUST be enrollable using only a password plus authenticator-code sign-in.
- **FR-011**: A passkey MUST be created only for the site the owner is on; a passkey for another site MUST NOT be accepted.
- **FR-012**: The system MUST reject a request to add a device's passkey a second time and tell the owner.

**Account area**

- **FR-013**: The system MUST provide a signed-in account area at `/Account/Manage` in the identity host, reachable only after sign-in and never exposing account data to a signed-out visitor.
- **FR-014**: The account area MUST let the owner change their password by giving the current password and a new one that follows the existing password rules.
- **FR-015**: The account area MUST let the owner re-enrol the authenticator: show a new key, confirm it with a valid code, and only then replace the old key. The used-code record MUST be reset together with the key.
- **FR-016**: The account area MUST list passkeys with name, date added and date last used, and MUST let the owner rename and remove them. It MUST NOT show credential ids, keys or any material that could be used to sign in.
- **FR-017**: Passkey names MUST be shown as plain text only, limited in length, and never used as a link target, identifier or log value.
- **FR-018**: Every account action that changes state MUST be protected against cross-site request forgery.

**Guardrails**

- **FR-019**: The system MUST refuse any change that would leave the owner with no working sign-in method. A passkey counts as a method; password plus authenticator counts only while an authenticator is enrolled.
- **FR-020**: Re-enrolling the authenticator MUST NOT leave a moment where password plus authenticator is unusable and no passkey exists.
- **FR-021**: Every credential change (add, rename, remove a passkey; change password; re-enrol authenticator) MUST require a sign-in within the last 10 minutes. The window is the same for every action, and is measured from the moment of the owner's most recent sign-in (by either method, including a re-sign-in for this purpose), not from their last activity. An owner outside the window MUST be asked to sign in again and returned to the action.
- **FR-022**: Any credential change made through the account or sign-in flows (add, rename, remove a passkey; change password; re-enrol authenticator) MUST (a) revoke the owner's refresh tokens and persisted grants **whose session id differs from the current sign-in's session id** (the `sid` of the session making the change), and (b) change the owner's security stamp so every Identity cookie session other than the one making the change is invalidated, while the current Identity session stays signed in. The owner's own change MUST NOT end the owner's own session: the current session's refresh token keeps refreshing and the web app session that came from it continues. The following tail is accepted for every other session: access tokens already issued stay valid for up to 10 minutes (ADR 0017); the web app holds its session on its server and refreshes its access token only when less than a minute of that token's life remains, so another session's web session ends at that next refresh, which fails because its refresh token is revoked; and other Identity cookie sessions end at their next security-stamp check, which the plan MUST set so that it is no later than the access-token tail. A grant with no session id counts as another session; when the current session id cannot be determined, all of the owner's grants are revoked. The recovery command (FR-030) has no current session and revokes all of the owner's grants. No back-channel logout is added.
- **FR-023**: Concurrent changes MUST NOT be able to bypass FR-019.

**Sign-in shape and limits**

- **FR-024**: Passkey sign-in MUST be usernameless: one "Sign in with a passkey" button on the sign-in page, with no username field required, backed by passkeys created as discoverable credentials (FR-009). The password plus authenticator method keeps its username form. No conditional or autofill passkey prompt is part of this feature.
- **FR-025**: The owner MUST NOT be able to hold more than 10 passkeys. An attempt to add an eleventh MUST be refused with a plain message and raise an event, and concurrent additions MUST NOT push the count past 10.

**Events and logging**

- **FR-026**: Every passkey sign-in outcome (success and each failure kind) and every credential change or refusal MUST raise exactly one security event in the existing numbered sign-in event scheme, extending it with new numbers.
- **FR-027**: Events and log lines MUST carry the account's subject id only when the account is known, and MUST NOT carry usernames typed by a visitor, credential ids, keys, assertions, attestation data, passkey names, passwords, authenticator keys or codes.
- **FR-028**: The log scrubber and its tests MUST be extended so any of the values in FR-027 appearing in a log fails a test.
- **FR-029**: `docs/threat-model.md` MUST describe passkey sign-in, the account area, the guardrails, the recovery command and the new events, and MUST be updated in the same change.

**Recovery**

- **FR-030**: A command-line recovery command MUST do nothing unless the owner confirms interactively with the same kind of exact confirmation the other destructive commands use. After confirmation, and before the confirming code, it MUST ask for a new password twice with the input not echoed; an empty first entry keeps the current password. A new password MUST satisfy the same rules as the account area's password page, checked by the platform's password validators before anything is written; entries that differ or break a rule MUST end the command with the account unchanged. A new password MUST never be printed or logged. It MUST then run authenticator enrolment in the terminal by the same flow as `identity create-owner` (new key and enrolment URI, as it prints them today, then the confirming code; it prints no QR code). Only when the confirming code is accepted MUST it, as one all-or-nothing step, store the new password if one was given, replace the authenticator key (resetting the used-code record), remove all of the owner's passkeys, revoke all of the owner's grants and invalidate all Identity cookie sessions (FR-022: no session is current in the CLI), and raise an event. A wrong code, an interruption or any failure before that point MUST leave the account exactly as it was.
- **FR-031**: After recovery the account MUST have an enrolled authenticator, so it is never left with a password alone. The web sign-in MUST NOT add any enrolment step, and the "Add a passkey" step MUST be offered again once.

**Environments, security controls and data**

- **FR-032**: Passkeys MUST work on a plain-HTTP loopback address, in the demo stack and in the Aspire dev loop. The site identity and allowed addresses MUST be derived from the configured issuer address and MUST NOT be hard-coded.
- **FR-033**: The account and sign-in pages MUST keep a script policy that allows only scripts from the site itself; no inline script and no policy loosening is permitted. Passkey browser code MUST ship as a static file.
- **FR-034**: Passkey data MUST be stored in the identity database with an automated migration, and MUST be covered by tests that run against an isolated database.
- **FR-035**: No step in using, building, testing or documenting this feature may require trusting, installing or exporting a certificate.
- **FR-036**: All fixtures, tests, screenshots and documentation MUST use fictional data only.
- **FR-037**: Every new passkey endpoint (registration and sign-in ceremonies included) MUST fall under the existing auth rate-limit policy (ADR 0017: 10 requests per minute per remote address). A request over the limit MUST be refused with no side effects, and a normal add-passkey or passkey sign-in flow MUST complete inside the limit.

### Key Entities

- **Owner account**: The single account for the install. Has a password, an optional authenticator enrolment, zero or more passkeys, a security stamp that changes when any credential changes, and a flag recording whether the "Add a passkey" step has been offered.
- **Passkey**: One stored discoverable credential for the owner (at most 10). Has an owner-chosen name, when it was added, when it was last used, and the verified public credential data held by the platform. Credential data is never displayed or logged.
- **Authenticator enrolment**: The owner's authenticator key plus the record of codes already used (ADR 0042). Replacing the key resets the record.
- **Sign-in method**: A way the owner can currently get in: any passkey, or password plus authenticator when one is enrolled. The set must never be empty.
- **Recent sign-in marker**: When the owner last signed in (by either method), used for the 10-minute re-authentication window.
- **Security event**: A numbered, structured log record of a sign-in outcome or credential change, with a subject id and no secrets.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Passkey sign-in needs one device gesture and no further prompt: with a virtual authenticator, pressing "Sign in with a passkey" on a fresh sign-in page reaches the original destination with no username, password or authenticator-code field shown or submitted.
- **SC-002**: From the first-sign-in step's skip path, the owner reaches the account-area add-passkey action by a link on the page shown after skipping, with no typed address; an end-to-end test skips the step, follows the link and adds a passkey.
- **SC-003**: In automated end-to-end tests with a virtual authenticator, passkey sign-in succeeds, a rejected assertion creates no session, and no owner can remove their last working sign-in method.
- **SC-004**: With the sign-in older than the re-authentication window, 100% of credential-change attempts are blocked until the owner signs in again, and none partly applies.
- **SC-005**: After any credential change made in the account area, a refresh token issued to another session before it is refused at `/connect/token`, every other Identity cookie session is rejected at its next security-stamp check, and the current Identity session still works, including a refresh with the current session's own refresh token and the continuation of its web session. Access tokens already issued to other sessions stay valid for up to 10 minutes and those web sessions end at their next refresh; tests assert this tail, and assert that no back-channel logout exists. After the recovery command, no refresh token of any session is accepted.
- **SC-006**: Every sign-in outcome and credential change in this feature produces exactly one event, and a scan of all event and log output from every test flow finds zero credential ids, keys, assertion data, passkey names, usernames, passwords or codes.
- **SC-007**: Password plus authenticator-code sign-in, lockout and single-use codes behave exactly as before the feature, proved by the existing tests passing unchanged.
- **SC-008**: Passkey sign-in works on loopback HTTP, in the demo stack and in the dev loop with no hard-coded address and no certificate trust step, verified by tests in each environment that exists in CI.
- **SC-009**: The script policy on the account and sign-in pages is no looser than before this feature, enforced by a test that fails if it changes.
- **SC-010**: After the recovery command completes, no old passkey and no old authenticator code can sign in, a code from the new authenticator can, and the account never has a moment with an authenticator missing: a recovery stopped at any point before the confirming code leaves the old password, old passkeys and old authenticator working.

## Assumptions

- The only user is the single owner; there are no other accounts, no roles and no web sign-up. The owner is still created by the `identity create-owner` CLI command.
- Passkeys are an additional method. Password plus authenticator code stays as the fallback, as the way to enrol the first passkey, and as the way to recover access. Nothing is removed.
- A passkey with user verification satisfies both factors, so no authenticator code follows it. A passkey without user verification is never enough on its own.
- The "Add a passkey" prompt appears once on the first successful web sign-in with no passkey, because there is no sign-up flow to attach it to. It does not appear for CLI-only flows.
- "Last working sign-in method" means: any passkey, or password plus authenticator while an authenticator is enrolled. An owner who has an authenticator may remove all passkeys. An owner without an authenticator may not remove their last passkey. In normal use an authenticator is always enrolled (`create-owner`, re-enrolment and recovery all end with one), so the guard is a defensive invariant, proved by tests that clear the authenticator directly.
- The owner's current Identity session survives their own credential change, and so does the web app session that came from it, because only grants of other sessions (a different session id) are revoked. Other Identity cookie sessions are invalidated through the security stamp. Another session's web app ends at its next refresh. The repository sets no security-stamp check interval today, so the plan sets one. The recovery command is the one exception: no session is current there, so it ends every session.
- Re-authenticating means signing in again by either method; a passkey sign-in counts as one.
- A passkey assertion identifies the account only by its credential, since no username is typed. A failed assertion for an unknown credential counts against the rate limit but against no account's lockout. A failed assertion for a known credential follows the existing lockout rules, and a locked account is refused regardless of method.
- Passkey data lives in the identity database. That database is on its own volume and, under ADR 0015, is not part of the encrypted backup archives. So a restore from backup does not bring passkeys back, and losing the identity volume loses them. In both cases `identity create-owner` restores access with password and authenticator code, and the owner adds passkeys again. Passkeys are also tied to the site address, so a change of issuer address makes them unusable even with the data intact. This feature adds no backup or restore behaviour; it documents this consequence.
- Platform passkey support in the framework (ASP.NET Core Identity on .NET 10) is used for registration, assertion checking and storage. No WebAuthn or CBOR parsing is written in this repository. API and option names are verified against the Microsoft Learn reference in the plan's "Standards considered" table.
- This feature touches no domain data, derived fields, repository write paths, or MCP tool schemas, so the published MCP build does not need republishing.
- The end-to-end browser tests use the browser's built-in virtual authenticator, so no physical device is needed.
- Out of scope: web sign-up, multiple owners, passwordless-only accounts (removing the password), email-based recovery, passkey sync between devices (left to the platform), and any change to the API or web app beyond signing in through the identity host.
