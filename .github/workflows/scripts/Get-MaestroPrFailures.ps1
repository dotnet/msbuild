[CmdletBinding()]
param(
    [string]$Repository = $(if ($env:MAESTRO_TARGET_REPO) { $env:MAESTRO_TARGET_REPO } elseif ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'dotnet/msbuild' }),
    [string]$PrNumber = $env:PR_NUMBER,
    [string]$BuildId,
    [string]$OutputDir,
    [string]$DownloadBinlogs,
    [switch]$Normalize,
    [switch]$AllowHistoricalReplay,
    [int]$AdoDefinitionId = 75
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Import-Module (Join-Path $PSScriptRoot 'MaestroAutomationCommon.psm1') -Force

Test-MaestroInputFormat -Repository $Repository -PrNumber $PrNumber
if (-not [string]::IsNullOrWhiteSpace($BuildId) -and $BuildId -notmatch '^[0-9]+$') {
    throw "Invalid numeric BuildId: '$BuildId'"
}

$adoApi = 'https://dev.azure.com/dnceng-public/public/_apis'
$adoUi  = 'https://dev.azure.com/dnceng-public/public/_build/results'

function Invoke-AdoGetJson([string]$Url) {
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        try {
            return Invoke-RestMethod -Uri $Url -TimeoutSec 30
        } catch {
            if ($attempt -eq 4) { throw }
            Start-Sleep -Seconds (2 * $attempt)
        }
    }
}

function Invoke-AdoGetText([string]$Url) {
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            return Invoke-RestMethod -Uri $Url -TimeoutSec 30
        } catch {
            if ($attempt -eq 3) { return '' }
            Start-Sleep -Seconds (2 * $attempt)
        }
    }
}

function Test-SafeZipArchive {
    param(
        [Parameter(Mandatory)][string]$ZipPath,
        [long]$MaxUncompressedBytes = 2147483648,
        [int]$MaxEntries = 65536,
        [long]$MaxCentralDirBytes = 16777216
    )

    # Bounded ZIP/ZIP64 EOCD preflight BEFORE instantiating ZipArchive so hostile central directories cannot allocate unbounded memory.
    $fs = [System.IO.File]::OpenRead($ZipPath)
    try {
        $fileLen = $fs.Length
        if ($fileLen -lt 22) { throw 'Archive smaller than ZIP EOCD minimum size' }
        $tailLen = [int][Math]::Min($fileLen, 22 + 65535)
        $tail = New-Object byte[] $tailLen
        $fs.Seek($fileLen - $tailLen, [System.IO.SeekOrigin]::Begin) | Out-Null
        $read = 0
        while ($read -lt $tailLen) {
            $n = $fs.Read($tail, $read, $tailLen - $read)
            if ($n -le 0) { break }
            $read += $n
        }

        $eocdIdx = -1
        for ($i = $tailLen - 22; $i -ge 0; $i--) {
            if ($tail[$i] -eq 0x50 -and $tail[$i+1] -eq 0x4B -and $tail[$i+2] -eq 0x05 -and $tail[$i+3] -eq 0x06) {
                $commentLen = [BitConverter]::ToUInt16($tail, $i + 20)
                if ($i + 22 + $commentLen -eq $tailLen) {
                    $eocdIdx = $i
                    break
                }
            }
        }
        if ($eocdIdx -lt 0) { throw 'Invalid ZIP: EOCD signature not found' }

        $diskNo = [BitConverter]::ToUInt16($tail, $eocdIdx + 4)
        $cdDisk = [BitConverter]::ToUInt16($tail, $eocdIdx + 6)
        $entriesOnDisk = [uint64][BitConverter]::ToUInt16($tail, $eocdIdx + 8)
        $entryCount    = [uint64][BitConverter]::ToUInt16($tail, $eocdIdx + 10)
        $cdSize        = [uint64][BitConverter]::ToUInt32($tail, $eocdIdx + 12)
        $cdOffset      = [uint64][BitConverter]::ToUInt32($tail, $eocdIdx + 16)
        $eocdOffset    = $fileLen - $tailLen + $eocdIdx
        $trailerOffset = [uint64]$eocdOffset

        # Check ZIP64 locator immediately before EOCD
        if ($eocdOffset -ge 20) {
            $locBuf = New-Object byte[] 20
            $fs.Seek($eocdOffset - 20, [System.IO.SeekOrigin]::Begin) | Out-Null
            if ($fs.Read($locBuf, 0, 20) -eq 20 -and $locBuf[0] -eq 0x50 -and $locBuf[1] -eq 0x4B -and $locBuf[2] -eq 0x06 -and $locBuf[3] -eq 0x07) {
                $z64Disk   = [BitConverter]::ToUInt32($locBuf, 4)
                $z64Offset = [BitConverter]::ToUInt64($locBuf, 8)
                $z64Total  = [BitConverter]::ToUInt32($locBuf, 16)
                if ($z64Disk -ne 0 -or $z64Total -ne 1 -or $z64Offset -gt [uint64]$fileLen) { throw 'Invalid ZIP64 locator' }
                $z64Buf = New-Object byte[] 56
                $fs.Seek([long]$z64Offset, [System.IO.SeekOrigin]::Begin) | Out-Null
                if ($fs.Read($z64Buf, 0, 56) -ne 56 -or $z64Buf[0] -ne 0x50 -or $z64Buf[1] -ne 0x4B -or $z64Buf[2] -ne 0x06 -or $z64Buf[3] -ne 0x06) {
                    throw 'Invalid ZIP64 EOCD record'
                }
                $entriesOnDisk = [BitConverter]::ToUInt64($z64Buf, 24)
                $entryCount    = [BitConverter]::ToUInt64($z64Buf, 32)
                $cdSize        = [BitConverter]::ToUInt64($z64Buf, 40)
                $cdOffset      = [BitConverter]::ToUInt64($z64Buf, 48)
                $trailerOffset = $z64Offset
            } elseif ($diskNo -ne 0 -or $cdDisk -ne 0 -or $entriesOnDisk -ne $entryCount) {
                throw 'Multi-disk or inconsistent ZIP header rejected'
            }
        }

        if ($entryCount -gt [uint64]$MaxEntries) { throw "ZIP entry count $entryCount exceeds cap $MaxEntries" }
        if ($cdSize -gt [uint64]$MaxCentralDirBytes) { throw "ZIP central directory size $cdSize exceeds cap $MaxCentralDirBytes" }
        if ($cdOffset -gt $trailerOffset -or $cdSize -gt ($trailerOffset - $cdOffset)) { throw 'Corrupt ZIP central directory bounds' }
    } finally {
        $fs.Dispose()
    }

    $totalUncomp = [long]0
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        if ($zip.Entries.Count -gt $MaxEntries) { throw "Opened ZIP entries exceed $MaxEntries" }
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName -replace '\\', '/'
            if ([string]::IsNullOrWhiteSpace($name) -or $name.Contains("`0") -or $name.StartsWith('/')) {
                throw "Suspicious ZIP entry path: '$name'"
            }
            $parts = $name -split '/'
            if ($parts -contains '..' -or ($parts[0].Length -ge 2 -and [char]::IsLetter($parts[0][0]) -and $parts[0][1] -eq ':')) {
                throw "Path traversal / rooted ZIP entry rejected: '$name'"
            }
            # Reject Unix symlinks / devices / FIFOs encoded in ExternalAttributes (upper 16 bits = POSIX mode).
            $unixMode = ($entry.ExternalAttributes -shr 16) -band 0xFFFF
            $fileType = $unixMode -band 0xF000
            if ($fileType -ne 0 -and $fileType -ne 0x8000 -and $fileType -ne 0x4000) {
                throw "Unsupported POSIX entry type (symlink/device) rejected: '$name' (mode=0x$($fileType.ToString('X')))"
            }
            $totalUncomp += $entry.Length
            if ($totalUncomp -gt $MaxUncompressedBytes) {
                throw "Uncompressed size $totalUncomp exceeds cap $MaxUncompressedBytes (possible zip bomb)"
            }
        }
    } finally {
        $zip.Dispose()
    }
    return $totalUncomp
}

$pr = Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$PrNumber"
$prFiles = @(Invoke-GhApiPagedJson -Endpoint "repos/$Repository/pulls/$PrNumber/files" -MaxPages 35 | ForEach-Object { $_.filename })
$upstream = Get-MaestroUpstreamFromTitle -Title $pr.title

# Handle merge conflicts (CONFLICTING PRs produce no AzDO build).
if ($pr.mergeable_state -eq 'dirty' -or $pr.mergeable -eq $false) {
    $conflictFiles = @($prFiles | Sort-Object)
    $conflictHash = 'conflict:' + (Get-NormalizedErrorHash -Signatures $conflictFiles)
    $conflictBundle = [ordered]@{
        pr_number          = [int]$PrNumber
        head_sha           = $pr.head.sha
        base_ref           = $pr.base.ref
        upstream           = $upstream
        pr_files           = $prFiles
        kind               = 'merge_conflict'
        build_id           = $null
        build_url          = $null
        error_hash         = $conflictHash
        version_bump_only  = $false
        failed_jobs        = @()
        failed_tests       = @()
        binlogs            = @()
        partial_binlog_legs = @()
    }
    if (-not [string]::IsNullOrWhiteSpace($OutputDir)) {
        New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
        $conflictBundle | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $OutputDir 'failures.json') -Encoding utf8
    }
    Write-Output ($conflictBundle | ConvertTo-Json -Depth 8)
    exit 0
}

# Resolve AzDO buildId from msbuild-pr check run if not explicitly passed.
if ([string]::IsNullOrWhiteSpace($BuildId)) {
    $checksResp = Invoke-GhApiJson -Endpoint "repos/$Repository/commits/$($pr.head.sha)/check-runs?per_page=100"
    $msbuildPr = @($checksResp.check_runs) | Where-Object { $_.name -eq 'msbuild-pr' -and $_.app.id -eq 9426 } | Sort-Object completed_at -Descending | Select-Object -First 1
    if ($null -eq $msbuildPr -or $msbuildPr.details_url -notmatch 'buildId=(\d+)') {
        throw "No msbuild-pr check run with buildId found on PR #$PrNumber ($($pr.head.sha))"
    }
    $BuildId = $Matches[1]
}

$build = Invoke-AdoGetJson -Url "$adoApi/build/builds/${BuildId}?api-version=7.1"
if ([int]$build.definition.id -ne $AdoDefinitionId) {
    throw "AzDO build $BuildId belongs to definition $($build.definition.id), expected $AdoDefinitionId"
}
if (-not $AllowHistoricalReplay) {
    if ($build.sourceBranch -ne "refs/pull/$PrNumber/merge") {
        throw "AzDO build $BuildId sourceBranch '$($build.sourceBranch)' does not match PR #$PrNumber"
    }
    $buildPrSha = $build.triggerInfo.'pr.sourceSha'
    if ([string]::IsNullOrWhiteSpace($buildPrSha) -or $buildPrSha -ne $pr.head.sha) {
        throw "AzDO build $BuildId analyzed pr.sourceSha='$buildPrSha' != PR head '$($pr.head.sha)' (stale build)"
    }
    if (-not [string]::IsNullOrWhiteSpace($build.sourceVersion) -and -not [string]::IsNullOrWhiteSpace($pr.merge_commit_sha) -and $build.sourceVersion -ne $pr.merge_commit_sha) {
        throw "AzDO build $BuildId merge commit '$($build.sourceVersion)' != PR merge_commit_sha '$($pr.merge_commit_sha)' (base advanced)"
    }
}

$timeline = Invoke-AdoGetJson -Url "$adoApi/build/builds/${BuildId}/timeline?api-version=7.1"
$records = @($timeline.records)
$jobsById = @{}
foreach ($r in $records | Where-Object { $_.type -eq 'Job' }) {
    $jobsById[$r.id] = $r
}

$failedJobs = New-Object System.Collections.Generic.List[object]
$allSignatures = New-Object System.Collections.Generic.List[string]
$failedTests = New-Object System.Collections.Generic.List[string]

foreach ($job in ($records | Where-Object {
    $rVal = if ($_.PSObject.Properties['result']) { $_.result } else { $null }
    $_.type -eq 'Job' -and (
        $rVal -in @('failed', 'canceled', 'partiallySucceeded', 'abandoned') -or
        ($build.status -eq 'completed' -and $_.state -ne 'completed')
    )
})) {
    $childTasks = @($records | Where-Object {
        $trVal = if ($_.PSObject.Properties['result']) { $_.result } else { $null }
        $_.parentId -eq $job.id -and (
            $trVal -in @('failed', 'partiallySucceeded', 'canceled', 'abandoned') -or
            ($build.status -eq 'completed' -and $_.state -ne 'completed')
        )
    })
    $errLines = New-Object System.Collections.Generic.List[string]
    $taskUrls = New-Object System.Collections.Generic.List[string]

    foreach ($t in $childTasks) {
        $tUrl = "${adoUi}?buildId=${BuildId}&view=logs&j=$($job.id)&t=$($t.id)"
        $taskUrls.Add($tUrl)
        if ($t.PSObject.Properties['issues'] -and $t.issues) {
            foreach ($iss in @($t.issues | Where-Object { $_.type -eq 'error' })) {
                $msg = [string]$iss.message
                if (-not [string]::IsNullOrWhiteSpace($msg)) {
                    $errLines.Add($msg)
                    $allSignatures.Add("$($job.name): $msg")
                }
            }
        }
        if ($errLines.Count -lt 10 -and $t.PSObject.Properties['log'] -and $t.log -and $t.log.url) {
            $logText = Invoke-AdoGetText -Url "$($t.log.url)?api-version=7.1"
            if ($logText -is [string] -and $logText.Length -gt 0) {
                $matches = @($logText -split "`r?`n" | Where-Object { $_ -match '##\[error\]|\berror (CS|MSB|NU|NETSDK)\d+:|Failed!|Unhandled exception' } | Select-Object -Last 15)
                foreach ($m in $matches) {
                    $errLines.Add($m)
                    $allSignatures.Add("$($job.name): $m")
                }
            }
        }
    }

    $jobResult = if ($job.PSObject.Properties['result'] -and $job.result) { [string]$job.result } else { "abandoned($($job.state))" }
    if ($errLines.Count -eq 0) {
        $allSignatures.Add("$($job.name): job $jobResult")
    }

    $failedJobs.Add([ordered]@{
        id          = $job.id
        name        = $job.name
        result      = $jobResult
        log_url     = if ($taskUrls.Count -gt 0) { $taskUrls[0] } else { "${adoUi}?buildId=${BuildId}&view=logs&j=$($job.id)" }
        task_urls   = @($taskUrls)
        error_lines = @($errLines | Select-Object -Unique | Select-Object -First 25)
    })
}

# Collect failed tests from anonymously accessible "*test logs*" TRX artifacts (the dnceng-public Test Management API
# /_apis/test/runs is NOT anonymously accessible — see Get-FlakyTests.ps1).
try {
    $allArtsResp = Invoke-AdoGetJson -Url "$adoApi/build/builds/${BuildId}/artifacts?api-version=7.1"
    $testLogArts = @($allArtsResp.value | Where-Object { $_.name -like '*test logs*' })
    $curlBin = if (Get-Command curl.exe -ErrorAction SilentlyContinue) { 'curl.exe' } else { 'curl' }
    $trxTmp  = Join-Path ([System.IO.Path]::GetTempPath()) "maestro-fail-trx-$BuildId-$PID"
    New-Item -ItemType Directory -Force -Path $trxTmp | Out-Null
    try {
        foreach ($art in $testLogArts) {
            if ([string]::IsNullOrWhiteSpace([string]$art.resource.downloadUrl)) { continue }
            $tz = Join-Path $trxTmp "t_$(($art.name -replace '[^A-Za-z0-9._-]','_')).zip"
            $prevN = $PSNativeCommandUseErrorActionPreference
            $PSNativeCommandUseErrorActionPreference = $false
            & $curlBin -sSL --fail --retry 2 --max-time 120 --max-filesize 268435456 -o $tz $art.resource.downloadUrl 2>$null
            $trc = $LASTEXITCODE
            $PSNativeCommandUseErrorActionPreference = $prevN
            if ($trc -ne 0 -or -not (Test-Path $tz) -or (Get-Item $tz).Length -eq 0) { continue }
            try {
                [void](Test-SafeZipArchive -ZipPath $tz -MaxUncompressedBytes 536870912)
                $z = [System.IO.Compression.ZipFile]::OpenRead($tz)
                try {
                    foreach ($e in $z.Entries) {
                        if (-not $e.FullName.EndsWith('.trx', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                        $settings = New-Object System.Xml.XmlReaderSettings
                        $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
                        $settings.XmlResolver = $null
                        $stream = $e.Open()
                        $reader = [System.Xml.XmlReader]::Create($stream, $settings)
                        $doc = New-Object System.Xml.XmlDocument
                        $doc.XmlResolver = $null
                        try { $doc.Load($reader) } finally { $reader.Dispose(); $stream.Dispose() }
                        $nsm = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
                        $nsm.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
                        foreach ($n in $doc.SelectNodes('//t:UnitTestResult[@outcome="Failed"]', $nsm)) {
                            $tn = [string]$n.GetAttribute('testName')
                            if (-not [string]::IsNullOrWhiteSpace($tn)) {
                                $failedTests.Add($tn)
                                $allSignatures.Add("test:$tn")
                            }
                        }
                    }
                } finally { $z.Dispose() }
            } catch {}
            Remove-Item $tz -Force -ErrorAction SilentlyContinue
        }
    } finally {
        Remove-Item $trxTmp -Recurse -Force -ErrorAction SilentlyContinue
    }
} catch {
    # Non-fatal: some build failures fail before test log artifacts exist.
}

$versionBumpOnly = ($failedJobs.Count -eq 1 -and $failedJobs[0].name -eq 'Check Version Bump On Release Branches')
$errorHash = if ($Normalize -or $allSignatures.Count -gt 0) {
    Get-NormalizedErrorHash -Signatures @($allSignatures)
} else {
    'no-error-sig'
}

# Optional hardened binlog download & extraction (adopted from dotnet/arcade#17670).
$stagedBinlogs = New-Object System.Collections.Generic.List[string]
$partialLegs   = New-Object System.Collections.Generic.List[string]

if (-not [string]::IsNullOrWhiteSpace($DownloadBinlogs)) {
    New-Item -ItemType Directory -Force -Path $DownloadBinlogs | Out-Null
    $artsResp = Invoke-AdoGetJson -Url "$adoApi/build/builds/${BuildId}/artifacts?api-version=7.1"
    $logArtifacts = @($artsResp.value | Where-Object {
        $_.name -match '^(CoreOnLinux|CoreOnWindows|CoreOnMac|FullOnWindows|FullOnWindows Release) build logs$' -or
        $_.name -match '^BuildLogs_SourceBuild_Managed_Attempt\d+$'
    })

    $maxZipBytes   = [long]524288000     # 500 MB per zip
    $maxUnzipBytes = [long]2147483648    # 2 GB per artifact
    $maxTotalBytes = [long]4294967296    # 4 GB cumulative
    $totalBytes    = [long]0
    $tempRoot      = Join-Path ([System.IO.Path]::GetTempPath()) "maestro-binlogs-$BuildId-$PID"
    New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null

    try {
        $ai = 0
        $curlCmd = if (Get-Command curl.exe -ErrorAction SilentlyContinue) { 'curl.exe' } else { 'curl' }
        foreach ($art in $logArtifacts) {
            $ai++
            $artName = [string]$art.name
            $safeName = $artName -replace '[^A-Za-z0-9._-]', '_'
            $dlUrl = [string]$art.resource.downloadUrl
            if ([string]::IsNullOrWhiteSpace($dlUrl)) { $partialLegs.Add($artName); continue }

            $zipFile = Join-Path $tempRoot "art_${ai}.zip"
            if (Test-Path $zipFile) { Remove-Item $zipFile -Force }

            # Seekable file download (never a pipe) with bounded max-filesize and retries.
            $prevNative = $PSNativeCommandUseErrorActionPreference
            $PSNativeCommandUseErrorActionPreference = $false
            & $curlCmd -sSL --fail --retry 3 --retry-delay 2 --max-time 600 --max-filesize $maxZipBytes -o $zipFile $dlUrl 2>$null
            $rc = $LASTEXITCODE
            $PSNativeCommandUseErrorActionPreference = $prevNative

            if ($rc -ne 0 -or -not (Test-Path $zipFile)) {
                Write-Warning "Skipping '$artName': download failed or exceeded size cap (curl exit $rc)."
                $partialLegs.Add($artName)
                continue
            }

            $zipLen = (Get-Item $zipFile).Length
            if ($zipLen -eq 0 -or $zipLen -ge $maxZipBytes) {
                Write-Warning "Skipping '$artName': invalid archive length ($zipLen bytes)."
                $partialLegs.Add($artName)
                continue
            }

            try {
                $uncomp = Test-SafeZipArchive -ZipPath $zipFile -MaxUncompressedBytes $maxUnzipBytes
            } catch {
                Write-Warning "Skipping '$artName': archive validation rejected ($($_.Exception.Message))."
                $partialLegs.Add($artName)
                continue
            }

            if (($totalBytes + $uncomp) -gt $maxTotalBytes) {
                Write-Warning "Cumulative uncompressed budget ($maxTotalBytes) reached at '$artName'; stopping extraction."
                $partialLegs.Add($artName)
                break
            }

            $extractedInLeg = 0
            $zip = [System.IO.Compression.ZipFile]::OpenRead($zipFile)
            try {
                $fi = 0
                foreach ($entry in $zip.Entries) {
                    $normName = $entry.FullName -replace '\\', '/'
                    if ($normName.EndsWith('/') -or -not $normName.EndsWith('.binlog', [System.StringComparison]::OrdinalIgnoreCase)) {
                        continue
                    }
                    $destName = "${ai}_${fi}_${safeName}.binlog"
                    $destPath = Join-Path $DownloadBinlogs $destName
                    $inStream = $entry.Open()
                    $outStream = [System.IO.File]::Create($destPath)
                    try {
                        $inStream.CopyTo($outStream, 1048576)
                    } finally {
                        $outStream.Dispose()
                        $inStream.Dispose()
                    }
                    $stagedBinlogs.Add("/data/binlogs/$destName")
                    $fi++
                    $extractedInLeg++
                }
            } finally {
                $zip.Dispose()
            }

            if ($extractedInLeg -eq 0) {
                $partialLegs.Add($artName)
            } else {
                $totalBytes += $uncomp
            }
            Remove-Item $zipFile -Force -ErrorAction SilentlyContinue
        }
    } finally {
        Remove-Item $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_ENV)) {
        Add-Content -Path $env:GITHUB_ENV -Value 'GH_AW_BINLOG_DIR=/data/binlogs'
        Add-Content -Path $env:GITHUB_ENV -Value "GH_AW_BINLOG_HOST_PATH=${adoUi}?buildId=${BuildId}"
        Add-Content -Path $env:GITHUB_ENV -Value 'GH_AW_BINLOG_LIST<<GH_AW_EOF'
        if ($stagedBinlogs.Count -gt 0) {
            Add-Content -Path $env:GITHUB_ENV -Value ($stagedBinlogs -join "`n")
        }
        Add-Content -Path $env:GITHUB_ENV -Value 'GH_AW_EOF'
    }
}

    $buildResult = if ($build.PSObject.Properties['result'] -and $build.result) { [string]$build.result } else { [string]$build.status }
    $bundle = [ordered]@{
        pr_number           = [int]$PrNumber
        head_sha            = $pr.head.sha
        base_ref            = $pr.base.ref
        upstream            = $upstream
        pr_files            = $prFiles
        kind                = 'azdo_build_failure'
        build_id            = [int]$BuildId
        build_url           = "${adoUi}?buildId=${BuildId}"
        build_result        = $buildResult
        error_hash          = $errorHash
        version_bump_only   = $versionBumpOnly
        failed_jobs         = $failedJobs.ToArray()
        failed_tests        = @($failedTests | Select-Object -Unique)
        binlogs             = $stagedBinlogs.ToArray()
        partial_binlog_legs = $partialLegs.ToArray()
    }

$json = $bundle | ConvertTo-Json -Depth 8
if (-not [string]::IsNullOrWhiteSpace($OutputDir)) {
    New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
    $json | Set-Content -Path (Join-Path $OutputDir 'failures.json') -Encoding utf8
}
Write-Output $json
exit 0
