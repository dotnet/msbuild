# MSBuild release process

This is a description of the steps required to release MSBuild. The complete operational checklist is in [release-checklist.md](./release-checklist.md).

MSBuild ships in both Visual Studio (monthly) and the .NET SDK (quarterly). Each monthly VS release gets its own `vs*` branch, final branding, and VS insertion. The checklist is organized into 6 timeline-gated phases (0–5) with explicit triggers and ordering.

## Maintained branches

Update this list when cutting or retiring a branch.

| Branch | Maintained for (source) | Support end / retirement trigger |
|---|---|---|
| `vs15.9` | [Visual Studio 2017](https://learn.microsoft.com/lifecycle/products/visual-studio-2017) | April 2027 |
| `vs16.11` | [Visual Studio 2019](https://learn.microsoft.com/visualstudio/releases/2019/servicing-vs2019) | April 2029 |
| `vs17.14` | [Visual Studio 2022](https://learn.microsoft.com/visualstudio/releases/2022/servicing-vs2022) | January 2032 |
| `vs18.0` | [SDK 10.0.1xx](https://learn.microsoft.com/dotnet/core/porting/versioning-sdk-msbuild-vs#supported-net-versions) | [November 14, 2028](https://dotnet.microsoft.com/platform/support/policy/dotnet-core) |
| `vs18.9` | [SDK 10.0.4xx](https://learn.microsoft.com/dotnet/core/porting/versioning-sdk-msbuild-vs#supported-net-versions) | [November 14, 2028](https://dotnet.microsoft.com/platform/support/policy/dotnet-core) |
| `vs18.11` | [LTSC 18.11](https://learn.microsoft.com/visualstudio/releases/2026/servicing-vs#long-term-servicing-channel-ltsc-support) | November 2028 |
| `vs18.12` | [SDK 11.0.1xx](https://github.com/dotnet/dotnet/blob/release/11.0.1xx/src/msbuild/eng/Versions.props) | [November 9, 2028 (planned GA lifecycle)](https://github.com/dotnet/core/blob/main/release-notes/11.0/README.md) |
| `vs18.13` | [Visual Studio 18.13](https://learn.microsoft.com/visualstudio/releases/2026/servicing-vs#stable-channel-support) | Next Stable promotion after 18.13, unless selected as an LTSC baseline |
| `vs18.14` | [Visual Studio 18.14](https://learn.microsoft.com/visualstudio/releases/2026/servicing-vs#stable-channel-support) | Next Stable promotion after 18.14, unless selected as an LTSC baseline |
| `main` | [Development](../eng/Versions.props) | No fixed end date |

Check Stable promotions and the published [LTSC baseline](https://learn.microsoft.com/visualstudio/releases/2026/servicing-vs) at each audit; confirm planned SDK deadlines at GA.

## Servicing version bumps

On a `vs*` release branch, decide whether a PR must increment the patch component of `VersionPrefix` in [`eng/Versions.props`](../eng/Versions.props) (`X.Y.Z` → `X.Y.(Z+1)`) by what it changes:

| PR changes | `vs18.10` and newer | Older than `vs18.10` |
|---|---|---|
| **Product** — anything that changes what ships: `src/` product code, shipped `.props`/`.targets`, or package dependency versions (for example, runtime CVE bumps) | **Bump** | **Bump** |
| **Infra only** — Arcade/dependency updates that change only build tooling, `global.json`, pipeline YAML, tests, or documentation | No bump | **Bump** |

- Include the bump in the same PR as the change.
- Backports created by `/backport to vsX.Y` don't include the bump; add it to the generated PR before merging.
- `main` never takes a patch bump; it only moves to the next `X.Y.0` in release Phase 3.

## How MSBuild releases flow into VS

MSBuild is a **component** inserted into Visual Studio. VS ships monthly; MSBuild must branch and prepare its bits **before** VS is ready to take them.

* BRANCH_SNAP_DATE — Phases 1–3"
  - Create vs* branch from main
  - Bump main to NEXT version
  - DARC channel & subscription setup
* Insertion → VS main
  - vs* builds auto-insert into VS main
* Before INSIDERS_SNAP_DATE — Phase 4
  - Verify the frozen OptProf pin and retention
  - Release branch bits land in VS main
* VS snaps
  - VS snaps main → rel/insiders
  - VS promotes rel/insiders → rel/stable
* VS_SHIP_DATE — Phase 5
  - Publish packages to nuget.org
  - Tag release, update docs

The [VS insertion pipeline](https://devdiv.visualstudio.com/DevDiv/_build?definitionId=24295) controls the routing:
- MSBuild `main` → VS `main` (daily canary builds)
- MSBuild `vs*` release branch → VS `main` (replaces `main` → `main` after branch snap)

VS handles the progression from `main` → `rel/insiders` → `rel/stable` on its own schedule. MSBuild's responsibility is to have final-branded bits in VS `main` before `INSIDERS_SNAP_DATE`.

In [`azure-pipelines/vs-insertion.yml`](../azure-pipelines/vs-insertion.yml), the `TargetBranch` parameter sets `InsertTargetBranch`. The default `auto` currently resolves to VS `main`; verify the branch-local pipeline when servicing an older release. For a one-off servicing insertion, select `rel/insiders` or `rel/stable` explicitly and select the intended official MSBuild resource build. Changes to automatic routing or OptProf routing require a separate reviewed pipeline change.

## OptProf inputs

Official `main` builds use the current centrally collected VS `main` profile and record the drop they consumed in the `VSSetup/Metadata.json` artifact. Before cutting a release branch, pin `OptProfBaselineDrop` to a central VS profile (`OptimizationInputs/DevDiv/VS/...`) consumed by a successful official `main` build; an MSBuild-owned `OptimizationData/...` drop is not required.

Central VS drops default to ~90 days expiration after creation. Official `vs*` builds check the pinned `OptimizationInputs/DevDiv/VS/...` drop before building and automatically extend its retention to `OptProfDropRetentionDays` (default `1095` days / 3 years in `.vsts-dotnet.yml`) whenever remaining lifetime drops below the rolling renewal threshold (default `730` days), without shortening longer expirations or changing `NoExpiration` drops. This covers VS Stable, VS LTSC (2 years), and .NET SDK LTS (3 years), and rolls forward across subsequent servicing builds on longer-lived LTSC branches (which can also raise `OptProfDropRetentionDays` on that branch). Residual edge case: an LTSC branch that goes completely unbuilt for longer than its configured `OptProfDropRetentionDays` — or never runs an official `vs*` build before the initial ~90-day expiry — can still lose its drop unless a build runs or retention is extended beforehand. Release branches keep that fixed baseline during servicing. `OptProfDropName` can override either default (queue-time overrides skip automatic retention extension). See [release checklist step 1.0a](./release-checklist.md).

## Public API

MSBuild uses package API compatibility validation against `PackageValidationBaselineVersion` in [`eng/Versions.props`](../eng/Versions.props). Reviewed exceptions are recorded in the projects' `CompatibilitySuppressions.xml` files.

The repository no longer contains `PublicAPI.Unshipped.txt` / `PublicAPI.Shipped.txt` files or a promotion step for them. If the build reports API-compat failures, follow step 3.5 of the [release checklist](./release-checklist.md#phase-3-bump-main--update-pipelines) to regenerate and review suppressions. Do not suppress a new compatibility regression merely to make the build pass.

## Major version extra update steps

Update major version of VS in

- [BuildEnvironmentHelper.cs](../src/Shared/BuildEnvironmentHelper.cs)
- [Constants.cs](../src/Shared/Constants.cs)
- [TelemetryConstants.cs](../src/Framework/Telemetry/TelemetryConstants.cs)
