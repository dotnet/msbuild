[CmdletBinding()]
param(
    [string]$Repository = $(if ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$PrNumber = $env:PR_NUMBER,
    [string]$ExpectedSha = $env:EXPECTED_SHA,
    [string]$HeadRef = $env:HEAD_REF,
    [string]$BaseRef = $env:BASE_REF,
    [string]$MaestroBaseSha = $env:MAESTRO_BASE_SHA,
    [string]$Upstream = $env:UPSTREAM,
    [string]$FixerActorLogin = 'msbuild-maestro-fixer[bot]',
    [switch]$ForkTestMode
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Import-Module (Join-Path $PSScriptRoot 'MaestroAutomationCommon.psm1') -Force

Test-MaestroInputFormat -Repository $Repository -PrNumber $PrNumber -Sha $ExpectedSha -HeadRef $HeadRef -BaseRef $BaseRef
if (-not [string]::IsNullOrWhiteSpace($MaestroBaseSha)) {
    Test-MaestroInputFormat -Repository $Repository -Sha $MaestroBaseSha
}
if (-not [string]::IsNullOrWhiteSpace($Upstream)) {
    Test-MaestroInputFormat -Repository $Repository -Upstream $Upstream
}

$pr = Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$PrNumber"
if ($null -eq $pr) { throw "Could not retrieve PR #$PrNumber from $Repository" }

if ($pr.state -ne 'open') { throw "PR #$PrNumber is not open (state=$($pr.state))" }
if ($pr.draft -eq $true -and -not $ForkTestMode) { throw "PR #$PrNumber is a draft" }
if ($null -eq $pr.head.repo -or $pr.head.repo.full_name -ne $Repository) {
    throw "PR #$PrNumber head repo is '$($pr.head.repo.full_name)', expected same-repo '$Repository'"
}
if ($pr.head.ref -ne $HeadRef) { throw "PR #$PrNumber head.ref mismatch: live='$($pr.head.ref)' vs input='$HeadRef'" }
if ($pr.base.ref -ne $BaseRef) { throw "PR #$PrNumber base.ref mismatch: live='$($pr.base.ref)' vs input='$BaseRef'" }
if ($pr.head.sha -ne $ExpectedSha) { throw "PR #$PrNumber head.sha moved: live='$($pr.head.sha)' vs expected='$ExpectedSha'" }

$labels = @($pr.labels | ForEach-Object { $_.name })
$blocking = @($labels | Where-Object { $_ -in @('do-not-merge', 'blocked', 'merge-when-branch-open') })
if ($blocking.Count -gt 0) { throw "PR #$PrNumber has blocking label(s): $($blocking -join ', ')" }

if (-not $ForkTestMode) {
    if ($pr.user.login -ne 'dotnet-maestro[bot]') {
        throw "PR #$PrNumber author is '$($pr.user.login)', expected 'dotnet-maestro[bot]'"
    }
    if ($pr.title -notmatch '^\[.+\] (Update dependencies from |Source code updates from dotnet/dotnet)') {
        throw "PR #$PrNumber title does not match Maestro dependency/codeflow pattern: '$($pr.title)'"
    }
    if (-not [string]::IsNullOrWhiteSpace($Upstream)) {
        $liveUpstream = Get-MaestroUpstreamFromTitle -Title $pr.title
        if ($liveUpstream -ne $Upstream.ToLowerInvariant()) {
            throw "PR #$PrNumber upstream mismatch: live='$liveUpstream' vs input='$Upstream'"
        }
    }

    $reviews = @(Invoke-GhApiPagedJson -Endpoint "repos/$Repository/pulls/$PrNumber/reviews" -MaxPages 10)
    $latestByUser = @{}
    foreach ($r in $reviews) {
        if ($r.state -in @('APPROVED', 'CHANGES_REQUESTED', 'DISMISSED')) { $latestByUser[$r.user.login] = $r.state }
    }
    $blockingReviewers = @($latestByUser.GetEnumerator() | Where-Object { $_.Value -eq 'CHANGES_REQUESTED' } | ForEach-Object { $_.Key })
    if ($blockingReviewers.Count -gt 0) { throw "PR #$PrNumber has active CHANGES_REQUESTED from: $($blockingReviewers -join ', ')" }

    $prov = Get-MaestroBranchProvenance -Repository $Repository -HeadRef $HeadRef -ExpectedHeadSha $ExpectedSha -FixerActorLogin $FixerActorLogin
    if ($prov.status -notin @('pure_maestro', 'ai_modified')) {
        throw "PR #$PrNumber provenance is '$($prov.status)' ($($prov.reason)); Fixer requires pure_maestro or ai_modified"
    }
    Write-Output "Eligible (Fixer): PR #$PrNumber ($BaseRef <- $HeadRef @ $($ExpectedSha.Substring(0,8)), provenance=$($prov.status))"
} else {
    Write-Output "Eligible (Fixer ForkTestMode): PR #$PrNumber in $Repository ($BaseRef <- $HeadRef @ $($ExpectedSha.Substring(0,8)))"
}

exit 0
