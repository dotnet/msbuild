Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$script:AdoApiBase = 'https://dev.azure.com/dnceng-public/public/_apis'
$script:BlockingLabels = @('do-not-merge', 'blocked', 'merge-when-branch-open')
$script:InfraPatterns = @(
    'The hosted runner lost communication'
    'The agent .* lost communication'
    'The job running on agent .* has exceeded the maximum execution time'
    'The HTTP request timed out'
    'Response status code does not indicate success: (502|503|504)'
)

function Get-Prop([object]$Obj, [string]$Name) {
    if ($null -eq $Obj) { return $null }
    if ($Obj -is [System.Collections.IDictionary]) { return $(if ($Obj.Contains($Name)) { $Obj[$Name] } else { $null }) }
    $p = $Obj.PSObject.Properties[$Name]
    if ($null -ne $p) { return $p.Value } else { return $null }
}

function Test-MaestroInputFormat {
    [CmdletBinding()] param(
        [string]$Repository = 'dotnet/msbuild', [string]$PrNumber, [string]$Sha,
        [string]$HeadRef, [string]$BaseRef, [string]$Upstream, [string]$BuildId
    )
    if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw "Invalid repository format: '$Repository'" }
    if ($PSBoundParameters.ContainsKey('PrNumber') -and $PrNumber -notmatch '^[1-9][0-9]*$') { throw "Invalid PR number: '$PrNumber'" }
    if ($PSBoundParameters.ContainsKey('Sha') -and $Sha -notmatch '^[0-9a-f]{40}$') { throw "Invalid commit SHA: '$Sha'" }
    if ($PSBoundParameters.ContainsKey('HeadRef') -and $HeadRef -notmatch '^darc-[A-Za-z0-9._-]+$') { throw "Invalid Maestro head ref: '$HeadRef'" }
    if ($PSBoundParameters.ContainsKey('BaseRef') -and $BaseRef -notmatch '^(main|vs[0-9]+\.[0-9]+)$') { throw "Invalid target base ref: '$BaseRef'" }
    if ($PSBoundParameters.ContainsKey('Upstream') -and $Upstream -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw "Invalid upstream repo format: '$Upstream'" }
    if ($PSBoundParameters.ContainsKey('BuildId') -and $BuildId -notmatch '^[0-9]+$') { throw "Invalid BuildId: '$BuildId'" }
}

function Invoke-GhApiJson {
    [CmdletBinding()] param(
        [Parameter(Mandatory, Position = 0)][string]$Endpoint,
        [string]$Method, [System.Collections.IDictionary]$BodyFields
    )
    $ghArgs = [System.Collections.Generic.List[string]]::new()
    if (-not [string]::IsNullOrWhiteSpace($Method)) { $ghArgs.Add('-X'); $ghArgs.Add($Method) }
    $ghArgs.Add($Endpoint)
    if ($null -ne $BodyFields) { foreach ($k in $BodyFields.Keys) { $ghArgs.Add('-f'); $ghArgs.Add("${k}=$($BodyFields[$k])") } }
    $argArr = $ghArgs.ToArray()
    $raw = & gh api @argArr
    if ($LASTEXITCODE -ne 0) { throw "gh api '$Endpoint' failed with exit code $LASTEXITCODE" }
    $joined = $raw -join "`n"
    if ([string]::IsNullOrWhiteSpace($joined)) { return $null }
    return $joined | ConvertFrom-Json
}

function Invoke-GhApiPagedJson {
    [CmdletBinding()] param([Parameter(Mandatory, Position = 0)][string]$Endpoint, [Parameter(Position = 1)][int]$MaxPages = 25)
    $sep = if ($Endpoint.Contains('?')) { '&' } else { '?' }
    $all = [System.Collections.Generic.List[object]]::new()
    for ($page = 1; $page -le $MaxPages; $page++) {
        $batch = Invoke-GhApiJson -Endpoint "${Endpoint}${sep}per_page=100&page=$page"
        if ($null -eq $batch) { break }
        $items = @($batch)
        if ($items.Count -eq 0) { break }
        foreach ($item in $items) { $all.Add($item) }
        if ($items.Count -lt 100) { break }
    }
    return $all.ToArray()
}

function Invoke-AdoGetJson {
    [CmdletBinding()] param([Parameter(Mandatory, Position = 0)][string]$Url, [int]$TimeoutSec = 30)
    for ($a = 1; $a -le 4; $a++) {
        try { return Invoke-RestMethod -Uri $Url -TimeoutSec $TimeoutSec }
        catch { if ($a -eq 4) { throw }; Start-Sleep -Seconds (2 * $a) }
    }
}

function Invoke-AdoGetText {
    [CmdletBinding()] param([Parameter(Mandatory, Position = 0)][string]$Url, [int]$TimeoutSec = 30)
    for ($a = 1; $a -le 3; $a++) {
        try { return [string](Invoke-RestMethod -Uri $Url -TimeoutSec $TimeoutSec) }
        catch { if ($a -eq 3) { return '' }; Start-Sleep -Seconds (2 * $a) }
    }
}

function Get-MaestroUpstreamFromTitle {
    [CmdletBinding()] param([Parameter(Mandatory, Position = 0)][string]$Title)
    if ($Title -match 'Source code updates from ([^\s]+)') { return $Matches[1].ToLowerInvariant() }
    if ($Title -match 'Update dependencies from ([^\s,]+)') { return $Matches[1].ToLowerInvariant() }
    return 'unknown'
}

function Get-MaestroAllowedDeps {
    [CmdletBinding()] param([Parameter(Mandatory)][string]$BranchesConfigPath, [Parameter(Mandatory)][string]$BaseRef)
    $cfg = Get-Content -LiteralPath $BranchesConfigPath -Raw | ConvertFrom-Json
    $branches = Get-Prop $cfg 'branches'
    $prop = if ($null -ne $branches) { $branches.PSObject.Properties[$BaseRef] } else { $null }
    if ($null -eq $prop) { return [pscustomobject]@{ is_active = $false; allowed_deps = [string[]]@() } }
    $val = $prop.Value
    if ($null -eq $val) {
        $defs = Get-Prop $cfg 'defaultVsAllowedDeps'
        return [pscustomobject]@{ is_active = $true; allowed_deps = if ($null -ne $defs) { [string[]]@($defs) } else { [string[]]@() } }
    }
    if ($val -is [System.Collections.IEnumerable] -and $val -isnot [string]) {
        return [pscustomobject]@{ is_active = $true; allowed_deps = [string[]]@($val) }
    }
    $ok = ((Get-Prop $val 'status') -eq 'active'); $ld = Get-Prop $val 'allowedAutoDeps'
    return [pscustomobject]@{ is_active = $ok; allowed_deps = if ($ok -and $null -ne $ld) { [string[]]@($ld) } else { [string[]]@() } }
}

function Get-MaestroBranchProvenance {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$HeadRef, [Parameter(Mandatory)][string]$ExpectedHeadSha,
        [string]$FixerActorLogin = 'msbuild-maestro-fixer[bot]', [int]$MaxPages = 10
    )
    function New-Prov([string]$S, [string]$R, $A = @(), $F = @(), $L = $null) {
        [pscustomobject]@{ status = $S; reason = $R; actors = @($A); fixer_shas = @($F); last_actor = $L }
    }
    Test-MaestroInputFormat -Repository $Repository -HeadRef $HeadRef -Sha $ExpectedHeadSha
    $refParam = [System.Uri]::EscapeDataString("refs/heads/$HeadRef")
    $allEvents = [System.Collections.Generic.List[object]]::new()
    foreach ($ev in @(Invoke-GhApiPagedJson -Endpoint "repos/$Repository/activity?ref=$refParam" -MaxPages $MaxPages)) { $allEvents.Add($ev) }
    if ($allEvents.Count -eq 0) { return New-Prov 'api_lag' "Activity API returned 0 events for refs/heads/$HeadRef" }

    # Activity API returns newest-first; materialize as [object[]] via ToArray() before reversing and start from LAST branch_creation.
    $chronological = $allEvents.ToArray()
    [Array]::Reverse($chronological)
    $lastIdx = -1
    for ($i = $chronological.Count - 1; $i -ge 0; $i--) { if ($chronological[$i].activity_type -eq 'branch_creation') { $lastIdx = $i; break } }
    if ($lastIdx -lt 0) {
        return New-Prov 'truncated' "Activity history for refs/heads/$HeadRef does not include branch_creation (fail closed)" `
            @($chronological | ForEach-Object { $_.actor.login } | Select-Object -Unique) @() $chronological[-1].actor.login
    }

    $chain = @($chronological[$lastIdx..($chronological.Count - 1)])
    $actors = @($chain | ForEach-Object { $_.actor.login } | Select-Object -Unique)
    $lastActor = $chain[-1].actor.login
    $prevAfter = $chain[0].after
    for ($i = 1; $i -lt $chain.Count; $i++) {
        $ev = $chain[$i]
        if ($ev.activity_type -notin @('push', 'force_push', 'branch_creation')) { return New-Prov 'truncated' "Unexpected activity_type '$($ev.activity_type)' in chain" $actors @() $lastActor }
        if ($ev.before -ne $prevAfter) { return New-Prov 'truncated' "Broken activity chain at event $($ev.id): expected before=$prevAfter, got $($ev.before)" $actors @() $lastActor }
        $prevAfter = $ev.after
    }

    $fixerShas = @($chain | Where-Object { $_.actor.login -eq $FixerActorLogin } | ForEach-Object { $_.after })
    if ($prevAfter -ne $ExpectedHeadSha) { return New-Prov 'api_lag' "Activity chain ends at $prevAfter, expected $ExpectedHeadSha (API lag or stale SHA)" $actors $fixerShas $lastActor }
    $nonMaestro = @($actors | Where-Object { $_ -ne 'dotnet-maestro[bot]' })
    if ($nonMaestro.Count -eq 0) { return New-Prov 'pure_maestro' 'All ref updates since branch_creation were performed by dotnet-maestro[bot]' $actors @() $lastActor }
    $unauth = @($nonMaestro | Where-Object { $_ -ne $FixerActorLogin })
    if ($unauth.Count -eq 0 -and $fixerShas.Count -gt 0) { return New-Prov 'ai_modified' "Ref updates limited to dotnet-maestro[bot] and $FixerActorLogin" $actors $fixerShas $lastActor }
    return New-Prov 'human_owned' "Non-automation actor(s) pushed to branch: $($unauth -join ', ')" $actors $fixerShas $lastActor
}

function Get-MaestroBlockingLabels { [CmdletBinding()] param(); return @($script:BlockingLabels) }

function Get-MaestroLatestReviews {
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$PrNumber, [int]$MaxPages = 25)
    $allLatest = @{}; $maintLatest = @{}
    foreach ($r in @(Invoke-GhApiPagedJson -Endpoint "repos/$Repository/pulls/$PrNumber/reviews" -MaxPages $MaxPages)) {
        $st = [string](Get-Prop $r 'state')
        if ($st -notin @('APPROVED', 'CHANGES_REQUESTED', 'DISMISSED')) { continue }
        $login = [string](Get-Prop (Get-Prop $r 'user') 'login')
        if ([string]::IsNullOrWhiteSpace($login)) { continue }
        $allLatest[$login] = $st
        if ((Get-Prop $r 'author_association') -in @('MEMBER', 'OWNER', 'COLLABORATOR')) { $maintLatest[$login] = $st }
    }
    $blocking = [string[]]@($allLatest.GetEnumerator() | Where-Object { $_.Value -eq 'CHANGES_REQUESTED' } | ForEach-Object { $_.Key })
    return [pscustomobject]@{
        has_changes_requested = ($blocking.Count -gt 0); blocking_reviewers = $blocking
        maintainer_approvals  = @($maintLatest.Values | Where-Object { $_ -eq 'APPROVED' }).Count
        all_latest = $allLatest; maintainer_latest = $maintLatest
    }
}

function Get-MaestroAllCheckRuns {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$HeadSha,
        [string]$CheckName = '', [int]$MaxPages = 10
    )
    $qName = if (-not [string]::IsNullOrWhiteSpace($CheckName)) { "check_name=$([System.Uri]::EscapeDataString($CheckName))&" } else { '' }
    $all = [System.Collections.Generic.List[object]]::new()
    for ($page = 1; $page -le $MaxPages; $page++) {
        $resp = Invoke-GhApiJson -Endpoint "repos/$Repository/commits/$HeadSha/check-runs?${qName}filter=all&per_page=100&page=$page"
        $batch = @(Get-Prop $resp 'check_runs' | Where-Object { $null -ne $_ })
        if ($batch.Count -eq 0) { break }
        foreach ($cr in $batch) { $all.Add($cr) }
        if ($batch.Count -lt 100) { break }
    }
    return $all.ToArray()
}

function Get-MaestroLatestCheckRun {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$HeadSha,
        [string]$CheckName = 'msbuild-pr', [int]$AzdoAppId = 9426, [switch]$AnyApp
    )
    return @(Get-MaestroAllCheckRuns -Repository $Repository -HeadSha $HeadSha -CheckName $CheckName) | Where-Object {
        $app = Get-Prop $_ 'app'
        $_.name -eq $CheckName -and ($AnyApp -or ((Get-Prop $app 'slug') -eq 'azure-pipelines' -or (Get-Prop $app 'id') -eq $AzdoAppId))
    } | Sort-Object { [long](Get-Prop $_ 'id') } -Descending | Select-Object -First 1
}

function Test-AzdoBuildFreshness {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$BuildId, [Parameter(Mandatory)][string]$ExpectedHeadSha,
        [AllowEmptyString()][AllowNull()][string]$ExpectedMergeCommitSha,
        [int]$AdoDefinitionId = 75, [string]$PrNumber = '', [switch]$SkipPrBranchCheck
    )
    Test-MaestroInputFormat -BuildId $BuildId -Sha $ExpectedHeadSha
    $build = Invoke-AdoGetJson -Url "$script:AdoApiBase/build/builds/${BuildId}?api-version=7.1"
    if ($null -eq $build) { throw "Could not retrieve AzDO build $BuildId" }
    $defId = Get-Prop (Get-Prop $build 'definition') 'id'
    if ($null -eq $defId -or [int]$defId -ne $AdoDefinitionId) { throw "AzDO build $BuildId belongs to definition $defId, expected $AdoDefinitionId" }
    if (-not [string]::IsNullOrWhiteSpace($PrNumber) -and -not $SkipPrBranchCheck) {
        $sb = [string](Get-Prop $build 'sourceBranch')
        if ($sb -ne "refs/pull/$PrNumber/merge") { throw "AzDO build $BuildId sourceBranch '$sb' does not match PR #$PrNumber" }
    }
    $srcSha = [string](Get-Prop (Get-Prop $build 'triggerInfo') 'pr.sourceSha')
    if ([string]::IsNullOrWhiteSpace($srcSha) -or $srcSha -ne $ExpectedHeadSha) {
        throw "AzDO build $BuildId pr.sourceSha='$srcSha' does not match expected head '$ExpectedHeadSha' (fail closed)"
    }
    $mergeSha = [string](Get-Prop $build 'sourceVersion')
    if ([string]::IsNullOrWhiteSpace($ExpectedMergeCommitSha) -or [string]::IsNullOrWhiteSpace($mergeSha)) {
        throw "PR merge_commit_sha or AzDO build $BuildId sourceVersion unavailable; base freshness cannot be verified (fail closed)"
    }
    if ($mergeSha -ne $ExpectedMergeCommitSha) { throw "AzDO build $BuildId sourceVersion '$mergeSha' != PR merge_commit_sha '$ExpectedMergeCommitSha' (base advanced)" }
    return $build
}

function Assert-MaestroPrEligible {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$PrNumber,
        [Parameter(Mandatory)][string]$ExpectedSha, [Parameter(Mandatory)][string]$HeadRef, [Parameter(Mandatory)][string]$BaseRef,
        [string]$MaestroBaseSha = '', [string]$Upstream = '', [string]$FixerActorLogin = 'msbuild-maestro-fixer[bot]', [switch]$ForkTestMode
    )
    Test-MaestroInputFormat -Repository $Repository -PrNumber $PrNumber -Sha $ExpectedSha -HeadRef $HeadRef -BaseRef $BaseRef
    if (-not [string]::IsNullOrWhiteSpace($MaestroBaseSha)) { Test-MaestroInputFormat -Repository $Repository -Sha $MaestroBaseSha }
    if (-not [string]::IsNullOrWhiteSpace($Upstream)) { Test-MaestroInputFormat -Repository $Repository -Upstream $Upstream }

    $pr = Invoke-GhApiJson -Endpoint "repos/$Repository/pulls/$PrNumber"
    if ($null -eq $pr) { throw "Could not retrieve PR #$PrNumber from $Repository" }
    if ($pr.state -ne 'open') { throw "PR #$PrNumber is not open (state=$($pr.state))" }
    if ($pr.draft -eq $true -and -not $ForkTestMode) { throw "PR #$PrNumber is a draft" }
    $headRepo = [string](Get-Prop (Get-Prop $pr.head 'repo') 'full_name')
    if ($headRepo -ne $Repository) { throw "PR #$PrNumber head repo is '$headRepo', expected same-repo '$Repository'" }
    if ($pr.head.ref -ne $HeadRef) { throw "PR #$PrNumber head.ref mismatch: live='$($pr.head.ref)' vs input='$HeadRef'" }
    if ($pr.base.ref -ne $BaseRef) { throw "PR #$PrNumber base.ref mismatch: live='$($pr.base.ref)' vs input='$BaseRef'" }
    if ($pr.head.sha -ne $ExpectedSha) { throw "PR #$PrNumber head.sha moved: live='$($pr.head.sha)' vs expected='$ExpectedSha'" }
    $blocking = @($pr.labels | ForEach-Object { $_.name } | Where-Object { $_ -in $script:BlockingLabels })
    if ($blocking.Count -gt 0) { throw "PR #$PrNumber has blocking label(s): $($blocking -join ', ')" }

    if ($ForkTestMode) {
        return [pscustomobject]@{ pr = $pr; provenance = [pscustomobject]@{ status = 'pure_maestro'; reason = 'ForkTestMode'; actors = @($pr.user.login); fixer_shas = @(); last_actor = $pr.user.login } }
    }
    if ($pr.user.login -ne 'dotnet-maestro[bot]') { throw "PR #$PrNumber author is '$($pr.user.login)', expected 'dotnet-maestro[bot]'" }
    if ($pr.title -notmatch '^\[.+\] (Update dependencies from |Source code updates from dotnet/dotnet)') { throw "PR #$PrNumber title does not match Maestro pattern: '$($pr.title)'" }
    if (-not [string]::IsNullOrWhiteSpace($Upstream) -and (Get-MaestroUpstreamFromTitle -Title $pr.title) -ne $Upstream.ToLowerInvariant()) {
        throw "PR #$PrNumber upstream mismatch: live='$(Get-MaestroUpstreamFromTitle -Title $pr.title)' vs input='$Upstream'"
    }
    $reviews = Get-MaestroLatestReviews -Repository $Repository -PrNumber $PrNumber
    if ($reviews.has_changes_requested) { throw "PR #$PrNumber has active CHANGES_REQUESTED from: $($reviews.blocking_reviewers -join ', ')" }
    $prov = Get-MaestroBranchProvenance -Repository $Repository -HeadRef $HeadRef -ExpectedHeadSha $ExpectedSha -FixerActorLogin $FixerActorLogin
    if ($prov.status -notin @('pure_maestro', 'ai_modified')) { throw "PR #$PrNumber provenance is '$($prov.status)' ($($prov.reason)); requires pure_maestro or ai_modified" }
    return [pscustomobject]@{ pr = $pr; provenance = $prov }
}

function Format-MaestroStructuredComment {
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Message, [Parameter(Mandatory)][object]$Data)
    $json = $Data | ConvertTo-Json -Depth 6 -Compress
    return "$Message`n`n<details><summary>Structured data</summary>`n`n``````json`n$json`n```````n`n</details>"
}

function Publish-MaestroComment {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$PrNumber,
        [Parameter(Mandatory)][string]$Message, [Parameter(Mandatory)][object]$Data, [switch]$ShadowMode
    )
    $body = Format-MaestroStructuredComment -Message $Message -Data $Data
    if ($ShadowMode) { Write-Host "[SHADOW] Would comment on PR #$PrNumber`n$body"; return $null }
    return Invoke-GhApiJson -Method POST -Endpoint "repos/$Repository/issues/$PrNumber/comments" -BodyFields @{ body = $body }
}

function Get-MaestroCommentJson {
    [CmdletBinding()] param([Parameter(Mandatory, Position = 0)][AllowNull()][object]$Comment, [Parameter(Position = 1)][string]$RequiredKey = '')
    $body = [string](Get-Prop $Comment 'body')
    if ([string]::IsNullOrWhiteSpace($body)) { return $null }
    $jsonMatches = [regex]::Matches($body, '```json\s*(\{[\s\S]*?\})\s*```')
    for ($i = $jsonMatches.Count - 1; $i -ge 0; $i--) {
        try {
            $obj = $jsonMatches[$i].Groups[1].Value | ConvertFrom-Json
            if ($null -ne $obj -and ([string]::IsNullOrWhiteSpace($RequiredKey) -or $null -ne $obj.PSObject.Properties[$RequiredKey])) { return $obj }
        } catch {}
    }
    return $null
}

function Invoke-MaestroClaimedRerequest {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$PrNumber, [Parameter(Mandatory)][long]$SuiteId,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Metadata, [Parameter(Mandatory)][string]$ClaimMessage,
        [Parameter(Mandatory)][string]$ConfirmedMessage, [switch]$ShadowMode
    )
    if ($ShadowMode) { Write-Host "[SHADOW] Would claim and rerequest check suite $SuiteId on PR #$PrNumber"; return }
    # Persist durable per-SHA claim BEFORE POST /rerequest (fail closed so crashes cannot double-retry).
    $data = [ordered]@{}
    foreach ($k in $Metadata.Keys) { $data[$k] = $Metadata[$k] }
    $data['status'] = 'claimed'
    $created = Publish-MaestroComment -Repository $Repository -PrNumber $PrNumber -Message $ClaimMessage -Data $data
    if ($null -eq $created -or $null -eq (Get-Prop $created 'id')) { throw "Failed to create durable rerequest claim comment on PR #$PrNumber" }
    [void](Invoke-GhApiJson -Method POST -Endpoint "repos/$Repository/check-suites/$SuiteId/rerequest")
    $data['status'] = 'confirmed'
    $okBody = Format-MaestroStructuredComment -Message $ConfirmedMessage -Data $data
    [void](Invoke-GhApiJson -Method PATCH -Endpoint "repos/$Repository/issues/comments/$($created.id)" -BodyFields @{ body = $okBody })
}

function Invoke-BoundedDownload {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Url, [Parameter(Mandatory)][string]$OutFile,
        [long]$MaxBytes = 268435456, [int]$TimeoutSec = 180, [int]$Retries = 3
    )
    $curl = if (Get-Command curl.exe -ErrorAction SilentlyContinue) { 'curl.exe' } else { 'curl' }
    if (Test-Path -LiteralPath $OutFile) { Remove-Item -LiteralPath $OutFile -Force }
    $prev = $PSNativeCommandUseErrorActionPreference; $PSNativeCommandUseErrorActionPreference = $false
    try { & $curl -sSL --fail --retry $Retries --retry-delay 2 --max-time $TimeoutSec --max-filesize $MaxBytes -o $OutFile $Url 2>$null; $rc = $LASTEXITCODE }
    finally { $PSNativeCommandUseErrorActionPreference = $prev }
    if ($rc -ne 0 -or -not (Test-Path -LiteralPath $OutFile)) { return $false }
    $len = (Get-Item -LiteralPath $OutFile).Length
    return ($len -gt 0 -and $len -lt $MaxBytes)
}

function Test-SafeZipBounds {
    [CmdletBinding()] param([Parameter(Mandatory)][string]$ZipPath, [int]$MaxEntries = 2048, [long]$MaxUncompressedBytes = 536870912)
    [long]$total = 0
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        if ($zip.Entries.Count -gt $MaxEntries) { throw "ZIP entry count $($zip.Entries.Count) exceeds cap $MaxEntries" }
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName -replace '\\', '/'
            if ([string]::IsNullOrWhiteSpace($name) -or $name.Contains("`0") -or $name.StartsWith('/') -or $name -match '^[A-Za-z]:' -or (($name -split '/') -contains '..')) {
                throw "Suspicious ZIP entry path rejected: '$name'"
            }
            if ($entry.Length -lt 0 -or ($total + $entry.Length) -gt $MaxUncompressedBytes) { throw "Uncompressed ZIP size exceeds cap $MaxUncompressedBytes" }
            $total += $entry.Length
        }
    } finally { $zip.Dispose() }
    return $total
}

function Copy-BoundedStream {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][System.IO.Stream]$InputStream, [Parameter(Mandatory)][System.IO.Stream]$OutputStream,
        [Parameter(Mandatory)][long]$MaxBytes
    )
    $buf = [byte[]]::new(1048576); [long]$total = 0
    while (($n = $InputStream.Read($buf, 0, $buf.Length)) -gt 0) {
        $total += $n
        if ($total -gt $MaxBytes) { throw "Decompressed stream exceeded limit of $MaxBytes bytes" }
        $OutputStream.Write($buf, 0, $n)
    }
}

function Read-BoundedTrxFailedTests {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$ZipPath, [int]$MaxEntries = 2048,
        [long]$MaxSingleTrxBytes = 62914560, [long]$MaxTotalUncompressedBytes = 536870912,
        [switch]$IncludeDetails, [int]$MaxDetailEntries = 20
    )
    [void](Test-SafeZipBounds -ZipPath $ZipPath -MaxEntries $MaxEntries -MaxUncompressedBytes $MaxTotalUncompressedBytes)
    $found = [System.Collections.Generic.HashSet[string]]::new()
    $details = [System.Collections.Generic.List[object]]::new()
    $settings = [System.Xml.XmlReaderSettings]@{ DtdProcessing = 'Prohibit'; XmlResolver = $null; MaxCharactersInDocument = $MaxSingleTrxBytes; MaxCharactersFromEntities = 0 }
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName -replace '\\', '/'
            if (-not $name.EndsWith('.trx', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
            if ($entry.Length -gt $MaxSingleTrxBytes) { throw "TRX entry '$name' uncompressed size $($entry.Length) exceeds limit $MaxSingleTrxBytes" }
            $stream = $entry.Open()
            try {
                $reader = [System.Xml.XmlReader]::Create($stream, $settings)
                try {
                    while ($reader.Read()) {
                        if ($reader.NodeType -eq [System.Xml.XmlNodeType]::Element -and $reader.LocalName -eq 'UnitTestResult' -and $reader.GetAttribute('outcome') -eq 'Failed') {
                            $tn = [string]$reader.GetAttribute('testName')
                            if ([string]::IsNullOrWhiteSpace($tn)) { continue }
                            $added = $found.Add($tn)
                            if ($IncludeDetails -and $added -and $details.Count -lt $MaxDetailEntries) {
                                $msg = ''; $stack = ''; $stdout = ''
                                if (-not $reader.IsEmptyElement) {
                                    $sub = $reader.ReadSubtree()
                                    try {
                                        $cur = ''
                                        while ($sub.Read()) {
                                            if ($sub.NodeType -eq [System.Xml.XmlNodeType]::Element) {
                                                $cur = if ($sub.IsEmptyElement) { '' } else { $sub.LocalName }
                                            } elseif ($sub.NodeType -eq [System.Xml.XmlNodeType]::EndElement) {
                                                $cur = ''
                                            } elseif ($sub.NodeType -in @([System.Xml.XmlNodeType]::Text, [System.Xml.XmlNodeType]::CDATA, [System.Xml.XmlNodeType]::SignificantWhitespace)) {
                                                if ($cur -eq 'Message' -and $msg.Length -lt 1600) { $msg += $sub.Value }
                                                elseif ($cur -eq 'StackTrace' -and $stack.Length -lt 2100) { $stack += $sub.Value }
                                                elseif ($cur -eq 'StdOut' -and $stdout.Length -lt 4000) { $stdout += $sub.Value }
                                            }
                                        }
                                    } finally { $sub.Dispose() }
                                }
                                if ($msg.Length -gt 1500) { $msg = $msg.Substring(0, 1500) + '...' }
                                if ($stack.Length -gt 2000) { $stack = $stack.Substring(0, 2000) + '...' }
                                if ($stdout.Length -gt 1000) { $stdout = '...' + $stdout.Substring($stdout.Length - 1000) }
                                $details.Add([ordered]@{ test = $tn; message = $msg; stack_trace = $stack; stdout_tail = $stdout })
                            }
                        }
                    }
                } finally { $reader.Dispose() }
            } finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
    if ($IncludeDetails) { return $details.ToArray() }
    return @($found)
}

function Get-NormalizedErrorHash {
    [CmdletBinding()] param([AllowEmptyCollection()][string[]]$Signatures = @())
    $norm = [System.Collections.Generic.HashSet[string]]::new()
    foreach ($sig in $Signatures) {
        if ([string]::IsNullOrWhiteSpace($sig)) { continue }
        $s = $sig.Trim() -replace '(?i)[A-Z]:\\a\\_work\\\d+\\s\\', '<REPO>/' -replace '/__w/\d+/s/', '<REPO>/' -replace '/Users/runner/work/\d+/s/', '<REPO>/' -replace '\\', '/'
        $s = $s -replace '\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(\.\d+)?Z?', '<TS>' -replace 'buildId=\d+', 'buildId=<ID>' -replace '\(\d+,\d+\)', '(<L>,<C>)' -replace '0x[0-9a-fA-F]+', '<HEX>'
        $s = $s -replace '\b\d+\.\d+\.\d+-[A-Za-z0-9.-]+\b', '<PREVER>' -replace '\b\d+\.\d+\.\d+(\.\d+)?\b', '<VER>' -replace '\s+', ' '
        if ($s.Length -gt 240) { $s = $s.Substring(0, 240) }
        [void]$norm.Add($s.ToLowerInvariant())
    }
    $sorted = @($norm | Sort-Object)
    $payload = if ($sorted.Count -gt 0) { $sorted -join "`n" } else { 'unknown-failure' }
    return ([System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($payload)))).ToLowerInvariant().Substring(0, 12)
}

function Test-HasUnresolvedVerdictForSha {
    [CmdletBinding()] param(
        [AllowEmptyCollection()][object[]]$Comments = @(), [Parameter(Mandatory)][string]$HeadSha,
        [string]$Repository = 'dotnet/msbuild', [string]$BaseRef = '', [object]$CurrentMsPr = $null,
        [switch]$HoldOnly, [scriptblock]$IssueStateResolver = $null, [scriptblock]$LockdownActiveResolver = $null
    )
    $verdictComments = @($Comments | Where-Object {
        (Get-Prop (Get-Prop $_ 'user') 'login') -eq 'github-actions[bot]' -and
        [string](Get-Prop $_ 'body') -match '"verdict"\s*:\s*"(CLEAR|HOLD)"' -and [string](Get-Prop $_ 'body') -match [regex]::Escape($HeadSha)
    })
    if ($verdictComments.Count -eq 0) { return $false }

    $latest = $verdictComments[-1]
    $d = Get-MaestroCommentJson -Comment $latest -RequiredKey 'verdict'
    if ($null -eq $d) { return $true }
    if ($d.verdict -eq 'CLEAR') { return (-not $HoldOnly) }

    $holdType = [string](Get-Prop $d 'hold_type')
    $ciCompleted = [string](Get-Prop $CurrentMsPr 'completed_at'); $commentCreated = [string](Get-Prop $latest 'created_at')
    if ($d.verdict -eq 'HOLD' -and $holdType -eq 'stale_base' -and -not [string]::IsNullOrWhiteSpace($ciCompleted) -and -not [string]::IsNullOrWhiteSpace($commentCreated)) {
        if (([DateTime]$ciCompleted).ToUniversalTime() -gt ([DateTime]$commentCreated).ToUniversalTime()) { return $false }
    }
    if ($d.verdict -eq 'HOLD' -and $holdType -eq 'lockdown' -and $BaseRef -eq 'main') {
        try {
            $locked = if ($null -ne $LockdownActiveResolver) { [bool](& $LockdownActiveResolver) }
            else { $null -ne (@(Invoke-GhApiJson "repos/$Repository/rulesets") | Where-Object { $_.id -eq 233430 -and $_.enforcement -eq 'active' } | Select-Object -First 1) }
            if (-not $locked) { return $false }
        } catch {}
    }
    $rawRefs = Get-Prop $d 'blocking_refs'
    if ($d.verdict -eq 'HOLD' -and $holdType -eq 'incoming_pr' -and $null -ne $rawRefs) {
        $refs = @($rawRefs | Where-Object { $_ -match '^([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)#([0-9]+)$' })
        if ($refs.Count -gt 0) {
            $allClosed = $true
            foreach ($ref in $refs) {
                $null = $ref -match '^([^#]+)#([0-9]+)$'
                $state = if ($null -ne $IssueStateResolver) { & $IssueStateResolver $Matches[1] $Matches[2] } else { (Invoke-GhApiJson "repos/$($Matches[1])/issues/$($Matches[2])").state }
                if ($state -eq 'open') { $allClosed = $false; break }
            }
            if ($allClosed) { return $false }
        }
    }
    return $true
}

function ConvertTo-MaestroSemVer([string]$Value) {
    $sv = $null
    if ([semver]::TryParse($Value, [ref]$sv)) { return $sv }
    $norm = $Value -replace '^(\d+\.\d+\.\d+)\.\d+', '$1'
    $dash = $norm.IndexOf('-')
    if ($dash -gt 0) {
        $pre = ($norm.Substring($dash + 1) -split '\.') | ForEach-Object { if ($_ -match '^0+\d+$') { $_.TrimStart('0').PadLeft(1, '0') } else { $_ } }
        $norm = $norm.Substring(0, $dash + 1) + ($pre -join '.')
    }
    if ([semver]::TryParse($norm, [ref]$sv)) { return $sv }
    return $null
}

function Get-ManifestVersionIssues {
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Filename, [string]$OldContent = '', [string]$NewContent = '', [string]$Patch = '')
    function Read-Map([string]$File, [string]$Text) {
        $map = @{}
        if ($File -eq 'eng/Version.Details.xml') {
            [xml]$doc = $Text
            foreach ($n in @($doc.SelectNodes('//Dependency[@Name and @Version]'))) { $map[$n.GetAttribute('Name')] = $n.GetAttribute('Version') }
        } elseif ($File -eq 'global.json') {
            $j = $Text | ConvertFrom-Json
            foreach ($p in @(@('tools.dotnet', (Get-Prop (Get-Prop $j 'tools') 'dotnet')), @('sdk.version', (Get-Prop (Get-Prop $j 'sdk') 'version')), @('Microsoft.DotNet.Arcade.Sdk', (Get-Prop (Get-Prop $j 'msbuild-sdks') 'Microsoft.DotNet.Arcade.Sdk')))) {
                if (-not [string]::IsNullOrWhiteSpace([string]$p[1])) { $map[$p[0]] = [string]$p[1] }
            }
        }
        return $map
    }
    $issues = [System.Collections.Generic.List[string]]::new()
    $oldMap = @{}; $newMap = @{}; $fromPatch = $false
    if (-not [string]::IsNullOrWhiteSpace($OldContent) -and -not [string]::IsNullOrWhiteSpace($NewContent)) {
        $oldMap = Read-Map $Filename $OldContent; $newMap = Read-Map $Filename $NewContent
    } elseif (-not [string]::IsNullOrWhiteSpace($Patch)) {
        $fromPatch = $true
        $verRx = '(?<ver>\d+\.\d+\.\d+(?:\.\d+)?(?:-[A-Za-z0-9.-]+)?)'
        $pat = if ($Filename -eq 'eng/Version.Details.xml') { "(?m)^(?<sign>[-+])[^\n]*Name=`"(?<key>[^`"]+)`"[^\n]*Version=`"$verRx`"" }
               else { "(?m)^(?<sign>[-+])[^\n]*`"(?<key>version|dotnet|Microsoft\.DotNet\.Arcade\.Sdk)`"\s*:\s*`"$verRx`"" }
        foreach ($m in [regex]::Matches($Patch, $pat)) {
            if ($m.Groups['sign'].Value -eq '-') { $oldMap[$m.Groups['key'].Value] = $m.Groups['ver'].Value } else { $newMap[$m.Groups['key'].Value] = $m.Groups['ver'].Value }
        }
    } else { return @() }

    foreach ($k in $oldMap.Keys) {
        if (-not $newMap.ContainsKey($k)) { continue }
        $oVer = $oldMap[$k]; $nVer = $newMap[$k]
        if ($oVer -eq $nVer) { continue }
        $oSv = ConvertTo-MaestroSemVer $oVer; $nSv = ConvertTo-MaestroSemVer $nVer
        if ($null -eq $oSv -or $null -eq $nSv) { $issues.Add("Unparseable version change for '$k' in ${Filename}: $oVer -> $nVer (fail closed)") }
        elseif ($nSv.Major -gt $oSv.Major) { $issues.Add("Major version jump for '$k' in ${Filename}: $oVer -> $nVer") }
        elseif ($nSv -lt $oSv) { $issues.Add("Version downgrade for '$k' in ${Filename}: $oVer -> $nVer") }
        elseif ($nSv -eq $oSv -and $oVer -match '^\d+\.\d+\.\d+\.(\d+)$') {
            $o4 = [long]$Matches[1]
            if ($nVer -match '^\d+\.\d+\.\d+\.(\d+)$' -and [long]$Matches[1] -lt $o4) { $issues.Add("Version downgrade for '$k' in ${Filename}: $oVer -> $nVer") }
        }
    }
    if ($fromPatch) {
        $rawRem = @([regex]::Matches($Patch, '(?m)^-[^\n]*(?:Version="|"(?:version|dotnet|Microsoft\.DotNet\.Arcade\.Sdk)":\s*")\d+\.\d+\.\d+')).Count
        $rawAdd = @([regex]::Matches($Patch, '(?m)^\+[^\n]*(?:Version="|"(?:version|dotnet|Microsoft\.DotNet\.Arcade\.Sdk)":\s*")\d+\.\d+\.\d+')).Count
        if (($rawRem -gt $oldMap.Count -or $rawAdd -gt $newMap.Count) -and $issues.Count -eq 0) { $issues.Add("Unpairable version diff in $Filename (fail closed)") }
    }
    return $issues.ToArray()
}

function Get-MaestroLegTokens {
    [CmdletBinding()] param([Parameter(Mandatory, Position = 0)][string]$Name)
    $n = ([regex]::Replace($Name, '(?<=[a-z0-9])(?=[A-Z])', ' ')).ToLowerInvariant() -replace '[^a-z0-9]+', ' '
    return @($n -split '\s+' | ForEach-Object { if ($_ -eq 'mac') { 'macos' } else { $_ } } |
        Where-Object { $_ -in @('windows', 'linux', 'macos', 'core', 'full', 'release', 'multithreaded', 'source', 'build') } | Select-Object -Unique)
}

function Test-JobFlakyOrInfraClassification {
    [CmdletBinding()] param([Parameter(Mandatory)][object]$Job, [AllowEmptyCollection()][object[]]$JobTasks = @(), [string[]]$Patterns = $script:InfraPatterns)
    function Get-Errs([object]$Rec) {
        $iss = Get-Prop $Rec 'issues'
        if ($null -eq $iss) { return @() }
        return @($iss | Where-Object { (Get-Prop $_ 'type') -eq 'error' -and -not [string]::IsNullOrWhiteSpace([string](Get-Prop $_ 'message')) } | ForEach-Object { [string](Get-Prop $_ 'message') })
    }
    function Test-Infra([string]$Msg) { foreach ($p in $Patterns) { if ($Msg -match $p) { return $true } }; return $false }

    $jobErrs = @(Get-Errs $Job); $jobInfra = @($jobErrs | Where-Object { Test-Infra $_ })
    $jobNonInfra = @($jobErrs | Where-Object { -not (Test-Infra $_) -and $_ -notmatch '(?i)^The job .* failed\.?$|^One or more tasks failed' })
    $failedTasks = @($JobTasks | Where-Object {
        $res = Get-Prop $_ 'result'
        (Get-Prop $_ 'type') -eq 'Task' -and ($res -in @('failed', 'canceled', 'abandoned') -or ($res -eq 'succeededWithIssues' -and @(Get-Errs $_).Count -gt 0))
    })

    $allTasksInfra = $true; $anyTaskInfra = $false; $matchedInfra = if ($jobInfra.Count -gt 0) { $jobInfra[0] } else { $null }
    $testTasks = [System.Collections.Generic.List[string]]::new(); $unexplained = [System.Collections.Generic.List[string]]::new()
    foreach ($t in $failedTasks) {
        $tName = [string](Get-Prop $t 'name'); $tErrs = @(Get-Errs $t)
        $tInfra = @($tErrs | Where-Object { Test-Infra $_ }); $tNonInfra = @($tErrs | Where-Object { -not (Test-Infra $_) })
        if (($tInfra.Count -gt 0 -and $tNonInfra.Count -eq 0) -or ($tErrs.Count -eq 0 -and $jobInfra.Count -gt 0)) {
            $anyTaskInfra = $true; if ($null -eq $matchedInfra -and $tInfra.Count -gt 0) { $matchedInfra = $tInfra[0] }; continue
        }
        $allTasksInfra = $false
        $isTest = ($tName -match '(?i)^(build(\s*\(|$)|.*test(s|\s|$))') -and ($tName -notmatch '(?i)publish|coverage|upload|artifact|verify|copy|setup|checkout|sign|sbom|policheck|credscan|audit')
        $allExit = (@($tNonInfra | Where-Object { $_ -notmatch '(?i)Tests failed|XUnit|exited with code|Exit code \d+|Process completed with exit code' }).Count -eq 0)
        if ($isTest -and $allExit) { $testTasks.Add($tName) } else { $unexplained.Add($tName) }
    }
    if (($jobInfra.Count -gt 0 -or $anyTaskInfra) -and $jobNonInfra.Count -eq 0 -and $allTasksInfra) { return [pscustomobject]@{ classification = 'transient_infra'; reason = "$($Job.name): $matchedInfra" } }
    if ($jobNonInfra.Count -gt 0) { return [pscustomobject]@{ classification = 'reject'; reason = "Failed job '$($Job.name)' has unexplained job-level error(s): $($jobNonInfra -join '; ')" } }
    if ($unexplained.Count -gt 0) { return [pscustomobject]@{ classification = 'reject'; reason = "Failed job '$($Job.name)' has unexplained non-test failed task(s): $($unexplained -join ', ')" } }
    if ($testTasks.Count -eq 0) { return [pscustomobject]@{ classification = 'reject'; reason = "Failed job '$($Job.name)' has no failed test-runner task and no pure transient infra signature" } }
    return [pscustomobject]@{ classification = 'needs_trx'; reason = "Failed test-runner task(s): $($testTasks -join ', ')" }
}

function Test-MaestroFlakyOnly {
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][object]$FailureBundle)
    function New-Res([bool]$Ok, [string]$K, [string]$R, $M = @()) { [pscustomobject]@{ is_known_flaky_only = $Ok; kind = $K; reason = $R; matched_tests = @($M) } }

    Test-MaestroInputFormat -Repository $Repository
    if ($null -eq $FailureBundle) { return New-Res $false 'no_bundle' 'Failure bundle is null' }
    if ((Get-Prop $FailureBundle 'kind') -eq 'merge_conflict') { return New-Res $false 'merge_conflict' 'Merge conflict cannot be resolved by retry' }
    if ([bool](Get-Prop $FailureBundle 'version_bump_only')) { return New-Res $false 'version_bump' 'Check Version Bump On Release Branches failed' }
    if ([bool](Get-Prop $FailureBundle 'has_build_error')) { return New-Res $false 'build_error' 'Non-test build error detected in AzDO timeline' }

    $failedJobs = @(Get-Prop $FailureBundle 'failed_jobs' | Where-Object { $null -ne $_ })
    if ($failedJobs.Count -eq 0) { return New-Res $false 'no_failed_jobs' 'No failed jobs found in failure bundle' }
    if (@($failedJobs | Where-Object { (Get-Prop $_ 'name') -eq 'Check Version Bump On Release Branches' }).Count -gt 0) {
        return New-Res $false 'version_bump' 'Check Version Bump On Release Branches failed'
    }

    $failedTests = [System.Collections.Generic.HashSet[string]]::new(); $infraReasons = [System.Collections.Generic.List[string]]::new()
    foreach ($j in $failedJobs) {
        $rawJob = Get-Prop $j 'raw_job'
        if ($null -eq $rawJob) { return New-Res $false 'unexplained_job_failure' "Failed job '$(Get-Prop $j 'name')' missing raw_job timeline data (fail closed)" }
        $cls = Test-JobFlakyOrInfraClassification -Job $rawJob -JobTasks @(Get-Prop $j 'raw_tasks' | Where-Object { $null -ne $_ })
        if ($cls.classification -eq 'transient_infra') { $infraReasons.Add($cls.reason); continue }
        if ($cls.classification -eq 'reject') { return New-Res $false 'unexplained_job_failure' "$($cls.reason) (fail closed)" }
        if (-not [bool](Get-Prop $j 'trx_ok')) { return New-Res $false 'trx_unavailable' "Failed job '$(Get-Prop $j 'name')' TRX artifact unavailable or failed to parse (fail closed)" }
        $jTests = @(Get-Prop $j 'failed_tests' | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
        if ($jTests.Count -eq 0) { return New-Res $false 'non_test_job_failure' "Failed job '$(Get-Prop $j 'name')' had 0 failed TRX tests (fail closed)" }
        foreach ($tn in $jTests) { [void]$failedTests.Add([string]$tn) }
    }
    if ($failedTests.Count -eq 0) {
        if ($infraReasons.Count -gt 0) { return New-Res $true 'transient_infra' "All failed job(s) matched transient AzDO infra signatures: $($infraReasons -join '; ')" }
        return New-Res $false 'unknown' 'No failed tests and no transient infra signature'
    }
    if ($failedTests.Count -gt 5) { return New-Res $false 'many_test_failures' "Failed test count ($($failedTests.Count)) exceeds flaky-retry bound (5)" }

    $matched = [System.Collections.Generic.List[object]]::new()
    foreach ($fullName in $failedTests) {
        $method = (($fullName -split '\(')[0] -split '\.')[-1]
        if ($method.Length -lt 6) { return New-Res $false 'ambiguous_test' "Test name '$fullName' too short to match unambiguously" }
        $q = [System.Uri]::EscapeDataString("repo:$Repository is:issue is:open label:flaky-test `"$method`"")
        $hit = @(Get-Prop (Invoke-GhApiJson -Endpoint "search/issues?q=$q&per_page=5") 'items' | Where-Object { $null -ne $_ }) | Select-Object -First 1
        if ($null -eq $hit) { return New-Res $false 'unknown_test_failure' "No open flaky-test issue found for '$method'" }
        $matched.Add([pscustomobject]@{ test = $fullName; issue_number = [int]$hit.number; issue_url = [string]$hit.html_url })
    }
    return New-Res $true 'known_flaky_test' "All $($failedJobs.Count) failed job(s) and $($matched.Count) failed TRX test(s) match open flaky-test issue(s) with zero unexplained failures" $matched.ToArray()
}

function Invoke-MaestroVersionPrefixBump {
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$BaseVersionsPropsPath, [Parameter(Mandatory)][string]$PrVersionsPropsPath,
        [string]$TargetCiYamlPath = '', [switch]$WhatIfBump
    )
    if (-not [string]::IsNullOrWhiteSpace($TargetCiYamlPath)) {
        if (-not (Test-Path -LiteralPath $TargetCiYamlPath)) { throw "Target CI YAML not found: '$TargetCiYamlPath'" }
        if ((Get-Content -LiteralPath $TargetCiYamlPath -Raw) -notmatch 'CheckVersionBumpOnReleaseBranches') {
            return [pscustomobject]@{ action = 'noop'; reason = 'Target branch .vsts-dotnet-ci.yml does not define CheckVersionBumpOnReleaseBranches' }
        }
    }
    $baseContent = Get-Content -LiteralPath $BaseVersionsPropsPath -Raw; $prContent = Get-Content -LiteralPath $PrVersionsPropsPath -Raw
    [xml]$prXml = $prContent
    $kindNode = $prXml.SelectSingleNode('//DotNetFinalVersionKind')
    if ($null -eq $kindNode -or $kindNode.InnerText.Trim() -ne 'release') { return [pscustomobject]@{ action = 'noop'; reason = 'DotNetFinalVersionKind is not release; no bump needed' } }
    $vpRegex = [regex]'<VersionPrefix>(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)</VersionPrefix>'
    $bm = $vpRegex.Match($baseContent); $pm = $vpRegex.Match($prContent)
    if (-not $bm.Success -or -not $pm.Success) { throw 'Could not parse <VersionPrefix>X.Y.Z</VersionPrefix> in eng/Versions.props' }
    $bMaj = [int]$bm.Groups['major'].Value; $bMin = [int]$bm.Groups['minor'].Value; $bPat = [int]$bm.Groups['patch'].Value
    $pMaj = [int]$pm.Groups['major'].Value; $pMin = [int]$pm.Groups['minor'].Value; $pPat = [int]$pm.Groups['patch'].Value
    if ($bMaj -ne $pMaj -or $bMin -ne $pMin) { throw "Major.Minor mismatch between base ($bMaj.$bMin) and PR ($pMaj.$pMin); refusing automated bump" }
    if ($pPat -gt $bPat) {
        return [pscustomobject]@{ action = 'noop'; reason = "PR VersionPrefix ($pMaj.$pMin.$pPat) is already greater than base ($bMaj.$bMin.$bPat)"; old_version = "$bMaj.$bMin.$bPat"; new_version = "$pMaj.$pMin.$pPat" }
    }
    if ($pPat -lt $bPat) {
        return [pscustomobject]@{ action = 'noop'; reason = "PR VersionPrefix ($pMaj.$pMin.$pPat) is behind base ($bMaj.$bMin.$bPat); deferring bump until base is merged"; old_version = "$pMaj.$pMin.$pPat"; new_version = "$bMaj.$bMin.$bPat" }
    }
    $oldVersion = "$pMaj.$pMin.$pPat"; $newVersion = "$pMaj.$pMin.$($bPat + 1)"
    $updated = $vpRegex.Replace($prContent, "<VersionPrefix>$newVersion</VersionPrefix>", 1)
    if (-not $WhatIfBump) { [System.IO.File]::WriteAllText((Resolve-Path -LiteralPath $PrVersionsPropsPath).Path, $updated, [System.Text.UTF8Encoding]::new($false)) }
    return [pscustomobject]@{ action = 'bumped'; old_version = $oldVersion; new_version = $newVersion }
}

Export-ModuleMember -Function @(
    'Test-MaestroInputFormat', 'Invoke-GhApiJson', 'Invoke-GhApiPagedJson', 'Invoke-AdoGetJson', 'Invoke-AdoGetText',
    'Get-MaestroUpstreamFromTitle', 'Get-MaestroAllowedDeps', 'Get-MaestroBranchProvenance', 'Get-MaestroBlockingLabels',
    'Get-MaestroLatestReviews', 'Get-MaestroAllCheckRuns', 'Get-MaestroLatestCheckRun', 'Test-AzdoBuildFreshness', 'Assert-MaestroPrEligible',
    'Format-MaestroStructuredComment', 'Publish-MaestroComment', 'Get-MaestroCommentJson', 'Invoke-MaestroClaimedRerequest',
    'Invoke-BoundedDownload', 'Test-SafeZipBounds', 'Copy-BoundedStream', 'Read-BoundedTrxFailedTests',
    'Get-NormalizedErrorHash', 'Test-HasUnresolvedVerdictForSha', 'Get-ManifestVersionIssues',
    'Get-MaestroLegTokens', 'Test-JobFlakyOrInfraClassification', 'Test-MaestroFlakyOnly', 'Invoke-MaestroVersionPrefixBump'
)
