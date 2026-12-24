#Requires -Version 7

[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string] $AutomationAccountResourceId,
    [Parameter(Mandatory)]
    [string[]] $ManagementGroupIds,
    [Parameter(Mandatory)]
    [string] $IdentityName,
    [string] $PostgresHost,
    [string] $PostgresDatabase = 'inventory',
    [string] $RunbookName = 'ScanAzurePublicInventory',
    [string] $ArmEndpoint = 'https://management.chinacloudapi.cn/',
    [ValidateRange(1, 32)]
    [int] $DnsParallelism = 12,
    [ValidateRange(1, 50000)]
    [int] $MaxHostNames = 50000,
    [ValidateRange(5, 720)]
    [int] $TimeoutMinutes = 180,
    [switch] $Publish
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$accountMatch = [regex]::Match(
    $AutomationAccountResourceId.TrimEnd('/'),
    '^/subscriptions/([^/]+)/resourceGroups/([^/]+)/providers/Microsoft\.Automation/automationAccounts/([^/]+)$',
    [System.Text.RegularExpressions.RegexOptions]::IgnoreCase
)
if (-not $accountMatch.Success) {
    throw 'AutomationAccountResourceId must be a full Automation Account resource ID.'
}
$subscriptionId = [guid] $accountMatch.Groups[1].Value
$automationAccountName = $accountMatch.Groups[3].Value
$accountId = $AutomationAccountResourceId.TrimEnd('/')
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
if ([string]::IsNullOrWhiteSpace($IdentityName)) {
    throw 'IdentityName is required.'
}
if ($Publish -and [string]::IsNullOrWhiteSpace($PostgresHost)) {
    throw 'PostgresHost is required when Publish is specified.'
}
if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
    throw 'Azure CLI was not found. Add az to PATH before running this script.'
}

$armToken = az account get-access-token --subscription $subscriptionId `
    --resource $ArmEndpoint --query accessToken -o tsv --only-show-errors
if ($LASTEXITCODE -ne 0 -or -not $armToken) {
    throw 'Unable to obtain an ARM access token from the active Azure CLI login.'
}
$headers = @{ Authorization = "Bearer $armToken" }
$jobId = [guid]::NewGuid()
$jobUri = $ArmEndpoint.TrimEnd('/') + $accountId + "/jobs/$jobId?api-version=2024-10-23"
$parameters = [ordered]@{
    ManagementGroupIds = $normalizedManagementGroupIds -join ','
    PostgresDatabase = $PostgresDatabase
    IdentityName = $IdentityName
    DnsParallelism = $DnsParallelism.ToString()
    MaxHostNames = $MaxHostNames.ToString()
    SkipDatabasePublish = (-not [bool] $Publish).ToString()
}
if ($Publish) {
    $parameters.PostgresHost = $PostgresHost
}
$body = [ordered]@{
    properties = [ordered]@{
        runbook = @{ name = $RunbookName }
        parameters = $parameters
    }
}
$action = if ($Publish) {
    'Start the Runbook and publish a complete inventory generation'
}
else {
    'Start the Runbook in collection-only mode'
}
if (-not $PSCmdlet.ShouldProcess("$RunbookName in $automationAccountName", $action)) {
    return
}

Write-Host "Starting Automation job $jobId..."
Invoke-RestMethod -Method Put -Uri $jobUri -Headers $headers `
    -ContentType 'application/json; charset=utf-8' `
    -Body ([System.Text.Encoding]::UTF8.GetBytes(
            ($body | ConvertTo-Json -Depth 10 -Compress))) | Out-Null

$deadline = [DateTimeOffset]::UtcNow.AddMinutes($TimeoutMinutes)
$terminalStates = @('Completed', 'Failed', 'Stopped', 'Suspended')
do {
    $job = Invoke-RestMethod -Method Get -Uri $jobUri -Headers $headers
    $status = [string] $job.properties.status
    Write-Host "Automation job status: $status"
    if ($status -in $terminalStates) {
        break
    }
    if ([DateTimeOffset]::UtcNow -ge $deadline) {
        throw "Automation job $jobId did not finish within $TimeoutMinutes minutes."
    }
    Start-Sleep -Seconds 10
} while ($true)

$streamUri = $ArmEndpoint.TrimEnd('/') + $accountId + "/jobs/$jobId/streams?api-version=2024-10-23"
$streamTexts = [System.Collections.Generic.List[string]]::new()
$next = $streamUri
while ($next) {
    $page = Invoke-RestMethod -Method Get -Uri $next -Headers $headers
    foreach ($stream in @($page.value)) {
        $text = [string] $stream.properties.streamText
        if (-not $text) {
            $streamId = [string] $stream.properties.jobStreamId
            if (-not $streamId -and $stream.id) {
                $streamId = ([string] $stream.id -split '/')[-1]
            }
            if ($streamId) {
                $detailUri = $ArmEndpoint.TrimEnd('/') + $accountId +
                    "/jobs/$jobId/streams/$streamId?api-version=2024-10-23"
                $detail = Invoke-RestMethod -Method Get -Uri $detailUri -Headers $headers
                $text = [string] $detail.properties.streamText
            }
        }
        if ($text) {
            $streamTexts.Add($text)
            Write-Host $text
        }
    }
    $next = [string] $page.nextLink
}

if ($status -ne 'Completed') {
    $exceptionText = [string] $job.properties.exception
    throw "Automation job $jobId ended in state '$status'. $exceptionText"
}
$summary = $null
foreach ($text in $streamTexts) {
    if ($text.TrimStart().StartsWith('{')) {
        try {
            $candidate = $text | ConvertFrom-Json
            if ($candidate.managementGroups -and $null -ne $candidate.mappings) {
                $summary = $candidate
            }
        }
        catch {
            # Non-summary output may contain braces and is retained as plain job output.
        }
    }
}
if ($null -eq $summary) {
    throw "Automation job $jobId completed without an inventory summary."
}
$actualManagementGroupIds = @($summary.managementGroups)
foreach ($managementGroupId in $normalizedManagementGroupIds) {
    if ($actualManagementGroupIds -notcontains $managementGroupId) {
        throw "Inventory summary does not contain management group '$managementGroupId'."
    }
}
if ([int] $summary.hostNames -gt $MaxHostNames) {
    throw "Inventory summary exceeds MaxHostNames: $($summary.hostNames)."
}

[PSCustomObject]@{
    JobId = $jobId
    Status = $status
    Published = [bool] $Publish
    ManagementGroupIds = $actualManagementGroupIds
    HostNames = [int] $summary.hostNames
    Mappings = [int] $summary.mappings
    UniqueIps = [int] $summary.uniqueIps
    GenerationId = [string] $summary.generationId
}
