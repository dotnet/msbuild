# Copyright (c) Microsoft. All rights reserved.

<#
.SYNOPSIS
Fetches deterministic PerfStar MT regression evidence from the read-only PerfStar API and writes
all six bounded PerfStar evidence files.

.DESCRIPTION
This trusted-job entry point owns orchestration only. HTTP transport, retry/backoff, schema
validation, sanitization, scenario identity, and report formatting live in purpose-specific modules
under ../components. No Entra, Kusto, or Azure DevOps credentials are used.
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$ApiUrl = '',
    [string[]]$AllowedApiHosts = @(),
    [ValidateRange(1, 52428800)][long]$MaximumResponseBytes = 10MB,
    [ValidateRange(5, 300)][int]$TimeoutSeconds = 60,
    [ValidateRange(1, 5)][int]$MaximumAttempts = 4,
    [scriptblock]$SleepSecondsAction = { param([int]$Seconds) Start-Sleep -Seconds $Seconds },
    $HttpMessageHandler = $null
)

$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot '..\components\clients\PerfStarApiClient.psm1') -Force
Import-Module (Join-Path $PSScriptRoot '..\components\evidence\RegressionDetection.psm1') -Force
Import-Module (Join-Path $PSScriptRoot '..\components\reporting\RegressionReportWriter.psm1') -Force

$resolvedApiUrl = if (-not [string]::IsNullOrWhiteSpace($ApiUrl))
{
    $ApiUrl
}
elseif (-not [string]::IsNullOrWhiteSpace($env:PERFSTAR_REGRESSIONS_API_URL))
{
    $env:PERFSTAR_REGRESSIONS_API_URL
}
else
{
    Get-DefaultPerfStarApiUrl
}

$clientParams = @{
    ApiUrl = $resolvedApiUrl
    MaximumResponseBytes = $MaximumResponseBytes
    TimeoutSeconds = $TimeoutSeconds
    MaximumAttempts = $MaximumAttempts
}
if ($AllowedApiHosts.Count -gt 0)
{
    $clientParams['AllowedHosts'] = $AllowedApiHosts
}

$client = New-PerfStarApiClient @clientParams
$apiResponse = Get-PerfStarMtRegressions `
    -Client $client `
    -SleepSecondsAction $SleepSecondsAction `
    -HttpMessageHandler $HttpMessageHandler

$bundle = New-RegressionEvidenceBundle -ApiResponse $apiResponse

Write-RegressionDetectionReport -Report $bundle.DetectionReport -OutputDirectory $OutputDirectory
Write-ActualRunEvidenceReport -Report $bundle.EvidenceReport -OutputDirectory $OutputDirectory
Write-DiagnosticEvidenceReport -Report $bundle.DiagnosticReport -OutputDirectory $OutputDirectory

$candidateCount = [int]$bundle.DetectionReport.candidateCount
if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_OUTPUT))
{
    "has_regressions=$($candidateCount -gt 0 ? 'true' : 'false')" | Add-Content -LiteralPath $env:GITHUB_OUTPUT
    "regression_count=$candidateCount" | Add-Content -LiteralPath $env:GITHUB_OUTPUT
}

$excludedRuns = @($bundle.DetectionReport.excludedRuns)
Write-Host "Fetched schema v$($apiResponse.schemaVersion) PerfStar MT regression payload from $resolvedApiUrl."
Write-Host "Detector returned $candidateCount GOLD candidate(s) across $(@($bundle.DetectionReport.scenarios).Count) scenario(s) (eligible runs: $($apiResponse.summary.eligibleRunCount), excluded runs: $($apiResponse.summary.excludedRunCount))."
foreach ($entry in $excludedRuns)
{
    Write-Host "  excluded $($entry.backend) build $($entry.buildId) ($($entry.buildNumber)): $($entry.reason)"
}

foreach ($candidate in @($bundle.DetectionReport.candidates))
{
    Write-Host "  candidate $($candidate.Severity) $($candidate.Os) '$($candidate.ScenarioPair)' [key $($candidate.ScenarioKey)] current build $($candidate.CurrentBuildNumber), $($candidate.CurrentMtSamples) MT sample(s)."
}

Write-Host "Wrote 6 PerfStar evidence files to $OutputDirectory."
