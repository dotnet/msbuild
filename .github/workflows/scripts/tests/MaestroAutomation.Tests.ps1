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

function Import-ScriptFunctions([string]$Path, [string[]]$Names) {
    $tok = $null; $errs = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tok, [ref]$errs)
    if ($errs.Count -gt 0) { throw "Parse errors in ${Path}: $($errs | Out-String)" }
    foreach ($fn in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in $Names }, $true)) {
        Invoke-Expression ($fn.Extent.Text -replace '^function\s+', 'function script:')
    }
}

$cleanScript = Join-Path $scriptsDir 'Test-MaestroCleanChecks.ps1'
$bumpScript  = Join-Path $scriptsDir 'Invoke-MaestroVersionBump.ps1'
$flakyScript = Join-Path $scriptsDir 'Test-MaestroFlakyFailure.ps1'
$advOutScript = Join-Path $scriptsDir 'Test-MaestroAdvisorOutput.ps1'
$anOutScript = Join-Path $scriptsDir 'Test-MaestroAnalyzerOutput.ps1'
$precScript  = Join-Path $scriptsDir 'Find-MaestroPrecedents.ps1'
$catalogPath = Join-Path $repoRoot '.github' 'skills' 'maestro-pr-triage' 'references' 'case-catalog.jsonl'

Import-ScriptFunctions $cleanScript @('Compare-SemVerVersion', 'Get-ManifestVersionIssues')
Import-ScriptFunctions $flakyScript @('Test-IsTransientInfraMessage', 'Get-RecordErrorMessages', 'Test-JobFlakyOrInfraClassification')

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) "maestro-automation-tests-$PID"
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

try {
    Write-Host '=== Maestro Automation Tests ==='

    Assert-Test 'maestro-branches.json and case-catalog.jsonl parse cleanly' {
        $cfg = Get-Content (Join-Path $repoRoot '.github' 'maestro-branches.json') -Raw | ConvertFrom-Json
        if ($cfg.branches.main.status -ne 'active' -or $cfg.branches.'vs18.9'.requiresVersionPrefixBump -ne $true -or $cfg.branches.'vs18.12'.requiresVersionPrefixBump -ne $false) {
            throw 'Unexpected branch policy in maestro-branches.json'
        }
        if ('dotnet/roslyn' -in @($cfg.branches.'vs18.9'.allowedAutoDeps)) { throw 'roslyn must not be auto-allowed on vs18.9' }
        $rows = @(Get-Content $catalogPath | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json })
        if ($rows.Count -lt 100) { throw "Unexpectedly small catalog: $($rows.Count)" }
    }

    Assert-Test 'Invoke-MaestroVersionBump preserves inline release/comment byte-for-byte, is idempotent, and no-ops without check' {
        $baseV = Join-Path $tmp 'base.props'; $prV = Join-Path $tmp 'pr.props'; $ciY = Join-Path $tmp 'ci.yml'
        $xml = "<Project>`n  <PropertyGroup>`n    <VersionPrefix>18.9.27</VersionPrefix><DotNetFinalVersionKind>release</DotNetFinalVersionKind><!-- Keep next to VersionPrefix to create a conflict in forward-flow -->`n  </PropertyGroup>`n</Project>`n"
        [System.IO.File]::WriteAllText($baseV, $xml, [System.Text.UTF8Encoding]::new($false))
        [System.IO.File]::WriteAllText($prV, $xml, [System.Text.UTF8Encoding]::new($false))
        '  - job: CheckVersionBumpOnReleaseBranches' | Set-Content $ciY

        $r1 = (& $bumpScript -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY) | ConvertFrom-Json
        if ($r1.action -ne 'bumped' -or $r1.new_version -ne '18.9.28') { throw "Unexpected bump: $($r1 | ConvertTo-Json -Compress)" }
        if ([System.IO.File]::ReadAllText($prV) -ne $xml.Replace('18.9.27', '18.9.28')) { throw 'Inline formatting not preserved byte-for-byte' }
        if (((& $bumpScript -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY) | ConvertFrom-Json).action -ne 'noop') { throw 'Expected idempotent noop' }

        Copy-Item $baseV $prV -Force
        '  - job: WindowsFull' | Set-Content $ciY
        if (((& $bumpScript -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY) | ConvertFrom-Json).action -ne 'noop') { throw 'Expected noop when CI check absent' }
    }

    $sha = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
    $mkHold = {
        param([string]$Type, [string]$RefsJson = '[]')
        [pscustomobject]@{
            user       = [pscustomobject]@{ login = 'github-actions[bot]' }
            created_at = '2026-12-14T10:00:00Z'
            body       = "HOLD`n``````json`n{`"verdict`":`"HOLD`",`"hold_type`":`"$Type`",`"blocking_refs`":$RefsJson,`"head_sha`":`"$sha`"}`n``````"
        }
    }

    Assert-Test 'HOLD dedupe keeps recent_revert deduped and invalidates resolved incoming_pr, refreshed stale_base, and lifted lockdown' {
        if (-not (Test-HasUnresolvedVerdictForSha -Comments @(& $mkHold 'recent_revert' '["dotnet/msbuild#15534"]') -HeadSha $sha -IssueStateResolver { 'closed' })) {
            throw 'recent_revert HOLD must stay deduplicated'
        }
        $inc = & $mkHold 'incoming_pr' '["dotnet/msbuild#15540"]'
        if (-not (Test-HasUnresolvedVerdictForSha -Comments @($inc) -HeadSha $sha -IssueStateResolver { 'open' }) -or
            (Test-HasUnresolvedVerdictForSha -Comments @($inc) -HeadSha $sha -IssueStateResolver { 'closed' })) {
            throw 'incoming_pr HOLD invalidation mismatch'
        }
        $stale = & $mkHold 'stale_base'
        if (-not (Test-HasUnresolvedVerdictForSha -Comments @($stale) -HeadSha $sha -CurrentMsPr ([pscustomobject]@{ completed_at = '2026-12-14T09:30:00Z' })) -or
            (Test-HasUnresolvedVerdictForSha -Comments @($stale) -HeadSha $sha -CurrentMsPr ([pscustomobject]@{ completed_at = '2026-12-14T11:00:00Z' }))) {
            throw 'stale_base HOLD invalidation mismatch'
        }
        $lock = & $mkHold 'lockdown'
        if (-not (Test-HasUnresolvedVerdictForSha -Comments @($lock) -HeadSha $sha -BaseRef 'main' -LockdownActiveResolver { $true }) -or
            (Test-HasUnresolvedVerdictForSha -Comments @($lock) -HeadSha $sha -BaseRef 'main' -LockdownActiveResolver { $false })) {
            throw 'lockdown HOLD invalidation mismatch'
        }
        $clear = [pscustomobject]@{ user = [pscustomobject]@{ login = 'github-actions[bot]' }; created_at = '2026-12-14T10:00:00Z'; body = "CLEAR`n``````json`n{`"verdict`":`"CLEAR`",`"hold_type`":`"none`",`"blocking_refs`":[],`"head_sha`":`"$sha`"}`n``````" }
        if (Test-HasUnresolvedVerdictForSha -Comments @($clear) -HeadSha $sha -HoldOnly) { throw 'HoldOnly must return false for CLEAR' }
    }

    $infraPats = @('The hosted runner lost communication', 'The HTTP request timed out')

    Assert-Test 'Test-JobFlakyOrInfraClassification handles job-level infra, upload-timeout masking, and unexplained task/job errors' {
        $jInfra = [pscustomobject]@{ name = 'Linux Core'; issues = @([pscustomobject]@{ type = 'error'; message = 'The hosted runner lost communication with the server.' }) }
        $tCanc  = [pscustomobject]@{ type = 'Task'; name = 'Build (with stage2)'; result = 'canceled'; issues = @() }
        if ((Test-JobFlakyOrInfraClassification -Job $jInfra -JobTasks @($tCanc) -Patterns $infraPats).classification -ne 'transient_infra') { throw 'Job-level infra not recognized' }

        $jEmpty = [pscustomobject]@{ name = 'macOS Core'; issues = @() }
        $tTest  = [pscustomobject]@{ type = 'Task'; name = 'Build (with stage2)'; result = 'failed'; issues = @([pscustomobject]@{ type = 'error'; message = 'XUnit(0,0): error : Tests failed: foo.html' }) }
        $tUp    = [pscustomobject]@{ type = 'Task'; name = 'Publish Artifact: logs'; result = 'failed'; issues = @([pscustomobject]@{ type = 'error'; message = 'The HTTP request timed out' }) }
        if ((Test-JobFlakyOrInfraClassification -Job $jEmpty -JobTasks @($tTest, $tUp) -Patterns $infraPats).classification -ne 'needs_trx') { throw 'Upload timeout must not mask failed test task' }

        $tCov = [pscustomobject]@{ type = 'Task'; name = 'Process coverage reports'; result = 'failed'; issues = @([pscustomobject]@{ type = 'error'; message = 'Coverage tool crashed' }) }
        if ((Test-JobFlakyOrInfraClassification -Job $jEmpty -JobTasks @($tTest, $tCov) -Patterns $infraPats).classification -ne 'reject') { throw 'Unexplained non-test task must fail closed' }

        $tContErr = [pscustomobject]@{ type = 'Task'; name = 'Publish Artifact: logs'; result = 'succeededWithIssues'; issues = @([pscustomobject]@{ type = 'error'; message = 'Artifact upload permission denied' }) }
        if ((Test-JobFlakyOrInfraClassification -Job $jEmpty -JobTasks @($tTest, $tContErr) -Patterns $infraPats).classification -ne 'reject') { throw 'continueOnError task with non-infra error must fail closed' }

        $jDisk = [pscustomobject]@{ name = 'Windows Core'; issues = @([pscustomobject]@{ type = 'error'; message = 'Out of disk space initializing workspace' }) }
        if ((Test-JobFlakyOrInfraClassification -Job $jDisk -JobTasks @($tTest) -Patterns $infraPats).classification -ne 'reject') { throw 'Unexplained job-level error must fail closed' }
    }

    Assert-Test 'Read-BoundedTrxFailedTests streams failed tests and rejects oversized TRX entries' {
        $okZip = Join-Path $tmp 'trx.zip'
        $fs = [System.IO.File]::Create($okZip)
        try {
            $za = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
            try {
                $sw = New-Object System.IO.StreamWriter(($za.CreateEntry('results/sample.trx')).Open())
                try { $sw.Write('<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results><UnitTestResult testName="NS.Pass" outcome="Passed" /><UnitTestResult testName="NS.Flaky" outcome="Failed" /></Results></TestRun>') }
                finally { $sw.Dispose() }
            } finally { $za.Dispose() }
        } finally { $fs.Dispose() }

        $res = @(Read-BoundedTrxFailedTests -ZipPath $okZip)
        if ($res.Count -ne 1 -or $res[0] -ne 'NS.Flaky') { throw "Unexpected TRX result: $($res -join ',')" }
        $threw = $false
        try { Read-BoundedTrxFailedTests -ZipPath $okZip -MaxSingleTrxBytes 50 | Out-Null } catch { $threw = ($_.Exception.Message -match 'exceeds limit') }
        if (-not $threw) { throw 'Expected oversized TRX to be rejected' }
    }

    Assert-Test 'Get-NormalizedErrorHash is stable across OS paths, versions, and timestamps' {
        $h1 = Get-NormalizedErrorHash -Signatures @('D:\a\_work\1\s\src\Tasks\Foo.cs(12,5): error CS9057: version 5.14.0-1.26555.1 at 2026-12-01T10:00:00Z buildId=17001')
        $h2 = Get-NormalizedErrorHash -Signatures @('/__w/2/s/src/Tasks/Foo.cs(99,1): error CS9057: version 5.15.0-2.26600.9 at 2026-12-07T12:34:56Z buildId=18999')
        if ($h1 -ne $h2) { throw "Hashes differed: $h1 vs $h2" }
    }

    Assert-Test 'Test-MaestroAdvisorOutput and Test-MaestroAnalyzerOutput enforce target binding and kill switch' {
        $shaB = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'
        $advAo = Join-Path $tmp 'adv_ao.json'
        @{ items = @(@{ type = 'add_comment'; item_number = 15877; body = 'ok'; data = @{ verdict = 'CLEAR'; hold_type = 'none'; blocking_refs = @(); head_sha = $sha } }) } | ConvertTo-Json -Depth 6 | Set-Content $advAo
        & $advOutScript -ExpectedPrNumber '15877' -AgentOutputPath $advAo -SkipLiveGitHubChecks | Out-Null
        $badPr = $false; try { & $advOutScript -ExpectedPrNumber '15878' -AgentOutputPath $advAo -SkipLiveGitHubChecks | Out-Null } catch { $badPr = $true }
        $advOff = $false; try { & $advOutScript -ExpectedPrNumber '15877' -AgentOutputPath $advAo -AutomationMode 'off' -SkipLiveGitHubChecks | Out-Null } catch { $advOff = $true }
        if (-not $badPr -or -not $advOff) { throw "Expected Advisor PR mismatch ($badPr) and mode=off ($advOff) to fail closed" }

        $ao = Join-Path $tmp 'ao.json'
        $validUrl = 'https://dev.azure.com/dnceng-public/public/_build/results?buildId=1727076&view=logs'
        @{ items = @(
            @{ type = 'add_comment'; body = 'ok'; data = @{ action = 'escalated'; maestro_base_sha = $sha; error_hash = 'abcdef012345'; category = 'H'; failing_log_url = $validUrl; precedent_prs = @() } },
            @{ type = 'ledger_append'; ledger = 'maestro-resolutions'; operation = 'upsert'; value = @{ record_key = 'k1' } }
        ) } | ConvertTo-Json -Depth 6 | Set-Content $ao
        & $anOutScript -PrNumber '15875' -ExpectedSha $sha -MaestroBaseSha $sha -AgentOutputPath $ao -SkipLiveGitHubChecks | Out-Null

        # Shadow mode must strip ledger mutations while preserving the staged add_comment item.
        $aoShadow = Join-Path $tmp 'ao_shadow.json'
        Copy-Item $ao $aoShadow -Force
        & $anOutScript -PrNumber '15875' -ExpectedSha $sha -MaestroBaseSha $sha -AgentOutputPath $aoShadow -AutomationMode 'shadow' -SkipLiveGitHubChecks | Out-Null
        $afterShadow = Get-Content $aoShadow -Raw | ConvertFrom-Json
        if (@($afterShadow.items | Where-Object { $_.type -eq 'ledger_append' }).Count -ne 0 -or @($afterShadow.items | Where-Object { $_.type -eq 'add_comment' }).Count -ne 1) {
            throw 'Shadow mode must strip ledger_append while keeping add_comment'
        }

        # Non-conflict output with empty failing_log_url must fail closed.
        $aoNoUrl = Join-Path $tmp 'ao_nourl.json'
        @{ items = @(@{ type = 'add_comment'; body = 'ok'; data = @{ action = 'escalated'; maestro_base_sha = $sha; error_hash = 'abcdef012345'; category = 'H'; failing_log_url = ''; precedent_prs = @() } }) } | ConvertTo-Json -Depth 6 | Set-Content $aoNoUrl
        $emptyUrlRejected = $false; try { & $anOutScript -PrNumber '15875' -ExpectedSha $sha -MaestroBaseSha $sha -AgentOutputPath $aoNoUrl -SkipLiveGitHubChecks | Out-Null } catch { $emptyUrlRejected = $true }

        # Ledger-only output batch without a validated add_comment must fail closed.
        $aoLedgerOnly = Join-Path $tmp 'ao_ledger_only.json'
        @{ items = @(@{ type = 'ledger_append'; ledger = 'maestro-resolutions'; operation = 'upsert'; value = @{ record_key = 'k1' } }) } | ConvertTo-Json -Depth 6 | Set-Content $aoLedgerOnly
        $ledgerOnlyRejected = $false; try { & $anOutScript -PrNumber '15875' -ExpectedSha $sha -MaestroBaseSha $sha -AgentOutputPath $aoLedgerOnly -SkipLiveGitHubChecks | Out-Null } catch { $ledgerOnlyRejected = $true }

        $badSha = $false; try { & $anOutScript -PrNumber '15875' -ExpectedSha $shaB -MaestroBaseSha $shaB -AgentOutputPath $ao -SkipLiveGitHubChecks | Out-Null } catch { $badSha = $true }
        $modeOff = $false; try { & $anOutScript -PrNumber '15875' -ExpectedSha $sha -MaestroBaseSha $sha -AgentOutputPath $ao -AutomationMode 'off' -SkipLiveGitHubChecks | Out-Null } catch { $modeOff = $true }
        if (-not $badSha -or -not $modeOff -or -not $emptyUrlRejected -or -not $ledgerOnlyRejected) {
            throw "Expected mismatch ($badSha), mode=off ($modeOff), empty buildId URL ($emptyUrlRejected), and ledger-only ($ledgerOnlyRejected) to fail closed"
        }
    }

    Assert-Test 'Find-MaestroPrecedents ranks #15491 top for Roslyn CS9057' {
        $fb = Join-Path $tmp 'fb.json'
        @{ upstream = 'dotnet/roslyn'; base_ref = 'main'; pr_files = @('eng/Version.Details.xml'); failed_jobs = @(@{ name = 'Windows Core'; error_lines = @('CS9057: Analyzer references newer Roslyn') }); failed_tests = @() } | ConvertTo-Json -Depth 4 | Set-Content $fb
        $res = (& $precScript -FailureBundle $fb -Catalog $catalogPath -Top 5) | ConvertFrom-Json
        if ($res.matches[0].pr -ne 15491) { throw "Expected #15491, got $($res.matches[0].pr)" }
    }

    Assert-Test 'Get-ManifestVersionIssues catches major jump with added dependency and prerelease downgrades' {
        $patch = @"
-    <Dependency Name="Microsoft.DotNet.Arcade.Sdk" Version="10.0.0-beta.1">
+    <Dependency Name="Microsoft.DotNet.Arcade.Sdk" Version="11.0.0-beta.1">
+    <Dependency Name="New.Added.Package" Version="1.0.0">
"@
        $iss = @(Get-ManifestVersionIssues -Filename 'eng/Version.Details.xml' -Patch $patch)
        if ($iss.Count -ne 1 -or $iss[0] -notmatch 'Major version jump.*Arcade\.Sdk') {
            throw "Expected Arcade major jump to be caught, got: $($iss -join '; ')"
        }
        $preDown = @"
-    <Dependency Name="Microsoft.DotNet.Arcade.Sdk" Version="10.0.0-beta.26611.9">
+    <Dependency Name="Microsoft.DotNet.Arcade.Sdk" Version="10.0.0-beta.26577.3">
"@
        $iss2 = @(Get-ManifestVersionIssues -Filename 'eng/Version.Details.xml' -Patch $preDown)
        if ($iss2.Count -ne 1 -or $iss2[0] -notmatch 'Version downgrade.*26611\.9 -> 10\.0\.0-beta\.26577\.3') {
            throw "Expected prerelease downgrade to be caught, got: $($iss2 -join '; ')"
        }
    }

    Assert-Test 'Orchestrator inline PowerShell blocks (tier1 + dispatch) parse with zero AST errors' {
        $lines = @(Get-Content (Join-Path $repoRoot '.github' 'workflows' 'maestro-pr-dispatcher.yml'))
        $blocks = New-Object System.Collections.Generic.List[string]
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match '^        run: \|$') {
                $sb = New-Object System.Collections.Generic.List[string]
                for ($j = $i + 1; $j -lt $lines.Count; $j++) {
                    if ($lines[$j] -eq '' -or $lines[$j].StartsWith('          ')) {
                        $sb.Add(($lines[$j] -replace '^          ', ''))
                    } else { break }
                }
                $blocks.Add(($sb -join "`n"))
            }
        }
        if ($blocks.Count -ne 2) { throw "Expected 2 inline PowerShell blocks (tier1 + dispatch), found $($blocks.Count)" }
        foreach ($body in $blocks) {
            $tok = $null; $errs = $null
            [System.Management.Automation.Language.Parser]::ParseInput($body, [ref]$tok, [ref]$errs) | Out-Null
            if ($errs.Count -gt 0) { throw "PS AST errors in maestro-pr-dispatcher.yml: $($errs | Out-String)" }
        }
    }
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "`nSummary: $passed passed, $failed failed."
if ($failed -gt 0) { exit 1 }
exit 0
