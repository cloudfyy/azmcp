# Deploy the MCP control plane

This directory contains the subscription-scoped Bicep entry point for the MCP control plane:

- [main.bicep](main.bicep)
- [main.bicepparam](main.bicepparam)
- App Service, Automation Account, PostgreSQL, and authorization-reader modules in
  [modules/](modules/)

The deployment creates or reconciles:

- the Windows MCP Web App and App Service Plan;
- the PostgreSQL Flexible Server, database, Entra administrator, and optional Azure-services
  firewall rule;
- the Automation Runbook shell, runtime environment, and optional schedule;
- Reader assignments for configured scan subscriptions.

Run all commands from the repository root.

## 1. Prerequisites

Install or verify:

- Azure CLI with Bicep support;
- PowerShell 7;
- the .NET SDK from [global.json](../../global.json).

The deployment identity needs permission to deploy subscription-scoped nested deployments and
resources in the target resource group. It also needs role-assignment permissions when
`scanSubscriptionIds` is populated.

The target resource group must already exist. This template uses an `existing` resource-group
reference and does not create it.

## 2. Sign in and create the resource group

```powershell
$SubscriptionId = '<subscription-id>'
$TenantId = '<tenant-id>'
$ResourceGroupName = '<resource-group-name>'
$Location = 'chinanorth3'
$ControlPlaneDeploymentName = 'azmcp-control-plane'

az cloud set --name AzureChinaCloud
az login --tenant $TenantId
az account set --subscription $SubscriptionId

az group show `
  --subscription $SubscriptionId `
  --name $ResourceGroupName `
  --output json

# Run this only when the resource group does not exist.
az group create `
  --subscription $SubscriptionId `
  --name $ResourceGroupName `
  --location $Location
```

## 3. Prepare the Entra server application

Create or reconcile the MCP server application:

```powershell
& .\scripts\Configure-McpEntraServerApp.ps1
```

To manage an existing application explicitly:

```powershell
& .\scripts\Configure-McpEntraServerApp.ps1 `
  -ApplicationId '<mcp-server-client-id>'
```

Record its Client ID as `mcpServerClientId`. It is not a client secret.

## 4. Fill in the parameter file

Edit [main.bicepparam](main.bicepparam). Values left empty intentionally must be supplied.

Required for the control plane:

| Parameter | Required value |
| --- | --- |
| `resourceGroupName` | Existing resource-group name |
| `tenantId` | Microsoft Entra tenant ID |
| `mcpServerClientId` | MCP server Entra application Client ID |
| `postgresServerName` | PostgreSQL Flexible Server name |
| `postgresEntraAdministratorObjectId` | Existing Entra user/group/service-principal object ID |
| `postgresEntraAdministratorPrincipalName` | Principal display name or UPN |

Optional Web App naming:

```bicep
param mcpWebAppName = '' // Empty uses the generated name.
```

If supplied, the Web App name must contain 2 to 60 characters and be globally available.

PostgreSQL includes an Azure-services firewall exception by default:

```bicep
param enablePostgresAllowAzureServices = true
```

This setting explicitly creates the `0.0.0.0` firewall rule; it is not an implicit PostgreSQL
default. Set it to `false` when the rule must not be created. If the rule was created by an earlier
incremental deployment, delete it manually before or after redeploying with `false`.

### Choose the Automation Account mode

Create a new account:

```bicep
param userExistsAutomationAccount = false
param newAutoamtionAccountName = '<new-automation-account-name>'
param existAutomationAccountId = ''
```

Use an existing account:

```bicep
param userExistsAutomationAccount = true
param newAutoamtionAccountName = ''
param existAutomationAccountId = '/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Automation/automationAccounts/<name>'
```

The existing account is not created or modified. The deployment still creates or reconciles its
Runbook resources and optional Reader assignments. It must have a system-assigned managed identity.

### Optional VNet integration

VNet integration is disabled by default. To enable it:

```bicep
param enableMcpAppVnetIntegration = true
param mcpAppVnetResourceId = '/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Network/virtualNetworks/<vnet>'
param mcpAppSubnetResourceId = '/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Network/virtualNetworks/<vnet>/subnets/<subnet>'
```

The subnet must already be delegated and prepared for App Service regional VNet integration.

### Scanner and schedule

`scanSubscriptionIds` controls the Reader assignments and the subscriptions scanned by the
Runbook. The schedule remains disabled by default:

```bicep
param scanSubscriptionIds = ['<subscription-id>']
param enableScannerSchedule = false
```

Enable the schedule only after a successful manual Runbook execution. When
`enableScannerSchedule=true`, `scanSubscriptionIds` cannot be empty and
`scannerScheduleStartTime` must be a future UTC time.

## 5. Validate and preview the Bicep deployment

```powershell
az bicep build `
  --file .\infra\control-plane\main.bicep `
  --stdout `
  --only-show-errors

az bicep build-params `
  --file .\infra\control-plane\main.bicepparam `
  --stdout `
  --only-show-errors

az deployment sub what-if `
  --subscription $SubscriptionId `
  --location $Location `
  --name $ControlPlaneDeploymentName `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam
```

Review the resource group, Web App name, PostgreSQL settings, Automation Account mode, and any
role assignments before continuing.

## 6. Deploy the infrastructure

```powershell
az deployment sub create `
  --subscription $SubscriptionId `
  --location $Location `
  --name $ControlPlaneDeploymentName `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam
```

Capture the outputs:

```powershell
$ControlOutputs = az deployment sub show `
  --subscription $SubscriptionId `
  --name $ControlPlaneDeploymentName `
  --query 'properties.outputs' `
  --output json |
  ConvertFrom-Json

$McpWebAppName = $ControlOutputs.webAppName.value
$McpHostName = $ControlOutputs.webAppHostName.value
$PostgresPrincipalName = $ControlOutputs.postgresPrincipalName.value
$McpManagedIdentityObjectId = $ControlOutputs.webAppPrincipalId.value
$PostgresDatabaseName = $ControlOutputs.postgresDatabaseName.value
$AutomationAccountResourceId = $ControlOutputs.automationAccountResourceId.value
```

The Bicep deployment does not publish application code, upload the Runbook body, apply SQL
migrations, or create the PostgreSQL Entra role and grants.

Client-specific PostgreSQL firewall rules are not managed by this Bicep. Add the required rules
manually before running migrations from a client network that is not otherwise permitted.

## 7. Initialize PostgreSQL

1. Connect as the configured PostgreSQL Entra administrator.
2. Apply migrations from [../postgres/](../postgres/) in numeric order, from `000` through `006`.
3. Create the MCP Web App managed-identity principal and apply its minimum grants.

Use the deployment outputs and the complete SQL procedure in
[PostgreSQL control principal](../../docs/postgres-control-principal.md).

When `postgresPrincipalName` is empty, the resolved role name is the final MCP Web App name. Any
change to that name requires matching PostgreSQL role creation and grants.

## 8. Build and publish the MCP application

```powershell
$PublishPath = '.\.work\publish'
$ZipPath = '.\.work\azmcp-appservice.zip'

dotnet restore .\Azmcp.slnx
dotnet build .\Azmcp.slnx --no-restore
dotnet test `
  --project .\tests\Azmcp.Server.Tests\Azmcp.Server.Tests.csproj `
  --no-restore `
  --filter-not-trait 'TestType=Live'
pwsh -NoProfile -File .\tests\inventory-runbook.Tests.ps1

if (Test-Path -LiteralPath $PublishPath) {
    Remove-Item -LiteralPath $PublishPath -Recurse -Force
}

dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj `
  -c Release `
  --no-self-contained `
  -p:UseAppHost=false `
  -o $PublishPath

Compress-Archive `
  -Path (Join-Path $PublishPath '*') `
  -DestinationPath $ZipPath `
  -Force
```

Deploy and restart:

```powershell
az webapp deploy `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $McpWebAppName `
  --src-path $ZipPath `
  --type zip `
  --restart false

az webapp restart `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $McpWebAppName
```

## 9. Publish and run the inventory Runbook

Upload and publish the local Runbook body:

```powershell
pwsh -NoProfile -File .\scripts\Deploy-InventoryRunbook.ps1 `
  -AutomationAccountResourceId $AutomationAccountResourceId
```

Run a manual Automation job first and verify it writes a completed inventory generation. Enable
`enableScannerSchedule` and redeploy only after the manual run succeeds.

## 10. Verify the deployment

Check the service:

```powershell
az webapp show `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $McpWebAppName `
  --query '{state:state,hostName:defaultHostName,httpsOnly:httpsOnly}' `
  --output json

Invoke-WebRequest "https://$McpHostName/health"
Invoke-WebRequest "https://$McpHostName/.well-known/oauth-protected-resource/mcp"
```

Expected results:

- the Web App is `Running`;
- HTTPS-only is enabled;
- `/health` returns HTTP 200;
- the protected-resource metadata endpoint returns HTTP 200;
- anonymous `/mcp` access returns HTTP 401 with a `WWW-Authenticate` challenge.

Then deploy isolation RBAC separately:

- production: [production authorization runbook](../authorization/prod.md)
- test: [test authorization runbook](../authorization/test.md)

Use preview-only isolation smoke tests until the separate target, RBAC, ticket, and approval
requirements have been completed.
