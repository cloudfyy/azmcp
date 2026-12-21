# Optional Function App isolation target

The MCP isolate path supports a top-level Azure Function App because Azure Web Apps and
Function Apps share the `Microsoft.Web/sites` ARM resource type. The service reads the ARM
`kind` field into the baseline, includes it in the baseline digest, and still enforces ETag-based
`If-Match` before disabling `properties.publicNetworkAccess`.

Deployment slots (`Microsoft.Web/sites/slots`) remain intentionally unsupported.

## Infrastructure

[`infra/function-target/main.bicep`](../infra/function-target/main.bicep) creates:

- a Windows Basic `B1` App Service Plan;
- a `StorageV2` account with HTTPS-only, TLS 1.2, public blob access disabled, and shared-key
  access disabled;
- a .NET isolated Function App on Functions v4;
- a system-assigned identity;
- Blob Data Owner, Queue Data Contributor, and Table Data Contributor assignments for the
  Function identity;
- optional Function App diagnostics to a Log Analytics workspace.

The Function App intentionally has `publicNetworkAccess: Enabled` so it is an actual public
endpoint for the isolation lab. It has no broad access restrictions or automatic rollback.
`Always On`, HTTPS-only, `ftpsState: Disabled`, HTTP/2, and 64-bit Workers are configured.

The host uses managed identity for `AzureWebJobsStorage`:

```text
AzureWebJobsStorage__accountName=<storage-name>
AzureWebJobsStorage__credential=managedidentity
```

No storage key or connection string is emitted from Bicep.

## Parameters

Deploy into the chosen resource group:

```powershell
az deployment group create `
  --subscription '<subscription-id>' `
  --resource-group '<resource-group>' `
  --name function-isolation-target `
  --template-file .\infra\function-target\main.bicep `
  --parameters .\infra\function-target\main.bicepparam
```

Review the what-if first:

```powershell
az deployment group what-if `
  --subscription '<subscription-id>' `
  --resource-group '<resource-group>' `
  --template-file .\infra\function-target\main.bicep `
  --parameters .\infra\function-target\main.bicepparam
```

The provided parameter file uses:

- location `chinanorth3`;
- SKU `B1`;
- `dotnet-isolated`;
- .NET `v8.0`;
- no health-check path until an HTTP health Function is deployed;
- no Log Analytics workspace.

Set `healthCheckPath` after deploying a suitable Function endpoint. Set
`logAnalyticsWorkspaceResourceId` when the monitoring workspace exists.

## Isolation verification

The inventory scanner classifies Function App evidence separately as:

- `arg-function-app-endpoint-hostname`
- `arg-function-app-platform-ip`

The worker uses the same ARM operation as a Web App:

```json
{"properties":{"publicNetworkAccess":"Disabled"}}
```

It requires an ARM ETag and rejects an unconditional PATCH if the baseline or ETag is missing.

## Scope

This infrastructure creates a test target only. It does not deploy Function code, a deployment
slot, private endpoints, a public ingress gateway, or an isolation write. No existing PostgreSQL
or Automation resource is recreated by this template.
