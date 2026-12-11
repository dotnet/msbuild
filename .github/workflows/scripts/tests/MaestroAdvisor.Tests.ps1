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
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "`nSummary: $passed passed, $failed failed."
if ($failed -gt 0) { exit 1 }
exit 0
