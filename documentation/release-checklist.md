# MSBuild Release Checklist {{THIS_RELEASE_VERSION}}

<!-- TEMPLATE: Copy this entire file into a new GitHub issue to track a release.
     Replace ALL {{PLACEHOLDERS}} before starting work.
     See release.md for background on how MSBuild releases flow into VS. -->

## Release Output

Artifacts produced over the course of the release. Record each URL here as the corresponding phase completes so this issue serves as the single index back into every PR / build / tag that defines `{{THIS_RELEASE_EXACT_VERSION}}`.

| Artifact | URL |
|---|---|
| Phase 1.2d — maestro-configuration PR (channels for `{{THIS_RELEASE_VERSION}}` / `{{NEXT_VERSION}}`) | {{URL_OF_PHASE1_DARC_PR}} |
| Phase 2.3j — maestro-configuration PR (`main`-targeting subs + VMR backflow retargeted, retired-branch cleanup) | {{URL_OF_PHASE2_DARC_PR}} |
| Phase 3.6 — `main` next-version main-bump PR | {{URL_OF_NEXT_VERSION_MAIN_BUMP_PR}} |
| Phase 4.4 — VS insertion PR | {{URL_OF_VS_INSERTION}} |
| Phase 5.1b — official build that produced `{{THIS_RELEASE_EXACT_VERSION}}` | {{URL_OF_SHIPPED_OFFICIAL_BUILD}} |
| Phase 5.1d — `msbuild-nuget-release` publish run | {{URL_OF_NUGET_PUBLISH_RUN}} |
| Phase 4.7 — Change Waves Learn page sync PR (visualstudio-docs-pr) | {{URL_OF_CHANGE_WAVES_DOCS_PR}} |
| Phase 5.3 — GitHub release tag | https://github.com/dotnet/msbuild/releases/tag/v{{THIS_RELEASE_EXACT_VERSION}} |

---

## Inputs

Fill in these values before starting. Version increments are irregular — they must be specified explicitly.

| Placeholder | Description | Value |
|---|---|---|
| `{{PREVIOUS_RELEASE_VERSION}}` | Version being replaced as latest | |
| `{{PREVIOUS_RELEASE_EXACT_VERSION}}` | The `VersionPrefix` the **previous** release actually shipped as — used by Phase 5.3a to look up its tag. Read it from the previous release's tracking issue, or from `git tag --list 'v{{PREVIOUS_RELEASE_VERSION}}.*'`. | |
| `{{THIS_RELEASE_VERSION}}` | Version being released now | |
| `{{THIS_RELEASE_EXACT_VERSION}}` | The `VersionPrefix` that **actually shipped** to customers — determined in Phase 5.1a, **not** assumed. It is usually `{{THIS_RELEASE_VERSION}}.0`, but servicing insertions routinely ship a higher patch. **Not known when first instantiating this checklist — leave blank until Phase 5.1a confirms it.** | |
| `{{NEXT_VERSION}}` | Version that main will be bumped to | |
| `{{BRANCH_SNAP_DATE}}` | Date we create `vs{{THIS_RELEASE_VERSION}}` from `main`. | |
| `{{INSIDERS_SNAP_DATE}}` | Date VS snaps `main` → `rel/insiders`. Final-branded MSBuild must be in VS `main` **before** this date. From [VS-Dates wiki](https://dev.azure.com/devdiv/DevDiv/_wiki/wikis/DevDiv.wiki/49807/VS-Dates) | |
| `{{STABLE_SNAP_DATE}}` | Date VS snaps `rel/insiders` → `rel/stable`. From [VS-Dates wiki](https://dev.azure.com/devdiv/DevDiv/_wiki/wikis/DevDiv.wiki/49807/VS-Dates) | |
| `{{VS_SHIP_DATE}}` | Date VS ships publicly (GA). Post-GA tasks (nuget.org, docs) happen after this. | |
| `{{PACKAGE_VALIDATION_BASELINE_VERSION}}` | Latest `{{THIS_RELEASE_VERSION}}.0-<label>.<shortDate>.<rev>` MSBuild build reachable from `vs{{THIS_RELEASE_VERSION}}` (`<label>` is `PreReleaseVersionLabel` from `eng/Versions.props`, currently `1` — e.g. `18.11.0-1.26426.2`). Used as the ApiCompat baseline for the bumped `main`. **How to determine it:** see the [release skill](https://github.com/dotnet/msbuild/blob/main/.github/skills/release/SKILL.md#how-to-determine-package_validation_baseline_version). | |

**Derived values** (do not edit — computed from inputs):
- Release branch: `vs{{THIS_RELEASE_VERSION}}`
- DARC channel: `VS {{THIS_RELEASE_VERSION}}`
- Next DARC channel: `VS {{NEXT_VERSION}}`
- VS insertion target: VS `main` (VS snaps main → insiders → stable on its own schedule)

## Phase 0: Instantiate Release

> **Trigger**: User decides to start a release. Do this first.

- [ ] Validate inputs:
  - [ ] Confirm `eng/Versions.props` on `main` has `VersionPrefix` = `{{THIS_RELEASE_VERSION}}.0` — if not, the inputs are wrong
  - [ ] Confirm branch `vs{{THIS_RELEASE_VERSION}}` does **not** already exist — if it does, this release was already started
  - [ ] Confirm DARC channel `VS {{THIS_RELEASE_VERSION}}` exists: \
  `darc get-channels`\
  If missing, it should have been created during the previous release (Phase 1.2b "create next channel" step). Create it now: `darc add-channel --name "VS {{THIS_RELEASE_VERSION}}"`
- [ ] Create this tracking issue in dotnet/msbuild with all `{{PLACEHOLDERS}}` replaced
- [ ] As phases complete, record artifact URLs in the **Release Output** table at the top of this checklist.

### DARC configuration PR verification

Review the PR diff before merging. Before dependent release steps, confirm [ingestion](https://dev.azure.com/dnceng/internal/_build?definitionId=1567) succeeded for the merge commit and verify the live configuration with `darc get-default-channels` / `darc get-subscriptions`.

---

## Phase 1: Branch & Prepare

> **Trigger**: `{{BRANCH_SNAP_DATE}}` reached.

Steps are **sequential** — complete in order.

- [ ] **1.0** **Pre-snap team and release-input check.** Before snapping the branch, ping the MSBuild team to confirm there is nothing they still need to merge into `main` that should ship in `{{THIS_RELEASE_VERSION}}`. Anything that lands in `main` after Phase 1.1 will go into `{{NEXT_VERSION}}` instead.
  - [ ] **1.0a** **Select and pin the release OptProf input.** The new branch inherits the literal `OptProfBaselineDrop` from `main`'s `.vsts-dotnet.yml` and keeps it through servicing. Pin a central VS profile (`OptimizationInputs/DevDiv/VS/<VS commit>/<VS build id>/<guid>/1`) that a successful official MSBuild `main` build consumed, preferably the build of the planned branch-point commit. The consumed drop is recorded as `OptimizationData` in that build's `VSSetup/Metadata.json` artifact; run `./scripts/Get-LatestOptProfDrop.ps1 [-SourceVersion <sha>] [-OptimizationDataModule <path>]` in the same PowerShell session after `Connect-AzAccount`. An MSBuild-owned `OptimizationData/...` drop is not required. \
  If the selected drop differs from `main`'s value, merge a `main` PR updating `OptProfBaselineDrop` before Phase 1.1 and branch from a commit that contains it. Record the drop, the official build that consumed it, and its finalization, deletion, and expiration status (`Get-OptimizationDataStore` from the `MicroBuild.Plugins.OptProf` package, or the script's `-OptimizationDataModule` option): {{OPTPROF_BASELINE_DROP_AND_EVIDENCE}}
  - [ ] **1.0b** Central VS drops default to ~90 days expiration after creation; a pin alone does not extend expiry. Official `vs*` builds automatically inspect the pinned `OptimizationInputs/DevDiv/VS/...` drop before building and extend it to `OptProfDropRetentionDays` (default `1095` days / 3 years in `.vsts-dotnet.yml`) whenever remaining lifetime drops below the rolling renewal threshold (default `730` days), without shortening longer expirations or modifying `NoExpiration` drops. Confirm the drop is finalized, non-deleted, and has enough remaining life for the first official `vs*` build to run and extend it. For longer-lived LTSC branches (e.g., 6–10 years), subsequent servicing builds roll retention forward automatically, or the branch can raise `OptProfDropRetentionDays` in `.vsts-dotnet.yml`; note that a branch that goes completely unbuilt for longer than its configured `OptProfDropRetentionDays` can still have its drop expire unless built or extended beforehand. If compatibility or retention cannot be verified, pause before Phase 1.1 and obtain a recorded release-owner decision.
- [ ] **1.1** Create branch `vs{{THIS_RELEASE_VERSION}}` from HEAD of `main` (**requires repo admin rights** — `git push` to `refs/heads/vs*` is restricted; if you don't have permission, ask a repo admin with `vs*` push rights to do it): \
`git push upstream HEAD:refs/heads/vs{{THIS_RELEASE_VERSION}}`
  - _If branched too early_ (main has commits that shouldn't be in the release): fast-forward the branch to the correct commit (the one currently inserted into VS main): \
  `git push upstream <correct_sha>:refs/heads/vs{{THIS_RELEASE_VERSION}}`
- [ ] **1.2** DARC configuration — batch all channel/mapping changes into **one PR** on the [maestro-configuration](https://dev.azure.com/dnceng/internal/_git/maestro-configuration) repo. \
Use `--configuration-branch msbuild-{{THIS_RELEASE_VERSION}}` on every command and `--no-pr` on all but the last:
  - Check existing channels and mappings first. The previous release normally pre-created `VS {{THIS_RELEASE_VERSION}}` and its `vs{{THIS_RELEASE_VERSION}}` mapping in step 1.2c. Skip satisfied writes; a batch may contain only the new next-release mapping.
  - [ ] **1.2a** Ensure branch-to-channel association exists: \
  First check: `darc get-default-channels --channel "VS {{THIS_RELEASE_VERSION}}" --branch vs{{THIS_RELEASE_VERSION}} --source-repo https://github.com/dotnet/msbuild` \
  If `No matching channels were found.`: \
  `darc add-default-channel --channel "VS {{THIS_RELEASE_VERSION}}" --branch vs{{THIS_RELEASE_VERSION}} --repo https://github.com/dotnet/msbuild --configuration-branch msbuild-{{THIS_RELEASE_VERSION}} --no-pr`
  - [ ] **1.2b** Create DARC channel for **next** release: \
  `darc add-channel --name "VS {{NEXT_VERSION}}" --configuration-branch msbuild-{{THIS_RELEASE_VERSION}} --no-pr` \
  _(If channel already exists, this is a no-op.)_
  - [ ] **1.2c** Pre-create default channel mapping for the **next** release branch (**last command — omit `--no-pr` to create the PR**). The `vs{{NEXT_VERSION}}` branch does not exist yet, so pass `-q` (non-interactive) to skip the "branch doesn't exist" prompt — otherwise the command blocks/aborts: \
  `darc add-default-channel --channel "VS {{NEXT_VERSION}}" --branch vs{{NEXT_VERSION}} --repo https://github.com/dotnet/msbuild --configuration-branch msbuild-{{THIS_RELEASE_VERSION}} -q`
  - [ ] **1.2d** Get the maestro-configuration PR reviewed, merged, and ingested, then verify the live mappings using [DARC configuration PR verification](#darc-configuration-pr-verification): {{URL_OF_PHASE1_DARC_PR}}
- [ ] **1.3** **Audit _every_ live `vs*` branch for retirement.** Record the list here — Phase 2.3e uses it to clean up their DARC subscriptions. \
  Keep required servicing flows active and remove unused automation to reduce branch maintenance. \
  - [ ] **1.3a** Start with the [maintained-branch list](./release.md#maintained-branches), then reconcile default channels, both subscription directions, and the repo's real branches: \
  `darc get-default-channels --source-repo https://github.com/dotnet/msbuild` \
  `darc get-subscriptions --target-repo https://github.com/dotnet/msbuild` \
  `darc get-subscriptions --source-repo https://github.com/dotnet/msbuild` \
  `git fetch upstream && git branch -r --list 'upstream/vs*'`

  How to decide branch retirement:
    - **The combined rule:** a branch paired with both an SDK band and a VS version is retired **only when both lifecycles agree it is out of support**. If either is still supported, keep servicing available for that lifecycle.
    - **SDK lifecycle.** The band ↔ VS version ↔ EOL mapping is the [supported .NET versions table](https://learn.microsoft.com/dotnet/core/porting/versioning-sdk-msbuild-vs#supported-net-versions). It states which VS version each SDK band pairs with and when that band's support ends. \
    Use the published lifecycle for support decisions and Maestro channels for dependency routing.
    - **VS lifecycle — a separate source; the SDK table does not answer it.** Use [VS Product Lifecycle and Servicing](https://learn.microsoft.com/visualstudio/releases/2026/servicing-vs). \
    **VS 2026 and later: one month of support after Stable release.** Non-LTSC releases are serviced through Insiders and Stable; promoting a new release to Stable ends VS support for the previous release. LTSC baselines are supported for two years from their LTSC release; identify them from the published LTSC table.

    **At branch snap, before Stable promotion:** the current release plus two preceding releases is a useful audit window, so `vs{{THIS_RELEASE_VERSION}} - 3` is worth checking. Use actual Stable promotions and SDK/VS deadlines for retirement decisions.

    - Check the SDK deadline independently of the VS LTSC deadline.
    - **VS-only branches** (not paired with any active SDK band) are retired purely on the VS lifecycle.

  - [ ] **1.3b** For **each** `vs*` default channel, record whether to keep or retire its automation. Check these mechanical cleanup signals without inferring support status from them:
    - **No MSBuild outbound subscription** — no downstream consumes MSBuild builds from that branch's `VS X.Y` channel.
    - **Default channel for a branch that does not exist** in `dotnet/msbuild` — a pure orphan; delete the mapping.
  - [ ] **1.3c** Record the verdict for every branch in the table below, including the ones you keep and why. Update the [maintained-branch list](./release.md#maintained-branches) for new or retired branches, including each branch's SDK/VS source and support end date. Record explicit automation-retirement decisions for subsequent audits.

  | Branch | Paired SDK band | Band EOL | VS supported? | Verdict |
  |---|---|---|---|---|
  | | | | | |

---

## Phase 2: DARC Subscription Updates

> **Trigger**: `vs{{THIS_RELEASE_VERSION}}` branch exists (Phase 1 complete). \
> **Why this runs before bumping `main`:** route the first next-version build to `VS {{NEXT_VERSION}}` so `main` consumers, including the VMR, receive the new version immediately.

First, **gather information** (read-only queries — no PR needed):

- [ ] **2.1** Identify the **forward-flow** subscriptions to retarget: \
`darc get-subscriptions --exact --source-repo https://github.com/dotnet/msbuild --channel "VS {{THIS_RELEASE_VERSION}}"` \
This lists every `msbuild → downstream` subscription currently on the outgoing channel. **Retarget ONLY the subscriptions whose _target branch_ is `main`** — normally `dotnet/dotnet @ main` (the VMR/SDK main) and `dotnet/fsharp @ main` (fsharp tracks the channel msbuild `main` publishes to). Record their IDs. \
Keep VMR servicing/release targets (`dotnet/dotnet @ release/*`), including `.NET-next` preview bands (`release/*-preview*`), on `VS {{THIS_RELEASE_VERSION}}`. The release branch publishes to that channel to serve those SDK bands.
- [ ] **2.2** Verify release branch channel association: \
`darc get-default-channels --source-repo https://github.com/dotnet/msbuild --branch vs{{THIS_RELEASE_VERSION}}` \
Note whether the association exists (needed for step 2.3d).
- [ ] **2.2b** **(VMR backflow — do this only if `vs{{THIS_RELEASE_VERSION}}` is paired with an SDK band that `main` was feeding; skip entirely for a VS-only release with no SDK band.)** Identify the backflow subscriptions (VMR → msbuild, source-enabled) and the band channels: \
`darc get-subscriptions --target-repo https://github.com/dotnet/msbuild --target-branch main --source-repo https://github.com/dotnet/dotnet` → record the source-enabled `→ main` backflow **ID** (for 2.3f). \
`darc get-default-channels --source-repo https://github.com/dotnet/dotnet --branch main` → the **next** SDK band channel `main` now publishes to, e.g. `.NET <NEXT_BAND> SDK`. Compare to the current `→ main` backflow channel — if unchanged, 2.3f is a no-op (for 2.3f). \
`darc get-default-channels --source-repo https://github.com/dotnet/dotnet --branch release/<outgoing-band>` → the **outgoing** band channel that `vs{{THIS_RELEASE_VERSION}}` now owns, e.g. `.NET <OUTGOING_BAND> SDK` (for 2.3g).

Then, **batch all write operations into one PR** on the [maestro-configuration](https://dev.azure.com/dnceng/internal/_git/maestro-configuration) repo. \
Use `--configuration-branch msbuild-{{THIS_RELEASE_VERSION}}-main-bump` (distinct from the Phase 1 channel branch) and `--no-pr` on all but the last command. \
_Tip: `darc add-default-channel` / `add-subscription` prompt interactively when the target branch does not exist yet; pass `-q` (non-interactive) to skip that prompt._

- [ ] **2.3** DARC channel/subscription updates:
  - [ ] **2.3a** Remove main → old channel mapping: \
  `darc delete-default-channel --repo https://github.com/dotnet/msbuild --branch main --channel "VS {{THIS_RELEASE_VERSION}}" --configuration-branch msbuild-{{THIS_RELEASE_VERSION}}-main-bump --no-pr`
  - [ ] **2.3b** Associate main with next channel: \
  `darc add-default-channel --channel "VS {{NEXT_VERSION}}" --branch main --repo https://github.com/dotnet/msbuild --configuration-branch msbuild-{{THIS_RELEASE_VERSION}}-main-bump --no-pr`
  - [ ] **2.3c** Retarget **each** `main`-targeting forward subscription from 2.1 to the next channel — run once per ID (typically `dotnet/dotnet @ main` and `dotnet/fsharp @ main`): \
  `darc update-subscription --id <main_targeting_sub_id> --channel "VS {{NEXT_VERSION}}" --configuration-branch msbuild-{{THIS_RELEASE_VERSION}}-main-bump --no-pr`
  - [ ] **2.3d** If release branch association was missing in 2.2, add it: \
  `darc add-default-channel --channel "VS {{THIS_RELEASE_VERSION}}" --branch vs{{THIS_RELEASE_VERSION}} --repo https://github.com/dotnet/msbuild --configuration-branch msbuild-{{THIS_RELEASE_VERSION}}-main-bump --no-pr`
  - [ ] **2.3e** **Retire dependency automation for the branches recorded in step 1.3.** Remove inbound subscriptions, unused MSBuild outbound subscriptions, and default-channel associations.
  List inbound subscriptions: `darc get-subscriptions --exact --target-repo https://github.com/dotnet/msbuild --target-branch <retired_branch>` \
  List MSBuild outbound subscriptions: `darc get-subscriptions --exact --source-repo https://github.com/dotnet/msbuild --channel "VS <retired_version>"` \
  Before deleting outbound subscriptions, verify that no other MSBuild branch retaining routine automation publishes to the same channel. Preserve any outbound flow still needed by that branch. \
  Repeat the subscription queries with `--disabled` to include disabled entries in the audit. \
  Delete each subscription: `darc delete-subscriptions --id <subscription_id> -q --configuration-branch msbuild-{{THIS_RELEASE_VERSION}}-main-bump --no-pr` \
  List default-channel associations: `darc get-default-channels --source-repo https://github.com/dotnet/msbuild --branch <retired_branch>` \
  Delete each association matching the exact repository and branch: `darc delete-default-channel --id <association_id> --configuration-branch msbuild-{{THIS_RELEASE_VERSION}}-main-bump --no-pr` \
  Preserve shared channel definitions and subscriptions from other producers. After step 2.3j confirms ingestion, repeat the queries and verify that the branches' inbound subscriptions and default-channel associations, and the outbound subscriptions selected for retirement, are absent. \
  _(Note the plural verb: `delete-subscription` does not exist. `-q` skips the confirmation prompt, which would otherwise hang in a non-interactive session.)_
  - [ ] **2.3f** **(VMR backflow — skip for a VS-only release, or if 2.2b found the channel unchanged.)** Repoint the `→ main` backflow (ID from 2.2b) to the **next** SDK band channel so the bumped `main` pulls next-version VMR dependencies: \
  `darc update-subscription --id <main_backflow_id> --channel ".NET <NEXT_BAND> SDK" --configuration-branch msbuild-{{THIS_RELEASE_VERSION}}-main-bump --no-pr`
  - [ ] **2.3g** **(VMR backflow — skip for a VS-only release.)** Add a backflow from the **outgoing** SDK band into the new release branch so that band keeps flowing into `vs{{THIS_RELEASE_VERSION}}` (mirrors the previous release branch's backflow: source-enabled, source dir `msbuild`, everyDay, Standard merge, excluded assets `*`; the branch is brand-new so pass `-q`): \
  `darc add-subscription --channel ".NET <OUTGOING_BAND> SDK" --source-repo https://github.com/dotnet/dotnet --target-repo https://github.com/dotnet/msbuild --target-branch vs{{THIS_RELEASE_VERSION}} --update-frequency everyDay --source-enabled --source-directory msbuild --excluded-assets '*' --standard-automerge --configuration-branch msbuild-{{THIS_RELEASE_VERSION}}-main-bump --no-pr -q`
  - [ ] **2.3h** **Arcade fix-up (run 2.4 first if you haven't).** _If the Arcade subscription from 2.4 below is missing or pointed at the wrong channel, include the fix-up here with `--no-pr` before creating the PR._
  - [ ] **2.3i** **Create the PR** — omit `--no-pr` on the *last* write command of the batch so it both applies its change and opens the PR. (Do **not** re-run an already-applied command without `--no-pr`; that would duplicate the change.)
  - [ ] **2.3j** Get the maestro-configuration PR reviewed, merged, and ingested, then verify the live subscription map using [DARC configuration PR verification](#darc-configuration-pr-verification): {{URL_OF_PHASE2_DARC_PR}}

Verifications (**parallel** — read-only, no ordering dependency):

- [ ] **2.4** Verify the Arcade subscription for `vs{{THIS_RELEASE_VERSION}}`: \
`darc get-subscriptions --exact --target-repo https://github.com/dotnet/msbuild --source-repo https://github.com/dotnet/arcade`
  - **Every release branch retaining routine dependency automation must have an Arcade subscription** from the matching `.NET <X> Eng` channel (the channel is determined by the .NET band the branch is paired with — e.g. a branch paired with .NET 10 subscribes to `.NET 10 Eng`). Do not recreate subscriptions explicitly retired in step 1.3c.
> _Roslyn subscription verification intentionally omitted from the per-release checklist: there is always exactly one Roslyn subscription, targeting `main` only and its channel does not rotate with SDK bands._
>
> **NuGet subscription:** when the next-to-ship SDK band rotates (e.g. `4xx` → `5xx`), the NuGet → `msbuild/main` subscription must be re-pointed to the new band's channel.

---

## Phase 3: Bump Main & Update Pipelines

> **Trigger**: Phase 2 DARC updates merged **and successfully ingested**, with the live map verified (`main`'s default channel is now `VS {{NEXT_VERSION}}`).

Create **one PR in `main`** containing all of the following changes:

- [ ] **3.1** `eng/Versions.props`: Update `VersionPrefix` to `{{NEXT_VERSION}}.0`
- [ ] **3.2** Create a new change wave matching `{{NEXT_VERSION}}`: add its static readonly `Version` field and include it in `AllWaves` in `src/Framework/ChangeWaves.cs`, and add an empty version section under **Current Rotation of Change Waves** in `documentation/wiki/ChangeWaves.md`
- [ ] **3.3** `eng/Versions.props`: Update `PackageValidationBaselineVersion` to `{{PACKAGE_VALIDATION_BASELINE_VERSION}}`. \
Resolve it deterministically with `pwsh ./scripts/Get-PackageValidationBaseline.ps1 -ThisReleaseVersion {{THIS_RELEASE_VERSION}}` (requires `az login` with devdiv access). See [How to determine `PACKAGE_VALIDATION_BASELINE_VERSION`](https://github.com/dotnet/msbuild/blob/main/.github/skills/release/SKILL.md#how-to-determine-package_validation_baseline_version) in the release skill for the manual fallback.
- [ ] **3.4** `.vsts-dotnet.yml`: Optionally refresh `OptProfBaselineDrop` to a newer central VS drop consumed by a successful official `main` build, selected as in step 1.0a. This value is only the starting point for the **next future** `vs*` branch cut, which re-verifies it in step 1.0a. Any reviewed update on `main` changes only what a future branch inherits; never update existing servicing-branch pins automatically, and do not make release branches float to the latest VS `main` profile. \
`scripts/Get-LatestOptProfDrop.ps1` reports the drop consumed by a successful official build; it is a discovery aid, not a fresh-production dependency.
- [ ] **3.5** If the build pipeline fails on API-compat (only then — this step is a fix-up, not a routine action), update `CompatibilitySuppressions.xml` files. Run: \
`.\build.cmd -pack /p:ApiCompatGenerateSuppressionFile=true` \
Before running, inspect `artifacts\packages` and move aside stale packages from the pre-bump version; mixed old/new packages can cause `Multiple packages of name 'Microsoft.Build' specified`. Review the generated suppressions rather than accepting compatibility breaks just to make the build pass. See [API compat documentation](https://learn.microsoft.com/en-us/dotnet/fundamentals/apicompat/overview) for details.
- [ ] **3.6** After Phase 2 ingestion and live-map verification succeed, merge the main-bump PR: {{URL_OF_NEXT_VERSION_MAIN_BUMP_PR}}

---

## Phase 4: Final Branding & VS Insertion

> **Trigger**: 7 calendar days before `{{INSIDERS_SNAP_DATE}}`. \
> **Precondition**: Phases 1–3 complete. Preview builds from `vs{{THIS_RELEASE_VERSION}}` have been inserting into VS `main` since Phase 2. \
> **Goal**: Final-brand the release branch and get the final-branded bits inserted into VS `main` before VS snaps to `rel/insiders`.

Steps are **sequential**.

**Telemetry evidence procedure (steps 4.0 and 4.4a):**
- For each Visual Studio or SDK path actually shipping in this release, use [the queries documented in the internal MSBuild telemetry wiki](https://dev.azure.com/devdiv/DevDiv/_wiki/wikis/DevDiv.wiki/45184/Telemetry) and ordinary authorized access to check normal MSBuild `build` events. The code-level routes are `VS/MSBuild/Build` for Visual Studio and `dotnet/cli/msbuild/build` for SDK forwarding; the wiki documents backend query examples and access prerequisites.
- Identify each candidate by an immutable build-specific identity supported by that query (for example, official build ID plus source commit or artifact identity) and record its exact MSBuild version; a broad release-version family is not sufficient.
- Use a bounded UTC window that accounts for normal ingestion delay—valid positive evidence can be reviewed as soon as it appears—and record the query link, path, candidate identity/version, aggregate count, first/last timestamps, limitations, and the named release owner's decision.
- If a documented query, access, identity field, or data is unavailable, record verification as **pending**. Missing data or query failure is not proof of a product regression; the owner must explicitly document whether to hold, defer, or proceed with rationale.

This is a human release check, not an official-build, artifact-publishing, or automated-promotion dependency.

- [ ] **4.0** Before final branding and Insiders promotion, use the telemetry evidence procedure to confirm recent ordinary telemetry from relevant canary builds for each path shipping in this release: {{CANARY_TELEMETRY_EVIDENCE_AND_DECISION}}
- [ ] **4.1** Review package API compatibility on `vs{{THIS_RELEASE_VERSION}}`. Resolve any API-compat failures using step 3.5 and review changes to `CompatibilitySuppressions.xml`. The repository no longer tracks `PublicAPI.Unshipped.txt` / `PublicAPI.Shipped.txt`, so there is no public-API file promotion step. See [release.md](./release.md#public-api) for details.
- [ ] **4.2** Verify the frozen OptProf input on `vs{{THIS_RELEASE_VERSION}}`: the branch's literal `OptProfBaselineDrop` must match the exact pin recorded in step 1.0a, remain compatible, and have its retention extended (or confirmed sufficient) by an official `vs*` build for the remaining support lifetime and rebuild needs. For long-lived LTSC branches that may go unbuilt for more than 3 years, confirm `OptProfDropRetentionDays` on that branch covers the expected unbuilt interval. Do not refresh the branch pin from `main`.
  - [ ] **4.2a** If the pinned drop is missing, deleted, unfinalized, expired, or lacks sufficient evidence, pause and obtain an explicit, reviewed release-owner exception. Restore availability of the **same data** where possible; do not silently fall back to the latest legacy output or VS `main`, and do not make a fresh collector run a production dependency.
  - [ ] **4.2b** If the approved exception requires a queue-time `Optional OptProfDrop Override`, record the exact drop, rationale, owner approval, and affected build. Queue-time overrides skip automatic retention extension and remain an explicit queue exception, not an unrecorded replacement servicing default.
- [ ] **4.3** Get M2 or QB approval as necessary per the VS schedule. \
_**Only required if we are behind the VS schedule** — i.e. the insertion didn't land in VS `main` before `{{INSIDERS_SNAP_DATE}}` (4.4 was missed) and a milestone-gate approval is now needed. If the insertion made the schedule, **skip this step**._
- [ ] **4.4** Babysit the VS insertion PR from `vs{{THIS_RELEASE_VERSION}}` into VS `main` (auto-generated at https://devdiv.visualstudio.com/DevDiv/_git/VS/pullrequests). The inserted bits must be in VS `main` **before** `{{INSIDERS_SNAP_DATE}}` so they are included when VS snaps to `rel/insiders`: {{URL_OF_VS_INSERTION}} \
The insertion PR contains the inserted package versions — useful for the nuget.org publishing step.

- [ ] **4.4a** After Insiders snap and before stable promotion/GA, use the telemetry evidence procedure to confirm ordinary telemetry attributable to the actual final/Insiders candidate for each path shipping in this release. Check Visual Studio and SDK separately because they can carry different MSBuild versions: {{FINAL_TELEMETRY_EVIDENCE_AND_DECISION}}

**After insiders snap** (only if a backport to insiders is needed):

> 🛑 **4.5 and 4.6 are NOT part of the regular release flow — skip them entirely on a normal release.** \
> They only apply when **servicing** a previously-shipped release (i.e. you actually have a hotfix commit on `vs{{THIS_RELEASE_VERSION}}` that needs to be inserted into VS's already-snapped `rel/insiders` or `rel/stable` branch). If you have no such commit to service, leave insertion routing unchanged and move on to Phase 5.
>
> ⚠️ When you *do* need to service: confirm the VS target branch and the exact MSBuild resource build before running the insertion. In [`azure-pipelines/vs-insertion.yml`](../azure-pipelines/vs-insertion.yml), the `TargetBranch` parameter sets `InsertTargetBranch`; `auto` currently resolves to `main`. Verify the pipeline on the servicing branch, since branch-local routing can differ. Explicit branch selection must be compatible with the target VS version. Changes to recurring automatic routing or OptProf routing need a separate reviewed pipeline change; a manual insertion parameter does not change those defaults.

- [ ] **4.5** For a one-off hotfix insertion into Insiders, manually run the VS insertion pipeline with `TargetBranch` = `rel/insiders` and select the intended official MSBuild build from `vs{{THIS_RELEASE_VERSION}}` as the `MSBuild` pipeline resource. Confirm any required servicing approvals before running it.

**After stable snap** (only if a backport to stable is needed):

- [ ] **4.6** For a one-off hotfix insertion into Stable, manually run the VS insertion pipeline with `TargetBranch` = `rel/stable` and select the intended official MSBuild build from `vs{{THIS_RELEASE_VERSION}}` as the `MSBuild` pipeline resource. Confirm any required servicing approvals before running it.

**Change waves documentation sync**:

- [ ] **4.7** Sync the public [Change Waves Learn page](https://learn.microsoft.com/visualstudio/msbuild/change-waves) with `documentation/wiki/ChangeWaves.md`. \
The page must list the waves live in **VS Insiders** — the same set that ships in the **latest released preview SDK**.
  - [ ] **4.7a** Confirm the version in Insiders — normally `{{THIS_RELEASE_VERSION}}` right after the snap: the `Microsoft.Build` version in [`msbuild-components.json` on VS `rel/insiders`](https://devdiv.visualstudio.com/DevDiv/_git/VS?path=/.corext/Configs/msbuild-components.json&version=GBrel/insiders), cross-checked with `dotnet msbuild -version` from the latest preview SDK (https://dotnet.microsoft.com/download/dotnet). If they disagree, pick latest.
  - [ ] **4.7b** Port the wave lists and their section grouping from [`documentation/wiki/ChangeWaves.md` on `vs{{THIS_RELEASE_VERSION}}`](https://github.com/dotnet/msbuild/blob/vs{{THIS_RELEASE_VERSION}}/documentation/wiki/ChangeWaves.md). Bump `ms.date`.
  - [ ] **4.7c** Open the PR against [MicrosoftDocs/visualstudio-docs-pr](https://github.com/MicrosoftDocs/visualstudio-docs-pr) (**not** the public `visualstudio-docs` mirror), file `docs/msbuild/change-waves.md`. Example: [visualstudio-docs-pr#15662](https://github.com/MicrosoftDocs/visualstudio-docs-pr/pull/15662).

---

## Phase 5: Post-GA

> **Trigger**: `{{VS_SHIP_DATE}}` has passed and VS release has shipped.

Steps are **mostly parallel** unless noted.

- [ ] **5.1** Push packages to nuget.org.

  > **How publishing works:** Run the [`msbuild-nuget-release`](https://dev.azure.com/dnceng/internal/_build?definitionId=1700) pipeline (dnceng/internal) with the official build id. It reads the build's `ReleasePackages` pipeline artifact and pushes it to nuget.org through the isolated NuGet publishing pipeline. Do not email the .NET Release Team. Example: [build 3132822](https://dev.azure.com/dnceng/internal/_build/results?buildId=3132822) published `18.12.2`.

  - [ ] **5.1a** Determine the exact MSBuild version that actually shipped to customers. \
  ⚠️ **VS and the SDK might ship _different_ patch versions off the same `vs{{THIS_RELEASE_VERSION}}` branch during servicing — so this must be looked up, never inferred from `eng/Versions.props` at branch HEAD or from the Phase 4.4 insertion PR.**
    - **First, decide whether this release is coupled with an SDK release:** \
    `darc get-subscriptions --target-repo https://github.com/dotnet/msbuild --target-branch vs{{THIS_RELEASE_VERSION}} --source-repo https://github.com/dotnet/dotnet` \
    If that returns a source-enabled subscription from a `.NET <X.Y.Zxx> SDK` channel, the release **is** SDK-coupled.
    - **If SDK-coupled: the SDK is the source of truth** — look up the MSBuild version baked into the shipped SDK build of that band. It wins over VS `rel/stable`.
    - **Otherwise**, read the **authoritative GA'd value from VS `rel/stable`**: the `Microsoft.Build` component version in [`.corext/Configs/msbuild-components.json`](https://devdiv.visualstudio.com/DevDiv/_git/VS?path=/.corext/Configs/msbuild-components.json&version=GBrel/stable) (e.g. `18.7.1-servicing-NNNNN-NN+<sha>`). Extract just the **numeric `VersionPrefix`** from that string — drop the `-servicing-NNNNN-NN+<sha>` suffix — and use it as `{{THIS_RELEASE_EXACT_VERSION}}` (e.g. `18.7.1`). **Do not** rely solely on the VS insertion PR — that PR targets VS `main` and can be superseded by a later servicing insertion before GA, whereas `rel/stable` reflects what actually shipped.
  - [ ] **5.1b** In the [MSBuild official build pipeline](https://devdiv.visualstudio.com/DevDiv/_build?definitionId=9434), filter to the `vs{{THIS_RELEASE_VERSION}}` branch and locate the build whose output version matches the one identified in 5.1a (e.g. `{{THIS_RELEASE_EXACT_VERSION}}`, such as `18.6.3`). Take the latest build that produced the matching versioned artifacts **and** has a `ReleasePackages` pipeline artifact. Builds before [#15407](https://github.com/dotnet/msbuild/pull/15407) or its branch backport (e.g. [#15302](https://github.com/dotnet/msbuild/pull/15302) for `vs18.12`) lack it. If the SDK/VS-shipped commit predates the backport, use a later build with the same `VersionPrefix` whose diff from the shipped commit is infra-only (Arcade, `global.json`, pipeline YAML). Record that build's source SHA for 5.3b.
  - [ ] **5.1c** Open `https://devdiv.visualstudio.com/DevDiv/_build/results?buildId=<BUILD_ID>&view=artifacts&type=publishedArtifacts` and verify every `.nupkg` in `ReleasePackages` matches the build's shipping packages (currently 8: `Microsoft.Build`, `Microsoft.Build.Framework`, `Microsoft.Build.Runtime`, `Microsoft.Build.Tasks.Core`, `Microsoft.Build.Utilities.Core`, `Microsoft.NET.StringTools`, `Microsoft.Build.Templates`, `Microsoft.Build.TaskAuthoring.Analyzer`):
    - Every filename must end in exactly `{{THIS_RELEASE_EXACT_VERSION}}.nupkg`. A suffix such as `-1.NNNNN.N` or `-1.final` marks a prerelease; nuget.org packages cannot be deleted.
    - On V4 builds (which include `logs/ReleasePackages.sha256`), confirm **Validate final release package signing** ran and succeeded, compare package IDs against shipping packages (`NonShipping` not set) in `Windows_NT_Artifacts/manifests/Windows_NT.xml`, and verify hashes against `logs/ReleasePackages.sha256` (lowercase SHA-256, LF-delimited, compatible with `sha256sum -c`). See [release.md](./release.md#official-build-artifact-contract).
  - [ ] **5.1d** Queue [`msbuild-nuget-release`](https://dev.azure.com/dnceng/internal/_build?definitionId=1700) with `msbuildBuildId` = the build id from 5.1b. Set `validateOnly` to `true` for a dry run, then `false` to publish. Retrying a failed run is rejected; queue a new run instead.
  - [ ] **5.1e** Verify every `.nupkg` in `ReleasePackages` lists `{{THIS_RELEASE_EXACT_VERSION}}` on nuget.org, e.g. `https://api.nuget.org/v3-flatcontainer/microsoft.build/index.json`. Record the publish run in **Release Output**.

- [ ] **5.2** Publish docs

  > **How publishing works:** The reference-publishing vendor team generates Microsoft Learn reference pages from the shipped MSBuild assemblies/xmldoc and then sends us a docs-repo PR with the regenerated content.

  - [ ] **5.2a** Create a reference-publishing ticket for the new release based on [this existing ticket](https://dev.azure.com/msft-skilling/Content/_workitems/edit/565854) as a template. Then wait for the vendor team to ping you with a link to the generated PR.
  - [ ] **5.2b** Review and approve the docs-repo PR the vendor team opens (example: [msbuild-api-docs#61](https://github.com/dotnet/msbuild-api-docs/pull/61)).
- [ ] **5.3** Create GitHub release:
  - [ ] **5.3a** **Precondition — confirm the previous release tag exists on `upstream`.** \
  `git fetch upstream --tags && git tag --list 'v{{PREVIOUS_RELEASE_EXACT_VERSION}}'` \
  _(Assumes `upstream` is configured as the `dotnet/msbuild` remote. If not: `git remote add upstream https://github.com/dotnet/msbuild.git`.)_ \
  If the tag is missing (e.g. the previous release was never tagged), create and push it **first**.
  - [ ] **5.3b** **Identify the commit to tag.** It is the source commit of the build identified in **5.1b** (the build that produced `{{THIS_RELEASE_EXACT_VERSION}}`). Find the SHA in that build run's "Source version" field on the pipeline page.
  - [ ] **5.3c** Tag this release and push:
    ```
    git tag v{{THIS_RELEASE_EXACT_VERSION}} <commit identified in 5.3b>
    git push upstream v{{THIS_RELEASE_EXACT_VERSION}}
    ```
    Tag the source commit directly; no checkout or detached HEAD is needed.
  - [ ] **5.3d** Create release at https://github.com/dotnet/msbuild/releases/new — use `Generate Release Notes` to prepopulate, with `v{{PREVIOUS_RELEASE_EXACT_VERSION}}` as the previous tag.
- [ ] **5.4** Update `BootstrapSdkVersion` in [`eng/Versions.props`](https://github.com/dotnet/msbuild/blob/main/eng/Versions.props) if a fresh SDK was released. Check https://dotnet.microsoft.com/download/visual-studio-sdks — always verify the details for the targeted .NET version.
- [ ] **5.4b** Update `tools.dotnet` in [`global.json`](https://github.com/dotnet/msbuild/blob/main/global.json) to the latest released SDK in the targeted band.
- [ ] **5.5** Verify the overall subscription map across **every branch retaining routine dependency automation** — each `vsXX.Y` branch has an Arcade subscription matching its targeted .NET band, and each branch's outbound subscriptions land in the right downstream (e.g. SDK band, VMR). Refresh the [maintained-branch list](./release.md#maintained-branches) from its linked lifecycle sources; do not recreate explicitly retired subscriptions. \
  You can find more info [here](https://dev.azure.com/devdiv/DevDiv/_wiki/wikis/DevDiv.wiki/52573/MSBuild-Maestro-Flow).
- [ ] **5.6** Review this tracking issue for any process deviations. If the process changed, create a PR to update `documentation/release-checklist.md` with the improvements.

---

## If {{NEXT_VERSION}} is a new major version

- [ ] Update VS major version references per [release.md](./release.md):
  - [`src/Shared/BuildEnvironmentHelper.cs`](https://github.com/dotnet/msbuild/blob/main/src/Shared/BuildEnvironmentHelper.cs)
  - [`src/Shared/Constants.cs`](https://github.com/dotnet/msbuild/blob/main/src/Shared/Constants.cs)
  - [`src/Framework/Telemetry/TelemetryConstants.cs`](https://github.com/dotnet/msbuild/blob/main/src/Framework/Telemetry/TelemetryConstants.cs)
