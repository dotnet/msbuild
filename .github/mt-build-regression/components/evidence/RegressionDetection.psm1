# Copyright (c) Microsoft. All rights reserved.

Set-StrictMode -Version Latest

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
        [Parameter(Mandatory)][DateTimeOffset]$GeneratedAtUtc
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
    [ordered]@{
        generatedAtUtc = $GeneratedAtUtc.ToString('o')
        scenarios = $scenarios
        # Keep this metadata synchronized with the executable Kusto query.
        detector = [ordered]@{
            lookbackDays = 21
            freshnessDays = 2
            minimumBaselineRuns = 4
            minimumMtRegressionPercent = 5.0
            minimumMtRegressionMs = 250.0
            requiresCurrentMtAboveBaselineP90 = $true
            requiresMtVsNonMtDifferentialRegression = $true
        }
        candidateCount = $enrichedCandidates.Count
        candidates = $enrichedCandidates
    }
}

Export-ModuleMember -Function @(
    'Get-ScenarioIdentity',
    'New-RegressionDetectionReport'
)
