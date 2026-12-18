# Copyright (c) Microsoft. All rights reserved.

Set-StrictMode -Version Latest

$script:Sha1Regex = [System.Text.RegularExpressions.Regex]::new(
    '^[0-9a-f]{40}\z',
    [System.Text.RegularExpressions.RegexOptions]::Compiled)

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

function Format-MarkdownLink
{
    [OutputType([string])]
    param(
        [AllowEmptyString()][string]$Label,
        [AllowEmptyString()][string]$Url
    )

    $safeLabel = Format-MarkdownCell $Label
    if ([string]::IsNullOrWhiteSpace($safeLabel))
    {
        $safeLabel = '(unavailable)'
    }

    if ([string]::IsNullOrWhiteSpace($Url))
    {
        return $safeLabel
    }

    "[$safeLabel]($Url)"
}

function Format-OptionalNumber
{
    [OutputType([string])]
    param(
        $Value,
        [int]$Decimals = 1,
        [switch]$Signed
    )

    if ($null -eq $Value)
    {
        return '—'
    }

    $rounded = [Math]::Round([double]$Value, $Decimals)
    $formatted = $rounded.ToString("0.$(('#' * $Decimals))", [System.Globalization.CultureInfo]::InvariantCulture)
    if ($Signed -and $rounded -gt 0)
    {
        return "+$formatted"
    }

    $formatted
}

function Format-ExecutionPair
{
    [OutputType([string])]
    param(
        $CurrentExecutions,
        $HealthyExecutions
    )

    if ($null -eq $CurrentExecutions -and $null -eq $HealthyExecutions)
    {
        return '—'
    }

    $cur = if ($null -eq $CurrentExecutions) { '—' } else { [string]$CurrentExecutions }
    $hlth = if ($null -eq $HealthyExecutions) { '—' } else { [string]$HealthyExecutions }
    "$cur / $hlth"
}

function Get-FieldValue
{
    param(
        $InputObject,
        [Parameter(Mandatory)][string]$Name
    )

    if ($null -eq $InputObject)
    {
        return $null
    }

    if ($InputObject -is [System.Collections.IDictionary])
    {
        if ($InputObject.Contains($Name))
        {
            return $InputObject[$Name]
        }

        return $null
    }

    $property = $InputObject.PSObject.Properties[$Name]
    if ($null -ne $property)
    {
        return $property.Value
    }

    $null
}

function Get-MapEntryValue
{
    param(
        $Map,
        [Parameter(Mandatory)][string]$Key
    )

    if ($null -eq $Map)
    {
        return ''
    }

    if ($Map -is [System.Collections.IDictionary])
    {
        if ($Map.Contains($Key))
        {
            return $Map[$Key]
        }

        return ''
    }

    $property = $Map.PSObject.Properties[$Key]
    if ($null -ne $property)
    {
        return $property.Value
    }

    ''
}

function Get-MetricValue
{
    param(
        $Evidence,
        [Parameter(Mandatory)][string]$MetricName
    )

    if ($null -eq $Evidence -or -not (Get-FieldValue -InputObject $Evidence -Name 'available'))
    {
        return ''
    }

    $value = Get-MapEntryValue -Map (Get-FieldValue -InputObject $Evidence -Name 'metrics') -Key $MetricName
    if (-not [string]::IsNullOrWhiteSpace([string]$value))
    {
        return $value
    }

    Get-MapEntryValue -Map (Get-FieldValue -InputObject $Evidence -Name 'versions') -Key $MetricName
}

function Get-MapKeys
{
    [OutputType([string[]])]
    param($Map)

    if ($null -eq $Map)
    {
        return @()
    }

    if ($Map -is [System.Collections.IDictionary])
    {
        return @($Map.Keys | ForEach-Object { [string]$_ })
    }

    return @($Map.PSObject.Properties | ForEach-Object { [string]$_.Name })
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
    $Report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $jsonPath -Encoding utf8NoBOM

    $candidates = @(Get-FieldValue -InputObject $Report -Name 'candidates')
    $detector = Get-FieldValue -InputObject $Report -Name 'detector'
    $summary = Get-FieldValue -InputObject $Report -Name 'summary'
    $generatedAtUtc = [DateTimeOffset]::Parse(
        [string](Get-FieldValue -InputObject $Report -Name 'generatedAtUtc'),
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal)

    $markdown = [System.Text.StringBuilder]::new()
    [void]$markdown.AppendLine('# PerfStar GOLD possible MT build-time regressions')
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine("Generated: $($generatedAtUtc.ToString('u', [System.Globalization.CultureInfo]::InvariantCulture))")
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine("These are statistical candidates from PerfStar GOLD production runs retrieved from the read-only PerfStar regressions API, not confirmed product regressions. The detector compares the latest clean MT/non-MT pair with paired GOLD runs from the preceding $(Get-FieldValue -InputObject $detector -Name 'lookbackDays') days across all active Windows and Linux scenarios (core .NET, ``maui-sample-content``, ``xunit``, and Windows .NET Framework ``*-msbuild``). A candidate must:")
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine("- regress by at least $(Get-FieldValue -InputObject $detector -Name 'minimumMtRegressionPercent')% and $(Get-FieldValue -InputObject $detector -Name 'minimumMtRegressionMs') ms against the historical MT median;")
    [void]$markdown.AppendLine('- exceed the historical MT p90;')
    [void]$markdown.AppendLine("- have at least $(Get-FieldValue -InputObject $detector -Name 'minimumBaselineRuns') paired baseline runs;")
    [void]$markdown.AppendLine("- show at least $(Get-FieldValue -InputObject $detector -Name 'minimumMtRegressionMs') ms of deterioration in the MT-minus-non-MT differential; and")
    [void]$markdown.AppendLine("- use a current paired run no older than $(Get-FieldValue -InputObject $detector -Name 'freshnessDays') days.")
    [void]$markdown.AppendLine()

    $completionMode = Get-FieldValue -InputObject $detector -Name 'completionMode'
    if ($null -ne $summary)
    {
        $eligibleRunCount = Get-FieldValue -InputObject $summary -Name 'eligibleRunCount'
        $excludedRunCount = Get-FieldValue -InputObject $summary -Name 'excludedRunCount'
        $completionSuffix = if (-not [string]::IsNullOrWhiteSpace([string]$completionMode))
        {
            ", completion mode: ``$(Format-MarkdownCell $completionMode)``"
        }
        else
        {
            ''
        }
        [void]$markdown.AppendLine("Candidate count: **$($candidates.Count)** (eligible runs: **$eligibleRunCount**, excluded runs: **$excludedRunCount**$completionSuffix)")
    }
    else
    {
        [void]$markdown.AppendLine("Candidate count: **$($candidates.Count)**")
    }

    $excluded = @(Get-FieldValue -InputObject $Report -Name 'excludedRuns')
    if ($excluded.Count -gt 0)
    {
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('## Excluded runs')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('Only completed GOLD runs enter the detector. Unfinished, canceled, or otherwise ineligible runs are excluded before per-run aggregation, latest-run selection, baseline statistics, and healthy-run selection.')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('| Backend | Build ID | Build number | Reason |')
        [void]$markdown.AppendLine('| --- | --- | --- | --- |')
        foreach ($entry in $excluded)
        {
            [void]$markdown.AppendLine(
                "| $(Format-MarkdownCell (Get-FieldValue -InputObject $entry -Name 'backend')) | " +
                "$(Format-MarkdownCell (Get-FieldValue -InputObject $entry -Name 'buildId')) | " +
                "$(Format-MarkdownCell (Get-FieldValue -InputObject $entry -Name 'buildNumber')) | " +
                "$(Format-MarkdownCell (Get-FieldValue -InputObject $entry -Name 'reason')) |")
        }
    }

    if ($candidates.Count -gt 0)
    {
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('| Severity | OS | Scenario pair | Scenario key | Current MT | Baseline MT | MT regression | Differential regression | Build |')
        [void]$markdown.AppendLine('| --- | --- | --- | --- | ---: | ---: | ---: | ---: | --- |')

        foreach ($candidate in $candidates)
        {
            $buildLink = Format-MarkdownLink -Label ([string]$candidate.CurrentBuildNumber) -Url ([string]$candidate.BuildUrl)
            [void]$markdown.AppendLine(
                "| $(Format-MarkdownCell $candidate.Severity) | $(Format-MarkdownCell $candidate.Os) | ``$(Format-MarkdownCell $candidate.ScenarioPair)`` | ``$(Format-MarkdownCell $candidate.ScenarioKey)`` | " +
                "$(Format-MarkdownCell $candidate.CurrentMtMedianMs) ms | $(Format-MarkdownCell $candidate.BaselineMtMedianMs) ms | " +
                "+$(Format-MarkdownCell $candidate.MtRegressionMs) ms ($(Format-MarkdownCell $candidate.MtRegressionPercent)%) | " +
                "+$(Format-MarkdownCell $candidate.DifferentialRegressionMs) ms | $buildLink |")
        }

        foreach ($candidate in $candidates)
        {
            $buildLink = Format-MarkdownLink -Label ([string]$candidate.CurrentBuildNumber) -Url ([string]$candidate.BuildUrl)
            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine("## $(Format-MarkdownCell $candidate.Os): ``$(Format-MarkdownCell $candidate.ScenarioPair)``")
            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine("- Scenario ID: ``$(Format-MarkdownCell $candidate.ScenarioId)``")
            [void]$markdown.AppendLine("- Scenario key: ``$(Format-MarkdownCell $candidate.ScenarioKey)``")
            [void]$markdown.AppendLine("- MT scenario: ``$(Format-MarkdownCell $candidate.MtScenario)``")
            [void]$markdown.AppendLine("- Non-MT scenario: ``$(Format-MarkdownCell $candidate.NonMtScenario)``")
            [void]$markdown.AppendLine("- Current MT/non-MT medians: $($candidate.CurrentMtMedianMs) ms / $($candidate.CurrentNonMtMedianMs) ms ($($candidate.CurrentMtSamples) / $($candidate.CurrentNonMtSamples) sample(s))")
            [void]$markdown.AppendLine("- Historical MT median/p90: $($candidate.BaselineMtMedianMs) ms / $($candidate.BaselineMtP90Ms) ms")
            [void]$markdown.AppendLine("- Historical non-MT median: $($candidate.BaselineNonMtMedianMs) ms")
            [void]$markdown.AppendLine("- Current/historical MT-minus-non-MT delta: $($candidate.CurrentMtVsNonMtDeltaMs) ms / $($candidate.BaselineDeltaMedianMs) ms (baseline p90: $($candidate.BaselineDeltaP90Ms) ms)")
            [void]$markdown.AppendLine("- Current non-MT change from baseline: $($candidate.NonMtRegressionMs) ms")
            [void]$markdown.AppendLine("- Paired baseline runs: $($candidate.BaselineRunCount) ($(Format-MarkdownCell $candidate.BaselineFirstTimestamp) .. $(Format-MarkdownCell $candidate.BaselineLastTimestamp))")
            [void]$markdown.AppendLine("- Build: $buildLink")
            $compareUrl = [string](Get-FieldValue -InputObject $candidate -Name 'CompareUrl')
            if (-not [string]::IsNullOrWhiteSpace($compareUrl))
            {
                [void]$markdown.AppendLine("- MSBuild compare: $compareUrl")
            }
        }
    }

    $markdown.ToString() | Set-Content -LiteralPath $markdownPath -Encoding utf8NoBOM
}

function Get-CompareUrl
{
    [OutputType([string])]
    param($HealthyRun, $CurrentRun)

    if ($null -eq $HealthyRun -or $null -eq $CurrentRun)
    {
        return ''
    }

    $healthySha = [string](Get-FieldValue -InputObject $HealthyRun -Name 'componentSourceVersion')
    $currentSha = [string](Get-FieldValue -InputObject $CurrentRun -Name 'componentSourceVersion')
    if (-not $script:Sha1Regex.IsMatch($healthySha) -or
        -not $script:Sha1Regex.IsMatch($currentSha) -or
        $healthySha.Equals($currentSha, [StringComparison]::OrdinalIgnoreCase))
    {
        return ''
    }

    "https://github.com/dotnet/msbuild/compare/$($healthySha.ToLowerInvariant())...$($currentSha.ToLowerInvariant())"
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

    $orderedNames = [System.Collections.Generic.List[string]]::new()
    $seenNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($preferred in @(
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
        'recollected-attempts',
        'msbuild-version',
        'msbuild-display-version',
        'dotnet-version',
        'crank-netSdkVersion',
        'info/msbuild-runtime-type'))
    {
        if ($seenNames.Add($preferred))
        {
            $orderedNames.Add($preferred)
        }
    }

    foreach ($arm in @($CurrentMt, $CurrentNonMt, $HealthyMt, $HealthyNonMt))
    {
        if ($null -eq $arm -or -not (Get-FieldValue -InputObject $arm -Name 'available'))
        {
            continue
        }

        foreach ($key in @(Get-MapKeys -Map (Get-FieldValue -InputObject $arm -Name 'metrics')) + @(Get-MapKeys -Map (Get-FieldValue -InputObject $arm -Name 'versions')))
        {
            if ($seenNames.Add($key))
            {
                $orderedNames.Add($key)
            }
        }
    }

    $rows = [System.Collections.Generic.List[string]]::new()
    $hasEvalTimeMetrics = $false
    foreach ($metricName in $orderedNames)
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
            if ($metricName -eq 'evaluation-time-metrics')
            {
                $hasEvalTimeMetrics = $true
            }

            $rows.Add(
                "| ``$(Format-MarkdownCell $metricName)`` | $(Format-MarkdownCell $currentMtValue) | $(Format-MarkdownCell $currentNonMtValue) | " +
                "$(Format-MarkdownCell $healthyMtValue) | $(Format-MarkdownCell $healthyNonMtValue) |")
        }
    }

    if ($rows.Count -eq 0)
    {
        [void]$Builder.AppendLine('_No allowlisted actual-run metrics were returned for these runs._')
        return
    }

    [void]$Builder.AppendLine('| Metric | Current MT | Current non-MT | Healthy MT | Healthy non-MT |')
    [void]$Builder.AppendLine('| --- | ---: | ---: | ---: | ---: |')
    foreach ($row in $rows)
    {
        [void]$Builder.AppendLine($row)
    }

    if (-not $hasEvalTimeMetrics)
    {
        [void]$Builder.AppendLine()
        [void]$Builder.AppendLine('_Note: No EventSource evaluation-time metrics were emitted for these runs (expected for .NET Framework `*-msbuild` scenarios, which emit `build-time` only)._')
    }
}

function Write-ActualRunEvidenceReport
{
    param(
        [Parameter(Mandatory)]$Report,
        [Parameter(Mandatory)][string]$OutputDirectory
    )

    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    $jsonPath = Join-Path $OutputDirectory 'mt-regression-evidence.json'
    $markdownPath = Join-Path $OutputDirectory 'mt-regression-evidence.md'
    $Report | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $jsonPath -Encoding utf8NoBOM

    $candidates = @(Get-FieldValue -InputObject $Report -Name 'candidates')
    $markdown = [System.Text.StringBuilder]::new()
    [void]$markdown.AppendLine('# PerfStar GOLD actual-run evidence')
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine('Evidence is sourced from Kusto via the read-only PerfStar regressions API, validated against an explicit schema and metric/version allowlist, and written as bounded derived files.')

    if ($candidates.Count -eq 0)
    {
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('No regression candidates were detected in this scan.')
    }

    foreach ($candidate in $candidates)
    {
        $currentRun = Get-FieldValue -InputObject $candidate -Name 'currentRun'
        $healthyRun = Get-FieldValue -InputObject $candidate -Name 'healthyRun'
        $evidenceSource = Get-FieldValue -InputObject $candidate -Name 'evidenceSource'

        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine("## $(Format-MarkdownCell $candidate.Os): ``$(Format-MarkdownCell $candidate.ScenarioPair)``")
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine("- Scenario key: ``$(Format-MarkdownCell $candidate.ScenarioKey)``")
        if (-not [string]::IsNullOrWhiteSpace([string]$evidenceSource))
        {
            [void]$markdown.AppendLine("- Evidence source: ``$(Format-MarkdownCell $evidenceSource)``")
        }

        if ($null -ne $currentRun)
        {
            $currentPerfStarLink = Format-MarkdownLink -Label ([string]$currentRun.perfStarBuildNumber) -Url ([string]$currentRun.perfStarBuildUrl)
            $currentComponentLink = Format-MarkdownLink -Label ([string]$currentRun.componentBuildNumber) -Url ([string]$currentRun.componentBuildUrl)
            [void]$markdown.AppendLine("- Current PerfStar run: $currentPerfStarLink")
            [void]$markdown.AppendLine("- Current MSBuild build: $currentComponentLink")
            [void]$markdown.AppendLine("- Current MSBuild source: ``$(Format-MarkdownCell $currentRun.componentSourceVersion)``")
            if (-not [string]::IsNullOrWhiteSpace([string]$currentRun.componentIdentityStatus) -and $currentRun.componentIdentityStatus -cne 'resolved')
            {
                [void]$markdown.AppendLine("- Current MSBuild identity status: ``$(Format-MarkdownCell $currentRun.componentIdentityStatus)``")
            }
            if (-not [string]::IsNullOrWhiteSpace([string]$currentRun.componentIdentityMessage))
            {
                [void]$markdown.AppendLine("- Current MSBuild identity note: $(Format-MarkdownCell $currentRun.componentIdentityMessage)")
            }
        }

        if ($null -ne $healthyRun)
        {
            $healthyPerfStarLink = Format-MarkdownLink -Label ([string]$healthyRun.perfStarBuildNumber) -Url ([string]$healthyRun.perfStarBuildUrl)
            $healthyComponentLink = Format-MarkdownLink -Label ([string]$healthyRun.componentBuildNumber) -Url ([string]$healthyRun.componentBuildUrl)
            [void]$markdown.AppendLine("- Last healthy PerfStar run: $healthyPerfStarLink")
            [void]$markdown.AppendLine("- Last healthy MSBuild build: $healthyComponentLink")
            [void]$markdown.AppendLine("- Last healthy MSBuild source: ``$(Format-MarkdownCell $healthyRun.componentSourceVersion)``")
            if (-not [string]::IsNullOrWhiteSpace([string]$healthyRun.componentIdentityStatus) -and $healthyRun.componentIdentityStatus -cne 'resolved')
            {
                [void]$markdown.AppendLine("- Last healthy MSBuild identity status: ``$(Format-MarkdownCell $healthyRun.componentIdentityStatus)``")
            }
            if (-not [string]::IsNullOrWhiteSpace([string]$healthyRun.componentIdentityMessage))
            {
                [void]$markdown.AppendLine("- Last healthy MSBuild identity note: $(Format-MarkdownCell $healthyRun.componentIdentityMessage)")
            }

            $compareUrl = Get-CompareUrl -HealthyRun $healthyRun -CurrentRun $currentRun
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
                    $note = if ([string]::IsNullOrWhiteSpace([string]$entry.Evidence.message)) { 'unavailable' } else { Format-MarkdownCell $entry.Evidence.message }
                    "- $($entry.Name) unavailable: $note"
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

function Add-TaskDeltaTable
{
    param(
        [Parameter(Mandatory)][System.Text.StringBuilder]$Builder,
        [Parameter(Mandatory)][string]$Heading,
        [AllowNull()][AllowEmptyCollection()][object[]]$Rows = @()
    )

    if ($null -eq $Rows -or @($Rows).Count -eq 0)
    {
        return
    }

    [void]$Builder.AppendLine()
    [void]$Builder.AppendLine("### $Heading")
    [void]$Builder.AppendLine()
    [void]$Builder.AppendLine('| Task | Migration | Current MT (ms) | Healthy MT (ms) | MT delta (ms) | Non-MT delta (ms) | Diff delta (ms) | MT execs (cur / hlth) |')
    [void]$Builder.AppendLine('| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |')

    foreach ($row in @($Rows))
    {
        $taskName = Format-MarkdownCell (Get-FieldValue -InputObject $row -Name 'taskName')
        $migrationStatus = Format-MarkdownCell (Get-FieldValue -InputObject $row -Name 'migrationStatus')
        $curMt = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'currentMtDurationMs')
        $hlthMt = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'healthyMtDurationMs')
        $mtDelta = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'mtDeltaMs') -Signed
        $nonMtDelta = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'nonMtDeltaMs') -Signed
        $diffDelta = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'differentialDeltaMs') -Signed
        $execs = Format-ExecutionPair `
            -CurrentExecutions (Get-FieldValue -InputObject $row -Name 'currentMtExecutions') `
            -HealthyExecutions (Get-FieldValue -InputObject $row -Name 'healthyMtExecutions')
        [void]$Builder.AppendLine("| ``$taskName`` | ``$migrationStatus`` | $curMt | $hlthMt | $mtDelta | $nonMtDelta | $diffDelta | $execs |")
    }
}

function Add-TargetDeltaTable
{
    param(
        [Parameter(Mandatory)][System.Text.StringBuilder]$Builder,
        [Parameter(Mandatory)][string]$Heading,
        [AllowNull()][AllowEmptyCollection()][object[]]$Rows = @()
    )

    if ($null -eq $Rows -or @($Rows).Count -eq 0)
    {
        return
    }

    [void]$Builder.AppendLine()
    [void]$Builder.AppendLine("### $Heading")
    [void]$Builder.AppendLine()
    [void]$Builder.AppendLine('| Target | Current MT (ms) | Healthy MT (ms) | MT delta (ms) | Non-MT delta (ms) | Diff delta (ms) | MT execs (cur / hlth) |')
    [void]$Builder.AppendLine('| --- | ---: | ---: | ---: | ---: | ---: | ---: |')

    foreach ($row in @($Rows))
    {
        $targetName = Format-MarkdownCell (Get-FieldValue -InputObject $row -Name 'targetName')
        $curMt = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'currentMtDurationMs')
        $hlthMt = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'healthyMtDurationMs')
        $mtDelta = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'mtDeltaMs') -Signed
        $nonMtDelta = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'nonMtDeltaMs') -Signed
        $diffDelta = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'differentialDeltaMs') -Signed
        $execs = Format-ExecutionPair `
            -CurrentExecutions (Get-FieldValue -InputObject $row -Name 'currentMtExecutions') `
            -HealthyExecutions (Get-FieldValue -InputObject $row -Name 'healthyMtExecutions')
        [void]$Builder.AppendLine("| ``$targetName`` | $curMt | $hlthMt | $mtDelta | $nonMtDelta | $diffDelta | $execs |")
    }
}

function Add-EvaluationDeltaTable
{
    param(
        [Parameter(Mandatory)][System.Text.StringBuilder]$Builder,
        [Parameter(Mandatory)][string]$Heading,
        [AllowNull()][AllowEmptyCollection()][object[]]$Rows = @()
    )

    if ($null -eq $Rows -or @($Rows).Count -eq 0)
    {
        return
    }

    [void]$Builder.AppendLine()
    [void]$Builder.AppendLine("### $Heading")
    [void]$Builder.AppendLine()
    [void]$Builder.AppendLine('| Pass | Current MT (ms) | Healthy MT (ms) | MT delta (ms) | Current non-MT (ms) | Healthy non-MT (ms) | Non-MT delta (ms) | Diff delta (ms) |')
    [void]$Builder.AppendLine('| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |')

    foreach ($row in @($Rows))
    {
        $passName = Format-MarkdownCell (Get-FieldValue -InputObject $row -Name 'pass')
        $curMt = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'currentMtDurationMs')
        $hlthMt = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'healthyMtDurationMs')
        $mtDelta = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'mtDeltaMs') -Signed
        $curNonMt = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'currentNonMtDurationMs')
        $hlthNonMt = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'healthyNonMtDurationMs')
        $nonMtDelta = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'nonMtDeltaMs') -Signed
        $diffDelta = Format-OptionalNumber -Value (Get-FieldValue -InputObject $row -Name 'differentialDeltaMs') -Signed
        [void]$Builder.AppendLine("| ``$passName`` | $curMt | $hlthMt | $mtDelta | $curNonMt | $hlthNonMt | $nonMtDelta | $diffDelta |")
    }
}

function Add-DiagnosticRunSummary
{
    param(
        [Parameter(Mandatory)][System.Text.StringBuilder]$Builder,
        [Parameter(Mandatory)][string]$Label,
        $Run
    )

    if ($null -eq $Run)
    {
        [void]$Builder.AppendLine("- $Label diagnostic run: unavailable")
        return
    }

    $buildLink = Format-MarkdownLink `
        -Label ([string](Get-FieldValue -InputObject $Run -Name 'diagnosticBuildNumber')) `
        -Url ([string](Get-FieldValue -InputObject $Run -Name 'diagnosticBuildUrl'))
    $sha = Format-MarkdownCell (Get-FieldValue -InputObject $Run -Name 'componentSourceVersion')
    $ingestedAt = Format-MarkdownCell (Get-FieldValue -InputObject $Run -Name 'ingestedAt')
    $details = [System.Collections.Generic.List[string]]::new()
    if (-not [string]::IsNullOrWhiteSpace($sha))
    {
        $details.Add("MSBuild source ``$sha``")
    }
    if (-not [string]::IsNullOrWhiteSpace($ingestedAt))
    {
        $details.Add("ingested $ingestedAt")
    }

    $suffix = if ($details.Count -gt 0) { " ($($details -join ', '))" } else { '' }
    [void]$Builder.AppendLine("- $Label diagnostic run: $buildLink$suffix")
}

function Write-DiagnosticEvidenceReport
{
    param(
        [Parameter(Mandatory)]$Report,
        [Parameter(Mandatory)][string]$OutputDirectory
    )

    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    $jsonPath = Join-Path $OutputDirectory 'mt-regression-diagnostics.json'
    $markdownPath = Join-Path $OutputDirectory 'mt-regression-diagnostics.md'
    $Report | ConvertTo-Json -Depth 14 | Set-Content -LiteralPath $jsonPath -Encoding utf8NoBOM

    $candidates = @(Get-FieldValue -InputObject $Report -Name 'candidates')
    $lookbackDays = Get-FieldValue -InputObject $Report -Name 'lookbackDays'

    $markdown = [System.Text.StringBuilder]::new()
    [void]$markdown.AppendLine('# PerfStar GOLD scheduled-binlog supporting evidence')
    [void]$markdown.AppendLine()
    [void]$markdown.AppendLine("GOLD paired binlog diagnostic summaries from Kusto (within the $lookbackDays-day lookback window) are returned via the read-only PerfStar regressions API, matched by exact selected MSBuild source SHA. Clean-only scenarios (such as ``maui-sample-content-*``, ``xunit-*``, and Windows .NET Framework ``*-msbuild``) do not run scheduled binlog diagnostics and remain unavailable without error.")

    if ($candidates.Count -eq 0)
    {
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('No regression candidates were detected in this scan.')
    }

    foreach ($candidate in $candidates)
    {
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine("## $(Format-MarkdownCell $candidate.Os): ``$(Format-MarkdownCell $candidate.ScenarioPair)``")
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine("- Scenario key: ``$(Format-MarkdownCell $candidate.ScenarioKey)``")

        if (-not (Get-FieldValue -InputObject $candidate -Name 'available'))
        {
            $reason = Format-MarkdownCell (Get-FieldValue -InputObject $candidate -Name 'reason')
            if ([string]::IsNullOrWhiteSpace($reason))
            {
                $reason = 'No exact-source diagnostic run with task-level Kusto data was found (expected for clean-only scenarios such as maui-sample-content-*, xunit-*, and Windows .NET Framework *-msbuild).'
            }

            [void]$markdown.AppendLine("- Status: unavailable ($reason)")
            continue
        }

        $relationship = Format-MarkdownCell (Get-FieldValue -InputObject $candidate -Name 'relationship')
        if (-not [string]::IsNullOrWhiteSpace($relationship))
        {
            [void]$markdown.AppendLine("- Relationship: ``$relationship``")
        }

        Add-DiagnosticRunSummary -Builder $markdown -Label 'Current-source' -Run (Get-FieldValue -InputObject $candidate -Name 'currentRun')
        Add-DiagnosticRunSummary -Builder $markdown -Label 'Healthy-source' -Run (Get-FieldValue -InputObject $candidate -Name 'healthyRun')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('Task and target durations are aggregated across instances and may include nested/inclusive work. Positive deltas must be compared with migrated task controls before attribution. Diagnostic `gold_project_evaluations()` currently reports `pass == "total"` per project; per-pass (`pass0`..`pass5`) breakdowns live on clean `evaluation-time-pass*-metrics`.')

        Add-TaskDeltaTable -Builder $markdown -Heading 'Largest task deltas' -Rows (Get-FieldValue -InputObject $candidate -Name 'topTaskDeltas')
        Add-TaskDeltaTable -Builder $markdown -Heading 'Migrated task controls (contention/noise floor)' -Rows (Get-FieldValue -InputObject $candidate -Name 'migratedTaskControls')
        Add-TargetDeltaTable -Builder $markdown -Heading 'Largest target deltas' -Rows (Get-FieldValue -InputObject $candidate -Name 'topTargetDeltas')
        Add-EvaluationDeltaTable -Builder $markdown -Heading 'Diagnostic evaluation deltas' -Rows (Get-FieldValue -InputObject $candidate -Name 'evaluationPassDeltas')
    }

    $markdown.ToString() | Set-Content -LiteralPath $markdownPath -Encoding utf8NoBOM
}

Export-ModuleMember -Function @(
    'Format-MarkdownCell',
    'Write-RegressionDetectionReport',
    'Write-ActualRunEvidenceReport',
    'Write-DiagnosticEvidenceReport'
)
