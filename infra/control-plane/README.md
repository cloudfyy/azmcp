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
- the Automation Runbook shell, runtime environment, and optional schedule.

Run all commands from the repository root.

## 1. Prerequisites

Install or verify:

- Azure CLI with Bicep support;
- PowerShell 7;
- the .NET SDK from [global.json](../../global.json).

The deployment identity needs permission to deploy subscription-scoped nested deployments and
resources in the target resource group. The scanner's management-group Reader assignment is a
separate governance deployment.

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

Record the deployment name before applying. It is the lookup key used by later PostgreSQL,
application, and Runbook steps, but it is not an immutable run identifier: reusing the name makes
`az deployment sub show` return the newer record. After every apply, preserve a create-only receipt
containing the timestamp, correlation ID, template hash, and outputs as described in
[the deployment guide](../../docs/control-plane-deployment.md).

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
Runbook resources. It must have a system-assigned managed identity.

### Optional VNet integration

VNet integration is disabled by default. To enable it:

```bicep
param enableMcpAppVnetIntegration = true
param mcpAppVnetResourceId = '/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Network/virtualNetworks/<vnet>'
param mcpAppSubnetResourceId = '/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Network/virtualNetworks/<vnet>/subnets/<subnet>'
```

The subnet must already be delegated to `Microsoft.Web/serverFarms` and prepared for App Service
regional VNet integration. See the [subnet delegation checks and recovery steps](../../docs/control-plane-deployment.md#check-the-vnet-integration-subnet)
if deployment reports a missing delegation.
Enabling integration also disables public network access; disabling integration enables it.
VNet integration provides outbound connectivity, not private inbound access. Configure a separate
App Service private endpoint, private DNS, and client connectivity before enabling this option,
or the MCP, health, and SCM endpoints will no longer be reachable.
This template does not create the private endpoint or DNS configuration.

### Scanner and schedule

`scanManagementGroupIds` controls the management groups and descendant subscriptions scanned by
the Runbook. The template does not deploy a schedule by default:

```bicep
param scanManagementGroupIds = ['<approved-management-group-id>']
param enableScannerSchedule = false
```

Enable the schedule only after a successful manual Runbook execution. When
`enableScannerSchedule=true`, `scanManagementGroupIds` cannot be empty and
`scannerScheduleStartTime` must be a future UTC time.

Setting `enableScannerSchedule=false` in an incremental deployment does not stop or remove
existing schedules or job schedule links. When upgrading an existing scanner, separately disable
the old schedule or unlink it from the Runbook before deployment. Before restoring scheduled runs,
verify that no old or duplicate links remain active.

Assign the built-in Reader role to `scannerIdentityPrincipalId` at each approved non-root
management group through the separately reviewed
[`authorization/assignments/mg.bicep`](../authorization/assignments/mg.bicep) deployment. Pass
`/providers/Microsoft.Authorization/roleDefinitions/acdd72a7-3385-48ef-bd42-f606fba81ae7`
as `roleDefinitionId`. Do not deploy the assignment at Tenant Root.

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

Review the resource group, Web App name, PostgreSQL settings, and Automation Account mode before
continuing.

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

Run [`Test-ControlPlaneDeployment.ps1`](../../scripts/Test-ControlPlaneDeployment.ps1) after the
infrastructure apply to preserve the deployment receipt and again after SQL, ZIP, and Runbook
publication for the complete `PASS`/`WARN`/`FAIL` audit. The first run is expected to warn about
stages that have not yet been completed.

Client-specific PostgreSQL firewall rules are not managed by this Bicep. Add the required rules
manually before running migrations from a client network that is not otherwise permitted.
