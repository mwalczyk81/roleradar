# Contract: `roleradar identity recover-owner`

For the case where every passkey and the authenticator are lost. Registered beside `create-owner` in `IdentityCommand`. Documented in `docs/cli-reference.md`.

```text
roleradar identity recover-owner
```

No options. There is no `--yes`, no `--confirm` and no password option: the confirmation, the new password if the owner wants one, and the new code are typed at an interactive terminal.

## Behaviour, in order

| Step | What happens | Database |
|------|--------------|----------|
| 1 | If standard input is not an interactive terminal (`ITerminal.IsInteractive` false): print `Recovery refused: this command needs an interactive terminal.` and exit `1`. | untouched |
| 2 | `MigrateAsync`, then find the owner. No owner: print `No owner account exists. Use identity create-owner.` and exit `1`. | migrations only |
| 3 | Print what will happen: the number of passkeys that will be removed, that the authenticator key will be replaced, and that all sessions and refresh tokens will end. Prompt `Type RECOVER-OWNER-ACCESS to continue:`. Anything else, an empty line or end of input: print `Recovery cancelled. Nothing was changed.` and exit `1`. | untouched |
| 4 | Prompt `New password (leave empty to keep the current one):`, read with nothing echoed. An empty line keeps the password and asks no more about it. Otherwise prompt `Confirm new password:`. End of input at either prompt: print `Recovery cancelled. Nothing was changed.` and exit `1`. Entries that differ: print `The new passwords do not match. Nothing was changed.` and exit `1`. Then check the password with the platform's password validators and the account area's rules (Identity's default composition rules and at least 8 characters); if any fail, print each reason and `Nothing was changed.` and exit `1`. | untouched |
| 5 | Generate a candidate key in memory. Print the Base32 secret and the `otpauth://` URI (in the form `create-owner` prints, with no QR code, and with the fixed account label `owner` instead of the username, because this command never prints the username), then prompt for the 6-digit code. Verify with the platform authenticator provider over a throwaway in-memory store that holds only the candidate. Wrong code, empty input or end of input: print `Invalid code. Nothing was changed.` and exit `1`. | untouched |
| 6 | **The transaction boundary.** One database transaction: store the new password hash (platform hasher) if a password was given; replace the authenticator key; delete every `AspNetUserPasskeys` row of the owner and their last-used tokens; delete the owner's `UsedAuthenticatorCodes` rows and record the confirming code as used; clear the "prompt offered" flag; update the security stamp; delete **all** of the owner's `PersistedGrants` (no session is current in the CLI); reset the access-failed count and any lockout. Commit. An exception anywhere rolls back everything. | one commit |
| 7 | Log the `OwnerAccessRecovered` event (5014, stderr). Print `Recovery complete.`, whether the password was changed, that all sessions end (access tokens already issued run out within about 10 minutes) and the web app signs in again, and that the owner can add a passkey from the account area. Exit `0`. | |

Nothing is written to the database before the code is verified, and no database lock is held while the owner types. Killing the process at any point before step 6 leaves the account exactly as it was. After step 6 the owner has an authenticator, so password plus code works immediately and the web needs no enrolment step.

## Output rules

- The new secret and URI are printed once, by design, as `create-owner` does; they are not logged and not written to any file.
- A typed password is never echoed, printed or logged.
- Nothing else secret is printed. The owner's username is not printed. No credential id is printed.
- Errors go to standard error; the secret block goes to standard output.

## Tests

| Test | Proves |
|------|--------|
| `OwnerRecoveryCommandTests` (Integration, lane `default`, a real command tree, a fake terminal, a temp SQLite file) | steps 1 to 7 for: non-interactive refusal, wrong confirmation, password mismatch, each password rule, empty entry keeping the password, a new password, wrong code, end of input at each prompt, and success |
| `OwnerRecoveryServiceTests` (Unit) | the rules without a terminal, and that a failure injected anywhere inside step 6 leaves every table as it was |
| `OwnerRecoveryHostContractTests` (Contract) | after the service runs on a seeded database: old code refused, new code signs in, passkey list empty, a refresh token from before refused, prompt shown once, one event; a new password signs in and the old one does not; the recovery password rules give the same answers as the host's validators |
