---
description: "Shared Copilot PAT-pool auth, model overrides, threat-detection sync, and PAT pre-validation for Maestro workflows"

imports:
  - uses: pat_pool.md
    with:
      environment: copilot-pat-pool

model: ${{ vars.GH_AW_MODEL_AGENT_COPILOT || vars.GH_AW_DEFAULT_MODEL_COPILOT || 'gpt-6.1-sol' }}

engine:
  id: copilot
  concurrency:
    group: "gh-aw-copilot-${{ github.workflow }}-${{ inputs.pr_number || github.run_id }}"
  env: &copilot-pool-auth
    COPILOT_PROVIDER_WIRE_API: ${{ startsWith(vars.GH_AW_MODEL_AGENT_COPILOT || vars.GH_AW_DEFAULT_MODEL_COPILOT || 'gpt-6.1-sol', 'gpt-6') && 'responses' || '' }}
    COPILOT_GITHUB_TOKEN: |
      ${{ case(
        needs.pat_pool.outputs.pat_number == '0', secrets.COPILOT_PAT_0,
        needs.pat_pool.outputs.pat_number == '1', secrets.COPILOT_PAT_1,
        needs.pat_pool.outputs.pat_number == '2', secrets.COPILOT_PAT_2,
        needs.pat_pool.outputs.pat_number == '3', secrets.COPILOT_PAT_3,
        needs.pat_pool.outputs.pat_number == '4', secrets.COPILOT_PAT_4,
        needs.pat_pool.outputs.pat_number == '5', secrets.COPILOT_PAT_5,
        needs.pat_pool.outputs.pat_number == '6', secrets.COPILOT_PAT_6,
        needs.pat_pool.outputs.pat_number == '7', secrets.COPILOT_PAT_7,
        needs.pat_pool.outputs.pat_number == '8', secrets.COPILOT_PAT_8,
        needs.pat_pool.outputs.pat_number == '9', secrets.COPILOT_PAT_9,
        'NO COPILOT PAT AVAILABLE')
      }}

safe-outputs:
  threat-detection:
    engine:
      id: copilot
      model: ${{ vars.GH_AW_MODEL_DETECTION_COPILOT || vars.GH_AW_DEFAULT_MODEL_COPILOT || 'gpt-6.1-sol' }}
      env:
        <<: *copilot-pool-auth
        COPILOT_PROVIDER_WIRE_API: ${{ startsWith(vars.GH_AW_MODEL_DETECTION_COPILOT || vars.GH_AW_DEFAULT_MODEL_COPILOT || 'gpt-6.1-sol', 'gpt-6') && 'responses' || '' }}

jobs:
  validate_copilot_pat:
    needs: [pat_pool]
    runs-on: ubuntu-slim
    environment: copilot-pat-pool
    permissions:
      contents: read
    steps:
      - name: Setup Scripts
        uses: github/gh-aw-actions/setup@b907753c079ddd7d6829a0d8c24e02e818b4b45f # v1.4.0
        with:
          destination: ${{ runner.temp }}/gh-aw/actions
          job-name: ${{ github.job }}
      - name: Validate selected Copilot PAT
        shell: bash
        env:
          <<: *copilot-pool-auth
          COPILOT_PAT_NUMBER: ${{ needs.pat_pool.outputs.pat_number }}
        run: |
          case "${COPILOT_PAT_NUMBER}" in
            [0-9]) ;;
            *) echo "::error::No Copilot PAT selected from copilot-pat-pool."; exit 1 ;;
          esac
          [[ "$COPILOT_GITHUB_TOKEN" =~ [^[:space:]] ]] || { echo "::error::Selected Copilot PAT is empty."; exit 1; }
          bash "${RUNNER_TEMP}/gh-aw/actions/check_oauth_tokens.sh"
  agent:
    needs: [validate_copilot_pat]
    if: needs.validate_copilot_pat.result == 'success'
  detection:
    needs: [validate_copilot_pat]
    if: >-
      needs.validate_copilot_pat.result == 'success' &&
      (needs.agent.outputs.output_types != '' || needs.agent.outputs.has_patch == 'true')
---
