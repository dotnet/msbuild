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
    # Every SINGLE failed job must be positively attributed to EITHER (a) a recognized transient infra error
    # OR (b) >=1 failed .trx test in its matching "*test logs*" artifact. Any unexplained failed job fails closed!
    foreach ($job in $failedJobs) {
        $jobTasks = @($records | Where-Object { $_.parentId -eq $job.id })
        $jobErrors = New-Object System.Collections.Generic.List[string]
        foreach ($t in $jobTasks) {
            if ($t.PSObject.Properties['issues'] -and $t.issues) {
                foreach ($iss in @($t.issues | Where-Object { $_.type -eq 'error' })) {
                    $jobErrors.Add([string]$iss.message)
                }
            }
        }

        # Check if this failed job is explained by a recognized transient infra failure.
        $matchedInfra = $null
        foreach ($msg in $jobErrors) {
            foreach ($pat in $infraPatterns) {
                if ($msg -match $pat) { $matchedInfra = $msg; break }
            }
            if ($matchedInfra) { break }
        }
        if ($matchedInfra) {
            $infraReasons.Add("$($job.name): $matchedInfra")
            continue
        }

        # Otherwise this job MUST have a matching "*test logs*" artifact containing >=1 failed .trx test
        # AND zero non-test failed tasks (like restore/setup/checkout failing with no TRX).
        $jobTokens = Get-LegTokens ([string]$job.name)
        $matchingArt = $null
        foreach ($art in $testLogArtifacts) {
            $aTokens = Get-LegTokens ([string]$art.name -replace '(?i)\s*test logs\s*$', '')
            $allIn = ($aTokens.Count -gt 0) -and (@($aTokens | Where-Object { $_ -notin $jobTokens }).Count -eq 0) -and (@($jobTokens | Where-Object { $_ -notin $aTokens }).Count -eq 0)
            if ($allIn) { $matchingArt = $art; break }
        }

        if ($null -eq $matchingArt -or [string]::IsNullOrWhiteSpace([string]$matchingArt.resource.downloadUrl)) {
            Emit-NoRetry 'unexplained_job_failure' "Failed job '$($job.name)' has no matching '*test logs*' artifact and no recognized transient infra error (fail closed)"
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
            $zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
            try {
                foreach ($entry in $zip.Entries) {
                    if (-not $entry.FullName.EndsWith('.trx', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                    $settings = New-Object System.Xml.XmlReaderSettings
                    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
                    $settings.XmlResolver = $null
                    $stream = $entry.Open()
                    $reader = [System.Xml.XmlReader]::Create($stream, $settings)
                    $doc = New-Object System.Xml.XmlDocument
                    $doc.XmlResolver = $null
                    try {
                        $doc.Load($reader)
                    } finally {
                        $reader.Dispose()
                        $stream.Dispose()
                    }
                    $nsm = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
                    $nsm.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
                    foreach ($node in $doc.SelectNodes('//t:UnitTestResult[@outcome="Failed"]', $nsm)) {
                        $tn = [string]$node.GetAttribute('testName')
                        if (-not [string]::IsNullOrWhiteSpace($tn)) {
                            [void]$failedTests.Add($tn)
                            $jobFailedTestCount++
                        }
                    }
                }
            } finally {
                $zip.Dispose()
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
