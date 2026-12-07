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

Write-Host "`nSummary: $passed passed, $failed failed."
if ($failed -gt 0) { exit 1 }
exit 0
