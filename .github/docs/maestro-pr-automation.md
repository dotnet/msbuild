# Maestro PR Automation

Automated hold/readiness triage, deterministic servicing maintenance, flaky CI retries, and read-only failure analysis for `dotnet-maestro[bot]` pull requests (`#15746`).

**Owners:** `@dotnet/kitten`  
**Policy boundary:** Human maintainer approval is **always required**. Neither AI workflow has `contents: write` or `tools.edit` — AI code pushes and bot approvals do not exist in this design.

For failure categories (`A`–`I`), hold patterns (`1`–`7`), and historical precedents from the 1,263-PR corpus, see [`.github/skills/maestro-pr-triage/references/historical-resolutions.md`](../skills/maestro-pr-triage/references/historical-resolutions.md). For the agent decision procedure and guardrails, see [`.github/skills/maestro-pr-triage/SKILL.md`](../skills/maestro-pr-triage/SKILL.md).

## Architecture at a glance

```mermaid
flowchart LR
    CR["check_run: completed (msbuild-pr)<br/>+ 6h fallback sweep"] --> D["maestro-pr-dispatcher.yml<br/>(shared group: maestro-pr-sweep)"]
    D -->|green pure-Maestro| A["maestro-pr-advisor.agent.md<br/>(read-only, zero custom labels)"]
    A -->|CLEAR| R["Silent status note<br/>(human approves)"]
    A -->|HOLD| H["Proof-linked @dotnet/kitten comment<br/>(Test-MaestroAdvisorOutput.ps1 gate)"]

    D -->|failure or merge conflict| F["maestro-pr-analyzer.agent.md<br/>(read-only + binlog-mcp + ledger)"]
    F -->|suggest_fix / escalated| S["@dotnet/kitten diagnosis + diff<br/>(Test-MaestroAnalyzerOutput.ps1 gate)"]
    F -->|rerequest_flaky| RR["Dispatcher: claim -> 1x POST rerequest<br/>-> report whether rerun helped"]

    T1["maestro-tier1-automation.yml<br/>(zero LLM, group: maestro-pr-sweep)"] --> B["Servicing VersionPrefix bump<br/>(vs17.14/18.0/18.9) + CI report"]
    T1 --> FR["Known flaky / transient infra<br/>claim -> 1x POST rerequest -> CI report"]
```

## Code organization

| Path | Role |
|---|---|
| `.github/workflows/maestro-pr-dispatcher.yml` | Event-driven router (`check_run: completed` on `msbuild-pr`, plus 6h zero-LLM fallback). Enforces Activity API provenance, global active LLM cap (3), per-PR/SHA/14d caps, active-run skip, merge-conflict routing, and post-rerun completion reporting. |
| `.github/workflows/maestro-pr-advisor.agent.{md,lock.yml}` | Read-only Readiness & Hold Advisor (`gh-aw` v1.4.0). Runs `Test-MaestroCleanChecks.ps1` + LLM semantic hold checks; `Test-MaestroAdvisorOutput.ps1` blocks overriding any deterministic `HOLD` or moved `head_sha`. |
| `.github/workflows/maestro-pr-analyzer.agent.{md,lock.yml}` | Read-only Failure Analyzer (`gh-aw` v1.4.0). Checks out PR head under `pr-head/` (`data-only: true`), pre-exports `ledger.db` to `/tmp/gh-aw/maestro/ledger-state.json`, queries ZIP64-validated `.binlog`s via containerized `binlog-mcp`, and validates output pre-publish with `Test-MaestroAnalyzerOutput.ps1`. |
| `.github/workflows/maestro-tier1-automation.yml` | Deterministic (zero-LLM) sweep sharing `maestro-pr-sweep` concurrency. Gates red/green PRs on non-CI holds (`-SkipCiChecks`), runs base-relative `VersionPrefix` bumps ahead of reachability-verified post-bump reporting, and runs 1× known-flaky/transient-infra check-suite reruns with completion reporting. |
| `.github/workflows/shared/maestro-copilot-auth.md` | Reuses `shared/pat_pool.md` (`copilot-pat-pool`, `COPILOT_PAT_0..9`), adding model overrides (`gpt-6.1-sol`), GPT-6 Responses wire API, synced `threat-detection.engine`, and `validate_copilot_pat` pre-job. |
| `.github/workflows/shared/maestro-ledger.md` | Typed `maestro-resolutions` ledger (`tools.ledger`); weekly compaction generated in `.github/workflows/agentics-maintenance.yml`. |
| `.github/maestro-branches.json` | Machine-readable companion to `documentation/release.md#maintained-branches` (active branches, `requiresVersionPrefixBump`, `allowedAutoDeps`). |
| `.github/workflows/scripts/*.ps1`, `MaestroAutomationCommon.psm1` | Deterministic helpers (`Test-MaestroCleanChecks`, `Test-MaestroAdvisorOutput`, `Test-MaestroAnalyzerOutput`, `Test-MaestroPrEligible`, `Invoke-MaestroVersionBump`, `Test-MaestroFlakyFailure`, `Get-MaestroPrFailures`, `Find-MaestroPrecedents`). |
| `.github/workflows/scripts/tests/*.Tests.ps1` | Offline unit and AST tests (`MaestroAdvisor.Tests.ps1`, `MaestroStage2.Tests.ps1`). |

## Security & operational invariants

- **Zero AI writes:** Both `.agent.md` workflows have `contents: read` only (no `tools.edit`, no `push-to-pull-request-branch`). Only zero-LLM `maestro-tier1-automation.yml` pushes 1-line `eng/Versions.props` bumps when `msbuild-maestro-fixer` App credentials are configured.
- **Server-audited provenance:** Validates `refs/heads/darc-*` via GitHub's Repository Activity API (unbroken chain from `branch_creation` to `head.sha`) rather than unsigned git commit metadata.
- **Fail-closed bounds & TOCTOU guards:** Bounded ZIP64 `.binlog` and streaming `XmlReader` `.trx` parsing (60 MB per TRX, 512 MB total); pre-analysis `failures.json.head_sha == expected_head_sha` and pre-publish live eligibility/SHA validation; durable `status: "claimed"` comment persisted before `POST /check-suites/{id}/rerequest`.
- **Per-SHA deduplication without custom labels:** Uses collapsed structured JSON comments (`hide-older-comments: true`). Automatically invalidates `incoming_pr` holds once referenced PRs close, `lockdown` holds once ruleset `233430` is lifted, and `stale_base` holds once a newer `msbuild-pr` completes; `recent_revert` holds stay deduplicated.
- **Kill switch & shadow mode:** Set repo variable `MAESTRO_AUTOMATION_MODE=off` to halt all workflows immediately (checked in Dispatcher, Tier 1, Advisor, and Analyzer pre-activation + pre-publish), or `shadow` to stage comments without posting. Fork runs stay staged unless `fork_test_mode=true` is explicitly dispatched on a fork.

## Required setup

- **Immediate (zero extra secrets):** Dispatcher, Advisor, Analyzer (`binlog-mcp` + `maestro-resolutions` ledger), and Tier 1 flaky reruns work out of the box using the existing `copilot-pat-pool` environment (`COPILOT_PAT_0..9`).
- **Optional (enables live Tier 1 servicing `VersionPrefix` pushes; safe dry-run until configured):**
  1. Create `msbuild-maestro-fixer` GitHub App (`Contents: Read & write`, `Pull requests: Read-only`, `Metadata: Read-only`).
  2. Create protected environment `maestro-fixer` (`main` branch only) with secret `MAESTRO_FIXER_APP_PRIVATE_KEY` and repo variable `MAESTRO_FIXER_APP_CLIENT_ID`.
  3. Add a `refs/heads/darc-*` push-restriction ruleset bypassing `dotnet-maestro`, `msbuild-maestro-fixer`, and `@dotnet/kitten`.

## Verification & follow-up

```powershell
pwsh -NoProfile -File .github/workflows/scripts/tests/MaestroAdvisor.Tests.ps1
pwsh -NoProfile -File .github/workflows/scripts/tests/MaestroStage2.Tests.ps1
gh aw compile --strict .github/workflows/maestro-pr-advisor.agent.md .github/workflows/maestro-pr-analyzer.agent.md
```

- **Follow-up (Stage 3):** Weekly history curator (`maestro-history-curator.agent.md`) to compare recorded verdicts/suggestions against maintainer merges/overrides and open ≤1 PR/week refining `.github/skills/maestro-pr-triage/`.
