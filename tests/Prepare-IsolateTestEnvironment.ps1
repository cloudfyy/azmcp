#Requires -Version 7

[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string] $TargetAppServiceResourceId,
    [Parameter(Mandatory)]
    [string] $ControlAppServiceResourceId,
    [Parameter(Mandatory)]
    [string] $AutomationAccountResourceId,
    [Parameter(Mandatory)]
    [string] $PostgresServerResourceId,
    [string] $OutputPath = (Join-Path $PSScriptRoot 'isolate.testsettings.local.json')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$armResourcePattern = '^/subscriptions/[0-9a-fA-F-]{36}/resourceGroups/[^/]+/providers/[^/]+/[^/]+/[^/]+$'
$sitePattern = '/providers/Microsoft\.Web/sites/[^/]+$'
$automationPattern = '/providers/Microsoft\.Automation/automationAccounts/[^/]+$'
$postgresPattern = '/providers/Microsoft\.DBforPostgreSQL/flexibleServers/[^/]+$'

foreach ($value in @(
        $TargetAppServiceResourceId,
        $ControlAppServiceResourceId,
        $AutomationAccountResourceId,
        $PostgresServerResourceId
    )) {
    if ($value -notmatch $armResourcePattern) {
        throw "Expected an exact Azure resource ID: $value"
    }
}
if (($TargetAppServiceResourceId -notmatch $sitePattern) -or
    ($ControlAppServiceResourceId -notmatch $sitePattern) -or
    ($AutomationAccountResourceId -notmatch $automationPattern) -or
    ($PostgresServerResourceId -notmatch $postgresPattern)) {
    throw 'The test target and protected resource IDs must have the expected resource types.'
}

$protected = @(
    $ControlAppServiceResourceId.TrimEnd('/'),
    $AutomationAccountResourceId.TrimEnd('/'),
    $PostgresServerResourceId.TrimEnd('/')
)
if ($protected -contains $TargetAppServiceResourceId.TrimEnd('/')) {
    throw 'The isolation test target must not be one of the protected control-plane resources.'
}
if (@($protected | Select-Object -Unique).Count -ne $protected.Count) {
    throw 'Protected control-plane resource IDs must be distinct.'
}

$resolvedOutputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$settings = [ordered]@{
    targetAppServiceResourceId = $TargetAppServiceResourceId.TrimEnd('/')
    protectedResourceIds = $protected
}
if ($PSCmdlet.ShouldProcess($resolvedOutputPath, 'Write non-secret isolate test resource settings')) {
    $directory = Split-Path -Parent $resolvedOutputPath
    if (-not (Test-Path -LiteralPath $directory)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }
    $settings | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $resolvedOutputPath -Encoding utf8
    Write-Output "Isolate test settings written to $resolvedOutputPath. No credentials were stored."
}
