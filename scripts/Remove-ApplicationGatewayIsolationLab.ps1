#Requires -Version 7

[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)]
    [guid] $SubscriptionId,
    [Parameter(Mandatory)]
    [ValidatePattern('^[A-Za-z0-9-]{8,40}$')]
    [string] $RunId,
    [Parameter(Mandatory)]
    [ValidatePattern('^[A-Za-z0-9._()\-]{1,90}$')]
    [string] $ResourceGroupName,
    [Parameter(Mandatory)]
    [string] $EvidencePath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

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
    ($output -join [Environment]::NewLine) | ConvertFrom-Json -Depth 100
}

$fullEvidencePath = [IO.Path]::GetFullPath($EvidencePath)
if (Test-Path -LiteralPath $fullEvidencePath) {
    throw "Evidence path already exists: $fullEvidencePath"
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

$group = Invoke-AzJson -ArgumentList @(
    'group', 'show', '--subscription', $SubscriptionId.ToString(), '--name', $ResourceGroupName,
    '--output', 'json', '--only-show-errors')
if ([string] $group.tags.'azmcp-purpose' -cne 'application-gateway-isolation-lab' -or
    [string] $group.tags.'azmcp-run-id' -cne $RunId) {
    throw 'Refusing cleanup because the resource group ownership tags do not match this exact run.'
}

$resources = @(Invoke-AzJson -ArgumentList @(
    'resource', 'list', '--subscription', $SubscriptionId.ToString(),
    '--resource-group', $ResourceGroupName,
    '--query', '[].{id:id,type:type,name:name}', '--output', 'json', '--only-show-errors'))

if (-not $PSCmdlet.ShouldProcess(
        [string] $group.id,
        "Delete the exact Application Gateway isolation lab run $RunId")) {
    return
}

$az = Get-Command az -ErrorAction Stop
$deleteOutput = @(& $az group delete --subscription $SubscriptionId.ToString() `
    --name $ResourceGroupName --yes --no-wait --only-show-errors 2>&1)
if ($LASTEXITCODE -ne 0) {
    throw "Resource group deletion was not accepted: $($deleteOutput -join [Environment]::NewLine)"
}
$waitOutput = @(& $az group wait --subscription $SubscriptionId.ToString() `
    --name $ResourceGroupName --deleted --interval 15 --timeout 1800 --only-show-errors 2>&1)
if ($LASTEXITCODE -ne 0) {
    throw "Resource group deletion did not complete: $($waitOutput -join [Environment]::NewLine)"
}
$existsOutput = @(& $az group exists --subscription $SubscriptionId.ToString() `
    --name $ResourceGroupName --output tsv --only-show-errors 2>&1)
if ($LASTEXITCODE -ne 0 -or ($existsOutput -join '').Trim() -ne 'false') {
    throw 'Resource group still exists after the deletion wait completed.'
}

$receipt = [ordered]@{
    schemaVersion = 1
    runId = $RunId
    cloud = [string] $cloud.name
    tenantId = [string] $account.tenantId
    subscriptionId = $SubscriptionId.ToString()
    resourceGroupId = [string] $group.id
    resourceGroupName = $ResourceGroupName
    deletedResourceCount = $resources.Count
    deletedResources = $resources
    verifiedAbsent = $true
    completedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
}
$parent = Split-Path -Parent $fullEvidencePath
if ($parent -and -not (Test-Path -LiteralPath $parent -PathType Container)) {
    [void] (New-Item -ItemType Directory -Path $parent)
}
[IO.File]::WriteAllText(
    $fullEvidencePath,
    ($receipt | ConvertTo-Json -Depth 100) + "`n",
    [Text.UTF8Encoding]::new($false))
[pscustomobject] $receipt
