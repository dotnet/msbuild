[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$BuildId,
    [int]$AdoDefinitionId = 75
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw "Invalid repository: '$Repository'" }
if ($BuildId -notmatch '^[0-9]+$') { throw "Invalid BuildId: '$BuildId'" }

function Emit-NoRetry([string]$Kind, [string]$Reason) {
    Write-Output (@{ is_known_flaky_only = $false; kind = $Kind; reason = $Reason; matched_tests = @() } | ConvertTo-Json -Depth 4 -Compress)
    exit 0
}

function Get-LegTokens([string]$Name) {
    # Split camelCase artifact names (e.g. "CoreOnMac test logs", "FullOnWindows Release test logs")
    $spaced = [regex]::Replace($Name, '(?<=[a-z0-9])(?=[A-Z])', ' ')
    $n = $spaced.ToLowerInvariant() -replace '[^a-z0-9]+', ' '
    return @($n -split '\s+' | ForEach-Object { if ($_ -eq 'mac') { 'macos' } else { $_ } } |
        Where-Object { $_ -in @('windows', 'linux', 'macos', 'core', 'full', 'release', 'multithreaded', 'source', 'build') } |
        Select-Object -Unique)
}

$adoApi = 'https://dev.azure.com/dnceng-public/public/_apis'
$build = Invoke-RestMethod -Uri "$adoApi/build/builds/${BuildId}?api-version=7.1" -TimeoutSec 30
if ([int]$build.definition.id -ne $AdoDefinitionId) {
    throw "Build $BuildId is definition $($build.definition.id), expected $AdoDefinitionId"
}

$timeline = Invoke-RestMethod -Uri "$adoApi/build/builds/${BuildId}/timeline?api-version=7.1" -TimeoutSec 30
$records  = @($timeline.records)
$failedJobs = @($records | Where-Object {
    $rVal = if ($_.PSObject.Properties['result']) { $_.result } else { $null }
    $_.type -eq 'Job' -and (
        $rVal -in @('failed', 'canceled', 'partiallySucceeded', 'abandoned') -or
        ($build.status -eq 'completed' -and $_.state -ne 'completed')
    )
})

if ($failedJobs.Count -eq 0) {
    Emit-NoRetry 'no_failed_jobs' 'No failed jobs found in AzDO build timeline'
}

if (@($failedJobs | Where-Object { $_.name -eq 'Check Version Bump On Release Branches' }).Count -gt 0) {
    Emit-NoRetry 'version_bump' 'Check Version Bump On Release Branches failed'
}

# Reject immediately if any compiler / MSBuild / NuGet / SDK diagnostic error appears in timeline issues.
foreach ($rec in @($records | Where-Object { $_.PSObject.Properties['issues'] -and $_.issues })) {
    foreach ($iss in @($rec.issues | Where-Object { $_.type -eq 'error' })) {
        if ([string]$iss.message -match '\berror (CS|MSB|NU|NETSDK)\d+:') {
            Emit-NoRetry 'build_error' "Non-test build error detected: $($iss.message)"
        }
    }
}

$infraPatterns = @(
    'The hosted runner lost communication',
    'The agent .* lost communication',
    'The job running on agent .* has exceeded the maximum execution time',
    'The HTTP request timed out',
    'Response status code does not indicate success: (502|503|504)'
)

function Test-IsTransientInfraMessage([string]$Message, [string[]]$Patterns = $infraPatterns) {
    if ([string]::IsNullOrWhiteSpace($Message)) { return $false }
    foreach ($pat in $Patterns) {
        if ($Message -match $pat) { return $true }
    }
    return $false
}

function Get-RecordErrorMessages([object]$Record) {
    $msgs = New-Object System.Collections.Generic.List[string]
    if ($null -ne $Record -and $Record.PSObject.Properties['issues'] -and $Record.issues) {
        foreach ($iss in @($Record.issues | Where-Object { $_.type -eq 'error' })) {
            if (-not [string]::IsNullOrWhiteSpace([string]$iss.message)) {
                $msgs.Add([string]$iss.message)
            }
        }
    }
    return $msgs.ToArray()
}

function Test-JobFlakyOrInfraClassification {
    param(
        [Parameter(Mandatory)][object]$Job,
        [object[]]$JobTasks = @(),
        [string[]]$Patterns = $infraPatterns
    )
    $jobOwnErrors = @(Get-RecordErrorMessages $Job)
    $failedTasks  = @($JobTasks | Where-Object {
        $_.type -eq 'Task' -and $_.PSObject.Properties['result'] -and $_.result -in @('failed', 'canceled', 'abandoned')
    })

    $jobOwnInfra = @($jobOwnErrors | Where-Object { Test-IsTransientInfraMessage $_ $Patterns })
    $jobOwnNonInfra = @($jobOwnErrors | Where-Object {
        -not (Test-IsTransientInfraMessage $_ $Patterns) -and
        $_ -notmatch '(?i)^The job .* failed\.?$|^One or more tasks failed'
    })

    $allTasksInfra = $true
    $anyTaskInfra  = $false
    $matchedInfraMsg = if ($jobOwnInfra.Count -gt 0) { $jobOwnInfra[0] } else { $null }
    $testRunnerTasks = New-Object System.Collections.Generic.List[string]
    $unexplainedTasks = New-Object System.Collections.Generic.List[string]

    foreach ($t in $failedTasks) {
        $tName = [string]$t.name
        $tErrs = @(Get-RecordErrorMessages $t)
        $tInfra = @($tErrs | Where-Object { Test-IsTransientInfraMessage $_ $Patterns })
        $tNonInfra = @($tErrs | Where-Object { -not (Test-IsTransientInfraMessage $_ $Patterns) })

        # A task is infra-explained only if all its errors are transient infra (or it was canceled/killed by a job-level infra error with no task errors).
        $taskIsInfra = ($tInfra.Count -gt 0 -and $tNonInfra.Count -eq 0) -or ($tErrs.Count -eq 0 -and $jobOwnInfra.Count -gt 0)
        if ($taskIsInfra) {
            $anyTaskInfra = $true
            if ($null -eq $matchedInfraMsg -and $tInfra.Count -gt 0) { $matchedInfraMsg = $tInfra[0] }
            continue
        }

        $allTasksInfra = $false

        # Otherwise, for TRX flaky classification, the task MUST be a build/test execution task (not coverage, publish, setup, checkout, sign, etc.).
        $isBuildOrTestName = ($tName -match '(?i)^(build(\s*\(|$)|.*test(s|\s|$))') -and
            ($tName -notmatch '(?i)publish|coverage|upload|artifact|verify|copy|setup|checkout|sign|sbom|policheck|credscan|audit')
        $nonInfraAllTestOrExit = (@($tNonInfra | Where-Object {
            $_ -notmatch '(?i)Tests failed|XUnit|exited with code|Exit code \d+|Process completed with exit code'
        }).Count -eq 0)

        if ($isBuildOrTestName -and $nonInfraAllTestOrExit) {
            $testRunnerTasks.Add($tName)
        } else {
            $unexplainedTasks.Add($tName)
        }
    }

    # Pure transient infra: at least one infra error (job-level or task-level), zero non-infra job errors, and EVERY failed task is infra-explained.
    if (($jobOwnInfra.Count -gt 0 -or $anyTaskInfra) -and $jobOwnNonInfra.Count -eq 0 -and $allTasksInfra) {
        return [pscustomobject]@{
            classification = 'transient_infra'
            reason         = "$($Job.name): $matchedInfraMsg"
        }
    }

    # Unexplained non-test failed task(s) or non-infra job-level error -> fail closed!
    if ($jobOwnNonInfra.Count -gt 0) {
        return [pscustomobject]@{
            classification = 'reject'
            reason         = "Failed job '$($Job.name)' has unexplained job-level error(s): $($jobOwnNonInfra -join '; ')"
        }
    }
    if ($unexplainedTasks.Count -gt 0) {
        return [pscustomobject]@{
            classification = 'reject'
            reason         = "Failed job '$($Job.name)' has unexplained non-test failed task(s): $($unexplainedTasks -join ', ')"
        }
    }
    if ($testRunnerTasks.Count -eq 0) {
        return [pscustomobject]@{
            classification = 'reject'
            reason         = "Failed job '$($Job.name)' has no failed test-runner task and no pure transient infra signature"
        }
    }

    return [pscustomobject]@{
        classification = 'needs_trx'
        reason         = "Failed test-runner task(s): $($testRunnerTasks -join ', ')"
    }
}

function Read-BoundedTrxFailedTests {
    param(
        [Parameter(Mandatory)][string]$ZipPath,
        [int]$MaxEntries = 2048,
        [long]$MaxSingleTrxBytes = 62914560,
        [long]$MaxTotalUncompressedBytes = 536870912
    )
    $found = New-Object System.Collections.Generic.HashSet[string]
    $totalBytes = [long]0
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        if ($zip.Entries.Count -gt $MaxEntries) {
            throw "TRX archive entry count $($zip.Entries.Count) exceeds limit $MaxEntries"
        }
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName -replace '\\', '/'
            if ([string]::IsNullOrWhiteSpace($name) -or $name.Contains("`0") -or $name.StartsWith('/')) {
                throw "Suspicious ZIP entry path: '$name'"
            }
            $parts = $name -split '/'
            if ($parts -contains '..' -or ($parts[0].Length -ge 2 -and [char]::IsLetter($parts[0][0]) -and $parts[0][1] -eq ':')) {
                throw "Path traversal / rooted ZIP entry rejected: '$name'"
            }
            $unixMode = ($entry.ExternalAttributes -shr 16) -band 0xFFFF
            $fileType = $unixMode -band 0xF000
            if ($fileType -ne 0 -and $fileType -ne 0x8000 -and $fileType -ne 0x4000) {
                throw "Unsupported POSIX entry type rejected: '$name'"
            }

            $totalBytes += $entry.Length
            if ($totalBytes -gt $MaxTotalUncompressedBytes) {
                throw "Cumulative uncompressed ZIP size $totalBytes exceeds limit $MaxTotalUncompressedBytes"
            }

            if (-not $name.EndsWith('.trx', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
            if ($entry.Length -gt $MaxSingleTrxBytes) {
                throw "TRX entry '$name' uncompressed size $($entry.Length) exceeds limit $MaxSingleTrxBytes"
            }

            $settings = New-Object System.Xml.XmlReaderSettings
            $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
            $settings.XmlResolver = $null
            $settings.MaxCharactersInDocument = $MaxSingleTrxBytes
            $settings.MaxCharactersFromEntities = 0

            $stream = $entry.Open()
            try {
                $reader = [System.Xml.XmlReader]::Create($stream, $settings)
                try {
                    while ($reader.Read()) {
                        if ($reader.NodeType -eq [System.Xml.XmlNodeType]::Element -and $reader.LocalName -eq 'UnitTestResult') {
                            if ($reader.GetAttribute('outcome') -eq 'Failed') {
                                $tn = [string]$reader.GetAttribute('testName')
                                if (-not [string]::IsNullOrWhiteSpace($tn)) {
                                    [void]$found.Add($tn)
                                }
                            }
                        }
                    }
                } finally {
                    $reader.Dispose()
                }
            } finally {
                $stream.Dispose()
            }
        }
    } finally {
        $zip.Dispose()
    }
    return @($found)
}

# Fetch anonymously accessible build artifacts (*test logs* contain .trx files — per Get-FlakyTests.ps1,
# the dnceng-public Test Management API is NOT anonymously accessible).
try {
    $artsResp = Invoke-RestMethod -Uri "$adoApi/build/builds/${BuildId}/artifacts?api-version=7.1" -TimeoutSec 30
} catch {
    Emit-NoRetry 'artifact_fetch_error' "Could not list AzDO build artifacts (fail closed): $($_.Exception.Message)"
}
$testLogArtifacts = @($artsResp.value | Where-Object { $_.name -like '*test logs*' })

$curlCmd = if (Get-Command curl.exe -ErrorAction SilentlyContinue) { 'curl.exe' } else { 'curl' }
$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) "maestro-trx-$BuildId-$PID"
New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null

$failedTests = New-Object System.Collections.Generic.HashSet[string]
$infraReasons = New-Object System.Collections.Generic.List[string]

try {
    # Every SINGLE failed job and failed task must be positively attributed to EITHER (a) pure transient infra
    # OR (b) >=1 failed .trx test in its matching "*test logs*" artifact with zero unexplained non-test failures!
    foreach ($job in $failedJobs) {
        $jobTasks = @($records | Where-Object { $_.parentId -eq $job.id })
        $cls = Test-JobFlakyOrInfraClassification -Job $job -JobTasks $jobTasks -Patterns $infraPatterns

        if ($cls.classification -eq 'transient_infra') {
            $infraReasons.Add($cls.reason)
            continue
        }
        if ($cls.classification -eq 'reject') {
            Emit-NoRetry 'unexplained_job_failure' "$($cls.reason) (fail closed)"
        }

        # Otherwise this job MUST have a matching "*test logs*" artifact containing >=1 failed .trx test.
        $jobTokens = Get-LegTokens ([string]$job.name)
        $matchingArt = $null
        foreach ($art in $testLogArtifacts) {
            $aTokens = Get-LegTokens ([string]$art.name -replace '(?i)\s*test logs\s*$', '')
            $allIn = ($aTokens.Count -gt 0) -and (@($aTokens | Where-Object { $_ -notin $jobTokens }).Count -eq 0) -and (@($jobTokens | Where-Object { $_ -notin $aTokens }).Count -eq 0)
            if ($allIn) { $matchingArt = $art; break }
        }

        if ($null -eq $matchingArt -or [string]::IsNullOrWhiteSpace([string]$matchingArt.resource.downloadUrl)) {
            Emit-NoRetry 'unexplained_job_failure' "Failed job '$($job.name)' has no matching '*test logs*' artifact and no pure transient infra signature (fail closed)"
        }

        $zipPath = Join-Path $tempRoot "trx_$(($matchingArt.name -replace '[^A-Za-z0-9._-]','_')).zip"
        $prevNative = $PSNativeCommandUseErrorActionPreference
        $PSNativeCommandUseErrorActionPreference = $false
        & $curlCmd -sSL --fail --retry 3 --retry-delay 2 --max-time 180 --max-filesize 268435456 -o $zipPath $matchingArt.resource.downloadUrl 2>$null
        $rc = $LASTEXITCODE
        $PSNativeCommandUseErrorActionPreference = $prevNative
        if ($rc -ne 0 -or -not (Test-Path $zipPath) -or (Get-Item $zipPath).Length -eq 0) {
            Emit-NoRetry 'trx_download_failed' "Failed to download '$($matchingArt.name)' for failed job '$($job.name)' (fail closed)"
        }

        $jobFailedTestCount = 0
        try {
            $jobTrxFailed = @(Read-BoundedTrxFailedTests -ZipPath $zipPath)
            foreach ($tn in $jobTrxFailed) {
                [void]$failedTests.Add($tn)
                $jobFailedTestCount++
            }
        } catch {
            Emit-NoRetry 'trx_parse_failed' "Failed to parse TRX in '$($matchingArt.name)' (fail closed): $($_.Exception.Message)"
        }

        if ($jobFailedTestCount -eq 0) {
            Emit-NoRetry 'non_test_job_failure' "Failed job '$($job.name)' had 0 failed TRX tests (likely build/restore/script failure; fail closed)"
        }
    }
} finally {
    Remove-Item $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failedTests.Count -eq 0) {
    if ($infraReasons.Count -gt 0) {
        Write-Output (@{
            is_known_flaky_only = $true
            kind                = 'transient_infra'
            reason              = "All failed job(s) matched transient AzDO infra signatures: $($infraReasons -join '; ')"
            matched_tests       = @()
        } | ConvertTo-Json -Depth 4 -Compress)
        exit 0
    }
    Emit-NoRetry 'unknown' 'No failed tests and no transient infra signature'
}

if ($failedTests.Count -gt 5) {
    Emit-NoRetry 'many_test_failures' "Failed test count ($($failedTests.Count)) exceeds flaky-retry bound (5)"
}

# Verify 100% of failed TRX tests match an open flaky-test issue in the repository.
$matched = New-Object System.Collections.Generic.List[object]
foreach ($fullName in $failedTests) {
    $clean = ($fullName -split '\(')[0]
    $method = ($clean -split '\.')[-1]
    if ($method.Length -lt 6) { Emit-NoRetry 'ambiguous_test' "Test name '$fullName' too short to match unambiguously" }
    $q = [System.Uri]::EscapeDataString("repo:$Repository is:issue is:open label:flaky-test `"$method`"")
    $search = ((& gh api "search/issues?q=$q&per_page=5") -join "`n") | ConvertFrom-Json
    $hit = @($search.items) | Select-Object -First 1
    if ($null -eq $hit) { Emit-NoRetry 'unknown_test_failure' "No open flaky-test issue found for '$method'" }
    $matched.Add([ordered]@{ test = $fullName; issue_number = [int]$hit.number; issue_url = [string]$hit.html_url })
}

Write-Output (@{
    is_known_flaky_only = $true
    kind                = 'known_flaky_test'
    reason              = "All $($failedJobs.Count) failed job(s) and $($matched.Count) failed TRX test(s) match open flaky-test issue(s) with zero unexplained failures"
    matched_tests       = $matched.ToArray()
} | ConvertTo-Json -Depth 6 -Compress)
exit 0
