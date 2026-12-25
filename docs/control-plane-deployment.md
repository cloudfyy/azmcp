# Deploy the App Service control plane

The control-plane template deploys the MCP server directly to a Windows App Service. It does not
deploy API Management. Clients connect to the Web App's `/mcp` endpoint and complete Microsoft
Entra authentication.

## Initialize deployment variables

Run this block once in the PowerShell session. Replace each `<...>` value with the target
environment value before running any command:

```powershell
$SubscriptionId = '<subscription-id>'
$ResourceGroupName = '<resource-group-name>'
$Location = '<azure-region>'
$TenantId = '<tenant-id>'
$ControlPlaneDeploymentName = 'azmcp-control-plane'
$PostgresAdminObjectId = '<postgres-entra-admin-object-id>'
$PostgresAdminPrincipalName = '<postgres-entra-admin-principal-name>'
$McpServerClientId = '<server-application-client-id>'
$PublishPath = '.\.work\publish'
$ZipPath = '.\.work\azmcp-appservice.zip'

az cloud set --name AzureChinaCloud
az login --tenant $TenantId
az account set --subscription $SubscriptionId
```

Treat `$ControlPlaneDeploymentName` as a required lookup key and record it in the change ticket.
The subscription deployment resource ID is derived from the subscription and this name; it does
not identify one immutable deployment occurrence. Reusing the same name replaces the deployment
record returned by `az deployment sub show`. Preserve the deployment timestamp, correlation ID,
template hash, and critical outputs immediately after every apply. Do not rely on terminal history
or the deployment name alone to recover these values later.

Fill these values into the corresponding empty entries in
[`main.bicepparam`](../infra/control-plane/main.bicepparam), or provide them as explicit
`--parameters` overrides during deployment. The `mcpServerClientId` comes from the server Entra
application, while the PostgreSQL values identify the selected Entra administrator. Configure
client IP firewall rules manually after deployment.

Keep this PowerShell session open. Later sections use variables derived from the deployed control
plane outputs.

[`infra/control-plane/main.bicep`](../infra/control-plane/main.bicep) creates:

- a Windows App Service Plan;
- a .NET 10 Web App with a system-assigned managed identity;
- HTTPS-only and Always On settings for the PostgreSQL background worker;
- the `/health` health check;
- disabled FTP and SCM basic publishing credentials;
- optional regional VNet integration to an existing delegated subnet;
- the PostgreSQL Flexible Server, configured application database, Microsoft Entra administrator,
  and optional `0.0.0.0` Azure-services firewall rule;
- all MCP, Entra, PostgreSQL, isolation, and optional notification app settings;
- optional Web App diagnostics to an existing Log Analytics workspace;
- no App Service or VM isolation role definition or target role assignments; those are governed
  separately so application deployment cannot grant organization-wide access;
- an optional Automation Account with system-assigned identity, secure networking/local-auth
  settings, plus the PowerShell 7.6 runtime environment, inventory Scanner Runbook shell, and
  optional recurring schedule;
- no management-group Reader assignment for the Automation identity; deploy that separately at
  each approved non-root management group.

Set `mcpWebAppName` when the MCP Web App needs an exact Azure name. Leave it empty
to generate a name from `workloadName`, `environmentName`, the resource group, and a stable suffix.
An explicitly supplied name must contain 2 to 60 characters and must be globally available in the
selected Azure cloud. If `postgresPrincipalName` is also empty, the deployment uses the final
Web App name as the PostgreSQL Entra role name.

The template manages the PostgreSQL server named in
[`main.bicepparam`](../infra/control-plane/main.bicepparam). For Automation, choose one mode:

- Set `userExistsAutomationAccount=false`, leave `existAutomationAccountId` empty, and provide
  `newAutoamtionAccountName`. The deployment creates the Automation Account with a system-assigned
  identity and secure account settings.
- Set `userExistsAutomationAccount=true`, leave `newAutoamtionAccountName` empty, and set
  `existAutomationAccountId` to the full ID of an existing Automation Account. The account
  resource is not created or modified. The template still reconciles the Runbook child resources
  and Reader assignments for the account's system-assigned identity.

The template rejects configurations that provide `newAutoamtionAccountName` and
`existAutomationAccountId` together, or that provide neither field required by the selected mode.

An existing Automation Account can be in another subscription or resource group. The deployment
identity must have permissions to read the account and deploy its child resources there, and the
account must already have a system-assigned identity. The Runbook upload commands below use the
resource ID directly.

Regional VNet integration is disabled by default. To enable it, set all three parameters together:

```bicep
param enableMcpAppVnetIntegration = true
param mcpAppVnetResourceId = '/subscriptions/<subscription-id>/resourceGroups/<network-rg>/providers/Microsoft.Network/virtualNetworks/<vnet-name>'
param mcpAppSubnetResourceId = '/subscriptions/<subscription-id>/resourceGroups/<network-rg>/providers/Microsoft.Network/virtualNetworks/<vnet-name>/subnets/<subnet-name>'
```

The subnet must already be prepared for App Service regional VNet integration. The template fails
deployment when either ID is omitted or the subnet does not belong to the supplied VNet. Leaving
the switch disabled leaves Web App VNet integration unset and public network access enabled.
Enabling it disables public network access. VNet integration provides outbound connectivity, not
private inbound access; configure a separate App Service private endpoint, private DNS, and client
connectivity before enabling it, or the MCP, health, and SCM endpoints will no longer be reachable.
The template does not create the private endpoint or DNS configuration.

### Check the VNet integration subnet

The integration subnet must be delegated to `Microsoft.Web/serverFarms`. A deployment failure
stating that the subnet "is missing a delegation to Microsoft.Web/serverFarms" means the App Service
could not integrate with the selected subnet. The template validates the resource ID format but
does not create or validate the Azure subnet delegation.

First confirm that the VNet and subnet names in `mcpAppVnetResourceId` and
`mcpAppSubnetResourceId` identify the intended resources; do not rely on their naming convention
alone. Inspect the exact subnet ID configured in `mcpAppSubnetResourceId`:

```powershell
$SubnetId = '<mcpAppSubnetResourceId>'
az network vnet subnet show `
  --ids $SubnetId `
  --query "{id:id, delegations:delegations, ipConfigurations:ipConfigurations}" `
  --output json
```

Check for `Microsoft.Web/serverFarms` in the returned delegations. If it is absent, coordinate
with the network owner before making changes. The subnet must be suitable for App Service
integration, and the identity performing the update needs permission to modify it. Do not change
an in-use or differently delegated subnet without assessing the impact; choose a suitable
separate subnet if necessary.

For a suitable subnet **with no existing delegations**, add the delegation:

```powershell
az network vnet subnet update `
  --ids $SubnetId `
  --delegations Microsoft.Web/serverFarms
```

`--delegations` sets the delegation list and can replace existing entries. If delegations already
exist, do not run the command as written; work with the network owner to resolve compatibility
and preserve any required configuration. Repeat the `subnet show` command to verify the result,
then rerun the subscription deployment command below. Setting a delegation alone does not provide
private inbound access to the Web App.

The PostgreSQL configuration in the unified parameter file reproduces the existing service:
PostgreSQL 16, `Standard_B1ms`, 32 GB Premium SSD/P4, 120 IOPS, zone 1, no high availability,
seven-day retention, system-managed encryption, and Microsoft Entra-only authentication.

## PostgreSQL SQL is not deployed by Bicep

Bicep reconciles the PostgreSQL server, application database, Entra administrator, and the
`allow-azure-services` rule when `enablePostgresAllowAzureServices=true` (the default). The
`0.0.0.0` rule is explicitly created by this template, not an implicit PostgreSQL default. Set the
switch to `false` to avoid creating it; remove an existing rule manually because incremental
redeployment does not delete resources omitted from the template. Add client-specific PostgreSQL
firewall rules manually. Bicep does not execute PostgreSQL schema/data scripts or create the
application Entra principals and grants; configure them separately as a PostgreSQL administrator.

## Before deployment

Use Azure CLI in the Azure China cloud:

```powershell
az cloud set --name AzureChinaCloud
az login --tenant $TenantId
az account set --subscription $SubscriptionId
```

The signed-in identity must be allowed to create and update Entra applications and service
principals, or it must own the existing server application. This directory permission is separate
from the Azure subscription permissions required to deploy the Bicep template.

Create or reconcile the single-tenant MCP server app registration with the repository script.
The script preserves unrelated scopes and roles, exposes the scopes required by delegated callers,
defines the two application roles, requests v2 access tokens, creates the enterprise application,
and returns the server application details.

```powershell
& .\scripts\Configure-McpEntraServerApp.ps1
```

To manage an existing registration explicitly, pass its client ID:

```powershell
& .\scripts\Configure-McpEntraServerApp.ps1 `
  -ApplicationId '<server-application-client-id>'
```

The result contains the Client ID, object ID, tenant ID, service-principal object ID, identifier
URI, delegated scopes, and application roles. The Client ID is not a secret. Set it as
`mcpServerClientId` in the Bicep parameter file or pass it explicitly during deployment.

The Entra app must expose the scopes and role described in
[the isolation guide](isolation-mcp.md#entra-permissions). Its Application ID URI is
`api://<server-application-client-id>`.

The server app registration does not request Microsoft Graph permissions or create a client
secret. The App Service uses its managed identity for ARM, PostgreSQL, and optional Graph
operations. A separate MCP client registration must request/consent to the delegated scopes, or
receive assignments for the application roles.

Follow the [PostgreSQL initialization guide](postgres-control-principal.md) to create or verify
both managed-identity principals and reach verified schema `008` before starting the current worker,
even if the WAF allowlist is empty. Use the recommended
[`upgrade-to-current.sql`](../infra/postgres/upgrade-to-current.sql) or the documented numbered
migration route, not both. For WAF enablement and rollback, see the [WAF rollout SOP](waf-008-rollout-sop.zh-CN.md).
The Chinese [PostgreSQL initialization and cleanup guide](postgres-initialization-cleanup.zh-CN.md)
provides a step-by-step initialization, validation, reset, and rebuild runbook.

## Preview and deploy

Validate and preview the template without changing Azure:

```powershell
az bicep build `
  --file .\infra\control-plane\main.bicep `
  --stdout `
  --only-show-errors

az deployment sub what-if `
  --subscription $SubscriptionId `
  --location $Location `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam
```

Deploy after reviewing the additive changes:

```powershell
az deployment sub create `
  --subscription $SubscriptionId `
  --location $Location `
  --name $ControlPlaneDeploymentName `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam
```

Immediately save a create-only deployment receipt. At this point the application package,
published Runbook, and PostgreSQL `008` evidence are not expected to be ready, so the checker
normally exits with warning code `10`; any `FAIL` is still a deployment blocker:

```powershell
$ReceiptDirectory = '.\.work\deployment-receipts'
$ReceiptStamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$InfrastructureReceipt = Join-Path $ReceiptDirectory "$ControlPlaneDeploymentName-$ReceiptStamp-infrastructure.json"

pwsh -NoProfile -File .\scripts\Test-ControlPlaneDeployment.ps1 `
  -SubscriptionId $SubscriptionId `
  -DeploymentName $ControlPlaneDeploymentName `
  -ExpectedResourceGroupName $ResourceGroupName `
  -DeploymentReceiptPath $InfrastructureReceipt `
  -SkipHttp `
  -SkipAutomation
```

The checker refuses to overwrite an existing receipt. Keep the receipt with the change record; it
contains resource IDs, principal IDs, endpoints and deployment metadata, but no access token or
database credential.

The deployment reconciles the existing PostgreSQL service and App Service, creates the Automation
Account only when no existing resource ID is supplied, and configures the Runbook child resources.
It does not publish application code, upload the Runbook body, or create PostgreSQL database
roles/grants.

Capture the deployment outputs for all later commands:

```powershell
$ControlOutputs = az deployment sub show `
  --subscription $SubscriptionId `
  --name $ControlPlaneDeploymentName `
  --query 'properties.outputs' `
  --output json | ConvertFrom-Json

$ControlWebAppName = $ControlOutputs.webAppName.value
$ControlHostName = $ControlOutputs.webAppHostName.value
$ControlPostgresPrincipalName = $ControlOutputs.postgresPrincipalName.value
$ControlManagedIdentityObjectId = $ControlOutputs.webAppPrincipalId.value
$PostgresDatabaseName = $ControlOutputs.postgresDatabaseName.value
$AutomationAccountResourceId = $ControlOutputs.automationAccountResourceId.value
$AutomationAccountName = ($AutomationAccountResourceId -split '/')[-1]
```

## Deployment and worker sequence

Use this order:

1. Prepare the Entra server application.
2. Deploy the control-plane Bicep template.
3. Initialize PostgreSQL and configure both managed-identity principals and grants.
4. Build, test, publish, and deploy the App Service package.
5. Restart and verify the MCP endpoint, App Service health, and background-worker startup.
6. Use the separate [organization RBAC deployment](organization-rbac.md) after the management
   group hierarchy and dedicated isolation identity are approved.
7. Upload and run the inventory Runbook before enabling its schedule.
8. Run a preview-only MCP smoke test. Do not confirm a write against a production target.

The PostgreSQL isolation worker is not a separate project, process, container, Function App, or
deployment artifact. `IsolationWorker` and the optional notification worker are registered
`BackgroundService` instances compiled into `azmcp-quar.dll`. Deploying the App Service package
deploys both workers at the same time.

The packaged `web.config` uses `hostingModel="outofprocess"`, so IIS/ANCM starts `dotnet
.\azmcp-quar.dll` as a Kestrel child process. The App Service and worker remain one deployment
unit and one managed identity. When the startup URL is not explicitly overridden, the application
uses ANCM's `ASPNETCORE_PORT` value. An explicitly configured `ASPNETCORE_URLS` value or `--urls`
argument takes precedence. Do not switch back to in-process hosting without validating on the
target Azure China App Service runtime.

## Build and test the App Service package

Run the offline checks from the repository root:

```powershell
dotnet restore .\Azmcp.slnx

dotnet build .\Azmcp.slnx `
  --no-restore

dotnet test `
  --project .\tests\Azmcp.Server.Tests\Azmcp.Server.Tests.csproj `
  --no-restore `
  --filter-not-trait 'TestType=Live'

pwsh -NoProfile -File .\tests\inventory-runbook.Tests.ps1
```

Publish the framework-dependent Windows package:

```powershell
if (Test-Path -LiteralPath $PublishPath) {
    Remove-Item -LiteralPath $PublishPath -Recurse -Force
}

if (Test-Path -LiteralPath $ZipPath) {
    Remove-Item -LiteralPath $ZipPath -Force
}

dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj `
  -c Release `
  --no-self-contained `
  -p:UseAppHost=false `
  -o $PublishPath

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}
```

Verify the App Service package before compressing or uploading it:

```powershell
$requiredFiles = @(
    'azmcp-quar.dll',
    'azmcp-quar.runtimeconfig.json',
    'appsettings.json',
    'web.config'
)

foreach ($file in $requiredFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $PublishPath $file) -PathType Leaf)) {
        throw "The publish package is missing $file."
    }
}

if (Test-Path -LiteralPath (Join-Path $PublishPath 'azmcp-quar.exe')) {
    throw 'The framework-dependent package unexpectedly contains an apphost executable.'
}

Compress-Archive `
  -Path (Join-Path $PublishPath '*') `
  -DestinationPath $ZipPath `
  -Force
```

The clean-output step is required. Do not publish over an existing directory: `dotnet publish`
does not reliably delete stale files, so an old self-contained `azmcp-quar.exe` or earlier demo
application can remain and be copied into the ZIP. Run the checks in one PowerShell session and
stop if any `throw` is raised; do not deploy the ZIP from a failed validation.

## Deploy the application and embedded workers

Deploy the ZIP package with the output-derived Web App name, and restart the process:

```powershell
az webapp deploy `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $ControlWebAppName `
  --src-path $ZipPath `
  --type zip `
  --restart false

az webapp restart `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $ControlWebAppName
```

The final restart is intentional: it ensures the process starts after the ZIP content, app
settings, managed identity, and PostgreSQL role are all ready.

## Verify the App Service and background workers

Verify the App Service and runtime configuration:

```powershell
az webapp show `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $ControlWebAppName `
  --query '{state:state,hostName:defaultHostName,httpsOnly:httpsOnly}' `
  --output json

az webapp config show `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $ControlWebAppName `
  --query '{alwaysOn:alwaysOn,netFrameworkVersion:netFrameworkVersion,healthCheckPath:healthCheckPath}' `
  --output json
```

Expected runtime values:

```text
state: Running
httpsOnly: true
alwaysOn: true
netFrameworkVersion: v10.0
healthCheckPath: /health
```

Verify the worker-related app settings without changing them:

```powershell
az webapp config appsettings list `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $ControlWebAppName `
  --query "[?name=='Isolation__Enabled' || name=='Isolation__WorkerEnabled' || name=='Isolation__PostgresHost' || name=='Isolation__PostgresDatabase' || name=='Isolation__PostgresUsername' || starts_with(name, 'Isolation__ProtectedResourceIds__') || name=='Isolation__Notification__Enabled' || name=='AzureAuth__Cloud'].{name:name,value:value}" `
  --output table
```

The committed parameter file currently expects:

- `Isolation__Enabled=true`;
- `Isolation__WorkerEnabled=true`;
- `Isolation__PostgresDatabase` matches `$PostgresDatabaseName`;
- `Isolation__PostgresUsername` matches `$ControlPostgresPrincipalName`;
- the `Isolation__ProtectedResourceIds__*` settings contain the PostgreSQL server, Automation
  Account, and control App Service resource IDs;
- `Isolation__Notification__Enabled=false`;
- `AzureAuth__Cloud=AzureChina`.
- `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`.

### Where these settings are defined

The values are layered in this order:

1. The application package contains baseline/default configuration in
   [`src/Azmcp.Server/appsettings.json`](../src/Azmcp.Server/appsettings.json).
2. [`infra/control-plane/main.bicepparam`](../infra/control-plane/main.bicepparam) supplies the
   deployment inputs:
   - `isolationEnabled`;
   - `isolationWorkerEnabled`;
   - `postgresDatabaseName`;
   - `postgresPrincipalName`;
   - `notificationEnabled`;
   - Entra, PostgreSQL, and other environment-derived values.
3. [`infra/control-plane/main.bicep`](../infra/control-plane/main.bicep) passes those inputs to the
   App Service module. It also derives the PostgreSQL host from the managed PostgreSQL resource.
4. [`infra/control-plane/modules/control-app-service.bicep`](../infra/control-plane/modules/control-app-service.bicep)
   converts them to environment variable names with double underscores and creates the App Service
   `Microsoft.Web/sites/config` resource named `appsettings`.
5. At runtime, ASP.NET Core loads `appsettings.json` and then overrides matching values from the
   App Service environment.

Examples:

```text
main.bicepparam isolationEnabled
  -> main.bicep isolationEnabled
  -> control-app-service.bicep Isolation__Enabled
  -> ASP.NET configuration key Isolation:Enabled

main.bicepparam isolationWorkerEnabled
  -> Isolation__WorkerEnabled
  -> ASP.NET configuration key Isolation:WorkerEnabled

postgresql.outputs.fullyQualifiedDomainName
  -> Isolation__PostgresHost
  -> ASP.NET configuration key Isolation:PostgresHost

empty postgresPrincipalName -> generated Web App name
  -> Isolation__PostgresUsername
  -> ASP.NET configuration key Isolation:PostgresUsername
```

`AzureAuth__Cloud` is intentionally fixed to `AzureChina` in the App Service module. Other
operational defaults, including worker intervals and retry counts, are also centralized in that
module.

In the Azure Portal, the deployed values are under:

```text
App Service
  -> Configuration
  -> Environment variables
  -> App settings
```

Manual Portal or CLI edits are possible, but the Bicep template is the source of truth. A later
control-plane deployment can replace manual app-setting edits. Prefer changing the corresponding
Bicep input/module setting and redeploying.

Verify the anonymous health endpoint and protected MCP metadata:

```powershell
Invoke-WebRequest "https://$ControlHostName/health"
Invoke-WebRequest "https://$ControlHostName/.well-known/oauth-protected-resource/mcp"
```

Expected results are HTTP 200. A request to `/mcp` without a bearer token must return HTTP 401 and
include a `WWW-Authenticate` challenge with the protected-resource metadata URL.

### Verify worker startup

The isolation worker starts when all of the following are true:

- `Isolation__Enabled=true`;
- `Isolation__WorkerEnabled=true`;
- the server is not started with `--read-only`;
- the App Service process starts successfully.

The notification worker is present in the same assembly, but it exits without polling unless both
notification processing is enabled and at least one recipient is configured. It is intentionally
inactive with the committed `notificationEnabled=false`.

Temporarily enable App Service filesystem logging and follow the process output:

```powershell
az webapp log config `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $ControlWebAppName `
  --application-logging filesystem `
  --level information

az webapp log tail `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $ControlWebAppName
```

Look for:

```text
PostgreSQL isolation worker started. WorkerId=...
Expired isolation previews completed. Count=...
```

The expiration message appears only when one or more previews were cleaned up in that poll.
Recurring messages such as `could not expire pending previews` or `could not claim an operation`
indicate a database or permission problem. Stop the stream with `Ctrl+C`. Application Insights or
Log Analytics is preferred for long-term retention.

Disable temporary filesystem logging after verification:

```powershell
az webapp log config `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $ControlWebAppName `
  --application-logging off
```

From `inventory` as the database administrator, verify worker-related application logs:

```sql
SELECT
    logged_at,
    level,
    source_kind,
    source_context,
    message
FROM isolation.service_logs
WHERE source_kind IN ('isolation-worker', 'notification-worker', 'mcp-command')
ORDER BY logged_at DESC
LIMIT 100;
```

The control App Service role can insert into `isolation.service_logs` and select only `log_id` for
idempotent conflict detection. It cannot select log messages or other content, so this
verification query must use the administrator connection.

## Isolation target permissions

The control-plane template never defines an isolation role or grants target access. This prevents an
application deployment identity from silently creating a broad management group role assignment.

Deploy the role definitions and role assignments as separate governance operations using the
[organization RBAC guide](organization-rbac.md). App Service and VM permissions are in separate
roles; assign only the resource-specific role required by the worker identity. Definitions can be
created at the approved production management group or test subscription. The production
management group must not be Tenant Root.

These assignments include the control plane. The worker identity can therefore write any App
Service or Function App in scope, including the control App Service; configure it in
`Isolation__ProtectedResourceIds` as an application guard, not an Azure RBAC denial.

## MCP preview smoke test

Connect an authorized MCP client to:

```text
https://$ControlHostName/mcp
```

The client must hold:

- delegated base scope `Mcp.Tools.Basic`, and
- delegated isolation scope `Mcp.Tools.Isolate`;

or the equivalent application roles.

Verify `tools/list` exposes `isolate_web_or_function_app` and `isolate_virtual_machine`. The
following example assumes an approved Web App or Function App target; use `isolate_virtual_machine`
for a VM. For the first smoke test, exercise only the read and planning path with `preview`:

```powershell
$ApprovedTestResourceId = '<approved-test-resource-id>'
$PreviewRequest = @{
    name = 'isolate_web_or_function_app'
    arguments = @{
        action = 'preview'
        target = $ApprovedTestResourceId
        ticket = '<approved-incident-or-test-ticket>'
    }
} | ConvertTo-Json -Depth 5

$PreviewRequest
```

Preview reads the ARM baseline and records an approval plan in PostgreSQL, but performs no Azure
write. Do not submit `confirm` unless the target is an approved test resource and the operation
has a separately approved isolation request.

Verify the preview record as administrator:

```sql
SELECT
    operation_id,
    actor_id,
    target,
    ticket,
    resource_id,
    status,
    created_at,
    expires_at
FROM isolation.operations
ORDER BY created_at DESC
LIMIT 10;
```

A valid unexpired preview has status `PendingApproval`. Once `expires_at` passes, the worker moves
it to `Expired` without a notification. It should not run any ARM PATCH until the operation is
explicitly confirmed and moved to `Queued`.

### Approved lab worker execution test

Only perform this section for a disposable or explicitly approved test App Service, never as a
general production smoke test. Use the `operationId` and `planDigest` returned by preview:

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "confirm",
    "operationId": "<preview-operation-id>",
    "planDigest": "<preview-plan-digest>",
    "confirmation": "APPROVE <preview-operation-id> <preview-plan-digest>"
  }
}
```

Confirmation atomically changes the operation to `Queued`; it does not wait for the ARM write.
The App Service worker then claims the operation and is expected to move it through `Running` and
`Verifying` to a terminal state.

Poll with the original operation ID:

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "status",
    "operationId": "<preview-operation-id>"
  }
}
```

Verify the terminal state and attempts in PostgreSQL:

```sql
SELECT
    operation_id,
    status,
    outcome,
    attempt_count,
    queued_at,
    started_at,
    verifying_at,
    completed_at,
    last_error
FROM isolation.operations
WHERE operation_id = '<preview-operation-id>';
```

Expected successful result:

```text
status = Isolated
completed_at is not null
last_error is null
```

This changes only `properties.publicNetworkAccess` to `Disabled` and verifies ARM readback. The
application never executes rollback. Restore a test or production resource only under a separate
approved change using the manual steps returned by preview.

## Publish the inventory Runbook

The infrastructure deployment creates the Runbook shell, but its content is uploaded separately:

```powershell
pwsh -NoProfile -File .\scripts\Deploy-InventoryRunbook.ps1 `
  -AutomationAccountResourceId $AutomationAccountResourceId
```

`enableScannerSchedule` remains false in the parameter file. Run a manual job and verify inventory
publication before enabling a schedule.

## Deployment completion checklist

Before declaring completion, export the final row from `upgrade-to-current.sql` as a JSON object
with the fields `verified_version`, `waf_check_validated`,
`control_can_update_waf_reconciliation`, and `result`. Save it as a non-secret DBA verification
receipt. Then run the unified read-only check with a new create-only deployment receipt path:

```powershell
$FinalReceipt = Join-Path $ReceiptDirectory "$ControlPlaneDeploymentName-$ReceiptStamp-final.json"

pwsh -NoProfile -File .\scripts\Test-ControlPlaneDeployment.ps1 `
  -SubscriptionId $SubscriptionId `
  -DeploymentName $ControlPlaneDeploymentName `
  -ExpectedResourceGroupName $ResourceGroupName `
  -DeploymentReceiptPath $FinalReceipt `
  -DatabaseVerificationPath '<008-verification.json>'
```

The summary uses `PASS`, `WARN`, and `FAIL`. Exit code `0` means all selected checks passed, `10`
means evidence is missing or a non-blocking drift needs review, and `20` means a blocking mismatch.
The script performs Azure and HTTP reads only; the optional receipt is the only local write.
It does not prove the deployed ZIP hash, inspect isolation RBAC assignments, query PostgreSQL by
itself, compare the published Runbook body with the repository, or prove that the Worker has
claimed an operation. Retain the package hash and deployment record, provide the independent
database verification JSON, and complete the RBAC, Runbook publication, Worker-log, and preview
checks below. A clean checker result is not a substitute for those evidence layers.

Do not consider the rollout complete until:

- the App Service package deploys successfully and the package files exist;
- `/health` and protected-resource metadata return HTTP 200;
- anonymous `/mcp` access returns HTTP 401;
- the process log contains the isolation worker startup record;
- no recurring PostgreSQL claim or lease errors appear;
- the control PostgreSQL Entra role and grants pass the verification in
  [postgres-control-principal.md](postgres-control-principal.md);
- an authorized `tools/list` exposes both resource-specific isolation tools;
- preview creates one `PendingApproval` operation without an ARM write;
- the inventory Runbook has published successfully and completes a manual scan;
- an actual confirm/PATCH test has been performed only on an approved test target, or intentionally
  deferred with its approval gap documented.
