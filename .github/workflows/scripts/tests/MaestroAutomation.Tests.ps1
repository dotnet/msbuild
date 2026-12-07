Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$scriptsDir = Split-Path -Parent $PSScriptRoot
$repoRoot   = Resolve-Path (Join-Path $scriptsDir '..\..\..')
Import-Module (Join-Path $scriptsDir 'MaestroAutomationCommon.psm1') -Force

$passed = 0
$failed = 0

function Assert-Test([string]$Name, [scriptblock]$Body) {
    try {
        & $Body
        $script:passed++
        Write-Host "  [PASS] $Name" -ForegroundColor Green
    } catch {
        $script:failed++
        Write-Host "  [FAIL] $Name :: $($_.Exception.Message)" -ForegroundColor Red
    }
}

function Assert-Throws([string]$Name, [scriptblock]$Body, [string]$ExpectedPattern = '') {
    $threw = $false
    $msg = ''
    try {
        & $Body
    } catch {
        $threw = $true
        $msg = $_.Exception.Message
    }
    if (-not $threw) {
        $script:failed++
        Write-Host "  [FAIL] $Name :: Expected exception but succeeded" -ForegroundColor Red
        return
    }
    if ($ExpectedPattern -and $msg -notmatch $ExpectedPattern) {
        $script:failed++
        Write-Host "  [FAIL] $Name :: Exception '$msg' did not match '$ExpectedPattern'" -ForegroundColor Red
        return
    }
    $script:passed++
    Write-Host "  [PASS] $Name" -ForegroundColor Green
}

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) "maestro-tests-$PID"
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

try {
    Write-Host '=== 1. Input Validation & Error Hash Tests ==='
    Assert-Test 'Accepts valid Maestro inputs' {
        Test-MaestroInputFormat -Repository 'dotnet/msbuild' -PrNumber '15776' -Sha ('a' * 40) -HeadRef 'darc-main-1234abcd' -BaseRef 'main' -Upstream 'dotnet/roslyn'
        Test-MaestroInputFormat -Repository 'dotnet/msbuild' -PrNumber '15720' -Sha ('0123456789abcdef' * 2 + '01234567') -HeadRef 'darc-vs18.9-abcd' -BaseRef 'vs18.9'
    }
    Assert-Throws 'Rejects wildcard in HeadRef' {
        Test-MaestroInputFormat -HeadRef 'darc-main-*'
    } 'Invalid Maestro head ref'
    Assert-Throws 'Rejects non-darc HeadRef' {
        Test-MaestroInputFormat -HeadRef 'main'
    } 'Invalid Maestro head ref'
    Assert-Throws 'Rejects arbitrary BaseRef' {
        Test-MaestroInputFormat -BaseRef 'feature/evil'
    } 'Invalid target base ref'
    Assert-Throws 'Rejects short SHA' {
        Test-MaestroInputFormat -Sha 'abcdef12'
    } 'Invalid commit SHA'

    Assert-Test 'Normalized error hash is stable across paths, versions, timestamps, line numbers' {
        $h1 = Get-NormalizedErrorHash -Signatures @('D:\a\_work\1\s\src\Tasks\Foo.cs(12,5): error CS9057: version 5.14.0-1.26555.1 at 2026-12-01T10:00:00Z buildId=17001')
        $h2 = Get-NormalizedErrorHash -Signatures @('/__w/2/s/src/Tasks/Foo.cs(99,1): error CS9057: version 5.15.0-2.26600.9 at 2026-12-07T12:34:56Z buildId=18999')
        if ($h1 -ne $h2) { throw "Hashes differed: $h1 vs $h2" }
        $h3 = Get-NormalizedErrorHash -Signatures @('error NU1902: vulnerable package System.Formats.Asn1')
        if ($h1 -eq $h3) { throw "Distinct errors collided on hash $h1" }
    }

    Write-Host '=== 2. Diff Linter (Test-MaestroFixDiff.ps1) Fail-Closed Tests ==='
    $diffScript = Join-Path $scriptsDir 'Test-MaestroFixDiff.ps1'

    Assert-Test 'Exits 0 when agent_output has zero push items (escalation run)' {
        $ao = Join-Path $tmp 'agent_output_noop.json'
        @{ items = @(@{ type = 'add_comment'; body = 'Escalating' }, @{ type = 'add_labels'; labels = @('maestro-ai-escalated') }) } | ConvertTo-Json -Depth 4 | Set-Content $ao
        $out = & pwsh -NoProfile -File $diffScript -AgentOutputPath $ao -SkipLiveGitHubChecks
        if ($LASTEXITCODE -ne 0) { throw "Exit code $LASTEXITCODE" }
    }

    Assert-Test 'Accepts clean bounded BootStrapMsBuild.targets patch' {
        $p = Join-Path $tmp 'good.patch'
        @'
diff --git a/eng/BootStrapMsBuild.targets b/eng/BootStrapMsBuild.targets
index 1111111..2222222 100644
--- a/eng/BootStrapMsBuild.targets
+++ b/eng/BootStrapMsBuild.targets
@@ -10,3 +10,4 @@
   <ItemGroup>
+    <RoslynDeps Include="$(RoslynDir)\*.deps.json" />
   </ItemGroup>
'@ | Set-Content $p
        & pwsh -NoProfile -File $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Exit code $LASTEXITCODE" }
    }

    Assert-Test 'Accepts approved dnceng feed in NuGet.config' {
        $p = Join-Path $tmp 'good_nuget.patch'
        @'
diff --git a/NuGet.config b/NuGet.config
index 1111111..2222222 100644
--- a/NuGet.config
+++ b/NuGet.config
@@ -5,2 +5,3 @@
+    <add key="dotnet12" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet12/nuget/v3/index.json" />
'@ | Set-Content $p
        & pwsh -NoProfile -File $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Exit code $LASTEXITCODE" }
    }

    Assert-Throws 'Rejects unapproved external feed in NuGet.config' {
        $p = Join-Path $tmp 'bad_nuget.patch'
        @'
diff --git a/NuGet.config b/NuGet.config
index 1111111..2222222 100644
--- a/NuGet.config
+++ b/NuGet.config
@@ -5,2 +5,3 @@
+    <add key="evil" value="https://evil.example.com/v3/index.json" />
'@ | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'Unapproved NuGet feed URL'

    Assert-Throws 'Rejects .github workflow edits' {
        $p = Join-Path $tmp 'bad_gh.patch'
        @'
diff --git a/.github/workflows/ci.yml b/.github/workflows/ci.yml
index 1111111..2222222 100644
--- a/.github/workflows/ci.yml
+++ b/.github/workflows/ci.yml
@@ -1,2 +1,3 @@
+# oops
'@ | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'forbidden path'

    Assert-Throws 'Rejects [ActiveIssue] test muting' {
        $p = Join-Path $tmp 'bad_mute.patch'
        @'
diff --git a/src/TaskAnalyzer/Foo.cs b/src/TaskAnalyzer/Foo.cs
index 1111111..2222222 100644
--- a/src/TaskAnalyzer/Foo.cs
+++ b/src/TaskAnalyzer/Foo.cs
@@ -1,2 +1,3 @@
+[ActiveIssue("https://github.com/dotnet/msbuild/issues/1")]
'@ | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'Forbidden test-muting'

    Assert-Throws 'Rejects VS-shared desktop assembly bump (SystemTextJsonVersion)' {
        $p = Join-Path $tmp 'bad_stj.patch'
        @'
diff --git a/eng/Versions.props b/eng/Versions.props
index 1111111..2222222 100644
--- a/eng/Versions.props
+++ b/eng/Versions.props
@@ -20,2 +20,2 @@
-    <SystemTextJsonVersion>9.0.0</SystemTextJsonVersion>
+    <SystemTextJsonVersion>10.0.0</SystemTextJsonVersion>
'@ | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'VS-shared desktop assembly'

    Assert-Throws 'Rejects src/MSBuild/app.config edits' {
        $p = Join-Path $tmp 'bad_appconfig.patch'
        @'
diff --git a/src/MSBuild/app.config b/src/MSBuild/app.config
index 1111111..2222222 100644
--- a/src/MSBuild/app.config
+++ b/src/MSBuild/app.config
@@ -1,2 +1,3 @@
+<!-- redirect -->
'@ | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'forbidden path'

    Assert-Throws 'Rejects unparseable diff --git header (fail closed)' {
        $p = Join-Path $tmp 'bad_hdr.patch'
        @'
diff --git "a/eng/Versions.props" "b/eng/Versions.props"
@@ -1,1 +1,1 @@
+x
'@ | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'Unparseable diff --git header'

    Assert-Throws 'Rejects >5 touched files' {
        $p = Join-Path $tmp 'too_many_files.patch'
        $sb = @()
        foreach ($f in @('eng/Versions.props','eng/Version.Details.xml','eng/Version.Details.props','eng/BootStrapMsBuild.targets','eng/Tools.props','global.json')) {
            $sb += "diff --git a/$f b/$f"
            $sb += '@@ -1,1 +1,1 @@'
            $sb += '+<!-- x -->'
        }
        $sb | Set-Content $p
        & $diffScript -OfflinePatchPath $p -SkipLiveGitHubChecks | Out-Null
    } 'touches 6 files'

    Write-Host '=== 3. Tier 1 VersionPrefix Bumper (Invoke-MaestroVersionBump.ps1) Tests ==='
    $bumpScript = Join-Path $scriptsDir 'Invoke-MaestroVersionBump.ps1'

    Assert-Test 'Bumps vs18.9 preserving inline DotNetFinalVersionKind & forward-flow comment byte-for-byte' {
        $baseV = Join-Path $tmp 'base_vs189.props'
        $prV   = Join-Path $tmp 'pr_vs189.props'
        $ciY   = Join-Path $tmp 'ci_vs189.yml'
        $xmlContent = "<Project>`n  <PropertyGroup>`n    <VersionPrefix>18.9.27</VersionPrefix><DotNetFinalVersionKind>release</DotNetFinalVersionKind><!-- Keep next to VersionPrefix to create a conflict in forward-flow -->`n  </PropertyGroup>`n</Project>`n"
        [System.IO.File]::WriteAllText($baseV, $xmlContent, (New-Object System.Text.UTF8Encoding($false)))
        [System.IO.File]::WriteAllText($prV, $xmlContent, (New-Object System.Text.UTF8Encoding($false)))
        '  - job: CheckVersionBumpOnReleaseBranches' | Set-Content $ciY

        $res = (& $bumpScript -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY) | ConvertFrom-Json
        if ($res.action -ne 'bumped' -or $res.new_version -ne '18.9.28') { throw "Unexpected result: $($res | ConvertTo-Json -Compress)" }
        $after = [System.IO.File]::ReadAllText($prV)
        $expected = $xmlContent.Replace('18.9.27', '18.9.28')
        if ($after -ne $expected) { throw "Byte-exact preservation failed!`nExpected: $expected`nActual: $after" }

        # Re-running must be a strict no-op (prevents synchronize self-trigger loop!)
        $res2 = (& $bumpScript -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY) | ConvertFrom-Json
        if ($res2.action -ne 'noop') { throw "Expected idempotent noop on second run, got: $($res2 | ConvertTo-Json -Compress)" }
    }

    Assert-Test 'No-ops on vs18.12+ when CheckVersionBumpOnReleaseBranches is absent' {
        $baseV = Join-Path $tmp 'base_vs1812.props'
        $prV   = Join-Path $tmp 'pr_vs1812.props'
        $ciY   = Join-Path $tmp 'ci_vs1812.yml'
        '<Project><PropertyGroup><VersionPrefix>18.12.2</VersionPrefix><DotNetFinalVersionKind>release</DotNetFinalVersionKind></PropertyGroup></Project>' | Set-Content $baseV
        Copy-Item $baseV $prV -Force
        '  - job: WindowsFull' | Set-Content $ciY
        $res = (& $bumpScript -BaseVersionsPropsPath $baseV -PrVersionsPropsPath $prV -TargetCiYamlPath $ciY) | ConvertFrom-Json
        if ($res.action -ne 'noop') { throw "Expected noop on vs18.12, got $($res.action)" }
    }

    Write-Host '=== 4. Historical Precedent Ranker (Find-MaestroPrecedents.ps1) Tests ==='
    $precScript  = Join-Path $scriptsDir 'Find-MaestroPrecedents.ps1'
    $catalogPath = Join-Path $repoRoot '.github\skills\maestro-pr-triage\references\case-catalog.jsonl'

    Assert-Test 'Ranks #15491 at top for Roslyn CS9057 failure and excludes superseded entries' {
        $fb = Join-Path $tmp 'fail_roslyn.json'
        @{
            upstream     = 'dotnet/roslyn'
            base_ref     = 'main'
            pr_files     = @('eng/Version.Details.xml', 'eng/Version.Details.props')
            failed_jobs  = @(@{ name = 'Windows Core'; error_lines = @("CS9057: Analyzer references version '5.14.0.0' of the compiler") })
            failed_tests = @('PackageContractTests.GeneratedPackagesHaveExpectedShippingContract')
        } | ConvertTo-Json -Depth 5 | Set-Content $fb
        $res = (& $precScript -FailureBundle $fb -Catalog $catalogPath -Top 5) | ConvertFrom-Json
        if ($res.matches.Count -eq 0 -or $res.matches[0].pr -ne 15491) {
            throw "Expected #15491 as top match, got: $($res.matches[0].pr)"
        }
    }

    Assert-Test 'Ranks #15643 for Roslyn deps.json failure' {
        $fb = Join-Path $tmp 'fail_deps.json'
        @{
            upstream     = 'dotnet/roslyn'
            base_ref     = 'main'
            pr_files     = @('eng/Version.Details.xml', 'eng/BootStrapMsBuild.targets')
            failed_jobs  = @(@{ name = 'Windows Core'; error_lines = @('Missing Roslyn deps.json in stage2 bootstrap') })
            failed_tests = @()
        } | ConvertTo-Json -Depth 5 | Set-Content $fb
        $res = (& $precScript -FailureBundle $fb -Catalog $catalogPath -Top 5) | ConvertFrom-Json
        $topPrs = @($res.matches | ForEach-Object { $_.pr })
        if (15643 -notin $topPrs) {
            throw "Expected #15643 in top matches, got: $($topPrs -join ', ')"
        }
    }
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "`nSummary: $passed passed, $failed failed."
if ($failed -gt 0) { exit 1 }
exit 0
