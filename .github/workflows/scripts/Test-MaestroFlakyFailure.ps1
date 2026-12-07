[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$BuildId,
    [int]$AdoDefinitionId = 75
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw "Invalid repository: '$Repository'" }
if ($BuildId -notmatch '^[0-9]+$') { throw "Invalid BuildId: '$BuildId'" }

$adoApi = 'https://dev.azure.com/dnceng-public/public/_apis'
$build = Invoke-RestMethod -Uri "$adoApi/build/builds/${BuildId}?api-version=7.1" -TimeoutSec 30
if ([int]$build.definition.id -ne $AdoDefinitionId) {
    throw "Build $BuildId is definition $($build.definition.id), expected $AdoDefinitionId"
}

$timeline = Invoke-RestMethod -Uri "$adoApi/build/builds/${BuildId}/timeline?api-version=7.1" -TimeoutSec 30
$failedJobs = @($timeline.records | Where-Object {
    $rVal = if ($_.PSObject.Properties['result']) { $_.result } else { $null }
    $_.type -eq 'Job' -and $rVal -in @('failed', 'canceled', 'partiallySucceeded', 'abandoned')
})

# Never classify as flaky if CheckVersionBumpOnReleaseBranches failed or if any build/compile/restore error occurred.
if (@($failedJobs | Where-Object { $_.name -eq 'Check Version Bump On Release Branches' }).Count -gt 0) {
    Write-Output (@{ is_known_flaky_only = $false; reason = 'Version bump check failed'; matched_tests = @() } | ConvertTo-Json -Compress)
    exit 0
}

foreach ($rec in @($timeline.records | Where-Object { $_.PSObject.Properties['issues'] -and $_.issues })) {
    foreach ($iss in @($rec.issues | Where-Object { $_.type -eq 'error' })) {
        if ([string]$iss.message -match '\berror (CS|MSB|NU|NETSDK)\d+:') {
            Write-Output (@{ is_known_flaky_only = $false; kind = 'build_error'; reason = "Non-test build error detected: $($iss.message)"; matched_tests = @() } | ConvertTo-Json -Compress)
            exit 0
        }
    }
}

# Check for known transient AzDO infrastructure / runner communication / network flakes with zero build errors.
$infraPatterns = @(
    'The hosted runner lost communication',
    'The agent .* lost communication',
    'The job running on agent .* has exceeded the maximum execution time',
    'The HTTP request timed out',
    'Response status code does not indicate success: (502|503|504)'
)
$infraHit = $null
foreach ($rec in @($timeline.records | Where-Object { $_.PSObject.Properties['issues'] -and $_.issues })) {
    foreach ($iss in @($rec.issues | Where-Object { $_.type -eq 'error' })) {
        foreach ($pat in $infraPatterns) {
            if ([string]$iss.message -match $pat) { $infraHit = [string]$iss.message; break }
        }
        if ($infraHit) { break }
    }
    if ($infraHit) { break }
}

# Collect all failed tests from AzDO Test Runs API.
$failedTests = New-Object System.Collections.Generic.HashSet[string]
try {
    $runs = Invoke-RestMethod -Uri "$adoApi/test/runs?buildUri=$([System.Uri]::EscapeDataString("vstfs:///Build/Build/$BuildId"))&api-version=7.1" -TimeoutSec 30
    foreach ($tr in @($runs.value | Where-Object { $_.passedTests -lt $_.totalTests })) {
        $results = Invoke-RestMethod -Uri "$adoApi/test/Runs/$($tr.id)/results?outcomes=Failed&`$top=50&api-version=7.1" -TimeoutSec 30
        foreach ($r in @($results.value)) {
            $name = if ($r.automatedTestName) { [string]$r.automatedTestName } else { [string]$r.testCaseTitle }
            if (-not [string]::IsNullOrWhiteSpace($name)) { [void]$failedTests.Add($name) }
        }
    }
} catch {}

if ($failedTests.Count -eq 0) {
    if ($infraHit) {
        Write-Output (@{
            is_known_flaky_only = $true
            kind                = 'transient_infra'
            reason              = "Transient AzDO infrastructure error detected with zero build/test errors: $infraHit"
            matched_tests       = @()
        } | ConvertTo-Json -Depth 4 -Compress)
        exit 0
    }
    Write-Output (@{ is_known_flaky_only = $false; kind = 'unknown'; reason = 'No failed tests and no recognized transient infra signature'; matched_tests = @() } | ConvertTo-Json -Compress)
    exit 0
}

if ($failedTests.Count -gt 5) {
    Write-Output (@{ is_known_flaky_only = $false; kind = 'many_test_failures'; reason = "Failed test count ($($failedTests.Count)) exceeds flaky-retry bound (5)"; matched_tests = @() } | ConvertTo-Json -Compress)
    exit 0
}

# Verify 100% of failed tests match an open flaky-test issue in the repository.
$matched = New-Object System.Collections.Generic.List[object]
foreach ($fullName in $failedTests) {
    $clean = ($fullName -split '\(')[0]
    $method = ($clean -split '\.')[-1]
    if ($method.Length -lt 6) {
        Write-Output (@{ is_known_flaky_only = $false; kind = 'ambiguous_test'; reason = "Test name '$fullName' too ambiguous to match flaky issue"; matched_tests = @() } | ConvertTo-Json -Compress)
        exit 0
    }
    $q = [System.Uri]::EscapeDataString("repo:$Repository is:issue is:open label:flaky-test `"$method`"")
    $search = (& gh api "search/issues?q=$q&per_page=5") -join "`n" | ConvertFrom-Json
    $hit = @($search.items) | Select-Object -First 1
    if ($null -eq $hit) {
        Write-Output (@{ is_known_flaky_only = $false; kind = 'unknown_test_failure'; reason = "No open flaky-test issue found for '$method'"; matched_tests = @() } | ConvertTo-Json -Compress)
        exit 0
    }
    $matched.Add([ordered]@{ test = $fullName; issue_number = [int]$hit.number; issue_url = [string]$hit.html_url })
}

Write-Output (@{
    is_known_flaky_only = $true
    kind                = 'known_flaky_test'
    reason              = "All $($matched.Count) failing test(s) match open flaky-test issue(s) with zero build errors"
    matched_tests       = $matched.ToArray()
} | ConvertTo-Json -Depth 6 -Compress)
exit 0
