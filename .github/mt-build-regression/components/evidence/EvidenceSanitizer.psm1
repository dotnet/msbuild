# Copyright (c) Microsoft. All rights reserved.

Set-StrictMode -Version Latest

function Get-SafeFileName
{
    [OutputType([string])]
    param([Parameter(Mandatory)][string]$Value)

    $safeName = $Value -replace '[^A-Za-z0-9_.-]', '_'
    if ($safeName.Length -gt 120)
    {
        $safeName = $safeName.Substring(0, 120)
    }

    $safeName
}

function Test-SafeMetricName
{
    [OutputType([bool])]
    param([Parameter(Mandatory)][string]$Name)

    # Allow only bounded scalar metrics emitted by live PerfStar GOLD runs.
    # Explicitly excludes *-jsonlist strings, evaluation-extrema-metrics-* blobs, and local paths.
    $Name -match '^(build-time|(?:outside-build-submission-)?evaluation-(?:metrics-count|time-(?:metrics|pass(?:0|1|2|3|3dot1|4|5)-metrics))|evaluation-(?:metrics-available|time-(?:minimum|maximum)-metrics)|exit-code|recollected-attempts|msbuild-(?:display-)?version|dotnet-version|crank-netSdkVersion|info/(?:test-asset|test-scenario|msbuild-app|msbuild-runtime-type|test-version|iterations-number))\z'
}

function ConvertTo-AllowlistedMetrics
{
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param([Parameter(Mandatory)]$Properties)

    $metrics = [ordered]@{}
    foreach ($property in $Properties)
    {
        if (-not (Test-SafeMetricName -Name $property.Name))
        {
            continue
        }

        # Nested objects and arrays are deliberately excluded from public evidence.
        if ($property.Value -is [string] -or $property.Value -is [ValueType])
        {
            $metrics[$property.Name] = $property.Value
        }
    }

    $metrics
}

function Expand-BoundedArchive
{
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][string]$ArchivePath,
        [Parameter(Mandatory)][string]$DestinationPath,
        [long]$MaximumCompressedBytes = 100MB,
        [long]$MaximumUncompressedBytes = 500MB,
        [int]$MaximumEntryCount = 10000
    )

    if ((Get-Item -LiteralPath $ArchivePath).Length -gt $MaximumCompressedBytes)
    {
        Write-Warning 'Artifact archive exceeds the compressed-size limit.'
        return $false
    }

    $destinationFullPath = [IO.Path]::GetFullPath($DestinationPath)
    $destinationRoot = $destinationFullPath.TrimEnd(
        [IO.Path]::DirectorySeparatorChar,
        [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $pathComparison = if ([OperatingSystem]::IsWindows())
    {
        [StringComparison]::OrdinalIgnoreCase
    }
    else
    {
        [StringComparison]::Ordinal
    }

    $archive = $null
    $plannedEntries = [System.Collections.Generic.List[pscustomobject]]::new()
    $createdDestination = -not (Test-Path -LiteralPath $destinationFullPath)
    $createdFiles = [System.Collections.Generic.List[string]]::new()
    $extractedOk = $false
    try
    {
        $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
        if ($archive.Entries.Count -gt $MaximumEntryCount)
        {
            Write-Warning 'Artifact archive exceeds the entry-count limit.'
            return $false
        }

        $entryNames = [System.Collections.Generic.HashSet[string]]::new(
            [StringComparer]::OrdinalIgnoreCase)
        $declaredTotalBytes = 0L
        foreach ($entry in $archive.Entries)
        {
            $rawName = [string]$entry.FullName
            $normalizedName = $rawName.Replace('\', '/')
            if ([string]::IsNullOrWhiteSpace($normalizedName) -or
                $normalizedName.StartsWith('/') -or
                $normalizedName -match '^[A-Za-z]:' -or
                [IO.Path]::IsPathRooted($rawName))
            {
                Write-Warning 'Artifact archive contains an invalid or rooted entry path.'
                return $false
            }

            $isDirectory = $normalizedName.EndsWith('/')
            $trimmedName = $normalizedName.TrimEnd('/')
            if ([string]::IsNullOrWhiteSpace($trimmedName))
            {
                Write-Warning 'Artifact archive contains an empty entry path.'
                return $false
            }

            $segments = $trimmedName.Split('/')
            if (@($segments | Where-Object { $_ -eq '' -or $_ -eq '.' -or $_ -eq '..' -or $_.Contains(':') }).Count -gt 0)
            {
                Write-Warning 'Artifact archive contains a path-traversal or invalid entry segment.'
                return $false
            }

            if (-not $entryNames.Add($trimmedName))
            {
                Write-Warning 'Artifact archive contains a duplicate entry name.'
                return $false
            }

            $relativePath = [IO.Path]::Combine([string[]]$segments)
            $candidatePath = [IO.Path]::GetFullPath([IO.Path]::Combine($destinationFullPath, $relativePath))
            if (-not $candidatePath.StartsWith($destinationRoot, $pathComparison))
            {
                Write-Warning 'Artifact archive contains an entry resolving outside the destination directory.'
                return $false
            }

            if ($entry.Length -lt 0 -or $entry.Length -gt $MaximumUncompressedBytes - $declaredTotalBytes)
            {
                Write-Warning 'Artifact archive exceeds the uncompressed-size limit.'
                return $false
            }

            $declaredTotalBytes += $entry.Length
            $plannedEntries.Add([pscustomobject]@{
                Entry = $entry
                TargetPath = $candidatePath
                IsDirectory = $isDirectory
            })
        }

        # Extract from the same verified archive handle while enforcing the actual decompressed byte limit.
        New-Item -ItemType Directory -Force -Path $destinationFullPath | Out-Null
        $buffer = [byte[]]::new(64KB)
        $actualTotalBytes = 0L
        foreach ($planned in $plannedEntries)
        {
            if ($planned.IsDirectory)
            {
                New-Item -ItemType Directory -Force -Path $planned.TargetPath | Out-Null
                continue
            }

            $parentDirectory = [IO.Path]::GetDirectoryName($planned.TargetPath)
            if (-not [string]::IsNullOrWhiteSpace($parentDirectory))
            {
                New-Item -ItemType Directory -Force -Path $parentDirectory | Out-Null
            }

            $entryStream = $null
            $fileStream = $null
            try
            {
                $entryStream = $planned.Entry.Open()
                $fileStream = [IO.File]::Open(
                    $planned.TargetPath,
                    [IO.FileMode]::Create,
                    [IO.FileAccess]::Write,
                    [IO.FileShare]::None)
                $createdFiles.Add($planned.TargetPath)
                while ($true)
                {
                    $remaining = $MaximumUncompressedBytes - $actualTotalBytes
                    $toRead = [int][Math]::Min($buffer.Length, $remaining)
                    if ($toRead -eq 0)
                    {
                        $toRead = 1
                    }

                    $read = $entryStream.Read($buffer, 0, $toRead)
                    if ($read -eq 0)
                    {
                        break
                    }

                    if ($read -gt $MaximumUncompressedBytes - $actualTotalBytes)
                    {
                        Write-Warning 'Artifact archive exceeded the uncompressed-size limit during extraction.'
                        return $false
                    }

                    $fileStream.Write($buffer, 0, $read)
                    $actualTotalBytes += $read
                }
            }
            finally
            {
                if ($null -ne $fileStream) { $fileStream.Dispose() }
                if ($null -ne $entryStream) { $entryStream.Dispose() }
            }
        }

        $extractedOk = $true
        $true
    }
    catch
    {
        # Report only the exception type; entry names are untrusted data.
        Write-Warning "Artifact archive could not be extracted safely ($($_.Exception.GetType().Name))."
        $false
    }
    finally
    {
        if ($null -ne $archive)
        {
            $archive.Dispose()
        }

        if (-not $extractedOk)
        {
            if ($createdDestination)
            {
                Remove-Item -LiteralPath $destinationFullPath -Recurse -Force -ErrorAction SilentlyContinue
            }
            else
            {
                foreach ($createdFile in $createdFiles)
                {
                    Remove-Item -LiteralPath $createdFile -Force -ErrorAction SilentlyContinue
                }
            }
        }
    }
}

Export-ModuleMember -Function @(
    'Get-SafeFileName',
    'Test-SafeMetricName',
    'ConvertTo-AllowlistedMetrics',
    'Expand-BoundedArchive'
)
