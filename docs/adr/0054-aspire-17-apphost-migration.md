# ADR 0054: Aspire 17 AppHost Migration

- **Status**: Accepted
- **Date**: 2026-12-07
- **Feature**: `015-observability` follow-up (the local dev loop of [ADR-0049](./0049-local-observability-apphost-and-dashboard.md))
- **Supersedes**: the `13.6.5` pins of [ADR-0053](./0053-aspire-13-6-5-security-fix-release-age-waiver.md) (its advisory record stays)

## Context and Problem Statement

Dependabot opened four separate pull requests that move Aspire from `13.6.5` to `17.0.0`: the `Aspire.AppHost.Sdk` pin in `global.json` and the three `Aspire.Hosting.*` packages. None of them can pass alone, because the SDK and the packages must share one version. Taken together, Aspire 17 changes four things the AppHost depended on:

1. `Aspire.AppHost.Sdk` is obsolete. Building with it raises `ASPIRE012`, which says to use `Microsoft.NET.Sdk`, reference `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet`, and start C# projects with `AddDotnetProject` instead of a `ProjectReference`.
2. `AddProject<TProject>` is obsolete (`CS0618`). The replacement is `AddDotnetProject(name, path)`.
3. A C# AppHost now requires the Aspire CLI bundle. `AspireUseCliBundle=false` is an error (`ASPIRE013`) that cannot be suppressed. When the Dashboard and the orchestrator (DCP) paths are not already known, the build resolves them by running `aspire setup` or by downloading the CLI with `dnx`. That download is unpinned and not in any lock file, and the loop would no longer be a plain `dotnet run` with nothing else to install.
4. `dotnet run` on an AppHost is hooked to hand the project to the Aspire CLI (`aspire run`). When `aspire` is not on `PATH`, the hook fetches `Aspire.Cli` from NuGet with `dnx --yes`, without asking. The CLI then runs the Dashboard and DCP from its own bundle, not from the AppHost's packages, runs a "Trusting certificates" step, and writes `aspire.config.json` into the project folder. A trial run on 2026-12-07 showed all three. The trust step was a no-op there because the developer certificate was already trusted; on a machine without one it would try to trust it, which ADR 0049 rules out for this loop.

## Decision

Take the vendor migration in full, in one pull request, and keep the Dashboard and DCP on pinned NuGet packages.

- `src/RoleRadar.AppHost` is a `Microsoft.NET.Sdk` project. `global.json` no longer pins an MSBuild SDK.
- It references `Aspire.Hosting.AppHost`, `Aspire.Hosting.Dotnet`, `Aspire.Hosting.JavaScript` and `Aspire.Hosting.MongoDB`, all at `17.0.0`.
- Identity and the API start with `AddDotnetProject(name, "../RoleRadar.<Host>/RoleRadar.<Host>.csproj")`. The AppHost has no `ProjectReference`; `Aspire.Hosting.Dotnet` builds the projects when it starts them.
- It references `Aspire.Dashboard.Sdk.<rid>` and `Aspire.Hosting.Orchestration.<rid>` at `17.0.0` for the restoring machine. Those packages set `AspireDashboardPath` and `DcpDir`, so the CLI-bundle lookup (whose MSBuild target runs only when one of them is empty) never runs. The old SDK added the same two packages implicitly; they are now explicit, pinned in `Directory.Packages.props` for every platform that has an AppHost lock file (`linux-arm64`, `linux-x64`, `osx-arm64`, `win-x64`).
- The project sets `ASPIRE_SUPPRESS_CLI_RUN_HOOK=true`, the opt-out the `Aspire.Hosting.AppHost` targets read, so `dotnet run` starts `RoleRadar.AppHost.exe` directly. No CLI is fetched, no trust step runs, and nothing is written into the project folder.
- `ASPIRE010` is no longer suppressed: Aspire 17 raises it only for non-C# AppHosts.

## Release Age

All adopted packages were published on `2026-11-18` (19 days before this decision), so the 14-day rule holds without a waiver:

| Package | Version | Published |
| --- | --- | --- |
| `Aspire.Hosting.AppHost`, `Aspire.Hosting` (transitive) | `17.0.0` | `2026-11-18T03:39:55Z` |
| `Aspire.Hosting.Dotnet` | `17.0.0` | `2026-11-18T03:41:31Z` |
| `Aspire.Hosting.JavaScript` | `17.0.0` | `2026-11-18T03:41:40Z` |
| `Aspire.Hosting.MongoDB` | `17.0.0` | `2026-11-18T03:41:48Z` |
| `Aspire.Dashboard.Sdk.<rid>` | `17.0.0` | `2026-11-18T03:39:40Z` |
| `Aspire.Hosting.Orchestration.<rid>` | `17.0.0` | `2026-11-18T03:42:04Z` |

`17.0.1` (published `2026-12-03`) is not adopted until it is 14 days old. `17.0.0` is above `13.6.5`, the fix for `GHSA-f7vh-h5g3-7jrh` recorded in ADR 0053.

## Considered Options

| Option | Outcome |
| --- | --- |
| **Full migration with pinned Dashboard and DCP packages** | **Selected.** Follows the vendor's migration, keeps every binary in a lock file, and keeps `dotnet run` as the only step. |
| Stay on `Aspire.AppHost.Sdk`, suppress `ASPIRE012` and `CS0618` | Rejected. It defers the same migration, and in 17 the old SDK also defaults to the CLI bundle, so the pinned packages would still need opting back in. |
| Take the CLI bundle and the `dotnet run` hook (`aspire setup` or `dnx`) | Rejected. The CLI and its Dashboard and DCP are not in any lock file, which breaks Principle VIII, and the CLI adds a certificate-trust step the loop must not have. |
| Close the Dependabot pull requests and stay on `13.6.5` | Rejected. It leaves the dev loop on a line the vendor no longer ships fixes for. |

## Consequences

- **Good**: No suppressed diagnostics. The Dashboard and DCP binaries are pinned per platform, as before.
- **Neutral**: Dependabot sees eight more `Aspire.*` package entries. They must move together with the four hosting packages; `AppHostComposeParityArchitectureTests` fails if any of them differs from the pinned version.
- **Bad**: The loop now depends on two vendor switches: the standalone `Aspire.Dashboard.Sdk.<rid>` and `Aspire.Hosting.Orchestration.<rid>` packages, and the `ASPIRE_SUPPRESS_CLI_RUN_HOOK` opt-out. If a later Aspire release drops either, revisit this decision before upgrading.

## Verification

- `dotnet build src/RoleRadar.AppHost -warnaserror`: 0 warnings, 0 errors, and no `RunAspireCliCommand` (no CLI setup or download).
- A locked restore of the AppHost for each of the four platforms.
- `dotnet msbuild -t:ComputeRunArguments` resolves `RunCommand` to `RoleRadar.AppHost.exe` with empty `RunArguments`.
- A run of the AppHost with the hook suppressed: `dcp.exe` and `Aspire.Dashboard.exe` started from the pinned `aspire.hosting.orchestration.win-x64` and `aspire.dashboard.sdk.win-x64` 17.0.0 packages; Identity, the API and the web app all returned 200 on their health endpoints; no `aspire.config.json` was written; no certificate store changed.
- `RoleRadar.Tests.Architecture`: the AppHost pin, project-reference and SDK tests are rewritten for this decision, and assert the run-hook opt-out.
