[CmdletBinding()]
param(
    [string]$Repository = $(if ($env:MAESTRO_TARGET_REPO) { $env:MAESTRO_TARGET_REPO } elseif ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$AgentOutputPath = $(if ($env:AGENT_OUTPUT) { $env:AGENT_OUTPUT } else { '/tmp/gh-aw/agent_output.json' }),
    [string]$BranchesConfigPath = (Join-Path $PSScriptRoot '..' '..' 'maestro-branches.json'),
    [switch]$AllowCrossRepoRulesetFallback,
    [switch]$IgnoreBlockingLabelsForReplay
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

# Trusted pre-publication validator in safe-outputs.steps: guarantees the agent CANNOT override a deterministic HOLD
# or publish a CLEAR verdict for a moved HEAD SHA or non-Maestro PR.
if (-not (Test-Path -LiteralPath $AgentOutputPath)) {
    throw "Agent output file not found at '$AgentOutputPath' (fail closed)"
}

$agentOut = Get-Content -LiteralPath $AgentOutputPath -Raw | ConvertFrom-Json
$items = if ($agentOut.PSObject.Properties['items']) { @($agentOut.items) } else { @() }
$commentItems = @($items | Where-Object { $_.type -eq 'add_comment' })
if ($commentItems.Count -eq 0) {
    Write-Output 'No add_comment output item present; nothing to validate.'
    exit 0
}
if ($commentItems.Count -gt 1) {
    throw "Expected at most 1 add_comment item, found $($commentItems.Count)"
}

$c = $commentItems[0]
$prNum = if ($c.PSObject.Properties['item_number']) { [string]$c.item_number } else { '' }
if ($prNum -notmatch '^[1-9][0-9]*$') {
    throw "add_comment missing valid numeric item_number: '$prNum'"
}
if (-not $c.PSObject.Properties['data'] -or $null -eq $c.data) {
    throw 'add_comment missing required structured data payload (fail closed)'
}
$verdict = [string]$c.data.verdict
$headSha = [string]$c.data.head_sha
if ($verdict -notin @('CLEAR', 'HOLD')) { throw "Invalid verdict '$verdict'" }
if ($headSha -notmatch '^[0-9a-f]{40}$') { throw "Invalid head_sha '$headSha'" }

# Re-run deterministic checks against live GitHub API for this exact PR.
$cleanParams = @{
    Repository         = $Repository
    PrNumber           = $prNum
    BranchesConfigPath = $BranchesConfigPath
}
if ($AllowCrossRepoRulesetFallback) { $cleanParams.AllowCrossRepoRulesetFallback = $true }
if ($IgnoreBlockingLabelsForReplay) { $cleanParams.IgnoreBlockingLabelsForReplay = $true }

$cleanScript = Join-Path $PSScriptRoot 'Test-MaestroCleanChecks.ps1'
$live = (& $cleanScript @cleanParams) | ConvertFrom-Json

if ($live.head_sha -ne $headSha) {
    throw "PR #${prNum} head moved since analysis (agent=$headSha vs live=$($live.head_sha)); aborting comment publication"
}
if ($verdict -eq 'CLEAR' -and $live.deterministic_verdict -ne 'CLEAR') {
    $reasons = ($live.holds | ForEach-Object { "$($_.hold_type): $($_.reason)" }) -join '; '
    throw "Blocked CLEAR verdict on PR #${prNum}: deterministic hold check returned HOLD ($reasons)"
}

Write-Output "Advisor output validated: PR #${prNum} @ $($headSha.Substring(0,8)) verdict=$verdict (deterministic=$($live.deterministic_verdict))."
exit 0
