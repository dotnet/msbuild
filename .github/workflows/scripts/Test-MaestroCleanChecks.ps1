[CmdletBinding()]
param(
    [string]$Repository = $(if ($env:MAESTRO_TARGET_REPO) { $env:MAESTRO_TARGET_REPO } elseif ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$PrNumber = $env:PR_NUMBER,
    [string]$BranchesConfigPath = (Join-Path $PSScriptRoot '..' '..' 'maestro-branches.json'),
    [string]$Output,
    [int]$MaxBehindCommits = 25,
    [int]$AzdoAppId = 9426,
    [switch]$CheckCandidateOnly,
    [switch]$AllowCrossRepoRulesetFallback,
    [switch]$IgnoreBlockingLabelsForReplay,
    [switch]$SkipCiChecks
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Import-Module (Join-Path $PSScriptRoot 'MaestroAutomationCommon.psm1') -Force
Test-MaestroInputFormat -Repository $Repository -PrNumber $PrNumber

function Get-Field([object]$Obj, [string]$Name, [object]$Default = $null) {
    if ($null -eq $Obj) { return $Default }
    $p = $Obj.PSObject.Properties[$Name]
    if ($null -ne $p -and $null -ne $p.Value) { return $p.Value }
    return $Default
}

function Get-RepoFileText([string]$Path, [string]$Ref) {
    try {
        $obj = Invoke-GhApiJson "repos/$Repository/contents/${Path}?ref=$([System.Uri]::EscapeDataString($Ref))"
        $b64 = [string](Get-Field $obj 'content' '')
        if ([string]::IsNullOrWhiteSpace($b64)) { return $null }
        return ([System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String(($b64 -replace '\s+', '')))).TrimStart([char]0xFEFF)
    } catch { return $null }
}

$pr = Invoke-GhApiJson "repos/$Repository/pulls/$PrNumber"
$script:msPr = $null
$script:allComments = $null

function Test-PrCandidate([object]$Candidate) {
    if ($null -eq $Candidate -or $Candidate.state -ne 'open' -or $Candidate.draft) { return $false }
    if ($Candidate.user.login -ne 'dotnet-maestro[bot]') { return $false }
    if ($null -eq $Candidate.head.repo -or $Candidate.head.repo.full_name -ne $Repository) { return $false }
    if ($Candidate.head.ref -notmatch '^darc-[A-Za-z0-9._-]+$' -or $Candidate.base.ref -notmatch '^(main|vs[0-9]+\.[0-9]+)$') { return $false }
    if ($Candidate.title -notmatch '^\[.+\] (Update dependencies from |Source code updates from dotnet/dotnet)') { return $false }
    if ($IgnoreBlockingLabelsForReplay) { return $true }

    $blocking = Get-MaestroBlockingLabels
    if (@($Candidate.labels | ForEach-Object { $_.name } | Where-Object { $_ -in $blocking }).Count -gt 0) { return $false }
    $reviews = Get-MaestroLatestReviews -Repository $Repository -PrNumber $PrNumber
    if ($reviews.has_changes_requested) { return $false }
    if ($SkipCiChecks) { return $true }

    $needed = if ($Candidate.base.ref -eq 'main') { 1 } else { 2 }
    if ($reviews.maintainer_approvals -ge $needed) { return $false }
    $script:msPr = Get-MaestroLatestCheckRun -Repository $Repository -HeadSha $Candidate.head.sha -CheckName 'msbuild-pr' -AzdoAppId $AzdoAppId
    if ($null -eq $script:msPr -or $script:msPr.status -ne 'completed' -or $script:msPr.conclusion -ne 'success') { return $false }
    $script:allComments = @(Invoke-GhApiPagedJson "repos/$Repository/issues/$PrNumber/comments")
    if (Test-HasUnresolvedVerdictForSha -Repository $Repository -Comments $script:allComments -HeadSha $Candidate.head.sha -BaseRef $Candidate.base.ref -CurrentMsPr $script:msPr) { return $false }
    return ((Get-MaestroBranchProvenance -Repository $Repository -HeadRef $Candidate.head.ref -ExpectedHeadSha $Candidate.head.sha).status -eq 'pure_maestro')
}

if (-not (Test-PrCandidate $pr)) { throw "PR #$PrNumber is not an eligible Maestro Advisor candidate" }
if ($CheckCandidateOnly) {
    Write-Output "Selected PR #$($pr.number) ($($pr.base.ref) <- $($pr.head.ref) @ $($pr.head.sha.Substring(0,8)))"
    exit 0
}

$prNum    = [int]$pr.number
$headSha  = [string]$pr.head.sha
$baseRef  = [string]$pr.base.ref
$upstream = Get-MaestroUpstreamFromTitle $pr.title
$prFiles  = @(Invoke-GhApiPagedJson "repos/$Repository/pulls/$prNum/files" 35)
$paths    = @($prFiles | ForEach-Object { $_.filename })
$holds    = [System.Collections.Generic.List[object]]::new()
$filesUrl = "https://github.com/$Repository/pull/$prNum/files"

function Add-Hold([string]$Type, [string]$Reason, [string[]]$Urls = @(), [string[]]$Refs = @()) {
    $holds.Add([ordered]@{ hold_type = $Type; reason = $Reason; proof_urls = @($Urls | Where-Object { $_ }); blocking_refs = @($Refs | Where-Object { $_ }) })
}

$changedFilesCount = Get-Field $pr 'changed_files'
if ($null -ne $changedFilesCount -and $prFiles.Count -lt [int]$changedFilesCount) {
    Add-Hold 'unexpected_files' "Changed-file inspection incomplete: fetched $($prFiles.Count) of $changedFilesCount files (fail closed)" @($filesUrl)
}

# 1. Maintained branch status, allowed routine dependencies (#11141), & Branch lockdown ruleset (233430)
$branchPolicy = Get-MaestroAllowedDeps -BranchesConfigPath $BranchesConfigPath -BaseRef $baseRef
if (-not $branchPolicy.is_active) {
    Add-Hold 'retired_branch' "Branch '$baseRef' is not active in .github/maestro-branches.json" @("https://github.com/$Repository/blob/main/documentation/release.md#maintained-branches")
} elseif ($upstream -ne 'unknown' -and $upstream -notin @($branchPolicy.allowed_deps)) {
    Add-Hold 'disallowed_dep' "Upstream '$upstream' is not routinely taken on '$baseRef' (#11141)" @("https://github.com/$Repository/pull/11141", "https://github.com/$Repository/blob/main/.github/maestro-branches.json")
}
if ($baseRef -eq 'main') {
    try {
        $lock = @(Invoke-GhApiJson "repos/$Repository/rulesets") | Where-Object { $_.id -eq 233430 -and $_.enforcement -eq 'active' } | Select-Object -First 1
        if ($null -ne $lock) { Add-Hold 'lockdown' "Ruleset 'Branch lockdown' (233430) is active on main" @("https://github.com/$Repository/rules/233430") }
    } catch {
        if ($AllowCrossRepoRulesetFallback) { Write-Warning "Cross-repo fork shadow run could not query rulesets for '$Repository': $($_.Exception.Message)" }
        else { Add-Hold 'lockdown' "Could not verify Branch lockdown ruleset (233430) status (fail closed): $($_.Exception.Message)" @("https://github.com/$Repository/rules/233430") }
    }
}

# 2. Sibling Maestro PRs on same base branch with do-not-merge / blocked or active CHANGES_REQUESTED review
if (-not $IgnoreBlockingLabelsForReplay) {
    foreach ($sib in @(Invoke-GhApiPagedJson "repos/$Repository/pulls?state=open&base=$([System.Uri]::EscapeDataString($baseRef))" 5)) {
        if ($sib.number -eq $prNum -or $sib.user.login -ne 'dotnet-maestro[bot]') { continue }
        $sl = @($sib.labels | ForEach-Object { $_.name })
        if ($sl -contains 'do-not-merge' -or $sl -contains 'blocked') {
            Add-Hold 'incoming_pr' "Sibling Maestro PR #$($sib.number) on '$baseRef' carries $($sl -join ', ')" @($sib.html_url) @("$Repository#$($sib.number)")
        } elseif ((Get-MaestroLatestReviews -Repository $Repository -PrNumber $sib.number -MaxPages 5).has_changes_requested) {
            Add-Hold 'incoming_pr' "Sibling Maestro PR #$($sib.number) on '$baseRef' has active CHANGES_REQUESTED review" @($sib.html_url) @("$Repository#$($sib.number)")
        }
    }
}

# 3. 30-day merged title-matched Revert PRs touching dependency/SDK manifests for the same upstream
$cutoff = (Get-Date).ToUniversalTime().AddDays(-30).ToString('yyyy-MM-dd')
$revSearch = Invoke-GhApiJson "search/issues?q=$([System.Uri]::EscapeDataString("repo:$Repository is:pr is:merged base:$baseRef merged:>=$cutoff Revert in:title"))&per_page=20"
$upToken = ($upstream -split '/')[-1]
foreach ($item in @($revSearch.items)) {
    if ($item.user.login -eq 'dotnet-maestro[bot]' -or $item.title -notmatch '(?i)\brevert\b') { continue }
    $rPaths = @(Invoke-GhApiPagedJson "repos/$Repository/pulls/$($item.number)/files" 5 | ForEach-Object { $_.filename })
    if (@($rPaths | Where-Object { $_ -match '^eng/Version\.Details\.(xml|props)$|^global\.json$|^eng/Versions\.props$' }).Count -gt 0 -and
        ("$($item.title) $($item.body)" -match [regex]::Escape($upToken) -or "$($item.title) $($item.body)" -match [regex]::Escape($upstream))) {
        Add-Hold 'recent_revert' "Recent revert PR #$($item.number) ('$($item.title)') reverted '$upToken' manifests on '$baseRef'" @($item.html_url) @("$Repository#$($item.number)")
    }
}

# 4. Deterministic post-commit maintainer comments (full paginated comment history)
if (-not $IgnoreBlockingLabelsForReplay) {
    $headTime = ([DateTime](Invoke-GhApiJson "repos/$Repository/commits/$headSha").commit.committer.date).ToUniversalTime()
    if ($null -eq $script:allComments) { $script:allComments = @(Invoke-GhApiPagedJson "repos/$Repository/issues/$prNum/comments") }
    $postComments = @($script:allComments | Where-Object {
        $_.author_association -in @('MEMBER', 'OWNER', 'COLLABORATOR') -and $_.user.type -ne 'Bot' -and (([DateTime]$_.created_at).ToUniversalTime() -gt $headTime)
    })
    if ($postComments.Count -gt 0) {
        $lastC = $postComments[-1]
        Add-Hold 'human_comment' "Maintainer @$($lastC.user.login) commented after head commit $($headSha.Substring(0,8))" @($lastC.html_url)
    }
}

# 5. Major version band jumps or downgrades in Version.Details.xml / global.json (compared against PR merge-base so unrelated target advances are not flagged)
$cmp = $null
$manifestFiles = @($prFiles | Where-Object { $_.filename -in @('eng/Version.Details.xml', 'global.json') })
if ($manifestFiles.Count -gt 0) {
    $cmp = Invoke-GhApiJson "repos/$Repository/compare/$([System.Uri]::EscapeDataString($baseRef))...$headSha"
    $mergeBaseRef = if ($null -ne $cmp -and $null -ne (Get-Field $cmp 'merge_base_commit')) { [string]$cmp.merge_base_commit.sha } else { '' }
    foreach ($f in $manifestFiles) {
        $oldText = if (-not [string]::IsNullOrWhiteSpace($mergeBaseRef)) { Get-RepoFileText -Path $f.filename -Ref $mergeBaseRef } else { $null }
        $newText = Get-RepoFileText -Path $f.filename -Ref $headSha
        $patch   = [string](Get-Field $f 'patch' '')
        try {
            $issues = if (-not [string]::IsNullOrWhiteSpace($oldText) -and -not [string]::IsNullOrWhiteSpace($newText)) {
                @(Get-ManifestVersionIssues -Filename $f.filename -OldContent $oldText -NewContent $newText)
            } elseif (-not [string]::IsNullOrWhiteSpace($patch)) {
                @(Get-ManifestVersionIssues -Filename $f.filename -Patch $patch)
            } else {
                @("Could not inspect version changes in $($f.filename): full content and diff patch unavailable (fail closed)")
            }
            foreach ($issue in $issues) { Add-Hold 'band_jump' $issue @($filesUrl) }
        } catch {
            Add-Hold 'band_jump' "Failed to parse $($f.filename) for version validation (fail closed): $($_.Exception.Message)" @($filesUrl)
        }
    }
}

# 6. Tightened per-category file allowlist (plus provenance-verified VersionPrefix-only Fixer bump on dotnet/dotnet servicing PRs)
$unexpected = @(switch ($upstream) {
    'dotnet/arcade' { @($paths | Where-Object { $_ -notmatch '^eng/common/' -and $_ -notmatch '^eng/(Version\.Details\.(xml|props)|Versions\.props)$' -and $_ -ne 'global.json' }) }
    { $_ -in @('dotnet/roslyn', 'nuget/nuget.client', 'dotnet/source-build-reference-packages') } { @($paths | Where-Object { $_ -notmatch '^eng/(Version\.Details\.(xml|props)|Versions\.props)$' }) }
    'dotnet/dotnet' { @($paths | Where-Object { $_ -notmatch '^eng/Version\.Details\.(xml|props)$' }) }
    default { $paths }
})
if ($upstream -eq 'dotnet/dotnet' -and $unexpected -contains 'eng/Versions.props') {
    $vpPatch = [string](Get-Field ($prFiles | Where-Object { $_.filename -eq 'eng/Versions.props' } | Select-Object -First 1) 'patch' '')
    if (-not [string]::IsNullOrWhiteSpace($vpPatch)) {
        $hunk = @($vpPatch -split "`r?`n" | Where-Object { ($_ -match '^[+-]') -and ($_ -notmatch '^(\+\+\+|---)') })
        $rem = $hunk | Where-Object { $_.StartsWith('-') } | Select-Object -First 1
        $add = $hunk | Where-Object { $_.StartsWith('+') } | Select-Object -First 1
        $vpRx = '<VersionPrefix>\d+\.\d+\.\d+</VersionPrefix>'
        if ($hunk.Count -eq 2 -and $null -ne $rem -and $null -ne $add -and $rem -match $vpRx -and $add -match $vpRx -and
            ([regex]::Replace($rem.Substring(1), $vpRx, '<VersionPrefix>X</VersionPrefix>') -ceq [regex]::Replace($add.Substring(1), $vpRx, '<VersionPrefix>X</VersionPrefix>'))) {
            $vpProv = Get-MaestroBranchProvenance -Repository $Repository -HeadRef $pr.head.ref -ExpectedHeadSha $headSha
            if ($vpProv.status -eq 'ai_modified' -and $vpProv.fixer_shas.Count -gt 0) { $unexpected = @($unexpected | Where-Object { $_ -ne 'eng/Versions.props' }) }
        }
    }
}
if ($unexpected.Count -gt 0) {
    Add-Hold $(if ($upstream -eq 'dotnet/dotnet') { 'vmr_anomaly' } else { 'unexpected_files' }) `
        "Files outside strict allowlist for '$upstream': $(($unexpected | Select-Object -First 8) -join ', ')" @($filesUrl)
}

# 7. Authoritative CI checks, dual-SHA AzDO freshness (fail closed on null merge_commit_sha) & base freshness
if (-not $SkipCiChecks) {
    if ($null -eq $script:msPr) { $script:msPr = Get-MaestroLatestCheckRun -Repository $Repository -HeadSha $headSha -CheckName 'msbuild-pr' -AzdoAppId $AzdoAppId }
    $cla = Get-MaestroLatestCheckRun -Repository $Repository -HeadSha $headSha -CheckName 'license/cla' -AnyApp
    if ($null -eq $script:msPr -or $script:msPr.status -ne 'completed' -or $script:msPr.conclusion -ne 'success') {
        Add-Hold 'stale_base' "Required check 'msbuild-pr' is not completed/success" @(if ($script:msPr) { $script:msPr.details_url } else { $pr.html_url })
    } else {
        if ([string]$script:msPr.details_url -match 'buildId=(\d+)') {
            try { [void](Test-AzdoBuildFreshness -BuildId $Matches[1] -ExpectedHeadSha $headSha -ExpectedMergeCommitSha ([string](Get-Field $pr 'merge_commit_sha' '')) -PrNumber $prNum) }
            catch { Add-Hold 'stale_base' "$($_.Exception.Message)" @($script:msPr.details_url) }
        } else {
            Add-Hold 'stale_base' "Could not extract AzDO buildId from 'msbuild-pr' check URL (fail closed)" @($script:msPr.details_url)
        }
    }
    if ($null -eq $cla -or $cla.conclusion -ne 'success') { Add-Hold 'stale_base' "Check 'license/cla' is not success" @($pr.html_url) }
    $checkRuns = @((Invoke-GhApiJson "repos/$Repository/commits/$headSha/check-runs?per_page=100").check_runs)
    foreach ($grp in @($checkRuns | Where-Object { $_.name -like 'Maestro auto-merge - *' } | Group-Object name)) {
        $cr = $grp.Group | Sort-Object completed_at -Descending | Select-Object -First 1
        if ($null -ne $cr -and ($cr.status -ne 'completed' -or $cr.conclusion -ne 'success')) {
            Add-Hold 'band_jump' "Policy '$($cr.name)' is $($cr.status)/$($cr.conclusion)" @($pr.html_url)
        }
    }
    if ($null -eq $cmp) { $cmp = Invoke-GhApiJson "repos/$Repository/compare/$([System.Uri]::EscapeDataString($baseRef))...$headSha" }
    if ($null -ne $cmp -and [int]$cmp.behind_by -gt $MaxBehindCommits) {
        Add-Hold 'stale_base' "PR is $($cmp.behind_by) commits behind '$baseRef' (limit $MaxBehindCommits)" @($cmp.html_url)
    }
}

$result = [ordered]@{
    repository = $Repository; pr_number = $prNum; head_sha = $headSha; head_ref = [string]$pr.head.ref
    base_ref = $baseRef; upstream = $upstream; files_count = $paths.Count
    deterministic_verdict = if ($holds.Count -eq 0) { 'CLEAR' } else { 'HOLD' }
    holds = $holds.ToArray(); behind_by = if ($cmp) { [int]$cmp.behind_by } else { $null }
}
$json = $result | ConvertTo-Json -Depth 8
if (-not [string]::IsNullOrWhiteSpace($Output)) { $json | Set-Content -Path $Output -Encoding utf8 }
Write-Output $json
exit 0
