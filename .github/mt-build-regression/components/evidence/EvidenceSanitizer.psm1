# Copyright (c) Microsoft. All rights reserved.

Set-StrictMode -Version Latest

$script:SupportedSchemaVersion = 1
$script:MaximumCandidates = 50
$script:MaximumExcludedRuns = 100
$script:MaximumTopTaskDeltas = 15
$script:MaximumMigratedTaskControls = 5
$script:MaximumTopTargetDeltas = 12
$script:MaximumEvaluationPassDeltas = 15
$script:MaximumMetricEntries = 40
$script:MaximumVersionEntries = 30
$script:AllowedSeverities = @('critical', 'high', 'medium', 'low', 'warning', 'info')
$script:ControlCharsRegex = [System.Text.RegularExpressions.Regex]::new(
    '[\x00-\x1F\x7F\p{Cf}]',
    [System.Text.RegularExpressions.RegexOptions]::Compiled)
$script:AzureDevOpsBuildUrlRegex = [System.Text.RegularExpressions.Regex]::new(
    '^https://dev\.azure\.com/devdiv/DevDiv/_build/results\?buildId=[0-9]{1,12}\z',
    [System.Text.RegularExpressions.RegexOptions]::Compiled)
$script:BuildIdRegex = [System.Text.RegularExpressions.Regex]::new(
    '^[0-9]{1,12}\z',
    [System.Text.RegularExpressions.RegexOptions]::Compiled)
$script:Sha1Regex = [System.Text.RegularExpressions.Regex]::new(
    '^[0-9a-fA-F]{40}\z',
    [System.Text.RegularExpressions.RegexOptions]::Compiled)

function Test-PropertyPresent
{
    [OutputType([bool])]
    param(
        $InputObject,
        [Parameter(Mandatory)][string]$Name
    )

    if ($null -eq $InputObject)
    {
        return $false
    }

    if ($InputObject -is [System.Collections.IDictionary])
    {
        return $InputObject.Contains($Name)
    }

    $null -ne $InputObject.PSObject.Properties[$Name]
}

function Get-OptionalPropertyValue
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
            return ,$InputObject[$Name]
        }

        return $null
    }

    $property = $InputObject.PSObject.Properties[$Name]
    if ($null -ne $property)
    {
        return ,$property.Value
    }

    $null
}

function Test-IsObjectRecord
{
    [OutputType([bool])]
    param($Value)

    if ($null -eq $Value)
    {
        return $false
    }

    if ($Value -is [System.Collections.IDictionary])
    {
        return $true
    }

    if ($Value -is [string] -or
        $Value -is [ValueType] -or
        $Value -is [System.Collections.IEnumerable])
    {
        return $false
    }

    $true
}

function Test-IsArrayValue
{
    [OutputType([bool])]
    param($Value)

    if ($null -eq $Value -or $Value -is [string] -or $Value -is [System.Collections.IDictionary])
    {
        return $false
    }

    ($Value -is [System.Array]) -or ($Value -is [System.Collections.IList])
}

function Test-IsNumericValue
{
    [OutputType([bool])]
    param($Value)

    if ($null -eq $Value -or $Value -is [bool])
    {
        return $false
    }

    $Value -is [sbyte] -or
        $Value -is [byte] -or
        $Value -is [int16] -or
        $Value -is [uint16] -or
        $Value -is [int32] -or
        $Value -is [uint32] -or
        $Value -is [int64] -or
        $Value -is [uint64] -or
        $Value -is [single] -or
        $Value -is [double] -or
        $Value -is [decimal]
}

function ConvertTo-SanitizedIdentifier
{
    [OutputType([string])]
    param(
        $Value,
        [ValidateRange(1, 512)][int]$MaximumLength = 160
    )

    if ($null -eq $Value)
    {
        return ''
    }

    if (-not ($Value -is [string] -or $Value -is [ValueType]))
    {
        return ''
    }

    $cleaned = $script:ControlCharsRegex.Replace([string]$Value, '').Trim()
    if ($cleaned.Length -gt $MaximumLength)
    {
        $cleaned = $cleaned.Substring(0, $MaximumLength)
    }

    $cleaned
}

function ConvertTo-SanitizedText
{
    [OutputType([string])]
    param(
        $Value,
        [ValidateRange(1, 1024)][int]$MaximumLength = 300
    )

    if ($null -eq $Value)
    {
        return ''
    }

    if (-not ($Value -is [string] -or $Value -is [ValueType]))
    {
        return ''
    }

    $flattened = ([string]$Value) -replace '[\r\n\t]+', ' '
    $cleaned = ($script:ControlCharsRegex.Replace($flattened, '') -replace '[ ]{2,}', ' ').Trim()
    if ($cleaned.Length -gt $MaximumLength)
    {
        $cleaned = $cleaned.Substring(0, $MaximumLength)
    }

    $cleaned
}

function Test-SafeMetricName
{
    [OutputType([bool])]
    param([Parameter(Mandatory)][string]$Name)

    # Allow only bounded scalar metrics emitted by live PerfStar GOLD runs.
    # Explicitly excludes *-jsonlist strings, evaluation-extrema-metrics-* blobs, and local paths.
    $Name -cmatch '^(build-time|(?:outside-build-submission-)?evaluation-(?:metrics-count|time-(?:metrics|pass(?:0|1|2|3|3dot1|4|5)-metrics))|evaluation-(?:metrics-available|time-(?:minimum|maximum)-metrics)|exit-code|recollected-attempts|msbuild-(?:display-)?version|dotnet-version|crank-netSdkVersion|info/(?:test-asset|test-scenario|msbuild-app|msbuild-runtime-type|test-version|iterations-number))\z'
}

function Test-SafeVersionName
{
    [OutputType([bool])]
    param([Parameter(Mandatory)][string]$Name)

    # Allow only explicit toolchain/version metadata keys from PerfStar Kusto or Crank outputs.
    $Name -cmatch '^(msbuild-?(?:display-)?version|msbuild(?:Display)?Version|dotnet-?(?:sdk-?)?version|dotnet(?:Sdk)?Version|crank-netSdkVersion|sdk-?version|sdkVersion|sdk_?sha256|sdkSha256|msbuild-?branch|msbuildBranch|source-?branch|sourceBranch|msbuild-?runtime-?type|msbuildRuntimeType|runtime-?type|runtimeType|os-?version|osVersion|test-?asset|testAsset|test-?scenario|testScenario|test-?version|testVersion|msbuild-?app|msbuildApp|iterations-?number|iterationsNumber|info/(?:test-asset|test-scenario|msbuild-app|msbuild-runtime-type|test-version|iterations-number))\z'
}

function Test-SafeAzureDevOpsBuildUrl
{
    [OutputType([bool])]
    param([AllowEmptyString()][string]$Url)

    if ([string]::IsNullOrEmpty($Url))
    {
        return $false
    }

    $script:AzureDevOpsBuildUrlRegex.IsMatch($Url)
}

function ConvertTo-SafeAzureDevOpsBuildUrl
{
    [OutputType([string])]
    param(
        $Value,
        [Parameter(Mandatory)][string]$FieldName
    )

    if ($null -eq $Value)
    {
        return ''
    }

    if (-not ($Value -is [string]))
    {
        Write-Warning "Discarded non-string Azure DevOps build URL in field '$FieldName'."
        return ''
    }

    if ([string]::IsNullOrWhiteSpace($Value))
    {
        return ''
    }

    if (Test-SafeAzureDevOpsBuildUrl -Url $Value)
    {
        return $Value
    }

    Write-Warning "Discarded invalid Azure DevOps build URL in field '$FieldName'."
    ''
}

function ConvertTo-SafeBuildId
{
    [OutputType([string])]
    param(
        $Value,
        [Parameter(Mandatory)][string]$FieldName,
        [switch]$Required
    )

    if ($null -eq $Value)
    {
        if ($Required)
        {
            throw "Required build ID field '$FieldName' is missing."
        }

        return ''
    }

    $text = if ($Value -is [string] -or (Test-IsNumericValue -Value $Value))
    {
        [Convert]::ToString($Value, [System.Globalization.CultureInfo]::InvariantCulture)
    }
    else
    {
        ''
    }

    if ([string]::IsNullOrWhiteSpace($text))
    {
        if ($Required)
        {
            throw "Required build ID field '$FieldName' is empty."
        }

        return ''
    }

    if ($script:BuildIdRegex.IsMatch($text))
    {
        return $text
    }

    if ($Required)
    {
        throw "Required build ID field '$FieldName' is not a valid numeric build ID."
    }

    Write-Warning "Discarded invalid build ID in field '$FieldName'."
    ''
}

function ConvertTo-SafeSha
{
    [OutputType([string])]
    param(
        $Value,
        [Parameter(Mandatory)][string]$FieldName
    )

    if ($null -eq $Value)
    {
        return ''
    }

    if (-not ($Value -is [string]))
    {
        Write-Warning "Discarded non-string SHA in field '$FieldName'."
        return ''
    }

    if ([string]::IsNullOrWhiteSpace($Value))
    {
        return ''
    }

    if ($script:Sha1Regex.IsMatch($Value))
    {
        return $Value.ToLowerInvariant()
    }

    Write-Warning "Discarded invalid 40-hex SHA in field '$FieldName'."
    ''
}

function ConvertTo-FiniteDouble
{
    [OutputType([object])]
    param(
        $Value,
        [Parameter(Mandatory)][string]$FieldName,
        [switch]$AllowNull,
        [Nullable[double]]$Minimum = $null
    )

    if ($null -eq $Value)
    {
        if ($AllowNull)
        {
            return $null
        }

        throw "Required numeric field '$FieldName' is missing."
    }

    if (-not (Test-IsNumericValue -Value $Value))
    {
        throw "Numeric field '$FieldName' must be a finite JSON number."
    }

    $number = [double]$Value
    if ([double]::IsNaN($number) -or [double]::IsInfinity($number))
    {
        throw "Numeric field '$FieldName' must be finite."
    }

    if ($null -ne $Minimum -and $number -lt [double]$Minimum)
    {
        throw "Numeric field '$FieldName' must be at least $([double]$Minimum)."
    }

    $number
}

function ConvertTo-SafeInt
{
    [OutputType([object])]
    param(
        $Value,
        [Parameter(Mandatory)][string]$FieldName,
        [switch]$AllowNull,
        [int]$Minimum = 0
    )

    if ($null -eq $Value)
    {
        if ($AllowNull)
        {
            return $null
        }

        throw "Required integer field '$FieldName' is missing."
    }

    $number = ConvertTo-FiniteDouble -Value $Value -FieldName $FieldName
    if ([Math]::Truncate($number) -ne $number -or $number -lt [int]::MinValue -or $number -gt [int]::MaxValue)
    {
        throw "Integer field '$FieldName' must be a whole 32-bit integer."
    }

    $intValue = [int]$number
    if ($intValue -lt $Minimum)
    {
        throw "Integer field '$FieldName' must be at least $Minimum."
    }

    $intValue
}

function ConvertTo-SafeBool
{
    [OutputType([object])]
    param(
        $Value,
        [Parameter(Mandatory)][string]$FieldName,
        [switch]$AllowNull
    )

    if ($null -eq $Value)
    {
        if ($AllowNull)
        {
            return $null
        }

        throw "Required boolean field '$FieldName' is missing."
    }

    if (-not ($Value -is [bool]))
    {
        throw "Boolean field '$FieldName' must be a JSON boolean."
    }

    [bool]$Value
}

function ConvertTo-SafeTimestampUtc
{
    [OutputType([string])]
    param(
        $Value,
        [Parameter(Mandatory)][string]$FieldName,
        [switch]$Required
    )

    if ($null -eq $Value -or ($Value -is [string] -and [string]::IsNullOrWhiteSpace($Value)))
    {
        if ($Required)
        {
            throw "Required timestamp field '$FieldName' is missing."
        }

        return ''
    }

    if ($Value -is [DateTimeOffset])
    {
        return $Value.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
    }

    if ($Value -is [DateTime])
    {
        return ([DateTimeOffset]$Value.ToUniversalTime()).ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
    }

    if (-not ($Value -is [string]) -or $script:ControlCharsRegex.IsMatch($Value))
    {
        if ($Required)
        {
            throw "Required timestamp field '$FieldName' is invalid."
        }

        Write-Warning "Discarded invalid timestamp in field '$FieldName'."
        return ''
    }

    $parsed = [DateTimeOffset]::MinValue
    if (-not [DateTimeOffset]::TryParse(
        $Value.Trim(),
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal,
        [ref]$parsed))
    {
        if ($Required)
        {
            throw "Required timestamp field '$FieldName' is not a valid ISO-8601 timestamp."
        }

        Write-Warning "Discarded unparseable timestamp in field '$FieldName'."
        return ''
    }

    $parsed.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
}

function ConvertTo-AllowlistedScalarMap
{
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param(
        $InputObject,
        [Parameter(Mandatory)][scriptblock]$KeyPredicate,
        [ValidateRange(1, 200)][int]$MaximumEntries = 40
    )

    $result = [ordered]@{}
    if ($null -eq $InputObject)
    {
        return $result
    }

    $entries = [System.Collections.Generic.List[pscustomobject]]::new()
    if ($InputObject -is [System.Collections.IDictionary])
    {
        foreach ($key in $InputObject.Keys)
        {
            $entries.Add([pscustomobject]@{ Name = [string]$key; Value = $InputObject[$key] })
        }
    }
    elseif ($InputObject -is [System.Management.Automation.PSPropertyInfo[]])
    {
        foreach ($property in $InputObject)
        {
            $entries.Add([pscustomobject]@{ Name = [string]$property.Name; Value = $property.Value })
        }
    }
    elseif (Test-IsObjectRecord -Value $InputObject)
    {
        foreach ($property in $InputObject.PSObject.Properties)
        {
            $entries.Add([pscustomobject]@{ Name = [string]$property.Name; Value = $property.Value })
        }
    }
    elseif ($InputObject -is [System.Collections.IEnumerable] -and -not ($InputObject -is [string]))
    {
        foreach ($item in $InputObject)
        {
            if ($null -ne $item -and $null -ne $item.PSObject.Properties['Name'] -and $null -ne $item.PSObject.Properties['Value'])
            {
                $entries.Add([pscustomobject]@{ Name = [string]$item.Name; Value = $item.Value })
            }
        }
    }

    foreach ($entry in $entries)
    {
        if ($result.Count -ge $MaximumEntries)
        {
            break
        }

        if (-not (& $KeyPredicate $entry.Name))
        {
            continue
        }

        $value = $entry.Value
        if ($null -eq $value)
        {
            continue
        }

        if (Test-IsNumericValue -Value $value)
        {
            $asDouble = [double]$value
            if ([double]::IsNaN($asDouble) -or [double]::IsInfinity($asDouble))
            {
                continue
            }

            $result[$entry.Name] = $value
        }
        elseif ($value -is [bool])
        {
            $result[$entry.Name] = [bool]$value
        }
        elseif ($value -is [string])
        {
            $result[$entry.Name] = ConvertTo-SanitizedText -Value $value -MaximumLength 120
        }
    }

    $result
}

function ConvertTo-AllowlistedMetrics
{
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param(
        $Properties,
        [ValidateRange(1, 200)][int]$MaximumEntries = $script:MaximumMetricEntries
    )

    ConvertTo-AllowlistedScalarMap `
        -InputObject $Properties `
        -KeyPredicate { param([string]$Name) Test-SafeMetricName -Name $Name } `
        -MaximumEntries $MaximumEntries
}

function ConvertTo-AllowlistedVersions
{
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param(
        $Properties,
        [ValidateRange(1, 200)][int]$MaximumEntries = $script:MaximumVersionEntries
    )

    ConvertTo-AllowlistedScalarMap `
        -InputObject $Properties `
        -KeyPredicate { param([string]$Name) Test-SafeVersionName -Name $Name } `
        -MaximumEntries $MaximumEntries
}

function ConvertTo-SanitizedRunIdentity
{
    [OutputType([pscustomobject])]
    param(
        $Run,
        [Parameter(Mandatory)][string]$FieldName,
        [switch]$Required
    )

    if ($null -eq $Run)
    {
        if ($Required)
        {
            throw "Required run object '$FieldName' is missing."
        }

        return $null
    }

    if (-not (Test-IsObjectRecord -Value $Run))
    {
        throw "Run object '$FieldName' must be a JSON object."
    }

    $rawSha = Get-OptionalPropertyValue -InputObject $Run -Name 'componentSourceVersion'
    $sanitizedSha = ConvertTo-SafeSha -Value $rawSha -FieldName "$FieldName.componentSourceVersion"
    $identityStatus = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'componentIdentityStatus') -MaximumLength 64
    $identityMessage = ConvertTo-SanitizedText -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'componentIdentityMessage') -MaximumLength 300

    # If a non-empty SHA failed validation, fail closed so downstream code never treats it as resolved.
    if ($null -ne $rawSha -and -not [string]::IsNullOrWhiteSpace([string]$rawSha) -and [string]::IsNullOrEmpty($sanitizedSha))
    {
        $identityStatus = 'unavailable'
        $identityMessage = 'MSBuild source revision failed 40-hex SHA validation.'
    }

    $backend = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'backend') -MaximumLength 32
    if ([string]::IsNullOrWhiteSpace($backend))
    {
        $backend = 'Gold'
    }

    [pscustomobject][ordered]@{
        backend = $backend
        perfStarBuildId = ConvertTo-SafeBuildId -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'perfStarBuildId') -FieldName "$FieldName.perfStarBuildId"
        perfStarBuildNumber = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'perfStarBuildNumber') -MaximumLength 64
        perfStarBuildState = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'perfStarBuildState') -MaximumLength 32
        perfStarBuildResult = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'perfStarBuildResult') -MaximumLength 32
        perfStarBuildUrl = ConvertTo-SafeAzureDevOpsBuildUrl -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'perfStarBuildUrl') -FieldName "$FieldName.perfStarBuildUrl"
        componentBuildId = ConvertTo-SafeBuildId -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'componentBuildId') -FieldName "$FieldName.componentBuildId"
        componentBuildNumber = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'componentBuildNumber') -MaximumLength 64
        componentSourceVersion = $sanitizedSha
        componentBuildUrl = ConvertTo-SafeAzureDevOpsBuildUrl -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'componentBuildUrl') -FieldName "$FieldName.componentBuildUrl"
        componentIdentityStatus = $identityStatus
        componentIdentityMessage = $identityMessage
    }
}

function ConvertTo-SanitizedActualRunArm
{
    [OutputType([pscustomobject])]
    param(
        $Arm,
        [Parameter(Mandatory)][string]$FieldName
    )

    if ($null -eq $Arm)
    {
        return $null
    }

    if (-not (Test-IsObjectRecord -Value $Arm))
    {
        throw "Actual-run evidence arm '$FieldName' must be a JSON object."
    }

    $availableRaw = Get-OptionalPropertyValue -InputObject $Arm -Name 'available'
    $available = if ($null -eq $availableRaw) { $false } else { ConvertTo-SafeBool -Value $availableRaw -FieldName "$FieldName.available" }
    $message = ConvertTo-SanitizedText -Value (Get-OptionalPropertyValue -InputObject $Arm -Name 'message') -MaximumLength 300

    $metrics = if ($available)
    {
        ConvertTo-AllowlistedMetrics -Properties (Get-OptionalPropertyValue -InputObject $Arm -Name 'metrics')
    }
    else
    {
        [ordered]@{}
    }

    $versions = if ($available)
    {
        ConvertTo-AllowlistedVersions -Properties (Get-OptionalPropertyValue -InputObject $Arm -Name 'versions')
    }
    else
    {
        [ordered]@{}
    }

    [pscustomobject][ordered]@{
        available = $available
        message = $message
        metrics = $metrics
        versions = $versions
    }
}

function ConvertTo-SanitizedDiagnosticRun
{
    [OutputType([pscustomobject])]
    param(
        $Run,
        [Parameter(Mandatory)][string]$FieldName
    )

    if ($null -eq $Run)
    {
        return $null
    }

    if (-not (Test-IsObjectRecord -Value $Run))
    {
        throw "Diagnostic run '$FieldName' must be a JSON object."
    }

    [pscustomobject][ordered]@{
        diagnosticBuildId = ConvertTo-SafeBuildId -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'diagnosticBuildId') -FieldName "$FieldName.diagnosticBuildId"
        diagnosticBuildNumber = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'diagnosticBuildNumber') -MaximumLength 64
        diagnosticBuildUrl = ConvertTo-SafeAzureDevOpsBuildUrl -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'diagnosticBuildUrl') -FieldName "$FieldName.diagnosticBuildUrl"
        diagnosticRunKey = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'diagnosticRunKey') -MaximumLength 160
        ingestedAt = ConvertTo-SafeTimestampUtc -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'ingestedAt') -FieldName "$FieldName.ingestedAt"
        componentBuildId = ConvertTo-SafeBuildId -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'componentBuildId') -FieldName "$FieldName.componentBuildId"
        componentSourceVersion = ConvertTo-SafeSha -Value (Get-OptionalPropertyValue -InputObject $Run -Name 'componentSourceVersion') -FieldName "$FieldName.componentSourceVersion"
    }
}

function ConvertTo-SanitizedTaskDeltaRows
{
    [OutputType([object[]])]
    param(
        $Rows,
        [Parameter(Mandatory)][string]$FieldName,
        [ValidateRange(1, 100)][int]$MaximumCount
    )

    if ($null -eq $Rows)
    {
        return ,@()
    }

    if (-not (Test-IsArrayValue -Value $Rows))
    {
        throw "Diagnostic array '$FieldName' must be a JSON array."
    }

    $result = [System.Collections.Generic.List[object]]::new()
    $index = 0
    foreach ($row in @($Rows))
    {
        if ($result.Count -ge $MaximumCount)
        {
            break
        }

        if (-not (Test-IsObjectRecord -Value $row))
        {
            throw "Entry $index in '$FieldName' must be a JSON object."
        }

        $taskName = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $row -Name 'taskName') -MaximumLength 160
        if ([string]::IsNullOrWhiteSpace($taskName))
        {
            $index++
            continue
        }

        $migrationStatus = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $row -Name 'migrationStatus') -MaximumLength 32
        if ([string]::IsNullOrWhiteSpace($migrationStatus))
        {
            $migrationStatus = 'unknown'
        }

        $result.Add([pscustomobject][ordered]@{
            taskName = $taskName
            migrationStatus = $migrationStatus
            isMultithreadable = ConvertTo-SafeBool -Value (Get-OptionalPropertyValue -InputObject $row -Name 'isMultithreadable') -FieldName "$FieldName[$index].isMultithreadable" -AllowNull
            currentMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'currentMtDurationMs') -FieldName "$FieldName[$index].currentMtDurationMs" -AllowNull
            healthyMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'healthyMtDurationMs') -FieldName "$FieldName[$index].healthyMtDurationMs" -AllowNull
            mtDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'mtDeltaMs') -FieldName "$FieldName[$index].mtDeltaMs" -AllowNull
            currentNonMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'currentNonMtDurationMs') -FieldName "$FieldName[$index].currentNonMtDurationMs" -AllowNull
            healthyNonMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'healthyNonMtDurationMs') -FieldName "$FieldName[$index].healthyNonMtDurationMs" -AllowNull
            nonMtDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'nonMtDeltaMs') -FieldName "$FieldName[$index].nonMtDeltaMs" -AllowNull
            differentialDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'differentialDeltaMs') -FieldName "$FieldName[$index].differentialDeltaMs" -AllowNull
            currentMtExecutions = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $row -Name 'currentMtExecutions') -FieldName "$FieldName[$index].currentMtExecutions" -AllowNull -Minimum 0
            healthyMtExecutions = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $row -Name 'healthyMtExecutions') -FieldName "$FieldName[$index].healthyMtExecutions" -AllowNull -Minimum 0
        })
        $index++
    }

    return ,@($result.ToArray())
}

function ConvertTo-SanitizedTargetDeltaRows
{
    [OutputType([object[]])]
    param(
        $Rows,
        [Parameter(Mandatory)][string]$FieldName,
        [ValidateRange(1, 100)][int]$MaximumCount
    )

    if ($null -eq $Rows)
    {
        return ,@()
    }

    if (-not (Test-IsArrayValue -Value $Rows))
    {
        throw "Diagnostic array '$FieldName' must be a JSON array."
    }

    $result = [System.Collections.Generic.List[object]]::new()
    $index = 0
    foreach ($row in @($Rows))
    {
        if ($result.Count -ge $MaximumCount)
        {
            break
        }

        if (-not (Test-IsObjectRecord -Value $row))
        {
            throw "Entry $index in '$FieldName' must be a JSON object."
        }

        $targetName = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $row -Name 'targetName') -MaximumLength 160
        if ([string]::IsNullOrWhiteSpace($targetName))
        {
            $index++
            continue
        }

        $result.Add([pscustomobject][ordered]@{
            targetName = $targetName
            currentMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'currentMtDurationMs') -FieldName "$FieldName[$index].currentMtDurationMs" -AllowNull
            healthyMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'healthyMtDurationMs') -FieldName "$FieldName[$index].healthyMtDurationMs" -AllowNull
            mtDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'mtDeltaMs') -FieldName "$FieldName[$index].mtDeltaMs" -AllowNull
            currentNonMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'currentNonMtDurationMs') -FieldName "$FieldName[$index].currentNonMtDurationMs" -AllowNull
            healthyNonMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'healthyNonMtDurationMs') -FieldName "$FieldName[$index].healthyNonMtDurationMs" -AllowNull
            nonMtDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'nonMtDeltaMs') -FieldName "$FieldName[$index].nonMtDeltaMs" -AllowNull
            differentialDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'differentialDeltaMs') -FieldName "$FieldName[$index].differentialDeltaMs" -AllowNull
            currentMtExecutions = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $row -Name 'currentMtExecutions') -FieldName "$FieldName[$index].currentMtExecutions" -AllowNull -Minimum 0
            healthyMtExecutions = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $row -Name 'healthyMtExecutions') -FieldName "$FieldName[$index].healthyMtExecutions" -AllowNull -Minimum 0
        })
        $index++
    }

    return ,@($result.ToArray())
}

function ConvertTo-SanitizedEvaluationDeltaRows
{
    [OutputType([object[]])]
    param(
        $Rows,
        [Parameter(Mandatory)][string]$FieldName,
        [ValidateRange(1, 100)][int]$MaximumCount
    )

    if ($null -eq $Rows)
    {
        return ,@()
    }

    if (-not (Test-IsArrayValue -Value $Rows))
    {
        throw "Diagnostic array '$FieldName' must be a JSON array."
    }

    $result = [System.Collections.Generic.List[object]]::new()
    $index = 0
    foreach ($row in @($Rows))
    {
        if ($result.Count -ge $MaximumCount)
        {
            break
        }

        if (-not (Test-IsObjectRecord -Value $row))
        {
            throw "Entry $index in '$FieldName' must be a JSON object."
        }

        $passName = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $row -Name 'pass') -MaximumLength 64
        if ([string]::IsNullOrWhiteSpace($passName))
        {
            $index++
            continue
        }

        $result.Add([pscustomobject][ordered]@{
            pass = $passName
            currentMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'currentMtDurationMs') -FieldName "$FieldName[$index].currentMtDurationMs" -AllowNull
            healthyMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'healthyMtDurationMs') -FieldName "$FieldName[$index].healthyMtDurationMs" -AllowNull
            mtDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'mtDeltaMs') -FieldName "$FieldName[$index].mtDeltaMs" -AllowNull
            currentNonMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'currentNonMtDurationMs') -FieldName "$FieldName[$index].currentNonMtDurationMs" -AllowNull
            healthyNonMtDurationMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'healthyNonMtDurationMs') -FieldName "$FieldName[$index].healthyNonMtDurationMs" -AllowNull
            nonMtDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'nonMtDeltaMs') -FieldName "$FieldName[$index].nonMtDeltaMs" -AllowNull
            differentialDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $row -Name 'differentialDeltaMs') -FieldName "$FieldName[$index].differentialDeltaMs" -AllowNull
        })
        $index++
    }

    return ,@($result.ToArray())
}

function ConvertTo-SanitizedDiagnosticEvidence
{
    [OutputType([pscustomobject])]
    param(
        $Diagnostic,
        [Parameter(Mandatory)][string]$FieldName
    )

    if ($null -eq $Diagnostic)
    {
        return [pscustomobject][ordered]@{
            available = $false
            reason = 'No diagnostic evidence returned.'
            relationship = ''
            currentRun = $null
            healthyRun = $null
            topTaskDeltas = @()
            migratedTaskControls = @()
            topTargetDeltas = @()
            evaluationPassDeltas = @()
        }
    }

    if (-not (Test-IsObjectRecord -Value $Diagnostic))
    {
        throw "Diagnostic evidence object '$FieldName' must be a JSON object."
    }

    $availableRaw = Get-OptionalPropertyValue -InputObject $Diagnostic -Name 'available'
    $available = if ($null -eq $availableRaw) { $false } else { ConvertTo-SafeBool -Value $availableRaw -FieldName "$FieldName.available" }
    $reason = ConvertTo-SanitizedText -Value (Get-OptionalPropertyValue -InputObject $Diagnostic -Name 'reason') -MaximumLength 300
    $relationship = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $Diagnostic -Name 'relationship') -MaximumLength 64

    if (-not $available)
    {
        return [pscustomobject][ordered]@{
            available = $false
            reason = $reason
            relationship = $relationship
            currentRun = $null
            healthyRun = $null
            topTaskDeltas = @()
            migratedTaskControls = @()
            topTargetDeltas = @()
            evaluationPassDeltas = @()
        }
    }

    [pscustomobject][ordered]@{
        available = $true
        reason = $reason
        relationship = $relationship
        currentRun = ConvertTo-SanitizedDiagnosticRun -Run (Get-OptionalPropertyValue -InputObject $Diagnostic -Name 'currentRun') -FieldName "$FieldName.currentRun"
        healthyRun = ConvertTo-SanitizedDiagnosticRun -Run (Get-OptionalPropertyValue -InputObject $Diagnostic -Name 'healthyRun') -FieldName "$FieldName.healthyRun"
        topTaskDeltas = ConvertTo-SanitizedTaskDeltaRows -Rows (Get-OptionalPropertyValue -InputObject $Diagnostic -Name 'topTaskDeltas') -FieldName "$FieldName.topTaskDeltas" -MaximumCount $script:MaximumTopTaskDeltas
        migratedTaskControls = ConvertTo-SanitizedTaskDeltaRows -Rows (Get-OptionalPropertyValue -InputObject $Diagnostic -Name 'migratedTaskControls') -FieldName "$FieldName.migratedTaskControls" -MaximumCount $script:MaximumMigratedTaskControls
        topTargetDeltas = ConvertTo-SanitizedTargetDeltaRows -Rows (Get-OptionalPropertyValue -InputObject $Diagnostic -Name 'topTargetDeltas') -FieldName "$FieldName.topTargetDeltas" -MaximumCount $script:MaximumTopTargetDeltas
        evaluationPassDeltas = ConvertTo-SanitizedEvaluationDeltaRows -Rows (Get-OptionalPropertyValue -InputObject $Diagnostic -Name 'evaluationPassDeltas') -FieldName "$FieldName.evaluationPassDeltas" -MaximumCount $script:MaximumEvaluationPassDeltas
    }
}

function ConvertFrom-PerfStarApiResponse
{
    <#
    .SYNOPSIS
    Validates and sanitizes a GET /api/regressions/mt payload (schemaVersion == 1).
    #>
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)]$Payload
    )

    if (-not (Test-IsObjectRecord -Value $Payload))
    {
        throw 'PerfStar API response root must be a JSON object.'
    }

    $schemaVersion = Get-OptionalPropertyValue -InputObject $Payload -Name 'schemaVersion'
    if (-not (Test-IsNumericValue -Value $schemaVersion) -or
        [Math]::Truncate([double]$schemaVersion) -ne [double]$schemaVersion -or
        [long]$schemaVersion -ne $script:SupportedSchemaVersion)
    {
        throw "Unsupported PerfStar API schemaVersion; expected $($script:SupportedSchemaVersion)."
    }

    $generatedAtUtc = ConvertTo-SafeTimestampUtc `
        -Value (Get-OptionalPropertyValue -InputObject $Payload -Name 'generatedAtUtc') `
        -FieldName 'generatedAtUtc' `
        -Required

    $rawDetector = Get-OptionalPropertyValue -InputObject $Payload -Name 'detector'
    if (-not (Test-IsObjectRecord -Value $rawDetector))
    {
        throw 'PerfStar API response is missing a valid detector object.'
    }

    $detectorBackend = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'backend') -MaximumLength 32
    if ([string]::IsNullOrWhiteSpace($detectorBackend))
    {
        $detectorBackend = 'Gold'
    }
    if ($detectorBackend -cne 'Gold')
    {
        throw "Unsupported PerfStar detector backend '$detectorBackend'; only 'Gold' is supported."
    }

    $detectorName = ConvertTo-SanitizedText -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'name') -MaximumLength 160
    if ([string]::IsNullOrWhiteSpace($detectorName))
    {
        $detectorName = 'PerfStar MT Build Time Regression Detector'
    }

    $detectorRunKind = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'runKind') -MaximumLength 32
    if ([string]::IsNullOrWhiteSpace($detectorRunKind))
    {
        $detectorRunKind = 'Gold'
    }

    $detectorSourceBranch = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'sourceBranch') -MaximumLength 120
    if ([string]::IsNullOrWhiteSpace($detectorSourceBranch))
    {
        $detectorSourceBranch = 'refs/heads/main'
    }

    $detectorMsbuildBranch = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'msbuildBranch') -MaximumLength 120
    if ([string]::IsNullOrWhiteSpace($detectorMsbuildBranch))
    {
        $detectorMsbuildBranch = 'refs/heads/main'
    }

    $detectorCompletionMode = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'completionMode') -MaximumLength 64
    if ([string]::IsNullOrWhiteSpace($detectorCompletionMode))
    {
        $detectorCompletionMode = 'PerfStarRunCompletions'
    }

    $detector = [ordered]@{
        name = $detectorName
        backend = $detectorBackend
        runKind = $detectorRunKind
        sourceBranch = $detectorSourceBranch
        msbuildBranch = $detectorMsbuildBranch
        lookbackDays = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'lookbackDays') -FieldName 'detector.lookbackDays' -Minimum 1
        freshnessDays = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'freshnessDays') -FieldName 'detector.freshnessDays' -Minimum 1
        minimumBaselineRuns = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'minimumBaselineRuns') -FieldName 'detector.minimumBaselineRuns' -Minimum 1
        minimumMtRegressionPercent = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'minimumMtRegressionPercent') -FieldName 'detector.minimumMtRegressionPercent' -Minimum 0.0
        minimumMtRegressionMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'minimumMtRegressionMs') -FieldName 'detector.minimumMtRegressionMs' -Minimum 0.0
        requiresCurrentMtAboveBaselineP90 = ConvertTo-SafeBool -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'requiresCurrentMtAboveBaselineP90') -FieldName 'detector.requiresCurrentMtAboveBaselineP90'
        requiresMtVsNonMtDifferentialRegression = ConvertTo-SafeBool -Value (Get-OptionalPropertyValue -InputObject $rawDetector -Name 'requiresMtVsNonMtDifferentialRegression') -FieldName 'detector.requiresMtVsNonMtDifferentialRegression'
        completionMode = $detectorCompletionMode
    }

    if (-not (Test-PropertyPresent -InputObject $Payload -Name 'candidates'))
    {
        throw 'PerfStar API response is missing the candidates array.'
    }

    $rawCandidates = Get-OptionalPropertyValue -InputObject $Payload -Name 'candidates'
    if (-not (Test-IsArrayValue -Value $rawCandidates))
    {
        throw 'PerfStar API response field candidates must be a JSON array.'
    }
    $rawCandidateItems = @($rawCandidates)

    $rawSummary = Get-OptionalPropertyValue -InputObject $Payload -Name 'summary'
    if (-not (Test-IsObjectRecord -Value $rawSummary))
    {
        throw 'PerfStar API response is missing a valid summary object.'
    }

    $summaryEligibleRunCount = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $rawSummary -Name 'eligibleRunCount') -FieldName 'summary.eligibleRunCount' -Minimum 0
    $summaryExcludedRunCount = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $rawSummary -Name 'excludedRunCount') -FieldName 'summary.excludedRunCount' -Minimum 0
    $summaryCandidateCount = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $rawSummary -Name 'candidateCount') -FieldName 'summary.candidateCount' -Minimum 0
    if ($summaryCandidateCount -ne $rawCandidateItems.Count)
    {
        throw "PerfStar API summary.candidateCount ($summaryCandidateCount) does not match candidates length ($($rawCandidateItems.Count))."
    }

    $sanitizedExcludedRuns = [System.Collections.Generic.List[object]]::new()
    if (Test-PropertyPresent -InputObject $Payload -Name 'excludedRuns')
    {
        $rawExcluded = Get-OptionalPropertyValue -InputObject $Payload -Name 'excludedRuns'
        if ($null -ne $rawExcluded)
        {
            if (-not (Test-IsArrayValue -Value $rawExcluded))
            {
                throw 'PerfStar API response field excludedRuns must be a JSON array.'
            }

            $excludedIndex = 0
            foreach ($entry in @($rawExcluded))
            {
                if ($sanitizedExcludedRuns.Count -ge $script:MaximumExcludedRuns)
                {
                    break
                }

                if (-not (Test-IsObjectRecord -Value $entry))
                {
                    throw "Entry $excludedIndex in excludedRuns must be a JSON object."
                }

                $entryBackend = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $entry -Name 'backend') -MaximumLength 32
                if ([string]::IsNullOrWhiteSpace($entryBackend))
                {
                    $entryBackend = 'Gold'
                }

                $sanitizedExcludedRuns.Add([pscustomobject][ordered]@{
                    backend = $entryBackend
                    buildId = ConvertTo-SafeBuildId -Value (Get-OptionalPropertyValue -InputObject $entry -Name 'buildId') -FieldName "excludedRuns[$excludedIndex].buildId"
                    buildNumber = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $entry -Name 'buildNumber') -MaximumLength 64
                    reason = ConvertTo-SanitizedText -Value (Get-OptionalPropertyValue -InputObject $entry -Name 'reason') -MaximumLength 160
                })
                $excludedIndex++
            }
        }
    }

    $sanitizedCandidates = [System.Collections.Generic.List[object]]::new()
    $candidateIndex = 0
    foreach ($rawCandidate in $rawCandidateItems)
    {
        if ($sanitizedCandidates.Count -ge $script:MaximumCandidates)
        {
            Write-Warning "PerfStar API returned more than $($script:MaximumCandidates) candidates; truncating to the configured bound."
            break
        }

        if (-not (Test-IsObjectRecord -Value $rawCandidate))
        {
            throw "Entry $candidateIndex in candidates must be a JSON object."
        }

        $prefix = "candidates[$candidateIndex]"
        $backend = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'backend') -MaximumLength 32
        if ([string]::IsNullOrWhiteSpace($backend))
        {
            $backend = 'Gold'
        }
        if ($backend -cne 'Gold')
        {
            throw "Unsupported candidate backend '$backend' at $prefix; only 'Gold' is supported."
        }

        $severity = (ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'severity') -MaximumLength 32).ToLowerInvariant()
        if ($severity -cnotin $script:AllowedSeverities)
        {
            $severity = 'unknown'
        }

        $os = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'os') -MaximumLength 32
        if ($os -cnotmatch '^[A-Za-z0-9_.-]+\z')
        {
            throw "Candidate field '$prefix.os' is missing or contains invalid characters."
        }

        $scenarioPair = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'scenarioPair') -MaximumLength 160
        $mtScenario = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'mtScenario') -MaximumLength 160
        $nonMtScenario = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'nonMtScenario') -MaximumLength 160
        if ([string]::IsNullOrWhiteSpace($scenarioPair) -or
            [string]::IsNullOrWhiteSpace($mtScenario) -or
            [string]::IsNullOrWhiteSpace($nonMtScenario))
        {
            throw "Candidate at $prefix is missing required scenario identifiers."
        }

        $currentBuildId = ConvertTo-SafeBuildId -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'currentBuildId') -FieldName "$prefix.currentBuildId" -Required
        $currentBuildNumber = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'currentBuildNumber') -MaximumLength 64
        if ([string]::IsNullOrWhiteSpace($currentBuildNumber))
        {
            throw "Candidate field '$prefix.currentBuildNumber' is missing."
        }

        $rawActual = Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'actualRunEvidence'
        if ($null -ne $rawActual -and -not (Test-IsObjectRecord -Value $rawActual))
        {
            throw "Candidate field '$prefix.actualRunEvidence' must be a JSON object."
        }
        $actualSource = if ($null -ne $rawActual)
        {
            ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawActual -Name 'source') -MaximumLength 32
        }
        else
        {
            'kusto'
        }
        if ([string]::IsNullOrWhiteSpace($actualSource))
        {
            $actualSource = 'kusto'
        }

        $actualRunEvidence = [pscustomobject][ordered]@{
            source = $actualSource
            currentMt = ConvertTo-SanitizedActualRunArm -Arm (Get-OptionalPropertyValue -InputObject $rawActual -Name 'currentMt') -FieldName "$prefix.actualRunEvidence.currentMt"
            currentNonMt = ConvertTo-SanitizedActualRunArm -Arm (Get-OptionalPropertyValue -InputObject $rawActual -Name 'currentNonMt') -FieldName "$prefix.actualRunEvidence.currentNonMt"
            healthyMt = ConvertTo-SanitizedActualRunArm -Arm (Get-OptionalPropertyValue -InputObject $rawActual -Name 'healthyMt') -FieldName "$prefix.actualRunEvidence.healthyMt"
            healthyNonMt = ConvertTo-SanitizedActualRunArm -Arm (Get-OptionalPropertyValue -InputObject $rawActual -Name 'healthyNonMt') -FieldName "$prefix.actualRunEvidence.healthyNonMt"
        }

        $sanitizedCandidates.Add([pscustomobject][ordered]@{
            severity = $severity
            backend = $backend
            os = $os
            scenarioPair = $scenarioPair
            mtScenario = $mtScenario
            nonMtScenario = $nonMtScenario
            currentBuildId = $currentBuildId
            currentBuildNumber = $currentBuildNumber
            currentTimestamp = ConvertTo-SafeTimestampUtc -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'currentTimestamp') -FieldName "$prefix.currentTimestamp" -Required
            currentMtMedianMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'currentMtMedianMs') -FieldName "$prefix.currentMtMedianMs" -Minimum 0.0
            currentNonMtMedianMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'currentNonMtMedianMs') -FieldName "$prefix.currentNonMtMedianMs" -Minimum 0.0
            currentMtSamples = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'currentMtSamples') -FieldName "$prefix.currentMtSamples" -Minimum 0
            currentNonMtSamples = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'currentNonMtSamples') -FieldName "$prefix.currentNonMtSamples" -Minimum 0
            currentMtVsNonMtDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'currentMtVsNonMtDeltaMs') -FieldName "$prefix.currentMtVsNonMtDeltaMs"
            baselineRunCount = ConvertTo-SafeInt -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'baselineRunCount') -FieldName "$prefix.baselineRunCount" -Minimum 0
            baselineMtMedianMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'baselineMtMedianMs') -FieldName "$prefix.baselineMtMedianMs" -Minimum 0.0
            baselineMtP90Ms = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'baselineMtP90Ms') -FieldName "$prefix.baselineMtP90Ms" -Minimum 0.0
            baselineNonMtMedianMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'baselineNonMtMedianMs') -FieldName "$prefix.baselineNonMtMedianMs" -Minimum 0.0
            baselineDeltaMedianMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'baselineDeltaMedianMs') -FieldName "$prefix.baselineDeltaMedianMs"
            baselineDeltaP90Ms = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'baselineDeltaP90Ms') -FieldName "$prefix.baselineDeltaP90Ms"
            mtRegressionMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'mtRegressionMs') -FieldName "$prefix.mtRegressionMs"
            mtRegressionPercent = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'mtRegressionPercent') -FieldName "$prefix.mtRegressionPercent"
            nonMtRegressionMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'nonMtRegressionMs') -FieldName "$prefix.nonMtRegressionMs"
            differentialRegressionMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'differentialRegressionMs') -FieldName "$prefix.differentialRegressionMs"
            healthyBuildId = ConvertTo-SafeBuildId -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'healthyBuildId') -FieldName "$prefix.healthyBuildId"
            healthyBuildNumber = ConvertTo-SanitizedIdentifier -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'healthyBuildNumber') -MaximumLength 64
            healthyTimestamp = ConvertTo-SafeTimestampUtc -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'healthyTimestamp') -FieldName "$prefix.healthyTimestamp"
            healthyMtMedianMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'healthyMtMedianMs') -FieldName "$prefix.healthyMtMedianMs" -AllowNull -Minimum 0.0
            healthyNonMtMedianMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'healthyNonMtMedianMs') -FieldName "$prefix.healthyNonMtMedianMs" -AllowNull -Minimum 0.0
            healthyMtVsNonMtDeltaMs = ConvertTo-FiniteDouble -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'healthyMtVsNonMtDeltaMs') -FieldName "$prefix.healthyMtVsNonMtDeltaMs" -AllowNull
            baselineFirstTimestamp = ConvertTo-SafeTimestampUtc -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'baselineFirstTimestamp') -FieldName "$prefix.baselineFirstTimestamp"
            baselineLastTimestamp = ConvertTo-SafeTimestampUtc -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'baselineLastTimestamp') -FieldName "$prefix.baselineLastTimestamp"
            buildUrl = ConvertTo-SafeAzureDevOpsBuildUrl -Value (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'buildUrl') -FieldName "$prefix.buildUrl"
            currentRun = ConvertTo-SanitizedRunIdentity -Run (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'currentRun') -FieldName "$prefix.currentRun" -Required
            healthyRun = ConvertTo-SanitizedRunIdentity -Run (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'healthyRun') -FieldName "$prefix.healthyRun"
            actualRunEvidence = $actualRunEvidence
            diagnosticEvidence = ConvertTo-SanitizedDiagnosticEvidence -Diagnostic (Get-OptionalPropertyValue -InputObject $rawCandidate -Name 'diagnosticEvidence') -FieldName "$prefix.diagnosticEvidence"
        })
        $candidateIndex++
    }

    [pscustomobject][ordered]@{
        schemaVersion = $script:SupportedSchemaVersion
        generatedAtUtc = $generatedAtUtc
        detector = $detector
        summary = [ordered]@{
            eligibleRunCount = $summaryEligibleRunCount
            excludedRunCount = $summaryExcludedRunCount
            candidateCount = $sanitizedCandidates.Count
        }
        excludedRuns = @($sanitizedExcludedRuns.ToArray())
        candidates = @($sanitizedCandidates.ToArray())
    }
}

Export-ModuleMember -Function @(
    'ConvertTo-SanitizedIdentifier',
    'ConvertTo-SanitizedText',
    'Test-SafeMetricName',
    'Test-SafeVersionName',
    'Test-SafeAzureDevOpsBuildUrl',
    'ConvertTo-AllowlistedMetrics',
    'ConvertTo-AllowlistedVersions',
    'ConvertFrom-PerfStarApiResponse'
)
