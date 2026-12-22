# ADR 0057: YamlDotNet 18.1.2 Security Fix and the Release-Age Waiver

- **Status**: Accepted
- **Date**: 2026-12-22
- **Feature**: none (branch `fix/yamldotnet-18.1.2`)
- **Decided by**: Matt (the owner), 2026-12-22

## Context and Problem Statement

The repository rule is that an adopted release is at least 14 days old. `YamlDotNet` `18.1.2` was published on `2026-12-20`, so it clears the rule on `2027-01-03`. It fixes an advisory that affects the `18.1.0` pinned on `main`. GitHub reviewed the advisory on `2026-12-21T23:22:11Z`; from the nightly run of `2026-12-22`, `NU1903` was a build error (`NuGetAudit`, `TreatWarningsAsErrors` in `Directory.Build.props`) and every job that restores the solution failed.

## The Advisory

| Field | Value |
| --- | --- |
| Identifier | `GHSA-r5w3-c3gf-w53h` / `CVE-2026-142212` |
| Title | YamlDotNet: recursive node hashing can cause stack exhaustion |
| Severity | High, CVSS 3.1 score 7.5 (`AV:N/AC:L/PR:N/UI:N/S:U/C:N/I:N/A:H`), CWE-674 |
| Affected | NuGet `YamlDotNet`, every version below `18.1.2` |
| Fixed in | `18.1.2` |
| Scenario | A small YAML document with a self-aliasing anchored sequence as a mapping key makes `YamlStream.Load` overflow the stack, which ends the process and cannot be caught. |

Source: the GitHub advisory database (`gh api advisories/GHSA-r5w3-c3gf-w53h`).

Exposure here is low. `ComposeMongoImage` in the AppHost calls `YamlStream.Load`, but only on the repository's own `deploy/docker-compose.yml`, in the local dev loop and in unit tests. No published image contains the package.

## Decision

The owner waived the 14-day rule for `YamlDotNet` `18.1.2` (MIT, no dependencies on .NET 10). `Directory.Packages.props` pins it for its two direct users, `RoleRadar.AppHost` and `RoleRadar.Tests.Unit`. `Aspire.Hosting` `17.0.0` asks for `18.1.0` or later, so the pin also covers the transitive use.

`18.1.1` (published `2026-12-05`) is not an alternative: the advisory covers it too. The step from `18.1.0` takes in its parser fixes as well.

Why waiting until `2027-01-03` was worse: every restore on `main` and on every backend pull request would fail until then, whatever the exposure. Suppressing the audit warning is ruled out by [ADR-0053](./0053-aspire-13-6-5-security-fix-release-age-waiver.md#never-suppress).

The waiver covers `YamlDotNet` `18.1.2` only.

## Consequences

- **Good**: the solution restores with no audit warnings.
- **Neutral**: the pin is now ahead of the version `Aspire.Hosting` asks for, instead of equal to it as [ADR-0040](./0040-mongodb-9-and-one-image-source.md) described. It still has to move if a later Aspire release needs a newer one.
- **Neutral**: later releases wait 14 days again, unless another advisory forces the same decision.
