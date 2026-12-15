# Maestro PR Automation

Automated hold/readiness triage, deterministic servicing `VersionPrefix` bumps, flaky CI retries, and read-only failure diagnosis for `dotnet-maestro[bot]` pull requests (`#15746`).

**Owners:** `@dotnet/kitten` | **Policy:** Human approval is **always required**. Both AI workflows are strictly read-only (no `contents: write`, no `tools.edit`, no ledger, no `python3`, no `agentics-maintenance.yml`, no `case-catalog.jsonl`).

See [`.github/skills/maestro-pr-triage/SKILL.md`](../skills/maestro-pr-triage/SKILL.md) for the agent playbook and [`.github/skills/maestro-pr-triage/references/historical-resolutions.md`](../skills/maestro-pr-triage/references/historical-resolutions.md) for failure categories (`A`–`I`) and hold patterns (`1`–`7`).

## Architecture

`maestro-pr-dispatcher.yml` serializes work with job-level concurrency (`maestro-pr-sweep`, filtered to `darc-*` branches) across two privilege-split jobs:
1. **`bump` (zero LLM, isolated `maestro-fixer` env):** Runs `Invoke-MaestroBump.ps1` to perform ONLY non-CI-gated servicing `VersionPrefix` bumps (`--force-with-lease`).
2. **`sweep` (secret-free, `needs: bump`):** Runs `Invoke-MaestroSweep.ps1` for flaky reruns, post-bump reporting (from the Fixer commit diff), post-rerun reporting, and dispatching green PRs to **Advisor** (`CLEAR` / `HOLD`) or failing/conflicting PRs to **Analyzer** (`suggest_fix` / `rerequest_flaky` / `escalated` via `binlog-mcp`).

## Code organization

| Path | Role |
|---|---|
| `.github/workflows/maestro-pr-dispatcher.yml` | Privilege-split orchestrator (`bump` → `sweep`, job-level concurrency `maestro-pr-sweep`, `darc-*` filter). |
| `.github/workflows/maestro-pr-advisor.agent.{md,lock.yml}` | Read-only Readiness & Hold Advisor (`gh-aw`, zero ledger/labels); gated by `Test-MaestroAgentOutput.ps1`. |
| `.github/workflows/maestro-pr-analyzer.agent.{md,lock.yml}` | Read-only Failure Analyzer (`gh-aw`, `binlog-mcp`, GitHub MCP reads, inline `suggestion` comments); gated by `Test-MaestroAgentOutput.ps1`. |
| `.github/workflows/shared/maestro-copilot-auth.md` | Shared `copilot-pat-pool` auth, model overrides, Responses wire API, and per-PR concurrency. |
| `.github/workflows/maestro-automation-tests.yml` | CI workflow running offline unit and AST tests for Maestro automation scripts. |
| `.github/maestro-branches.json` | Active branches and allowed upstream deps (companion to `documentation/release.md#maintained-branches`). |
| `.github/workflows/scripts/MaestroAutomationCommon.psm1` | Consolidated GitHub, AzDO, provenance, eligibility, comment, rerun, bounded ZIP/TRX, flaky, and bump helpers. |
| `.github/workflows/scripts/Invoke-MaestroBump.ps1` | Job 1 `bump` driver: non-CI hold gate + atomic servicing `VersionPrefix` bump (`--force-with-lease`). |
| `.github/workflows/scripts/Invoke-MaestroSweep.ps1` | Job 2 `sweep` driver: flaky reruns, Fixer-commit post-bump/post-rerun reporting, and agent dispatch. |
| `.github/workflows/scripts/Test-MaestroCleanChecks.ps1` | Deterministic hold, branch/upstream allowlist, revert, file-allowlist, and AzDO freshness checks. |
| `.github/workflows/scripts/Get-MaestroPrFailures.ps1` | Bounded ZIP64 `.binlog` download + streaming `.trx`/timeline/conflict extractor (`failures.json`). |
| `.github/workflows/scripts/Test-MaestroAgentOutput.ps1` | Unified pre-publish validator for Advisor and Analyzer (kill switch, PR/SHA binding, deterministic holds). |
| `.github/workflows/scripts/tests/MaestroAutomation.Tests.ps1` | Offline behavioral and PowerShell AST test suite. |

## Security & operational invariants

- **Privilege split & zero AI writes:** Only the zero-LLM `bump` job (`maestro-fixer` env) can push 1-line `eng/Versions.props` bumps; `sweep`, Advisor, and Analyzer are secret-free / `contents: read`.
- **Audited provenance & TOCTOU guards:** Validates `refs/heads/darc-*` via GitHub's Repository Activity API, bounds ZIP64/`.trx` parsing, verifies live SHA/`merge_commit_sha` before publishing, and persists a `status: "claimed"` comment before `POST /check-suites/{id}/rerequest`.
- **Per-SHA deduplication & controls:** Uses collapsed structured JSON comments (`hide-older-comments: true`, zero custom labels), auto-invalidating resolved holds. Set repo variable `MAESTRO_AUTOMATION_MODE=off` to halt immediately or `shadow` to stage without posting; forks stay staged unless `fork_test_mode=true`.

## Setup & verification

- **Works out of the box** with existing `copilot-pat-pool` (`COPILOT_PAT_0..9`). For live `bump` pushes, configure the `msbuild-maestro-fixer` GitHub App (`Contents: Read & write`, `Pull requests/Metadata: Read-only`), protected `maestro-fixer` env (`main` only) with `MAESTRO_FIXER_APP_PRIVATE_KEY` + repo var `MAESTRO_FIXER_APP_CLIENT_ID`, and a `refs/heads/darc-*` push ruleset.

```powershell
pwsh -NoProfile -File .github/workflows/scripts/tests/MaestroAutomation.Tests.ps1
gh aw compile --strict .github/workflows/maestro-pr-advisor.agent.md .github/workflows/maestro-pr-analyzer.agent.md
```
