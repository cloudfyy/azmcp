# App Service `isolate` through MCP

The `isolate` operation is hosted by the existing ASP.NET Core MCP server. It is **not** a
second REST service: App Service runs the current executable in HTTP mode, clients call the
`/mcp` MCP endpoint, and tool discovery exposes `isolate` alongside `resourcegroup_create`.

The implementation does not deploy App Service or grant Azure write permission. The repository
contains the application integration, SQL migration, tests, and App Service-compatible
`web.config`; infrastructure activation remains a separately approved deployment.

Real environment resource IDs are not hardcoded. Before a live test, generate the ignored local
settings file with the test target and protected control resources:

```powershell
pwsh -File .\tests\Prepare-IsolateTestEnvironment.ps1 `
  -TargetAppServiceResourceId '<test-site-resource-id>' `
  -ControlAppServiceResourceId '<control-site-resource-id>' `
  -AutomationAccountResourceId '<automation-account-resource-id>' `
  -PostgresServerResourceId '<postgres-server-resource-id>'
```

The output contains resource IDs only and no credentials.

## Safety model

`isolate` uses two tool calls:

1. `preview` resolves the target against the latest complete PostgreSQL inventory generation.
2. `confirm` applies exactly the reviewed App Service field change after checking the original
   ARM baseline again.

The server:

- publishes a plan only for an inventory-confirmed `Microsoft.Web/sites` target;
- rejects the protected Automation Account, PostgreSQL server, and control App Service;
- requires explicit selection when an IP or hostname maps to multiple resources;
- rejects stale inventory;
- returns `already-isolated` when `publicNetworkAccess` is already `Disabled`;
- records an audit preview in PostgreSQL but performs no Azure write;
- binds confirmation to the authenticated caller, operation ID, plan digest, target, ticket, and
  baseline;
- changes only `properties.publicNetworkAccess` from `Enabled` to `Disabled`;
- re-reads the resource after the write and returns `verified` only when ARM reports `Disabled`;
- does not automatically retry or roll back; unknown outcomes become `needs_reconciliation`.

## Identity boundaries

Use separate principals:

| Principal | Required access |
| --- | --- |
| Inventory Automation identity | Azure subscription Reader; PostgreSQL inventory write role. |
| App Service control identity | Read/patch only the designated test App Service; PostgreSQL inventory read and operation audit write. |
| Calling user or application | Entra MCP scopes/roles and incident-change authorization. |
| Separate database administrator | Creates the control principal, schema, and grants; is never the control identity. |

The control identity must not receive access to the protected control App Service itself. Because
Azure RBAC cannot authorize only one property within a resource, grant `Microsoft.Web/sites/write`
only on deployment-approved test applications and keep the protected control-plane IDs in
`Isolation__ProtectedResourceIds__N`. The service rejects protected resources and application code
restricts each PATCH body to `publicNetworkAccess`.

## Entra permissions

The HTTP MCP endpoint retains the existing:

- delegated scope `Mcp.Tools.ReadWrite`, or
- application role `Mcp.Tools.ReadWrite.All`.

`isolate` additionally requires:

- delegated scope `Mcp.Tools.Isolate`, or
- application role `Mcp.Tools.Isolate.All`.

The control application must also be configured with
`AzureAuth__Strategy=HostingEnvironmentIdentity`. OBO is deliberately rejected for isolation:
the App Service managed identity, not an end user, owns the scoped Azure write and audit record.

## PostgreSQL setup

Apply [`infra/postgres/001-isolation-operations.sql`](../infra/postgres/001-isolation-operations.sql)
as the separate database administrator. Then create the control App Service Entra principal as a
non-administrator service identity and apply the minimum grants shown in that migration.

The control principal can read `inventory.generations` and `inventory.mappings`. It can insert
operation records and update only `status`, `completed_at`, and `outcome` in
`isolation.operations`. It can insert `isolation.service_logs` but has no application-level
read or delete privilege on that table.

## App Service configuration

The self-contained Windows publish contains a
[`web.config`](../src/Azmcp.Server/web.config) that starts:

```text
azmcp-quar.exe --transport http
```

Configure these application settings on the control App Service:

```text
AzureAuth__Cloud=AzureChina
AzureAuth__Strategy=HostingEnvironmentIdentity
Entra__TenantId=<tenant-id>
Entra__ClientId=<server-app-client-id>
Mcp__Resource=https://<control-app>.azurewebsites.cn/mcp
Isolation__Enabled=true
Isolation__PostgresHost=<server>.postgres.database.chinacloudapi.cn
Isolation__PostgresDatabase=inventory
Isolation__PostgresUsername=<control-postgres-principal-name>
Isolation__ProtectedResourceIds__0=/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Automation/automationAccounts/<scanner>
Isolation__ProtectedResourceIds__1=/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.DBforPostgreSQL/flexibleServers/<database-server>
Isolation__ProtectedResourceIds__2=/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Web/sites/<control-app>
Isolation__MaxInventoryAgeMinutes=60
Isolation__PreviewLifetimeMinutes=10
Isolation__LogToPostgres=true
```

Do not put a client secret or database token in App Service settings. `HostingEnvironmentIdentity`
uses the App Service managed identity. Enable HTTPS-only and configure `/health` as the health
probe. Keep the control App Service separate from the test App Service being isolated.

The existing source publishes a self-contained Windows x64 executable:

```powershell
dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -o .\.work\publish
```

## MCP calls

### Preview

```json
{
  "name": "isolate",
  "arguments": {
    "action": "preview",
    "target": "20.10.20.30",
    "hostname": "lab.example.cn",
    "port": 443,
    "path": "/",
    "ticket": "INC-0042",
    "selectedResourceId": "/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Web/sites/<test-app>"
  }
}
```

If `selectedResourceId` is omitted, a single unambiguous App Service candidate can produce a
plan. Multiple or protected candidates require a different selection and cannot be confirmed.

### Confirm

Use only values returned by the preview:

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

The service rejects mismatched confirmation, caller, ticket context, digest, expired evidence,
changed ARM baseline, or an operation already in progress or completed.

## Manual restore

The operation's `manualRollbackSteps` are:

- stored in `isolation.operations.manual_rollback_steps` for audit;
- returned to the authorized MCP caller with preview and verification results;
- never executed by the server.

For the expected `Enabled -> Disabled` plan, the stored Azure CLI instructions use:

```powershell
az rest --method patch `
  --url 'https://management.chinacloudapi.cn<site-resource-id>?api-version=2024-04-01' `
  --headers Content-Type=application/json `
  --body '{"properties":{"publicNetworkAccess":"Enabled"}}'

az rest --method get `
  --url 'https://management.chinacloudapi.cn<site-resource-id>?api-version=2024-04-01' `
  --query properties.publicNetworkAccess -o tsv
```

Run restore only under a separate approval and incident procedure. Do not rerun the original
confirmation to recover or roll back an operation.

## Validation

Offline tests cover:

- strict preview/confirm input schemas;
- protected control resources and already-disabled behavior;
- ambiguous and stale inventory refusal;
- caller, digest, and confirmation binding;
- ARM baseline drift refusal;
- one PATCH only and post-write readback;
- write-error reconciliation;
- non-retry behavior for unknown outcomes;
- dedicated isolate discovery permission;
- Serilog source classification and safe structured-property filtering;
- Azure China ARM token scope and ETag transmission;
- HTTP MCP discovery and tool routing.

Live App Service deployment, RBAC grants, and PostgreSQL migration execution are intentionally
not performed by this implementation.

## Logging

The MCP process uses Serilog and keeps console output on stderr so stdout remains available to
the MCP stdio transport. With `Isolation__LogToPostgres=true`, a bounded in-process queue sends
logs to `isolation.service_logs` in batches using the same managed-identity PostgreSQL principal.
The request path never waits for a database log insert.

The `source_kind` column distinguishes:

| Source kind | Examples |
| --- | --- |
| `mcp-command` | `resourcegroup_create` and `isolate` commands |
| `isolation-service` | preview, claim, baseline, and verification orchestration |
| `azure-arm` | App Service ARM adapter |
| `postgres` | inventory and operation repository |
| `mcp-framework` | Model Context Protocol handlers |
| `http-framework` | ASP.NET Core authentication and hosting |
| `application` | uncategorized application code |

The table stores source context, operation and invocation IDs, message template, rendered message,
level, environment, exception type, and an allow-listed JSON property set. Tokens, client secrets,
confirmation strings, and backend response bodies are excluded by the sink. Database write
failures go to Serilog SelfLog on stderr and the batch is retried.
