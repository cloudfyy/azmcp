# Deploy the App Service control plane

The control-plane template deploys the MCP server directly to a Windows App Service. It does not
deploy API Management. Clients connect to the Web App's `/mcp` endpoint and complete Microsoft
Entra authentication.

[`infra/control-plane/main.bicep`](../infra/control-plane/main.bicep) creates:

- a Windows App Service Plan;
- a .NET 10 Web App with a system-assigned managed identity;
- HTTPS-only and Always On settings for the PostgreSQL background worker;
- the `/health` health check;
- disabled FTP and SCM basic publishing credentials;
- the PostgreSQL Flexible Server, `inventory` database, Microsoft Entra administrator, and
  firewall rules using the existing server configuration;
- all MCP, Entra, PostgreSQL, isolation, and optional notification app settings;
- optional Web App diagnostics to an existing Log Analytics workspace;
- optional, exact-scope role assignments for approved target Web Apps;
- an Automation Account with system-assigned identity, secure networking/local-auth settings, the
  PowerShell 7.6 runtime environment, inventory Scanner Runbook shell, and optional recurring
  schedule;
- Reader role assignments for the Automation identity on each configured scan subscription.

The template manages existing `psql-probe-fakt2r6biig4k` and `aa-pgprobe-fakt2r6biig4k` resources in
place. If `aa-pgprobe-fakt2r6biig4k` is absent, the deployment creates the Automation Account,
system-assigned identity, PowerShell 7.6 runtime environment, and Runbook shell. If it already
exists, ARM reconciles the same Resource ID rather than creating a duplicate. Their names in
[`main.bicepparam`](../infra/control-plane/main.bicepparam) were verified in resource group
`pgsqltest` in subscription `4157b2d1-e1d0-4c44-8ef3-2bcda2f98d56`.

The PostgreSQL configuration in the unified parameter file reproduces the existing service:
PostgreSQL 16, `Standard_B1ms`, 32 GB Premium SSD/P4, 120 IOPS, zone 1, no high availability,
seven-day retention, system-managed encryption, and Microsoft Entra-only authentication.

## PostgreSQL SQL is not deployed by Bicep

Bicep reconciles the PostgreSQL server, `inventory` database, Entra administrator, and firewall
rules, but it does not execute PostgreSQL schema/data scripts. Apply the repository's SQL
migrations separately as a PostgreSQL administrator, then create the Entra principal and grants.

## Before deployment

Use Azure CLI in the Azure China cloud:

```powershell
az cloud set --name AzureChinaCloud
az login --tenant e8c0f7f4-ac60-41d9-84e5-947027d21034
```

The signed-in identity must be allowed to create and update Entra applications and service
principals, or it must own the existing server application. This directory permission is separate
from the Azure subscription permissions required to deploy the Bicep template.

Create or reconcile the single-tenant MCP server app registration with the repository script.
The script preserves unrelated scopes and roles, exposes the scopes required by delegated callers,
defines the two application roles, requests v2 access tokens, creates the enterprise application,
and sets `AZMCP_ENTRA_SERVER_CLIENT_ID` in the current PowerShell process.

```powershell
& .\scripts\Configure-McpEntraServerApp.ps1 -SetEnvironmentVariable
```

To manage an existing registration explicitly, pass its client ID:

```powershell
& .\scripts\Configure-McpEntraServerApp.ps1 `
  -ApplicationId '<server-application-client-id>' `
  -SetEnvironmentVariable
```

The result contains the Client ID, object ID, tenant ID, service-principal object ID, identifier
URI, delegated scopes, and application roles. The Client ID is not a secret; it is read by the
Bicep parameter file through `AZMCP_ENTRA_SERVER_CLIENT_ID`.

The current PostgreSQL administrator and approved client firewall range are deployment inputs and
are deliberately not committed:

```powershell
$env:AZMCP_POSTGRES_ENTRA_ADMIN_OBJECT_ID = '<entra-object-id>'
$env:AZMCP_POSTGRES_ENTRA_ADMIN_PRINCIPAL_NAME = '<entra-principal-name>'
$env:AZMCP_POSTGRES_CLIENT_FIREWALL_START = '<start-ip-address>'
$env:AZMCP_POSTGRES_CLIENT_FIREWALL_END = '<end-ip-address>'
```

The Entra app must expose the scopes and role described in
[the isolation guide](isolation-mcp.md#entra-permissions). Its Application ID URI is
`api://<server-application-client-id>`.

The server app registration does not request Microsoft Graph permissions or create a client
secret. The App Service uses its managed identity for ARM, PostgreSQL, and optional Graph
operations. A separate MCP client registration must request/consent to the delegated scopes, or
receive assignments for the application roles.

Apply the PostgreSQL migrations in numeric order, including
[`004-direct-resource-id.sql`](../infra/postgres/004-direct-resource-id.sql). A database
administrator must then create the App Service managed-identity principal and apply the minimum
grants. Follow [Configure the App Service PostgreSQL principal](postgres-control-principal.md) for
the exact principal name, object ID, SQL, and verification commands. Use the generated Web App name
as the principal name unless `postgresPrincipalName` is overridden.

## Preview and deploy

Validate and preview the template without changing Azure:

```powershell
az bicep build `
  --file .\infra\control-plane\main.bicep `
  --stdout `
  --only-show-errors

az deployment sub what-if `
  --subscription '4157b2d1-e1d0-4c44-8ef3-2bcda2f98d56' `
  --location 'chinanorth3' `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam
```

Deploy after reviewing the additive changes:

```powershell
az deployment sub create `
  --subscription '4157b2d1-e1d0-4c44-8ef3-2bcda2f98d56' `
  --location 'chinanorth3' `
  --name 'azmcp-control-plane' `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam
```

The deployment reconciles the existing PostgreSQL service, creates/reconciles App Service and
Automation resources, and configures all three. It does not publish application code, upload the
Runbook body, or create PostgreSQL database roles/grants.

## Publish the application

Publish the framework-dependent Windows package:

```powershell
dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj `
  -c Release `
  --no-self-contained `
  -p:UseAppHost=false `
  -o .\.work\publish

Compress-Archive `
  -Path .\.work\publish\* `
  -DestinationPath .\.work\azmcp-appservice.zip `
  -Force
```

Obtain the generated Web App name from the deployment output and deploy the package:

```powershell
$webAppName = az deployment sub show `
  --subscription '4157b2d1-e1d0-4c44-8ef3-2bcda2f98d56' `
  --name 'azmcp-control-plane' `
  --query 'properties.outputs.webAppName.value' `
  --output tsv

az webapp deploy `
  --subscription '4157b2d1-e1d0-4c44-8ef3-2bcda2f98d56' `
  --resource-group 'pgsqltest' `
  --name $webAppName `
  --src-path .\.work\azmcp-appservice.zip `
  --type zip
```

Verify the anonymous health endpoint and protected MCP metadata:

```powershell
$hostName = az webapp show `
  --subscription '4157b2d1-e1d0-4c44-8ef3-2bcda2f98d56' `
  --resource-group 'pgsqltest' `
  --name $webAppName `
  --query defaultHostName `
  --output tsv

Invoke-WebRequest "https://$hostName/health"
Invoke-WebRequest "https://$hostName/.well-known/oauth-protected-resource/mcp"
```

## Publish the inventory Runbook

The infrastructure deployment creates the Runbook shell, but its content is uploaded separately:

```powershell
pwsh -NoProfile -File .\scripts\Deploy-InventoryRunbook.ps1 `
  -SubscriptionId '4157b2d1-e1d0-4c44-8ef3-2bcda2f98d56' `
  -ResourceGroupName 'pgsqltest' `
  -AutomationAccountName 'aa-pgprobe-fakt2r6biig4k'
```

`enableScannerSchedule` remains false in the parameter file. Run a manual job and verify inventory
publication before enabling a schedule.

## Isolation target permissions

`isolationTargetAppNames` is empty by default, so the template does not grant the control identity
write access to any Web App. To enable approved targets in the same resource group, add their exact
top-level Web App names to this array and redeploy. The template then creates a narrowly scoped
custom role with only `Microsoft.Web/sites/read` and `Microsoft.Web/sites/write`, assigned at each
listed Web App resource. The deployment identity needs permission to create custom roles and role
assignments, typically Owner or User Access Administrator.

Do not add the control Web App itself. It is always included in
`Isolation__ProtectedResourceIds` and rejected by the application.
