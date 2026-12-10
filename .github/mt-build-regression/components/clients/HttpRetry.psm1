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

function Invoke-WithHttpRetry
{
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][scriptblock]$ScriptBlock,
        [string]$OperationName = 'HTTP request',
        [ValidateRange(1, 5)][int]$MaximumAttempts = 4,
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
            $retryable = Test-RetryableHttpStatusCode -StatusCode $statusCode
            if (-not $retryable -or $attempt -eq $MaximumAttempts)
            {
                throw
            }

            $delaySeconds = [int][Math]::Pow(2, $attempt)
            Write-Warning "$OperationName failed with retryable status $statusCode (attempt $attempt of $MaximumAttempts); retrying in ${delaySeconds}s."
            & $SleepSecondsAction $delaySeconds
        }
    }
}

Export-ModuleMember -Function @(
    'Get-HttpExceptionStatusCode',
    'Test-RetryableHttpStatusCode',
    'Invoke-WithHttpRetry'
)
