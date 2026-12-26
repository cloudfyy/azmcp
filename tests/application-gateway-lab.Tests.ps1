#Requires -Version 7

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$deployScript = Join-Path $root 'scripts/Deploy-ApplicationGatewayIsolationLab.ps1'
$removeScript = Join-Path $root 'scripts/Remove-ApplicationGatewayIsolationLab.ps1'
$template = Join-Path $root 'infra/tests/application-gateway-target/main.bicep'
$labModule = Join-Path $root 'infra/tests/application-gateway-target/modules/application-gateway-lab.bicep'
$gatewayModule = Join-Path $root 'infra/tests/application-gateway-target/modules/gateway.bicep'

foreach ($path in @($deployScript, $removeScript, $template, $labModule, $gatewayModule)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Application Gateway lab artifact was not found: $path"
    }
}

foreach ($path in @($deployScript, $removeScript)) {
    $tokens = $null
    $errors = $null
    [void] [System.Management.Automation.Language.Parser]::ParseFile(
        $path, [ref] $tokens, [ref] $errors)
    if ($errors.Count -gt 0) {
        throw "Script '$path' has $($errors.Count) PowerShell parse error(s)."
    }
}

$deploySource = Get-Content -LiteralPath $deployScript -Raw
foreach ($required in @(
        "[ValidateSet('WhatIf', 'Deploy')]",
        "[string] `$Mode = 'WhatIf'",
        "Azure CLI cloud must be AzureChinaCloud",
        "'azmcp-purpose'",
        "'azmcp-run-id'",
        'Deploy mode requires a create-only EvidencePath.',
        "'deployment', 'sub'",
        "`$arguments += '--no-pretty-print'"
    )) {
    if (-not $deploySource.Contains($required, [StringComparison]::Ordinal)) {
        throw "Deploy script is missing safety contract '$required'."
    }
}

$removeSource = Get-Content -LiteralPath $removeScript -Raw
foreach ($required in @(
        "ConfirmImpact = 'High'",
        "application-gateway-isolation-lab",
        'Refusing cleanup because the resource group ownership tags do not match this exact run.',
        "'group', 'show'",
        'group delete',
        'group wait',
        'verifiedAbsent = $true'
    )) {
    if (-not $removeSource.Contains($required, [StringComparison]::Ordinal)) {
        throw "Cleanup script is missing safety contract '$required'."
    }
}

$mainSource = Get-Content -LiteralPath $template -Raw
$labSource = Get-Content -LiteralPath $labModule -Raw
$gatewaySource = Get-Content -LiteralPath $gatewayModule -Raw
foreach ($required in @(
        "targetScope = 'subscription'",
        "'azmcp-purpose': 'application-gateway-isolation-lab'",
        "'azmcp-run-id': runId"
    )) {
    if (-not $mainSource.Contains($required, [StringComparison]::Ordinal)) {
        throw "Main template is missing '$required'."
    }
}
foreach ($required in @(
        "tier: 'Standard_v2'",
        "tier: 'WAF_v2'",
        "var standardSubnetName = 'agw-standard'",
        "var wafSubnetName = 'agw-waf'",
        "networkSecurityGroup:",
        "serviceName: 'Microsoft.Network/applicationGateways'",
        "state: 'Disabled'",
        "ApplicationGatewayWebApplicationFirewallPolicies@2024-05-01",
        "DenyDocumentationRangeOutbound",
        "linuxFxVersion: 'NODE|20-lts'"
    )) {
    if (-not $labSource.Contains($required, [StringComparison]::Ordinal)) {
        throw "Lab module is missing '$required'."
    }
}
foreach ($required in @(
        "@allowed([",
        "'Standard_v2'",
        "'WAF_v2'",
        "firewallPolicy:",
        "priority: 100",
        "pickHostNameFromBackendAddress: true"
    )) {
    if (-not $gatewaySource.Contains($required, [StringComparison]::Ordinal)) {
        throw "Gateway module is missing '$required'."
    }
}

Write-Output 'Application Gateway lab artifact tests passed.'
