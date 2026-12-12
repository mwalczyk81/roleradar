# ADR 0056: .NET 10.0.16 Security Fix and the Release-Age Waiver

- **Status**: Accepted
- **Date**: 2026-12-12
- **Feature**: none (branch `fix/dotnet-10.0.16`)
- **Decided by**: Matt (the owner), 2026-12-10

## Context and Problem Statement

The repository rule is that an adopted release is at least 14 days old. .NET 10.0.16 was published on `2026-12-08`, so it clears the rule on `2026-12-22`. It fixes three denial of service advisories that affect packages and base images pinned on `main`. Once the advisories reached the nuget.org audit feed, `NU1902` and `NU1903` became build errors (`NuGetAudit`, `TreatWarningsAsErrors` in `Directory.Build.props`), and every job that restores the solution failed, starting with the nightly run of `2026-12-10`.

## The Advisories

| Identifier | Severity | Pinned package affected | Scenario |
| --- | --- | --- | --- |
| `GHSA-jhxf-6qff-p2jg` / `CVE-2026-128145` | High, 7.5 | `Microsoft.Bcl.Cryptography` `10.0.2` (transitive, through `Microsoft.IdentityModel.Tokens` `8.19.2`) | Crafted JSON or CBOR input consumes excessive CPU, without authentication |
| `GHSA-fq9x-gv3c-8fxr` / `CVE-2026-133289` | High, 7.5 | `Microsoft.Extensions.Identity.Core` `10.0.15` (transitive) | Costly Unicode normalization in ASP.NET Core Identity consumes excessive CPU, without authentication |
| `GHSA-47j5-f64q-w7xc` / `CVE-2026-136581` | Moderate, 6.5 | `Microsoft.AspNetCore.Identity.EntityFrameworkCore` and `Microsoft.Extensions.Identity.Core` `10.0.15` | Passkey attestation and assertion processing consumes excessive resources, for an authenticated attacker |

All three are fixed in `10.0.16`. Source: the GitHub advisory database (`gh api advisories/<id>`).

The advisories also name the shared runtime (`Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`, `10.0.0` to `10.0.15`). NuGet audit does not see the runtime inside a container base image.

## Decision

The owner waived the 14-day rule for the .NET `10.0.16` release. It is adopted in two places, because either one alone leaves the affected code in use:

1. **Packages.** Every `Microsoft.*` package in `Directory.Packages.props` that was on `10.0.15` moves to `10.0.16` (published `2026-12-08`, MIT). `Microsoft.Bcl.Cryptography` gets its own `10.0.16` line. Nothing references it directly; central transitive pinning raises the version that `Microsoft.IdentityModel.Tokens` brings in. Remove that line once IdentityModel asks for `10.0.16` or later.
2. **Container base images.** The three digests move from `10.0.15` to `10.0.16` images (built `2026-12-08`). `DOTNET_VERSION` in each image's configuration was read to confirm this.

| Image | Digest |
| --- | --- |
| `mcr.microsoft.com/dotnet/sdk:10.0-noble` | `sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd` |
| `mcr.microsoft.com/dotnet/runtime:10.0-noble-chiseled` | `sha256:d48976a2bf145ee021de64e30f7db1a5d5a066f696382b0d35bf79f57e3b8485` |
| `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled` | `sha256:2721816bf06e13da5a162a9e3ee759ae475697f75730e25cca647976034896e0` |

`Microsoft.Data.Sqlite` `10.0.16` also raises the transitive `SQLitePCLRaw` packages from `2.1.13` to `2.1.14` (`SQLitePCLRaw.core` was published `2026-10-13`, so it needs no waiver).

The waiver covers the .NET `10.0.16` release only. `System.CommandLine` stays on `2.0.15`: no advisory names it. The SDK floor in `global.json` stays on `10.0.402`, and `rollForward: latestPatch` accepts newer patches.

Why waiting until `2026-12-22` was worse: the release is the vendor's own fix, two of the three advisories need no authentication, and every restore on `main` would fail until then. Suppressing the audit warnings is ruled out by [ADR-0053](./0053-aspire-13-6-5-security-fix-release-age-waiver.md#never-suppress).

## Consequences

- **Good**: the solution restores with no audit warnings, and the published images run the patched runtime.
- **Neutral**: processes started outside a container (the CLI, the published MCP build, the Aspire loop) use the runtime installed on the machine. The developer machine needs .NET runtime `10.0.16` or later, which a package pin cannot enforce.
- **Neutral**: later .NET releases wait 14 days again, unless another advisory forces the same decision.
