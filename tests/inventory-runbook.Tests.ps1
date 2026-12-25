#Requires -Version 7

param([switch] $RunbookOnly)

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

function Test-ApplicationGatewayListenerInventory {
    # Load functions without entering the live Runbook path, then replace every I/O boundary.
    $null = . $runbook -SelfTest
    $subscription = '11111111-1111-1111-1111-111111111111'
    $networkId = "/subscriptions/$subscription/resourceGroups/rg/providers/Microsoft.Network"
    $gatewayId = "$networkId/applicationGateways/gateway"
    $otherOwnerId = "$networkId/loadBalancers/other"
    $publicIpId = "$networkId/publicIPAddresses/frontend"
    $secondPublicIpId = "$networkId/publicIPAddresses/second"
    $publicFrontend = "$gatewayId/frontendIPConfigurations/public"
    $secondFrontend = "$gatewayId/frontendIPConfigurations/second"
    $privateFrontend = "$gatewayId/frontendIPConfigurations/private"
    $unresolvedFrontend = "$gatewayId/frontendIPConfigurations/unresolved"
    $ip = '20.0.0.1'
    $secondIp = '20.0.0.2'
    $fixtures = @{
        PublicIps = @(
            @{ id = $publicIpId; name = 'frontend'; type = 'microsoft.network/publicipaddresses';
                subscriptionId = $subscription; ipAddress = $ip; prefix = ''; allocatedAddresses = @(); fqdn = ''; attachmentId = '' }
            @{ id = $secondPublicIpId; name = 'second'; type = 'microsoft.network/publicipaddresses';
                subscriptionId = $subscription; ipAddress = $secondIp; prefix = ''; allocatedAddresses = @(); fqdn = ''; attachmentId = '' }
        )
        Owners = @(
            @{
                id = $gatewayId; name = 'gateway'; type = 'microsoft.network/applicationgateways'; subscriptionId = $subscription
                properties = @{
                    frontendIPConfigurations = @(
                        @{ id = $publicFrontend; properties = @{ publicIPAddress = @{ id = $publicIpId.ToUpperInvariant() } } }
                        @{ id = $secondFrontend; properties = @{ publicIPAddress = @{ id = $secondPublicIpId } } }
                        @{ id = $privateFrontend; properties = @{ privateIPAddress = '10.0.0.5' } }
                        @{ id = $unresolvedFrontend; properties = @{ publicIPAddress = @{ id = "$networkId/publicIPAddresses/missing" } } }
                    )
                    httpListeners = @(
                        @{ properties = @{ frontendIPConfiguration = @{ id = $publicFrontend.ToUpperInvariant() };
                                protocol = 'Https'; hostName = 'Exact.Example.COM.';
                                hostNames = @('exact.example.com', 'alias.example.com', '*.example.com', 'app?.example.com',
                                    'https://url.example.com/path', 'bad-.example.com', $ip) } }
                        @{ properties = @{ frontendIPConfiguration = @{ id = $secondFrontend };
                                protocol = 'Http'; hostNames = @('redirect-source.example.com') } }
                        @{ properties = @{ frontendIPConfiguration = @{ id = $privateFrontend }; hostName = 'private.example.com' } }
                        @{ properties = @{ frontendIPConfiguration = @{ id = $unresolvedFrontend }; hostName = 'unresolved.example.com' } }
                        @{ properties = @{ frontendIPConfiguration = @{ id = "$gatewayId/frontendIPConfigurations/missing" };
                                hostName = 'unbound.example.com' } }
                        @{ properties = @{ frontendIPConfiguration = @{ id = $publicFrontend }; protocol = 'Http' } }
                        @{ properties = @{ frontendIPConfiguration = @{ id = $publicFrontend }; hostName = 'single.example.com' } }
                    )
                    redirectConfigurations = @(@{ properties = @{ targetUrl = 'https://redirect-target.example.com/' } })
                    backendAddressPools = @(@{ properties = @{ backendAddresses = @(@{ fqdn = 'backend.example.com' }) } })
                }
            }
            @{
                id = $otherOwnerId; name = 'other'; type = 'microsoft.network/loadbalancers'; subscriptionId = $subscription
                properties = @{ frontendIPConfigurations = @(@{ properties = @{ publicIPAddress = @{ id = $publicIpId } } }) }
            }
        )
    }

    function Invoke-ArmRequest {
        param($ArmEndpoint, $Uri)
        switch -CaseSensitive ($Uri) {
            '/providers/Microsoft.Management/managementGroups/offline?api-version=2021-04-01' {
                return @{ name = 'offline'; properties = @{ tenantId = '22222222-2222-2222-2222-222222222222' } }
            }
            'https://offline.invalid/providers/Microsoft.Management/managementGroups/offline/descendants?api-version=2020-05-01' {
                return @{ value = @(@{ id = "/subscriptions/$subscription" }); nextLink = $null }
            }
            default { throw "Unexpected ARM request in offline fixture: $Uri" }
        }
    }
    function Invoke-ResourceGraph {
        param($ArmEndpoint, $ManagementGroupIdList, $Query)
        if ($Query -ceq $script:SubscriptionCoverageQuery) {
            return @{ id = "/subscriptions/$subscription"; subscriptionId = $subscription }
        }
        foreach ($key in $script:Queries.Keys) {
            if ($script:Queries[$key] -ceq $Query) {
                if ($fixtures.ContainsKey($key)) {
                    $fixtures[$key]
                }
                return
            }
        }
        throw 'Unexpected Resource Graph query in offline fixture.'
    }
    function Resolve-InventoryHostName {
        throw 'Configured listener mappings must not use DNS resolution.'
    }
    function Publish-InventoryGeneration {
        param($PostgresHost, $PostgresDatabase, $PostgresTokenResource, $IdentityName,
            $GenerationId, $StartedAt, $Mappings, $Logs)

        $listenerRows = @($Mappings | Where-Object evidence_source -eq 'arg-application-gateway-listener-hostname')
        $expected = @{
            'exact.example.com' = @{ Ip = '20.0.0.1'; Listener = 0 }
            'alias.example.com' = @{ Ip = '20.0.0.1'; Listener = 0 }
            'redirect-source.example.com' = @{ Ip = '20.0.0.2'; Listener = 1 }
            'single.example.com' = @{ Ip = '20.0.0.1'; Listener = 6 }
        }
        if ($listenerRows.Count -ne $expected.Count -or
            @($Mappings | Where-Object hostname).Count -ne $expected.Count) {
            throw 'Only distinct literal hostnames from listeners bound to known public IPs should be mapped.'
        }
        foreach ($name in $expected.Keys) {
            $rows = @($listenerRows | Where-Object hostname -ceq $name)
            if ($rows.Count -ne 1 -or $rows[0].resource_id -cne $gatewayId -or
                $rows[0].ip_address -cne $expected[$name].Ip -or
                $rows[0].ingress_path -cne ('$.httpListeners[{0}].properties' -f $expected[$name].Listener)) {
                throw "Missing or incorrect Application Gateway listener evidence for ${name}: $(ConvertTo-Json -InputObject $rows -Compress)"
            }
        }
        $ipOwners = @($Mappings | Where-Object { $_.evidence_source -eq 'arg-public-ip-owner' -and $_.ip_address -eq '20.0.0.1' })
        if ($ipOwners.Count -ne 2 -or $ipOwners.resource_id -cnotcontains $gatewayId -or
            $ipOwners.resource_id -cnotcontains $otherOwnerId) {
            throw 'The existing shared IP owner rows should be preserved.'
        }
        'Verified Application Gateway listener inventory mappings.'
    }

    $scanOutput = Invoke-InventoryScan -ManagementGroupIdList 'offline' -ArmEndpoint 'https://offline.invalid/'
    if ($scanOutput -notcontains 'Verified Application Gateway listener inventory mappings.') {
        throw 'The offline scan did not validate its publication payload.'
    }
}

Test-ApplicationGatewayListenerInventory

function Test-ManagementGroupSubscriptionCoverage {
    $null = . $runbook -SelfTest
    $tenant = '00000000-0000-0000-0000-000000000001'
    $direct = '00000000-0000-0000-0000-000000000002'
    $nested = '00000000-0000-0000-0000-000000000003'
    $other = '00000000-0000-0000-0000-000000000004'
    $fixtureManagementPath = '/providers/Microsoft.Management/managementGroups'
    $fixtureArmBase = 'https://offline.invalid'
    $state = @{ Scenario = ''; Publishes = 0; AssetCalls = 0; PageCalls = 0 }

    function Invoke-ArmRequest {
        param($ArmEndpoint, $Uri, $Method = 'GET', $Body)
        switch ($Uri) {
            "${fixtureManagementPath}/parent?api-version=2021-04-01" {
                if ($state.Scenario -eq 'MissingTenant') { return @{ name = 'parent' } }
                return @{ name = 'parent'; properties = @{ tenantId = $tenant } }
            }
            "${fixtureManagementPath}/child?api-version=2021-04-01" {
                return @{ name = 'child'; properties = @{ tenantId = $tenant } }
            }
            "${fixtureManagementPath}/${tenant}?api-version=2021-04-01" {
                return @{ name = $tenant; properties = @{ tenantId = $tenant } }
            }
            "${fixtureArmBase}${fixtureManagementPath}/parent/descendants?api-version=2020-05-01" {
                if ($state.Scenario -eq 'Empty') { return '{"value":[],"nextLink":null}' | ConvertFrom-Json }
                if ($state.Scenario -eq 'ScopeLimit') {
                    return @{ value = @(1..10001 | ForEach-Object { @{ id = '/subscriptions/{0:x8}-0000-0000-0000-000000000001' -f $_ } }) }
                }
                $nextLink = "${fixtureArmBase}${fixtureManagementPath}/parent/descendants?api-version=2020-05-01&`$skiptoken=next"
                if ($state.Scenario -eq 'CrossHost') { $nextLink = $nextLink.Replace($fixtureArmBase, 'https://other.invalid') }
                return @{ value = @(@{ id = "${fixtureManagementPath}/child" }, @{ id = "/subscriptions/$direct" }); nextLink = $nextLink }
            }
            "${fixtureArmBase}${fixtureManagementPath}/parent/descendants?api-version=2020-05-01&`$skiptoken=next" {
                $state.PageCalls++
                if ($state.Scenario -eq 'RepeatedArmLink') { return @{ value = @(); nextLink = $Uri } }
                return @{ value = @(@{ id = "/subscriptions/$nested"; properties = @{ parent = @{ id = "${fixtureManagementPath}/child" } } }) }
            }
            "${fixtureArmBase}${fixtureManagementPath}/child/descendants?api-version=2020-05-01" {
                if ($state.Scenario -eq 'Empty') { return @{ value = @() } }
                return @{ value = @(@{ id = "/subscriptions/$nested" }) }
            }
            '/providers/Microsoft.ResourceGraph/resources?api-version=2022-10-01' {
                if ($Method -cne 'POST' -or ($Body.managementGroups -join ',') -cne 'parent,child' -or
                    $Body.Contains('subscriptions') -or $Body.options.allowPartialScopes -ne $false) {
                    throw 'Unexpected Resource Graph scope.'
                }
                if ($Body.query -cne $script:SubscriptionCoverageQuery) {
                    $state.AssetCalls++
                    if ($state.Scenario -eq 'MissingMetadata') { return @{ data = @() } }
                    if ($state.Scenario -eq 'AssetOutside') {
                        return @{ data = @(@{ subscriptionId = $other }); count = 1; totalRecords = 1; resultTruncated = 'false' }
                    }
                    return '{"data":[],"count":0,"totalRecords":0,"resultTruncated":"false"}' | ConvertFrom-Json
                }
                if ($state.Scenario -eq 'Missing') {
                    return @{ data = @(@{ id = "/subscriptions/$direct"; subscriptionId = $direct }); count = 1; totalRecords = 1; resultTruncated = 'false' }
                }
                if ($state.Scenario -eq 'Truncated') {
                    return @{ data = @(); count = 0; totalRecords = 2; resultTruncated = 'true' }
                }
                if (-not $Body.options['$skipToken']) {
                    return @{ data = @(@{ id = "/subscriptions/$direct"; subscriptionId = $direct }); '$skipToken' = 'next'; count = 1; totalRecords = 2; resultTruncated = 'false' }
                }
                if ($state.Scenario -eq 'RepeatedToken') {
                    return @{ data = @(); '$skipToken' = 'next'; count = 0; totalRecords = 2; resultTruncated = 'false' }
                }
                $second = if ($state.Scenario -eq 'Unexpected') { $other } else { $nested }
                return @{ data = @(@{ id = "/subscriptions/$second"; subscriptionId = $second }); count = 1; totalRecords = 2; resultTruncated = 'false' }
            }
            default { throw "Unexpected ARM request in coverage fixture: $Uri" }
        }
    }
    function Publish-InventoryGeneration {
        param($PostgresHost, $PostgresDatabase, $PostgresTokenResource, $IdentityName,
            $GenerationId, $StartedAt, $Mappings, $Logs)
        $state.Publishes++
        if ($Mappings.Count -ne 0) { throw 'The two verified subscriptions in this fixture have no public assets.' }
    }

    $r = @(Invoke-InventoryScan -ManagementGroupIdList 'parent', 'child' -ArmEndpoint $fixtureArmBase)
    $summary = $r[-1] | ConvertFrom-Json
    if ($state.Publishes -ne 1 -or $state.PageCalls -ne 1 -or $state.AssetCalls -ne 5 -or
        $summary.subscriptionCoverage.expected -ne 2 -or $summary.subscriptionCoverage.visible -ne 2 -or
        $summary.mappings -ne 0) {
        throw 'Expected full coverage of the direct and nested subscription, with overlap deduplicated and zero matching assets.'
    }
    $errors = [ordered]@{
        Missing = 'Missing: 1'
        Unexpected = 'unexpected: 1'
        CrossHost = 'Invalid or repeated management group descendants continuation'
        RepeatedArmLink = 'Invalid or repeated management group descendants continuation'
        ScopeLimit = 'exceeds 10000 subscriptions'
        Empty = 'No descendant subscriptions'
        MissingTenant = 'Cannot verify management group identity'
        TenantRoot = 'Tenant Root management group scanning is prohibited'
        Truncated = 'truncated result without a continuation token'
        RepeatedToken = 'repeated continuation token'
        AssetOutside = 'outside the verified subscription scope'
        MissingMetadata = 'invalid inventory pagination metadata'
    }
    foreach ($scenario in $errors.Keys) {
        $state.Scenario = $scenario
        $state.AssetCalls = 0
        $groups = if ($scenario -eq 'TenantRoot') { @($tenant) } else { @('parent', 'child') }
        $caught = $null
        try { $null = Invoke-InventoryScan -ManagementGroupIdList $groups -ArmEndpoint $fixtureArmBase }
        catch { $caught = $_.Exception.Message }
        $expectedCalls = if ($scenario -in 'AssetOutside', 'MissingMetadata') { 1 } else { 0 }
        if ($caught -notlike "*$($errors[$scenario])*" -or $state.Publishes -ne 1 -or $state.AssetCalls -ne $expectedCalls) {
            throw "Coverage fixture '$scenario' did not fail before publication: $caught"
        }
    }
    Write-Output "Management group subscription coverage tests passed (1 success, $($errors.Count) fail-closed scenarios)."
}

Test-ManagementGroupSubscriptionCoverage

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

if ($RunbookOnly) {
    Write-Output 'Inventory Runbook tests passed (Bicep checks skipped).'
    return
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
