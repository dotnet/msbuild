[CmdletBinding()]
param(
    [string]$Repository = $(if ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$PrNumber = $env:PR_NUMBER,
    [string]$ExpectedSha = $env:EXPECTED_SHA,
    [string]$MaestroBaseSha = $env:MAESTRO_BASE_SHA,
    [string]$HeadRef = $env:HEAD_REF,
    [string]$BaseRef = $env:BASE_REF,
    [string]$Upstream = $env:UPSTREAM,
    [string]$AgentOutputPath = $(if ($env:AGENT_OUTPUT) { $env:AGENT_OUTPUT } else { '/tmp/gh-aw/agent_output.json' }),
    [string]$AutomationMode = $(if ($env:AUTOMATION_MODE) { $env:AUTOMATION_MODE } else { 'live' }),
    [switch]$SkipLiveGitHubChecks,
    [switch]$ForkTestMode
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

# Trusted pre-publication validator in safe-outputs.steps: guarantees the Analyzer cannot publish a stale
# diagnosis/diff after the PR head moved, acquired a blocking label, or automation was turned off mid-run.
if ($AutomationMode -eq 'off') {
    throw 'MAESTRO_AUTOMATION_MODE is off; aborting Analyzer comment publication (fail closed)'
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
if (-not $c.PSObject.Properties['data'] -or $null -eq $c.data) {
    throw 'add_comment missing required structured data payload (fail closed)'
}

$expectedBaseSha = if (-not [string]::IsNullOrWhiteSpace($MaestroBaseSha)) { $MaestroBaseSha } else { $ExpectedSha }
$outBaseSha = [string]$c.data.maestro_base_sha
if ($outBaseSha -notmatch '^[0-9a-f]{40}$') {
    throw "Invalid data.maestro_base_sha '$outBaseSha'"
}
if (-not [string]::IsNullOrWhiteSpace($expectedBaseSha) -and $outBaseSha -ne $expectedBaseSha) {
    throw "Analyzer output maestro_base_sha '$outBaseSha' does not match dispatched input '$expectedBaseSha' (fail closed)"
}

if (-not $SkipLiveGitHubChecks) {
    $eligScript = Join-Path $PSScriptRoot 'Test-MaestroPrEligible.ps1'
    $eligParams = @{
        Repository     = $Repository
        PrNumber       = $PrNumber
        ExpectedSha    = $ExpectedSha
        MaestroBaseSha = $expectedBaseSha
        HeadRef        = $HeadRef
        BaseRef        = $BaseRef
        Upstream       = $Upstream
    }
    if ($ForkTestMode) { $eligParams.ForkTestMode = $true }
    & $eligScript @eligParams | Out-Null
}

Write-Output "Analyzer output validated: PR #${PrNumber} @ $($ExpectedSha.Substring(0, [Math]::Min(8, $ExpectedSha.Length))) action=$($c.data.action)."
exit 0
