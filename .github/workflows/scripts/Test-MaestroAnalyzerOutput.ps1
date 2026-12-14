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

# Shadow mode must never mutate the live ledger: strip ledger_append / ledger_request_compaction before Process Safe Outputs runs.
if ($AutomationMode -eq 'shadow' -and -not $ForkTestMode) {
    $nonLedger = @($items | Where-Object { $_.type -notin @('ledger_append', 'ledger_request_compaction') })
    if ($nonLedger.Count -ne $items.Count) {
        $stripped = $items.Count - $nonLedger.Count
        $agentOut.items = $nonLedger
        $agentOut | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $AgentOutputPath -Encoding utf8
        $items = $nonLedger
        Write-Output "Shadow mode: stripped $stripped ledger mutation item(s) so live ledger remains untouched."
    }
}

$commentItems = @($items | Where-Object { $_.type -eq 'add_comment' })
if ($commentItems.Count -eq 0) {
    $ledgerItems = @($items | Where-Object { $_.type -in @('ledger_append', 'ledger_request_compaction') })
    if ($ledgerItems.Count -gt 0) {
        throw 'Ledger mutation item(s) without a validated add_comment are rejected (fail closed)'
    }
    Write-Output 'No add_comment or ledger output items present; nothing to validate.'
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

$errHash = if ($c.data.PSObject.Properties['error_hash']) { [string]$c.data.error_hash } else { '' }
$logUrl  = if ($c.data.PSObject.Properties['failing_log_url']) { [string]$c.data.failing_log_url } else { '' }
# Require a parseable AzDO buildId in failing_log_url for every non-conflict diagnosis (prevents bypassing build binding).
if ($errHash -notmatch '^conflict:' -and $logUrl -notmatch '^https://dev\.azure\.com/dnceng-public/.+[?&]buildId=(\d+)') {
    throw "Non-conflict Analyzer output must include a valid dnceng-public failing_log_url with buildId (got '$logUrl')"
}

if (-not $SkipLiveGitHubChecks) {
    Import-Module (Join-Path $PSScriptRoot 'MaestroAutomationCommon.psm1') -Force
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

    # Verify the diagnosed merge SHA (or merge conflict state) is still current so base advances during analysis cannot publish stale diagnoses.
    if (-not $ForkTestMode) {
        $livePr = Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$PrNumber"
        if ($errHash -match '^conflict:') {
            if ($livePr.mergeable_state -ne 'dirty' -and $livePr.mergeable -ne $false) {
                throw "PR #${PrNumber} is no longer conflicting (mergeable_state=$($livePr.mergeable_state)); aborting stale conflict diagnosis"
            }
        } else {
            # Verify the diagnosed build is still the LATEST completed failing msbuild-pr check (blocks obsolete diagnoses after a green rerun!).
            $null = $logUrl -match '[?&]buildId=(\d+)'
            $diagBid = $Matches[1]
            $checks = @((Invoke-GhApiJson -Endpoint "repos/$Repository/commits/$ExpectedSha/check-runs?per_page=100").check_runs)
            $msPr = $checks | Where-Object { $_.name -eq 'msbuild-pr' -and ($_.app.slug -eq 'azure-pipelines' -or $_.app.id -eq 9426) } | Sort-Object completed_at -Descending | Select-Object -First 1
            if ($null -eq $msPr -or $msPr.status -ne 'completed' -or $msPr.conclusion -notin @('failure', 'timed_out')) {
                $st = if ($msPr) { "$($msPr.status)/$($msPr.conclusion)" } else { 'missing' }
                throw "Latest msbuild-pr check on PR #${PrNumber} @ $ExpectedSha is no longer a completed failure ($st); aborting stale diagnosis"
            }
            if ($msPr.details_url -notmatch 'buildId=(\d+)') {
                throw "Could not extract AzDO buildId from latest msbuild-pr check on PR #${PrNumber} (fail closed)"
            }
            $latestBid = $Matches[1]
            if ($diagBid -ne $latestBid) {
                throw "Diagnosed AzDO build $diagBid is superseded by newer msbuild-pr build $latestBid; aborting stale diagnosis"
            }
            $adoBuild = Invoke-RestMethod -Uri "https://dev.azure.com/dnceng-public/public/_apis/build/builds/${latestBid}?api-version=7.1" -TimeoutSec 20
            if ([string]::IsNullOrWhiteSpace([string]$adoBuild.triggerInfo.'pr.sourceSha') -or $adoBuild.triggerInfo.'pr.sourceSha' -ne $ExpectedSha) {
                throw "AzDO build $latestBid pr.sourceSha mismatch (fail closed)"
            }
            if ([string]::IsNullOrWhiteSpace([string]$livePr.merge_commit_sha) -or [string]::IsNullOrWhiteSpace([string]$adoBuild.sourceVersion) -or $adoBuild.sourceVersion -ne $livePr.merge_commit_sha) {
                throw "Base advanced during analysis: AzDO build $latestBid sourceVersion='$($adoBuild.sourceVersion)' != live merge_commit_sha='$($livePr.merge_commit_sha)' (fail closed)"
            }
        }
    }
}

Write-Output "Analyzer output validated: PR #${PrNumber} @ $($ExpectedSha.Substring(0, [Math]::Min(8, $ExpectedSha.Length))) action=$($c.data.action)."
exit 0
