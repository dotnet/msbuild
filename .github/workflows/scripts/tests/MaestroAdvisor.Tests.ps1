Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$scriptsDir = Split-Path -Parent $PSScriptRoot
$repoRoot   = Resolve-Path (Join-Path $scriptsDir '..' '..' '..')
$scriptPath = Join-Path $scriptsDir 'Test-MaestroCleanChecks.ps1'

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

Write-Host '=== Maestro Advisor Script & Knowledge-Base Tests ==='

Assert-Throws 'Rejects invalid repository format' {
    & $scriptPath -Repository 'bad/repo/extra' -PrNumber '15525' | Out-Null
} 'Invalid repository'

Assert-Throws 'Rejects non-numeric PR number' {
    & $scriptPath -Repository 'dotnet/msbuild' -PrNumber '15525;rm' | Out-Null
} 'Invalid PR number'

Assert-Test 'maestro-branches.json parses cleanly and has main + active servicing branches' {
    $cfg = Get-Content (Join-Path $repoRoot '.github' 'maestro-branches.json') -Raw | ConvertFrom-Json
    if ($cfg.branches.main.status -ne 'active') { throw 'main not active' }
    if ($cfg.branches.'vs18.9'.requiresVersionPrefixBump -ne $true) { throw 'vs18.9 bump flag missing' }
    if ($cfg.branches.'vs18.12'.requiresVersionPrefixBump -ne $false) { throw 'vs18.12 should not require bump' }
    if ('dotnet/roslyn' -in @($cfg.branches.'vs18.9'.allowedAutoDeps)) { throw 'roslyn must not be in vs18.9 allowedAutoDeps (#11141)' }
}

Assert-Test 'case-catalog.jsonl parses cleanly (157 valid JSONL records with anti-pattern notes)' {
    $rows = @(Get-Content (Join-Path $repoRoot '.github' 'skills' 'maestro-pr-triage' 'references' 'case-catalog.jsonl') | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json })
    if ($rows.Count -lt 100) { throw "Unexpectedly small catalog: $($rows.Count)" }
    $antiCount = @($rows | Where-Object { $_.anti_pattern_note }).Count
    if ($antiCount -lt 5) { throw "Missing anti-pattern notes ($antiCount)" }
    if (-not ($rows | Where-Object { $_.pr -eq 15525 })) { throw 'Missing #15525 hold case' }
    if (-not ($rows | Where-Object { $_.pr -eq 15720 })) { throw 'Missing #15720 hold case' }
}

$bumpScript  = Join-Path $scriptsDir 'Invoke-MaestroVersionBump.ps1'
$flakyScript = Join-Path $scriptsDir 'Test-MaestroFlakyFailure.ps1'
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) "maestro-stage1-tests-$PID"
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

try {
    Assert-Test 'Tier 1 bumps vs18.9 preserving inline DotNetFinalVersionKind & forward-flow comment byte-for-byte, then no-ops' {
        $baseV = Join-Path $tmp 'base_189.props'
        $prV   = Join-Path $tmp 'pr_189.props'
        $ciY   = Join-Path $tmp 'ci_189.yml'
        $xml = "<Project>`n  <PropertyGroup>`n    <VersionPrefix>18.9.27</VersionPrefix><DotNetFinalVersionKind>release</DotNetFinalVersionKind><!-- Keep next to VersionPrefix to create a conflict in forward-flow -->`n  </PropertyGroup>`n</Project>`n"
        [System.IO.File]::WriteAllText($baseV, $xml, (New-Object System.Text.UTF8Encoding($false)))
        [System.IO.File]::WriteAllText($prV, $xml, (New-Object System.Text.UTF8Encoding($false)))
        '  - job: CheckVersionBumpOnReleaseBranches' | Set-Content $ciY

        $r1 = (& $bumpScript -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY) | ConvertFrom-Json
        if ($r1.action -ne 'bumped' -or $r1.new_version -ne '18.9.28') { throw "Unexpected bump: $($r1 | ConvertTo-Json -Compress)" }
        if ([System.IO.File]::ReadAllText($prV) -ne $xml.Replace('18.9.27', '18.9.28')) { throw 'Inline formatting not preserved byte-for-byte' }

        $r2 = (& $bumpScript -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY) | ConvertFrom-Json
        if ($r2.action -ne 'noop') { throw "Expected idempotent noop, got $($r2.action)" }
    }

    Assert-Test 'Tier 1 no-ops on vs18.12+ when CheckVersionBumpOnReleaseBranches is absent' {
        $baseV = Join-Path $tmp 'base_1812.props'
        $prV   = Join-Path $tmp 'pr_1812.props'
        $ciY   = Join-Path $tmp 'ci_1812.yml'
        '<Project><PropertyGroup><VersionPrefix>18.12.2</VersionPrefix><DotNetFinalVersionKind>release</DotNetFinalVersionKind></PropertyGroup></Project>' | Set-Content $baseV
        Copy-Item $baseV $prV -Force
        '  - job: WindowsFull' | Set-Content $ciY
        $r = (& $bumpScript -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY) | ConvertFrom-Json
        if ($r.action -ne 'noop') { throw "Expected noop on vs18.12, got $($r.action)" }
    }

    Assert-Throws 'Test-MaestroFlakyFailure rejects non-numeric BuildId' {
        & $flakyScript -Repository 'dotnet/msbuild' -BuildId '123;bad' | Out-Null
    } 'Invalid BuildId'

    # Load internal functions from Test-MaestroCleanChecks.ps1 and Test-MaestroFlakyFailure.ps1 via AST for direct unit testing.
    function Import-ScriptFunctions([string]$Path, [string[]]$Names) {
        $tok = $null; $errs = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tok, [ref]$errs)
        if ($errs.Count -gt 0) { throw "Parse errors in ${Path}: $($errs | Out-String)" }
        $fns = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in $Names }, $true)
        foreach ($fn in $fns) { Invoke-Expression ($fn.Extent.Text -replace '^function\s+', 'function script:') }
    }

    Import-ScriptFunctions $scriptPath @('Test-HasUnresolvedVerdictForSha')
    Import-ScriptFunctions $flakyScript @('Test-IsTransientInfraMessage', 'Get-RecordErrorMessages', 'Test-JobFlakyOrInfraClassification', 'Read-BoundedTrxFailedTests')

    $sha = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'

    Assert-Test 'recent_revert HOLD remains deduplicated even though merged revert PR is closed' {
        $c = [pscustomobject]@{
            user       = [pscustomobject]@{ login = 'github-actions[bot]' }
            created_at = '2026-12-14T10:00:00Z'
            body       = "HOLD`n``````json`n{`"verdict`":`"HOLD`",`"hold_type`":`"recent_revert`",`"blocking_refs`":[`"dotnet/msbuild#15534`"],`"head_sha`":`"$sha`"}`n``````"
        }
        $res = Test-HasUnresolvedVerdictForSha -Comments @($c) -HeadSha $sha -IssueStateResolver { param($r, $n) 'closed' }
        if (-not $res) { throw 'Expected recent_revert HOLD to remain deduplicated' }
    }

    Assert-Test 'incoming_pr HOLD invalidates once all blocking PRs close (stays deduped while open)' {
        $c = [pscustomobject]@{
            user       = [pscustomobject]@{ login = 'github-actions[bot]' }
            created_at = '2026-12-14T10:00:00Z'
            body       = "HOLD`n``````json`n{`"verdict`":`"HOLD`",`"hold_type`":`"incoming_pr`",`"blocking_refs`":[`"dotnet/msbuild#15540`"],`"head_sha`":`"$sha`"}`n``````"
        }
        if (-not (Test-HasUnresolvedVerdictForSha -Comments @($c) -HeadSha $sha -IssueStateResolver { param($r, $n) 'open' })) {
            throw 'Expected open incoming_pr HOLD to stay deduplicated'
        }
        if (Test-HasUnresolvedVerdictForSha -Comments @($c) -HeadSha $sha -IssueStateResolver { param($r, $n) 'closed' }) {
            throw 'Expected closed incoming_pr HOLD to invalidate dedupe'
        }
    }

    Assert-Test 'stale_base HOLD invalidates when a newer msbuild-pr run completes after HOLD comment' {
        $c = [pscustomobject]@{
            user       = [pscustomobject]@{ login = 'github-actions[bot]' }
            created_at = '2026-12-14T10:00:00Z'
            body       = "HOLD`n``````json`n{`"verdict`":`"HOLD`",`"hold_type`":`"stale_base`",`"blocking_refs`":[],`"head_sha`":`"$sha`"}`n``````"
        }
        $olderCi = [pscustomobject]@{ completed_at = '2026-12-14T09:30:00Z' }
        $newerCi = [pscustomobject]@{ completed_at = '2026-12-14T11:00:00Z' }
        if (-not (Test-HasUnresolvedVerdictForSha -Comments @($c) -HeadSha $sha -CurrentMsPr $olderCi)) {
            throw 'Expected stale_base HOLD to remain deduplicated for older CI run'
        }
        if (Test-HasUnresolvedVerdictForSha -Comments @($c) -HeadSha $sha -CurrentMsPr $newerCi) {
            throw 'Expected stale_base HOLD to invalidate after newer CI rerun completed'
        }
    }

    Assert-Test 'lockdown HOLD invalidates once ruleset 233430 is lifted (stays deduped while active)' {
        $c = [pscustomobject]@{
            user       = [pscustomobject]@{ login = 'github-actions[bot]' }
            created_at = '2026-12-14T10:00:00Z'
            body       = "HOLD`n``````json`n{`"verdict`":`"HOLD`",`"hold_type`":`"lockdown`",`"blocking_refs`":[],`"head_sha`":`"$sha`"}`n``````"
        }
        if (-not (Test-HasUnresolvedVerdictForSha -Comments @($c) -HeadSha $sha -BaseRef 'main' -LockdownActiveResolver { $true })) {
            throw 'Expected active lockdown HOLD to stay deduplicated'
        }
        if (Test-HasUnresolvedVerdictForSha -Comments @($c) -HeadSha $sha -BaseRef 'main' -LockdownActiveResolver { $false }) {
            throw 'Expected lifted lockdown HOLD to invalidate dedupe'
        }
    }

    $testInfraPatterns = @(
        'The hosted runner lost communication',
        'The agent .* lost communication',
        'The job running on agent .* has exceeded the maximum execution time',
        'The HTTP request timed out',
        'Response status code does not indicate success: (502|503|504)'
    )

    Assert-Test 'Job-level runner-lost-communication issue classifies as transient_infra' {
        $job = [pscustomobject]@{ name = 'Linux Core'; issues = @([pscustomobject]@{ type = 'error'; message = 'The hosted runner lost communication with the server.' }) }
        $t1  = [pscustomobject]@{ type = 'Task'; name = 'Build (with stage2)'; result = 'canceled'; issues = @() }
        $cls = Test-JobFlakyOrInfraClassification -Job $job -JobTasks @($t1) -Patterns $testInfraPatterns
        if ($cls.classification -ne 'transient_infra') { throw "Expected transient_infra, got $($cls.classification) ($($cls.reason))" }
    }

    Assert-Test 'Artifact upload timeout does not conceal a failed Build/Test task (requires TRX inspection)' {
        $job = [pscustomobject]@{ name = 'macOS Core'; issues = @() }
        $t1  = [pscustomobject]@{ type = 'Task'; name = 'Build (with stage2)'; result = 'failed'; issues = @([pscustomobject]@{ type = 'error'; message = 'XUnit(0,0): error : Tests failed: foo.html' }) }
        $t2  = [pscustomobject]@{ type = 'Task'; name = 'Publish Artifact: logs'; result = 'failed'; issues = @([pscustomobject]@{ type = 'error'; message = 'The HTTP request timed out' }) }
        $cls = Test-JobFlakyOrInfraClassification -Job $job -JobTasks @($t1, $t2) -Patterns $testInfraPatterns
        if ($cls.classification -ne 'needs_trx') { throw "Expected needs_trx, got $($cls.classification) ($($cls.reason))" }
    }

    Assert-Test 'Unexplained non-test task failure (Process coverage reports) rejects flaky retry even with test failure' {
        $job = [pscustomobject]@{ name = 'Linux Core'; issues = @() }
        $t1  = [pscustomobject]@{ type = 'Task'; name = 'Build (with stage2)'; result = 'failed'; issues = @([pscustomobject]@{ type = 'error'; message = 'XUnit(0,0): error : Tests failed: foo.html' }) }
        $t2  = [pscustomobject]@{ type = 'Task'; name = 'Process coverage reports'; result = 'failed'; issues = @([pscustomobject]@{ type = 'error'; message = 'Coverage tool crashed' }) }
        $cls = Test-JobFlakyOrInfraClassification -Job $job -JobTasks @($t1, $t2) -Patterns $testInfraPatterns
        if ($cls.classification -ne 'reject') { throw "Expected reject, got $($cls.classification) ($($cls.reason))" }
    }

    Assert-Test 'Unexplained job-level non-infra error rejects flaky retry even when test-runner task failed' {
        $job = [pscustomobject]@{ name = 'Windows Core'; issues = @([pscustomobject]@{ type = 'error'; message = 'Out of disk space initializing workspace' }) }
        $t1  = [pscustomobject]@{ type = 'Task'; name = 'Build (with stage2)'; result = 'failed'; issues = @([pscustomobject]@{ type = 'error'; message = 'XUnit(0,0): error : Tests failed: foo.html' }) }
        $cls = Test-JobFlakyOrInfraClassification -Job $job -JobTasks @($t1) -Patterns $testInfraPatterns
        if ($cls.classification -ne 'reject') { throw "Expected reject, got $($cls.classification) ($($cls.reason))" }
    }

    Assert-Test 'Read-BoundedTrxFailedTests parses failed TRX via streaming XmlReader and rejects oversized TRX' {
        Add-Type -AssemblyName System.IO.Compression
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $okZip = Join-Path $tmp 'ok_trx.zip'
        $fs = [System.IO.File]::Create($okZip)
        try {
            $za = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
            try {
                $e = $za.CreateEntry('results/sample.trx')
                $sw = New-Object System.IO.StreamWriter($e.Open())
                try {
                    $sw.Write('<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results><UnitTestResult testName="NS.T.Pass" outcome="Passed" /><UnitTestResult testName="NS.T.FlakyOne" outcome="Failed" /></Results></TestRun>')
                } finally { $sw.Dispose() }
            } finally { $za.Dispose() }
        } finally { $fs.Dispose() }

        $res = @(Read-BoundedTrxFailedTests -ZipPath $okZip)
        if ($res.Count -ne 1 -or $res[0] -ne 'NS.T.FlakyOne') { throw "Unexpected TRX parse: $($res -join ',')" }

        $threwSize = $false
        try { Read-BoundedTrxFailedTests -ZipPath $okZip -MaxSingleTrxBytes 50 | Out-Null } catch { $threwSize = ($_.Exception.Message -match 'exceeds limit') }
        if (-not $threwSize) { throw 'Expected oversized TRX entry to be rejected' }
    }

    Assert-Test 'maestro-tier1-automation.yml passes PS AST and enforces non-CI holds, bump-before-report, reachability, and claim-before-rerequest' {
        $t1Yaml = Get-Content (Join-Path $repoRoot '.github' 'workflows' 'maestro-tier1-automation.yml') -Raw
        if ($t1Yaml -notmatch '(?s)run: \|\r?\n(.*)') { throw 'Missing run block in maestro-tier1-automation.yml' }
        $body = ($Matches[1] -split '\r?\n' | ForEach-Object { $_ -replace '^          ', '' }) -join "`n"
        $tok = $null; $errs = $null
        [System.Management.Automation.Language.Parser]::ParseInput($body, [ref]$tok, [ref]$errs) | Out-Null
        if ($errs.Count -gt 0) { throw "Tier 1 PS AST errors: $($errs | Out-String)" }
        if ($body -notmatch '-SkipCiChecks') { throw 'Tier 1 must run non-CI hold checks before mutating' }
        if ($body.IndexOf('Invoke-MaestroVersionBump.ps1') -gt $body.IndexOf('Post-Bump Deterministic Reporter')) {
            throw 'VersionPrefix bump must run before Post-Bump Reporter so stale N+1 PRs bump to N+2'
        }
        if ($body -notmatch "compare/\$\{candSha\}\.\.\.\$\{headSha\}") { throw 'Post-Bump Reporter must verify Fixer commit reachability' }
        if ($body.IndexOf("status = 'claimed'") -gt $body.IndexOf('check-suites/$suiteId/rerequest')) {
            throw 'Flaky retry claim must be persisted before POST /check-suites/{id}/rerequest'
        }
    }
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "`nSummary: $passed passed, $failed failed."
if ($failed -gt 0) { exit 1 }
exit 0
