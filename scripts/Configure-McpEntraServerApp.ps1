#Requires -Version 7

[CmdletBinding(SupportsShouldProcess)]
param(
    [string] $DisplayName = 'azmcp-mcp-server',
    [string] $ApplicationId,
    [guid] $VisualStudioCodeClientId = 'aebc6443-996d-45c2-90f0-388ff96faa56',
    [switch] $SetEnvironmentVariable
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$requiredScopes = @(
    [PSCustomObject]@{
        Id = '9d281edb-2757-4094-b3e9-ae2d8d91d509'
        Value = 'Mcp.Tools.Basic'
        AdminConsentDisplayName = 'Access azmcp MCP tools'
        AdminConsentDescription = 'Allows an authenticated user to discover and call the azmcp MCP tools.'
        UserConsentDisplayName = 'Access azmcp MCP tools'
        UserConsentDescription = 'Allows this client to access azmcp MCP tools on your behalf.'
    },
    [PSCustomObject]@{
        Id = '87789a6b-677d-44d4-8cf9-70d8aa0bc2d3'
        Value = 'Mcp.Tools.Isolate'
        AdminConsentDisplayName = 'Preview and confirm azmcp isolation'
        AdminConsentDescription = 'Allows an authenticated user to preview and confirm Azure resource isolation.'
        UserConsentDisplayName = 'Preview and confirm Azure resource isolation'
        UserConsentDescription = 'Allows this client to preview and confirm Azure resource isolation on your behalf.'
    }
)
$requiredRoles = @(
    [PSCustomObject]@{
        Id = '6c263ee0-b03c-4b33-8b61-5b91757ac460'
        Value = 'Mcp.Tools.Basic.All'
        DisplayName = 'Access azmcp MCP tools for applications'
        Description = 'Allows an assigned user or application to call the azmcp MCP tools.'
        AllowedMemberTypes = @('Application', 'User')
    },
    [PSCustomObject]@{
        Id = 'c5689880-1746-4e68-a0b7-99adee2c4ced'
        Value = 'Mcp.Tools.Isolate.All'
        DisplayName = 'Preview and confirm azmcp isolation for applications'
        Description = 'Allows an assigned user or application to preview and confirm Azure resource isolation.'
        AllowedMemberTypes = @('Application', 'User')
    }
)

function Invoke-AzJson {
    param(
        [Parameter(Mandatory)]
        [string[]] $Arguments
    )

    $outputLines = & az @Arguments --output json --only-show-errors
    if ($LASTEXITCODE -ne 0) {
        throw "Azure CLI failed: az $($Arguments -join ' ')"
    }
    $output = (@($outputLines) -join [Environment]::NewLine)
    if ([string]::IsNullOrWhiteSpace($output)) {
        return $null
    }

    return $output | ConvertFrom-Json
}

function Get-Application {
    param(
        [string] $ClientId,
        [string] $Name
    )

    if ($ClientId) {
        try {
            return Invoke-AzJson @('ad', 'app', 'show', '--id', $ClientId)
        }
        catch {
            throw "The specified Entra application '$ClientId' was not found or cannot be read."
        }
    }

    $matches = @(Invoke-AzJson @('ad', 'app', 'list', '--display-name', $Name))
    if ($matches.Count -gt 1) {
        $ids = $matches.appId -join ', '
        throw "Multiple Entra applications are named '$Name' ($ids). Re-run with -ApplicationId."
    }

    return $matches | Select-Object -First 1
}

function Merge-Scopes {
    param([object[]] $Existing)

    $requiredValues = $requiredScopes.Value
    $legacyValues = @('Mcp.Tools.ReadWrite')
    $merged = @($Existing | Where-Object { $_.value -notin ($requiredValues + $legacyValues) })
    foreach ($required in $requiredScopes) {
        $current = $Existing | Where-Object value -eq $required.Value | Select-Object -First 1
        if (-not $current -and $required.Value -eq 'Mcp.Tools.Basic') {
            $current = $Existing | Where-Object value -eq 'Mcp.Tools.ReadWrite' | Select-Object -First 1
        }

        $merged += [PSCustomObject]@{
            id = if ($current) { $current.id } else { $required.Id }
            adminConsentDescription = $required.AdminConsentDescription
            adminConsentDisplayName = $required.AdminConsentDisplayName
            isEnabled = $true
            type = 'User'
            userConsentDescription = $required.UserConsentDescription
            userConsentDisplayName = $required.UserConsentDisplayName
            value = $required.Value
        }
    }

    return $merged
}

function Merge-Roles {
    param([object[]] $Existing)

    $requiredValues = $requiredRoles.Value
    $legacyValues = @('Mcp.Tools.ReadWrite.All')
    $merged = @($Existing | Where-Object { $_.value -notin ($requiredValues + $legacyValues) })
    foreach ($required in $requiredRoles) {
        $current = $Existing | Where-Object value -eq $required.Value | Select-Object -First 1
        if (-not $current -and $required.Value -eq 'Mcp.Tools.Basic.All') {
            $current = $Existing | Where-Object value -eq 'Mcp.Tools.ReadWrite.All' | Select-Object -First 1
        }

        $merged += [PSCustomObject]@{
            id = if ($current) { $current.id } else { $required.Id }
            allowedMemberTypes = $required.AllowedMemberTypes
            description = $required.Description
            displayName = $required.DisplayName
            isEnabled = $true
            value = $required.Value
        }
    }

    return $merged
}

function Merge-PreAuthorizedApplications {
    param(
        [object[]] $Existing,
        [string[]] $RequiredPermissionIds
    )

    $clientId = $VisualStudioCodeClientId.ToString()
    $current = $Existing |
        Where-Object appId -eq $clientId |
        Select-Object -First 1
    $currentPermissionIds = if ($null -ne $current) {
        @($current.delegatedPermissionIds)
    }
    else {
        @()
    }
    $delegatedPermissionIds = @(
        $currentPermissionIds + @($RequiredPermissionIds) |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
            Select-Object -Unique
    )
    $merged = @($Existing | Where-Object { $_.appId -ne $clientId })
    $merged += [PSCustomObject]@{
        appId = $clientId
        delegatedPermissionIds = $delegatedPermissionIds
    }

    return $merged
}

if ($ApplicationId) {
    $parsedApplicationId = [guid]::Empty
    $isValidApplicationId = [guid]::TryParse($ApplicationId, [ref] $parsedApplicationId)
    if ((-not $isValidApplicationId) -or ($parsedApplicationId -eq [guid]::Empty)) {
        throw 'ApplicationId must be a nonempty UUID.'
    }
    $ApplicationId = $parsedApplicationId.ToString()
}

$tenantId = Invoke-AzJson @('account', 'show') | Select-Object -ExpandProperty tenantId
if (-not $tenantId) {
    throw 'No active Azure CLI tenant was found. Run az login in AzureChinaCloud first.'
}

$application = Get-Application -ClientId $ApplicationId -Name $DisplayName
if (-not $application) {
    if ($ApplicationId) {
        throw "Cannot create a missing application while -ApplicationId is specified: $ApplicationId"
    }
    if ($PSCmdlet.ShouldProcess($DisplayName, 'Create the MCP Entra server application')) {
        $application = Invoke-AzJson @(
            'ad', 'app', 'create',
            '--display-name', $DisplayName,
            '--sign-in-audience', 'AzureADMyOrg',
            '--is-fallback-public-client', 'false',
            '--requested-access-token-version', '2'
        )
    }
    else {
        return
    }
}

$clientId = $application.appId
$applicationObjectId = $application.id
$identifierUri = "api://$clientId"
$existingScopes = @($application.api.oauth2PermissionScopes)
$existingRoles = @($application.appRoles)
$scopes = @(Merge-Scopes $existingScopes)
$roles = @(Merge-Roles $existingRoles)
$requiredScopeIds = @(
    foreach ($requiredScope in $requiredScopes) {
        ($scopes | Where-Object value -eq $requiredScope.Value | Select-Object -First 1).id
    }
)
$preAuthorizedApplications = @(
    Merge-PreAuthorizedApplications `
        -Existing @($application.api.preAuthorizedApplications) `
        -RequiredPermissionIds $requiredScopeIds
)

if ($PSCmdlet.ShouldProcess($clientId, 'Configure MCP scopes, roles, identifier URI, and v2 access tokens')) {
    $api = [ordered] @{}
    foreach ($property in @($application.api.PSObject.Properties)) {
        $api[$property.Name] = $property.Value
    }
    $api['oauth2PermissionScopes'] = $scopes
    $api['preAuthorizedApplications'] = $preAuthorizedApplications
    $api['requestedAccessTokenVersion'] = 2
    $patch = [ordered] @{
        displayName = $DisplayName
        signInAudience = 'AzureADMyOrg'
        identifierUris = @($identifierUri)
        api = $api
        appRoles = $roles
    }
    $graphEndpoint = Invoke-AzJson @('cloud', 'show') |
        Select-Object -ExpandProperty endpoints |
        Select-Object -ExpandProperty microsoftGraphResourceId
    $graphEndpoint = $graphEndpoint.TrimEnd('/')
    $patchFile = New-TemporaryFile
    try {
        $patch | ConvertTo-Json -Depth 20 |
            Set-Content -LiteralPath $patchFile.FullName -Encoding utf8NoBOM
        [void] (Invoke-AzJson @(
            'rest',
            '--method', 'patch',
            '--url', "$graphEndpoint/v1.0/applications/$applicationObjectId",
            '--resource', $graphEndpoint,
            '--body', "@$($patchFile.FullName)"
        ))
    }
    finally {
        Remove-Item -LiteralPath $patchFile.FullName -Force -ErrorAction SilentlyContinue
    }
    $application = Invoke-AzJson @('ad', 'app', 'show', '--id', $clientId)
}

$servicePrincipals = @(
    Invoke-AzJson @('ad', 'sp', 'list', '--filter', "appId eq '$clientId'")
)
$servicePrincipal = $servicePrincipals | Select-Object -First 1
if (-not $servicePrincipal) {
    if ($PSCmdlet.ShouldProcess($clientId, 'Create the enterprise application service principal')) {
        $servicePrincipal = Invoke-AzJson @('ad', 'sp', 'create', '--id', $clientId)
    }
}

if ($SetEnvironmentVariable) {
    $env:AZMCP_ENTRA_SERVER_CLIENT_ID = $clientId
}

$servicePrincipalObjectId = if ($null -ne $servicePrincipal) {
    $servicePrincipal.id
}
else {
    $null
}

[PSCustomObject]@{
    TenantId = $tenantId
    ApplicationId = $clientId
    ApplicationObjectId = $applicationObjectId
    ServicePrincipalObjectId = $servicePrincipalObjectId
    DisplayName = $DisplayName
    IdentifierUri = $identifierUri
    DelegatedScopes = @($requiredScopes.Value)
    ApplicationRoles = @($requiredRoles.Value)
    PreAuthorizedMcpClientId = $VisualStudioCodeClientId.ToString()
    EnvironmentVariableSet = [bool] $SetEnvironmentVariable
}
