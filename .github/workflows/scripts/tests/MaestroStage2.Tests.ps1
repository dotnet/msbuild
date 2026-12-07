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
    Write-Host '=== Stage 2 Input, Hash, Diff-Linter & Precedent Tests ==='

    Assert-Test 'Normalized error hash is stable across OS paths, versions, and timestamps' {
        $h1 = Get-NormalizedErrorHash -Signatures @('D:\a\_work\1\s\src\Tasks\Foo.cs(12,5): error CS9057: version 5.14.0-1.26555.1 at 2026-12-01T10:00:00Z buildId=17001')
        $h2 = Get-NormalizedErrorHash -Signatures @('/__w/2/s/src/Tasks/Foo.cs(99,1): error CS9057: version 5.15.0-2.26600.9 at 2026-12-07T12:34:56Z buildId=18999')
        if ($h1 -ne $h2) { throw "Hashes differed: $h1 vs $h2" }
    }
    Assert-Throws 'Rejects wildcard in HeadRef' { Test-MaestroInputFormat -HeadRef 'darc-main-*' } 'Invalid Maestro head ref'

    $diffScript = Join-Path $scriptsDir 'Test-MaestroFixDiff.ps1'

    Assert-Test 'Exits 0 on escalation / rerequest_flaky run (zero push items)' {
        $ao = Join-Path $tmp 'ao.json'
        @{ items = @(@{ type = 'add_comment'; body = 'rerequest_flaky' }) } | ConvertTo-Json -Depth 4 | Set-Content $ao
        & pwsh -NoProfile -File $diffScript -AgentOutputPath $ao -SkipLiveGitHubChecks | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Exit code $LASTEXITCODE" }
    }
    Assert-Test 'Accepts clean BootStrapMsBuild.targets patch' {
        $p = Join-Path $tmp 'ok.patch'
        "diff --git a/eng/BootStrapMsBuild.targets b/eng/BootStrapMsBuild.targets`n@@ -1,1 +1,2 @@`n+  <ItemGroup />" | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    }
    Assert-Test 'Accepts approved dnceng NuGet.config feed' {
        $p = Join-Path $tmp 'ok_nuget.patch'
        "diff --git a/NuGet.config b/NuGet.config`n@@ -1,1 +1,2 @@`n+  <add key=`"d12`" value=`"https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet12/nuget/v3/index.json`" />" | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    }
    Assert-Throws 'Rejects unapproved NuGet.config feed' {
        $p = Join-Path $tmp 'bad_nuget.patch'
        "diff --git a/NuGet.config b/NuGet.config`n@@ -1,1 +1,2 @@`n+  <add key=`"bad`" value=`"https://evil.example.com/v3/index.json`" />" | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'Unapproved NuGet feed URL'
    Assert-Throws 'Rejects .github edit' {
        $p = Join-Path $tmp 'bad_gh.patch'
        "diff --git a/.github/workflows/ci.yml b/.github/workflows/ci.yml`n@@ -1,1 +1,2 @@`n+# x" | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'forbidden path'
    Assert-Throws 'Rejects [ActiveIssue] test muting' {
        $p = Join-Path $tmp 'bad_mute.patch'
        "diff --git a/src/TaskAnalyzer/Foo.cs b/src/TaskAnalyzer/Foo.cs`n@@ -1,1 +1,2 @@`n+[ActiveIssue(`"https://github.com/dotnet/msbuild/issues/1`")]" | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'Forbidden test-muting'
    Assert-Throws 'Rejects VS-shared SystemTextJsonVersion bump' {
        $p = Join-Path $tmp 'bad_stj.patch'
        "diff --git a/eng/Versions.props b/eng/Versions.props`n@@ -1,1 +1,2 @@`n+  <SystemTextJsonVersion>10.0.0</SystemTextJsonVersion>" | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'VS-shared desktop assembly'
    Assert-Throws 'Rejects unparseable diff --git header' {
        $p = Join-Path $tmp 'bad_hdr.patch'
        "diff --git `"a/eng/Versions.props`" `"b/eng/Versions.props`"`n@@ -1,1 +1,2 @@`n+x" | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'Unparseable diff --git header'

    $precScript  = Join-Path $scriptsDir 'Find-MaestroPrecedents.ps1'
    $catalogPath = Join-Path $repoRoot '.github' 'skills' 'maestro-pr-triage' 'references' 'case-catalog.jsonl'
    Assert-Test 'Ranks #15491 top for Roslyn CS9057 failure' {
        $fb = Join-Path $tmp 'fb.json'
        @{ upstream = 'dotnet/roslyn'; base_ref = 'main'; pr_files = @('eng/Version.Details.xml'); failed_jobs = @(@{ name = 'Windows Core'; error_lines = @('CS9057: Analyzer references newer Roslyn') }); failed_tests = @() } | ConvertTo-Json -Depth 4 | Set-Content $fb
        $res = (& $precScript -FailureBundle $fb -Catalog $catalogPath -Top 5) | ConvertFrom-Json
        if ($res.matches[0].pr -ne 15491) { throw "Expected #15491, got $($res.matches[0].pr)" }
    }
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "`nSummary: $passed passed, $failed failed."
if ($failed -gt 0) { exit 1 }
exit 0
