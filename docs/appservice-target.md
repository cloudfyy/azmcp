# Optional Web App isolation target

The MCP `isolate` operation supports a top-level Azure Web App by targeting its
`Microsoft.Web/sites` resource. The worker requires an ARM ETag and sends only:

```json
{"properties":{"publicNetworkAccess":"Disabled"}}
```

Deployment slots (`Microsoft.Web/sites/slots`) remain intentionally unsupported.

## Infrastructure

[`infra/appservice-target/main.bicep`](../infra/appservice-target/main.bicep) creates:

- a dedicated Windows App Service Plan;
- a .NET 10 Web App on that plan;
- a system-assigned identity;
- `publicNetworkAccess: Enabled` so the lab target begins as a public endpoint;
- HTTPS-only, HTTP/2, Always On, TLS 1.2, and 64-bit Workers;
- disabled FTP, SCM basic publishing credentials, and FTP basic publishing credentials;
- optional Web App diagnostics to a Log Analytics workspace.

The identity receives no Azure role assignment. The control-plane identity, not this target
identity, requires the exact-scope permission to isolate the Web App.

This template deploys infrastructure only. It does not deploy application code, a deployment
slot, private endpoints, an ASE, the control MCP service, PostgreSQL, or Automation resources.

## Parameters

Review the additive change first:

```powershell
az deployment group what-if `
  --subscription '<subscription-id>' `
  --resource-group '<resource-group>' `
  --template-file .\infra\appservice-target\main.bicep `
  --parameters .\infra\appservice-target\main.bicepparam
```

Deploy only after explicit approval:

```powershell
az deployment group create `
  --subscription '<subscription-id>' `
  --resource-group '<resource-group>' `
  --name appservice-isolation-target `
  --template-file .\infra\appservice-target\main.bicep `
  --parameters .\infra\appservice-target\main.bicepparam
```

The provided parameter file uses:

- location `chinanorth3`;
- SKU `B1`;
- .NET `v10.0`;
- no health-check path until target application code is deployed;
- no Log Analytics workspace.

Set `healthCheckPath` after the target application exposes a stable health endpoint. Set
`logAnalyticsWorkspaceResourceId` after the monitoring workspace exists.

## Isolation verification

The inventory Runbook records the Web App default hostname and public inbound addresses as
`arg-web-app-*` evidence. The MCP preview then resolves the hostname or public IP, reads an
ARM baseline, and requires an explicit approved confirmation before queuing the worker operation.

After isolation, verify:

```powershell
az webapp show `
  --ids '<web-app-resource-id>' `
  --query properties.publicNetworkAccess `
  --output tsv
```

The expected value is `Disabled`. The service never performs automatic rollback. Re-enable the
setting only through a separately approved change, then verify the retained ingress path.
