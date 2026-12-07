#!/usr/bin/env pwsh
# Copyright (c) Microsoft. All rights reserved.

[CmdletBinding()]
param(
    [string]$Audience = 'api://AzureADTokenExchange',
    [string]$KustoScope = 'https://kusto.kusto.windows.net/.default',
    [string]$AzureDevOpsScope = '499b84ac-1321-427f-aa17-267ca6975798/.default'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot '..\components\clients\EntraOidcClient.psm1') -Force

$requestUrl = $env:ACTIONS_ID_TOKEN_REQUEST_URL
$requestToken = $env:ACTIONS_ID_TOKEN_REQUEST_TOKEN
$clientId = $env:AZDO_READER_CLIENT_ID
$tenantId = $env:AZDO_READER_TENANT_ID

if ([string]::IsNullOrWhiteSpace($requestUrl) -or [string]::IsNullOrWhiteSpace($requestToken))
{
    throw 'ACTIONS_ID_TOKEN_REQUEST_URL and ACTIONS_ID_TOKEN_REQUEST_TOKEN are required.'
}

if ([string]::IsNullOrWhiteSpace($clientId) -or [string]::IsNullOrWhiteSpace($tenantId))
{
    throw 'AZDO_READER_CLIENT_ID and AZDO_READER_TENANT_ID are required.'
}

$oidcToken = Get-GitHubOidcToken -RequestUrl $requestUrl -RequestToken $requestToken -Audience $Audience
Write-Output "::add-mask::$oidcToken"

$kustoToken = Get-EntraOidcAccessToken `
    -TenantId $tenantId `
    -ClientId $clientId `
    -OidcToken $oidcToken `
    -Scope $KustoScope
Write-Output "::add-mask::$kustoToken"

$azdoToken = Get-EntraOidcAccessToken `
    -TenantId $tenantId `
    -ClientId $clientId `
    -OidcToken $oidcToken `
    -Scope $AzureDevOpsScope
Write-Output "::add-mask::$azdoToken"

if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_OUTPUT))
{
    @(
        "kusto_token=$kustoToken"
        "azdo_token=$azdoToken"
    ) | Add-Content -LiteralPath $env:GITHUB_OUTPUT -Encoding utf8NoBOM
}
