#Requires -Version 7

[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string] $ManagementGroupId,
    [Parameter(Mandatory)]
    [guid] $PrincipalId,
    [string] $Location = 'chinanorth3',
    [string] $DeploymentName = 'azmcp-inventory-reader',
    [string] $TemplateFile = (Join-Path $PSScriptRoot '..\infra\authorization\assignments\mg.bicep'),
    [string] $ParameterFile = (Join-Path $PSScriptRoot '..\infra\authorization\assignments\mg.bicepparam'),
    [switch] $Apply
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$readerRoleDefinitionId = '/providers/Microsoft.Authorization/roleDefinitions/acdd72a7-3385-48ef-bd42-f606fba81ae7'

function Invoke-AzCommand {
    param(
        [Parameter(Mandatory)]
        [string[]] $Arguments,
        [switch] $Json
    )

    $effectiveArguments = @($Arguments)
    if ($Json) {
        $effectiveArguments += @('--output', 'json', '--only-show-errors')
    }
    $output = @(& az @effectiveArguments)
    if ($LASTEXITCODE -ne 0) {
        throw "Azure CLI failed: az $($Arguments -join ' ')"
    }
    if ($Json) {
        $output
    }
    else {
        $output | Out-Host
    }
}

if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
    throw 'Azure CLI was not found. Add az to PATH before running this script.'
}
foreach ($path in @($TemplateFile, $ParameterFile)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Required deployment file was not found: $path"
    }
}
$ManagementGroupId = $ManagementGroupId.Trim()
if ($ManagementGroupId.Length -gt 90 -or $ManagementGroupId -notmatch '^[a-zA-Z0-9._()\-]+$') {
    throw "Invalid management group ID '$ManagementGroupId'."
}
if ($PrincipalId -eq [guid]::Empty) {
    throw 'PrincipalId must be a nonempty UUID.'
}

$accountJson = @(Invoke-AzCommand -Arguments @('account', 'show') -Json) -join [Environment]::NewLine
$tenantId = [string] (($accountJson | ConvertFrom-Json).tenantId)
$managementGroupJson = @(
    Invoke-AzCommand -Arguments @('account', 'management-group', 'show', '--name', $ManagementGroupId) -Json
) -join [Environment]::NewLine
$managementGroup = $managementGroupJson | ConvertFrom-Json
if (-not $managementGroup.name) {
    throw 'The target management group was not found or cannot be read.'
}
if ([string] $managementGroup.name -ieq $tenantId) {
    throw 'Tenant Root management group assignment is prohibited.'
}

$parameters = @(
    "managementGroupId=$ManagementGroupId"
    "roleDefinitionId=$readerRoleDefinitionId"
    "principalId=$($PrincipalId.ToString())"
)
$commonArguments = @(
    '--management-group-id', $ManagementGroupId,
    '--location', $Location,
    '--name', $DeploymentName,
    '--template-file', (Resolve-Path -LiteralPath $TemplateFile).Path,
    '--parameters', (Resolve-Path -LiteralPath $ParameterFile).Path
) + $parameters

Write-Host 'Running management-group Reader assignment what-if...'
Invoke-AzCommand -Arguments (@('deployment', 'mg', 'what-if') + $commonArguments)

if (-not $Apply) {
    [PSCustomObject]@{
        Stage = 'WhatIf'
        Applied = $false
        ManagementGroupId = $ManagementGroupId
        PrincipalId = $PrincipalId
        RoleDefinitionId = $readerRoleDefinitionId
    }
    return
}

$scope = "/providers/Microsoft.Management/managementGroups/$ManagementGroupId"
if (-not $PSCmdlet.ShouldProcess($scope, "Assign Reader to principal $PrincipalId")) {
    return
}

$deploymentJson = @(
    Invoke-AzCommand -Arguments (@('deployment', 'mg', 'create') + $commonArguments) -Json
) -join [Environment]::NewLine
$deployment = $deploymentJson | ConvertFrom-Json
if ([string] $deployment.properties.provisioningState -ne 'Succeeded') {
    throw "Management-group assignment deployment state is '$($deployment.properties.provisioningState)'."
}
$assignmentId = [string] $deployment.properties.outputs.roleAssignmentId.value
if (-not $assignmentId) {
    throw 'Management-group assignment deployment returned no roleAssignmentId.'
}

$assignmentJson = @(
    Invoke-AzCommand -Arguments @('role', 'assignment', 'list', '--scope', $scope,
        '--assignee-object-id', $PrincipalId.ToString(), '--all') -Json
) -join [Environment]::NewLine
$exactAssignments = @(
    $assignmentJson | ConvertFrom-Json | Where-Object {
        [string] $_.scope -ieq $scope -and
        [string] $_.roleDefinitionId -ieq $readerRoleDefinitionId
    }
)
if ($exactAssignments.Count -ne 1) {
    throw "Expected one exact management-group Reader assignment, found $($exactAssignments.Count)."
}

[PSCustomObject]@{
    Stage = 'Applied'
    Applied = $true
    ManagementGroupId = $ManagementGroupId
    Scope = $scope
    PrincipalId = $PrincipalId
    RoleDefinitionId = $readerRoleDefinitionId
    RoleAssignmentId = $assignmentId
}
