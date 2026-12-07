[CmdletBinding()]
param(
    [string]$Repository = $(if ($env:MAESTRO_TARGET_REPO) { $env:MAESTRO_TARGET_REPO } elseif ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$PrNumber = $env:PR_NUMBER,
    [string]$ExpectedSha = $env:EXPECTED_SHA,
    [string]$AgentOutputPath = $(if ($env:AGENT_OUTPUT) { $env:AGENT_OUTPUT } else { '/tmp/gh-aw/agent_output.json' }),
    [string]$PatchDir = $(if ($env:PATCH_DIR) { $env:PATCH_DIR } else { '/tmp/gh-aw' }),
    [string]$OfflinePatchPath,
    [switch]$SkipLiveGitHubChecks,
    [int]$MaxFiles = 5,
    [int]$MaxChangedLines = 200
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Import-Module (Join-Path $PSScriptRoot 'MaestroAutomationCommon.psm1') -Force

# 1. Inspect agent_output.json — exit 0 ONLY when there is zero push_to_pull_request_branch item
#    (so escalations, comments, labels, and ledger writes proceed cleanly without failing the job).
if ([string]::IsNullOrWhiteSpace($OfflinePatchPath)) {
    if (-not (Test-Path -LiteralPath $AgentOutputPath)) {
        throw "Agent output file not found at '$AgentOutputPath' (fail closed)"
    }
    $agentOutput = Get-Content -LiteralPath $AgentOutputPath -Raw | ConvertFrom-Json
    $items = if ($agentOutput.PSObject.Properties['items']) { @($agentOutput.items) } else { @() }
    $pushItems = @($items | Where-Object { $_.type -eq 'push_to_pull_request_branch' })
    if ($pushItems.Count -eq 0) {
        Write-Output 'No push_to_pull_request_branch output item present; skipping diff lint (escalation/no-op run).'
        exit 0
    }
    if ($pushItems.Count -gt 1) {
        throw "Expected at most 1 push_to_pull_request_branch item, found $($pushItems.Count)"
    }
}

# 2. Live freshness, PR author, labels, and Activity API provenance re-check (closes mid-run do-not-merge gap).
if (-not $SkipLiveGitHubChecks) {
    Test-MaestroInputFormat -Repository $Repository -PrNumber $PrNumber -Sha $ExpectedSha
    $pr = Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$PrNumber"
    if ($pr.state -ne 'open') { throw "PR #$PrNumber is no longer open (state=$($pr.state))" }
    if ($pr.user.login -ne 'dotnet-maestro[bot]') { throw "PR #$PrNumber author is '$($pr.user.login)', expected 'dotnet-maestro[bot]'" }
    if ($null -eq $pr.head.repo -or $pr.head.repo.full_name -ne $Repository) { throw "PR #$PrNumber is from a fork; refusing push" }
    if ($pr.head.sha -ne $ExpectedSha) { throw "PR #$PrNumber head moved mid-run: live='$($pr.head.sha)' vs expected='$ExpectedSha'" }

    $labels = @($pr.labels | ForEach-Object { $_.name })
    $blocking = @($labels | Where-Object { $_ -in @('do-not-merge', 'blocked', 'merge-when-branch-open', 'maestro-ai-escalated') })
    if ($blocking.Count -gt 0) {
        throw "PR #$PrNumber acquired blocking label(s) mid-run: $($blocking -join ', ')"
    }

    $prov = Get-MaestroBranchProvenance -Repository $Repository -HeadRef $pr.head.ref -ExpectedHeadSha $ExpectedSha
    if ($prov.status -notin @('pure_maestro', 'ai_modified')) {
        throw "PR #$PrNumber Activity API provenance failed pre-push gate: $($prov.status) ($($prov.reason))"
    }
}

# 3. Locate the exact single aw-*.patch file (fail closed on 0 or >1 patches).
$patchFile = $OfflinePatchPath
if ([string]::IsNullOrWhiteSpace($patchFile)) {
    $patches = @(Get-ChildItem -Path $PatchDir -Filter 'aw-*.patch' -File -ErrorAction Stop)
    if ($patches.Count -ne 1) {
        throw "Expected exactly 1 aw-*.patch in '$PatchDir', found $($patches.Count)"
    }
    $patchFile = $patches[0].FullName
}
if (-not (Test-Path -LiteralPath $patchFile)) {
    throw "Patch file not found: '$patchFile'"
}

$lines = @(Get-Content -LiteralPath $patchFile)
if ($lines.Count -eq 0) {
    throw "Patch file '$patchFile' is empty"
}

$allowedExact = @(
    'eng/Versions.props',
    'eng/Version.Details.xml',
    'eng/Version.Details.props',
    'eng/BootStrapMsBuild.targets',
    'eng/Tools.props',
    'global.json',
    'NuGet.config',
    'Directory.Packages.props',
    'Directory.Build.targets',
    '.editorconfig',
    '.vsts-dotnet-ci.yml'
)
$allowedPrefixes = @(
    'src/TaskAnalyzer/',
    'src/MSBuild.Bootstrap.Utils/'
)
$forbiddenPatterns = @(
    '^\.github/',
    '^AGENTS\.md$',
    '^CODEOWNERS$',
    '^eng/common/',
    '^azure-pipelines/',
    '^src/MSBuild/app\.config$',
    '^src/MSBuild/app\.amd64\.config$',
    '^eng/SourceBuildPrebuiltBaseline\.xml$'
)

$touchedFiles = New-Object System.Collections.Generic.HashSet[string]
$changedLines = 0
$currentFile  = $null
$inHunk       = $false

foreach ($line in $lines) {
    if ($line -match '^diff --git ') {
        # Fail closed on any unparseable or quoted/escaped diff --git header.
        if ($line -notmatch '^diff --git a/([^\s]+) b/([^\s]+)$') {
            throw "Unparseable diff --git header (fail closed): $line"
        }
        $aPath = $Matches[1]
        $bPath = $Matches[2]
        if ($aPath.Contains('..') -or $bPath.Contains('..') -or $aPath.StartsWith('/') -or $bPath.StartsWith('/')) {
            throw "Unsafe path in diff header: $line"
        }
        foreach ($p in @($aPath, $bPath)) {
            foreach ($forb in $forbiddenPatterns) {
                if ($p -imatch $forb) {
                    throw "Patch touches forbidden path '$p' (matched $forb)"
                }
            }
            $isAllowed = ($p -in $allowedExact) -or (@($allowedPrefixes | Where-Object { $p.StartsWith($_, [System.StringComparison]::Ordinal) }).Count -gt 0)
            if (-not $isAllowed) {
                throw "Patch touches path outside Tier 2 allowlist: '$p'"
            }
            [void]$touchedFiles.Add($p)
        }
        $currentFile = $bPath
        $inHunk = $false
        continue
    }

    if ($line -match '^GIT binary patch|^Binary files ') {
        throw "Binary patches are prohibited in Tier 2 fixes ($currentFile)"
    }
    if ($line -match '^new file mode 120000|^index .* 120000') {
        throw "Symlink mode 120000 prohibited in Tier 2 fixes ($currentFile)"
    }
    if ($line -match '^@@ ') {
        $inHunk = $true
        continue
    }
    if (-not $inHunk) { continue }

    if ($line.StartsWith('+') -and -not $line.StartsWith('+++')) {
        $changedLines++
        $added = $line.Substring(1)

        # Never allow muting/skipping tests or ignoring pipeline errors.
        if ($added -match '\[ActiveIssue\b|\bSkip\s*=|continueOnError\s*:\s*true') {
            throw "Forbidden test-muting or continueOnError addition in '$currentFile': $added"
        }

        # Enforce approved Microsoft/Azure Artifacts feed allowlist on NuGet.config (case-sensitive gap in gh-aw!).
        if ($currentFile -ieq 'NuGet.config') {
            foreach ($m in [regex]::Matches($added, 'https?://[^\s"''<>]+')) {
                $url = $m.Value
                if ($url -notmatch '^https://(pkgs\.dev\.azure\.com/(dnceng|dnceng-public)/|dnceng\.pkgs\.visualstudio\.com/|api\.nuget\.org/)') {
                    throw "Unapproved NuGet feed URL in NuGet.config: '$url'"
                }
            }
        }

        # Block automated bumps of VS-shared desktop assemblies (#10992 guardrail).
        if ($currentFile -ieq 'eng/Versions.props') {
            if ($added -match '<(SystemTextJsonVersion|SystemMemoryVersion|SystemBuffersVersion|SystemRuntimeCompilerServicesUnsafeVersion|SystemThreadingTasksExtensionsVersion)>') {
                throw "Automated bump of VS-shared desktop assembly property '$($Matches[1])' in eng/Versions.props requires human escalation (#10992)"
            }
        }
    } elseif ($line.StartsWith('-') -and -not $line.StartsWith('---')) {
        $changedLines++
    }
}

if ($touchedFiles.Count -eq 0) {
    throw "No parseable diff --git file sections found in '$patchFile' (fail closed)"
}
if ($touchedFiles.Count -gt $MaxFiles) {
    throw "Patch touches $($touchedFiles.Count) files (limit: $MaxFiles): $($touchedFiles -join ', ')"
}
if ($changedLines -gt $MaxChangedLines) {
    throw "Patch changes $changedLines lines (limit: $MaxChangedLines)"
}

Write-Output "Diff lint PASSED: $($touchedFiles.Count) file(s) ($($touchedFiles -join ', ')), $changedLines changed line(s)."
exit 0
