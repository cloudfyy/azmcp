#Requires -Version 7

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$checker = Join-Path $root 'scripts\Test-ControlPlaneDeployment.ps1'
$tokens = $null
$parseErrors = $null
[void] [Management.Automation.Language.Parser]::ParseFile($checker, [ref] $tokens, [ref] $parseErrors)
if (@($parseErrors).Count -gt 0) {
    throw "Control-plane deployment checker has $(@($parseErrors).Count) parse error(s)."
}

$subscriptionId = '11111111-1111-1111-1111-111111111111'
$resourceGroup = 'rg-control'
$deploymentName = 'azmcp-control-plane'
$webAppName = 'app-azmcp-test'
$webAppId = "/subscriptions/$subscriptionId/resourceGroups/$resourceGroup/providers/Microsoft.Web/sites/$webAppName"
$postgresId = "/subscriptions/$subscriptionId/resourceGroups/$resourceGroup/providers/Microsoft.DBforPostgreSQL/flexibleServers/pg-azmcp"
$automationId = "/subscriptions/$subscriptionId/resourceGroups/$resourceGroup/providers/Microsoft.Automation/automationAccounts/aa-azmcp"
$hostName = 'app-azmcp-test.chinacloudsites.cn'
$principalId = '22222222-2222-2222-2222-222222222222'
$scannerPrincipalId = '33333333-3333-3333-3333-333333333333'
$global:AzmcpFixtureWorkerEnabled = 'true'

function global:az {
    [CmdletBinding()]
    param([Parameter(ValueFromRemainingArguments)][object[]] $ArgumentList)

    $global:LASTEXITCODE = 0
    $joined = @($ArgumentList | ForEach-Object { [string] $_ }) -join ' '
    $result = switch -Regex ($joined) {
        '^cloud show ' { @{ name = 'AzureChinaCloud' }; break }
        '^account show ' { @{ id = $subscriptionId }; break }
        '^deployment sub show ' {
            @{
                id = "/subscriptions/$subscriptionId/providers/Microsoft.Resources/deployments/$deploymentName"
                properties = @{
                    provisioningState = 'Succeeded'
                    timestamp = '2026-12-25T01:02:03Z'
                    correlationId = '44444444-4444-4444-4444-444444444444'
                    templateHash = '1234567890'
                    parameters = @{
                        enableScannerSchedule = @{ value = $false }
                        isolationEnabled = @{ value = $true }
                        isolationWorkerEnabled = @{ value = $true }
                    }
                    outputs = @{
                        subscriptionId = @{ value = $subscriptionId }
                        resourceGroupName = @{ value = $resourceGroup }
                        webAppName = @{ value = $webAppName }
                        webAppHostName = @{ value = $hostName }
                        webAppResourceId = @{ value = $webAppId }
                        webAppPrincipalId = @{ value = $principalId }
                        mcpEndpoint = @{ value = "https://$hostName/mcp" }
                        protectedResourceMetadataUrl = @{ value = "https://$hostName/.well-known/oauth-protected-resource/mcp" }
                        healthEndpoint = @{ value = "https://$hostName/health" }
                        postgresResourceId = @{ value = $postgresId }
                        postgresHost = @{ value = 'pg-azmcp.postgres.database.chinacloudapi.cn' }
                        postgresDatabaseName = @{ value = 'inventory' }
                        postgresPrincipalName = @{ value = $webAppName }
                        automationAccountResourceId = @{ value = $automationId }
                        scannerRunbookName = @{ value = 'ScanAzurePublicInventory' }
                        scannerIdentityPrincipalId = @{ value = $scannerPrincipalId }
                    }
                }
            }
            break
        }
        '^webapp show ' {
            @{
                id = $webAppId
                identity = @{ principalId = $principalId }
                defaultHostName = $hostName
                state = 'Running'
                httpsOnly = $true
                publicNetworkAccess = 'Enabled'
            }
            break
        }
        '^webapp config show ' {
            @{ alwaysOn = $true; healthCheckPath = '/health'; netFrameworkVersion = 'v10.0' }
            break
        }
        '^webapp config appsettings list ' {
            @(
                @{ name = 'AzureAuth__Cloud'; value = 'AzureChina' }
                @{ name = 'Isolation__Enabled'; value = 'true' }
                @{ name = 'Isolation__WorkerEnabled'; value = $global:AzmcpFixtureWorkerEnabled }
                @{ name = 'Isolation__PostgresHost'; value = 'pg-azmcp.postgres.database.chinacloudapi.cn' }
                @{ name = 'Isolation__PostgresDatabase'; value = 'inventory' }
                @{ name = 'Isolation__PostgresUsername'; value = $webAppName }
                @{ name = 'Isolation__ProtectedResourceIds__0'; value = $postgresId }
                @{ name = 'Isolation__ProtectedResourceIds__1'; value = $automationId }
                @{ name = 'Isolation__ProtectedResourceIds__2'; value = $webAppId }
            )
            break
        }
        '^rest --method get --url .*/runbooks/' {
            @{ properties = @{ state = 'Published' } }
            break
        }
        '^rest --method get --url .*/jobSchedules\?' {
            @{ value = @() }
            break
        }
        default { throw "Unexpected fixture Azure CLI call: $joined" }
    }
    $result | ConvertTo-Json -Depth 20
}

function global:Invoke-WebRequest {
    param($Uri, $Method, $MaximumRedirection, [switch] $SkipHttpErrorCheck, $TimeoutSec,
        $ContentType, $Headers, $Body)
    if (([uri] $Uri).AbsolutePath -ceq '/mcp') {
        if ([string] $Method -cne 'Post' -or $Headers['Mcp-Method'] -cne 'tools/list' -or
            [string] $Body -notlike '*"method":"tools/list"*') {
            throw 'The anonymous MCP challenge must use a valid tools/list POST.'
        }
        return [pscustomobject]@{ StatusCode = 401; Headers = @{ 'WWW-Authenticate' = 'Bearer resource_metadata="fixture"' } }
    }
    [pscustomobject]@{ StatusCode = 200; Headers = @{} }
}

$tempRoot = Join-Path $env:TEMP ("azmcp-control-check-{0}" -f [guid]::NewGuid().ToString('N'))
[void] (New-Item -ItemType Directory -Path $tempRoot)
try {
    $databasePath = Join-Path $tempRoot 'database.json'
    [IO.File]::WriteAllText($databasePath, (@{
                verified_version = '008'
                waf_check_validated = $true
                control_can_update_waf_reconciliation = $false
                result = 'UP_TO_DATE'
            } | ConvertTo-Json), [Text.UTF8Encoding]::new($false))

    $receiptPath = Join-Path $tempRoot 'receipt.json'
    $report = & $checker -SubscriptionId $subscriptionId -DeploymentName $deploymentName `
        -ExpectedResourceGroupName $resourceGroup -ExpectedWebAppResourceId $webAppId `
        -DeploymentReceiptPath $receiptPath -DatabaseVerificationPath $databasePath -PassThru
    if ($report.ExitCode -ne 0 -or $report.Failures -ne 0 -or $report.Warnings -ne 0 -or
        -not (Test-Path -LiteralPath $receiptPath -PathType Leaf)) {
        $unexpected = @($report.Checks | Where-Object Status -ne 'PASS' | ForEach-Object {
                "$($_.Status):$($_.Area)/$($_.Check) expected='$($_.Expected)' actual='$($_.Actual)' message='$($_.Message)'"
            }) -join '; '
        throw "Healthy fixture was not accepted: $unexpected"
    }
    $receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json
    if ($receipt.deploymentName -cne $deploymentName -or
        $receipt.correlationId -cne '44444444-4444-4444-4444-444444444444' -or
        $receipt.outputs.webAppResourceId -cne $webAppId) {
        throw 'Deployment receipt did not preserve the run identity and critical outputs.'
    }

    $global:AzmcpFixtureWorkerEnabled = 'false'
    $driftReport = & $checker -SubscriptionId $subscriptionId -DeploymentName $deploymentName `
        -DeploymentReceiptPath (Join-Path $tempRoot 'drift-receipt.json') `
        -DatabaseVerificationPath $databasePath -PassThru
    $workerCheck = @($driftReport.Checks | Where-Object Check -eq 'Isolation__WorkerEnabled')
    if ($driftReport.ExitCode -ne 20 -or $workerCheck.Count -ne 1 -or $workerCheck[0].Status -cne 'FAIL') {
        throw 'Worker configuration drift was not reported as a blocking mismatch.'
    }

    $overwriteReport = & $checker -SubscriptionId $subscriptionId -DeploymentName $deploymentName `
        -DeploymentReceiptPath $receiptPath -DatabaseVerificationPath $databasePath -PassThru
    $receiptCheck = @($overwriteReport.Checks | Where-Object Check -eq 'Receipt')
    if ($overwriteReport.ExitCode -ne 20 -or $receiptCheck.Count -ne 1 -or $receiptCheck[0].Status -cne 'FAIL') {
        throw 'An existing immutable deployment receipt was not protected from overwrite.'
    }
}
finally {
    Remove-Item -LiteralPath function:\global:az -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath function:\global:Invoke-WebRequest -ErrorAction SilentlyContinue
    Remove-Variable -Name AzmcpFixtureWorkerEnabled -Scope Global -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}

Write-Output 'Control-plane deployment checker tests passed (healthy, drift, immutable receipt).'
