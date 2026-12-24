#Requires -Version 7

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$runbook = Join-Path $root 'infra\runbooks\Scan-AzurePublicInventory.ps1'
$deployScript = Join-Path $root 'scripts\Deploy-InventoryRunbook.ps1'
$bicep = Join-Path $root 'infra\control-plane\main.bicep'
$inventorySchema = Join-Path $root 'infra\postgres\initialize-project.sql'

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
        'CREATE SCHEMA inventory',
        'CREATE TABLE inventory.generations',
        'CREATE TABLE inventory.mappings',
        'CREATE TABLE inventory.scan_log',
        'mapping_id uuid PRIMARY KEY',
        'ip_address inet',
        'inventory_generations_status_completed_idx',
        'inventory_mappings_generation_ip_idx',
        'inventory_mappings_generation_hostname_idx',
        'inventory_scan_log_generation_time_idx'
    )) {
    if (-not $schema.Contains($expected, [StringComparison]::Ordinal)) {
        throw "The inventory schema baseline is missing '$expected'."
    }
}

$selfTestOutput = & $runbook -SelfTest
if ($selfTestOutput -notcontains 'Runbook self-tests passed.') {
    throw 'The inventory Runbook self-test failed.'
}

$runbookSource = Get-Content -LiteralPath $runbook -Raw
foreach ($expected in @(
        '[string] $ManagementGroupIds',
        'managementGroups = @($ManagementGroupIdList)',
        '[int] $MaxHostNames = 50000'
    )) {
    if (-not $runbookSource.Contains($expected, [StringComparison]::Ordinal)) {
        throw "The inventory Runbook is missing '$expected'."
    }
}
foreach ($prohibited in @(
        '[string] $SubscriptionIds',
        'subscriptions = @($SubscriptionIdList)'
    )) {
    if ($runbookSource.Contains($prohibited, [StringComparison]::Ordinal)) {
        throw "The inventory Runbook still contains subscription-scoped input '$prohibited'."
    }
}

$help = Get-Help -Name $runbook -Full
if (-not $help.Synopsis -or -not $help.Description) {
    throw 'The inventory Runbook is missing comment-based help.'
}

$previousPreference = $PSNativeCommandUseErrorActionPreference
try {
    $PSNativeCommandUseErrorActionPreference = $false
    $compiledTemplateJson = & az bicep build --file $bicep --stdout --only-show-errors
    if ($LASTEXITCODE -ne 0) {
        throw 'The scanner Bicep template did not compile.'
    }

    $compiledTemplate = (
        $compiledTemplateJson -join [Environment]::NewLine
    ) | ConvertFrom-Json
    if (
        $compiledTemplate.parameters.PSObject.Properties.Name -notcontains 'scanManagementGroupIds' -or
        $compiledTemplate.parameters.PSObject.Properties.Name -contains 'scanSubscriptionIds'
    ) {
        throw 'The scanner Bicep parameters are not management-group scoped.'
    }
    $scannerDeployment = @(
        $compiledTemplate.resources | Where-Object { $_.name -eq 'azmcp-inventory-scanner' }
    )[0]
    if (
        $null -eq $scannerDeployment -or
        [string] $scannerDeployment.properties.parameters.managementGroupIds.value -cne
            "[variables('validatedScanManagementGroupIds')]"
    ) {
        throw 'The scanner deployment does not receive the validated management-group IDs.'
    }
    $accountDeployment = @(
        $compiledTemplate.resources | Where-Object { $_.name -eq 'azmcp-automation-account' }
    )[0]
    if (
        $null -eq $accountDeployment -or
        [string] $accountDeployment.condition -cne
            "[not(parameters('userExistsAutomationAccount'))]"
    ) {
        throw 'The Automation Account deployment is not conditional on the existing resource ID.'
    }

    $accountValidation = [string] $compiledTemplate.variables.validatedAutomationAccountResourceId
    foreach ($requiredValidation in @(
            'existAutomationAccountId is required when userExistsAutomationAccount is true.',
            'newAutoamtionAccountName must be empty when userExistsAutomationAccount is true.',
            'existAutomationAccountId must be empty when userExistsAutomationAccount is false.'
        )) {
        if (-not $accountValidation.Contains($requiredValidation, [StringComparison]::Ordinal)) {
            throw "The Automation Account mode is missing validation: $requiredValidation"
        }
    }

    $postgresDeployment = @(
        $compiledTemplate.resources | Where-Object { $_.name -eq 'azmcp-postgresql' }
    )[0]
    $allowAzureServicesRule = @(
        $postgresDeployment.properties.template.resources |
            Where-Object {
                $_.type -eq
                    'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules' -and
                $_.name -eq "[format('{0}/{1}', parameters('serverName'), 'allow-azure-services')]"
            }
    )[0]
    if (
        $null -eq $allowAzureServicesRule -or
        [string] $allowAzureServicesRule.condition -cne "[parameters('enableAllowAzureServices')]"
    ) {
        throw 'The PostgreSQL Azure-services firewall rule is not controlled by its enablement switch.'
    }

    $controlAppDeployment = @(
        $compiledTemplate.resources | Where-Object { $_.name -eq 'azmcp-control-app-service' }
    )[0]
    $webApp = @(
        $controlAppDeployment.properties.template.resources |
            Where-Object { $_.type -eq 'Microsoft.Web/sites' }
    )[0]
    if (
        $null -eq $webApp -or
        [string] $webApp.properties.virtualNetworkSubnetId -cne
            "[if(parameters('enableVnetIntegration'), variables('validatedSubnetResourceId'), null())]"
    ) {
        throw 'The control Web App VNet integration is not controlled by the enablement switch.'
    }
    if (
        [string] $controlAppDeployment.properties.parameters.enableVnetIntegration.value -cne
            "[parameters('enableMcpAppVnetIntegration')]" -or
        [string] $webApp.properties.publicNetworkAccess -cne
            "[if(parameters('enableVnetIntegration'), 'Disabled', 'Enabled')]"
    ) {
        throw 'The control Web App public network access is not disabled only when VNet integration is enabled.'
    }
    if (
        [string] $webApp.name -cne "[variables('webAppName')]" -or
        [string] $controlAppDeployment.properties.template.variables.webAppName -notlike
            "*parameters('mcpWebAppName')*"
    ) {
        throw 'The MCP Web App name is not controlled by mcpWebAppName.'
    }

    $vnetValidation = [string] $controlAppDeployment.properties.template.variables.validatedVnetResourceId
    $subnetValidation = [string] $controlAppDeployment.properties.template.variables.validatedSubnetResourceId
    foreach ($requiredValidation in @(
            'vnetResourceId is required when MCP Web App VNet integration is enabled.',
            'subnetResourceId is required when MCP Web App VNet integration is enabled.',
            'subnetResourceId must identify a subnet in vnetResourceId.'
        )) {
        if (
            -not $vnetValidation.Contains($requiredValidation, [StringComparison]::Ordinal) -and
            -not $subnetValidation.Contains($requiredValidation, [StringComparison]::Ordinal)
        ) {
            throw "The control Web App VNet integration is missing validation: $requiredValidation"
        }
    }
}
finally {
    $PSNativeCommandUseErrorActionPreference = $previousPreference
}

Write-Output 'Inventory Runbook tests passed.'
