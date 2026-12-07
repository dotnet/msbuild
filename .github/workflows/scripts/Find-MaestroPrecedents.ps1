[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$FailureBundle,
    [Parameter(Mandatory)][string]$Catalog,
    [string]$Output,
    [int]$Top = 8,
    [switch]$IncludeSuperseded
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$bundle = Get-Content -Path $FailureBundle -Raw | ConvertFrom-Json
$entries = @(Get-Content -Path $Catalog | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_ | ConvertFrom-Json })

$upstream = if ($bundle.PSObject.Properties['upstream']) { [string]$bundle.upstream } else { '' }
$baseRef  = if ($bundle.PSObject.Properties['base_ref']) { [string]$bundle.base_ref } else { '' }
$prFiles  = if ($bundle.PSObject.Properties['pr_files']) { @($bundle.pr_files) } else { @() }

$errorBlob = @()
if ($bundle.PSObject.Properties['failed_jobs']) {
    foreach ($j in @($bundle.failed_jobs)) {
        if ($j.PSObject.Properties['error_lines']) { $errorBlob += @($j.error_lines) }
        if ($j.PSObject.Properties['name']) { $errorBlob += [string]$j.name }
    }
}
if ($bundle.PSObject.Properties['failed_tests']) {
    $errorBlob += @($bundle.failed_tests | ForEach-Object { [string]$_ })
}
$errorText = ($errorBlob -join "`n")

$scored = New-Object System.Collections.Generic.List[object]
foreach ($e in $entries) {
    if (-not $IncludeSuperseded -and -not [string]::IsNullOrWhiteSpace([string]$e.superseded_by)) {
        continue
    }

    $score = 0
    $reasons = New-Object System.Collections.Generic.List[string]

    if ($upstream -and $e.upstream -eq $upstream) {
        $score += 4
        $reasons.Add("upstream=$upstream")
    }
    if ($baseRef -and $e.base_branch -eq $baseRef) {
        $score += 2
        $reasons.Add("base=$baseRef")
    } elseif ($baseRef -match '^vs' -and $e.base_branch -match '^vs') {
        $score += 1
        $reasons.Add('servicing-family')
    }

    foreach ($sig in @($e.error_signatures)) {
        if (-not [string]::IsNullOrWhiteSpace($sig) -and $errorText -match [regex]::Escape($sig)) {
            $score += 5
            $reasons.Add("sig:$sig")
        }
    }

    foreach ($f in @($e.files_changed)) {
        if ($f -in $prFiles -and $f -notin @('eng/Version.Details.xml', 'eng/Version.Details.props')) {
            $score += 2
            $reasons.Add("file:$f")
        }
    }

    if (-not [string]::IsNullOrWhiteSpace([string]$e.anti_pattern_note) -and $score -gt 0) {
        $score += 3
        $reasons.Add('has-anti-pattern')
    }

    if ($score -gt 0) {
        $scored.Add([ordered]@{
            score              = $score
            match_reasons      = @($reasons)
            pr                 = $e.pr
            url                = "https://github.com/dotnet/msbuild/pull/$($e.pr)"
            date               = $e.date
            base_branch        = $e.base_branch
            upstream           = $e.upstream
            category           = $e.category
            outcome            = $e.outcome
            files_changed      = @($e.files_changed | Select-Object -First 10)
            commits            = @($e.commits)
            resolution_summary = $e.resolution_summary
            anti_pattern_note  = $e.anti_pattern_note
        })
    }
}

$topMatches = @($scored.ToArray() | Sort-Object { $_.score }, { $_.pr } -Descending | Select-Object -First $Top)
$result = [ordered]@{
    query_upstream = $upstream
    query_base_ref = $baseRef
    catalog_total  = $entries.Count
    matches        = $topMatches
}

$json = $result | ConvertTo-Json -Depth 8
if (-not [string]::IsNullOrWhiteSpace($Output)) {
    $json | Set-Content -Path $Output -Encoding utf8
}
Write-Output $json
exit 0
