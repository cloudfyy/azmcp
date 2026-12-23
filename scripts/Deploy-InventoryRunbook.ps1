#Requires -Version 7

[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Components')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Components')]
    [guid] $SubscriptionId,
    [Parameter(Mandatory, ParameterSetName = 'Components')]
    [string] $ResourceGroupName,
    [Parameter(Mandatory, ParameterSetName = 'Components')]
    [string] $AutomationAccountName,
    [Parameter(Mandatory, ParameterSetName = 'ResourceId')]
    [string] $AutomationAccountResourceId,
    [string] $RunbookName = 'ScanAzurePublicInventory',
    [string] $SourcePath = (Join-Path $PSScriptRoot '..\infra\runbooks\Scan-AzurePublicInventory.ps1'),
    [string] $ArmEndpoint = 'https://management.chinacloudapi.cn/'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($PSCmdlet.ParameterSetName -eq 'ResourceId') {
    $accountMatch = [regex]::Match(
        $AutomationAccountResourceId.TrimEnd('/'),
        '^/subscriptions/([^/]+)/resourceGroups/([^/]+)/providers/Microsoft\.Automation/automationAccounts/([^/]+)$',
        [System.Text.RegularExpressions.RegexOptions]::IgnoreCase
    )
    if (-not $accountMatch.Success) {
        throw 'AutomationAccountResourceId must be a full Automation Account resource ID.'
    }

    $SubscriptionId = [guid] $accountMatch.Groups[1].Value
    $ResourceGroupName = $accountMatch.Groups[2].Value
    $AutomationAccountName = $accountMatch.Groups[3].Value
}

if (-not (Test-Path -LiteralPath $SourcePath -PathType Leaf)) {
    throw "Runbook source was not found: $SourcePath"
}
$source = Get-Content -LiteralPath $SourcePath -Raw
$tokens = $null
$parseErrors = $null
[void] [System.Management.Automation.Language.Parser]::ParseInput($source, [ref] $tokens, [ref] $parseErrors)
if ($parseErrors.Count -gt 0) {
    throw "Runbook source has $($parseErrors.Count) PowerShell syntax error(s)."
}
$armToken = az account get-access-token --subscription $SubscriptionId `
    --resource $ArmEndpoint --query accessToken -o tsv --only-show-errors
if ($LASTEXITCODE -ne 0 -or -not $armToken) {
    throw 'Unable to obtain an ARM access token from the active Azure CLI login.'
}

$accountId = if ($PSCmdlet.ParameterSetName -eq 'ResourceId') {
    $AutomationAccountResourceId.TrimEnd('/')
}
else {
    "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroupName/providers/" +
        "Microsoft.Automation/automationAccounts/$AutomationAccountName"
}
$runbookUri = $ArmEndpoint.TrimEnd('/') + $accountId + "/runbooks/$RunbookName"
$headers = @{ Authorization = "Bearer $armToken" }

if ($PSCmdlet.ShouldProcess("$RunbookName in $AutomationAccountName", 'Upload and publish Runbook content')) {
    Invoke-RestMethod -Method Put -Uri "$runbookUri/draft/content?api-version=2024-10-23" `
        -Headers $headers -ContentType 'text/plain; charset=utf-8' `
        -Body ([System.Text.Encoding]::UTF8.GetBytes($source)) | Out-Null
    $publishedDraft = Invoke-RestMethod -Method Get `
        -Uri "$runbookUri/draft/content?api-version=2024-10-23" -Headers $headers
    if ($publishedDraft.Replace("`r`n", "`n").Trim() -cne
        $source.Replace("`r`n", "`n").Trim()) {
        throw 'The uploaded draft differs from the local Runbook source.'
    }
    Invoke-RestMethod -Method Post -Uri "$runbookUri/publish?api-version=2024-10-23" `
        -Headers $headers | Out-Null
    $state = Invoke-RestMethod -Method Get -Uri "${runbookUri}?api-version=2024-10-23" -Headers $headers
    if ($state.properties.state -ne 'Published') {
        throw "Runbook state is '$($state.properties.state)' after publishing."
    }
    [PSCustomObject]@{
        Runbook = $state.name
        State = $state.properties.state
        RuntimeEnvironment = $state.properties.runtimeEnvironment
        SourceBytes = [System.Text.Encoding]::UTF8.GetByteCount($source)
    }
}
