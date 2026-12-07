[CmdletBinding()]
param(
    [string]$Repository = $(if ($env:MAESTRO_TARGET_REPO) { $env:MAESTRO_TARGET_REPO } elseif ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$PrNumber = $env:PR_NUMBER,
    [string]$ExpectedSha = $env:EXPECTED_SHA,
    [string]$BaseRef = $env:BASE_REF,
    [string]$BranchesConfigPath = (Join-Path $PSScriptRoot '..\..\maestro-branches.json'),
    [string]$Output,
    [int]$MaxCheckAgeHours = 24,
    [int]$MaxBehindCommits = 25,
    [switch]$IgnoreBlockingLabelsForReplay
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Import-Module (Join-Path $PSScriptRoot 'MaestroAutomationCommon.psm1') -Force
Test-MaestroInputFormat -Repository $Repository -PrNumber $PrNumber -Sha $ExpectedSha -BaseRef $BaseRef

$holds = New-Object System.Collections.Generic.List[object]
function Add-Hold([string]$HoldType, [string]$Reason, [string[]]$ProofUrls = @(), [string[]]$BlockingRefs = @()) {
    $holds.Add([ordered]@{
        hold_type     = $HoldType
        reason        = $Reason
        proof_urls    = @($ProofUrls | Where-Object { $_ })
        blocking_refs = @($BlockingRefs | Where-Object { $_ })
    })
}

$pr = Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$PrNumber"
$upstream = Get-MaestroUpstreamFromTitle -Title $pr.title
$prFiles = @(Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$PrNumber/files?per_page=100")
$filePaths = @($prFiles | ForEach-Object { $_.filename })

# 1. Maintained branch status & Branch lockdown ruleset (233430)
$branchConfig = Get-Content -Path $BranchesConfigPath -Raw | ConvertFrom-Json
$branchProp = $branchConfig.branches.PSObject.Properties[$BaseRef]
if ($null -eq $branchProp -or $branchProp.Value.status -ne 'active') {
    Add-Hold -HoldType 'retired_branch' `
        -Reason "Target branch '$BaseRef' is not listed as active in .github/maestro-branches.json" `
        -ProofUrls @("https://github.com/$Repository/blob/main/documentation/release.md#maintained-branches")
} else {
    $allowedDeps = @($branchProp.Value.allowedAutoDeps)
    if ($upstream -ne 'unknown' -and $allowedDeps.Count -gt 0 -and $upstream -notin $allowedDeps) {
        Add-Hold -HoldType 'disallowed_dep' `
            -Reason "Upstream '$upstream' is not in allowed routine dependency flows for '$BaseRef' (allowed: $($allowedDeps -join ', '))" `
            -ProofUrls @("https://github.com/$Repository/pull/11141", "https://github.com/$Repository/blob/main/.github/maestro-branches.json")
    }
}

if ($BaseRef -eq 'main') {
    $rulesets = @(Invoke-GhApiJson -Endpoint "repos/$Repository/rulesets")
    $lockdown = $rulesets | Where-Object { $_.id -eq 233430 -and $_.enforcement -eq 'active' } | Select-Object -First 1
    if ($null -ne $lockdown) {
        Add-Hold -HoldType 'lockdown' `
            -Reason "Repository ruleset 'Branch lockdown' (233430) is currently active on main" `
            -ProofUrls @("https://github.com/$Repository/rules/233430")
    }
}

# 2. Sibling Maestro PRs on same base branch carrying do-not-merge or CHANGES_REQUESTED
if (-not $IgnoreBlockingLabelsForReplay) {
    $openOnBase = @(Invoke-GhApiJson -Endpoint "repos/$Repository/pulls?state=open&base=$([System.Uri]::EscapeDataString($BaseRef))&per_page=50")
    foreach ($sib in $openOnBase) {
        if ($sib.number -eq [int]$PrNumber) { continue }
        if ($sib.user.login -ne 'dotnet-maestro[bot]') { continue }
        $sibLabels = @($sib.labels | ForEach-Object { $_.name })
        if ($sibLabels -contains 'do-not-merge' -or $sibLabels -contains 'blocked') {
            Add-Hold -HoldType 'incoming_pr' `
                -Reason "Sibling Maestro PR #$($sib.number) targeting '$BaseRef' carries a blocking label ($($sibLabels -join ', '))" `
                -ProofUrls @($sib.html_url) `
                -BlockingRefs @("$Repository#$($sib.number)")
        }
    }
}

# 3. 30-day merged Revert PRs (title-matched, non-Maestro) touching eng/Version.Details.* or global.json for the same upstream
$cutoff = (Get-Date).ToUniversalTime().AddDays(-30).ToString('yyyy-MM-dd')
$revertSearch = Invoke-GhApiJson -Endpoint "search/issues?q=$([System.Uri]::EscapeDataString("repo:$Repository is:pr is:merged base:$BaseRef merged:>=$cutoff Revert in:title"))&per_page=20"
$upstreamToken = ($upstream -split '/')[-1]
foreach ($item in @($revertSearch.items)) {
    if ($item.user.login -eq 'dotnet-maestro[bot]') { continue }
    if ($item.title -notmatch '(?i)\brevert\b') { continue }
    $revFiles = @(Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$($item.number)/files?per_page=50")
    $revPaths = @($revFiles | ForEach-Object { $_.filename })
    $touchesManifest = @($revPaths | Where-Object { $_ -match '^eng/Version\.Details\.(xml|props)$|^global\.json$|^eng/Versions\.props$' }).Count -gt 0
    if ($touchesManifest) {
        $text = "$($item.title) $($item.body)"
        if ($text -match [regex]::Escape($upstreamToken) -or $text -match [regex]::Escape($upstream)) {
            Add-Hold -HoldType 'recent_revert' `
                -Reason "Recent merged revert PR #$($item.number) ('$($item.title)') reverted dependency/SDK files referencing '$upstreamToken' on '$BaseRef'" `
                -ProofUrls @($item.html_url) `
                -BlockingRefs @("$Repository#$($item.number)")
        }
    }
}

# 4. Deterministic post-commit maintainer comments
if (-not $IgnoreBlockingLabelsForReplay) {
    $headCommit = Invoke-GhApiJson -Endpoint "repos/$Repository/commits/$ExpectedSha"
    $headTime = ([DateTime]$headCommit.commit.committer.date).ToUniversalTime()
    $comments = @(Invoke-GhApiJson -Endpoint "repos/$Repository/issues/$PrNumber/comments?per_page=100")
    $trustedAssocs = @('MEMBER', 'OWNER', 'COLLABORATOR')
    $postCommitComments = @($comments | Where-Object {
        $_.author_association -in $trustedAssocs -and
        $_.user.type -ne 'Bot' -and
        (([DateTime]$_.created_at).ToUniversalTime() -gt $headTime)
    })
    if ($postCommitComments.Count -gt 0) {
        $latest = $postCommitComments[-1]
        Add-Hold -HoldType 'human_comment' `
            -Reason "Maintainer @$($latest.user.login) posted a comment after head commit $($ExpectedSha.Substring(0,8))" `
            -ProofUrls @($latest.html_url)
    }
}

# 5. Deterministic XML/JSON diff check for major version band jumps or downgrades
foreach ($f in $prFiles) {
    if ($f.filename -notin @('eng/Version.Details.xml', 'global.json') -or [string]::IsNullOrWhiteSpace($f.patch)) {
        continue
    }
    $removedVersions = @([regex]::Matches($f.patch, '(?m)^-[^\n]*(?:Version="|"(?:version|dotnet|Microsoft\.DotNet\.Arcade\.Sdk)":\s*")(?<maj>\d+)\.(?<min>\d+)\.(?<pat>\d+)'))
    $addedVersions   = @([regex]::Matches($f.patch, '(?m)^\+[^\n]*(?:Version="|"(?:version|dotnet|Microsoft\.DotNet\.Arcade\.Sdk)":\s*")(?<maj>\d+)\.(?<min>\d+)\.(?<pat>\d+)'))
    if ($removedVersions.Count -gt 0 -and $removedVersions.Count -eq $addedVersions.Count) {
        for ($i = 0; $i -lt $removedVersions.Count; $i++) {
            $oldMaj = [int]$removedVersions[$i].Groups['maj'].Value
            $oldMin = [int]$removedVersions[$i].Groups['min'].Value
            $oldPat = [int]$removedVersions[$i].Groups['pat'].Value
            $newMaj = [int]$addedVersions[$i].Groups['maj'].Value
            $newMin = [int]$addedVersions[$i].Groups['min'].Value
            $newPat = [int]$addedVersions[$i].Groups['pat'].Value
            if ($newMaj -gt $oldMaj) {
                Add-Hold -HoldType 'band_jump' `
                    -Reason "Major version band jump detected in $($f.filename): $oldMaj.$oldMin.$oldPat -> $newMaj.$newMin.$newPat" `
                    -ProofUrls @("https://github.com/$Repository/pull/$PrNumber/files")
            } elseif (($newMaj -lt $oldMaj) -or ($newMaj -eq $oldMaj -and $newMin -lt $oldMin) -or ($newMaj -eq $oldMaj -and $newMin -eq $oldMin -and $newPat -lt $oldPat)) {
                Add-Hold -HoldType 'band_jump' `
                    -Reason "Version downgrade detected in $($f.filename): $oldMaj.$oldMin.$oldPat -> $newMaj.$newMin.$newPat" `
                    -ProofUrls @("https://github.com/$Repository/pull/$PrNumber/files")
            }
        }
    }
}

# 6. Tightened per-category file allowlist
$unexpected = @()
switch ($upstream) {
    'dotnet/arcade' {
        $unexpected = @($filePaths | Where-Object {
            $_ -notmatch '^eng/common/' -and
            $_ -notmatch '^eng/(Version\.Details\.(xml|props)|Versions\.props)$' -and
            $_ -ne 'global.json'
        })
    }
    { $_ -in @('dotnet/roslyn', 'nuget/nuget.client', 'dotnet/source-build-reference-packages') } {
        $unexpected = @($filePaths | Where-Object {
            $_ -notmatch '^eng/(Version\.Details\.(xml|props)|Versions\.props)$'
        })
    }
    'dotnet/dotnet' {
        $unexpected = @($filePaths | Where-Object {
            $_ -notmatch '^eng/Version\.Details\.(xml|props)$'
        })
    }
    default {
        $unexpected = $filePaths
    }
}
if ($unexpected.Count -gt 0) {
    $holdType = if ($upstream -eq 'dotnet/dotnet') { 'vmr_anomaly' } else { 'unexpected_files' }
    Add-Hold -HoldType $holdType `
        -Reason "PR touches file(s) outside strict clean allowlist for '$upstream': $(($unexpected | Select-Object -First 8) -join ', ')" `
        -ProofUrls @("https://github.com/$Repository/pull/$PrNumber/files")
}

# 7. Authoritative CI checks, dual-SHA staleness & base freshness
$checkRunsResp = Invoke-GhApiJson -Endpoint "repos/$Repository/commits/$ExpectedSha/check-runs?per_page=100"
$checkRuns = @($checkRunsResp.check_runs)

$msbuildPr = $checkRuns | Where-Object { $_.name -eq 'msbuild-pr' -and $_.app.id -eq 9426 } | Sort-Object completed_at -Descending | Select-Object -First 1
$claCheck  = $checkRuns | Where-Object { $_.name -eq 'license/cla' } | Sort-Object completed_at -Descending | Select-Object -First 1

$ciStatus = [ordered]@{
    msbuild_pr_conclusion = if ($msbuildPr) { $msbuildPr.conclusion } else { 'missing' }
    msbuild_pr_url        = if ($msbuildPr) { $msbuildPr.details_url } else { $null }
    cla_conclusion        = if ($claCheck) { $claCheck.conclusion } else { 'missing' }
    behind_by             = $null
}

if ($null -eq $msbuildPr -or $msbuildPr.status -ne 'completed' -or $msbuildPr.conclusion -ne 'success') {
    Add-Hold -HoldType 'stale_base' `
        -Reason "Required check 'msbuild-pr' is not completed/success (status=$($ciStatus.msbuild_pr_conclusion))" `
        -ProofUrls @(if ($msbuildPr) { $msbuildPr.details_url } else { $pr.html_url })
} else {
    $ageHours = ((Get-Date).ToUniversalTime() - ([DateTime]$msbuildPr.completed_at).ToUniversalTime()).TotalHours
    if ($ageHours -gt $MaxCheckAgeHours) {
        Add-Hold -HoldType 'stale_base' `
            -Reason "Latest 'msbuild-pr' run is $([Math]::Round($ageHours, 1))h old (limit: ${MaxCheckAgeHours}h)" `
            -ProofUrls @($msbuildPr.details_url)
    }

    # Dual-SHA staleness verification via AzDO build metadata (adopted from dotnet/arcade)
    if ($msbuildPr.details_url -match 'buildId=(\d+)') {
        $buildId = $Matches[1]
        try {
            $adoBuild = Invoke-RestMethod -Uri "https://dev.azure.com/dnceng-public/public/_apis/build/builds/${buildId}?api-version=7.1" -TimeoutSec 20
            $buildPrSha = $adoBuild.triggerInfo.'pr.sourceSha'
            $buildMergeSha = $adoBuild.sourceVersion
            if ($buildPrSha -and $buildPrSha -ne $ExpectedSha) {
                Add-Hold -HoldType 'stale_base' `
                    -Reason "AzDO build $buildId analyzed pr.sourceSha=$buildPrSha != head=$ExpectedSha" `
                    -ProofUrls @($msbuildPr.details_url)
            }
            if ($buildMergeSha -and $pr.merge_commit_sha -and $buildMergeSha -ne $pr.merge_commit_sha) {
                Add-Hold -HoldType 'stale_base' `
                    -Reason "Base branch '$BaseRef' advanced since AzDO build $buildId (build merge=$buildMergeSha != PR merge=$($pr.merge_commit_sha))" `
                    -ProofUrls @($msbuildPr.details_url)
            }
        } catch {
            Add-Hold -HoldType 'stale_base' `
                -Reason "Could not verify AzDO build $buildId freshness: $($_.Exception.Message)" `
                -ProofUrls @($msbuildPr.details_url)
        }
    }
}

if ($null -eq $claCheck -or $claCheck.conclusion -ne 'success') {
    Add-Hold -HoldType 'stale_base' -Reason "Check 'license/cla' is not success" -ProofUrls @($pr.html_url)
}

$maestroPolicyNames = @(
    'Maestro auto-merge - Validate coherency',
    'Maestro auto-merge - Do not automerge downgrades',
    'Maestro auto-merge - Version.Details.props Validation Merge Policy',
    'Maestro auto-merge - Codeflow verification'
)
foreach ($mpName in $maestroPolicyNames) {
    $cr = $checkRuns | Where-Object { $_.name -eq $mpName } | Sort-Object completed_at -Descending | Select-Object -First 1
    if ($null -ne $cr -and ($cr.status -ne 'completed' -or $cr.conclusion -ne 'success')) {
        Add-Hold -HoldType 'band_jump' `
            -Reason "Maestro policy check '$mpName' is $($cr.status)/$($cr.conclusion)" `
            -ProofUrls @($pr.html_url)
    }
}

$compare = Invoke-GhApiJson -Endpoint "repos/$Repository/compare/$([System.Uri]::EscapeDataString($BaseRef))...$ExpectedSha"
if ($null -ne $compare) {
    $ciStatus.behind_by = [int]$compare.behind_by
    if ([int]$compare.behind_by -gt $MaxBehindCommits) {
        Add-Hold -HoldType 'stale_base' `
            -Reason "PR is $($compare.behind_by) commits behind '$BaseRef' (limit: $MaxBehindCommits)" `
            -ProofUrls @($compare.html_url)
    }
}

$verdict = if ($holds.Count -eq 0) { 'CLEAR' } else { 'HOLD' }
$result = [ordered]@{
    pr_number             = [int]$PrNumber
    head_sha              = $ExpectedSha
    base_ref              = $BaseRef
    upstream              = $upstream
    files_count           = $filePaths.Count
    deterministic_verdict = $verdict
    holds                 = $holds.ToArray()
    checks_summary        = $ciStatus
}

$json = $result | ConvertTo-Json -Depth 8
if (-not [string]::IsNullOrWhiteSpace($Output)) {
    $json | Set-Content -Path $Output -Encoding utf8
}
Write-Output $json
exit 0
