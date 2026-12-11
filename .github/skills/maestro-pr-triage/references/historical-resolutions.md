# Historical Maestro PR Resolution Handbook (2019–2026)

Distilled from an exhaustive audit of all **1,263** `dotnet-maestro[bot]` PRs created in `dotnet/msbuild` (1,117 dependency/codeflow PRs; 92 substantive-fix PRs; 267 servicing version-bump PRs; 173 closed-unmerged PRs).

---

## Failure Categories (A–I)

### Category A — Servicing `VersionPrefix` Bump Missing
- **Symptoms:** `msbuild-pr (Check Version Bump On Release Branches)` fails with `eng/Versions.props(6,): error : Hello! I noticed that you're targeting one of our servicing branches. You need to increase the revision version number (the last part) of 'VersionPrefix' in eng/Versions.props.`
- **Scope:** Applies **only** to branches where `.vsts-dotnet-ci.yml` defines `CheckVersionBumpOnReleaseBranches` AND `eng/Versions.props` has `<DotNetFinalVersionKind>release</DotNetFinalVersionKind>` (`vs17.14`, `vs18.0`, `vs18.9`). Does **not** apply to `vs18.10+` or `main`.
- **Resolution:** Increment patch segment strictly above target branch tip while preserving inline `<DotNetFinalVersionKind>release</DotNetFinalVersionKind><!-- Keep next to VersionPrefix to create a conflict in forward-flow -->` byte-for-byte.
- **Precedents:** `#15720`, `#15718`, `#15716`, `#15392`, `#15250`. Counter-examples: `#15489` (`vs18.12`, reverted unnecessary bump), `#13051` (`vs18.3` unreleased), `#12575` (`vs18.0` pre-GA).

### Category B — SDK / `global.json` / `BootstrapSdkVersion` / Arcade Band Mismatch & NuGet Feeds
- **Symptoms:** Stage 2 self-build fails with framework-not-found (`Microsoft.NETCore.App` version mismatch), `BootstrapSdkVersion` mismatch against `global.json`, or missing `.NET 12` runtime/ILLink packages (`NU1102`).
- **Resolution (Tier 2):** Align `<BootstrapSdkVersion>` in `eng/Versions.props` with `global.json`, pin SDK in `global.json` / `Pin="true"` in `eng/Version.Details.xml` when Arcade jumps to an unsupported band (`#15560`, `#15489`, `#15391`, `#15019`), or add approved Microsoft/dnceng feeds + `packageSourceMapping` in `NuGet.config` (`#15443`).
- **Escalate (Tier 3):** Multi-stage bootstrap script refactors (`#15289`, `#12201`).
- **Precedents:** `#15594`, `#15560`, `#15489`, `#15443`, `#15442`, `#15391`, `#15289`, `#15019`, `#12201`, `#11034`, `#11032`.

### Category C — NuGet / `NuGet.Frameworks` vs. Bootstrap SDK / VS Image Mismatch
- **Symptoms:** Self-build or bootstrap tests fail with `FileNotFoundException` / assembly version mismatch requesting `NuGet.Frameworks, Version=8.1.0.0` or `8.2.0.0` when the bootstrap SDK or pinned VS Stable image provides only `8.0.0.0`.
- **Critical Pre-Check:** Always check 30-day revert history first! In `#15525`, `#15534` had just reverted the NuGet+SDK bump because the newer SDK broke official builds on the pinned VS Stable image → **HOLD**, do not blindly bump SDK.
- **Resolution (Tier 2 when no revert/incompatibility):** Update `BootstrapSdkVersion` and `global.json` to an SDK containing the matching `NuGet.Frameworks` (`#15316`, `#15196`). Otherwise escalate to hold/close (`#15525`, `#14943`).

### Category D — Roslyn Package Layout, Bootstrap `deps.json`, Analyzer Version (`CS9057`), ApiCompat
- **Symptoms:**
  - Stage 2 crash `System.TypeInitializationException` in `Microsoft.CodeAnalysis` → copy Roslyn's `deps.json` files into bootstrap SDK in `eng/BootStrapMsBuild.targets` (`#15643`).
  - `PackageContractTests` fails with `CS9057` (analyzer references newer Roslyn than host compiler) → pin `TaskAnalyzer` Roslyn API packages (`#15491`).
  - `ApiCompat` `MissingMethodException` or Roslyn package folder layout change → adapt `Directory.Build.targets` / `.csproj` (`#9642`, `#9644`, `#8674`).
- **Escalate (Tier 3):** Semantic compiler behavior changes affecting product code or `Microsoft.Build` public API (`#8236`, `#7835`, `#11877`).

### Category E — NuGetAudit / CVE Package Bumps & Desktop Binding Redirects
- **Symptoms:** `NU1902`/`NU1903` vulnerable package errors or Component Governance alerts on `System.Security.Cryptography.*`, `System.Formats.Asn1`, `Newtonsoft.Json`.
- **Resolution (Tier 2):** Bump non-VS-shared package versions in `eng/Version.Details.xml`, `eng/Versions.props`, or `Directory.Packages.props` (`#15316`, `#15250`, `#15158`, `#9205`), or place `NuGetAuditSuppress` in the exact failing test project (`#14545`).
- **Hard Guardrail (Tier 3):** Never modify `src/MSBuild/app.config`, `app.amd64.config`, or bump VS-shared desktop assemblies (`System.Text.Json`, `System.Memory`, etc.) automatically (`#10992`).

### Category F — VMR Codeflow (`dotnet/dotnet`) Conflicts, Stale Builds, Unintended Changes
- **Symptoms:** Codeflow PR modifies `src/`, `azure-pipelines/vs-insertion.yml`, `Directory.Packages.props`, or `NuGet.config`, reverts recent `main` commits, or fails `Maestro auto-merge - Codeflow verification`.
- **Default Action: Escalate (Tier 3) with VMR Origin Trace.**
- **Mandatory Step (`#13735`):** Identify the originating `dotnet/dotnet` commit/PR via the VMR compare link before recommending revert vs. accept. Call out any unintended VS insertion target overwrite (`#15552`, `#15599`), newer `main` commits that would be clobbered (`#15355`, `#14405`, `#14226`), stale build (`#13838`), or wrong source channel (`#13765`, `#12721`).

### Category G — Source-Build Prebuilt Baseline & SBRP Conflicts
- **Symptoms:** `Source-Build (Managed)` leg fails with newly detected prebuilt package or SBRP version clash.
- **Default Action: Escalate (Tier 3).** Never silently add entries to `eng/SourceBuildPrebuiltBaseline.xml` without flagging `@dotnet/source-build` (`#10994`, `#11794`, `#8893`).

### Category H — Unrelated CI Infra / Runner Image / Flaky Tests
- **Symptoms:**
  - Known flaky unit test matching an open `[ActiveIssue]` or `flaky-test` issue (zero compile/restore errors) → Tier 1b single check-suite `rerequest` (never skip/mute tests!).
  - Servicing branch fails on an OS/image change already fixed on `main` (e.g., Ubuntu 26.04 `libxml2` in `#15397` backported to `#15396`/`#15391`/`#15390`; decommissioned image swap in `#13278`/`#13277`/`#13227`/`#13226`) → Tier 2 cherry-pick of the verified merged `main` commit.
  - Novel platform test regression (`#15392` macOS `CanShutdownServerProcess`) → Tier 3 escalate.

### Category I — New Analyzer / Compiler Warning Promotions
- **Symptoms:** New SDK or Roslyn introduces `IDE0303`/`IDE0306`/`CA1416`/`SYSLIB0051`/`xUnit2020` warnings promoted by `TreatWarningsAsErrors`.
- **Resolution:** Small `.editorconfig` severity adjustment when consistent with repo policy (`#11034`, `#11032`); escalate multi-file code/test refactors (`#9315`, `#9041`) so they land in a dedicated PR rather than inside a Maestro update.

---

## Hold & Do-Not-Merge Patterns (1–7)

1. **Incoming conflicting / unifying PR:** `#15720` (`vs18.9`) & `#15442` (`vs18.11`) held on `#15540`; precedents `#13988`, `#12721`, `#10311`, `#5984`.
2. **Recent revert / official-build incompatibility:** `#15525` held on `#15534`.
3. **Retired branch:** `#13280`/`#13310`/`#13340` (`vs17.10`), `#11981` (`vs17.13`), `#11898` (`vs17.3`).
4. **Disallowed `roslyn`/`nuget` flow on `vs*`:** `#11141`, `#11140`, `#11187`, `#9784`, `#7444`.
5. **Wrong channel / band jump / downgrade:** `#12498`, `#11409`, `#11144`, `#13765`, `#6172`.
6. **VMR backflow bug / stale build:** `#15599`, `#15132`, `#13838`, `#12199` (`arcade-services#5046`).
7. **Branch lockdown / superseded / empty diff:** `merge-when-branch-open` (75 PRs), ruleset `233430`, `#15400`, `#14202`, `#13001`.
