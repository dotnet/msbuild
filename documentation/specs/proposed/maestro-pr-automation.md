# Design Proposal: Automated Triage, Hold Detection, and History-Informed Remediation for Maestro PRs

**Status:** Proposed (Phase 0 / PR 1 in flight — `#15746`)
**Target Repository:** `dotnet/msbuild`
**Owners:** `@dotnet/kitten`
**Last Updated:** 2026-12-07

---

## 1. Problem & Corpus Summary (All 1,263 Historical Maestro PRs, 2019–2026)

`dotnet/msbuild` receives **250–310+ PRs/year** from `dotnet-maestro[bot]` (`dotnet/arcade`, `dotnet/roslyn`, `nuget/nuget.client`, `dotnet/source-build-reference-packages`, and `dotnet/dotnet` VMR codeflows). Across all **1,263** Maestro PRs ever created (146 legacy branch merges + **1,117** dependency/codeflow PRs; **742** in 2024–2026):

| 2024–2026 Outcome (N = 742) | Count | Share | Automation Path |
|---|---:|---:|---|
| Clean merge, zero human commits (`main`: 276, `vs*`: 31) | 307 | 41.4% | **Stage 1 — Readiness & Hold Advisor** (`CLEAR` or `HOLD`) |
| Servicing `VersionPrefix` bump only (+ optional base merge) | 258 | 34.8% | **Stage 1 — Deterministic Tier 1 Bumper** (zero LLM) |
| Base branch merge / conflict sync only | 37 | 5.0% | **Stage 2 — Conflict diagnosis & escalation** |
| Substantive manual fix commit(s), merged (92 PRs all-time) | 51 | 6.9% | **Stage 2 — Comment-only Failure Analyzer** (`binlog-mcp` + suggested diff) |
| Closed unmerged (strategic holds, reverts, retired branches, VMR bugs) | 80 | 10.8% | **Stage 1 — Deterministic + Semantic Hold Advisor** |
| Open at snapshot (3 labeled `do-not-merge`: `#15720`, `#15525`, `#15442`) | 9 | 1.2% | Replay & live testbed |

**Policy boundary (non-negotiable):** Bot auto-approval is prohibited by policy (evaluated `dotnet/dotnet`'s `maestro-approver` in `dotnet/arcade-services` and ruled out on both policy and forward-flow-only technical grounds). **Human approval is always required on every Maestro PR.**

---

## 2. Historical Failure & Hold Taxonomy

Seeded into `.github/skills/maestro-pr-triage/` (`SKILL.md`, `references/historical-resolutions.md`, and 157-case `references/case-catalog.jsonl`):

- **9 failure categories (A–I):**
  - **A (Tier 1 deterministic):** Missing servicing `VersionPrefix` bump on legacy `vs*` branches (`vs17.14`, `vs18.0`, `vs18.9` only — never `vs18.10+` or unreleased branches per `#15489`, `#13051`).
  - **B–E, H–I (Tier 2 bounded fixes, ≤5 files / ≤200 lines):** SDK/`BootstrapSdkVersion`/feed alignment (`#15560`, `#15443`), compatible `NuGet.Frameworks` bumps (`#15316`), Roslyn `deps.json` & analyzer pins (`#15643`, `#15491`), non-VS-shared CVE bumps (`#15250`), verified `main` CI-infra backports (`#15396`), small `.editorconfig` rules (`#11034`).
  - **F, G & guardrailed Escalations (Tier 3 — never push):** VMR codeflow conflicts (`#15599`, `#15355`, `#13735`), `SourceBuildPrebuiltBaseline.xml` (`#10994`), VS-shared desktop assemblies & `app.config` (`#10992`), multi-file refactors (`#15289`, `#9315`), or test muting (`[ActiveIssue]`/`Skip`).
- **7 recurring hold patterns:** (1) incoming conflicting/unification PR (`#15540` blocking `#15720` & `#15442`), (2) recent 30-day revert (`#15534` blocking `#15525`), (3) retired branch (`#13280`), (4) disallowed `roslyn`/`nuget` on `vs*` (`#11141`), (5) major band jump/downgrade (`#12498`, `#6172`), (6) VMR stale/source-bearing backflow (`#13838`, `#15599`), (7) branch lockdown (`ruleset 233430`).

---

## 3. Target Architecture & Security Model

```mermaid
flowchart LR
    subgraph PR1["Stage 1 — Readiness/Hold Advisor + Deterministic Tier 1 Actions (Zero Custom Labels)"]
        A["maestro-pr-advisor.agent.md<br/>event-driven on msbuild-pr success (via Dispatcher)<br/>• on.steps zero-LLM candidate gate (per-SHA comment dedupe)<br/>• Test-MaestroCleanChecks.ps1 (deterministic holds)<br/>• Semantic hold agent (MEMBER/OWNER PRs only)<br/>• Live on dotnet/msbuild (staged on forks or mode=shadow)"]
        A -->|CLEAR| R["Concise status comment<br/>(no ping; human approves)"]
        A -->|HOLD| H["Proof-linked hold comment<br/>tagging only @dotnet/kitten"]
        T1["maestro-tier1-automation.yml (Zero LLM)<br/>• Byte-exact VersionPrefix bump (vs17.14/18.0/18.9)<br/>  via msbuild-maestro-fixer App -> reports CI result<br/>• 1x flaky/transient-infra check-suite rerequest<br/>  -> reports whether rerun resolved failure"]
    end

    subgraph PR2["Stage 2 — Unified Dispatcher + Read-Only Failure Analyzer (binlog-mcp, Zero AI Pushes)"]
        D["maestro-pr-dispatcher.yml (check_run: completed + 6h fallback)<br/>• Routes green msbuild-pr -> Advisor<br/>• Routes failed msbuild-pr -> Analyzer (caps + Activity API)"]
        F["maestro-pr-analyzer.agent.md (Comment-Only)<br/>• binlog-mcp over hardened AzDO .binlog zips<br/>• case-catalog.jsonl + tools.ledger<br/>• Posts diagnosis + AzDO proof + suggested diff<br/>• Or recommends 1x flaky rerun (silent)"]
        Rep["Deterministic Rerun & Reporter<br/>• Executes 1x check-suite rerequest on flaky verdict<br/>• Wakes on check_run: completed<br/>• Reports whether rerun succeeded or still failed"]
        D -->|success| A
        D -->|failure| F --> Rep
    end
```

### Key Security & `gh-aw` v1.4.0 Invariants
1. **Zero bot approval & zero AI code pushes:** `msbuild-maestro-fixer` is used **only** by the deterministic zero-LLM Tier 1 `VersionPrefix` bumper (`contents: write`, `pull_requests: read`, `metadata: read` — zero `pull_requests: write`). Stage 2's AI Failure Analyzer has **zero write access to repo contents** — it posts diagnosis comments with copy-pasteable suggested diffs or recommends a single flaky rerun.
2. **Server-audited provenance:** Uses GitHub Repository Activity API (`refs/heads/darc-*`, unbroken chain from last `branch_creation` to `head.sha`) rather than forgeable unsigned git commit metadata; backed by a `refs/heads/darc-*` push-restriction ruleset.
3. **Reused from `dotnet/arcade#17828` & `build-failure-analysis`:** `shared/maestro-copilot-auth.md` (repo-variable model overrides, GPT-6 Responses wire API, synced `threat-detection.engine`, `validate_copilot_pat` pre-job), dual-SHA staleness checks (`pr.sourceSha` + `merge_commit_sha`), `hide-older-comments: true`, and (in PR 2) containerized `binlog-mcp` (`mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-binlog-mcp-amd64`, `/data/binlogs:ro`) with `dotnet/arcade#17670` ZIP64 archive hardening.
4. **Live Stage 1 with instant kill switch:** On `dotnet/msbuild`, PR 1 runs live (advisor comments, Tier 1 version bumps when Fixer App is configured, and single flaky rerequests with post-CI completion reporting; never approves). `MAESTRO_AUTOMATION_MODE=off` halts everything immediately; `shadow` or fork runs stay `staged: true`.
5. **No noisy pings on flaky retries (PR 2):** When the Analyzer classifies a failure as `rerequest_flaky`, it omits `@dotnet/kitten`; the Dispatcher executes the single `check-suites/{id}/rerequest`, waits for completion, and only pings `@dotnet/kitten` if the rerun still fails. For real failures (`suggest_fix` / `escalated`), the Analyzer posts one proof-linked `@dotnet/kitten` comment directly.

---

## 4. Delivery Plan (2 Focused PRs)

- **PR 1 (Stage 1 + Stage 2 — current `#15779`):**
  - **Knowledge base & auth:** `.github/maestro-branches.json`, `.github/skills/maestro-pr-triage/`, `shared/maestro-copilot-auth.md`, `shared/maestro-ledger.md` (+ `agentics-maintenance.yml` weekly ledger compaction).
  - **Stage 1 (Readiness Advisor + Deterministic Tier 1):** `Test-MaestroCleanChecks.ps1`, `Test-MaestroAdvisorOutput.ps1`, `Invoke-MaestroVersionBump.ps1`, `Test-MaestroFlakyFailure.ps1`, `maestro-pr-advisor.agent.{md,lock.yml}` (zero custom labels; comments tagging only `@dotnet/kitten` on holds), and `maestro-tier1-automation.yml` (deterministic Tier 1 servicing version bumps, single flaky-test / transient-infra check-suite rerequest, and post-CI completion reporting).
  - **Stage 2 (Read-Only Failure Analyzer + Dispatcher/Reporter):** `MaestroAutomationCommon.psm1`, `Test-MaestroPrEligible.ps1`, `Get-MaestroPrFailures.ps1` (hardened ZIP64 `.binlog` download + timeline/`.trx`), `Find-MaestroPrecedents.ps1`, `maestro-pr-analyzer.agent.{md,lock.yml}` (containerized `binlog-mcp`, comment-only diagnosis with copy-pasteable suggested diffs — zero AI code pushes), and `maestro-pr-dispatcher.yml` (serialized capped dispatcher, agent flaky rerequest execution, and post-rerun completion reporting).
- **PR 2 (Stage 3 — Follow-up Weekly History Curator):** Adds `maestro-history-curator.agent.{md,lock.yml}` to compare bot verdicts/suggestions against actual human merges/overrides and open ≤1 human-reviewed PR/week refining `.github/skills/maestro-pr-triage/`.
