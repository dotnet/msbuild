[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('advisor', 'analyzer')][string]$Kind,
    [string]$Repository = $(if ($env:MAESTRO_TARGET_REPO) { $env:MAESTRO_TARGET_REPO } elseif ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [Alias('ExpectedPrNumber')][string]$PrNumber = $env:PR_NUMBER,
    [string]$ExpectedSha = $env:EXPECTED_SHA,
    [string]$MaestroBaseSha = $env:MAESTRO_BASE_SHA,
    [string]$HeadRef = $env:HEAD_REF,
    [string]$BaseRef = $env:BASE_REF,
    [string]$Upstream = $env:UPSTREAM,
    [string]$AgentOutputPath = $(if ($env:AGENT_OUTPUT) { $env:AGENT_OUTPUT } else { '/tmp/gh-aw/agent_output.json' }),
    [string]$BranchesConfigPath = (Join-Path $PSScriptRoot '..' '..' 'maestro-branches.json'),
    [string]$AutomationMode = $(if ($env:AUTOMATION_MODE) { $env:AUTOMATION_MODE } else { 'live' }),
    [switch]$SkipLiveGitHubChecks,
    [switch]$AllowCrossRepoRulesetFallback,
    [switch]$IgnoreBlockingLabelsForReplay,
    [switch]$ForkTestMode
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Get-Field([object]$Obj, [string]$Name, [object]$Default = $null) {
    if ($null -eq $Obj) { return $Default }
    $p = $Obj.PSObject.Properties[$Name]
    if ($null -ne $p -and $null -ne $p.Value) { return $p.Value }
    return $Default
}

# Trusted pre-publication validator in safe-outputs.steps for both Advisor and Analyzer.
if ($AutomationMode -eq 'off') { throw "MAESTRO_AUTOMATION_MODE is off; aborting $Kind comment publication (fail closed)" }
if (-not (Test-Path -LiteralPath $AgentOutputPath)) { throw "Agent output file not found at '$AgentOutputPath' (fail closed)" }

$agentOut = Get-Content -LiteralPath $AgentOutputPath -Raw | ConvertFrom-Json
$allItems = @(Get-Field $agentOut 'items' @())
$commentItems = @($allItems | Where-Object { (Get-Field $_ 'type' '') -eq 'add_comment' })
$reviewCommentItems = @($allItems | Where-Object { (Get-Field $_ 'type' '') -eq 'create_pull_request_review_comment' })
if ($commentItems.Count -eq 0) {
    if ($reviewCommentItems.Count -gt 0) {
        throw 'create_pull_request_review_comment items without a validated add_comment are rejected (fail closed)'
    }
    Write-Output 'No add_comment output item present; nothing to validate.'
    exit 0
}
if ($commentItems.Count -gt 1) { throw "Expected at most 1 add_comment item, found $($commentItems.Count)" }

$c = $commentItems[0]
$data = Get-Field $c 'data'
if ($null -eq $data) { throw 'add_comment missing required structured data payload (fail closed)' }
$itemNum = [string](Get-Field $c 'item_number' '')

if ($Kind -eq 'advisor') {
    $targetPr = if (-not [string]::IsNullOrWhiteSpace($itemNum)) { $itemNum } else { $PrNumber }
    if ($targetPr -notmatch '^[1-9][0-9]*$') { throw "add_comment missing valid numeric target PR number: '$targetPr'" }
    if (-not [string]::IsNullOrWhiteSpace($PrNumber) -and $targetPr -ne $PrNumber) {
        throw "add_comment target PR #$targetPr does not match dispatched PR #$PrNumber (fail closed)"
    }
    $verdict = [string](Get-Field $data 'verdict' '')
    $headSha = [string](Get-Field $data 'head_sha' '')
    if ($verdict -notin @('CLEAR', 'HOLD')) { throw "Invalid verdict '$verdict'" }
    if ($headSha -notmatch '^[0-9a-f]{40}$') { throw "Invalid head_sha '$headSha'" }

    if (-not $SkipLiveGitHubChecks) {
        $cleanParams = @{ Repository = $Repository; PrNumber = $targetPr; BranchesConfigPath = $BranchesConfigPath }
        if ($AllowCrossRepoRulesetFallback) { $cleanParams.AllowCrossRepoRulesetFallback = $true }
        if ($IgnoreBlockingLabelsForReplay) { $cleanParams.IgnoreBlockingLabelsForReplay = $true }
        $live = (& (Join-Path $PSScriptRoot 'Test-MaestroCleanChecks.ps1') @cleanParams) | ConvertFrom-Json
        if ($live.head_sha -ne $headSha) {
            throw "PR #${targetPr} head moved since analysis (agent=$headSha vs live=$($live.head_sha)); aborting comment publication"
        }
        if ($verdict -eq 'CLEAR' -and $live.deterministic_verdict -ne 'CLEAR') {
            $reasons = ($live.holds | ForEach-Object { "$($_.hold_type): $($_.reason)" }) -join '; '
            throw "Blocked CLEAR verdict on PR #${targetPr}: deterministic hold check returned HOLD ($reasons)"
        }
        Write-Output "Advisor output validated: PR #${targetPr} @ $($headSha.Substring(0,8)) verdict=$verdict (deterministic=$($live.deterministic_verdict))."
    } else {
        Write-Output "Advisor output validated (offline): PR #${targetPr} @ $($headSha.Substring(0,8)) verdict=$verdict."
    }
    exit 0
}

# Analyzer validation
if (-not [string]::IsNullOrWhiteSpace($itemNum) -and -not [string]::IsNullOrWhiteSpace($PrNumber) -and $itemNum -ne $PrNumber) {
    throw "add_comment target PR #$itemNum does not match dispatched PR #$PrNumber (fail closed)"
}
$action = [string](Get-Field $data 'action' '')
if ($reviewCommentItems.Count -gt 0) {
    if ($action -ne 'suggest_fix') {
        throw "Inline review suggestions are only permitted when action is 'suggest_fix' (got '$action')"
    }
    foreach ($rc in $reviewCommentItems) {
        $rcNum = [string](Get-Field $rc 'item_number' '')
        if (-not [string]::IsNullOrWhiteSpace($rcNum) -and -not [string]::IsNullOrWhiteSpace($PrNumber) -and $rcNum -ne $PrNumber) {
            throw "Review comment target PR #$rcNum does not match dispatched PR #$PrNumber (fail closed)"
        }
    }
}
$expectedBaseSha = if (-not [string]::IsNullOrWhiteSpace($MaestroBaseSha)) { $MaestroBaseSha } else { $ExpectedSha }
$outBaseSha = [string](Get-Field $data 'maestro_base_sha' '')
if ($outBaseSha -notmatch '^[0-9a-f]{40}$') { throw "Invalid data.maestro_base_sha '$outBaseSha'" }
if (-not [string]::IsNullOrWhiteSpace($expectedBaseSha) -and $outBaseSha -ne $expectedBaseSha) {
    throw "Analyzer output maestro_base_sha '$outBaseSha' does not match dispatched input '$expectedBaseSha' (fail closed)"
}

$errHash = [string](Get-Field $data 'error_hash' '')
$logUrl  = [string](Get-Field $data 'failing_log_url' '')
if ($errHash -notmatch '^conflict:' -and $logUrl -notmatch '^https://dev\.azure\.com/dnceng-public/.+[?&]buildId=(\d+)') {
    throw "Non-conflict Analyzer output must include a valid dnceng-public failing_log_url with buildId (got '$logUrl')"
}

if (-not $SkipLiveGitHubChecks) {
    Import-Module (Join-Path $PSScriptRoot 'MaestroAutomationCommon.psm1') -Force
    $eligParams = @{
        Repository = $Repository; PrNumber = $PrNumber; ExpectedSha = $ExpectedSha
        MaestroBaseSha = $expectedBaseSha; HeadRef = $HeadRef; BaseRef = $BaseRef; Upstream = $Upstream
    }
    if ($ForkTestMode) { $eligParams.ForkTestMode = $true }
    $elig = Assert-MaestroPrEligible @eligParams

    if (-not $ForkTestMode) {
        $livePr = $elig.pr
        if ($errHash -match '^conflict:') {
            if ((Get-Field $livePr 'mergeable_state' '') -ne 'dirty' -and (Get-Field $livePr 'mergeable') -ne $false) {
                throw "PR #${PrNumber} is no longer conflicting (mergeable_state=$(Get-Field $livePr 'mergeable_state' '')); aborting stale conflict diagnosis"
            }
        } else {
            $null = $logUrl -match '[?&]buildId=(\d+)'; $diagBid = $Matches[1]
            $msPr = Get-MaestroLatestCheckRun -Repository $Repository -HeadSha $ExpectedSha -CheckName 'msbuild-pr'
            if ($null -eq $msPr -or $msPr.status -ne 'completed' -or $msPr.conclusion -notin @('failure', 'timed_out')) {
                $st = if ($msPr) { "$($msPr.status)/$($msPr.conclusion)" } else { 'missing' }
                throw "Latest msbuild-pr check on PR #${PrNumber} @ $ExpectedSha is no longer a completed failure ($st); aborting stale diagnosis"
            }
            if ([string]$msPr.details_url -notmatch 'buildId=(\d+)') {
                throw "Could not extract AzDO buildId from latest msbuild-pr check on PR #${PrNumber} (fail closed)"
            }
            $latestBid = $Matches[1]
            if ($diagBid -ne $latestBid) { throw "Diagnosed AzDO build $diagBid is superseded by newer msbuild-pr build $latestBid; aborting stale diagnosis" }
            [void](Test-AzdoBuildFreshness -BuildId $latestBid -ExpectedHeadSha $ExpectedSha -ExpectedMergeCommitSha ([string](Get-Field $livePr 'merge_commit_sha' '')) -PrNumber $PrNumber)
        }
    }
}

$shaDisplay = if (-not [string]::IsNullOrWhiteSpace($ExpectedSha)) { $ExpectedSha } else { $outBaseSha }
Write-Output "Analyzer output validated: PR #${PrNumber} @ $($shaDisplay.Substring(0, [Math]::Min(8, $shaDisplay.Length))) action=$(Get-Field $data 'action' '')."
exit 0
