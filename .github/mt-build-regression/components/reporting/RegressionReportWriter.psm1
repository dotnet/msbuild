# Copyright (c) Microsoft. All rights reserved.

function Format-MarkdownCell
{
    [OutputType([string])]
    param($Value)

    if ($null -eq $Value)
    {
        return ''
    }

    (([string]$Value) -replace '[\r\n]+', ' ').Replace('|', '\|')
}

function Get-MetricValue
{
    param(
        $Evidence,
        [Parameter(Mandatory)][string]$MetricName
    )

    if ($null -eq $Evidence -or -not $Evidence.available)
    {
        return ''
    }

    $metrics = $Evidence.metrics
    if ($null -eq $metrics)
    {
        return ''
    }

    if ($metrics -is [System.Collections.IDictionary])
    {
        if ($metrics.Contains($MetricName))
        {
            return $metrics[$MetricName]
        }

        return ''
    }

    $property = $metrics.PSObject.Properties[$MetricName]
    if ($null -ne $property)
    {
        return $property.Value
    }

    ''
}

function Write-RegressionDetectionReport
{
    param(
        [Parameter(Mandatory)]$Report,
        [Parameter(Mandatory)][string]$OutputDirectory
    )

    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    $jsonPath = Join-Path $OutputDirectory 'mt-regressions.json'
    $markdownPath = Join-Path $OutputDirectory 'mt-regression-context.md'
    $Report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $jsonPath -Encoding utf8NoBOM

    $candidates = @($Report.candidates)
    $detector = $Report.detector
    $generatedAtUtc = [DateTimeOffset]::Parse([string]$Report.generatedAtUtc)
    $markdown = [System.Text.StringBuilder]::new()
    [void]$markdown.AppendLine('# PerfStar GOLD possible MT build-time regressions')
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine("Generated: $($generatedAtUtc.ToString('u'))")
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine("These are statistical candidates from PerfStar GOLD production runs, not confirmed product regressions. The detector compares the latest clean MT/non-MT pair with paired GOLD runs from the preceding $($detector.lookbackDays) days across all active Windows and Linux scenarios (core .NET, ``maui-sample-content``, ``xunit``, and Windows .NET Framework ``*-msbuild``). A candidate must:")
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine("- regress by at least $($detector.minimumMtRegressionPercent)% and $($detector.minimumMtRegressionMs) ms against the historical MT median;")
    [void]$markdown.AppendLine('- exceed the historical MT p90;')
    [void]$markdown.AppendLine("- have at least $($detector.minimumBaselineRuns) paired baseline runs;")
    [void]$markdown.AppendLine("- show at least $($detector.minimumMtRegressionMs) ms of deterioration in the MT-minus-non-MT differential; and")
    [void]$markdown.AppendLine("- use a current paired run no older than $($detector.freshnessDays) days.")
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine("Candidate count: **$($candidates.Count)**")

    # Exclusions explain which production runs were removed before detection. The report is an
    # ordered dictionary when written by this job and a plain object when round-tripped through JSON.
    $excluded = @()
    if ($Report -is [System.Collections.IDictionary])
    {
        if ($Report.Contains('excludedRuns'))
        {
            $excluded = @($Report['excludedRuns'])
        }
    }
    elseif ($null -ne $Report.PSObject.Properties['excludedRuns'])
    {
        $excluded = @($Report.PSObject.Properties['excludedRuns'].Value)
    }

    if ($excluded.Count -gt 0)
    {
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('## Excluded runs')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('Only GOLD runs that reached state `completed` with result `succeeded` or `failed` enter the detector. Unfinished, canceled, or unknown runs are excluded before per-run aggregation, latest-run selection, baseline statistics, and healthy-run selection. An `input` exclusion applies to all scenarios and operating systems in that run.')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('| OS | Scenario pair | Run | Build | State | Result |')
        [void]$markdown.AppendLine('| --- | --- | --- | --- | --- | --- |')
        foreach ($entry in $excluded)
        {
            [void]$markdown.AppendLine(
                "| $(Format-MarkdownCell $entry.os) | ``$(Format-MarkdownCell $entry.scenarioPair)`` | $(Format-MarkdownCell $entry.run) | " +
                "$(Format-MarkdownCell $entry.perfStarBuildNumber) | $(Format-MarkdownCell $entry.perfStarBuildState) | $(Format-MarkdownCell $entry.perfStarBuildResult) |")
        }
    }

    if ($candidates.Count -gt 0)
    {
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('| Severity | OS | Scenario pair | Scenario key | Current MT | Baseline MT | MT regression | Differential regression | Build |')
        [void]$markdown.AppendLine('| --- | --- | --- | --- | ---: | ---: | ---: | ---: | --- |')

        foreach ($candidate in $candidates)
        {
            $buildLink = "[$(Format-MarkdownCell $candidate.CurrentBuildNumber)]($($candidate.BuildUrl))"
            [void]$markdown.AppendLine(
                "| $(Format-MarkdownCell $candidate.Severity) | $(Format-MarkdownCell $candidate.Os) | ``$(Format-MarkdownCell $candidate.ScenarioPair)`` | ``$(Format-MarkdownCell $candidate.ScenarioKey)`` | " +
                "$(Format-MarkdownCell $candidate.CurrentMtMedianMs) ms | $(Format-MarkdownCell $candidate.BaselineMtMedianMs) ms | " +
                "+$(Format-MarkdownCell $candidate.MtRegressionMs) ms ($(Format-MarkdownCell $candidate.MtRegressionPercent)%) | " +
                "+$(Format-MarkdownCell $candidate.DifferentialRegressionMs) ms | $buildLink |")
        }

        foreach ($candidate in $candidates)
        {
            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine("## $(Format-MarkdownCell $candidate.Os): ``$(Format-MarkdownCell $candidate.ScenarioPair)``")
            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine("- Scenario ID: ``$(Format-MarkdownCell $candidate.ScenarioId)``")
            [void]$markdown.AppendLine("- Scenario key: ``$(Format-MarkdownCell $candidate.ScenarioKey)``")
            [void]$markdown.AppendLine("- MT scenario: ``$(Format-MarkdownCell $candidate.MtScenario)``")
            [void]$markdown.AppendLine("- Non-MT scenario: ``$(Format-MarkdownCell $candidate.NonMtScenario)``")
            [void]$markdown.AppendLine("- Current MT/non-MT medians: $($candidate.CurrentMtMedianMs) ms / $($candidate.CurrentNonMtMedianMs) ms")
            [void]$markdown.AppendLine("- Historical MT median/p90: $($candidate.BaselineMtMedianMs) ms / $($candidate.BaselineMtP90Ms) ms")
            [void]$markdown.AppendLine("- Historical non-MT median: $($candidate.BaselineNonMtMedianMs) ms")
            [void]$markdown.AppendLine("- Current/historical MT-minus-non-MT delta: $($candidate.CurrentMtVsNonMtDeltaMs) ms / $($candidate.BaselineDeltaMedianMs) ms")
            [void]$markdown.AppendLine("- Current non-MT change from baseline: $($candidate.NonMtRegressionMs) ms")
            [void]$markdown.AppendLine("- Paired baseline runs: $($candidate.BaselineRunCount)")
            [void]$markdown.AppendLine("- Build: [$($candidate.CurrentBuildNumber)]($($candidate.BuildUrl))")
        }
    }

    $markdown.ToString() | Set-Content -LiteralPath $markdownPath -Encoding utf8NoBOM
}

function Get-CompareUrl
{
    [OutputType([string])]
    param($HealthyRun, $CurrentRun)

    if ($null -eq $HealthyRun -or
        [string]::IsNullOrWhiteSpace($HealthyRun.componentSourceVersion) -or
        [string]::IsNullOrWhiteSpace($CurrentRun.componentSourceVersion))
    {
        return ''
    }

    "https://github.com/dotnet/msbuild/compare/$($HealthyRun.componentSourceVersion)...$($CurrentRun.componentSourceVersion)"
}

function Add-MetricTable
{
    param(
        [Parameter(Mandatory)][System.Text.StringBuilder]$Builder,
        $CurrentMt,
        $CurrentNonMt,
        $HealthyMt,
        $HealthyNonMt
    )

    $metricNames = @(
        'build-time',
        'evaluation-metrics-available',
        'evaluation-metrics-count',
        'evaluation-time-metrics',
        'evaluation-time-minimum-metrics',
        'evaluation-time-maximum-metrics',
        'evaluation-time-pass0-metrics',
        'evaluation-time-pass1-metrics',
        'evaluation-time-pass2-metrics',
        'evaluation-time-pass3-metrics',
        'evaluation-time-pass3dot1-metrics',
        'evaluation-time-pass4-metrics',
        'evaluation-time-pass5-metrics',
        'outside-build-submission-evaluation-metrics-count',
        'outside-build-submission-evaluation-time-metrics',
        'outside-build-submission-evaluation-time-pass0-metrics',
        'outside-build-submission-evaluation-time-pass1-metrics',
        'outside-build-submission-evaluation-time-pass2-metrics',
        'outside-build-submission-evaluation-time-pass3-metrics',
        'outside-build-submission-evaluation-time-pass3dot1-metrics',
        'outside-build-submission-evaluation-time-pass4-metrics',
        'outside-build-submission-evaluation-time-pass5-metrics',
        'exit-code',
        'msbuild-version',
        'dotnet-version',
        'info/msbuild-runtime-type'
    )

    [void]$Builder.AppendLine('| Metric | Current MT | Current non-MT | Healthy MT | Healthy non-MT |')
    [void]$Builder.AppendLine('| --- | ---: | ---: | ---: | ---: |')
    $hasEvalTimeMetrics = $false
    $emittedRowCount = 0
    foreach ($metricName in $metricNames)
    {
        $currentMtValue = Get-MetricValue -Evidence $CurrentMt -MetricName $metricName
        $currentNonMtValue = Get-MetricValue -Evidence $CurrentNonMt -MetricName $metricName
        $healthyMtValue = Get-MetricValue -Evidence $HealthyMt -MetricName $metricName
        $healthyNonMtValue = Get-MetricValue -Evidence $HealthyNonMt -MetricName $metricName

        # Check .Count explicitly so a single numeric 0 value (e.g. exit-code or evaluation-metrics-available) is preserved.
        $nonEmptyCount = @(
            $currentMtValue,
            $currentNonMtValue,
            $healthyMtValue,
            $healthyNonMtValue |
                Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) }).Count
        if ($nonEmptyCount -gt 0)
        {
            $emittedRowCount++
            if ($metricName -eq 'evaluation-time-metrics')
            {
                $hasEvalTimeMetrics = $true
            }

            [void]$Builder.AppendLine(
                "| ``$metricName`` | $(Format-MarkdownCell $currentMtValue) | $(Format-MarkdownCell $currentNonMtValue) | " +
                "$(Format-MarkdownCell $healthyMtValue) | $(Format-MarkdownCell $healthyNonMtValue) |")
        }
    }

    if ($emittedRowCount -gt 0 -and -not $hasEvalTimeMetrics)
    {
        [void]$Builder.AppendLine()
        [void]$Builder.AppendLine('_Note: No EventSource evaluation-time metrics were emitted for these runs (expected for .NET Framework `*-msbuild` scenarios, which emit `build-time` only)._')
    }
}

function Write-ActualRunEvidenceReport
{
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Candidates,
        [Parameter(Mandatory)][string]$OutputDirectory
    )

    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    $report = [ordered]@{
        generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        candidateCount = $Candidates.Count
        candidates = $Candidates
    }
    $jsonPath = Join-Path $OutputDirectory 'mt-regression-evidence.json'
    $markdownPath = Join-Path $OutputDirectory 'mt-regression-evidence.md'
    $report | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $jsonPath -Encoding utf8NoBOM

    $markdown = [System.Text.StringBuilder]::new()
    [void]$markdown.AppendLine('# PerfStar GOLD actual-run evidence')
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine('Raw Azure DevOps artifacts were downloaded into an ephemeral directory, transformed, sanitized, bounded, and deleted. Only this derived report is uploaded to GitHub.')

    foreach ($candidate in $Candidates)
    {
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine("## $(Format-MarkdownCell $candidate.Os): ``$(Format-MarkdownCell $candidate.ScenarioPair)``")
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine("- Scenario key: ``$(Format-MarkdownCell $candidate.ScenarioKey)``")
        [void]$markdown.AppendLine("- Current PerfStar run: [$($candidate.currentRun.perfStarBuildNumber)]($($candidate.currentRun.perfStarBuildUrl))")
        [void]$markdown.AppendLine("- Current MSBuild build: [$($candidate.currentRun.componentBuildNumber)]($($candidate.currentRun.componentBuildUrl))")
        [void]$markdown.AppendLine("- Current MSBuild source: ``$($candidate.currentRun.componentSourceVersion)``")
        if (-not [string]::IsNullOrWhiteSpace([string]$candidate.currentRun.componentIdentityMessage))
        {
            [void]$markdown.AppendLine("- Current MSBuild identity unavailable: $($candidate.currentRun.componentIdentityMessage)")
        }

        if ($null -ne $candidate.healthyRun)
        {
            [void]$markdown.AppendLine("- Last healthy PerfStar run: [$($candidate.healthyRun.perfStarBuildNumber)]($($candidate.healthyRun.perfStarBuildUrl))")
            [void]$markdown.AppendLine("- Last healthy MSBuild build: [$($candidate.healthyRun.componentBuildNumber)]($($candidate.healthyRun.componentBuildUrl))")
            [void]$markdown.AppendLine("- Last healthy MSBuild source: ``$($candidate.healthyRun.componentSourceVersion)``")
            if (-not [string]::IsNullOrWhiteSpace([string]$candidate.healthyRun.componentIdentityMessage))
            {
                [void]$markdown.AppendLine("- Last healthy MSBuild identity unavailable: $($candidate.healthyRun.componentIdentityMessage)")
            }
            $compareUrl = Get-CompareUrl -HealthyRun $candidate.healthyRun -CurrentRun $candidate.currentRun
            if (-not [string]::IsNullOrWhiteSpace($compareUrl))
            {
                [void]$markdown.AppendLine("- Source comparison: [healthy...current]($compareUrl)")
            }
        }

        [void]$markdown.AppendLine()
        Add-MetricTable `
            -Builder $markdown `
            -CurrentMt $candidate.currentMtEvidence `
            -CurrentNonMt $candidate.currentNonMtEvidence `
            -HealthyMt $candidate.healthyMtEvidence `
            -HealthyNonMt $candidate.healthyNonMtEvidence

        $unavailableEntries = @(
            foreach ($entry in @(
                @{ Name = 'Current MT evidence'; Evidence = $candidate.currentMtEvidence },
                @{ Name = 'Current non-MT evidence'; Evidence = $candidate.currentNonMtEvidence },
                @{ Name = 'Healthy MT evidence'; Evidence = $candidate.healthyMtEvidence },
                @{ Name = 'Healthy non-MT evidence'; Evidence = $candidate.healthyNonMtEvidence }))
            {
                if ($null -ne $entry.Evidence -and -not $entry.Evidence.available)
                {
                    "- $($entry.Name) unavailable: $($entry.Evidence.message)"
                }
            })
        if ($unavailableEntries.Count -gt 0)
        {
            [void]$markdown.AppendLine()
            foreach ($line in $unavailableEntries)
            {
                [void]$markdown.AppendLine($line)
            }
        }
    }

    $markdown.ToString() | Set-Content -LiteralPath $markdownPath -Encoding utf8NoBOM
}

function Add-DeltaTable
{
    param(
        [Parameter(Mandatory)][System.Text.StringBuilder]$Builder,
        [Parameter(Mandatory)][string]$Heading,
        [AllowNull()][AllowEmptyCollection()][object[]]$Rows = @(),
        [bool]$IncludeMigrationState
    )

    if (@($Rows).Count -eq 0)
    {
        return
    }

    [void]$Builder.AppendLine()
    [void]$Builder.AppendLine("### $Heading")
    [void]$Builder.AppendLine()
    if ($IncludeMigrationState)
    {
        [void]$Builder.AppendLine('| Item | non-MT ms | MT ms | Delta | Migration state |')
        [void]$Builder.AppendLine('| --- | ---: | ---: | ---: | --- |')
    }
    else
    {
        [void]$Builder.AppendLine('| Item | non-MT ms | MT ms | Delta |')
        [void]$Builder.AppendLine('| --- | ---: | ---: | ---: |')
    }

    foreach ($row in @($Rows))
    {
        $itemName = Format-MarkdownCell $row.item_name
        $nonMt = [Math]::Round([double]$row.non_mt_ms, 1)
        $mt = [Math]::Round([double]$row.mt_ms, 1)
        $delta = [Math]::Round([double]$row.delta_ms, 1)
        if ($IncludeMigrationState)
        {
            [void]$Builder.AppendLine("| ``$itemName`` | $nonMt | $mt | $delta | $(Format-MarkdownCell $row.migration_state) |")
        }
        else
        {
            [void]$Builder.AppendLine("| ``$itemName`` | $nonMt | $mt | $delta |")
        }
    }
}

function Add-DiagnosticSection
{
    param(
        [Parameter(Mandatory)][System.Text.StringBuilder]$Builder,
        [Parameter(Mandatory)][string]$Heading,
        $Diagnostic
    )

    [void]$Builder.AppendLine()
    [void]$Builder.AppendLine("### $Heading")
    [void]$Builder.AppendLine()
    if ($null -eq $Diagnostic)
    {
        [void]$Builder.AppendLine('No exact-source diagnostic run with task-level Kusto data was found (expected for clean-only scenarios such as `maui-sample-content-*`, `xunit-*`, and Windows `.NET Framework` `*-msbuild`).')
        return
    }

    [void]$Builder.AppendLine("- Diagnostic run: [$($Diagnostic.diagnosticBuildNumber)]($($Diagnostic.diagnosticBuildUrl))")
    [void]$Builder.AppendLine("- Result: ``$($Diagnostic.diagnosticResult)`` (only completed, qualified MT/non-MT partitions are accepted)")
    [void]$Builder.AppendLine("- Relationship: ``$($Diagnostic.relationship)``")
    [void]$Builder.AppendLine("- MSBuild source: ``$($Diagnostic.componentSourceVersion)``")
    [void]$Builder.AppendLine()
    [void]$Builder.AppendLine('Task and target durations are aggregated across instances and may include nested/inclusive work. Positive deltas must be compared with migrated controls before attribution. Diagnostic `gold_project_evaluations()` currently reports `pass == "total"` per project; per-pass (`pass0`..`pass5`) breakdowns live on clean `evaluation-time-pass*-metrics`.')

    Add-DeltaTable -Builder $Builder -Heading 'Largest task deltas' -Rows $Diagnostic.topTaskDeltas -IncludeMigrationState $true
    Add-DeltaTable -Builder $Builder -Heading 'Migrated task controls (contention/noise floor)' -Rows $Diagnostic.migratedTaskControls -IncludeMigrationState $true
    Add-DeltaTable -Builder $Builder -Heading 'Largest target deltas' -Rows $Diagnostic.topTargetDeltas -IncludeMigrationState $false
    Add-DeltaTable -Builder $Builder -Heading 'Diagnostic evaluation deltas' -Rows $Diagnostic.evaluationPassDeltas -IncludeMigrationState $false
}

function Write-DiagnosticEvidenceReport
{
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Candidates,
        [Parameter(Mandatory)][int]$DiagnosticPipelineId,
        [Parameter(Mandatory)][int]$MaximumRunsToInspect,
        [Parameter(Mandatory)][string]$OutputDirectory,
        [int]$LookbackDays = 21
    )

    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    $report = [ordered]@{
        generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        diagnosticPipelineId = $DiagnosticPipelineId
        lookbackDays = $LookbackDays
        inspectedRunLimit = $MaximumRunsToInspect
        candidateCount = $Candidates.Count
        candidates = $Candidates
    }
    $jsonPath = Join-Path $OutputDirectory 'mt-regression-diagnostics.json'
    $markdownPath = Join-Path $OutputDirectory 'mt-regression-diagnostics.md'
    $report | ConvertTo-Json -Depth 14 | Set-Content -LiteralPath $jsonPath -Encoding utf8NoBOM

    $markdown = [System.Text.StringBuilder]::new()
    [void]$markdown.AppendLine('# PerfStar GOLD scheduled-binlog supporting evidence')
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine("Diagnostic pipeline: [definition $DiagnosticPipelineId](https://dev.azure.com/devdiv/DevDiv/_build?definitionId=$DiagnosticPipelineId)")
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine("GOLD paired binlog diagnostic runs within the $LookbackDays-day lookback window (up to $MaximumRunsToInspect recent diagnostic runs) are matched by exact selected MSBuild source SHA. A failed overall run is usable only when the affected scenario/OS has completed, qualified, deduplicated MT/non-MT partitions with matching toolchain and iteration counts. Clean-only scenarios (such as ``maui-sample-content-*``, ``xunit-*``, and Windows .NET Framework ``*-msbuild``) do not run scheduled binlog diagnostics and remain unavailable without error.")

    foreach ($candidate in $Candidates)
    {
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine("## $(Format-MarkdownCell $candidate.Os): ``$(Format-MarkdownCell $candidate.ScenarioPair)``")
        Add-DiagnosticSection -Builder $markdown -Heading 'Current-source diagnostic evidence' -Diagnostic $candidate.currentDiagnostic
        Add-DiagnosticSection -Builder $markdown -Heading 'Last-healthy-source diagnostic evidence' -Diagnostic $candidate.healthyDiagnostic
    }

    $markdown.ToString() | Set-Content -LiteralPath $markdownPath -Encoding utf8NoBOM
}

Export-ModuleMember -Function @(
    'Format-MarkdownCell',
    'Write-RegressionDetectionReport',
    'Write-ActualRunEvidenceReport',
    'Write-DiagnosticEvidenceReport'
)
