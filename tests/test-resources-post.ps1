#Requires -Version 7
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string] $DeploymentOutputPath,
    [string] $SettingsPath = (Join-Path $PSScriptRoot 'Azmcp.Server.Tests\testsettings.local.json')
)

$ErrorActionPreference = 'Stop'
$outputs = Get-Content -LiteralPath $DeploymentOutputPath -Raw | ConvertFrom-Json -AsHashtable
$settings = [ordered]@{}
foreach ($key in @('subscription', 'resourceGroup', 'location')) {
    if (!$outputs.ContainsKey($key) -or [string]::IsNullOrWhiteSpace($outputs[$key].value)) {
        throw "Deployment outputs must contain a nonempty '$key.value'."
    }
    $settings[$key] = $outputs[$key].value
}

$target = [System.IO.Path]::GetFullPath($SettingsPath)
if ($PSCmdlet.ShouldProcess($target, 'Write explicit live-test settings without credentials')) {
    $settings | ConvertTo-Json | Set-Content -LiteralPath $target -Encoding utf8
    Write-Output "Live-test settings written to $target. No Azure resource group has been created."
}
