---
description: "Shared typed anti-injection knowledge ledger for Maestro PR triage and remediation workflows"

tools:
  ledger:
    maestro-resolutions:
      type: table
      key: record_key
      schema:
        type: object
        required: [record_key, pr_number, base_branch, upstream_repo, head_sha, action, category, timestamp]
        additionalProperties: false
        properties:
          record_key: { type: string }
          pr_number: { type: integer }
          base_branch: { type: string }
          upstream_repo: { type: string }
          head_sha: { type: string }
          error_hash: { type: string }
          category: { type: string, enum: [A, B, C, D, E, F, G, H, I, HOLD, CLEAN] }
          action: { type: string, enum: [ready_labeled, hold_flagged, fix_suggested, flaky_rerequested, fix_pushed, escalated, curated] }
          blocking_ref: { type: string }
          proof_urls:
            type: array
            items: { type: string }
          timestamp: { type: string }
      compaction:
        schedule: weekly
        min-segments: 32
        max-segments: 128
---
