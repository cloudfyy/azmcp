# Deploy Web App and Function App isolation targets

Use these targets only in an approved isolation lab or for another explicitly approved test.
Both deployments create top-level `Microsoft.Web/sites` resources with
`publicNetworkAccess: Enabled`, so the isolation flow can prove the
`Enabled` to `Disabled` transition.

The control App Service, Automation Account, PostgreSQL database, and inventory schema are
prerequisites. Do not grant target RBAC until the target is deployed, reviewed, and approved.

## Initialize deployment variables

Run this block once in the PowerShell session. Replace each `<...>` value with the target
environment value:

```powershell
$SubscriptionId = '<subscription-id>'
$ResourceGroupName = '<resource-group-name>'
$Location = '<azure-region>'
$TenantId = '<tenant-id>'
$ControlPlaneDeploymentName = 'azmcp-control-plane'
$WebTargetDeploymentName = 'webapp-isolation-target'
$FunctionTargetDeploymentName = 'function-isolation-target'

az cloud set --name AzureChinaCloud
az login --tenant $TenantId
az account set --subscription $SubscriptionId

$ControlOutputs = az deployment sub show `
  --subscription $SubscriptionId `
  --name $ControlPlaneDeploymentName `
  --query 'properties.outputs' `
  --output json | ConvertFrom-Json

$ControlManagedIdentityObjectId = $ControlOutputs.webAppPrincipalId.value
$AutomationAccountName = (
    $ControlOutputs.automationAccountResourceId.value -split '/'
)[-1]
$PostgresHost = $ControlOutputs.postgresHost.value
$PostgresDatabaseName = $ControlOutputs.postgresDatabaseName.value
$ScannerIdentityName = $AutomationAccountName
```

The parent deployment names are distinct from the nested module deployment names in Bicep. If a
custom template later changes a module name, do not reuse that same name for
`az deployment group create --name`.

## 1. Validate the target templates

From the repository root:

```powershell
az bicep build `
  --file .\infra\appservice-target\main.bicep `
  --stdout `
  --only-show-errors

az bicep build `
  --file .\infra\function-target\main.bicep `
  --stdout `
  --only-show-errors
```

Review both changes before deployment:

```powershell
az deployment group what-if `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --template-file .\infra\appservice-target\main.bicep `
  --parameters .\infra\appservice-target\main.bicepparam

az deployment group what-if `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --template-file .\infra\function-target\main.bicep `
  --parameters .\infra\function-target\main.bicepparam
```

Both parameter files currently use the same `isolationlab` workload base:

| Target | Parameter file workload | Runtime | Plan |
| --- | --- | --- | --- |
| Web App | `isolationlab` | .NET 10 | `B1` |
| Function App | `isolationlab` | .NET isolated, .NET 8 | `B1` |

The templates apply different naming formulas and suffix seeds, so they create separate plans and
sites in the same resource group.

## 2. Deploy the Web App target

```powershell
az deployment group create `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $WebTargetDeploymentName `
  --template-file .\infra\appservice-target\main.bicep `
  --parameters .\infra\appservice-target\main.bicepparam
```

Capture the output:

```powershell
$webTarget = az deployment group show `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $WebTargetDeploymentName `
  --query 'properties.outputs' `
  --output json | ConvertFrom-Json

$webTarget
```

Verify the baseline:

```powershell
az webapp show `
  --ids $webTarget.webAppResourceId.value `
  --query '{name:name,state:state,kind:kind,publicNetworkAccess:publicNetworkAccess,hostName:defaultHostName}' `
  --output json
```

Expected baseline:

```text
kind includes app
state: Running
publicNetworkAccess: Enabled
```

This infrastructure-only target can be used without application code for an ARM state test.
If application-level availability must be checked, publish an approved test application and set
`healthCheckPath` before redeploying the target template.

## 3. Deploy the Function App target

```powershell
az deployment group create `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $FunctionTargetDeploymentName `
  --template-file .\infra\function-target\main.bicep `
  --parameters .\infra\function-target\main.bicepparam
```

Capture the output:

```powershell
$functionTarget = az deployment group show `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $FunctionTargetDeploymentName `
  --query 'properties.outputs' `
  --output json | ConvertFrom-Json

$functionTarget
```

Verify the Function App and storage identity configuration:

```powershell
az functionapp show `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $functionTarget.functionAppName.value `
  --query '{name:name,state:state,kind:kind,publicNetworkAccess:publicNetworkAccess,hostName:defaultHostName,identity:identity.principalId}' `
  --output json

az functionapp config appsettings list `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $functionTarget.functionAppName.value `
  --query "[?name=='FUNCTIONS_EXTENSION_VERSION' || name=='FUNCTIONS_WORKER_RUNTIME' || name=='AzureWebJobsStorage__accountName' || name=='AzureWebJobsStorage__credential'].{name:name,value:value}" `
  --output table
```

Expected baseline:

```text
kind includes functionapp
publicNetworkAccess: Enabled
FUNCTIONS_EXTENSION_VERSION: ~4
FUNCTIONS_WORKER_RUNTIME: dotnet-isolated
AzureWebJobsStorage__credential: managedidentity
```

The Function template also assigns the Function identity Blob Data Owner, Queue Data Contributor,
and Table Data Contributor on its dedicated storage account. No storage key is emitted.

## 4. Verify both targets exist

```powershell
az resource list `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --query "[?type=='Microsoft.Web/sites'].{name:name,kind:kind,state:properties.state,publicNetworkAccess:properties.publicNetworkAccess,defaultHostName:properties.defaultHostName}" `
  --output table
```

Confirm:

- the Web App and Function App have distinct names;
- both are top-level sites, not deployment slots;
- both currently report `publicNetworkAccess=Enabled`;
- the control App Service itself is not selected as a target.

## 5. Publish target applications if required

The target Bicep templates create infrastructure only. A Function App generally needs code before
an HTTP trigger or health endpoint is useful. Follow the target application's own build/release
process; the isolation control-plane ZIP is not target application code.

For the Web App, deploy an approved .NET 10 package and set a real `healthCheckPath` when one is
available. For the Function App, deploy an approved `.NET 8 isolated` package and set the Function
health endpoint. Keep `publicNetworkAccess: Enabled` for the initial baseline.

## 6. Refresh inventory

The Runbook must observe both targets before IP/hostname-based preview can resolve them:

```powershell
pwsh -NoProfile -File .\scripts\Deploy-InventoryRunbook.ps1 `
  -SubscriptionId $SubscriptionId `
  -ResourceGroupName $ResourceGroupName `
  -AutomationAccountName $AutomationAccountName
```

Run the Runbook manually from Azure Automation with:

- `SubscriptionIds`: `$SubscriptionId`
- `PostgresHost`: `$PostgresHost`
- `PostgresDatabase`: `$PostgresDatabaseName`
- `IdentityName`: `$ScannerIdentityName`

Verify the latest generation:

```sql
SELECT
    generation.generation_id,
    generation.status,
    generation.completed_at,
    mapping.resource_id,
    mapping.hostname,
    mapping.ip_address::text AS ip_address,
    mapping.evidence_source
FROM inventory.generations AS generation
JOIN inventory.mappings AS mapping
    ON mapping.generation_id = generation.generation_id
WHERE generation.generation_id = (
    SELECT latest.generation_id
    FROM inventory.generations AS latest
    WHERE latest.status = 'complete'
    ORDER BY latest.completed_at DESC
    LIMIT 1
)
ORDER BY
    mapping.resource_id,
    mapping.observed_at;
```

Confirm the latest completed generation contains both the Web App and Function App resource IDs.
IP/hostname preview rejects stale or ambiguous inventory evidence.

## 7. Grant the control identity exact target access

Keep `isolationTargetAppNames` empty while creating infrastructure. After the targets and inventory
are reviewed, populate `main.bicepparam` with exact top-level site names:

```bicep
param isolationTargetAppNames = [
  '<web-app-target-name>'
  '<function-app-target-name>'
]
```

Review and redeploy the control plane:

```powershell
az deployment sub what-if `
  --subscription $SubscriptionId `
  --location $Location `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam

az deployment sub create `
  --subscription $SubscriptionId `
  --location $Location `
  --name $ControlPlaneDeploymentName `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam
```

The custom role allows only:

```text
Microsoft.Web/sites/read
Microsoft.Web/sites/write
```

It is assigned only at the listed target resource scopes. Do not assign Reader or Contributor at
resource-group or subscription scope merely to make preview work.

Verify:

```powershell
$controlAssignments = az role assignment list `
  --all `
  --assignee-object-id $ControlManagedIdentityObjectId `
  --fill-principal-name false `
  --output json | ConvertFrom-Json

$controlAssignments |
  Where-Object scope -IEq $webTarget.webAppResourceId.value |
  Select-Object roleDefinitionName, scope, principalId |
  Format-Table -AutoSize

$controlAssignments |
  Where-Object scope -IEq $functionTarget.functionAppResourceId.value |
  Select-Object roleDefinitionName, scope, principalId |
  Format-Table -AutoSize
```

## 8. Preview both targets

Call the MCP `isolate` tool with each exact resource ID. Resource-ID preview reads ARM directly and
does not require inventory confirmation, but it is still bound to caller authorization, protected
resources, ETag baseline, and explicit approval.

Web App preview:

```powershell
$WebPreviewRequest = @{
  name = 'isolate'
  arguments = @{
    action = 'preview'
    target = $webTarget.webAppResourceId.value
    ticket = '<approved-test-ticket>'
  }
} | ConvertTo-Json -Depth 5

$WebPreviewRequest
```

Function App preview:

```powershell
$FunctionPreviewRequest = @{
  name = 'isolate'
  arguments = @{
    action = 'preview'
    target = $functionTarget.functionAppResourceId.value
    ticket = '<approved-test-ticket>'
  }
} | ConvertTo-Json -Depth 5

$FunctionPreviewRequest
```

Expected status:

```text
ready-for-confirmation
```

Expected plan value:

```text
field: properties.publicNetworkAccess
currentValue: Enabled
proposedValue: Disabled
```

If a target is already disabled, the result is `already-isolated` and no operation is created.

## 9. Confirm only an approved lab test

Preview is the normal smoke test. Confirm only when a disposable target or separate approved
change explicitly authorizes isolation:

```json
{
  "name": "isolate",
  "arguments": {
    "action": "confirm",
    "operationId": "<preview-operation-id>",
    "planDigest": "<preview-plan-digest>",
    "confirmation": "APPROVE <preview-operation-id> <preview-plan-digest>"
  }
}
```

The App Service worker then performs one conditional PATCH and verifies `Disabled` with ARM
readback. Poll status using the same operation ID.

Verify:

```powershell
$ApprovedTargetResourceId = '<approved-target-resource-id>'

az resource show `
  --subscription $SubscriptionId `
  --ids $ApprovedTargetResourceId `
  --api-version '2024-04-01' `
  --query 'properties.publicNetworkAccess' `
  --output tsv
```

The expected result is `Disabled`. The service never executes rollback. Use the manual rollback
steps from preview only under separate approval.

## 10. Completion checklist

- Web App infrastructure is deployed and `publicNetworkAccess=Enabled` was verified.
- Function App and managed-identity storage access are deployed and verified.
- The latest complete inventory generation contains both targets.
- Exact target resource IDs are protected from accidental control-plane selection.
- Control identity has only the approved site-scope role assignments.
- Preview succeeds and creates no Azure write before approval.
- `confirm` and Worker execution are tested only on an approved lab target.
- A separate approved procedure exists for re-enabling public access.
