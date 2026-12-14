[CmdletBinding()]
param(
    [string]$Repository = $(if ($env:MAESTRO_TARGET_REPO) { $env:MAESTRO_TARGET_REPO } elseif ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$PrNumber = $env:PR_NUMBER,
    [string]$BranchesConfigPath = (Join-Path $PSScriptRoot '..' '..' 'maestro-branches.json'),
    [string]$Output,
    [int]$MaxCheckAgeHours = 24,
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

if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw "Invalid repository: '$Repository'" }
if (-not [string]::IsNullOrWhiteSpace($PrNumber) -and $PrNumber -notmatch '^[1-9][0-9]*$') { throw "Invalid PR number: '$PrNumber'" }

function Invoke-GhJson([string]$Endpoint) {
    $raw = & gh api $Endpoint
    if ($LASTEXITCODE -ne 0) { throw "gh api '$Endpoint' failed ($LASTEXITCODE)" }
    if ([string]::IsNullOrWhiteSpace(($raw -join ''))) { return $null }
    return ($raw -join "`n") | ConvertFrom-Json
}

function Invoke-GhPagedJson([string]$Endpoint, [int]$MaxPages = 35) {
    $sep = if ($Endpoint.Contains('?')) { '&' } else { '?' }
    $all = New-Object System.Collections.Generic.List[object]
    for ($page = 1; $page -le $MaxPages; $page++) {
        $batch = Invoke-GhJson "${Endpoint}${sep}per_page=100&page=$page"
        if ($null -eq $batch -or @($batch).Count -eq 0) { break }
        foreach ($item in @($batch)) { $all.Add($item) }
        if (@($batch).Count -lt 100) { break }
    }
    return $all.ToArray()
}

function Get-Upstream([string]$Title) {
    if ($Title -match 'Source code updates from ([^\s]+)') { return $Matches[1].ToLowerInvariant() }
    if ($Title -match 'Update dependencies from ([^\s,]+)') { return $Matches[1].ToLowerInvariant() }
    return 'unknown'
}

function Test-PureMaestroProvenance([string]$Repo, [string]$HeadRef, [string]$HeadSha) {
    if ($HeadRef -notmatch '^darc-[A-Za-z0-9._-]+$') { return 'human_owned' }
    $refParam = [System.Uri]::EscapeDataString("refs/heads/$HeadRef")
    $events = @(Invoke-GhPagedJson "repos/$Repo/activity?ref=$refParam" 10)
    if ($events.Count -eq 0) { return 'api_lag' }

    $chron = @($events)
    [Array]::Reverse($chron)
    $startIdx = -1
    for ($i = $chron.Count - 1; $i -ge 0; $i--) {
        if ($chron[$i].activity_type -eq 'branch_creation') { $startIdx = $i; break }
    }
    if ($startIdx -lt 0) { return 'truncated' }

    $chain = @($chron[$startIdx..($chron.Count - 1)])
    $prev = $chain[0].after
    for ($i = 1; $i -lt $chain.Count; $i++) {
        if ($chain[$i].activity_type -notin @('push', 'force_push', 'branch_creation') -or $chain[$i].before -ne $prev) { return 'truncated' }
        $prev = $chain[$i].after
    }
    if ($prev -ne $HeadSha) { return 'api_lag' }
    $nonBot = @($chain | Where-Object { $_.actor.login -ne 'dotnet-maestro[bot]' })
    if ($nonBot.Count -gt 0) { return 'human_owned' }
    return 'pure_maestro'
}

function Test-HasUnresolvedVerdictForSha {
    param(
        [object[]]$Comments,
        [string]$HeadSha,
        [string]$BaseRef = '',
        [object]$CurrentMsPr = $null,
        [scriptblock]$IssueStateResolver = $null,
        [scriptblock]$LockdownActiveResolver = $null
    )
    $verdictComments = @($Comments | Where-Object {
        $_.user.login -eq 'github-actions[bot]' -and
        $_.body -match '"verdict"\s*:\s*"(CLEAR|HOLD)"' -and
        $_.body -match [regex]::Escape($HeadSha)
    })
    if ($verdictComments.Count -eq 0) { return $false }

    $latest = $verdictComments[-1]
    if ($latest.body -match '```json\s*(\{[\s\S]*?"verdict"\s*:\s*"(CLEAR|HOLD)"[\s\S]*?\})\s*```') {
        try {
            $d = $Matches[1] | ConvertFrom-Json
            if ($d.verdict -eq 'CLEAR') { return $true }
            $holdType = if ($d.PSObject.Properties['hold_type']) { [string]$d.hold_type } else { '' }

            # Invalidate stale_base HOLD when a newer msbuild-pr run completed after the HOLD comment was posted.
            if ($d.verdict -eq 'HOLD' -and $holdType -eq 'stale_base' -and $null -ne $CurrentMsPr -and
                $CurrentMsPr.PSObject.Properties['completed_at'] -and -not [string]::IsNullOrWhiteSpace([string]$CurrentMsPr.completed_at) -and
                $latest.PSObject.Properties['created_at'] -and -not [string]::IsNullOrWhiteSpace([string]$latest.created_at)) {
                $ciTime = ([DateTime]$CurrentMsPr.completed_at).ToUniversalTime()
                $commentTime = ([DateTime]$latest.created_at).ToUniversalTime()
                if ($ciTime -gt $commentTime) { return $false }
            }

            # Invalidate lockdown HOLD once Branch lockdown ruleset (233430) is no longer active on main.
            if ($d.verdict -eq 'HOLD' -and $holdType -eq 'lockdown' -and $BaseRef -eq 'main') {
                try {
                    $isLocked = if ($null -ne $LockdownActiveResolver) {
                        [bool](& $LockdownActiveResolver)
                    } else {
                        $lock = @(Invoke-GhJson "repos/$Repository/rulesets") | Where-Object { $_.id -eq 233430 -and $_.enforcement -eq 'active' } | Select-Object -First 1
                        ($null -ne $lock)
                    }
                    if (-not $isLocked) { return $false }
                } catch {}
            }

            # Only invalidate incoming_pr HOLDs when all referenced open blocking PRs have closed/merged.
            # Never invalidate recent_revert HOLDs because revert PRs are already merged (closed) from the outset.
            if ($d.verdict -eq 'HOLD' -and $holdType -eq 'incoming_pr' -and $d.PSObject.Properties['blocking_refs']) {
                $refs = @($d.blocking_refs | Where-Object { $_ -match '^([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)#([0-9]+)$' })
                if ($refs.Count -gt 0) {
                    $allClosed = $true
                    foreach ($ref in $refs) {
                        $null = $ref -match '^([^#]+)#([0-9]+)$'
                        $state = if ($null -ne $IssueStateResolver) {
                            & $IssueStateResolver $Matches[1] $Matches[2]
                        } else {
                            (Invoke-GhJson "repos/$($Matches[1])/issues/$($Matches[2])").state
                        }
                        if ($state -eq 'open') {
                            $allClosed = $false
                            break
                        }
                    }
                    if ($allClosed) { return $false }
                }
            }
        } catch {}
    }
    return $true
}

function Test-PrCandidate([object]$Pr, [bool]$IgnoreLabels, [bool]$SkipCi = $false) {
    if ($Pr.state -ne 'open' -or $Pr.draft) { return $false }
    if ($Pr.user.login -ne 'dotnet-maestro[bot]') { return $false }
    if ($null -eq $Pr.head.repo -or $Pr.head.repo.full_name -ne $Repository) { return $false }
    if ($Pr.head.ref -notmatch '^darc-[A-Za-z0-9._-]+$' -or $Pr.base.ref -notmatch '^(main|vs[0-9]+\.[0-9]+)$') { return $false }
    if ($Pr.title -notmatch '^\[.+\] (Update dependencies from |Source code updates from dotnet/dotnet)') { return $false }

    $labels = @($Pr.labels | ForEach-Object { $_.name })
    if (-not $IgnoreLabels) {
        if (@($labels | Where-Object { $_ -in @('do-not-merge', 'blocked', 'merge-when-branch-open') }).Count -gt 0) {
            return $false
        }
        $reviews = @(Invoke-GhPagedJson "repos/$Repository/pulls/$($Pr.number)/reviews")
        $latest = @{}
        foreach ($r in $reviews) {
            if ($r.state -in @('APPROVED', 'CHANGES_REQUESTED', 'DISMISSED')) { $latest[$r.user.login] = $r.state }
        }
        if (@($latest.Values | Where-Object { $_ -eq 'CHANGES_REQUESTED' }).Count -gt 0) { return $false }

        if (-not $SkipCi) {
            $needed = if ($Pr.base.ref -eq 'main') { 1 } else { 2 }
            if (@($latest.Values | Where-Object { $_ -eq 'APPROVED' }).Count -ge $needed) { return $false }

            $checks = @((Invoke-GhJson "repos/$Repository/commits/$($Pr.head.sha)/check-runs?per_page=100").check_runs)
            $msPr = $checks | Where-Object { $_.name -eq 'msbuild-pr' -and ($_.app.slug -eq 'azure-pipelines' -or $_.app.id -eq $AzdoAppId) } | Sort-Object completed_at -Descending | Select-Object -First 1
            if ($null -eq $msPr -or $msPr.status -ne 'completed' -or $msPr.conclusion -ne 'success') { return $false }

            # Paginate full comment history before verdict deduplication (including resolved incoming_pr, lifted lockdown & refreshed stale_base).
            $allComments = @(Invoke-GhPagedJson "repos/$Repository/issues/$($Pr.number)/comments")
            if (Test-HasUnresolvedVerdictForSha -Comments $allComments -HeadSha $Pr.head.sha -BaseRef $Pr.base.ref -CurrentMsPr $msPr) { return $false }

            if ((Test-PureMaestroProvenance $Repository $Pr.head.ref $Pr.head.sha) -ne 'pure_maestro') { return $false }
        }
    }
    return $true
}

# Resolve target PR: explicit -PrNumber (workflow_dispatch) or next eligible green Maestro PR (hourly schedule).
$pr = $null
if (-not [string]::IsNullOrWhiteSpace($PrNumber)) {
    $candidate = Invoke-GhJson "repos/$Repository/pulls/$PrNumber"
    if ($null -eq $candidate -or -not (Test-PrCandidate $candidate ([bool]$IgnoreBlockingLabelsForReplay) ([bool]$SkipCiChecks))) {
        throw "PR #$PrNumber is not an eligible Maestro Advisor candidate"
    }
    $pr = $candidate
} else {
    $openPrs = @(Invoke-GhPagedJson "repos/$Repository/pulls?state=open" 5)
    foreach ($c in $openPrs) {
        if (Test-PrCandidate $c $false ([bool]$SkipCiChecks)) { $pr = $c; break }
    }
    if ($null -eq $pr) {
        Write-Output 'No eligible green pure-Maestro PRs pending triage.'
        exit 1
    }
}

if ($CheckCandidateOnly) {
    Write-Output "Selected PR #$($pr.number) ($($pr.base.ref) <- $($pr.head.ref) @ $($pr.head.sha.Substring(0,8)))"
    exit 0
}

$prNum    = [int]$pr.number
$headSha  = [string]$pr.head.sha
$baseRef  = [string]$pr.base.ref
$upstream = Get-Upstream $pr.title
$prFiles  = @(Invoke-GhPagedJson "repos/$Repository/pulls/$prNum/files" 35)
$paths    = @($prFiles | ForEach-Object { $_.filename })
$holds    = New-Object System.Collections.Generic.List[object]

function Add-Hold([string]$Type, [string]$Reason, [string[]]$Urls = @(), [string[]]$Refs = @()) {
    $holds.Add([ordered]@{ hold_type = $Type; reason = $Reason; proof_urls = @($Urls | Where-Object { $_ }); blocking_refs = @($Refs | Where-Object { $_ }) })
}

# Fail closed if GitHub truncated the changed-files list relative to PR metadata.
if ($pr.PSObject.Properties['changed_files'] -and $prFiles.Count -lt [int]$pr.changed_files) {
    Add-Hold 'unexpected_files' "Changed-file inspection incomplete: fetched $($prFiles.Count) of $($pr.changed_files) files (fail closed)" @("https://github.com/$Repository/pull/$prNum/files")
}

# 1. Maintained branch status, allowed routine dependencies (#11141), & Branch lockdown ruleset (233430)
$branchCfg = Get-Content -Path $BranchesConfigPath -Raw | ConvertFrom-Json
$bProp = $branchCfg.branches.PSObject.Properties[$baseRef]
if ($null -eq $bProp -or $bProp.Value.status -ne 'active') {
    Add-Hold 'retired_branch' "Branch '$baseRef' is not active in .github/maestro-branches.json" @("https://github.com/$Repository/blob/main/documentation/release.md#maintained-branches")
} elseif ($upstream -ne 'unknown' -and $upstream -notin @($bProp.Value.allowedAutoDeps)) {
    Add-Hold 'disallowed_dep' "Upstream '$upstream' is not routinely taken on '$baseRef' (#11141)" @("https://github.com/$Repository/pull/11141", "https://github.com/$Repository/blob/main/.github/maestro-branches.json")
}
if ($baseRef -eq 'main') {
    try {
        $lock = @(Invoke-GhJson "repos/$Repository/rulesets") | Where-Object { $_.id -eq 233430 -and $_.enforcement -eq 'active' } | Select-Object -First 1
        if ($null -ne $lock) { Add-Hold 'lockdown' "Ruleset 'Branch lockdown' (233430) is active on main" @("https://github.com/$Repository/rules/233430") }
    } catch {
        if ($AllowCrossRepoRulesetFallback) {
            Write-Warning "Cross-repo fork shadow run could not query rulesets for '$Repository': $($_.Exception.Message)"
        } else {
            Add-Hold 'lockdown' "Could not verify Branch lockdown ruleset (233430) status (fail closed): $($_.Exception.Message)" @("https://github.com/$Repository/rules/233430")
        }
    }
}

# 2. Sibling Maestro PRs on same base branch with do-not-merge / blocked
if (-not $IgnoreBlockingLabelsForReplay) {
    foreach ($sib in @(Invoke-GhPagedJson "repos/$Repository/pulls?state=open&base=$([System.Uri]::EscapeDataString($baseRef))" 5)) {
        if ($sib.number -eq $prNum -or $sib.user.login -ne 'dotnet-maestro[bot]') { continue }
        $sl = @($sib.labels | ForEach-Object { $_.name })
        if ($sl -contains 'do-not-merge' -or $sl -contains 'blocked') {
            Add-Hold 'incoming_pr' "Sibling Maestro PR #$($sib.number) on '$baseRef' carries $($sl -join ', ')" @($sib.html_url) @("$Repository#$($sib.number)")
        }
    }
}

# 3. 30-day merged title-matched Revert PRs touching dependency/SDK manifests for the same upstream (#15534 -> #15525)
$cutoff = (Get-Date).ToUniversalTime().AddDays(-30).ToString('yyyy-MM-dd')
$revSearch = Invoke-GhJson "search/issues?q=$([System.Uri]::EscapeDataString("repo:$Repository is:pr is:merged base:$baseRef merged:>=$cutoff Revert in:title"))&per_page=20"
$upToken = ($upstream -split '/')[-1]
foreach ($item in @($revSearch.items)) {
    if ($item.user.login -eq 'dotnet-maestro[bot]' -or $item.title -notmatch '(?i)\brevert\b') { continue }
    $rPaths = @(Invoke-GhPagedJson "repos/$Repository/pulls/$($item.number)/files" 5 | ForEach-Object { $_.filename })
    if (@($rPaths | Where-Object { $_ -match '^eng/Version\.Details\.(xml|props)$|^global\.json$|^eng/Versions\.props$' }).Count -gt 0 -and
        ("$($item.title) $($item.body)" -match [regex]::Escape($upToken) -or "$($item.title) $($item.body)" -match [regex]::Escape($upstream))) {
        Add-Hold 'recent_revert' "Recent revert PR #$($item.number) ('$($item.title)') reverted '$upToken' manifests on '$baseRef'" @($item.html_url) @("$Repository#$($item.number)")
    }
}

# 4. Deterministic post-commit maintainer comments (full paginated comment history!)
if (-not $IgnoreBlockingLabelsForReplay) {
    $headCommit = Invoke-GhJson "repos/$Repository/commits/$headSha"
    $headTime = ([DateTime]$headCommit.commit.committer.date).ToUniversalTime()
    $allIssueComments = @(Invoke-GhPagedJson "repos/$Repository/issues/$prNum/comments")
    $postComments = @($allIssueComments | Where-Object {
        $_.author_association -in @('MEMBER', 'OWNER', 'COLLABORATOR') -and $_.user.type -ne 'Bot' -and (([DateTime]$_.created_at).ToUniversalTime() -gt $headTime)
    })
    if ($postComments.Count -gt 0) {
        $lastC = $postComments[-1]
        Add-Hold 'human_comment' "Maintainer @$($lastC.user.login) commented after head commit $($headSha.Substring(0,8))" @($lastC.html_url)
    }
}

# 5. Major version band jumps or downgrades in Version.Details.xml / global.json
foreach ($f in $prFiles) {
    if ($f.filename -notin @('eng/Version.Details.xml', 'global.json') -or [string]::IsNullOrWhiteSpace($f.patch)) { continue }
    $rem = @([regex]::Matches($f.patch, '(?m)^-[^\n]*(?:Version="|"(?:version|dotnet|Microsoft\.DotNet\.Arcade\.Sdk)":\s*")(?<maj>\d+)\.(?<min>\d+)\.(?<pat>\d+)'))
    $add = @([regex]::Matches($f.patch, '(?m)^\+[^\n]*(?:Version="|"(?:version|dotnet|Microsoft\.DotNet\.Arcade\.Sdk)":\s*")(?<maj>\d+)\.(?<min>\d+)\.(?<pat>\d+)'))
    if ($rem.Count -gt 0 -and $rem.Count -eq $add.Count) {
        for ($i = 0; $i -lt $rem.Count; $i++) {
            $o = @([int]$rem[$i].Groups['maj'].Value, [int]$rem[$i].Groups['min'].Value, [int]$rem[$i].Groups['pat'].Value)
            $n = @([int]$add[$i].Groups['maj'].Value, [int]$add[$i].Groups['min'].Value, [int]$add[$i].Groups['pat'].Value)
            if ($n[0] -gt $o[0]) {
                Add-Hold 'band_jump' "Major version jump in $($f.filename): $($o -join '.') -> $($n -join '.')" @("https://github.com/$Repository/pull/$prNum/files")
            } elseif ($n[0] -lt $o[0] -or ($n[0] -eq $o[0] -and $n[1] -lt $o[1]) -or ($n[0] -eq $o[0] -and $n[1] -eq $o[1] -and $n[2] -lt $o[2])) {
                Add-Hold 'band_jump' "Version downgrade in $($f.filename): $($o -join '.') -> $($n -join '.')" @("https://github.com/$Repository/pull/$prNum/files")
            }
        }
    }
}

# 6. Tightened per-category file allowlist
$unexpected = @(switch ($upstream) {
    'dotnet/arcade' { @($paths | Where-Object { $_ -notmatch '^eng/common/' -and $_ -notmatch '^eng/(Version\.Details\.(xml|props)|Versions\.props)$' -and $_ -ne 'global.json' }) }
    { $_ -in @('dotnet/roslyn', 'nuget/nuget.client', 'dotnet/source-build-reference-packages') } { @($paths | Where-Object { $_ -notmatch '^eng/(Version\.Details\.(xml|props)|Versions\.props)$' }) }
    'dotnet/dotnet' { @($paths | Where-Object { $_ -notmatch '^eng/Version\.Details\.(xml|props)$' }) }
    default { $paths }
})
if ($unexpected.Count -gt 0) {
    $ht = if ($upstream -eq 'dotnet/dotnet') { 'vmr_anomaly' } else { 'unexpected_files' }
    Add-Hold $ht "Files outside strict allowlist for '$upstream': $(($unexpected | Select-Object -First 8) -join ', ')" @("https://github.com/$Repository/pull/$prNum/files")
}

# 7. Authoritative CI checks, dual-SHA AzDO staleness (fail closed on null merge_commit_sha!) & base freshness
$cmp = $null
if (-not $SkipCiChecks) {
    $checkRuns = @((Invoke-GhJson "repos/$Repository/commits/$headSha/check-runs?per_page=100").check_runs)
    $msPr = $checkRuns | Where-Object { $_.name -eq 'msbuild-pr' -and ($_.app.slug -eq 'azure-pipelines' -or $_.app.id -eq $AzdoAppId) } | Sort-Object completed_at -Descending | Select-Object -First 1
    $cla  = $checkRuns | Where-Object { $_.name -eq 'license/cla' } | Sort-Object completed_at -Descending | Select-Object -First 1
    if ($null -eq $msPr -or $msPr.status -ne 'completed' -or $msPr.conclusion -ne 'success') {
        Add-Hold 'stale_base' "Required check 'msbuild-pr' is not completed/success" @(if ($msPr) { $msPr.details_url } else { $pr.html_url })
    } else {
        $ageH = ((Get-Date).ToUniversalTime() - ([DateTime]$msPr.completed_at).ToUniversalTime()).TotalHours
        if ($ageH -gt $MaxCheckAgeHours) { Add-Hold 'stale_base' "'msbuild-pr' is $([Math]::Round($ageH,1))h old (limit ${MaxCheckAgeHours}h)" @($msPr.details_url) }
        if ($msPr.details_url -match 'buildId=(\d+)') {
            $bid = $Matches[1]
            try {
                $b = Invoke-RestMethod -Uri "https://dev.azure.com/dnceng-public/public/_apis/build/builds/${bid}?api-version=7.1" -TimeoutSec 20
                if ([string]::IsNullOrWhiteSpace($b.triggerInfo.'pr.sourceSha') -or $b.triggerInfo.'pr.sourceSha' -ne $headSha) {
                    Add-Hold 'stale_base' "AzDO build $bid pr.sourceSha mismatch or missing (fail closed)" @($msPr.details_url)
                }
                if ([string]::IsNullOrWhiteSpace($pr.merge_commit_sha) -or [string]::IsNullOrWhiteSpace($b.sourceVersion)) {
                    Add-Hold 'stale_base' "PR merge_commit_sha or AzDO sourceVersion unavailable; base freshness cannot be verified (fail closed)" @($msPr.details_url)
                } elseif ($b.sourceVersion -ne $pr.merge_commit_sha) {
                    Add-Hold 'stale_base' "Base '$baseRef' advanced since AzDO build $bid" @($msPr.details_url)
                }
            } catch {
                Add-Hold 'stale_base' "Could not verify AzDO build $bid freshness (fail closed)" @($msPr.details_url)
            }
        }
    }
    if ($null -eq $cla -or $cla.conclusion -ne 'success') { Add-Hold 'stale_base' "Check 'license/cla' is not success" @($pr.html_url) }
    foreach ($mp in @('Maestro auto-merge - Validate coherency', 'Maestro auto-merge - Do not automerge downgrades', 'Maestro auto-merge - Version.Details.props Validation Merge Policy', 'Maestro auto-merge - Codeflow verification')) {
        $cr = $checkRuns | Where-Object { $_.name -eq $mp } | Sort-Object completed_at -Descending | Select-Object -First 1
        if ($null -ne $cr -and ($cr.status -ne 'completed' -or $cr.conclusion -ne 'success')) { Add-Hold 'band_jump' "Policy '$mp' is $($cr.status)/$($cr.conclusion)" @($pr.html_url) }
    }
    $cmp = Invoke-GhJson "repos/$Repository/compare/$([System.Uri]::EscapeDataString($baseRef))...$headSha"
    if ($null -ne $cmp -and [int]$cmp.behind_by -gt $MaxBehindCommits) {
        Add-Hold 'stale_base' "PR is $($cmp.behind_by) commits behind '$baseRef' (limit $MaxBehindCommits)" @($cmp.html_url)
    }
}

$verdict = if ($holds.Count -eq 0) { 'CLEAR' } else { 'HOLD' }
$result = [ordered]@{
    repository            = $Repository
    pr_number             = $prNum
    head_sha              = $headSha
    head_ref              = [string]$pr.head.ref
    base_ref              = $baseRef
    upstream              = $upstream
    files_count           = $paths.Count
    deterministic_verdict = $verdict
    holds                 = $holds.ToArray()
    behind_by             = if ($cmp) { [int]$cmp.behind_by } else { $null }
}
$json = $result | ConvertTo-Json -Depth 8
if (-not [string]::IsNullOrWhiteSpace($Output)) { $json | Set-Content -Path $Output -Encoding utf8 }
Write-Output $json
exit 0
