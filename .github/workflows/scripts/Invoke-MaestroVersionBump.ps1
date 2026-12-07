[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaseVersionsPropsPath,
    [Parameter(Mandatory)][string]$PrVersionsPropsPath,
    [string]$TargetCiYamlPath,
    [switch]$WhatIfBump
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

# 1. Verify target branch actually enforces CheckVersionBumpOnReleaseBranches (skip vs18.10+ / main!).
if (-not [string]::IsNullOrWhiteSpace($TargetCiYamlPath)) {
    if (-not (Test-Path -LiteralPath $TargetCiYamlPath)) {
        throw "Target CI YAML not found: '$TargetCiYamlPath'"
    }
    $ciText = Get-Content -LiteralPath $TargetCiYamlPath -Raw
    if ($ciText -notmatch 'CheckVersionBumpOnReleaseBranches') {
        Write-Output (@{ action = 'noop'; reason = 'Target branch .vsts-dotnet-ci.yml does not define CheckVersionBumpOnReleaseBranches' } | ConvertTo-Json -Compress)
        exit 0
    }
}

$baseContent = Get-Content -LiteralPath $BaseVersionsPropsPath -Raw
$prContent   = Get-Content -LiteralPath $PrVersionsPropsPath -Raw

# 2. Check <DotNetFinalVersionKind>release</DotNetFinalVersionKind> (unreleased branches do not bump).
[xml]$prXml = $prContent
$kindNode = $prXml.SelectSingleNode('//DotNetFinalVersionKind')
if ($null -eq $kindNode -or $kindNode.InnerText.Trim() -ne 'release') {
    Write-Output (@{ action = 'noop'; reason = 'DotNetFinalVersionKind is not release; no bump needed' } | ConvertTo-Json -Compress)
    exit 0
}

$vpRegex = [regex]'<VersionPrefix>(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)</VersionPrefix>'
$baseMatch = $vpRegex.Match($baseContent)
$prMatch   = $vpRegex.Match($prContent)

if (-not $baseMatch.Success -or -not $prMatch.Success) {
    throw 'Could not parse <VersionPrefix>X.Y.Z</VersionPrefix> in eng/Versions.props'
}

$baseMajor = [int]$baseMatch.Groups['major'].Value
$baseMinor = [int]$baseMatch.Groups['minor'].Value
$basePatch = [int]$baseMatch.Groups['patch'].Value

$prMajor   = [int]$prMatch.Groups['major'].Value
$prMinor   = [int]$prMatch.Groups['minor'].Value
$prPatch   = [int]$prMatch.Groups['patch'].Value

if ($baseMajor -ne $prMajor -or $baseMinor -ne $prMinor) {
    throw "Major.Minor mismatch between base ($baseMajor.$baseMinor) and PR ($prMajor.$prMinor); refusing automated bump"
}

# 3. Idempotency guard: if PR patch is already strictly greater than base patch, no-op (prevents synchronize self-loop!).
if ($prPatch -gt $basePatch) {
    Write-Output (@{
        action      = 'noop'
        reason      = "PR VersionPrefix ($prMajor.$prMinor.$prPatch) is already greater than base ($baseMajor.$baseMinor.$basePatch)"
        old_version = "$baseMajor.$baseMinor.$basePatch"
        new_version = "$prMajor.$prMinor.$prPatch"
    } | ConvertTo-Json -Compress)
    exit 0
}

$newPatch   = $basePatch + 1
$oldVersion = "$prMajor.$prMinor.$prPatch"
$newVersion = "$prMajor.$prMinor.$newPatch"

# 4. Byte-exact replacement of ONLY the <VersionPrefix>X.Y.Z</VersionPrefix> token, preserving inline
#    <DotNetFinalVersionKind>release</DotNetFinalVersionKind> and forward-flow conflict comments verbatim!
$updatedContent = $vpRegex.Replace($prContent, "<VersionPrefix>$newVersion</VersionPrefix>", 1)

# 5. Self-validate the exact line change against CheckVersionBumpOnReleaseBranches regex.
$oldLine = ($baseContent -split "`r?`n" | Where-Object { $_ -match '<VersionPrefix>' } | Select-Object -First 1)
$newLine = ($updatedContent -split "`r?`n" | Where-Object { $_ -match '<VersionPrefix>' } | Select-Object -First 1)
$syntheticDiff = "-$oldLine%+$newLine"
$ciPattern = '-\s*<VersionPrefix>\d+\.\d+\.(?<previous>\d+)<\/VersionPrefix>.*%\+\s*<VersionPrefix>\d+\.\d+\.(?<current>\d+)<\/VersionPrefix>'
if ($syntheticDiff -notmatch $ciPattern -or [int]$Matches.current -le [int]$Matches.previous) {
    throw "Updated VersionPrefix line failed CheckVersionBumpOnReleaseBranches regex validation: $syntheticDiff"
}

if (-not $WhatIfBump) {
    # Preserve exact UTF-8 encoding without introducing BOM changes.
    [System.IO.File]::WriteAllText($PrVersionsPropsPath, $updatedContent, (New-Object System.Text.UTF8Encoding($false)))
}

Write-Output (@{
    action      = 'bumped'
    old_version = $oldVersion
    new_version = $newVersion
    old_line    = $oldLine
    new_line    = $newLine
} | ConvertTo-Json -Compress)
exit 0
