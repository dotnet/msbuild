---
description: "Shared Copilot PAT-pool auth and model defaults for Maestro workflows"

imports:
  - uses: pat_pool.md
    with:
      environment: copilot-pat-pool

model: ${{ vars.GH_AW_MODEL_AGENT_COPILOT || vars.GH_AW_DEFAULT_MODEL_COPILOT || 'gpt-6.1-sol' }}

engine:
  id: copilot
  concurrency:
    group: "gh-aw-copilot-${{ github.workflow }}-${{ inputs.pr_number || github.run_id }}"
  env:
    COPILOT_PROVIDER_WIRE_API: ${{ startsWith(vars.GH_AW_MODEL_AGENT_COPILOT || vars.GH_AW_DEFAULT_MODEL_COPILOT || 'gpt-6.1-sol', 'gpt-6') && 'responses' || '' }}
    COPILOT_GITHUB_TOKEN: "${{ case(needs.pat_pool.outputs.pat_number == '0', secrets.COPILOT_PAT_0, needs.pat_pool.outputs.pat_number == '1', secrets.COPILOT_PAT_1, needs.pat_pool.outputs.pat_number == '2', secrets.COPILOT_PAT_2, needs.pat_pool.outputs.pat_number == '3', secrets.COPILOT_PAT_3, needs.pat_pool.outputs.pat_number == '4', secrets.COPILOT_PAT_4, needs.pat_pool.outputs.pat_number == '5', secrets.COPILOT_PAT_5, needs.pat_pool.outputs.pat_number == '6', secrets.COPILOT_PAT_6, needs.pat_pool.outputs.pat_number == '7', secrets.COPILOT_PAT_7, needs.pat_pool.outputs.pat_number == '8', secrets.COPILOT_PAT_8, needs.pat_pool.outputs.pat_number == '9', secrets.COPILOT_PAT_9, 'NO COPILOT PAT AVAILABLE') }}"
---
