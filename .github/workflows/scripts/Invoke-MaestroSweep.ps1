[CmdletBinding()]
param(
    [string]$Repository = $env:REPO,
    [string]$AutomationMode = $(if ($env:AUTOMATION_MODE) { $env:AUTOMATION_MODE } else { 'live' }),
    [string]$FilterPr = $env:FILTER_PR,
    [string]$BranchesConfigPath = (Join-Path $PSScriptRoot '..' '..' 'maestro-branches.json'),
    [string]$ScriptsDir = $PSScriptRoot,
    [switch]$ForkTestMode,
    [string]$SourceBuildId = $env:SOURCE_BUILD_ID,
    [string]$TargetCheckName = $(if ($env:TARGET_CHECK_NAME) { $env:TARGET_CHECK_NAME } else { 'msbuild-pr' })
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

if ([string]::IsNullOrWhiteSpace($BranchesConfigPath)) { $BranchesConfigPath = Join-Path $ScriptsDir '..' '..' 'maestro-branches.json' }
if ([string]::IsNullOrWhiteSpace($TargetCheckName)) { $TargetCheckName = 'msbuild-pr' }

Import-Module (Join-Path $ScriptsDir 'MaestroAutomationCommon.psm1') -Force
Test-MaestroInputFormat -Repository $Repository
if (-not [string]::IsNullOrWhiteSpace($FilterPr)) { Test-MaestroInputFormat -Repository $Repository -PrNumber $FilterPr }
if (-not [string]::IsNullOrWhiteSpace($SourceBuildId)) { Test-MaestroInputFormat -Repository $Repository -BuildId $SourceBuildId }

$fixerLogin = 'msbuild-maestro-fixer[bot]'; $blockingLabels = Get-MaestroBlockingLabels
$activeStatuses = @('queued', 'in_progress', 'waiting', 'pending')
$maxGlobalActive = 3; $maxAttemptsPerSha = 2
$isShadow = ($AutomationMode -eq 'shadow' -and -not $ForkTestMode)
$errors = [System.Collections.Generic.List[string]]::new()

function Get-WorkflowRuns([string]$WorkflowFile) {
    $resp = Invoke-GhApiJson -Endpoint "repos/$Repository/actions/workflows/$WorkflowFile/runs?per_page=100"
    if ($null -eq $resp -or $null -eq $resp.PSObject.Properties['workflow_runs']) { throw "Failed to retrieve runs for $WorkflowFile" }
    return @($resp.workflow_runs)
}

function Find-BotComment([object[]]$CommentsDesc, [string]$RequiredKey, [scriptblock]$Predicate = $null) {
    foreach ($c in $CommentsDesc) {
        if ($null -eq $c.user -or $c.user.login -ne 'github-actions[bot]') { continue }
        $d = Get-MaestroCommentJson -Comment $c -RequiredKey $RequiredKey
        if ($null -ne $d -and ($null -eq $Predicate -or (& $Predicate $d $c))) { return [pscustomobject]@{ comment = $c; data = $d } }
    }
    return $null
}

function Get-RetryRunKey([object]$RetryData, [bool]$UseBuildId) {
    if ($UseBuildId) { return [string]$RetryData.build_id }
    if ($RetryData.PSObject.Properties['check_run_key'] -and -not [string]::IsNullOrWhiteSpace([string]$RetryData.check_run_key)) { return [string]$RetryData.check_run_key }
    return [string]$RetryData.build_id
}

function Test-CanRerequestFlaky([int]$PrNum, [string]$HeadSha, [string]$BaseRef, [string]$BuildId, [string]$MergeCommitSha, [object[]]$Comments, [object[]]$CommentsDesc, [object]$MsPr) {
    if ($null -ne (Find-BotComment $CommentsDesc 'flaky_rerequest_sha' { param($d) [string]$d.flaky_rerequest_sha -eq $HeadSha })) { return $false }
    if (Test-HasUnresolvedVerdictForSha -Repository $Repository -Comments $Comments -HeadSha $HeadSha -BaseRef $BaseRef -CurrentMsPr $MsPr -HoldOnly) {
        Write-Host "PR #${PrNum}: unresolved Advisor HOLD for $HeadSha; skipping flaky rerequest."; return $false
    }
    if (-not $ForkTestMode) {
        $nonCi = (& (Join-Path $ScriptsDir 'Test-MaestroCleanChecks.ps1') -Repository $Repository -PrNumber "$PrNum" -BranchesConfigPath $BranchesConfigPath -SkipCiChecks) | ConvertFrom-Json
        if ([string]$nonCi.head_sha -ne $HeadSha) {
            Write-Host "PR #${PrNum}: head moved mid-sweep ($HeadSha -> $($nonCi.head_sha)); skipping flaky rerequest."; return $false
        }
        if ($nonCi.deterministic_verdict -ne 'CLEAR') {
            $holdSummary = (@($nonCi.holds) | ForEach-Object { "$($_.hold_type): $($_.reason)" }) -join '; '
            Write-Host "PR #${PrNum}: non-CI hold(s) ($holdSummary); skipping flaky rerequest."; return $false
        }
        if ([string]::IsNullOrWhiteSpace($BuildId)) { Write-Warning "PR #${PrNum}: missing AzDO buildId; skipping flaky rerequest."; return $false }
        try { [void](Test-AzdoBuildFreshness -BuildId $BuildId -ExpectedHeadSha $HeadSha -ExpectedMergeCommitSha $MergeCommitSha -PrNumber "$PrNum") }
        catch { Write-Warning "PR #${PrNum}: AzDO freshness check failed ($($_.Exception.Message)); skipping flaky rerequest."; return $false }
    }
    return $true
}

# Fail closed if workflow run history cannot be loaded.
$advisorRuns  = @(Get-WorkflowRuns 'maestro-pr-advisor.agent.lock.yml')
$analyzerRuns = @(Get-WorkflowRuns 'maestro-pr-analyzer.agent.lock.yml')
$activeCount  = @(@($advisorRuns + $analyzerRuns) | Where-Object { $_.status -in $activeStatuses }).Count
Write-Output "Active Maestro LLM runs: $activeCount / $maxGlobalActive"

$rawPrs = if (-not [string]::IsNullOrWhiteSpace($FilterPr)) { @(Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$FilterPr") }
          else { @(Invoke-GhApiPagedJson -Endpoint "repos/$Repository/pulls?state=open" -MaxPages 5) }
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
        if (@($pr.labels | ForEach-Object { $_.name } | Where-Object { $_ -in $blockingLabels }).Count -gt 0) { continue }

        $reviews = Get-MaestroLatestReviews -Repository $Repository -PrNumber "$prNum" -MaxPages 10
        if ($reviews.has_changes_requested) { continue }

        $prov = if ($ForkTestMode) { [pscustomobject]@{ status = 'pure_maestro'; last_actor = $pr.user.login; fixer_shas = @() } }
                else { Get-MaestroBranchProvenance -Repository $Repository -HeadRef $headRef -ExpectedHeadSha $headSha -FixerActorLogin $fixerLogin }
        if ($prov.status -notin @('pure_maestro', 'ai_modified')) { continue }

        $fullPr = Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$prNum"
        if ($fullPr.head.sha -ne $headSha) { continue }
        $mergeCommitSha = if ($fullPr.PSObject.Properties['merge_commit_sha'] -and $null -ne $fullPr.merge_commit_sha) { [string]$fullPr.merge_commit_sha } else { '' }
        $isConflict     = ($fullPr.mergeable_state -eq 'dirty' -or $fullPr.mergeable -eq $false)

        $comments     = @(Invoke-GhApiPagedJson -Endpoint "repos/$Repository/issues/$prNum/comments" -MaxPages 20)
        $commentsDesc = @($comments | Sort-Object id -Descending)
        $msPr         = Get-MaestroLatestCheckRun -Repository $Repository -HeadSha $headSha -CheckName $TargetCheckName -AnyApp:$ForkTestMode
        if (-not $isConflict -and ($null -eq $msPr -or $msPr.status -ne 'completed')) { continue }

        $detailsUrl    = if ($null -ne $msPr -and $msPr.PSObject.Properties['details_url'] -and $null -ne $msPr.details_url) { [string]$msPr.details_url } else { '' }
        $msHtmlUrl     = if ($null -ne $msPr -and $msPr.PSObject.Properties['html_url'] -and $null -ne $msPr.html_url) { [string]$msPr.html_url } else { '' }
        $hasBuildId    = (-not $isConflict -and $detailsUrl -match 'buildId=(\d+)')
        $buildId       = if ($hasBuildId) { $Matches[1] } elseif ($ForkTestMode -and -not [string]::IsNullOrWhiteSpace($SourceBuildId)) { $SourceBuildId } else { '' }
        $currentRunKey = if ($isConflict) { "conflict:$headSha" } elseif ($hasBuildId) { $buildId } else { "$($msPr.id)@$($msPr.completed_at)" }
        $runLink       = if ($isConflict) { [string]$pr.html_url } elseif (-not [string]::IsNullOrWhiteSpace($detailsUrl)) { $detailsUrl } else { $msHtmlUrl }

        # 1. Unified Post-Rerun Completion Reporter (known_flaky_test / transient_infra / agent_flaky).
        if (-not $isConflict) {
            $priorHit = Find-BotComment $commentsDesc 'flaky_rerequest_sha' {
                param($d)
                $st = if ($d.PSObject.Properties['status']) { [string]$d.status } else { 'confirmed' }
                [string]$d.flaky_rerequest_sha -eq $headSha -and $st -eq 'confirmed' -and [string]$d.kind -in @('known_flaky_test', 'flaky_test', 'transient_infra', 'agent_flaky')
            }
            if ($null -ne $priorHit) {
                $priorRetry = $priorHit.data; $prevRunKey = Get-RetryRunKey $priorRetry $hasBuildId; $kind = [string]$priorRetry.kind
                if ($currentRunKey -ne $prevRunKey) {
                    $alreadyRep = ($null -ne (Find-BotComment $commentsDesc 'flaky_rerun_reported_id' { param($d) [string]$d.flaky_rerun_reported_id -eq $currentRunKey })) -or
                                  ($null -ne (Find-BotComment $commentsDesc 'agent_flaky_reported_id' { param($d) [string]$d.agent_flaky_reported_id -eq $currentRunKey }))
                    if (-not $alreadyRep) {
                        $outcome = if ($msPr.conclusion -eq 'success') { 'succeeded' } else { 'failed' }
                        $diagUrl = if ($priorRetry.PSObject.Properties['analysis_url'] -and [string]$priorRetry.analysis_url -match '^https://github\.com/') { [string]$priorRetry.analysis_url } else { '' }
                        $diagRef = if ($diagUrl) { " ([original diagnosis]($diagUrl))" } else { '' }
                        $mData   = [ordered]@{ flaky_rerun_reported_id = $currentRunKey; prev_id = $prevRunKey; head_sha = $headSha; outcome = $outcome; kind = $kind }
                        if ($kind -eq 'agent_flaky' -and $outcome -ne 'succeeded') { $mData['tier2_escalated_sha'] = $headSha }
                        $rMsg = if ($msPr.conclusion -eq 'success') {
                            "Re-requested [``$TargetCheckName`` (#$currentRunKey)]($runLink) **succeeded** on ``$($headSha.Substring(0,8))`` — the single retry resolved the prior ``$kind`` failure (#$prevRunKey)$diagRef."
                        } elseif ($kind -eq 'agent_flaky') {
                            "@dotnet/kitten Re-requested [``$TargetCheckName`` (#$currentRunKey)]($runLink) **still failed** (``$($msPr.conclusion)``) on ``$($headSha.Substring(0,8))`` — the single flaky rerun did **not** resolve the failure$diagRef. **Human investigation required.**"
                        } else {
                            "Re-requested [``$TargetCheckName`` (#$currentRunKey)]($runLink) **still failed** (``$($msPr.conclusion)``) on ``$($headSha.Substring(0,8))`` — the single retry did not resolve the prior ``$kind`` failure (#$prevRunKey)."
                        }
                        [void](Publish-MaestroComment -Repository $Repository -PrNumber "$prNum" -Message $rMsg -Data $mData -ShadowMode:$isShadow)
                    }
                    if ($msPr.conclusion -ne 'success' -and $kind -eq 'agent_flaky') { continue }
                }
            }
        }

        # 2. Post-Bump Reporter (reads versions directly from reachable Fixer commit diff — no silent comment needed).
        if (-not $isConflict -and $prov.status -eq 'ai_modified') {
            $fixerShas = @($prov.fixer_shas); $fixerSha = $null
            for ($fi = $fixerShas.Count - 1; $fi -ge 0; $fi--) {
                $candSha = [string]$fixerShas[$fi]
                try {
                    $cmp = Invoke-GhApiJson -Endpoint "repos/$Repository/compare/${candSha}...${headSha}"
                    if ($null -ne $cmp -and $cmp.status -in @('ahead', 'identical')) { $fixerSha = $candSha; break }
                } catch {}
            }
            if (-not [string]::IsNullOrWhiteSpace($fixerSha)) {
                $fc = Invoke-GhApiJson -Endpoint "repos/$Repository/commits/$fixerSha"
                $files = @($fc.files); $vpFile = $files | Where-Object { $_.filename -eq 'eng/Versions.props' } | Select-Object -First 1
                $vpPatch = if ($null -ne $vpFile -and $vpFile.PSObject.Properties['patch'] -and $null -ne $vpFile.patch) { [string]$vpFile.patch } else { '' }
                if ($files.Count -eq 1 -and $vpPatch -match '(?m)^-[^\n]*<VersionPrefix>([^<]+)</VersionPrefix>' -and $vpPatch -match '(?m)^\+[^\n]*<VersionPrefix>([^<]+)</VersionPrefix>') {
                    $oldV = ([regex]::Match($vpPatch, '(?m)^-[^\n]*<VersionPrefix>([^<]+)</VersionPrefix>')).Groups[1].Value
                    $newV = ([regex]::Match($vpPatch, '(?m)^\+[^\n]*<VersionPrefix>([^<]+)</VersionPrefix>')).Groups[1].Value
                    $ruleUrl = "https://github.com/$Repository/blob/$baseRef/.vsts-dotnet-ci.yml"
                    $commitUrl = "https://github.com/$Repository/pull/$prNum/commits/$fixerSha"
                    $bid = if (-not [string]::IsNullOrWhiteSpace($buildId)) { $buildId } else { [string]$msPr.id }
                    if ($msPr.conclusion -eq 'success') {
                        if ($null -eq (Find-BotComment $commentsDesc 'tier1_reported_sha' { param($d) [string]$d.tier1_reported_sha -eq $headSha })) {
                            $msg = "@dotnet/kitten Applied servicing ``VersionPrefix`` bump (``$oldV`` → ``$newV``) per [``.vsts-dotnet-ci.yml``]($ruleUrl) and ``$TargetCheckName`` is green. **Human review and approval required.**`n`n- **Change:** [``eng/Versions.props`` commit ``$($fixerSha.Substring(0,8))``]($commitUrl)`n- **Verification:** [``$TargetCheckName`` build #$bid]($runLink) succeeded on ``$($headSha.Substring(0,8))``."
                            [void](Publish-MaestroComment -Repository $Repository -PrNumber "$prNum" -Message $msg -Data ([ordered]@{ tier1_reported_sha = $headSha; pushed_sha = $fixerSha; build_id = $bid }) -ShadowMode:$isShadow)
                        }
                        continue
                    } elseif ($msPr.conclusion -in @('failure', 'timed_out') -and $null -eq (Find-BotComment $commentsDesc 'tier1_failed_reported_build' { param($d) [string]$d.tier1_failed_reported_build -eq $bid })) {
                        $msg = "Applied servicing ``VersionPrefix`` bump (``$oldV`` → ``$newV``) in [``$($fixerSha.Substring(0,8))``]($commitUrl), but [``$TargetCheckName`` build #$bid]($runLink) **still failed** (``$($msPr.conclusion)``) on ``$($headSha.Substring(0,8))``."
                        [void](Publish-MaestroComment -Repository $Repository -PrNumber "$prNum" -Message $msg -Data ([ordered]@{ tier1_failed_reported_build = $bid; head_sha = $headSha; pushed_sha = $fixerSha }) -ShadowMode:$isShadow)
                    }
                }
            }
        }

        # 3. Green & Mergeable pure-Maestro PR -> Event-Driven Advisor Dispatch.
        if (-not $isConflict -and $msPr.conclusion -eq 'success' -and $prov.status -eq 'pure_maestro') {
            if (@($advisorRuns | Where-Object { $_.display_title -match "^maestro-advise #$prNum\b" -and $_.status -in $activeStatuses }).Count -gt 0) { Write-Output "PR #${prNum}: Advisor run already active; skipping."; continue }
            if ($baseRef -notmatch '^(main|vs[0-9]+\.[0-9]+)$' -or (-not $ForkTestMode -and [string]$pr.title -notmatch '^\[.+\] (Update dependencies from |Source code updates from dotnet/dotnet)')) { continue }
            $needed = if ($baseRef -eq 'main') { 1 } else { 2 }
            if ($reviews.maintainer_approvals -ge $needed) { continue }
            if (Test-HasUnresolvedVerdictForSha -Repository $Repository -Comments $comments -HeadSha $headSha -BaseRef $baseRef -CurrentMsPr $msPr) { continue }
            if ($activeCount -ge $maxGlobalActive) { Write-Output "Global LLM cap reached ($activeCount/$maxGlobalActive); deferring Advisor for PR #$prNum."; continue }
            Write-Output "Dispatching Stage 1 Advisor for green PR #$prNum ($baseRef $upstream @ $($headSha.Substring(0,8)))"
            & gh workflow run maestro-pr-advisor.agent.lock.yml --repo $Repository -f "pr_number=$prNum"
            $activeCount++; continue
        }

        if (-not $isConflict -and $msPr.conclusion -notin @('failure', 'timed_out')) { continue }

        # 4. Failing or Conflicting PR: check latest verified Analyzer verdict via last gh-aw footer run_id.
        $latestAnalyzerComment = $null; $latestAnalyzerData = $null
        foreach ($c in $commentsDesc) {
            if ($null -eq $c.user -or $c.user.login -ne 'github-actions[bot]') { continue }
            $runLinks = @([regex]::Matches([string]$c.body, "https://github\.com/$([regex]::Escape($Repository))/actions/runs/(\d+)"))
            if ($runLinks.Count -eq 0) { continue }
            try {
                $run = Invoke-GhApiJson -Endpoint "repos/$Repository/actions/runs/$($runLinks[-1].Groups[1].Value)"
                if ($null -ne $run -and $run.path -eq '.github/workflows/maestro-pr-analyzer.agent.lock.yml' -and $run.display_title -match "^maestro-analyze #$prNum ") {
                    $latestAnalyzerComment = $c; $latestAnalyzerData = Get-MaestroCommentJson -Comment $c -RequiredKey 'action'; break
                }
            } catch {}
        }

        if ($null -ne $latestAnalyzerData -and $latestAnalyzerData.PSObject.Properties['maestro_base_sha'] -and [string]$latestAnalyzerData.maestro_base_sha -eq $headSha) {
            $diagLogUrl  = if ($latestAnalyzerData.PSObject.Properties['failing_log_url']) { [string]$latestAnalyzerData.failing_log_url } else { '' }
            $diagBid     = if ($diagLogUrl -match 'buildId=(\d+)') { $Matches[1] } else { '' }
            $diagErr     = if ($latestAnalyzerData.PSObject.Properties['error_hash']) { [string]$latestAnalyzerData.error_hash } else { '' }
            $diagMatches = $ForkTestMode -or ($isConflict -and $diagErr -match '^conflict:') -or (-not $isConflict -and -not [string]::IsNullOrWhiteSpace($buildId) -and $diagBid -eq $buildId)
            if ($diagMatches -and $latestAnalyzerData.action -eq 'rerequest_flaky' -and -not $isConflict -and $null -ne $msPr) {
                $diagUrl = [string]$latestAnalyzerComment.html_url
                $priorClaim = Find-BotComment $commentsDesc 'flaky_rerequest_sha' { param($d) [string]$d.flaky_rerequest_sha -eq $headSha }
                if ($null -ne $priorClaim) {
                    # Escalate once to @dotnet/kitten without issuing another rerequest if the prior retry already failed OR left an unconfirmed claim.
                    $pKey = Get-RetryRunKey $priorClaim.data $hasBuildId
                    $pSt  = if ($priorClaim.data.PSObject.Properties['status']) { [string]$priorClaim.data.status } else { 'confirmed' }
                    $needsEscalation = ($pSt -ne 'confirmed') -or ($pKey -ne $currentRunKey)
                    if ($needsEscalation -and $null -eq (Find-BotComment $commentsDesc 'tier2_escalated_sha' { param($d) [string]$d.tier2_escalated_sha -eq $headSha })) {
                        $reasonText = if ($pSt -ne 'confirmed') { "the single per-SHA retry claim on ``$($headSha.Substring(0,8))`` could not be confirmed (status=``$pSt``)" } else { "the single per-SHA retry on ``$($headSha.Substring(0,8))`` already failed" }
                        [void](Publish-MaestroComment -Repository $Repository -PrNumber "$prNum" `
                            -Message "@dotnet/kitten [Diagnosis]($diagUrl) recommended a flaky rerun for [``$TargetCheckName`` (#$currentRunKey)]($runLink), but $reasonText. **Human investigation required.**" `
                            -Data ([ordered]@{ tier2_escalated_sha = $headSha; error_hash = $diagErr; build_id = $buildId }) -ShadowMode:$isShadow)
                    }
                    continue
                }
                if (Test-CanRerequestFlaky $prNum $headSha $baseRef $buildId $mergeCommitSha $comments $commentsDesc $msPr) {
                    $suiteId = [long]$msPr.check_suite.id
                    Invoke-MaestroClaimedRerequest -Repository $Repository -PrNumber "$prNum" -SuiteId $suiteId `
                        -Metadata ([ordered]@{ flaky_rerequest_sha = $headSha; build_id = $buildId; check_run_key = $currentRunKey; suite_id = $suiteId; kind = 'agent_flaky'; analysis_url = $diagUrl }) `
                        -ClaimMessage "Requesting single ``$TargetCheckName`` rerun after [diagnosis]($diagUrl) identified an unrelated flaky failure." `
                        -ConfirmedMessage "Re-requested ``$TargetCheckName`` once after [diagnosis]($diagUrl) identified an unrelated flaky failure. Will report the outcome once the rerun completes." `
                        -ShadowMode:$isShadow
                }
                continue
            }
            if ($diagMatches -and $latestAnalyzerData.action -in @('suggest_fix', 'escalated')) {
                Write-Output "PR #${prNum}: already analyzed for $headSha / build '$buildId' (action=$($latestAnalyzerData.action)); skipping."; continue
            }
        }

        if (@($analyzerRuns | Where-Object { $_.display_title -match "^maestro-analyze #$prNum\b" -and $_.status -in $activeStatuses }).Count -gt 0) {
            Write-Output "PR #${prNum}: Analyzer run already active; skipping."; continue
        }
        if (-not $isConflict -and $null -ne (Find-BotComment $commentsDesc 'flaky_rerequest_sha' {
            param($d)
            $st = if ($d.PSObject.Properties['status']) { [string]$d.status } else { 'confirmed' }
            [string]$d.flaky_rerequest_sha -eq $headSha -and $st -eq 'confirmed' -and (Get-RetryRunKey $d $hasBuildId) -eq $currentRunKey
        })) {
            Write-Output "PR #${prNum}: confirmed flaky retry for $currentRunKey is awaiting completion; deferring Analyzer."; continue
        }

        $failParams = @{ Repository = $Repository; PrNumber = "$prNum" }
        if (-not [string]::IsNullOrWhiteSpace($buildId)) { $failParams.BuildId = $buildId }
        if ($ForkTestMode -and -not [string]::IsNullOrWhiteSpace($SourceBuildId)) { $failParams.AllowHistoricalReplay = $true }
        try { $failJson = (& (Join-Path $ScriptsDir 'Get-MaestroPrFailures.ps1') @failParams) | ConvertFrom-Json }
        catch { Write-Warning "PR #${prNum}: skipping failure extraction ($($_.Exception.Message))"; continue }
        if ($failJson.version_bump_only) { Write-Output "PR #${prNum}: version_bump_only failure; deferring to bump job."; continue }

        # Deterministic Tier 1 Flaky Rerun (zero LLM, unified guarded path).
        if (-not $isConflict -and $prov.status -eq 'pure_maestro' -and $null -ne $msPr -and -not [string]::IsNullOrWhiteSpace($buildId) -and
            (Test-CanRerequestFlaky $prNum $headSha $baseRef $buildId $mergeCommitSha $comments $commentsDesc $msPr)) {
            $flakyRepo = if ($ForkTestMode -and -not [string]::IsNullOrWhiteSpace($SourceBuildId)) { 'dotnet/msbuild' } else { $Repository }
            $flaky = Test-MaestroFlakyOnly -Repository $flakyRepo -FailureBundle $failJson
            if ($flaky.is_known_flaky_only) {
                $suiteId = [long]$msPr.check_suite.id
                $details = if ($flaky.kind -eq 'transient_infra') { "- $($flaky.reason)" } else { (@($flaky.matched_tests) | ForEach-Object { "- ``$($_.test)`` (#$($_.issue_number))" }) -join "`n" }
                Invoke-MaestroClaimedRerequest -Repository $Repository -PrNumber "$prNum" -SuiteId $suiteId `
                    -Metadata ([ordered]@{ flaky_rerequest_sha = $headSha; build_id = $buildId; check_run_key = $currentRunKey; suite_id = $suiteId; kind = $flaky.kind }) `
                    -ClaimMessage "Requesting single ``$TargetCheckName`` rerun ($($flaky.kind), zero build errors):`n$details" `
                    -ConfirmedMessage "Re-requested ``$TargetCheckName`` once ($($flaky.kind), zero build errors):`n$details" `
                    -ShadowMode:$isShadow
                continue
            }
        }

        # Stage 2 Analyzer Dispatch (per-SHA cap 2, global active cap 3).
        $errHash = [string]$failJson.error_hash
        $shaAttempts = @($analyzerRuns | Where-Object { $_.display_title -match "^maestro-analyze #$prNum .* m=$headSha " }).Count
        if ($shaAttempts -ge $maxAttemptsPerSha) {
            if ($null -eq (Find-BotComment $commentsDesc 'tier2_escalated_sha' { param($d) [string]$d.tier2_escalated_sha -eq $headSha })) {
                $fJobs   = @($failJson.failed_jobs)
                $failUrl = if ($fJobs.Count -gt 0) { [string]$fJobs[0].log_url } elseif ($failJson.PSObject.Properties['build_url'] -and $failJson.build_url) { [string]$failJson.build_url } else { [string]$pr.html_url }
                $escMsg  = "@dotnet/kitten Automated failure analysis reached its retry cap for error ``$errHash``. **Human investigation required.**`n`n- **Failing CI / PR:** [``$TargetCheckName``]($failUrl)"
                [void](Publish-MaestroComment -Repository $Repository -PrNumber "$prNum" -Message $escMsg -Data ([ordered]@{ tier2_escalated_sha = $headSha; error_hash = $errHash }) -ShadowMode:$isShadow)
            }
            continue
        }
        if ($activeCount -ge $maxGlobalActive) { Write-Output "Global LLM cap reached ($activeCount/$maxGlobalActive); deferring Analyzer for PR #$prNum."; continue }

        $nextAttempt = $shaAttempts + 1
        Write-Output "Dispatching Stage 2 Analyzer for PR #$prNum ($baseRef $upstream err=$errHash attempt=$nextAttempt)"
        $dispatchArgs = [System.Collections.Generic.List[string]]@(
            'workflow', 'run', 'maestro-pr-analyzer.agent.lock.yml', '--repo', $Repository,
            '-f', "pr_number=$prNum", '-f', "expected_head_sha=$headSha", '-f', "maestro_base_sha=$headSha",
            '-f', "head_ref=$headRef", '-f', "base_ref=$baseRef", '-f', "upstream=$upstream",
            '-f', "error_hash=$errHash", '-f', "attempt_number=$nextAttempt"
        )
        if ($ForkTestMode) {
            $dispatchArgs.Add('-f'); $dispatchArgs.Add('fork_test_mode=true')
            if (-not [string]::IsNullOrWhiteSpace($SourceBuildId)) { $dispatchArgs.Add('-f'); $dispatchArgs.Add("source_build_id=$SourceBuildId") }
        }
        & gh @dispatchArgs
        $activeCount++
    } catch {
        $msg = "PR #${prNum}: $($_.Exception.Message)"
        Write-Warning $msg
        $errors.Add($msg)
    }
}

if ($errors.Count -gt 0) { throw "Invoke-MaestroSweep failed on $($errors.Count) PR(s):`n$($errors -join "`n")" }
exit 0
