# Copyright (c) Microsoft. All rights reserved.

Set-StrictMode -Version Latest

$script:TrustedAuthor = 'github-actions[bot]'
$script:WorkflowMarker = '<!-- gh-aw-workflow-id: mt-build-regression.agent -->'
$script:TitlePrefix = '[AW] [PerfStar MT Regression] '
$script:RequiredLabels = @('Area: PerfStar', 'Area: Performance', 'automation')
$script:ScenarioMarkerRegex = [System.Text.RegularExpressions.Regex]::new(
    '(?m)^[ \t]*perfstar-mt-regression-scenario:[ \t]*([0-9a-f]{16})[ \t]*\r?$',
    [System.Text.RegularExpressions.RegexOptions]::None)

function Get-ExistingWorkProperty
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

function Test-TrustedExistingWorkItemMetadata
{
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)]$Item,
        [Parameter(Mandatory)][string]$Repository
    )

    if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z')
    {
        return $false
    }

    $state = [string](Get-ExistingWorkProperty -InputObject $Item -Name 'state')
    $author = Get-ExistingWorkProperty -InputObject $Item -Name 'user'
    $authorLogin = [string](Get-ExistingWorkProperty -InputObject $author -Name 'login')
    $title = [string](Get-ExistingWorkProperty -InputObject $Item -Name 'title')
    $body = [string](Get-ExistingWorkProperty -InputObject $Item -Name 'body')
    if ($state -cne 'open' -or
        $authorLogin -cne $script:TrustedAuthor -or
        -not $title.StartsWith($script:TitlePrefix, [StringComparison]::Ordinal) -or
        -not $body.Contains($script:WorkflowMarker, [StringComparison]::Ordinal))
    {
        return $false
    }

    $labelNames = @(
        foreach ($label in @(Get-ExistingWorkProperty -InputObject $Item -Name 'labels'))
        {
            [string](Get-ExistingWorkProperty -InputObject $label -Name 'name')
        })
    foreach ($requiredLabel in $script:RequiredLabels)
    {
        if ($requiredLabel -cnotin $labelNames)
        {
            return $false
        }
    }

    $number = 0
    if (-not [int]::TryParse(
        [string](Get-ExistingWorkProperty -InputObject $Item -Name 'number'),
        [ref]$number) -or
        $number -le 0)
    {
        return $false
    }

    $url = $null
    if (-not [Uri]::TryCreate(
        [string](Get-ExistingWorkProperty -InputObject $Item -Name 'html_url'),
        [UriKind]::Absolute,
        [ref]$url) -or
        $url.Scheme -cne 'https' -or
        $url.Host -cne 'github.com')
    {
        return $false
    }

    $isPullRequest = $null -ne (Get-ExistingWorkProperty -InputObject $Item -Name 'pull_request')
    $kind = $isPullRequest ? 'pull' : 'issues'
    $expectedPath = "/$Repository/$kind/$number"
    $url.AbsolutePath.Equals($expectedPath, [StringComparison]::Ordinal)
}

function Get-TrustedExistingWorkScenarioKeys
{
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)]$Item,
        [Parameter(Mandatory)][string]$Repository
    )

    if (-not (Test-TrustedExistingWorkItemMetadata -Item $Item -Repository $Repository))
    {
        return @()
    }

    $body = [string](Get-ExistingWorkProperty -InputObject $Item -Name 'body')
    $keys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($match in $script:ScenarioMarkerRegex.Matches($body))
    {
        [void]$keys.Add($match.Groups[1].Value)
    }

    @($keys | Sort-Object)
}

function Test-TrustedExistingWorkItem
{
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)]$Item,
        [Parameter(Mandatory)][string]$ScenarioKey,
        [Parameter(Mandatory)][string]$Repository
    )

    if ($ScenarioKey -cnotmatch '^[0-9a-f]{16}\z')
    {
        return $false
    }

    $keys = @(Get-TrustedExistingWorkScenarioKeys -Item $Item -Repository $Repository)
    $ScenarioKey -cin $keys
}

function New-ExistingWorkReport
{
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Items,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Scenarios,
        [Parameter(Mandatory)][string]$Repository
    )

    if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z')
    {
        throw "GitHub repository '$Repository' is not in owner/name format."
    }

    $normalizedScenarios = @{}
    foreach ($scenario in $Scenarios)
    {
        $scenarioKey = [string](Get-ExistingWorkProperty -InputObject $scenario -Name 'scenarioKey')
        if ([string]::IsNullOrWhiteSpace($scenarioKey))
        {
            $scenarioKey = [string](Get-ExistingWorkProperty -InputObject $scenario -Name 'ScenarioKey')
        }
        if ($scenarioKey -cnotmatch '^[0-9a-f]{16}\z')
        {
            throw "Scenario entry contains an invalid scenario key '$scenarioKey'."
        }

        $os = [string](Get-ExistingWorkProperty -InputObject $scenario -Name 'os')
        if ([string]::IsNullOrWhiteSpace($os))
        {
            $os = [string](Get-ExistingWorkProperty -InputObject $scenario -Name 'Os')
        }

        $scenarioPair = [string](Get-ExistingWorkProperty -InputObject $scenario -Name 'scenarioPair')
        if ([string]::IsNullOrWhiteSpace($scenarioPair))
        {
            $scenarioPair = [string](Get-ExistingWorkProperty -InputObject $scenario -Name 'ScenarioPair')
        }

        $scenarioId = [string](Get-ExistingWorkProperty -InputObject $scenario -Name 'scenarioId')
        if ([string]::IsNullOrWhiteSpace($scenarioId))
        {
            $scenarioId = [string](Get-ExistingWorkProperty -InputObject $scenario -Name 'ScenarioId')
        }
        if ([string]::IsNullOrWhiteSpace($scenarioId))
        {
            $scenarioId = "$os/$scenarioPair"
        }

        if (-not $normalizedScenarios.ContainsKey($scenarioKey))
        {
            $normalizedScenarios[$scenarioKey] = [pscustomobject][ordered]@{
                scenarioId = $scenarioId
                scenarioKey = $scenarioKey
                os = $os
                scenarioPair = $scenarioPair
            }
        }
    }

    $itemsByScenarioKey = @{}
    foreach ($scenarioKey in $normalizedScenarios.Keys)
    {
        $itemsByScenarioKey[$scenarioKey] = [System.Collections.Generic.List[object]]::new()
    }

    $allMatchedItems = [System.Collections.Generic.List[object]]::new()
    foreach ($item in $Items)
    {
        $matchedKeys = @(Get-TrustedExistingWorkScenarioKeys -Item $item -Repository $Repository)
        if ($matchedKeys.Count -eq 0)
        {
            continue
        }

        $relevantKeys = @($matchedKeys | Where-Object { $itemsByScenarioKey.ContainsKey($_) })
        if ($relevantKeys.Count -eq 0)
        {
            continue
        }

        $isPullRequest = $null -ne (Get-ExistingWorkProperty -InputObject $item -Name 'pull_request')
        $trustedRecord = [pscustomobject][ordered]@{
            type = $isPullRequest ? 'pull_request' : 'issue'
            number = [int](Get-ExistingWorkProperty -InputObject $item -Name 'number')
            url = [string](Get-ExistingWorkProperty -InputObject $item -Name 'html_url')
        }

        $allMatchedItems.Add($trustedRecord)
        foreach ($key in $relevantKeys)
        {
            $itemsByScenarioKey[$key].Add($trustedRecord)
        }
    }

    $scenarioReports = [System.Collections.Generic.List[object]]::new()
    $untrackedScenarioKeys = [System.Collections.Generic.List[string]]::new()
    $trackedCount = 0

    foreach ($scenario in @($normalizedScenarios.Values | Sort-Object scenarioId))
    {
        $matchingItems = @($itemsByScenarioKey[$scenario.scenarioKey] | Sort-Object type, number -Unique)
        $isTracked = $matchingItems.Count -gt 0
        if ($isTracked)
        {
            $trackedCount++
        }
        else
        {
            $untrackedScenarioKeys.Add($scenario.scenarioKey)
        }

        $scenarioReports.Add([pscustomobject][ordered]@{
            scenarioId = $scenario.scenarioId
            scenarioKey = $scenario.scenarioKey
            os = $scenario.os
            scenarioPair = $scenario.scenarioPair
            alreadyTracked = $isTracked
            items = $matchingItems
        })
    }

    $uniqueAllItems = @($allMatchedItems | Sort-Object type, number -Unique)
    [ordered]@{
        schemaVersion = 2
        allTracked = ($scenarioReports.Count -gt 0) -and ($untrackedScenarioKeys.Count -eq 0)
        trackedCount = $trackedCount
        untrackedCount = $untrackedScenarioKeys.Count
        scenarios = $scenarioReports.ToArray()
        untrackedScenarioKeys = $untrackedScenarioKeys.ToArray()
        items = $uniqueAllItems
    }
}

function Write-ExistingWorkReport
{
    param(
        [Parameter(Mandatory)]$Report,
        [Parameter(Mandatory)][string]$OutputDirectory
    )

    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    $path = Join-Path $OutputDirectory 'mt-regression-existing-work.json'
    $Report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path -Encoding utf8NoBOM
}

Export-ModuleMember -Function @(
    'Get-TrustedExistingWorkScenarioKeys',
    'Test-TrustedExistingWorkItem',
    'New-ExistingWorkReport',
    'Write-ExistingWorkReport'
)
