#Requires -Version 7

[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [guid] $SubscriptionId,
    [Parameter(Mandatory)]
    [string[]] $ManagementGroupIds,
    [string] $Location = 'chinanorth3',
    [string] $DeploymentName = 'azmcp-control-plane',
    [string] $TemplateFile = (Join-Path $PSScriptRoot '..\infra\control-plane\main.bicep'),
    [string] $ParameterFile = (Join-Path $PSScriptRoot '..\infra\control-plane\main.bicepparam'),
    [switch] $EnableSchedule,
    [string] $ScheduleStartTime,
    [switch] $Apply,
    [switch] $SkipLocalValidation
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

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
$normalizedManagementGroupIds = @(
    $ManagementGroupIds |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_ } |
        Select-Object -Unique
)
if ($normalizedManagementGroupIds.Count -eq 0) {
    throw 'At least one management group ID is required.'
}
foreach ($managementGroupId in $normalizedManagementGroupIds) {
    if ($managementGroupId.Length -gt 90 -or $managementGroupId -notmatch '^[a-zA-Z0-9._()\-]+$') {
        throw "Invalid management group ID '$managementGroupId'."
    }
}
if ($EnableSchedule) {
    $parsedStartTime = [DateTimeOffset]::MinValue
    if (-not [DateTimeOffset]::TryParse($ScheduleStartTime, [ref] $parsedStartTime) -or
        $parsedStartTime -le [DateTimeOffset]::UtcNow) {
        throw 'ScheduleStartTime must be a future timestamp when EnableSchedule is specified.'
    }
}

if (-not $SkipLocalValidation) {
    $inventoryTest = Join-Path $PSScriptRoot '..\tests\inventory-runbook.Tests.ps1'
    & pwsh -NoProfile -File $inventoryTest | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw 'Inventory Runbook local validation failed.'
    }
}

$managementGroupJson = ConvertTo-Json -InputObject @($normalizedManagementGroupIds) -Compress
$overrides = @(
    "scanManagementGroupIds=$managementGroupJson"
    "enableScannerSchedule=$($EnableSchedule.ToString().ToLowerInvariant())"
)
if ($EnableSchedule) {
    $overrides += "scannerScheduleStartTime=$($parsedStartTime.ToUniversalTime().ToString('o'))"
}
$commonArguments = @(
    '--subscription', $SubscriptionId.ToString(),
    '--location', $Location,
    '--name', $DeploymentName,
    '--template-file', (Resolve-Path -LiteralPath $TemplateFile).Path,
    '--parameters', (Resolve-Path -LiteralPath $ParameterFile).Path
) + $overrides

Write-Host 'Running subscription deployment what-if...'
Invoke-AzCommand -Arguments (@('deployment', 'sub', 'what-if') + $commonArguments)

if (-not $Apply) {
    [PSCustomObject]@{
        Stage = 'WhatIf'
        Applied = $false
        SubscriptionId = $SubscriptionId
        DeploymentName = $DeploymentName
        ManagementGroupIds = $normalizedManagementGroupIds
        ScheduleEnabled = [bool] $EnableSchedule
    }
    return
}

if (-not $PSCmdlet.ShouldProcess(
        "/subscriptions/$SubscriptionId/providers/Microsoft.Resources/deployments/$DeploymentName",
        'Create the inventory management-group control-plane deployment')) {
    return
}

$deploymentJson = @(Invoke-AzCommand -Arguments (@('deployment', 'sub', 'create') + $commonArguments) -Json) -join [Environment]::NewLine
$deployment = $deploymentJson | ConvertFrom-Json
if ([string] $deployment.properties.provisioningState -ne 'Succeeded') {
    throw "Control-plane deployment state is '$($deployment.properties.provisioningState)'."
}
$outputs = $deployment.properties.outputs
if (-not $outputs.automationAccountResourceId.value -or
    -not $outputs.scannerIdentityPrincipalId.value -or
    -not $outputs.scannerRunbookName.value) {
    throw 'Control-plane deployment did not return the required scanner outputs.'
}

[PSCustomObject]@{
    Stage = 'Applied'
    Applied = $true
    SubscriptionId = $SubscriptionId
    DeploymentName = $DeploymentName
    ManagementGroupIds = $normalizedManagementGroupIds
    ScheduleEnabled = [bool] $EnableSchedule
    AutomationAccountResourceId = [string] $outputs.automationAccountResourceId.value
    ScannerIdentityPrincipalId = [string] $outputs.scannerIdentityPrincipalId.value
    ScannerRunbookName = [string] $outputs.scannerRunbookName.value
    ScannerScheduleName = [string] $outputs.scannerScheduleName.value
    PostgresHost = [string] $outputs.postgresHost.value
    PostgresDatabaseName = [string] $outputs.postgresDatabaseName.value
}
