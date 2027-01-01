# Copyright (c) Microsoft. All rights reserved.

Set-StrictMode -Version Latest

$script:Sha1Regex = [System.Text.RegularExpressions.Regex]::new(
    '^[0-9a-f]{40}\z',
    [System.Text.RegularExpressions.RegexOptions]::Compiled)

function Get-ScenarioIdentity
{
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Os,
        [Parameter(Mandatory)][string]$ScenarioPair
    )

    $scenarioId = "$Os/$ScenarioPair"
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($scenarioId)
    $key = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes))

    [pscustomobject][ordered]@{
        ScenarioId = $scenarioId
        ScenarioKey = $key.Substring(0, 16).ToLowerInvariant()
        Os = $Os
        ScenarioPair = $ScenarioPair
    }
}

function Get-MsBuildCompareUrl
{
    [OutputType([string])]
    param($HealthyRun, $CurrentRun)

    if ($null -eq $HealthyRun -or $null -eq $CurrentRun)
    {
        return ''
    }

    $healthySha = [string]$HealthyRun.componentSourceVersion
    $currentSha = [string]$CurrentRun.componentSourceVersion
    if (-not $script:Sha1Regex.IsMatch($healthySha) -or
        -not $script:Sha1Regex.IsMatch($currentSha) -or
        $healthySha.Equals($currentSha, [StringComparison]::OrdinalIgnoreCase))
    {
        return ''
    }

    "https://github.com/dotnet/msbuild/compare/$($healthySha.ToLowerInvariant())...$($currentSha.ToLowerInvariant())"
}

function Add-ScenarioIdentityProperties
{
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)]$Candidate,
        [Parameter(Mandatory)]$Identity
    )

    $properties = [ordered]@{
        ScenarioId = $Identity.ScenarioId
        ScenarioKey = $Identity.ScenarioKey
    }
    foreach ($property in $Candidate.PSObject.Properties)
    {
        if ($property.Name -eq 'ScenarioId' -or $property.Name -eq 'ScenarioKey')
        {
            continue
        }

        $properties[$property.Name] = $property.Value
    }

    [pscustomobject]$properties
}

function New-RegressionDetectionReport
{
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Candidates,
        [Parameter(Mandatory)][DateTimeOffset]$GeneratedAtUtc,
        $Detector = $null,
        $Summary = $null,
        [AllowEmptyCollection()][object[]]$ExcludedRuns = @(),
        [int]$SchemaVersion = 1
    )

    $scenarioById = @{}
    $enrichedCandidates = @(
        foreach ($candidate in $Candidates)
        {
            $identity = Get-ScenarioIdentity `
                -Os ([string]$candidate.Os) `
                -ScenarioPair ([string]$candidate.ScenarioPair)
            if (-not $scenarioById.ContainsKey($identity.ScenarioId))
            {
                $scenarioById[$identity.ScenarioId] = [pscustomobject][ordered]@{
                    scenarioId = $identity.ScenarioId
                    scenarioKey = $identity.ScenarioKey
                    os = $identity.Os
                    scenarioPair = $identity.ScenarioPair
                }
            }

            Add-ScenarioIdentityProperties -Candidate $candidate -Identity $identity
        })

    $scenarios = @($scenarioById.Values | Sort-Object scenarioId)
    $effectiveDetector = if ($null -ne $Detector)
    {
        $Detector
    }
    else
    {
        [ordered]@{
            name = 'PerfStar MT Build Time Regression Detector'
            backend = 'Gold'
            runKind = 'Gold'
            sourceBranch = 'refs/heads/main'
            msbuildBranch = 'refs/heads/main'
            lookbackDays = 21
            freshnessDays = 2
            minimumBaselineRuns = 4
            minimumMtRegressionPercent = 5.0
            minimumMtRegressionMs = 250.0
            requiresCurrentMtAboveBaselineP90 = $true
            requiresMtVsNonMtDifferentialRegression = $true
            completionMode = 'PerfStarRunCompletions'
        }
    }

    $effectiveSummary = if ($null -ne $Summary)
    {
        $Summary
    }
    else
    {
        [ordered]@{
            eligibleRunCount = 0
            excludedRunCount = @($ExcludedRuns).Count
            candidateCount = $enrichedCandidates.Count
        }
    }

    [ordered]@{
        schemaVersion = $SchemaVersion
        generatedAtUtc = $GeneratedAtUtc.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
        scenarios = $scenarios
        detector = $effectiveDetector
        summary = $effectiveSummary
        excludedRuns = @($ExcludedRuns)
        candidateCount = $enrichedCandidates.Count
        candidates = $enrichedCandidates
    }
}

function New-RegressionEvidenceBundle
{
    <#
    .SYNOPSIS
    Transforms a sanitized PerfStar API response into the detection, actual-run, and diagnostic report models.
    #>
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)]$ApiResponse
    )

    $generatedAtUtc = [DateTimeOffset]::Parse(
        [string]$ApiResponse.generatedAtUtc,
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal)

    $detectionCandidates = [System.Collections.Generic.List[object]]::new()
    $evidenceCandidates = [System.Collections.Generic.List[object]]::new()
    $diagnosticCandidates = [System.Collections.Generic.List[object]]::new()

    foreach ($candidate in @($ApiResponse.candidates))
    {
        $identity = Get-ScenarioIdentity -Os ([string]$candidate.os) -ScenarioPair ([string]$candidate.scenarioPair)
        $compareUrl = Get-MsBuildCompareUrl -HealthyRun $candidate.healthyRun -CurrentRun $candidate.currentRun

        $detectionCandidates.Add([pscustomobject][ordered]@{
            Severity = $candidate.severity
            Backend = $candidate.backend
            Os = $candidate.os
            ScenarioPair = $candidate.scenarioPair
            MtScenario = $candidate.mtScenario
            NonMtScenario = $candidate.nonMtScenario
            CurrentBuildId = $candidate.currentBuildId
            CurrentBuildNumber = $candidate.currentBuildNumber
            CurrentTimestamp = $candidate.currentTimestamp
            CurrentMtMedianMs = $candidate.currentMtMedianMs
            CurrentNonMtMedianMs = $candidate.currentNonMtMedianMs
            CurrentMtSamples = $candidate.currentMtSamples
            CurrentNonMtSamples = $candidate.currentNonMtSamples
            CurrentMtVsNonMtDeltaMs = $candidate.currentMtVsNonMtDeltaMs
            BaselineRunCount = $candidate.baselineRunCount
            BaselineMtMedianMs = $candidate.baselineMtMedianMs
            BaselineMtP90Ms = $candidate.baselineMtP90Ms
            BaselineNonMtMedianMs = $candidate.baselineNonMtMedianMs
            BaselineDeltaMedianMs = $candidate.baselineDeltaMedianMs
            BaselineDeltaP90Ms = $candidate.baselineDeltaP90Ms
            MtRegressionMs = $candidate.mtRegressionMs
            MtRegressionPercent = $candidate.mtRegressionPercent
            NonMtRegressionMs = $candidate.nonMtRegressionMs
            DifferentialRegressionMs = $candidate.differentialRegressionMs
            HealthyBuildId = $candidate.healthyBuildId
            HealthyBuildNumber = $candidate.healthyBuildNumber
            HealthyTimestamp = $candidate.healthyTimestamp
            HealthyMtMedianMs = $candidate.healthyMtMedianMs
            HealthyNonMtMedianMs = $candidate.healthyNonMtMedianMs
            HealthyMtVsNonMtDeltaMs = $candidate.healthyMtVsNonMtDeltaMs
            BaselineFirstTimestamp = $candidate.baselineFirstTimestamp
            BaselineLastTimestamp = $candidate.baselineLastTimestamp
            BuildUrl = $candidate.buildUrl
            CompareUrl = $compareUrl
        })

        $evidenceCandidates.Add([pscustomobject][ordered]@{
            ScenarioId = $identity.ScenarioId
            ScenarioKey = $identity.ScenarioKey
            Backend = $candidate.backend
            Os = $candidate.os
            ScenarioPair = $candidate.scenarioPair
            MtScenario = $candidate.mtScenario
            NonMtScenario = $candidate.nonMtScenario
            evidenceSource = $candidate.actualRunEvidence.source
            currentRun = $candidate.currentRun
            healthyRun = $candidate.healthyRun
            compareUrl = $compareUrl
            currentMtEvidence = $candidate.actualRunEvidence.currentMt
            currentNonMtEvidence = $candidate.actualRunEvidence.currentNonMt
            healthyMtEvidence = $candidate.actualRunEvidence.healthyMt
            healthyNonMtEvidence = $candidate.actualRunEvidence.healthyNonMt
        })

        $diagnosticCandidates.Add([pscustomobject][ordered]@{
            ScenarioId = $identity.ScenarioId
            ScenarioKey = $identity.ScenarioKey
            Backend = $candidate.backend
            Os = $candidate.os
            ScenarioPair = $candidate.scenarioPair
            MtScenario = $candidate.mtScenario
            NonMtScenario = $candidate.nonMtScenario
            available = $candidate.diagnosticEvidence.available
            reason = $candidate.diagnosticEvidence.reason
            relationship = $candidate.diagnosticEvidence.relationship
            currentRun = $candidate.diagnosticEvidence.currentRun
            healthyRun = $candidate.diagnosticEvidence.healthyRun
            topTaskDeltas = @($candidate.diagnosticEvidence.topTaskDeltas)
            migratedTaskControls = @($candidate.diagnosticEvidence.migratedTaskControls)
            topTargetDeltas = @($candidate.diagnosticEvidence.topTargetDeltas)
            evaluationPassDeltas = @($candidate.diagnosticEvidence.evaluationPassDeltas)
        })
    }

    $detectionReport = New-RegressionDetectionReport `
        -Candidates $detectionCandidates.ToArray() `
        -GeneratedAtUtc $generatedAtUtc `
        -Detector $ApiResponse.detector `
        -Summary $ApiResponse.summary `
        -ExcludedRuns @($ApiResponse.excludedRuns) `
        -SchemaVersion ([int]$ApiResponse.schemaVersion)

    $evidenceReport = [ordered]@{
        schemaVersion = [int]$ApiResponse.schemaVersion
        generatedAtUtc = $detectionReport.generatedAtUtc
        candidateCount = $evidenceCandidates.Count
        candidates = @($evidenceCandidates.ToArray())
    }

    $diagnosticReport = [ordered]@{
        schemaVersion = [int]$ApiResponse.schemaVersion
        generatedAtUtc = $detectionReport.generatedAtUtc
        lookbackDays = [int]$ApiResponse.detector.lookbackDays
        candidateCount = $diagnosticCandidates.Count
        candidates = @($diagnosticCandidates.ToArray())
    }

    [pscustomobject][ordered]@{
        DetectionReport = $detectionReport
        EvidenceReport = $evidenceReport
        DiagnosticReport = $diagnosticReport
    }
}

Export-ModuleMember -Function @(
    'Get-ScenarioIdentity',
    'Get-MsBuildCompareUrl',
    'New-RegressionDetectionReport',
    'New-RegressionEvidenceBundle'
)
