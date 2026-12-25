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
$jobUri = $ArmEndpoint.TrimEnd('/') + $accountId + "/jobs/${jobId}?api-version=2024-10-23"
$parameters = [ordered]@{
    ManagementGroupIds = $normalizedManagementGroupIds -join ','
    ArmEndpoint = $ArmEndpoint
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

if ($Publish) {
    $localSource = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\infra\runbooks\Scan-AzurePublicInventory.ps1') -Raw
    $contentUri = $ArmEndpoint.TrimEnd('/') + $accountId +
        '/runbooks/' + [uri]::EscapeDataString($RunbookName) + '/content?api-version=2024-10-23'
    $publishedSource = Invoke-RestMethod -Method Get -Uri $contentUri -Headers $headers -MaximumRedirection 0
    if ($publishedSource -isnot [string] -or
        $publishedSource.Replace("`r`n", "`n").Trim() -cne $localSource.Replace("`r`n", "`n").Trim()) {
        throw 'The published Runbook differs from the local inventory source. Verify and publish the approved source before starting a database publication job.'
    }
}

Write-Host "Starting Automation job $jobId..."
Invoke-RestMethod -Method Put -Uri $jobUri -Headers $headers -MaximumRedirection 0 `
    -ContentType 'application/json; charset=utf-8' `
    -Body ([System.Text.Encoding]::UTF8.GetBytes(
            ($body | ConvertTo-Json -Depth 10 -Compress))) | Out-Null

$deadline = [DateTimeOffset]::UtcNow.AddMinutes($TimeoutMinutes)
$terminalStates = @('Completed', 'Failed', 'Stopped', 'Suspended')
do {
    $job = Invoke-RestMethod -Method Get -Uri $jobUri -Headers $headers -MaximumRedirection 0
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
$streamEndpoint = [uri] $streamUri
$streamTexts = [System.Collections.Generic.List[string]]::new()
$streamPages = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
$next = $streamUri
while ($next) {
    $pageUri = [uri]::new($streamEndpoint, $next)
    if ($pageUri.GetLeftPart([UriPartial]::Authority) -ine $streamEndpoint.GetLeftPart([UriPartial]::Authority) -or
        $pageUri.UserInfo -or $pageUri.Fragment -or $pageUri.AbsolutePath -ine $streamEndpoint.AbsolutePath -or
        -not $streamPages.Add($pageUri.AbsoluteUri)) {
        throw "Automation job $jobId returned an invalid or repeated stream continuation; inspect the original job."
    }
    $page = Invoke-RestMethod -Method Get -Uri $pageUri.AbsoluteUri -Headers $headers -MaximumRedirection 0
    foreach ($stream in @($page.value)) {
        $properties = $stream.properties.PSObject.Properties
        $text = if ($properties['streamText']) { [string] $properties['streamText'].Value } else { '' }
        if (-not $text) {
            $streamId = if ($properties['jobStreamId']) { [string] $properties['jobStreamId'].Value } else { '' }
            if (-not $streamId -and $stream.PSObject.Properties['id']) {
                $streamId = ([string] $stream.PSObject.Properties['id'].Value -split '/')[-1]
            }
            if ($streamId) {
                $detailUri = $ArmEndpoint.TrimEnd('/') + $accountId +
                    "/jobs/$jobId/streams/$([uri]::EscapeDataString($streamId))?api-version=2024-10-23"
                $detail = Invoke-RestMethod -Method Get -Uri $detailUri -Headers $headers -MaximumRedirection 0
                $bodyProperty = $detail.properties.PSObject.Properties['streamText']
                if ($bodyProperty) { $text = [string] $bodyProperty.Value }
            }
        }
        if ($text) {
            $streamTexts.Add($text)
            Write-Host $text
        }
    }
    $linkProperty = $page.PSObject.Properties['nextLink']
    $next = if ($linkProperty) { [string] $linkProperty.Value } else { '' }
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
$coverage = $summary.PSObject.Properties['subscriptionCoverage']
if (-not $coverage -or $null -eq $coverage.Value -or
    $coverage.Value.PSObject.Properties.Name -notcontains 'expected' -or
    $coverage.Value.PSObject.Properties.Name -notcontains 'visible' -or
    [int] $coverage.Value.expected -le 0 -or [int] $coverage.Value.expected -gt 10000 -or
    [int] $coverage.Value.expected -ne [int] $coverage.Value.visible) {
    throw "Automation job $jobId completed without verified subscription coverage. Check the published Runbook and inspect the original job before running again."
}

[PSCustomObject]@{
    JobId = $jobId
    Status = $status
    Published = [bool] $Publish
    ManagementGroupIds = $actualManagementGroupIds
    ExpectedSubscriptions = [int] $coverage.Value.expected
    VisibleSubscriptions = [int] $coverage.Value.visible
    HostNames = [int] $summary.hostNames
    Mappings = [int] $summary.mappings
    UniqueIps = [int] $summary.uniqueIps
    GenerationId = [string] $summary.generationId
}
