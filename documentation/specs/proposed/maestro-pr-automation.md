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
| Clean merge, zero human commits (`main`: 276, `vs*`: 31) | 307 | 41.4% | **PR 1 — Readiness & Hold Advisor** (`maestro-ai-ready` or `HOLD`) |
| Servicing `VersionPrefix` bump only (+ optional base merge) | 258 | 34.8% | **PR 2 — Deterministic Tier 1 Bumper** (zero LLM) |
| Base branch merge / conflict sync only | 37 | 5.0% | **PR 3 — Conflict diagnosis & escalation** |
| Substantive manual fix commit(s), merged (92 PRs all-time) | 51 | 6.9% | **PR 3 — History-Backed Tier 2 AI Fixer** + `binlog-mcp` |
| Closed unmerged (strategic holds, reverts, retired branches, VMR bugs) | 80 | 10.8% | **PR 1 — Deterministic + Semantic Hold Advisor** |
| Open at snapshot (3 labeled `do-not-merge`: `#15720`, `#15525`, `#15442`) | 9 | 1.2% | Replay & shadow-mode testbed |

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
    subgraph PR1["PR 1 (This PR — Comment-Only Live Mode, Zero Apps/Labels)"]
        A["maestro-pr-advisor.agent.md<br/>hourly + workflow_dispatch<br/>• on.steps zero-LLM candidate gate (per-SHA comment dedupe)<br/>• Test-MaestroCleanChecks.ps1 (7 deterministic holds)<br/>• Semantic hold agent (MEMBER/OWNER PRs only)<br/>• Shared auth: validate_copilot_pat + model overrides<br/>• Live comments on dotnet/msbuild (staged on forks or mode=shadow)"]
        A -->|CLEAR| R["Concise status comment<br/>(no ping; human approves)"]
        A -->|HOLD| H["Proof-linked hold comment<br/>tagging only @dotnet/kitten"]
    end

    subgraph PR2["PR 2 — Deterministic Tier 1"]
        T1["maestro-tier1-version-bump.yml<br/>• msbuild-maestro-fixer App (contents:write ONLY)<br/>• refs/heads/darc-* push ruleset<br/>• Byte-exact VersionPrefix bump (vs17.14/18.0/18.9)"]
    end

    subgraph PR3["PR 3 — History-Backed Tier 2 Fixer & Dispatcher"]
        D["maestro-pr-dispatcher.yml<br/>(serialized sweep, Activity API provenance,<br/>normalized error_hash, 2-attempt & 14d caps)"]
        F["maestro-pr-fixer.agent.md<br/>• binlog-mcp over hardened AzDO .binlog zips<br/>• case-catalog.jsonl + tools.ledger<br/>• safe-outputs.steps Test-MaestroFixDiff.ps1 gate<br/>• mentions: false (silent pre-CI analysis)"]
        Rep["Deterministic Reporter<br/>• Wakes on msbuild-pr == success<br/>• Tags @dotnet/kitten with regex-validated links<br/>• Human approval always required"]
        D --> F --> Rep
    end
```

### Key Security & `gh-aw` v1.4.0 Invariants
1. **Zero bot approval:** `msbuild-maestro-fixer` (PR 2+) has `contents: write`, `pull_requests: read`, `metadata: read` — zero `pull_requests: write`.
2. **Server-audited provenance:** Uses GitHub Repository Activity API (`refs/heads/darc-*`, unbroken chain from last `branch_creation` to `head.sha`) rather than forgeable unsigned git commit metadata; backed by a `refs/heads/darc-*` ruleset in PR 2+.
3. **Reused from `dotnet/arcade#17828` & `build-failure-analysis`:** `shared/maestro-copilot-auth.md` (repo-variable model overrides, GPT-6 Responses wire API, synced `threat-detection.engine`, `validate_copilot_pat` pre-job), dual-SHA staleness checks (`pr.sourceSha` + `merge_commit_sha`), `hide-older-comments: true`, and (in PR 3) containerized `binlog-mcp` (`mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-binlog-mcp-amd64`, `/data/binlogs:ro`) with `dotnet/arcade#17670` ZIP64 archive hardening.
4. **Comment-only Stage 1 (actions deferred to Stage 2):** On `dotnet/msbuild`, PR 1 posts 1 deduped comment per `(PR, head_sha)` directly on the PR (`hide-older-comments: true`, tagging only `@dotnet/kitten` on holds; zero labels, zero pushes, zero approvals). Kill switch `MAESTRO_AUTOMATION_MODE=off` or `shadow` remains available; fork runs automatically stay `staged: true`.
5. **No premature `@dotnet/kitten` pings (PR 3):** Workflow B sets `mentions: false`; only the deterministic Reporter tags `@dotnet/kitten` after `msbuild-pr` completes, with zero re-posted LLM prose.

---

## 4. Incremental Delivery Plan (Follow-Up PRs)

- **PR 1 (current — `#15779`, Stage 1 Comment-Only):** Curated historical knowledge base (`.github/maestro-branches.json`, `.github/skills/maestro-pr-triage/`), `shared/maestro-copilot-auth.md`, `Test-MaestroCleanChecks.ps1` + tests, and comment-only live `maestro-pr-advisor.agent.{md,lock.yml}` (tagging only `@dotnet/kitten` on holds). Requires **zero GitHub Apps, labels, or ruleset changes** before merge.
- **PR 2 (Stage 2 — Actions: Labels + Deterministic Tier 1 Version Bumper):** Admin creates `msbuild-maestro-fixer` App (`maestro-fixer` environment) + `refs/heads/darc-*` ruleset + `maestro-ai-*` labels; adds label actions, `Invoke-MaestroVersionBump.ps1`, and `maestro-tier1-version-bump.yml`.
- **PR 3 (History-backed Tier 2 Fixer, `binlog-mcp` & serialized Dispatcher):** Adds `Get-MaestroPrFailures.ps1`, `Find-MaestroPrecedents.ps1`, `Test-MaestroFixDiff.ps1`, `shared/maestro-ledger.md` (+ `agentics-maintenance.yml` compaction), `maestro-pr-fixer.agent.{md,lock.yml}`, and `maestro-pr-dispatcher.yml` (starts with `MAESTRO_TIER2_PUSH=false`, flipped to `true` after shadow validation).
- **PR 4 (Weekly history curation):** Adds `maestro-history-curator.agent.{md,lock.yml}` to keep `.github/skills/maestro-pr-triage/` current via weekly human-reviewed PRs (since `dreaming.agent.md` excludes `dotnet-maestro[bot]`).
