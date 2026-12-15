[CmdletBinding()]
param(
    [string]$Repository = $(if ($env:MAESTRO_TARGET_REPO) { $env:MAESTRO_TARGET_REPO } elseif ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$PrNumber = $env:PR_NUMBER,
    [string]$BuildId,
    [string]$OutputDir,
    [string]$DownloadBinlogs,
    [switch]$AllowHistoricalReplay,
    [int]$AdoDefinitionId = 75
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Import-Module (Join-Path $PSScriptRoot 'MaestroAutomationCommon.psm1') -Force

if ([string]::IsNullOrWhiteSpace($BuildId)) { Test-MaestroInputFormat -Repository $Repository -PrNumber $PrNumber }
else { Test-MaestroInputFormat -Repository $Repository -PrNumber $PrNumber -BuildId $BuildId }

$adoApi = 'https://dev.azure.com/dnceng-public/public/_apis'
$adoUi  = 'https://dev.azure.com/dnceng-public/public/_build/results'

function Get-Field([object]$Obj, [string]$Name, [object]$Default = $null) {
    if ($null -eq $Obj) { return $Default }
    $p = $Obj.PSObject.Properties[$Name]
    if ($null -ne $p -and $null -ne $p.Value) { return $p.Value }
    return $Default
}

function ConvertTo-RawIssues([object]$Rec) {
    $iss = Get-Field $Rec 'issues'
    if ($null -eq $iss) { return @() }
    return @($iss | ForEach-Object { [ordered]@{ type = [string](Get-Field $_ 'type' ''); message = [string](Get-Field $_ 'message' '') } })
}

function Write-Bundle([System.Collections.IDictionary]$Bundle) {
    $json = $Bundle | ConvertTo-Json -Depth 10
    if (-not [string]::IsNullOrWhiteSpace($OutputDir)) {
        New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
        $json | Set-Content -Path (Join-Path $OutputDir 'failures.json') -Encoding utf8
    }
    Write-Output $json
}

$pr = Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$PrNumber"
if ($null -eq $pr) { throw "Could not retrieve PR #$PrNumber from $Repository" }
$prFiles  = @(Invoke-GhApiPagedJson -Endpoint "repos/$Repository/pulls/$PrNumber/files" -MaxPages 35 | ForEach-Object { $_.filename })
$upstream = Get-MaestroUpstreamFromTitle -Title ([string]$pr.title)

# Merge conflicts produce no AzDO build.
if ((Get-Field $pr 'mergeable_state' '') -eq 'dirty' -or (Get-Field $pr 'mergeable') -eq $false) {
    Write-Bundle ([ordered]@{
        pr_number = [int]$PrNumber; head_sha = [string]$pr.head.sha; base_ref = [string]$pr.base.ref
        upstream = $upstream; pr_files = $prFiles; kind = 'merge_conflict'; build_id = $null; build_url = $null
        error_hash = 'conflict:' + (Get-NormalizedErrorHash -Signatures @($prFiles | Sort-Object))
        has_build_error = $false; version_bump_only = $false
        failed_jobs = @(); failed_tests = @(); binlogs = @(); partial_binlog_legs = @()
    })
    exit 0
}

# Resolve AzDO buildId from latest msbuild-pr check run if omitted.
if ([string]::IsNullOrWhiteSpace($BuildId)) {
    $msbuildPr = Get-MaestroLatestCheckRun -Repository $Repository -HeadSha $pr.head.sha -CheckName 'msbuild-pr'
    if ($null -eq $msbuildPr -or [string]$msbuildPr.details_url -notmatch 'buildId=(\d+)') {
        throw "No msbuild-pr check run with buildId found on PR #$PrNumber ($($pr.head.sha))"
    }
    $BuildId = $Matches[1]
}

# Single AzDO build lookup + freshness check (fails closed on null merge_commit_sha).
if ($AllowHistoricalReplay) {
    $build = Invoke-AdoGetJson -Url "$adoApi/build/builds/${BuildId}?api-version=7.1"
    $defId = Get-Field (Get-Field $build 'definition') 'id'
    if ($null -eq $defId -or [int]$defId -ne $AdoDefinitionId) { throw "AzDO build $BuildId belongs to definition $defId, expected $AdoDefinitionId" }
} else {
    $build = Test-AzdoBuildFreshness -BuildId $BuildId -ExpectedHeadSha $pr.head.sha -ExpectedMergeCommitSha ([string](Get-Field $pr 'merge_commit_sha' '')) -AdoDefinitionId $AdoDefinitionId -PrNumber $PrNumber
}

# Single AzDO timeline fetch + single AzDO artifacts fetch.
$records = @((Invoke-AdoGetJson -Url "$adoApi/build/builds/${BuildId}/timeline?api-version=7.1").records)
$allArtifacts = @()
try { $allArtifacts = @(Get-Field (Invoke-AdoGetJson -Url "$adoApi/build/builds/${BuildId}/artifacts?api-version=7.1") 'value' @()) }
catch { Write-Warning "Could not list AzDO build $BuildId artifacts: $($_.Exception.Message)" }
$testLogArts = @($allArtifacts | Where-Object { $_.name -like '*test logs*' })

$hasBuildError = $false
foreach ($rec in $records) {
    foreach ($iss in @(Get-Field $rec 'issues' @())) {
        if ((Get-Field $iss 'type' '') -eq 'error' -and [string](Get-Field $iss 'message' '') -match '\berror (CS|MSB|NU|NETSDK)\d+:') {
            $hasBuildError = $true; break
        }
    }
    if ($hasBuildError) { break }
}

function Test-HasErrorIssue([object]$Rec) {
    foreach ($iss in @(Get-Field $Rec 'issues' @())) {
        if ((Get-Field $iss 'type' '') -eq 'error') { return $true }
    }
    return $false
}

$failedJobRecs = @($records | Where-Object {
    if ($_.type -ne 'Job') { return $false }
    $jr = Get-Field $_ 'result'
    if ($jr -in @('failed', 'canceled', 'abandoned') -or ($build.status -eq 'completed' -and $_.state -ne 'completed')) { return $true }
    if ($jr -eq 'succeededWithIssues') {
        $jid = $_.id
        if (Test-HasErrorIssue $_) { return $true }
        return (@($records | Where-Object { (Get-Field $_ 'parentId') -eq $jid -and (Test-HasErrorIssue $_) }).Count -gt 0)
    }
    return $false
})

$failedJobs = [System.Collections.Generic.List[object]]::new()
$allSignatures = [System.Collections.Generic.List[string]]::new()
$failedTests = [System.Collections.Generic.List[string]]::new()
$failedTestDetails = [System.Collections.Generic.List[object]]::new()

$trxTmp = Join-Path ([System.IO.Path]::GetTempPath()) "maestro-fail-trx-$BuildId-$PID"
if ($failedJobRecs.Count -gt 0 -and $testLogArts.Count -gt 0) { New-Item -ItemType Directory -Force -Path $trxTmp | Out-Null }
try {
    foreach ($job in $failedJobRecs) {
        $allChildTasks = @($records | Where-Object { (Get-Field $_ 'parentId') -eq $job.id })
        $failedChildTasks = @($allChildTasks | Where-Object {
            $tr = Get-Field $_ 'result'
            $tr -in @('failed', 'canceled', 'abandoned') -or
            ($tr -eq 'succeededWithIssues' -and (Test-HasErrorIssue $_)) -or
            ($build.status -eq 'completed' -and $_.state -ne 'completed')
        })
        $errLines = [System.Collections.Generic.List[string]]::new()
        $taskUrls = [System.Collections.Generic.List[string]]::new()
        foreach ($t in $failedChildTasks) {
            $taskUrls.Add("${adoUi}?buildId=${BuildId}&view=logs&j=$($job.id)&t=$($t.id)")
            foreach ($iss in @(Get-Field $t 'issues' @())) {
                $msg = [string](Get-Field $iss 'message' '')
                if ((Get-Field $iss 'type' '') -eq 'error' -and -not [string]::IsNullOrWhiteSpace($msg)) { $errLines.Add($msg); $allSignatures.Add("$($job.name): $msg") }
            }
            $logUrl = [string](Get-Field (Get-Field $t 'log') 'url' '')
            if ($errLines.Count -lt 10 -and -not [string]::IsNullOrWhiteSpace($logUrl)) {
                $logText = Invoke-AdoGetText -Url "${logUrl}?api-version=7.1"
                if (-not [string]::IsNullOrEmpty($logText)) {
                    $errMatches = @($logText -split "`r?`n" | Where-Object { $_ -match '##\[error\]|\berror (CS|MSB|NU|NETSDK)\d+:|Failed!|Unhandled exception' } | Select-Object -Last 15)
                    foreach ($m in $errMatches) {
                        $errLines.Add($m); $allSignatures.Add("$($job.name): $m")
                        if ($m -match '\berror (CS|MSB|NU|NETSDK)\d+:') { $hasBuildError = $true }
                    }
                }
            }
        }

        # Download "*test logs*" TRX artifact ONLY for failed jobs (matched by leg tokens).
        $trxOk = $false; $jobFailedTests = [string[]]@(); $matchingArt = $null
        $jobTokens = @(Get-MaestroLegTokens ([string]$job.name))
        if ($jobTokens.Count -gt 0) {
            foreach ($art in $testLogArts) {
                $aTokens = @(Get-MaestroLegTokens ([string]$art.name -replace '(?i)\s*test logs\s*$', ''))
                if ($aTokens.Count -gt 0 -and @($aTokens | Where-Object { $_ -notin $jobTokens }).Count -eq 0 -and @($jobTokens | Where-Object { $_ -notin $aTokens }).Count -eq 0) {
                    $matchingArt = $art; break
                }
            }
        }
        $artDlUrl = [string](Get-Field (Get-Field $matchingArt 'resource') 'downloadUrl' '')
        if (-not [string]::IsNullOrWhiteSpace($artDlUrl)) {
            $tz = Join-Path $trxTmp "t_$(($matchingArt.name -replace '[^A-Za-z0-9._-]','_')).zip"
            try {
                if (Invoke-BoundedDownload -Url $artDlUrl -OutFile $tz -MaxBytes 268435456 -TimeoutSec 180 -Retries 3) {
                    $trxDetails = @(Read-BoundedTrxFailedTests -ZipPath $tz -IncludeDetails)
                    $jobFailedTests = [string[]]@($trxDetails | ForEach-Object { [string]$_.test })
                    $trxOk = $true
                    foreach ($td in $trxDetails) {
                        $tn = [string]$td.test
                        $failedTests.Add($tn); $allSignatures.Add("test:$tn")
                        if ($failedTestDetails.Count -lt 25) {
                            $failedTestDetails.Add([ordered]@{
                                job = [string]$job.name; test = $tn
                                message = [string]$td.message; stack_trace = [string]$td.stack_trace; stdout_tail = [string]$td.stdout_tail
                            })
                        }
                    }
                }
            } catch { $trxOk = $false; $jobFailedTests = [string[]]@() }
            finally { Remove-Item -LiteralPath $tz -Force -ErrorAction SilentlyContinue }
        }

        $jobResult = [string](Get-Field $job 'result' "abandoned($($job.state))")
        if ($errLines.Count -eq 0) { $allSignatures.Add("$($job.name): job $jobResult") }
        $rawTasks = @($allChildTasks | ForEach-Object {
            [ordered]@{ type = [string](Get-Field $_ 'type' ''); name = [string](Get-Field $_ 'name' ''); result = [string](Get-Field $_ 'result' ''); issues = @(ConvertTo-RawIssues $_) }
        })
        $failedJobs.Add([ordered]@{
            id = $job.id; name = [string]$job.name; result = $jobResult
            log_url = if ($taskUrls.Count -gt 0) { $taskUrls[0] } else { "${adoUi}?buildId=${BuildId}&view=logs&j=$($job.id)" }
            task_urls = @($taskUrls); error_lines = @($errLines | Select-Object -Unique | Select-Object -First 25)
            raw_job = [ordered]@{ name = [string]$job.name; issues = @(ConvertTo-RawIssues $job) }
            raw_tasks = $rawTasks; trx_ok = $trxOk; failed_tests = $jobFailedTests
        })
    }
} finally { if (Test-Path -LiteralPath $trxTmp) { Remove-Item -LiteralPath $trxTmp -Recurse -Force -ErrorAction SilentlyContinue } }

# Optional hardened binlog download & extraction (bounded per-zip, per-artifact, per-entry, and cumulative).
$stagedBinlogs = [System.Collections.Generic.List[string]]::new()
$partialLegs = [System.Collections.Generic.List[string]]::new()
if (-not [string]::IsNullOrWhiteSpace($DownloadBinlogs)) {
    New-Item -ItemType Directory -Force -Path $DownloadBinlogs | Out-Null
    $logArtifacts = @($allArtifacts | Where-Object {
        $_.name -match '^(CoreOnLinux|CoreOnWindows|CoreOnMac|FullOnWindows|FullOnWindows Release) build logs$' -or $_.name -match '^BuildLogs_SourceBuild_Managed_Attempt\d+$'
    })
    [long]$maxZip = 524288000; [long]$maxArt = 2147483648; [long]$maxTotal = 4294967296; [long]$totalBytes = 0
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) "maestro-binlogs-$BuildId-$PID"
    New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null
    try {
        $ai = 0
        foreach ($art in $logArtifacts) {
            $ai++; $artName = [string]$art.name; $safeName = $artName -replace '[^A-Za-z0-9._-]', '_'
            $dlUrl = [string](Get-Field (Get-Field $art 'resource') 'downloadUrl' '')
            if ([string]::IsNullOrWhiteSpace($dlUrl)) { $partialLegs.Add($artName); continue }
            $zipFile = Join-Path $tempRoot "art_${ai}.zip"
            if (-not (Invoke-BoundedDownload -Url $dlUrl -OutFile $zipFile -MaxBytes $maxZip -TimeoutSec 600 -Retries 3)) {
                Write-Warning "Skipping '$artName': download failed or exceeded size cap."; $partialLegs.Add($artName); continue
            }
            try { $uncomp = Test-SafeZipBounds -ZipPath $zipFile -MaxUncompressedBytes $maxArt }
            catch { Write-Warning "Skipping '$artName': archive validation rejected ($($_.Exception.Message))."; $partialLegs.Add($artName); Remove-Item -LiteralPath $zipFile -Force -ErrorAction SilentlyContinue; continue }
            if (($totalBytes + $uncomp) -gt $maxTotal) { Write-Warning "Cumulative uncompressed budget reached at '$artName'; stopping extraction."; $partialLegs.Add($artName); break }

            $extracted = 0; [long]$legWritten = 0; $hitCap = $false
            $zip = [System.IO.Compression.ZipFile]::OpenRead($zipFile)
            try {
                $fi = 0
                foreach ($entry in $zip.Entries) {
                    $norm = $entry.FullName -replace '\\', '/'
                    if ($norm.EndsWith('/') -or -not $norm.EndsWith('.binlog', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                    $rem = [Math]::Min($maxArt - $legWritten, $maxTotal - $totalBytes)
                    if ($rem -le 0) { $hitCap = $true; break }
                    $destName = "${ai}_${fi}_${safeName}.binlog"; $destPath = Join-Path $DownloadBinlogs $destName
                    $inStream = $entry.Open(); $outStream = [System.IO.File]::Create($destPath)
                    try { Copy-BoundedStream -InputStream $inStream -OutputStream $outStream -MaxBytes $rem; $written = $outStream.Position }
                    catch { $outStream.Dispose(); $outStream = $null; Remove-Item -LiteralPath $destPath -Force -ErrorAction SilentlyContinue; Write-Warning "Stopping '$artName': $($_.Exception.Message)"; $hitCap = $true; break }
                    finally { if ($null -ne $outStream) { $outStream.Dispose() }; $inStream.Dispose() }
                    $legWritten += $written; $totalBytes += $written; $stagedBinlogs.Add("/data/binlogs/$destName"); $fi++; $extracted++
                }
            } finally { $zip.Dispose(); Remove-Item -LiteralPath $zipFile -Force -ErrorAction SilentlyContinue }
            if ($extracted -eq 0 -or $hitCap) { $partialLegs.Add($artName) }
            if ($totalBytes -ge $maxTotal) { break }
        }
    } finally { Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue }

    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_ENV)) {
        Add-Content -Path $env:GITHUB_ENV -Value 'GH_AW_BINLOG_DIR=/data/binlogs'
        Add-Content -Path $env:GITHUB_ENV -Value "GH_AW_BINLOG_HOST_PATH=${adoUi}?buildId=${BuildId}"
        Add-Content -Path $env:GITHUB_ENV -Value 'GH_AW_BINLOG_LIST<<GH_AW_EOF'
        if ($stagedBinlogs.Count -gt 0) { Add-Content -Path $env:GITHUB_ENV -Value ($stagedBinlogs -join "`n") }
        Add-Content -Path $env:GITHUB_ENV -Value 'GH_AW_EOF'
    }
}

Write-Bundle ([ordered]@{
    pr_number = [int]$PrNumber; head_sha = [string]$pr.head.sha; base_ref = [string]$pr.base.ref
    upstream = $upstream; pr_files = $prFiles; kind = 'azdo_build_failure'; build_id = [int]$BuildId
    build_url = "${adoUi}?buildId=${BuildId}"; build_result = [string](Get-Field $build 'result' $build.status)
    error_hash = (Get-NormalizedErrorHash -Signatures @($allSignatures)); has_build_error = $hasBuildError
    version_bump_only = ($failedJobs.Count -eq 1 -and $failedJobs[0].name -eq 'Check Version Bump On Release Branches')
    failed_jobs = $failedJobs.ToArray(); failed_tests = @($failedTests | Select-Object -Unique)
    failed_test_details = $failedTestDetails.ToArray()
    binlogs = $stagedBinlogs.ToArray(); partial_binlog_legs = $partialLegs.ToArray()
})
exit 0
