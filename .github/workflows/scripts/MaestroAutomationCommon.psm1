Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Test-MaestroInputFormat {
    [CmdletBinding()]
    param(
        [string]$Repository = 'dotnet/msbuild',
        [string]$PrNumber,
        [string]$Sha,
        [string]$HeadRef,
        [string]$BaseRef,
        [string]$Upstream
    )

    if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
        throw "Invalid repository format: '$Repository'"
    }
    if ($PSBoundParameters.ContainsKey('PrNumber') -and $PrNumber -notmatch '^[1-9][0-9]*$') {
        throw "Invalid PR number: '$PrNumber'"
    }
    if ($PSBoundParameters.ContainsKey('Sha') -and $Sha -notmatch '^[0-9a-f]{40}$') {
        throw "Invalid commit SHA: '$Sha'"
    }
    if ($PSBoundParameters.ContainsKey('HeadRef') -and $HeadRef -notmatch '^darc-[A-Za-z0-9._-]+$') {
        throw "Invalid Maestro head ref: '$HeadRef'"
    }
    if ($PSBoundParameters.ContainsKey('BaseRef') -and $BaseRef -notmatch '^(main|vs[0-9]+\.[0-9]+)$') {
        throw "Invalid target base ref: '$BaseRef'"
    }
    if ($PSBoundParameters.ContainsKey('Upstream') -and $Upstream -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
        throw "Invalid upstream repo format: '$Upstream'"
    }
}

function Invoke-GhApiJson {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Endpoint
    )

    $raw = & gh api $Endpoint
    if ($LASTEXITCODE -ne 0) {
        throw "gh api '$Endpoint' failed with exit code $LASTEXITCODE"
    }
    if ([string]::IsNullOrWhiteSpace(($raw -join ''))) {
        return $null
    }
    return ($raw -join "`n") | ConvertFrom-Json
}

function Invoke-GhApiPagedJson {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Endpoint,
        [int]$MaxPages = 25
    )

    $sep = if ($Endpoint.Contains('?')) { '&' } else { '?' }
    $all = New-Object System.Collections.Generic.List[object]
    for ($page = 1; $page -le $MaxPages; $page++) {
        $batch = Invoke-GhApiJson -Endpoint "${Endpoint}${sep}per_page=100&page=$page"
        if ($null -eq $batch -or @($batch).Count -eq 0) { break }
        foreach ($item in @($batch)) { $all.Add($item) }
        if (@($batch).Count -lt 100) { break }
    }
    return $all.ToArray()
}

function Get-MaestroUpstreamFromTitle {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Title
    )

    if ($Title -match 'Source code updates from ([^\s]+)') {
        return $Matches[1].ToLowerInvariant()
    }
    if ($Title -match 'Update dependencies from ([^\s,]+)') {
        return $Matches[1].ToLowerInvariant()
    }
    return 'unknown'
}

function Get-MaestroBranchProvenance {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Repository,
        [Parameter(Mandatory)][string]$HeadRef,
        [Parameter(Mandatory)][string]$ExpectedHeadSha,
        [string]$FixerActorLogin = 'msbuild-maestro-fixer[bot]',
        [int]$MaxPages = 10
    )

    Test-MaestroInputFormat -Repository $Repository -HeadRef $HeadRef -Sha $ExpectedHeadSha

    $refParam = [System.Uri]::EscapeDataString("refs/heads/$HeadRef")
    $allEvents = New-Object System.Collections.Generic.List[object]

    for ($page = 1; $page -le $MaxPages; $page++) {
        $items = Invoke-GhApiJson -Endpoint "repos/$Repository/activity?ref=$refParam&per_page=100&page=$page"
        if ($null -eq $items -or @($items).Count -eq 0) {
            break
        }
        foreach ($ev in @($items)) {
            $allEvents.Add($ev)
        }
        if (@($items).Count -lt 100) {
            break
        }
    }

    if ($allEvents.Count -eq 0) {
        return [pscustomobject]@{
            status     = 'api_lag'
            reason     = "Activity API returned 0 events for refs/heads/$HeadRef"
            actors     = @()
            fixer_shas = @()
            last_actor = $null
        }
    }

    # Activity API returns newest-first; reverse to chronological order and start from the LAST branch_creation.
    $chronological = @($allEvents)
    [Array]::Reverse($chronological)

    $lastCreationIdx = -1
    for ($i = $chronological.Count - 1; $i -ge 0; $i--) {
        if ($chronological[$i].activity_type -eq 'branch_creation') {
            $lastCreationIdx = $i
            break
        }
    }

    if ($lastCreationIdx -lt 0) {
        return [pscustomobject]@{
            status     = 'truncated'
            reason     = "Activity history for refs/heads/$HeadRef does not include branch_creation (fail closed)"
            actors     = @($chronological | ForEach-Object { $_.actor.login } | Select-Object -Unique)
            fixer_shas = @()
            last_actor = $chronological[-1].actor.login
        }
    }

    $chain = @($chronological[$lastCreationIdx..($chronological.Count - 1)])

    # Verify unbroken before -> after chain (allowing push and force_push).
    $prevAfter = $chain[0].after
    for ($i = 1; $i -lt $chain.Count; $i++) {
        $ev = $chain[$i]
        if ($ev.activity_type -notin @('push', 'force_push', 'branch_creation')) {
            return [pscustomobject]@{
                status     = 'truncated'
                reason     = "Unexpected activity_type '$($ev.activity_type)' in chain"
                actors     = @($chain | ForEach-Object { $_.actor.login } | Select-Object -Unique)
                fixer_shas = @()
                last_actor = $chain[-1].actor.login
            }
        }
        if ($ev.before -ne $prevAfter) {
            return [pscustomobject]@{
                status     = 'truncated'
                reason     = "Broken activity chain at event $($ev.id): expected before=$prevAfter, got $($ev.before)"
                actors     = @($chain | ForEach-Object { $_.actor.login } | Select-Object -Unique)
                fixer_shas = @()
                last_actor = $chain[-1].actor.login
            }
        }
        $prevAfter = $ev.after
    }

    if ($prevAfter -ne $ExpectedHeadSha) {
        return [pscustomobject]@{
            status     = 'api_lag'
            reason     = "Activity chain ends at $prevAfter, expected $ExpectedHeadSha (API lag or stale SHA)"
            actors     = @($chain | ForEach-Object { $_.actor.login } | Select-Object -Unique)
            fixer_shas = @($chain | Where-Object { $_.actor.login -eq $FixerActorLogin } | ForEach-Object { $_.after })
            last_actor = $chain[-1].actor.login
        }
    }

    $actors = @($chain | ForEach-Object { $_.actor.login } | Select-Object -Unique)
    $fixerShas = @($chain | Where-Object { $_.actor.login -eq $FixerActorLogin } | ForEach-Object { $_.after })
    $lastActor = $chain[-1].actor.login

    $nonMaestro = @($actors | Where-Object { $_ -ne 'dotnet-maestro[bot]' })
    if ($nonMaestro.Count -eq 0) {
        return [pscustomobject]@{
            status     = 'pure_maestro'
            reason     = 'All ref updates since branch_creation were performed by dotnet-maestro[bot]'
            actors     = $actors
            fixer_shas = @()
            last_actor = $lastActor
        }
    }

    $unauthorized = @($nonMaestro | Where-Object { $_ -ne $FixerActorLogin })
    if ($unauthorized.Count -eq 0 -and $fixerShas.Count -gt 0) {
        return [pscustomobject]@{
            status     = 'ai_modified'
            reason     = "Ref updates limited to dotnet-maestro[bot] and $FixerActorLogin"
            actors     = $actors
            fixer_shas = $fixerShas
            last_actor = $lastActor
        }
    }

    return [pscustomobject]@{
        status     = 'human_owned'
        reason     = "Non-automation actor(s) pushed to branch: $($unauthorized -join ', ')"
        actors     = $actors
        fixer_shas = $fixerShas
        last_actor = $lastActor
    }
}

function Get-NormalizedErrorHash {
    [CmdletBinding()]
    param(
        [AllowEmptyCollection()][string[]]$Signatures = @()
    )

    $normalized = New-Object System.Collections.Generic.HashSet[string]
    foreach ($sig in $Signatures) {
        if ([string]::IsNullOrWhiteSpace($sig)) { continue }
        $s = $sig.Trim()
        # Strip runner workspace prefixes (Windows/Linux/macOS)
        $s = $s -replace '(?i)[A-Z]:\\a\\_work\\\d+\\s\\', '<REPO>/'
        $s = $s -replace '/__w/\d+/s/', '<REPO>/'
        $s = $s -replace '/Users/runner/work/\d+/s/', '<REPO>/'
        $s = $s -replace '\\', '/'
        # Strip timestamps, build IDs, hex addresses, line/col numbers, and package prerelease versions
        $s = $s -replace '\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(\.\d+)?Z?', '<TS>'
        $s = $s -replace 'buildId=\d+', 'buildId=<ID>'
        $s = $s -replace '\(\d+,\d+\)', '(<L>,<C>)'
        $s = $s -replace '0x[0-9a-fA-F]+', '<HEX>'
        $s = $s -replace '\b\d+\.\d+\.\d+-[A-Za-z0-9.-]+\b', '<PREVER>'
        $s = $s -replace '\b\d+\.\d+\.\d+(\.\d+)?\b', '<VER>'
        $s = $s -replace '\s+', ' '
        if ($s.Length -gt 240) { $s = $s.Substring(0, 240) }
        [void]$normalized.Add($s.ToLowerInvariant())
    }

    $sorted = @($normalized | Sort-Object)
    $payload = if ($sorted.Count -gt 0) { $sorted -join "`n" } else { 'unknown-failure' }
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($payload)
    $hashBytes = [System.Security.Cryptography.SHA256]::HashData($bytes)
    return ([System.Convert]::ToHexString($hashBytes)).ToLowerInvariant().Substring(0, 12)
}

Export-ModuleMember -Function @(
    'Test-MaestroInputFormat',
    'Invoke-GhApiJson',
    'Invoke-GhApiPagedJson',
    'Get-MaestroUpstreamFromTitle',
    'Get-MaestroBranchProvenance',
    'Get-NormalizedErrorHash'
)
