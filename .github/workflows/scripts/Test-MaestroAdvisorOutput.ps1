[CmdletBinding()]
param(
    [string]$Repository = $(if ($env:MAESTRO_TARGET_REPO) { $env:MAESTRO_TARGET_REPO } elseif ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$ExpectedPrNumber = $env:PR_NUMBER,
    [string]$AgentOutputPath = $(if ($env:AGENT_OUTPUT) { $env:AGENT_OUTPUT } else { '/tmp/gh-aw/agent_output.json' }),
    [string]$BranchesConfigPath = (Join-Path $PSScriptRoot '..' '..' 'maestro-branches.json'),
    [string]$AutomationMode = $(if ($env:AUTOMATION_MODE) { $env:AUTOMATION_MODE } else { 'live' }),
    [switch]$SkipLiveGitHubChecks,
    [switch]$AllowCrossRepoRulesetFallback,
    [switch]$IgnoreBlockingLabelsForReplay
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

# Trusted pre-publication validator in safe-outputs.steps: guarantees the agent CANNOT override a deterministic HOLD,
# publish while automation is off, target a different PR than dispatched, or publish for a moved HEAD SHA.
if ($AutomationMode -eq 'off') {
    throw 'MAESTRO_AUTOMATION_MODE is off; aborting Advisor comment publication (fail closed)'
}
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
$prNum = if ($c.PSObject.Properties['item_number'] -and -not [string]::IsNullOrWhiteSpace([string]$c.item_number)) {
    [string]$c.item_number
} else {
    $ExpectedPrNumber
}
if ($prNum -notmatch '^[1-9][0-9]*$') {
    throw "add_comment missing valid numeric target PR number: '$prNum'"
}
if (-not [string]::IsNullOrWhiteSpace($ExpectedPrNumber) -and $prNum -ne $ExpectedPrNumber) {
    throw "add_comment target PR #$prNum does not match dispatched PR #$ExpectedPrNumber (fail closed)"
}
if (-not $c.PSObject.Properties['data'] -or $null -eq $c.data) {
    throw 'add_comment missing required structured data payload (fail closed)'
}
$verdict = [string]$c.data.verdict
$headSha = [string]$c.data.head_sha
if ($verdict -notin @('CLEAR', 'HOLD')) { throw "Invalid verdict '$verdict'" }
if ($headSha -notmatch '^[0-9a-f]{40}$') { throw "Invalid head_sha '$headSha'" }

if (-not $SkipLiveGitHubChecks) {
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
} else {
    Write-Output "Advisor output validated (offline): PR #${prNum} @ $($headSha.Substring(0,8)) verdict=$verdict."
}
exit 0
