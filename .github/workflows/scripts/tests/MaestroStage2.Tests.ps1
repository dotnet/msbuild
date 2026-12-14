Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$scriptsDir = Split-Path -Parent $PSScriptRoot
$repoRoot   = Resolve-Path (Join-Path $scriptsDir '..' '..' '..')
Import-Module (Join-Path $scriptsDir 'MaestroAutomationCommon.psm1') -Force

$passed = 0
$failed = 0

function Assert-Test([string]$Name, [scriptblock]$Body) {
    try { & $Body; $script:passed++; Write-Host "  [PASS] $Name" -ForegroundColor Green }
    catch { $script:failed++; Write-Host "  [FAIL] $Name :: $($_.Exception.Message)" -ForegroundColor Red }
}
function Assert-Throws([string]$Name, [scriptblock]$Body, [string]$Pattern = '') {
    $threw = $false; $msg = ''
    try { & $Body } catch { $threw = $true; $msg = $_.Exception.Message }
    if (-not $threw -or ($Pattern -and $msg -notmatch $Pattern)) {
        $script:failed++; Write-Host "  [FAIL] $Name :: thrown=$threw msg='$msg'" -ForegroundColor Red; return
    }
    $script:passed++; Write-Host "  [PASS] $Name" -ForegroundColor Green
}

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) "maestro-stage2-tests-$PID"
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

try {
    Write-Host '=== Stage 2 Input, Hash, Precedent & Read-Only Analyzer Tests ==='

    Assert-Test 'Normalized error hash is stable across OS paths, versions, and timestamps' {
        $h1 = Get-NormalizedErrorHash -Signatures @('D:\a\_work\1\s\src\Tasks\Foo.cs(12,5): error CS9057: version 5.14.0-1.26555.1 at 2026-12-01T10:00:00Z buildId=17001')
        $h2 = Get-NormalizedErrorHash -Signatures @('/__w/2/s/src/Tasks/Foo.cs(99,1): error CS9057: version 5.15.0-2.26600.9 at 2026-12-07T12:34:56Z buildId=18999')
        if ($h1 -ne $h2) { throw "Hashes differed: $h1 vs $h2" }
    }
    Assert-Throws 'Rejects wildcard in HeadRef' { Test-MaestroInputFormat -HeadRef 'darc-main-*' } 'Invalid Maestro head ref'

    Assert-Test 'Analyzer workflow is read-only, honors kill switch, guards head_sha, and validates pre-publish output' {
        $wfText = Get-Content (Join-Path $repoRoot '.github' 'workflows' 'maestro-pr-analyzer.agent.md') -Raw
        if ($wfText -match 'push-to-pull-request-branch') { throw 'Unexpected push-to-pull-request-branch in read-only analyzer' }
        if ($wfText -match '(?m)^\s*edit\s*:') { throw 'Unexpected tools.edit in read-only analyzer' }
        if ($wfText -match 'sqlite3:\*') { throw 'Agent should read pre-exported ledger-state.json rather than invoking sqlite3' }
        if ($wfText -notmatch "AUTOMATION_MODE -eq 'off'") { throw 'Analyzer must honor MAESTRO_AUTOMATION_MODE=off in pre-activation' }
        if ($wfText -notmatch '\$fb\.head_sha -ne \$env:EXPECTED_SHA') { throw 'Analyzer must verify failures.json.head_sha matches EXPECTED_SHA' }
        if ($wfText -notmatch 'Test-MaestroAnalyzerOutput\.ps1') { throw 'Analyzer must run Test-MaestroAnalyzerOutput.ps1 in safe-outputs.steps' }
    }

    $anOutScript = Join-Path $scriptsDir 'Test-MaestroAnalyzerOutput.ps1'
    $shaA = '1111111111111111111111111111111111111111'
    $shaB = '2222222222222222222222222222222222222222'
    Assert-Test 'Test-MaestroAnalyzerOutput accepts matching maestro_base_sha and rejects mismatch or mode=off' {
        $aoOk = Join-Path $tmp 'an_ok.json'
        @{ items = @(@{ type = 'add_comment'; body = 'ok'; data = @{ action = 'escalated'; maestro_base_sha = $shaA; error_hash = 'abcdef012345'; category = 'H'; failing_log_url = ''; precedent_prs = @() } }) } | ConvertTo-Json -Depth 6 | Set-Content $aoOk
        & $anOutScript -PrNumber '15875' -ExpectedSha $shaA -MaestroBaseSha $shaA -AgentOutputPath $aoOk -SkipLiveGitHubChecks | Out-Null

        $mismatchThrew = $false
        try { & $anOutScript -PrNumber '15875' -ExpectedSha $shaB -MaestroBaseSha $shaB -AgentOutputPath $aoOk -SkipLiveGitHubChecks | Out-Null } catch { $mismatchThrew = ($_.Exception.Message -match 'does not match dispatched input') }
        if (-not $mismatchThrew) { throw 'Expected maestro_base_sha mismatch to fail closed' }

        $offThrew = $false
        try { & $anOutScript -PrNumber '15875' -ExpectedSha $shaA -MaestroBaseSha $shaA -AgentOutputPath $aoOk -AutomationMode 'off' -SkipLiveGitHubChecks | Out-Null } catch { $offThrew = ($_.Exception.Message -match 'MAESTRO_AUTOMATION_MODE is off') }
        if (-not $offThrew) { throw 'Expected MAESTRO_AUTOMATION_MODE=off to fail closed' }
    }

    Assert-Test 'Tier 1 and Dispatcher share one serialized concurrency group to prevent rerequest races' {
        $t1Yaml   = Get-Content (Join-Path $repoRoot '.github' 'workflows' 'maestro-tier1-automation.yml') -Raw
        $dispYaml = Get-Content (Join-Path $repoRoot '.github' 'workflows' 'maestro-pr-dispatcher.yml') -Raw
        if ($t1Yaml -notmatch '(?m)^\s+group:\s*maestro-pr-sweep\s*$') { throw 'Tier 1 must use maestro-pr-sweep concurrency group' }
        if ($dispYaml -notmatch '(?m)^\s+group:\s*maestro-pr-sweep\s*$') { throw 'Dispatcher must use maestro-pr-sweep concurrency group' }
    }

    Assert-Test 'Advisor workflow is event-driven (no hourly schedule) and allows github-actions[bot] dispatch' {
        $advText = Get-Content (Join-Path $repoRoot '.github' 'workflows' 'maestro-pr-advisor.agent.md') -Raw
        if ($advText -match '(?m)^\s*schedule\s*:') { throw 'Advisor should be event-driven via dispatcher, not scheduled' }
        if ($advText -notmatch 'github-actions\[bot\]') { throw 'Advisor must allow github-actions[bot] dispatch' }
    }

    Assert-Test 'Dispatcher inline PowerShell parses with zero AST errors and guards active runs, conflicts, and per-PR throws' {
        $dispYaml = Get-Content (Join-Path $repoRoot '.github' 'workflows' 'maestro-pr-dispatcher.yml') -Raw
        if ($dispYaml -notmatch '(?s)run: \|\r?\n(.*)') { throw 'Missing run block in dispatcher YAML' }
        $body = ($Matches[1] -split '\r?\n' | ForEach-Object { $_ -replace '^          ', '' }) -join "`n"
        $tok = $null; $errs = $null
        [System.Management.Automation.Language.Parser]::ParseInput($body, [ref]$tok, [ref]$errs) | Out-Null
        if ($errs.Count -gt 0) { throw "Dispatcher PS AST errors: $($errs | Out-String)" }
        if ($body -notmatch 'maestro-pr-advisor\.agent\.lock\.yml') { throw 'Dispatcher missing Advisor dispatch' }
        if ($body -notmatch 'maestro-pr-analyzer\.agent\.lock\.yml') { throw 'Dispatcher missing Analyzer dispatch' }
        if ($body -notmatch 'alreadyRunningAnalyzer') { throw 'Dispatcher must skip PRs with an active Analyzer run' }
        if ($body -notmatch 'mergeable_state -eq ''dirty''') { throw 'Dispatcher must route merge-conflicting PRs without waiting for msbuild-pr' }
        if ($body -notmatch 'try\s*\{\s*\$failJson\s*=\s*&.*Get-MaestroPrFailures\.ps1') { throw 'Dispatcher must isolate Get-MaestroPrFailures throws per PR' }
    }

    Assert-Test 'agentics-maintenance.yml compaction schemas include fix_suggested and flaky_rerequested' {
        $maint = Get-Content (Join-Path $repoRoot '.github' 'workflows' 'agentics-maintenance.yml') -Raw
        $fixSugCount = ([regex]::Matches($maint, '"fix_suggested"')).Count
        $flakyCount  = ([regex]::Matches($maint, '"flaky_rerequested"')).Count
        if ($fixSugCount -lt 2 -or $flakyCount -lt 2) {
            throw "Expected both planning and apply compaction schemas to include fix_suggested ($fixSugCount) and flaky_rerequested ($flakyCount)"
        }
    }

    $precScript  = Join-Path $scriptsDir 'Find-MaestroPrecedents.ps1'
    $catalogPath = Join-Path $repoRoot '.github' 'skills' 'maestro-pr-triage' 'references' 'case-catalog.jsonl'
    Assert-Test 'Ranks #15491 top for Roslyn CS9057 failure' {
        $fb = Join-Path $tmp 'fb.json'
        @{ upstream = 'dotnet/roslyn'; base_ref = 'main'; pr_files = @('eng/Version.Details.xml'); failed_jobs = @(@{ name = 'Windows Core'; error_lines = @('CS9057: Analyzer references newer Roslyn') }); failed_tests = @() } | ConvertTo-Json -Depth 4 | Set-Content $fb
        $res = (& $precScript -FailureBundle $fb -Catalog $catalogPath -Top 5) | ConvertFrom-Json
        if ($res.matches[0].pr -ne 15491) { throw "Expected #15491, got $($res.matches[0].pr)" }
    }
    Assert-Test 'Ranks #15643 in top 3 for Roslyn bootstrap deps.json TypeInitializationException' {
        $fb = Join-Path $tmp 'fb2.json'
        @{ upstream = 'dotnet/roslyn'; base_ref = 'main'; pr_files = @('eng/Version.Details.xml', 'eng/Versions.props'); failed_jobs = @(@{ name = 'Windows Core'; error_lines = @('System.TypeInitializationException: Microsoft.CodeAnalysis deps.json bootstrap') }); failed_tests = @() } | ConvertTo-Json -Depth 4 | Set-Content $fb
        $res = (& $precScript -FailureBundle $fb -Catalog $catalogPath -Top 5) | ConvertFrom-Json
        $topPrs = @($res.matches[0..2] | ForEach-Object { $_.pr })
        if ($topPrs -notcontains 15643) { throw "Expected #15643 in top 3, got $($topPrs -join ', ')" }
    }
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "`nSummary: $passed passed, $failed failed."
if ($failed -gt 0) { exit 1 }
exit 0
