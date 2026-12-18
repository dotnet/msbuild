# Copyright (c) Microsoft. All rights reserved.

Set-StrictMode -Version Latest

Import-Module (Join-Path $PSScriptRoot 'HttpRetry.psm1')
Import-Module (Join-Path $PSScriptRoot '..\evidence\EvidenceSanitizer.psm1')

$script:DefaultPerfStarApiHost = 'victorious-ocean-069d2bc03.7.azurestaticapps.net'
$script:DefaultPerfStarApiPath = '/api/regressions/mt'
$script:DefaultPerfStarApiUrl = "https://$($script:DefaultPerfStarApiHost)$($script:DefaultPerfStarApiPath)"
$script:DefaultMaximumResponseBytes = 10MB
$script:DefaultRequestTimeoutSeconds = 60

function Get-DefaultPerfStarApiUrl
{
    [OutputType([string])]
    param()

    $script:DefaultPerfStarApiUrl
}

function Test-PerfStarApiUrl
{
    [OutputType([bool])]
    param(
        [AllowEmptyString()][string]$Url,
        [string[]]$AllowedHosts = @($script:DefaultPerfStarApiHost)
    )

    if ([string]::IsNullOrWhiteSpace($Url) -or $Url -match '[\x00-\x1F\x7F]')
    {
        return $false
    }

    $uri = $null
    if (-not [Uri]::TryCreate($Url, [UriKind]::Absolute, [ref]$uri))
    {
        return $false
    }

    if ($uri.Scheme -cne 'https' -or
        -not [string]::IsNullOrEmpty($uri.UserInfo) -or
        -not [string]::IsNullOrEmpty($uri.Fragment))
    {
        return $false
    }

    $hostMatched = $false
    foreach ($allowedHost in @($AllowedHosts))
    {
        if (-not [string]::IsNullOrWhiteSpace($allowedHost) -and
            $uri.Host.Equals($allowedHost.Trim(), [StringComparison]::OrdinalIgnoreCase))
        {
            $hostMatched = $true
            break
        }
    }

    if (-not $hostMatched)
    {
        return $false
    }

    if ($uri.Host.Equals($script:DefaultPerfStarApiHost, [StringComparison]::OrdinalIgnoreCase))
    {
        return $uri.IsDefaultPort -and
            $uri.AbsolutePath.Equals($script:DefaultPerfStarApiPath, [StringComparison]::Ordinal) -and
            [string]::IsNullOrEmpty($uri.Query)
    }

    $uri.AbsolutePath.StartsWith('/', [StringComparison]::Ordinal) -and $uri.AbsolutePath.Length -gt 1
}

function New-PerfStarApiClient
{
    [OutputType([pscustomobject])]
    param(
        [string]$ApiUrl = $script:DefaultPerfStarApiUrl,
        [string[]]$AllowedHosts = @($script:DefaultPerfStarApiHost),
        [ValidateRange(1, 52428800)][long]$MaximumResponseBytes = $script:DefaultMaximumResponseBytes,
        [ValidateRange(5, 300)][int]$TimeoutSeconds = $script:DefaultRequestTimeoutSeconds,
        [ValidateRange(1, 5)][int]$MaximumAttempts = 4
    )

    if (-not (Test-PerfStarApiUrl -Url $ApiUrl -AllowedHosts $AllowedHosts))
    {
        throw 'PerfStar API URL is invalid or targets an unapproved host. Expected an HTTPS URL on an allowed PerfStar host.'
    }

    [pscustomobject][ordered]@{
        ApiUrl = $ApiUrl
        MaximumResponseBytes = $MaximumResponseBytes
        TimeoutSeconds = $TimeoutSeconds
        MaximumAttempts = $MaximumAttempts
        Headers = @{
            Accept = 'application/json'
            'User-Agent' = 'dotnet-msbuild-mt-regression'
        }
    }
}

function Copy-BoundedResponseStream
{
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][System.IO.Stream]$Source,
        [Parameter(Mandatory)][System.IO.Stream]$Destination,
        [Parameter(Mandatory)][long]$MaximumBytes,
        [System.Threading.CancellationToken]$CancellationToken = [System.Threading.CancellationToken]::None
    )

    $buffer = [byte[]]::new(64KB)
    $totalBytes = 0L
    while ($true)
    {
        $count = [int][Math]::Min($buffer.Length, $MaximumBytes - $totalBytes)
        if ($count -eq 0)
        {
            $count = 1
        }

        $read = $Source.ReadAsync($buffer, 0, $count, $CancellationToken).GetAwaiter().GetResult()
        if ($read -eq 0)
        {
            return $true
        }

        if ($read -gt $MaximumBytes - $totalBytes)
        {
            return $false
        }

        $Destination.Write($buffer, 0, $read)
        $totalBytes += $read
    }
}

function Invoke-PerfStarApiRawGet
{
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]$Client,
        $HttpMessageHandler = $null
    )

    $ownsHandler = $null -eq $HttpMessageHandler
    $handler = if ($ownsHandler)
    {
        $createdHandler = [System.Net.Http.HttpClientHandler]::new()
        $createdHandler.AllowAutoRedirect = $false
        $createdHandler
    }
    else
    {
        $HttpMessageHandler
    }

    $httpClient = [System.Net.Http.HttpClient]::new($handler, $ownsHandler)
    $httpClient.Timeout = [System.Threading.Timeout]::InfiniteTimeSpan
    $deadline = [System.Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds([int]$Client.TimeoutSeconds))
    $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, [string]$Client.ApiUrl)
    $response = $null
    $sourceStream = $null
    $bufferStream = $null
    try
    {
        foreach ($header in $Client.Headers.GetEnumerator())
        {
            [void]$request.Headers.TryAddWithoutValidation([string]$header.Key, [string]$header.Value)
        }

        $response = $httpClient.SendAsync(
            $request,
            [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead,
            $deadline.Token).GetAwaiter().GetResult()

        if (-not $response.IsSuccessStatusCode)
        {
            $statusCode = [int]$response.StatusCode
            $retryAfterSeconds = Get-HttpRetryAfterDelaySeconds -Headers $response.Headers
            $exception = [System.Net.Http.HttpRequestException]::new(
                "PerfStar API request failed with HTTP status $statusCode.",
                $null,
                $response.StatusCode)
            if ($null -ne $retryAfterSeconds)
            {
                $exception.Data['RetryAfterSeconds'] = [int]$retryAfterSeconds
            }

            throw $exception
        }

        $contentLength = $response.Content.Headers.ContentLength
        if ($null -ne $contentLength -and $contentLength -gt [long]$Client.MaximumResponseBytes)
        {
            throw [System.InvalidOperationException]::new(
                "PerfStar API response Content-Length exceeds the $($Client.MaximumResponseBytes)-byte limit.")
        }

        $sourceStream = $response.Content.ReadAsStreamAsync($deadline.Token).GetAwaiter().GetResult()
        $bufferStream = [System.IO.MemoryStream]::new()
        $withinLimit = Copy-BoundedResponseStream `
            -Source $sourceStream `
            -Destination $bufferStream `
            -MaximumBytes ([long]$Client.MaximumResponseBytes) `
            -CancellationToken $deadline.Token
        if (-not $withinLimit)
        {
            throw [System.InvalidOperationException]::new(
                "PerfStar API response body exceeds the $($Client.MaximumResponseBytes)-byte limit.")
        }

        [System.Text.Encoding]::UTF8.GetString($bufferStream.GetBuffer(), 0, [int]$bufferStream.Length)
    }
    finally
    {
        if ($null -ne $bufferStream) { $bufferStream.Dispose() }
        if ($null -ne $sourceStream) { $sourceStream.Dispose() }
        if ($null -ne $response) { $response.Dispose() }
        $request.Dispose()
        $deadline.Dispose()
        $httpClient.Dispose()
    }
}

function Get-PerfStarMtRegressions
{
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)]$Client,
        [ValidateRange(1, 300)][int]$MaximumRetryDelaySeconds = 60,
        [scriptblock]$SleepSecondsAction = { param([int]$Seconds) Start-Sleep -Seconds $Seconds },
        $HttpMessageHandler = $null
    )

    $rawJson = Invoke-WithHttpRetry `
        -OperationName 'PerfStar regressions API GET' `
        -MaximumAttempts ([int]$Client.MaximumAttempts) `
        -MaximumRetryDelaySeconds $MaximumRetryDelaySeconds `
        -SleepSecondsAction $SleepSecondsAction `
        -ScriptBlock {
            Invoke-PerfStarApiRawGet -Client $Client -HttpMessageHandler $HttpMessageHandler
        }

    if ([string]::IsNullOrWhiteSpace($rawJson))
    {
        throw 'PerfStar API returned an empty response body.'
    }

    try
    {
        $parsed = $rawJson | ConvertFrom-Json -Depth 32
    }
    catch
    {
        throw "PerfStar API returned invalid JSON ($($_.Exception.GetType().Name))."
    }

    ConvertFrom-PerfStarApiResponse -Payload $parsed
}

Export-ModuleMember -Function @(
    'Get-DefaultPerfStarApiUrl',
    'Test-PerfStarApiUrl',
    'New-PerfStarApiClient',
    'Get-PerfStarMtRegressions'
)
