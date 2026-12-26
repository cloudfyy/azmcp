#Requires -Version 7

[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [guid] $SubscriptionId,
    [Parameter(Mandatory)]
    [ValidatePattern('^[A-Za-z0-9-]{8,40}$')]
    [string] $RunId,
    [Parameter(Mandatory)]
    [ValidatePattern('^[A-Za-z0-9._()\-]{1,90}$')]
    [string] $ResourceGroupName,
    [string] $Location = 'chinanorth3',
    [ValidateSet('WhatIf', 'Deploy')]
    [string] $Mode = 'WhatIf',
    [string] $EvidencePath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$templatePath = Join-Path $repositoryRoot 'infra/tests/application-gateway-target/main.bicep'
$deploymentName = "azmcp-agw-lab-$($RunId.ToLowerInvariant())"

function Invoke-AzJson {
    param([Parameter(Mandatory)][string[]] $ArgumentList)

    $az = Get-Command az -ErrorAction Stop
    $stderrPath = [IO.Path]::GetTempFileName()
    try {
        $output = @(& $az @ArgumentList 2> $stderrPath)
        $exitCode = $LASTEXITCODE
        $stderr = @(Get-Content -LiteralPath $stderrPath -ErrorAction SilentlyContinue)
    }
    finally {
        Remove-Item -LiteralPath $stderrPath -Force -ErrorAction SilentlyContinue
    }
    if ($exitCode -ne 0) {
        throw "Azure CLI failed: az $($ArgumentList -join ' ')`n$($stderr -join [Environment]::NewLine)"
    }

    $text = $output -join [Environment]::NewLine
    if ([string]::IsNullOrWhiteSpace($text)) { return $null }
    $text | ConvertFrom-Json -Depth 100
}

function Write-CreateOnlyJson {
    param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)] $Value)

    $fullPath = [IO.Path]::GetFullPath($Path)
    if (Test-Path -LiteralPath $fullPath) {
        throw "Evidence path already exists: $fullPath"
    }

    $parent = Split-Path -Parent $fullPath
    if ($parent -and -not (Test-Path -LiteralPath $parent -PathType Container)) {
        [void] (New-Item -ItemType Directory -Path $parent)
    }
    [IO.File]::WriteAllText(
        $fullPath,
        ($Value | ConvertTo-Json -Depth 100) + "`n",
        [Text.UTF8Encoding]::new($false))
}

if (-not (Test-Path -LiteralPath $templatePath -PathType Leaf)) {
    throw "Lab template not found: $templatePath"
}
if ($Mode -eq 'Deploy' -and [string]::IsNullOrWhiteSpace($EvidencePath)) {
    throw 'Deploy mode requires a create-only EvidencePath.'
}
if ($Mode -eq 'Deploy' -and (Test-Path -LiteralPath $EvidencePath)) {
    throw "Evidence path already exists: $([IO.Path]::GetFullPath($EvidencePath))"
}

$cloud = Invoke-AzJson -ArgumentList @('cloud', 'show', '--output', 'json', '--only-show-errors')
if ([string] $cloud.name -cne 'AzureChinaCloud') {
    throw "Azure CLI cloud must be AzureChinaCloud; current cloud is '$($cloud.name)'."
}
$account = Invoke-AzJson -ArgumentList @(
    'account', 'show', '--subscription', $SubscriptionId.ToString(),
    '--output', 'json', '--only-show-errors')
if ([guid] $account.id -ne $SubscriptionId) {
    throw 'Azure CLI returned a different subscription.'
}

$existingGroup = $null
$az = Get-Command az -ErrorAction Stop
$groupExistsArguments = @(
    'group', 'exists', '--subscription', $SubscriptionId.ToString(),
    '--name', $ResourceGroupName, '--output', 'tsv', '--only-show-errors')
$groupExists = @(& $az @groupExistsArguments 2>&1)
if ($LASTEXITCODE -ne 0) {
    throw "Could not check resource group existence: $($groupExists -join [Environment]::NewLine)"
}
if (($groupExists -join '').Trim() -eq 'true') {
    $existingGroup = Invoke-AzJson -ArgumentList @(
        'group', 'show', '--subscription', $SubscriptionId.ToString(), '--name', $ResourceGroupName,
        '--output', 'json', '--only-show-errors')
    if ([string] $existingGroup.tags.'azmcp-purpose' -cne 'application-gateway-isolation-lab' -or
        [string] $existingGroup.tags.'azmcp-run-id' -cne $RunId) {
        throw 'The resource group exists but is not owned by this exact lab run.'
    }
}

$arguments = @(
    'deployment', 'sub', $(if ($Mode -eq 'WhatIf') { 'what-if' } else { 'create' }),
    '--subscription', $SubscriptionId.ToString(),
    '--location', $Location,
    '--name', $deploymentName,
    '--template-file', $templatePath,
    '--parameters', "runId=$RunId", "resourceGroupName=$ResourceGroupName", "location=$Location",
    '--output', 'json', '--only-show-errors'
)
if ($Mode -eq 'WhatIf') {
    $arguments += '--no-pretty-print'
}

if (-not $PSCmdlet.ShouldProcess(
        "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroupName",
        "$Mode Application Gateway isolation lab")) {
    return
}

$result = Invoke-AzJson $arguments
if ($Mode -eq 'WhatIf') {
    $result
    return
}

$receipt = [ordered]@{
    schemaVersion = 1
    runId = $RunId
    cloud = [string] $cloud.name
    tenantId = [string] $account.tenantId
    subscriptionId = $SubscriptionId.ToString()
    resourceGroupName = $ResourceGroupName
    location = $Location
    deploymentName = $deploymentName
    deploymentId = [string] $result.id
    correlationId = [string] $result.properties.correlationId
    provisioningState = [string] $result.properties.provisioningState
    timestampUtc = [DateTimeOffset]::UtcNow.ToString('o')
    outputs = $result.properties.outputs
}
Write-CreateOnlyJson -Path $EvidencePath -Value $receipt
[pscustomobject] $receipt
