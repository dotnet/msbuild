<#
.SYNOPSIS
    Prints the central VS OptProf drop consumed by a successful official MSBuild build.

.DESCRIPTION
    Official MSBuild `main` builds resolve the current central VS `main` OptimizationInputs drop
    (`OptimizationInputs/DevDiv/VS/<VS commit>/<VS build id>/<guid>/1`) and pass it to the build as
    `/p:VisualStudioIbcDrop`. The build records the drop it actually used as `OptimizationData` in the
    `VSSetup/Metadata.json` artifact.

    A `vs*` release branch does not float; it inherits the literal `OptProfBaselineDrop` from
    `.vsts-dotnet.yml`. This script reads `Metadata.json` from the latest successful official MSBuild
    build (pipeline 9434, devdiv) on the given branch, optionally at a specific commit such as the
    planned branch point, and prints the consumed drop. A drop proven by a successful official build is
    a candidate for `OptProfBaselineDrop`; see documentation/release-checklist.md, step 1.0.

    Central drops expire (typically ~90 days after creation). Official `vs*` builds automatically
    check and extend pinned `OptimizationInputs/DevDiv/VS/...` drops up to `OptProfDropRetentionDays`
    (default 1095 days, with rolling renewal), but the drop must still be finalized, non-deleted, and
    unexpired before cutting a branch. When -OptimizationDataModule is supplied, the script also
    reports whether the drop is finalized, deleted, and when it expires. Otherwise, verify that
    separately before pinning.

    Requires PowerShell 7 and Az.Accounts 2.17.0 or later. Run `Connect-AzAccount` with
    an account that has access to the devdiv Azure DevOps organization.

.PARAMETER SourceBranch
    Branch whose official builds to read. Default: main.

.PARAMETER SourceVersion
    Optional full or abbreviated commit SHA. When set, only successful builds of that commit are used.

.PARAMETER BuildPipelineId
    The official MSBuild pipeline definition id. Default: 9434.

.PARAMETER OptimizationDataModule
    Optional path to `Optimization.Data.PowerShell.dll` from the `MicroBuild.Plugins.OptProf` package
    (`tools\Scripts`) used to report drop finalization and expiration.

.EXAMPLE
    ./Get-LatestOptProfDrop.ps1
    -> OptimizationInputs/DevDiv/VS/8ace2b00ba8fc05e0db1f6f7b029bc9295d1bf53/16175544/dff82428-784c-53b9-024d-fabde72eea29/1
#>

[Diagnostics.CodeAnalysis.SuppressMessageAttribute(
    'PSAvoidUsingConvertToSecureStringWithPlainText',
    '',
    Justification = 'The token is returned as plain text by az account get-access-token, and Get-OptimizationDataStore requires a SecureString.')]
[CmdletBinding()]
param(
    [string]$SourceBranch = 'main',
    [string]$SourceVersion,
    [int]$BuildPipelineId = 9434,
    [string]$OptimizationDataModule
)

Set-StrictMode -Version 'Latest'
$ErrorActionPreference = 'Stop'

$DevDivOrg = 'https://dev.azure.com/devdiv'
$DevDivProject = "$DevDivOrg/DevDiv"
$AzureDevOpsResource = '499b84ac-1321-427f-aa17-267ca6975798'

function Write-Info($msg) { Write-Host $msg -ForegroundColor Cyan }

try {
    $token = (Get-AzAccessToken -ResourceUrl $AzureDevOpsResource -AsSecureString).Token
}
catch {
    throw [InvalidOperationException]::new("Could not get an Azure DevOps token. Install Az.Accounts 2.17.0 or later and run 'Connect-AzAccount' with an account that has devdiv access. Original error: $($_.Exception.Message)", $_.Exception)
}

try {
    $auth = @{ Authentication = 'Bearer'; Token = $token }

    $u = "$DevDivProject/_apis/build/builds?definitions=$BuildPipelineId&branchName=refs/heads/$SourceBranch&resultFilter=succeeded&statusFilter=completed&queryOrder=finishTimeDescending&api-version=7.0&`$top=100"
    $runs = @((Invoke-RestMethod -Uri $u @auth).value)
    if ($SourceVersion) {
        $runs = @($runs | Where-Object { $_.sourceVersion.StartsWith($SourceVersion, [StringComparison]::OrdinalIgnoreCase) })
    }
    if ($runs.Count -eq 0) {
        $commitText = if ($SourceVersion) { " at commit '$SourceVersion'" } else { '' }
        throw "No successful official MSBuild ($BuildPipelineId) build found on '$SourceBranch'$commitText among the latest 100."
    }

    $run = $runs[0]
    Write-Info "Successful official build on '$SourceBranch': $($run.id) ($($run.buildNumber)), commit $($run.sourceVersion), finished $($run.finishTime)"

    $artifact = (Invoke-RestMethod -Uri "$DevDivProject/_apis/build/builds/$($run.id)/artifacts?artifactName=VSSetup&api-version=7.0" @auth)
    $containerMatch = [regex]::Match([string]$artifact.resource.data, '^#/(\d+)/')
    if (-not $containerMatch.Success) { throw "Could not locate the VSSetup artifact container for build $($run.id)." }

    $items = Invoke-RestMethod -Uri "$DevDivOrg/_apis/resources/Containers/$($containerMatch.Groups[1].Value)?itemPath=VSSetup&api-version=7.0-preview" @auth
    if ($items.PSObject.Properties['value']) { $items = $items.value }
    $item = @($items | Where-Object { $_.path -eq 'VSSetup/Metadata.json' }) | Select-Object -First 1
    if (-not $item) { throw "Build $($run.id) has no VSSetup/Metadata.json." }

    $content = (Invoke-WebRequest -Uri $item.contentLocation @auth -UseBasicParsing).Content
    if ($content -is [byte[]]) { $content = [Text.Encoding]::UTF8.GetString($content) }
    $drop = ([string](($content | ConvertFrom-Json).OptimizationData)).Trim()
    if (-not $drop.StartsWith('OptimizationInputs/DevDiv/VS/', [StringComparison]::Ordinal)) {
        throw "Build $($run.id) did not consume a central VS OptimizationInputs drop (found '$drop')."
    }

    if ($OptimizationDataModule) {
        Import-Module $OptimizationDataModule -Force
        $store = $null
        try {
            $store = Get-OptimizationDataStore -Name $drop -OAuthAccessToken $token
            $expiration = if ($store.Drop.NoExpiration) { 'never' } else { ([DateTime]$store.Drop.ExpirationDate).ToString('yyyy-MM-dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture) }
            Write-Info "Drop status: Finalized=$($store.Drop.Finalized) Deleted=$($store.Drop.Deleted) Expires=$expiration"
        }
        finally {
            if ($null -ne $store) { $store.Dispose() }
        }
    }
}
finally {
    $token.Dispose()
}

Write-Host ""
Write-Host "OptProfBaselineDrop = $drop" -ForegroundColor Green
# Emit the bare value for scripting.
$drop
