# Copyright (c) Microsoft. All rights reserved.

Set-StrictMode -Version Latest

Import-Module (Join-Path $PSScriptRoot 'HttpRetry.psm1')

function Test-SafeEntraTenantId
{
    [OutputType([bool])]
    param([string]$TenantId)

    if ([string]::IsNullOrWhiteSpace($TenantId))
    {
        return $false
    }

    if ($TenantId -match '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z')
    {
        return $true
    }

    ($TenantId -match '^[A-Za-z0-9][A-Za-z0-9.-]{0,127}\z') -and (-not $TenantId.Contains('..'))
}

function Test-SafeEntraClientId
{
    [OutputType([bool])]
    param([string]$ClientId)

    (-not [string]::IsNullOrWhiteSpace($ClientId)) -and
    ($ClientId -match '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z')
}

function Test-SingleLineSecretToken
{
    [OutputType([bool])]
    param([string]$Token)

    (-not [string]::IsNullOrWhiteSpace($Token)) -and
    ($Token -ne 'null') -and
    ($Token.IndexOfAny(@("`r", "`n")) -lt 0)
}

function Get-GitHubOidcToken
{
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string]$RequestUrl,
        [Parameter(Mandatory)][string]$RequestToken,
        [string]$Audience = 'api://AzureADTokenExchange',
        [ValidateRange(1, 5)][int]$MaximumAttempts = 4
    )

    [Uri]$parsedUri = $null
    if ($RequestUrl.IndexOfAny(@("`r", "`n")) -ge 0 -or
        -not [Uri]::TryCreate($RequestUrl, [UriKind]::Absolute, [ref]$parsedUri) -or
        $parsedUri.Scheme -ne [Uri]::UriSchemeHttps -or
        -not [string]::IsNullOrEmpty($parsedUri.UserInfo))
    {
        throw 'GitHub OIDC request URL is not a valid HTTPS URL.'
    }

    if (-not (Test-SingleLineSecretToken -Token $RequestToken))
    {
        throw 'GitHub OIDC request token is missing or invalid.'
    }

    $safeUrl = $parsedUri.AbsoluteUri
    $separator = if ($safeUrl.Contains('?')) { '&' } else { '?' }
    $uri = "{0}{1}audience={2}" -f $safeUrl, $separator, [Uri]::EscapeDataString($Audience)
    $headers = @{
        Authorization = "bearer $RequestToken"
        Accept = 'application/json'
    }

    $response = Invoke-WithHttpRetry -OperationName 'GitHub OIDC token request' -MaximumAttempts $MaximumAttempts -ScriptBlock {
        Invoke-RestMethod -Method Get -Uri $uri -Headers $headers -TimeoutSec 60
    }

    $tokenProperty = if ($null -ne $response) { $response.PSObject.Properties['value'] } else { $null }
    $token = if ($null -ne $tokenProperty -and $null -ne $tokenProperty.Value) { [string]$tokenProperty.Value } else { '' }
    if (-not (Test-SingleLineSecretToken -Token $token))
    {
        throw 'GitHub did not issue a valid OIDC token.'
    }

    $token
}

function Get-EntraOidcAccessToken
{
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string]$TenantId,
        [Parameter(Mandatory)][string]$ClientId,
        [Parameter(Mandatory)][string]$OidcToken,
        [Parameter(Mandatory)][string]$Scope,
        [ValidateRange(1, 5)][int]$MaximumAttempts = 4
    )

    if (-not (Test-SafeEntraTenantId -TenantId $TenantId))
    {
        throw 'Microsoft Entra tenant ID is missing or has an invalid format.'
    }

    if (-not (Test-SafeEntraClientId -ClientId $ClientId))
    {
        throw 'Microsoft Entra client ID is missing or has an invalid format.'
    }

    if (-not (Test-SingleLineSecretToken -Token $OidcToken))
    {
        throw 'GitHub OIDC assertion token is missing or invalid.'
    }

    if ([string]::IsNullOrWhiteSpace($Scope) -or $Scope.IndexOfAny(@("`r", "`n")) -ge 0)
    {
        throw 'Microsoft Entra token scope is missing or invalid.'
    }

    $uri = "https://login.microsoftonline.com/$TenantId/oauth2/v2.0/token"
    $body = @{
        grant_type = 'client_credentials'
        client_id = $ClientId
        client_assertion_type = 'urn:ietf:params:oauth:client-assertion-type:jwt-bearer'
        client_assertion = $OidcToken
        scope = $Scope
    }

    $response = Invoke-WithHttpRetry -OperationName "Microsoft Entra OIDC token exchange ($Scope)" -MaximumAttempts $MaximumAttempts -ScriptBlock {
        Invoke-RestMethod -Method Post -Uri $uri -ContentType 'application/x-www-form-urlencoded' -Body $body -TimeoutSec 60
    }

    $tokenProperty = if ($null -ne $response) { $response.PSObject.Properties['access_token'] } else { $null }
    $accessToken = if ($null -ne $tokenProperty -and $null -ne $tokenProperty.Value) { [string]$tokenProperty.Value } else { '' }
    if (-not (Test-SingleLineSecretToken -Token $accessToken))
    {
        $errorProperty = if ($null -ne $response) { $response.PSObject.Properties['error'] } else { $null }
        $errorCode = if ($null -ne $errorProperty -and $null -ne $errorProperty.Value) { [string]$errorProperty.Value } else { 'unknown' }
        throw "Microsoft Entra ID did not issue an access token for scope '$Scope' (error: $errorCode)."
    }

    $accessToken
}

Export-ModuleMember -Function `
    Test-SafeEntraTenantId, `
    Test-SafeEntraClientId, `
    Get-GitHubOidcToken, `
    Get-EntraOidcAccessToken
