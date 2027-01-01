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

$branchesPath = Join-Path $repoRoot '.github' 'maestro-branches.json'
$agentOutScript = Join-Path $scriptsDir 'Test-MaestroAgentOutput.ps1'
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) "maestro-automation-tests-$PID"
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

try {
    Write-Host '=== Maestro Automation Tests ==='

    Assert-Test 'Compact maestro-branches.json resolves active branches and allowed deps' {
        $mainInfo = Get-MaestroAllowedDeps -BranchesConfigPath $branchesPath -BaseRef 'main'
        $vs189    = Get-MaestroAllowedDeps -BranchesConfigPath $branchesPath -BaseRef 'vs18.9'
        $retired  = Get-MaestroAllowedDeps -BranchesConfigPath $branchesPath -BaseRef 'vs17.10'
        if (-not $mainInfo.is_active -or 'dotnet/roslyn' -notin $mainInfo.allowed_deps) { throw 'main config invalid' }
        if (-not $vs189.is_active -or 'dotnet/arcade' -notin $vs189.allowed_deps -or 'dotnet/roslyn' -in $vs189.allowed_deps) { throw 'vs18.9 config invalid' }
        if ($retired.is_active) { throw 'Retired branch vs17.10 must not be active' }
    }

    Assert-Test 'Invoke-MaestroVersionPrefixBump preserves inline release/comment byte-for-byte, is idempotent, and no-ops without check' {
        $baseV = Join-Path $tmp 'base.props'; $prV = Join-Path $tmp 'pr.props'; $ciY = Join-Path $tmp 'ci.yml'
        $xml = "<Project>`n  <PropertyGroup>`n    <VersionPrefix>18.9.27</VersionPrefix><DotNetFinalVersionKind>release</DotNetFinalVersionKind><!-- Keep next to VersionPrefix to create a conflict in forward-flow -->`n  </PropertyGroup>`n</Project>`n"
        [System.IO.File]::WriteAllText($baseV, $xml, [System.Text.UTF8Encoding]::new($false))
        [System.IO.File]::WriteAllText($prV, $xml, [System.Text.UTF8Encoding]::new($false))
        '  - job: CheckVersionBumpOnReleaseBranches' | Set-Content $ciY

        $r1 = Invoke-MaestroVersionPrefixBump -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY
        if ($r1.action -ne 'bumped' -or $r1.new_version -ne '18.9.28') { throw "Unexpected bump: $($r1 | ConvertTo-Json -Compress)" }
        if ([System.IO.File]::ReadAllText($prV) -ne $xml.Replace('18.9.27', '18.9.28')) { throw 'Inline formatting not preserved byte-for-byte' }
        if ((Invoke-MaestroVersionPrefixBump -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY).action -ne 'noop') { throw 'Expected idempotent noop' }

        # PR behind base (18.9.27 < 18.9.28) must defer rather than creating a VersionPrefix merge conflict.
        [System.IO.File]::WriteAllText($baseV, $xml.Replace('18.9.27', '18.9.28'), [System.Text.UTF8Encoding]::new($false))
        [System.IO.File]::WriteAllText($prV, $xml, [System.Text.UTF8Encoding]::new($false))
        if ((Invoke-MaestroVersionPrefixBump -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY).action -ne 'noop') { throw 'Expected behind-base PR to defer (noop)' }
        if ([System.IO.File]::ReadAllText($prV) -ne $xml) { throw 'Behind-base PR file must not be modified' }

        [System.IO.File]::WriteAllText($baseV, $xml, [System.Text.UTF8Encoding]::new($false))
        Copy-Item $baseV $prV -Force
        '  - job: WindowsFull' | Set-Content $ciY
        if ((Invoke-MaestroVersionPrefixBump -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY).action -ne 'noop') { throw 'Expected noop when CI check absent' }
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

    Assert-Test 'Test-HasUnresolvedVerdictForSha keeps recent_revert deduped and invalidates resolved incoming_pr, stale_base, and lockdown' {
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

    Assert-Test 'Test-JobFlakyOrInfraClassification handles job-level infra, upload-timeout masking, continueOnError, and unexplained errors' {
        $infraPats = @('The hosted runner lost communication', 'The HTTP request timed out')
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

    Assert-Test 'Read-BoundedTrxFailedTests and Copy-BoundedStream enforce size bounds' {
        $okZip = Join-Path $tmp 'trx.zip'
        $fs = [System.IO.File]::Create($okZip)
        try {
            $za = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
            try {
                $sw = New-Object System.IO.StreamWriter(($za.CreateEntry('results/sample.trx')).Open())
                try { $sw.Write('<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results><UnitTestResult testName="NS.Pass" outcome="Passed" /><UnitTestResult testName="NS.Flaky" outcome="Failed"><Output><ErrorInfo><Message>Expected true</Message><StackTrace>at NS.Flaky() line 42</StackTrace></ErrorInfo></Output></UnitTestResult></Results></TestRun>') }
                finally { $sw.Dispose() }
            } finally { $za.Dispose() }
        } finally { $fs.Dispose() }

        $res = @(Read-BoundedTrxFailedTests -ZipPath $okZip)
        if ($res.Count -ne 1 -or $res[0] -ne 'NS.Flaky') { throw "Unexpected TRX result: $($res -join ',')" }
        $det = @(Read-BoundedTrxFailedTests -ZipPath $okZip -IncludeDetails)
        if ($det.Count -ne 1 -or $det[0].message -ne 'Expected true' -or $det[0].stack_trace -notmatch 'line 42') { throw 'Missing TRX assertion message/stack_trace details' }
        $threw = $false; try { Read-BoundedTrxFailedTests -ZipPath $okZip -MaxSingleTrxBytes 50 | Out-Null } catch { $threw = ($_.Exception.Message -match 'exceeds') }
        if (-not $threw) { throw 'Expected oversized TRX to be rejected' }

        $inMem = [System.IO.MemoryStream]::new([byte[]]::new(256))
        $outMem = [System.IO.MemoryStream]::new()
        $copyThrew = $false; try { Copy-BoundedStream -InputStream $inMem -OutputStream $outMem -MaxBytes 100 } catch { $copyThrew = $true }
        $inMem.Dispose(); $outMem.Dispose()
        if (-not $copyThrew) { throw 'Expected Copy-BoundedStream to reject excess bytes' }
    }

    Assert-Test 'Get-NormalizedErrorHash is stable across OS paths, versions, and timestamps' {
        $h1 = Get-NormalizedErrorHash -Signatures @('D:\a\_work\1\s\src\Tasks\Foo.cs(12,5): error CS9057: version 5.14.0-1.26555.1 at 2026-12-01T10:00:00Z buildId=17001')
        $h2 = Get-NormalizedErrorHash -Signatures @('/__w/2/s/src/Tasks/Foo.cs(99,1): error CS9057: version 5.15.0-2.26600.9 at 2026-12-07T12:34:56Z buildId=18999')
        if ($h1 -ne $h2) { throw "Hashes differed: $h1 vs $h2" }
    }

    Assert-Test 'Get-ManifestVersionIssues catches major jumps and SemVer prerelease downgrades via full-file and patch comparison' {
        $oldXml = '<Dependencies><ToolsetDependencies><Dependency Name="Microsoft.DotNet.Arcade.Sdk" Version="10.0.0-beta.26611.9" /></ToolsetDependencies></Dependencies>'
        $newJump = '<Dependencies><ToolsetDependencies><Dependency Name="Microsoft.DotNet.Arcade.Sdk" Version="11.0.0-beta.1" /><Dependency Name="New.Pkg" Version="1.0.0" /></ToolsetDependencies></Dependencies>'
        $newDown = '<Dependencies><ToolsetDependencies><Dependency Name="Microsoft.DotNet.Arcade.Sdk" Version="10.0.0-beta.26577.3" /></ToolsetDependencies></Dependencies>'
        $iss1 = @(Get-ManifestVersionIssues -Filename 'eng/Version.Details.xml' -OldContent $oldXml -NewContent $newJump)
        $iss2 = @(Get-ManifestVersionIssues -Filename 'eng/Version.Details.xml' -OldContent $oldXml -NewContent $newDown)
        if ($iss1.Count -ne 1 -or $iss1[0] -notmatch 'Major version jump.*Arcade\.Sdk') { throw "Major jump missed: $($iss1 -join '; ')" }
        if ($iss2.Count -ne 1 -or $iss2[0] -notmatch 'Version downgrade.*26611\.9 -> 10\.0\.0-beta\.26577\.3') { throw "Prerelease downgrade missed: $($iss2 -join '; ')" }
    }

    Assert-Test 'Test-MaestroAgentOutput enforces Advisor & Analyzer target binding, buildId, and kill switch' {
        $shaB = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'
        $advAo = Join-Path $tmp 'adv.json'
        @{ items = @(@{ type = 'add_comment'; item_number = 15877; body = 'ok'; data = @{ verdict = 'CLEAR'; hold_type = 'none'; blocking_refs = @(); head_sha = $sha } }) } | ConvertTo-Json -Depth 6 | Set-Content $advAo
        & $agentOutScript -Kind advisor -ExpectedPrNumber '15877' -AgentOutputPath $advAo -SkipLiveGitHubChecks | Out-Null
        $badPr = $false; try { & $agentOutScript -Kind advisor -ExpectedPrNumber '15878' -AgentOutputPath $advAo -SkipLiveGitHubChecks | Out-Null } catch { $badPr = $true }
        $advOff = $false; try { & $agentOutScript -Kind advisor -ExpectedPrNumber '15877' -AgentOutputPath $advAo -AutomationMode 'off' -SkipLiveGitHubChecks | Out-Null } catch { $advOff = $true }
        if (-not $badPr -or -not $advOff) { throw "Expected Advisor PR mismatch ($badPr) and mode=off ($advOff) to fail closed" }

        $anAo = Join-Path $tmp 'an.json'
        $validUrl = 'https://dev.azure.com/dnceng-public/public/_build/results?buildId=1727076&view=logs'
        @{ items = @(
            @{ type = 'add_comment'; body = 'ok'; data = @{ action = 'suggest_fix'; maestro_base_sha = $sha; error_hash = 'abcdef012345'; category = 'D'; failing_log_url = $validUrl; precedent_prs = @('#15643') } },
            @{ type = 'create_pull_request_review_comment'; item_number = 15875; path = 'eng/Versions.props'; line = 10; body = "``````suggestion`n<Foo />`n``````" }
        ) } | ConvertTo-Json -Depth 6 | Set-Content $anAo
        & $agentOutScript -Kind analyzer -ExpectedPrNumber '15875' -ExpectedSha $sha -MaestroBaseSha $sha -AgentOutputPath $anAo -SkipLiveGitHubChecks | Out-Null

        $anOrphanRev = Join-Path $tmp 'an_orphan_rev.json'
        @{ items = @(@{ type = 'create_pull_request_review_comment'; path = 'eng/Versions.props'; line = 10; body = 'orphan' }) } | ConvertTo-Json -Depth 6 | Set-Content $anOrphanRev
        $orphanRev = $false; try { & $agentOutScript -Kind analyzer -ExpectedPrNumber '15875' -ExpectedSha $sha -MaestroBaseSha $sha -AgentOutputPath $anOrphanRev -SkipLiveGitHubChecks | Out-Null } catch { $orphanRev = $true }

        $anNoUrl = Join-Path $tmp 'an_nourl.json'
        @{ items = @(@{ type = 'add_comment'; body = 'ok'; data = @{ action = 'escalated'; maestro_base_sha = $sha; error_hash = 'abcdef012345'; category = 'H'; failing_log_url = ''; precedent_prs = @() } }) } | ConvertTo-Json -Depth 6 | Set-Content $anNoUrl
        $emptyUrl = $false; try { & $agentOutScript -Kind analyzer -ExpectedPrNumber '15875' -ExpectedSha $sha -MaestroBaseSha $sha -AgentOutputPath $anNoUrl -SkipLiveGitHubChecks | Out-Null } catch { $emptyUrl = $true }
        $badSha   = $false; try { & $agentOutScript -Kind analyzer -ExpectedPrNumber '15875' -ExpectedSha $shaB -MaestroBaseSha $shaB -AgentOutputPath $anAo -SkipLiveGitHubChecks | Out-Null } catch { $badSha = $true }
        $anOff    = $false; try { & $agentOutScript -Kind analyzer -ExpectedPrNumber '15875' -ExpectedSha $sha -MaestroBaseSha $sha -AgentOutputPath $anAo -AutomationMode 'off' -SkipLiveGitHubChecks | Out-Null } catch { $anOff = $true }
        if (-not $orphanRev -or -not $emptyUrl -or -not $badSha -or -not $anOff) { throw "Expected Analyzer orphanRev ($orphanRev), emptyUrl ($emptyUrl), badSha ($badSha), and mode=off ($anOff) to fail closed" }
    }

    Assert-Test 'All Maestro PowerShell scripts parse with zero AST errors' {
        $files = @(Get-ChildItem -Path $scriptsDir -Filter '*.ps*1' -File)
        if ($files.Count -lt 6) { throw "Expected >=6 scripts, found $($files.Count)" }
        foreach ($f in $files) {
            $tok = $null; $errs = $null
            [System.Management.Automation.Language.Parser]::ParseFile($f.FullName, [ref]$tok, [ref]$errs) | Out-Null
            if ($errs.Count -gt 0) { throw "AST errors in $($f.Name): $($errs | Out-String)" }
        }
    }
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "`nSummary: $passed passed, $failed failed."
if ($failed -gt 0) { exit 1 }
exit 0