Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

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

    # Activity API returns newest-first; materialize as [object[]] via ToArray() before reversing and start from the LAST branch_creation.
    $chronological = $allEvents.ToArray()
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

function Test-SafeZipArchive {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ZipPath,
        [long]$MaxUncompressedBytes = 2147483648,
        [int]$MaxEntries = 65536,
        [long]$MaxCentralDirBytes = 16777216
    )

    # Bounded ZIP/ZIP64 EOCD preflight BEFORE instantiating ZipArchive so hostile central directories cannot allocate unbounded memory.
    $fs = [System.IO.File]::OpenRead($ZipPath)
    try {
        $fileLen = $fs.Length
        if ($fileLen -lt 22) { throw 'Archive smaller than ZIP EOCD minimum size' }
        $tailLen = [int][Math]::Min($fileLen, 22 + 65535)
        $tail = New-Object byte[] $tailLen
        $fs.Seek($fileLen - $tailLen, [System.IO.SeekOrigin]::Begin) | Out-Null
        $read = 0
        while ($read -lt $tailLen) {
            $n = $fs.Read($tail, $read, $tailLen - $read)
            if ($n -le 0) { break }
            $read += $n
        }

        $eocdIdx = -1
        for ($i = $tailLen - 22; $i -ge 0; $i--) {
            if ($tail[$i] -eq 0x50 -and $tail[$i+1] -eq 0x4B -and $tail[$i+2] -eq 0x05 -and $tail[$i+3] -eq 0x06) {
                $commentLen = [BitConverter]::ToUInt16($tail, $i + 20)
                if ($i + 22 + $commentLen -eq $tailLen) {
                    $eocdIdx = $i
                    break
                }
            }
        }
        if ($eocdIdx -lt 0) { throw 'Invalid ZIP: EOCD signature not found' }

        $diskNo = [BitConverter]::ToUInt16($tail, $eocdIdx + 4)
        $cdDisk = [BitConverter]::ToUInt16($tail, $eocdIdx + 6)
        $entriesOnDisk = [uint64][BitConverter]::ToUInt16($tail, $eocdIdx + 8)
        $entryCount    = [uint64][BitConverter]::ToUInt16($tail, $eocdIdx + 10)
        $cdSize        = [uint64][BitConverter]::ToUInt32($tail, $eocdIdx + 12)
        $cdOffset      = [uint64][BitConverter]::ToUInt32($tail, $eocdIdx + 16)
        $eocdOffset    = $fileLen - $tailLen + $eocdIdx
        $trailerOffset = [uint64]$eocdOffset

        if ($eocdOffset -ge 20) {
            $locBuf = New-Object byte[] 20
            $fs.Seek($eocdOffset - 20, [System.IO.SeekOrigin]::Begin) | Out-Null
            if ($fs.Read($locBuf, 0, 20) -eq 20 -and $locBuf[0] -eq 0x50 -and $locBuf[1] -eq 0x4B -and $locBuf[2] -eq 0x06 -and $locBuf[3] -eq 0x07) {
                $z64Disk   = [BitConverter]::ToUInt32($locBuf, 4)
                $z64Offset = [BitConverter]::ToUInt64($locBuf, 8)
                $z64Total  = [BitConverter]::ToUInt32($locBuf, 16)
                if ($z64Disk -ne 0 -or $z64Total -ne 1 -or $z64Offset -gt [uint64]$fileLen) { throw 'Invalid ZIP64 locator' }
                $z64Buf = New-Object byte[] 56
                $fs.Seek([long]$z64Offset, [System.IO.SeekOrigin]::Begin) | Out-Null
                if ($fs.Read($z64Buf, 0, 56) -ne 56 -or $z64Buf[0] -ne 0x50 -or $z64Buf[1] -ne 0x4B -or $z64Buf[2] -ne 0x06 -or $z64Buf[3] -ne 0x06) {
                    throw 'Invalid ZIP64 EOCD record'
                }
                $entriesOnDisk = [BitConverter]::ToUInt64($z64Buf, 24)
                $entryCount    = [BitConverter]::ToUInt64($z64Buf, 32)
                $cdSize        = [BitConverter]::ToUInt64($z64Buf, 40)
                $cdOffset      = [BitConverter]::ToUInt64($z64Buf, 48)
                $trailerOffset = $z64Offset
            } elseif ($diskNo -ne 0 -or $cdDisk -ne 0 -or $entriesOnDisk -ne $entryCount) {
                throw 'Multi-disk or inconsistent ZIP header rejected'
            }
        }

        if ($entryCount -gt [uint64]$MaxEntries) { throw "ZIP entry count $entryCount exceeds cap $MaxEntries" }
        if ($cdSize -gt [uint64]$MaxCentralDirBytes) { throw "ZIP central directory size $cdSize exceeds cap $MaxCentralDirBytes" }
        if ($cdOffset -gt $trailerOffset -or $cdSize -gt ($trailerOffset - $cdOffset)) { throw 'Corrupt ZIP central directory bounds' }
    } finally {
        $fs.Dispose()
    }

    $totalUncomp = [long]0
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        if ($zip.Entries.Count -gt $MaxEntries) { throw "Opened ZIP entries exceed $MaxEntries" }
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName -replace '\\', '/'
            if ([string]::IsNullOrWhiteSpace($name) -or $name.Contains("`0") -or $name.StartsWith('/')) {
                throw "Suspicious ZIP entry path: '$name'"
            }
            $parts = $name -split '/'
            if ($parts -contains '..' -or ($parts[0].Length -ge 2 -and [char]::IsLetter($parts[0][0]) -and $parts[0][1] -eq ':')) {
                throw "Path traversal / rooted ZIP entry rejected: '$name'"
            }
            $unixMode = ($entry.ExternalAttributes -shr 16) -band 0xFFFF
            $fileType = $unixMode -band 0xF000
            if ($fileType -ne 0 -and $fileType -ne 0x8000 -and $fileType -ne 0x4000) {
                throw "Unsupported POSIX entry type (symlink/device) rejected: '$name' (mode=0x$($fileType.ToString('X')))"
            }
            $totalUncomp += $entry.Length
            if ($totalUncomp -gt $MaxUncompressedBytes) {
                throw "Uncompressed size $totalUncomp exceeds cap $MaxUncompressedBytes (possible zip bomb)"
            }
        }
    } finally {
        $zip.Dispose()
    }
    return $totalUncomp
}

function Read-BoundedTrxFailedTests {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ZipPath,
        [int]$MaxEntries = 2048,
        [long]$MaxSingleTrxBytes = 62914560,
        [long]$MaxTotalUncompressedBytes = 536870912
    )

    # Run bounded EOCD / ZIP64 central-directory preflight BEFORE ZipFile::OpenRead allocates entry metadata.
    [void](Test-SafeZipArchive -ZipPath $ZipPath -MaxUncompressedBytes $MaxTotalUncompressedBytes -MaxEntries $MaxEntries)

    $found = New-Object System.Collections.Generic.HashSet[string]
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName -replace '\\', '/'
            if (-not $name.EndsWith('.trx', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
            if ($entry.Length -gt $MaxSingleTrxBytes) {
                throw "TRX entry '$name' uncompressed size $($entry.Length) exceeds limit $MaxSingleTrxBytes"
            }

            $settings = New-Object System.Xml.XmlReaderSettings
            $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
            $settings.XmlResolver = $null
            $settings.MaxCharactersInDocument = $MaxSingleTrxBytes
            $settings.MaxCharactersFromEntities = 0

            $stream = $entry.Open()
            try {
                $reader = [System.Xml.XmlReader]::Create($stream, $settings)
                try {
                    while ($reader.Read()) {
                        if ($reader.NodeType -eq [System.Xml.XmlNodeType]::Element -and $reader.LocalName -eq 'UnitTestResult') {
                            if ($reader.GetAttribute('outcome') -eq 'Failed') {
                                $tn = [string]$reader.GetAttribute('testName')
                                if (-not [string]::IsNullOrWhiteSpace($tn)) {
                                    [void]$found.Add($tn)
                                }
                            }
                        }
                    }
                } finally {
                    $reader.Dispose()
                }
            } finally {
                $stream.Dispose()
            }
        }
    } finally {
        $zip.Dispose()
    }
    return @($found)
}

function Test-HasUnresolvedVerdictForSha {
    [CmdletBinding()]
    param(
        [object[]]$Comments,
        [string]$HeadSha,
        [string]$Repository = 'dotnet/msbuild',
        [string]$BaseRef = '',
        [object]$CurrentMsPr = $null,
        [switch]$HoldOnly,
        [scriptblock]$IssueStateResolver = $null,
        [scriptblock]$LockdownActiveResolver = $null
    )

    $verdictComments = @($Comments | Where-Object {
        $_.user.login -eq 'github-actions[bot]' -and
        $_.body -match '"verdict"\s*:\s*"(CLEAR|HOLD)"' -and
        $_.body -match [regex]::Escape($HeadSha)
    })
    if ($verdictComments.Count -eq 0) { return $false }

    $latest = $verdictComments[-1]
    if ($latest.body -match '```json\s*(\{[\s\S]*?"verdict"\s*:\s*"(CLEAR|HOLD)"[\s\S]*?\})\s*```') {
        try {
            $d = $Matches[1] | ConvertFrom-Json
            if ($d.verdict -eq 'CLEAR') { return (-not $HoldOnly) }
            $holdType = if ($d.PSObject.Properties['hold_type']) { [string]$d.hold_type } else { '' }

            # Invalidate stale_base HOLD when a newer msbuild-pr run completed after the HOLD comment was posted.
            if ($d.verdict -eq 'HOLD' -and $holdType -eq 'stale_base' -and $null -ne $CurrentMsPr -and
                $CurrentMsPr.PSObject.Properties['completed_at'] -and -not [string]::IsNullOrWhiteSpace([string]$CurrentMsPr.completed_at) -and
                $latest.PSObject.Properties['created_at'] -and -not [string]::IsNullOrWhiteSpace([string]$latest.created_at)) {
                $ciTime = ([DateTime]$CurrentMsPr.completed_at).ToUniversalTime()
                $commentTime = ([DateTime]$latest.created_at).ToUniversalTime()
                if ($ciTime -gt $commentTime) { return $false }
            }

            # Invalidate lockdown HOLD once Branch lockdown ruleset (233430) is no longer active on main.
            if ($d.verdict -eq 'HOLD' -and $holdType -eq 'lockdown' -and $BaseRef -eq 'main') {
                try {
                    $isLocked = if ($null -ne $LockdownActiveResolver) {
                        [bool](& $LockdownActiveResolver)
                    } else {
                        $lock = @(Invoke-GhApiJson "repos/$Repository/rulesets") | Where-Object { $_.id -eq 233430 -and $_.enforcement -eq 'active' } | Select-Object -First 1
                        ($null -ne $lock)
                    }
                    if (-not $isLocked) { return $false }
                } catch {}
            }

            # Only invalidate incoming_pr HOLDs when all referenced open blocking PRs have closed/merged.
            # Never invalidate recent_revert HOLDs because revert PRs are already merged (closed) from the outset.
            if ($d.verdict -eq 'HOLD' -and $holdType -eq 'incoming_pr' -and $d.PSObject.Properties['blocking_refs']) {
                $refs = @($d.blocking_refs | Where-Object { $_ -match '^([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)#([0-9]+)$' })
                if ($refs.Count -gt 0) {
                    $allClosed = $true
                    foreach ($ref in $refs) {
                        $null = $ref -match '^([^#]+)#([0-9]+)$'
                        $state = if ($null -ne $IssueStateResolver) {
                            & $IssueStateResolver $Matches[1] $Matches[2]
                        } else {
                            (Invoke-GhApiJson "repos/$($Matches[1])/issues/$($Matches[2])").state
                        }
                        if ($state -eq 'open') {
                            $allClosed = $false
                            break
                        }
                    }
                    if ($allClosed) { return $false }
                }
            }
        } catch {}
    }
    return $true
}

function Invoke-MaestroClaimedRerequest {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Repository,
        [Parameter(Mandatory)][int]$PrNumber,
        [Parameter(Mandatory)][long]$SuiteId,
        [Parameter(Mandatory)][hashtable]$Metadata,
        [Parameter(Mandatory)][string]$ClaimMessage,
        [Parameter(Mandatory)][string]$ConfirmedMessage,
        [Parameter(Mandatory)][string]$FailedMessage,
        [string]$TempDir = $(if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [System.IO.Path]::GetTempPath() })
    )

    function Format-Comment([string]$Msg, [hashtable]$Data) {
        $json = $Data | ConvertTo-Json -Compress
        return "$Msg`n`n<details><summary>Structured data</summary>`n`n``````json`n$json`n```````n`n</details>"
    }

    # Persist durable per-SHA claim BEFORE POST /rerequest (fail closed so crashes cannot double-retry).
    $claimData = @{} + $Metadata
    $claimData.status = 'claimed'
    $claimFile = Join-Path $TempDir "maestro-rerequest-claim-$PrNumber.json"
    (@{ body = (Format-Comment $ClaimMessage $claimData) } | ConvertTo-Json -Compress) | Set-Content -Path $claimFile -Encoding utf8
    $created = ((& gh api -X POST "repos/$Repository/issues/$PrNumber/comments" --input $claimFile) -join "`n") | ConvertFrom-Json
    $commentId = $created.id

    try {
        & gh api -X POST "repos/$Repository/check-suites/$SuiteId/rerequest"
        if ($LASTEXITCODE -ne 0) { throw "check-suites/$SuiteId/rerequest failed ($LASTEXITCODE)" }
        $okData = @{} + $Metadata
        $okData.status = 'confirmed'
        $okFile = Join-Path $TempDir "maestro-rerequest-ok-$PrNumber.json"
        (@{ body = (Format-Comment $ConfirmedMessage $okData) } | ConvertTo-Json -Compress) | Set-Content -Path $okFile -Encoding utf8
        & gh api -X PATCH "repos/$Repository/issues/comments/$commentId" --input $okFile | Out-Null
    } catch {
        $errData = @{} + $Metadata
        $errData.status = 'request_failed'
        $errFile = Join-Path $TempDir "maestro-rerequest-err-$PrNumber.json"
        (@{ body = (Format-Comment $FailedMessage $errData) } | ConvertTo-Json -Compress) | Set-Content -Path $errFile -Encoding utf8
        try { & gh api -X PATCH "repos/$Repository/issues/comments/$commentId" --input $errFile | Out-Null } catch {}
        throw
    }
}

Export-ModuleMember -Function @(
    'Test-MaestroInputFormat',
    'Invoke-GhApiJson',
    'Invoke-GhApiPagedJson',
    'Get-MaestroUpstreamFromTitle',
    'Get-MaestroBranchProvenance',
    'Get-NormalizedErrorHash',
    'Test-SafeZipArchive',
    'Read-BoundedTrxFailedTests',
    'Test-HasUnresolvedVerdictForSha',
    'Invoke-MaestroClaimedRerequest'
)
