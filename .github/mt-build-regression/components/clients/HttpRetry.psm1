# Copyright (c) Microsoft. All rights reserved.

Set-StrictMode -Version Latest

function Get-HttpExceptionStatusCode
{
    [OutputType([int])]
    param([Parameter(Mandatory)][Exception]$Exception)

    # PowerShell can wrap .NET HTTP failures in a method-invocation exception.
    while ($null -ne $Exception)
    {
        $responseProperty = $Exception.PSObject.Properties['Response']
        if ($null -ne $responseProperty -and $null -ne $responseProperty.Value)
        {
            return [int]$responseProperty.Value.StatusCode
        }
        $statusProperty = $Exception.PSObject.Properties['StatusCode']
        if ($null -ne $statusProperty -and $null -ne $statusProperty.Value)
        {
            return [int]$statusProperty.Value
        }
        $Exception = $Exception.InnerException
    }

    0
}

function Test-RetryableHttpStatusCode
{
    [OutputType([bool])]
    param([Parameter(Mandatory)][int]$StatusCode)

    $StatusCode -in @(0, 408, 429, 500, 502, 503, 504)
}

function Test-RetryableHttpException
{
    [OutputType([bool])]
    param([Parameter(Mandatory)][Exception]$Exception)

    $statusCode = Get-HttpExceptionStatusCode -Exception $Exception
    if ($statusCode -gt 0)
    {
        return (Test-RetryableHttpStatusCode -StatusCode $statusCode)
    }

    $current = $Exception
    while ($null -ne $current)
    {
        if ($current -is [System.Net.Http.HttpRequestException] -or
            $current -is [System.Threading.Tasks.TaskCanceledException] -or
            $current -is [System.TimeoutException] -or
            $current -is [System.IO.IOException] -or
            $current -is [System.Net.Sockets.SocketException] -or
            $current -is [System.Net.WebException])
        {
            return $true
        }

        $current = $current.InnerException
    }

    $false
}

function Get-HttpRetryAfterDelaySeconds
{
    [CmdletBinding()]
    [OutputType([object])]
    param(
        $Headers,
        [string]$RawHeaderValue = '',
        [DateTimeOffset]$NowUtc = [DateTimeOffset]::UtcNow,
        [ValidateRange(1, 300)][int]$MaximumSeconds = 60
    )

    if ($null -ne $Headers)
    {
        $retryAfterProperty = $Headers.PSObject.Properties['RetryAfter']
        if ($null -ne $retryAfterProperty -and $null -ne $retryAfterProperty.Value)
        {
            $retryAfter = $retryAfterProperty.Value
            if ($null -ne $retryAfter.Delta)
            {
                $seconds = [int][Math]::Ceiling($retryAfter.Delta.TotalSeconds)
                return [Math]::Min($MaximumSeconds, [Math]::Max(1, $seconds))
            }

            if ($null -ne $retryAfter.Date)
            {
                $seconds = [int][Math]::Ceiling(($retryAfter.Date - $NowUtc).TotalSeconds)
                return [Math]::Min($MaximumSeconds, [Math]::Max(1, $seconds))
            }
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($RawHeaderValue))
    {
        $trimmed = $RawHeaderValue.Trim()
        $parsedSeconds = 0
        if ([int]::TryParse(
            $trimmed,
            [System.Globalization.NumberStyles]::Integer,
            [System.Globalization.CultureInfo]::InvariantCulture,
            [ref]$parsedSeconds))
        {
            if ($parsedSeconds -lt 0)
            {
                return $null
            }

            return [Math]::Min($MaximumSeconds, [Math]::Max(1, $parsedSeconds))
        }

        $parsedDate = [DateTimeOffset]::MinValue
        if ([DateTimeOffset]::TryParse(
            $trimmed,
            [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal,
            [ref]$parsedDate))
        {
            $seconds = [int][Math]::Ceiling(($parsedDate - $NowUtc).TotalSeconds)
            return [Math]::Min($MaximumSeconds, [Math]::Max(1, $seconds))
        }
    }

    $null
}

function Get-HttpExceptionRetryAfterSeconds
{
    [OutputType([object])]
    param(
        [Parameter(Mandatory)][Exception]$Exception,
        [DateTimeOffset]$NowUtc = [DateTimeOffset]::UtcNow,
        [ValidateRange(1, 300)][int]$MaximumSeconds = 60
    )

    $current = $Exception
    while ($null -ne $current)
    {
        if ($null -ne $current.Data -and $current.Data.Contains('RetryAfterSeconds'))
        {
            $stored = $current.Data['RetryAfterSeconds']
            $parsed = 0
            if ($null -ne $stored -and [int]::TryParse(
                [string]$stored,
                [System.Globalization.NumberStyles]::Integer,
                [System.Globalization.CultureInfo]::InvariantCulture,
                [ref]$parsed) -and $parsed -ge 1)
            {
                return [Math]::Min($MaximumSeconds, $parsed)
            }
        }

        $responseProperty = $current.PSObject.Properties['Response']
        if ($null -ne $responseProperty -and $null -ne $responseProperty.Value)
        {
            try
            {
                $headers = $responseProperty.Value.Headers
                $delay = Get-HttpRetryAfterDelaySeconds -Headers $headers -NowUtc $NowUtc -MaximumSeconds $MaximumSeconds
                if ($null -ne $delay)
                {
                    return $delay
                }
            }
            catch [System.ObjectDisposedException]
            {
                # Response was disposed before headers could be inspected; fall back to exponential backoff.
            }
        }

        $current = $current.InnerException
    }

    $null
}

function Invoke-WithHttpRetry
{
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][scriptblock]$ScriptBlock,
        [string]$OperationName = 'HTTP request',
        [ValidateRange(1, 5)][int]$MaximumAttempts = 4,
        [ValidateRange(1, 300)][int]$MaximumRetryDelaySeconds = 60,
        [scriptblock]$SleepSecondsAction = { param([int]$Seconds) Start-Sleep -Seconds $Seconds }
    )

    for ($attempt = 1; $attempt -le $MaximumAttempts; $attempt++)
    {
        try
        {
            return (& $ScriptBlock)
        }
        catch
        {
            $statusCode = Get-HttpExceptionStatusCode -Exception $_.Exception
            $retryable = Test-RetryableHttpException -Exception $_.Exception
            if (-not $retryable -or $attempt -eq $MaximumAttempts)
            {
                throw
            }

            $retryAfterSeconds = Get-HttpExceptionRetryAfterSeconds `
                -Exception $_.Exception `
                -MaximumSeconds $MaximumRetryDelaySeconds
            $delaySeconds = if ($null -ne $retryAfterSeconds)
            {
                [int]$retryAfterSeconds
            }
            else
            {
                [int][Math]::Min($MaximumRetryDelaySeconds, [Math]::Pow(2, $attempt))
            }

            Write-Warning "$OperationName failed with retryable status $statusCode (attempt $attempt of $MaximumAttempts); retrying in ${delaySeconds}s."
            & $SleepSecondsAction $delaySeconds
        }
    }
}

Export-ModuleMember -Function @(
    'Get-HttpExceptionStatusCode',
    'Test-RetryableHttpStatusCode',
    'Test-RetryableHttpException',
    'Get-HttpRetryAfterDelaySeconds',
    'Get-HttpExceptionRetryAfterSeconds',
    'Invoke-WithHttpRetry'
)
