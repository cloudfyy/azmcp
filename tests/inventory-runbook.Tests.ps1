#Requires -Version 7

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$runbook = Join-Path $root 'runbooks\Scan-AzurePublicInventory.ps1'
$deployScript = Join-Path $root 'scripts\Deploy-InventoryRunbook.ps1'
$bicep = Join-Path $root 'infra\control-plane\main.bicep'
$inventorySchema = Join-Path $root 'infra\postgres\000-inventory-schema.sql'

foreach ($file in @($runbook, $deployScript)) {
    $tokens = $null
    $errors = $null
    [void] [System.Management.Automation.Language.Parser]::ParseFile(
        $file, [ref] $tokens, [ref] $errors)
    if ($errors.Count -gt 0) {
        throw "$file has $($errors.Count) PowerShell parse error(s)."
    }
}

$schema = Get-Content -LiteralPath $inventorySchema -Raw
foreach ($expected in @(
        'CREATE SCHEMA IF NOT EXISTS inventory',
        'CREATE TABLE IF NOT EXISTS inventory.generations',
        'CREATE TABLE IF NOT EXISTS inventory.mappings',
        'CREATE TABLE IF NOT EXISTS inventory.scan_log',
        'mapping_id uuid PRIMARY KEY',
        'ip_address inet',
        'inventory_generations_status_completed_idx',
        'inventory_mappings_generation_ip_idx',
        'inventory_mappings_generation_hostname_idx',
        'inventory_scan_log_generation_time_idx'
    )) {
    if (-not $schema.Contains($expected, [StringComparison]::Ordinal)) {
        throw "The inventory schema migration is missing '$expected'."
    }
}

$selfTestOutput = & $runbook -SelfTest
if ($selfTestOutput -notcontains 'Runbook self-tests passed.') {
    throw 'The inventory Runbook self-test failed.'
}

$help = Get-Help -Name $runbook -Full
if (-not $help.Synopsis -or -not $help.Description) {
    throw 'The inventory Runbook is missing comment-based help.'
}

$previousPreference = $PSNativeCommandUseErrorActionPreference
try {
    $PSNativeCommandUseErrorActionPreference = $false
    $null = & az bicep build --file $bicep --stdout --only-show-errors
    if ($LASTEXITCODE -ne 0) {
        throw 'The scanner Bicep template did not compile.'
    }
}
finally {
    $PSNativeCommandUseErrorActionPreference = $previousPreference
}

Write-Output 'Inventory Runbook tests passed.'
