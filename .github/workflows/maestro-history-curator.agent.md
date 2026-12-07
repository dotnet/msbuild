---
name: "Maestro Resolution History Curator"
description: "Weekly workflow that inspects Maestro PRs merged or closed in the past 7 days where humans intervened or applied do-not-merge, and proposes concise updates to .github/skills/maestro-pr-triage/ via a human-reviewed PR."

on:
  schedule: weekly on monday
  workflow_dispatch:
  permissions: {}

if: ${{ github.event_name == 'workflow_dispatch' || !github.event.repository.fork }}

permissions:
  contents: read
  pull-requests: read
  issues: read
  checks: read
  copilot-requests: none

network:
  allowed:
    - defaults
    - dotnet
    - dev.azure.com

tools:
  edit:
  bash: ["git", "gh", "jq", "sqlite3", "cat", "grep", "head", "tail", "ls"]
  github:
    mode: gh-proxy
    toolsets: [repos, pull_requests, issues]

safe-outputs:
  github-token: ${{ secrets.GITHUB_TOKEN }}
  require-agent-success: true
  report-failure-as-issue: false
  allowed-domains: [default-safe-outputs, dev.azure.com, learn.microsoft.com]
  create-pull-request:
    title-prefix: "[Maestro History] "
    labels: ["Area: Documentation"]
    draft: false
    base-branch: main
    max: 1
    auto-close-issue: false
    allowed-files:
      - ".github/skills/maestro-pr-triage/**"
    excluded-files:
      - ".github/workflows/**"
    protected-files: allowed
  noop:
    report-as-issue: false

timeout-minutes: 30
max-ai-credits: 1000
max-daily-ai-credits: 3000

imports:
  - shared/maestro-ledger.md
  - shared/maestro-copilot-auth.md
environment: copilot-pat-pool
---

# Maestro Resolution History Curator (Weekly)

You curate `.github/skills/maestro-pr-triage/` so future Maestro triage and remediation runs always have accurate, up-to-date historical context.

## Instructions

1. Query `dotnet-maestro[bot]` pull requests updated, merged, or closed in the **past 7 days** in `dotnet/msbuild`.
2. Identify PRs where:
   - a human pushed substantive fix commit(s) (excluding plain `VersionPrefix` bumps or trivial branch merges), OR
   - a PR received `do-not-merge` / `CHANGES_REQUESTED` / was closed unmerged with an explicit reason, OR
   - a human modified or reverted an automated fix commit.
3. Compare against `.github/skills/maestro-pr-triage/references/case-catalog.jsonl` and `references/historical-resolutions.md`.
4. If there are **no** new patterns or cases worth recording, call `noop` and stop.
5. Otherwise, append concise verified entries to `case-catalog.jsonl` (strictly matching its JSONL schema, marking any obsolete entries with `superseded_by`), refine `historical-resolutions.md` or `SKILL.md` only if a genuinely new recurring pattern or anti-pattern emerged, and open **at most 1** ready-for-review PR via `create_pull_request` citing every source PR URL.
