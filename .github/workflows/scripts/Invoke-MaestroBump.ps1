[CmdletBinding()]
param(
    [string]$Repository = $env:REPO,
    [string]$FixerToken = $env:FIXER_TOKEN,
    [string]$AutomationMode = $(if ($env:AUTOMATION_MODE) { $env:AUTOMATION_MODE } else { 'live' }),
    [string]$FilterPr = $env:FILTER_PR,
    [string]$BranchesConfigPath = (Join-Path $PSScriptRoot '..' '..' 'maestro-branches.json'),
    [string]$TrustedScriptsDir = $PSScriptRoot,
    [string]$WorkDir = (Join-Path $(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [System.IO.Path]::GetTempPath() }) 'maestro-bump-git'),
    [switch]$ForkTestMode
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

if ([string]::IsNullOrWhiteSpace($BranchesConfigPath)) { $BranchesConfigPath = Join-Path $TrustedScriptsDir '..' '..' 'maestro-branches.json' }
if ([string]::IsNullOrWhiteSpace($WorkDir)) { $WorkDir = Join-Path $(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [System.IO.Path]::GetTempPath() }) 'maestro-bump-git' }

Import-Module (Join-Path $TrustedScriptsDir 'MaestroAutomationCommon.psm1') -Force
Test-MaestroInputFormat -Repository $Repository
if (-not [string]::IsNullOrWhiteSpace($FilterPr)) { Test-MaestroInputFormat -Repository $Repository -PrNumber $FilterPr }

$fixerLogin     = 'msbuild-maestro-fixer[bot]'
$blockingLabels = Get-MaestroBlockingLabels
$canPush        = ($AutomationMode -ne 'shadow' -and -not [string]::IsNullOrWhiteSpace($FixerToken))
$baseCacheDir   = "${WorkDir}-bases"
$baseCache      = @{}
$gitCloned      = $false
$errors         = [System.Collections.Generic.List[string]]::new()

function Get-RepoFileText([string]$Ref, [string]$FilePath) {
    $resp = Invoke-GhApiJson -Endpoint "repos/$Repository/contents/${FilePath}?ref=$([System.Uri]::EscapeDataString($Ref))"
    if ($null -eq $resp -or $null -eq $resp.PSObject.Properties['content'] -or [string]::IsNullOrWhiteSpace([string]$resp.content)) {
        throw "Could not read '$FilePath' at ref '$Ref' in $Repository"
    }
    return ([System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(([string]$resp.content -replace '\s', '')))).TrimStart([char]0xFEFF)
}

$rawPrs = if (-not [string]::IsNullOrWhiteSpace($FilterPr)) {
    @(Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$FilterPr")
} else {
    @(Invoke-GhApiPagedJson -Endpoint "repos/$Repository/pulls?state=open" -MaxPages 5)
}
$openPrs = @($rawPrs | Where-Object {
    $null -ne $_ -and $_.state -eq 'open' -and ($ForkTestMode -or -not $_.draft) -and
    ($ForkTestMode -or $_.user.login -eq 'dotnet-maestro[bot]') -and
    $null -ne $_.head.repo -and $_.head.repo.full_name -eq $Repository -and $_.head.ref -match '^darc-[A-Za-z0-9._-]+$'
})

foreach ($pr in $openPrs) {
    $prNum = [int]$pr.number
    try {
        $headSha = [string]$pr.head.sha; $headRef = [string]$pr.head.ref; $baseRef = [string]$pr.base.ref
        $upstream = Get-MaestroUpstreamFromTitle -Title ([string]$pr.title)
        if (@($pr.labels | ForEach-Object { $_.name } | Where-Object { $_ -in $blockingLabels }).Count -gt 0) {
            Write-Output "PR #${prNum} ($baseRef): blocking label present; skipping."; continue
        }
        $depInfo = Get-MaestroAllowedDeps -BranchesConfigPath $BranchesConfigPath -BaseRef $baseRef
        if (-not $depInfo.is_active -or $upstream -notin $depInfo.allowed_deps) {
            Write-Output "PR #${prNum} ($baseRef): inactive branch or disallowed upstream '$upstream'; skipping."; continue
        }

        if (-not $baseCache.ContainsKey($baseRef)) {
            $ciText = Get-RepoFileText -Ref $baseRef -FilePath '.vsts-dotnet-ci.yml'
            if ($ciText -notmatch 'CheckVersionBumpOnReleaseBranches') {
                $baseCache[$baseRef] = [pscustomobject]@{ requires_bump = $false; ci = $null; vp = $null }
            } else {
                New-Item -ItemType Directory -Force -Path $baseCacheDir | Out-Null
                $ciPath = Join-Path $baseCacheDir "base-ci-$baseRef.yml"
                $vpPath = Join-Path $baseCacheDir "base-vp-$baseRef.props"
                [System.IO.File]::WriteAllText($ciPath, $ciText, [System.Text.UTF8Encoding]::new($false))
                [System.IO.File]::WriteAllText($vpPath, (Get-RepoFileText -Ref $baseRef -FilePath 'eng/Versions.props'), [System.Text.UTF8Encoding]::new($false))
                $baseCache[$baseRef] = [pscustomobject]@{ requires_bump = $true; ci = $ciPath; vp = $vpPath }
            }
        }
        $baseInfo = $baseCache[$baseRef]
        if (-not $baseInfo.requires_bump) { Write-Output "PR #${prNum} ($baseRef): no CheckVersionBumpOnReleaseBranches; skipping."; continue }

        if ((Get-MaestroLatestReviews -Repository $Repository -PrNumber "$prNum" -MaxPages 10).has_changes_requested) {
            Write-Output "PR #${prNum} ($baseRef): active CHANGES_REQUESTED review present; skipping."; continue
        }
        $prov = if ($ForkTestMode) { [pscustomobject]@{ status = 'pure_maestro'; fixer_shas = @(); last_actor = $pr.user.login } }
                else { Get-MaestroBranchProvenance -Repository $Repository -HeadRef $headRef -ExpectedHeadSha $headSha -FixerActorLogin $fixerLogin }
        if ($prov.status -notin @('pure_maestro', 'ai_modified')) { Write-Output "PR #${prNum} ($baseRef): provenance=$($prov.status); skipping."; continue }

        $comments = @(Invoke-GhApiPagedJson -Endpoint "repos/$Repository/issues/$prNum/comments" -MaxPages 20)
        $msPr     = Get-MaestroLatestCheckRun -Repository $Repository -HeadSha $headSha -AnyApp:$ForkTestMode
        if (Test-HasUnresolvedVerdictForSha -Repository $Repository -Comments $comments -HeadSha $headSha -BaseRef $baseRef -CurrentMsPr $msPr -HoldOnly) {
            Write-Output "PR #${prNum} ($baseRef): unresolved Advisor HOLD for $headSha; skipping."; continue
        }
        if (-not $ForkTestMode) {
            $nonCi = (& (Join-Path $TrustedScriptsDir 'Test-MaestroCleanChecks.ps1') -Repository $Repository -PrNumber "$prNum" -BranchesConfigPath $BranchesConfigPath -SkipCiChecks) | ConvertFrom-Json
            if ($nonCi.deterministic_verdict -ne 'CLEAR') {
                $holdSummary = (@($nonCi.holds) | ForEach-Object { "$($_.hold_type): $($_.reason)" }) -join '; '
                Write-Output "PR #${prNum} ($baseRef): non-CI hold(s) ($holdSummary); skipping."; continue
            }
        }

        if (-not $gitCloned) {
            if (Test-Path -LiteralPath $WorkDir) { Remove-Item -LiteralPath $WorkDir -Recurse -Force }
            & git clone --filter=blob:none --no-checkout "https://github.com/$Repository.git" $WorkDir
            $gitCloned = $true
        }
        & git -C $WorkDir fetch origin $headRef --depth=5
        $fetchedSha = (& git -C $WorkDir rev-parse "origin/$headRef").Trim()
        if ($fetchedSha -ne $headSha) { Write-Output "PR #${prNum}: head moved ($headSha -> $fetchedSha); skipping."; continue }

        & git -C $WorkDir checkout -f -B $headRef "origin/$headRef"
        $res = Invoke-MaestroVersionPrefixBump -BaseVersionsPropsPath $baseInfo.vp -PrVersionsPropsPath (Join-Path $WorkDir 'eng/Versions.props') -TargetCiYamlPath $baseInfo.ci -WhatIfBump:(-not $canPush)
        if ($res.action -ne 'bumped') { Write-Output "PR #${prNum} ($baseRef): $($res.reason)"; continue }
        if (-not $canPush) { Write-Output "[DRY-RUN] Would bump PR #${prNum} ($baseRef) $($res.old_version) -> $($res.new_version) (mode=$AutomationMode, tokenPresent=$(-not [string]::IsNullOrWhiteSpace($FixerToken)))."; continue }

        & git -C $WorkDir config user.name $fixerLogin
        & git -C $WorkDir config user.email "$fixerLogin@users.noreply.github.com"
        & git -C $WorkDir add eng/Versions.props
        & git -C $WorkDir commit -m "Bump servicing VersionPrefix to $($res.new_version)"
        $pushedSha = (& git -C $WorkDir rev-parse HEAD).Trim()
        $basicAuth = [Convert]::ToBase64String([System.Text.Encoding]::ASCII.GetBytes("x-access-token:$FixerToken"))
        & git -C $WorkDir -c "http.https://github.com/.extraheader=AUTHORIZATION: basic $basicAuth" push "--force-with-lease=refs/heads/${headRef}:${headSha}" origin "HEAD:refs/heads/$headRef"
        Write-Output "PR #${prNum} ($baseRef): bumped VersionPrefix $($res.old_version) -> $($res.new_version) in $($pushedSha.Substring(0,8))."
    } catch {
        $msg = "PR #${prNum}: $($_.Exception.Message)"
        Write-Warning $msg
        $errors.Add($msg)
    }
}

if ($errors.Count -gt 0) { throw "Invoke-MaestroBump failed on $($errors.Count) PR(s):`n$($errors -join "`n")" }
exit 0
