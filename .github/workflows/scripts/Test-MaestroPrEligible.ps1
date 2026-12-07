[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Advisor', 'Fixer')]
    [string]$Role,

    [string]$Repository = $(if ($env:MAESTRO_TARGET_REPO) { $env:MAESTRO_TARGET_REPO } elseif ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$PrNumber = $env:PR_NUMBER,
    [string]$ExpectedSha = $env:EXPECTED_SHA,
    [string]$HeadRef = $env:HEAD_REF,
    [string]$BaseRef = $env:BASE_REF,
    [string]$MaestroBaseSha = $env:MAESTRO_BASE_SHA,
    [string]$Upstream = $env:UPSTREAM,
    [string]$FixerActorLogin = 'msbuild-maestro-fixer[bot]',
    [switch]$IgnoreBlockingLabelsForReplay
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Import-Module (Join-Path $PSScriptRoot 'MaestroAutomationCommon.psm1') -Force

# 1. Strict regex validation of ALL untrusted dispatch inputs before any API or git usage.
Test-MaestroInputFormat -Repository $Repository -PrNumber $PrNumber -Sha $ExpectedSha -HeadRef $HeadRef -BaseRef $BaseRef
if ($Role -eq 'Fixer') {
    if (-not [string]::IsNullOrWhiteSpace($MaestroBaseSha)) {
        Test-MaestroInputFormat -Repository $Repository -Sha $MaestroBaseSha
    }
    if (-not [string]::IsNullOrWhiteSpace($Upstream)) {
        Test-MaestroInputFormat -Repository $Repository -Upstream $Upstream
    }
}

# 2. Fetch live PR state and confirm every input matches reality.
$pr = Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$PrNumber"
if ($null -eq $pr) {
    throw "Could not retrieve PR #$PrNumber from $Repository"
}

if ($pr.state -ne 'open') {
    throw "PR #$PrNumber is not open (state=$($pr.state))"
}
if ($pr.draft -eq $true) {
    throw "PR #$PrNumber is a draft"
}
if ($pr.user.login -ne 'dotnet-maestro[bot]') {
    throw "PR #$PrNumber author is '$($pr.user.login)', expected 'dotnet-maestro[bot]'"
}
if ($null -eq $pr.head.repo -or $pr.head.repo.full_name -ne $Repository) {
    throw "PR #$PrNumber head repo is '$($pr.head.repo.full_name)', expected same-repo '$Repository'"
}
if ($pr.head.ref -ne $HeadRef) {
    throw "PR #$PrNumber head.ref mismatch: live='$($pr.head.ref)' vs input='$HeadRef'"
}
if ($pr.base.ref -ne $BaseRef) {
    throw "PR #$PrNumber base.ref mismatch: live='$($pr.base.ref)' vs input='$BaseRef'"
}
if ($pr.head.sha -ne $ExpectedSha) {
    throw "PR #$PrNumber head.sha moved: live='$($pr.head.sha)' vs expected='$ExpectedSha'"
}
if ($pr.title -notmatch '^\[.+\] (Update dependencies from |Source code updates from dotnet/dotnet)') {
    throw "PR #$PrNumber title does not match Maestro dependency/codeflow pattern: '$($pr.title)'"
}

if ($Role -eq 'Fixer' -and -not [string]::IsNullOrWhiteSpace($Upstream)) {
    $liveUpstream = Get-MaestroUpstreamFromTitle -Title $pr.title
    if ($liveUpstream -ne $Upstream.ToLowerInvariant()) {
        throw "PR #$PrNumber upstream mismatch: live='$liveUpstream' vs input='$Upstream'"
    }
}

# 3. Blocking labels & review state check.
$labels = @($pr.labels | ForEach-Object { $_.name })
$hardStopLabels = @('do-not-merge', 'blocked', 'merge-when-branch-open')
if ($Role -eq 'Fixer') {
    $hardStopLabels += 'maestro-ai-escalated'
}
if (-not $IgnoreBlockingLabelsForReplay) {
    $matchedBlocking = @($labels | Where-Object { $_ -in $hardStopLabels })
    if ($matchedBlocking.Count -gt 0) {
        throw "PR #$PrNumber has blocking label(s): $($matchedBlocking -join ', ')"
    }
}

$reviews = @(Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$PrNumber/reviews?per_page=100")
# Evaluate latest non-comment review state per reviewer.
$latestByUser = @{}
foreach ($r in $reviews) {
    if ($r.state -in @('APPROVED', 'CHANGES_REQUESTED', 'DISMISSED')) {
        $latestByUser[$r.user.login] = $r.state
    }
}
if (-not $IgnoreBlockingLabelsForReplay) {
    $blockingReviewers = @($latestByUser.GetEnumerator() | Where-Object { $_.Value -eq 'CHANGES_REQUESTED' } | ForEach-Object { $_.Key })
    if ($blockingReviewers.Count -gt 0) {
        throw "PR #$PrNumber has active CHANGES_REQUESTED review(s) from: $($blockingReviewers -join ', ')"
    }
}

# For Advisor, skip PRs that already satisfy required human approvals.
if ($Role -eq 'Advisor' -and -not $IgnoreBlockingLabelsForReplay) {
    $approvalCount = @($latestByUser.GetEnumerator() | Where-Object { $_.Value -eq 'APPROVED' }).Count
    $needed = if ($BaseRef -eq 'main') { 1 } else { 2 }
    if ($approvalCount -ge $needed) {
        throw "PR #$PrNumber already has $approvalCount/$needed approval(s); Advisor skipped"
    }
}

# 4. Server-audited Repository Activity API provenance check.
$prov = Get-MaestroBranchProvenance -Repository $Repository -HeadRef $HeadRef -ExpectedHeadSha $ExpectedSha -FixerActorLogin $FixerActorLogin
if ($Role -eq 'Advisor') {
    if ($prov.status -ne 'pure_maestro') {
        throw "PR #$PrNumber provenance is '$($prov.status)' ($($prov.reason)); Advisor requires pure_maestro"
    }
} else {
    if ($prov.status -notin @('pure_maestro', 'ai_modified')) {
        throw "PR #$PrNumber provenance is '$($prov.status)' ($($prov.reason)); Fixer requires pure_maestro or ai_modified"
    }
}

Write-Output "Eligible ($Role): PR #$PrNumber ($BaseRef <- $HeadRef @ $($ExpectedSha.Substring(0,8)), provenance=$($prov.status))"
exit 0
