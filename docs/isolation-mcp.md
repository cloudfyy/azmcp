# Azure resource isolation through MCP

The `isolate_web_or_function_app`, `isolate_virtual_machine`, and optional
`isolate_application_gateway` tools are hosted by the existing
ASP.NET Core MCP server. This is **not** a second REST service: App Service runs the control
application in HTTP mode, clients call the same `/mcp` endpoint, and MCP tool discovery exposes
both tools when isolation is enabled and authorized. Both tools share the same operation service,
PostgreSQL queue, approval flow, and worker; each tool restricts operations to its resource family.
The former `isolate` name remains callable as a compatibility alias for Web App and Function App
clients, but is intentionally omitted from `tools/list` to avoid duplicate choices. It cannot be
used for VM operations. New clients should select the matching resource-specific tool. The MCP
endpoint itself remains `/mcp`.
Clients do not download an executable; they configure an HTTP MCP URL and OAuth authentication.

The optional [`isolate_application_gateway`](application-gateway-v2-nsg-isolation.md) tool attaches
an operation-specific inbound deny-all NSG to a dedicated `Standard_v2` or `WAF_v2` gateway subnet.
It replaces the former WAF hostname tool, is disabled by default, reuses schema `008`, and requires
scoped permissions plus real-cloud acceptance.

The implementation does not deploy the control App Service or grant Azure write permission. The repository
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

Each resource-specific tool manages the same operation lifecycle:

1. `preview` resolves an IP or hostname against the latest complete PostgreSQL inventory generation,
  or verifies a direct Web App, Function App, Virtual Machine, or Application Gateway resource ID with Azure Resource Manager (ARM).
2. `confirm` validates caller, approval, operation ID, and plan digest, then atomically queues the
   operation without waiting for Azure.
3. `status` reads the operation result produced by the PostgreSQL Worker.
4. `cancel` atomically cancels an operation that remains `PendingApproval` or `Queued`.
5. `query` returns the caller's operations for an exact IP address, hostname, or resource ID.

The four supported resource categories use three public tools: Web App and Function App share
`isolate_web_or_function_app`, Virtual Machine uses `isolate_virtual_machine`, and Application
Gateway uses the optional `isolate_application_gateway`. Their Azure writes and readback criteria
differ, but a change operation follows the same preview, approval, confirm, Worker, and status
lifecycle. `needs-selection` pauses before a plan exists. An App Service preview can return
`already-isolated` when public access is already disabled; that is a successful no-change result,
so clients must stop rather than re-enable the resource merely to exercise an isolation transition.

For normal client use, the completion boundary is a terminal `status=Isolated` returned for the
confirmed operation. A raw ARM write response (`200`, `201`, or `202`) is not sufficient because
the provider may still be converging; the Worker performs the required ARM readback before it
records `Isolated`. After that terminal result, clients and Agents should stop by default. They do
not need to repeat the ARM GET, inspect PostgreSQL or Activity Log, probe a website or port, query
history, restore the resource, or collect a release-acceptance evidence matrix.

Those additional checks belong to separate, explicitly selected scopes: deployment/RBAC/database
acceptance, incident reconciliation, optional data-plane proof, or disposable-fixture cleanup.
They must not be inferred merely because the target is an Application Gateway, WAF, VM, Web App,
or Function App. `Isolated` proves the requested Azure configuration was read back; it does not
claim that every existing connection has drained or that an application-level probe returns a
particular status. A customer who needs that stronger claim can request data-plane validation as
an independent step.

Disposable-fixture automation is intentionally outside the MCP operation contract. A release or
development harness may discover or create an owned fixture, start it, prepare an open baseline,
run independent data-plane probes, restore the original state, and delete resources it created.
That harness must never apply those preparation steps to an ordinary customer target. HTTP `400`
or `404` usually proves that an HTTP endpoint was reached and rejected the request; it is not a
generic isolation success signal. The expected data-plane result must be defined per resource and
test topology before probing.

The server:

- publishes a plan for a supported target confirmed by inventory or directly by ARM;
- supports both Azure Web Apps and top-level Function Apps because both use
  `Microsoft.Web/sites`; the ARM baseline `kind` identifies the workload;
- supports Virtual Machines by creating a dedicated direction-specific deny-all NSG for each NIC
  and conditionally associating it with that NIC; VM preview defaults to inbound and accepts
  `inbound`, `outbound`, or explicit full-isolation `both`;
- supports `Standard_v2` and `WAF_v2` Application Gateways on dedicated subnets by creating an
  operation-specific NSG with required platform inbound allows, deny-all remaining inbound, and
  copied custom outbound rules;
- rejects apps hosted in an App Service Environment (ASE) during preview and checks again before
  the worker writes to ARM;
- rejects the protected Automation Account, PostgreSQL server, and control App Service;
- requires explicit selection when an IP or hostname maps to multiple resources;
- rejects stale inventory for IP and hostname lookup; direct resource IDs do not require inventory;
- returns `already-isolated` when App Service public access is already disabled;
- limits Web App and Function App operations to `isolate_web_or_function_app`, and VM operations to
  `isolate_virtual_machine`;
- records an audit preview in PostgreSQL but performs no Azure write;
- binds confirmation to the authenticated caller, operation ID, plan digest, target, ticket, and
  baseline;
- queues no more than one operation for the same operation ID;
- prevents cancellation after a worker starts, because `Running` or `Verifying` work may already
  have reached Azure; terminal operations cannot be cancelled;
- scopes task queries to the authenticated caller and supports rendering the flat summary rows as
  a table in the MCP client;
- changes only App Service public access, VM NIC NSG associations, or the dedicated Application
  Gateway subnet NSG association in the worker;
- re-reads the resource after the write and records `Isolated` only after ARM verifies the requested state;
- retries only bounded transient failures and never automatic rollback; unknown outcomes become
  `ManualRequired`.

## Identity boundaries

Use separate principals:

| Principal | Required access |
| --- | --- |
| Inventory Automation identity | Azure subscription Reader; PostgreSQL inventory write role. |
| MCP App Service control identity | PostgreSQL inventory read and operation audit write; no organization isolation role assignment. |
| Dedicated isolation worker identity | Resource-specific App Service, VM, or Application Gateway role inherited from the approved production management group or test subscription. The gateway role can read the gateway and conditionally write its dedicated subnet NSG association, but cannot write the gateway or delete NSGs. |
| Calling user or application | Entra MCP scopes/roles and incident-change authorization. |
| Separate database administrator | Creates the control principal, schema, and grants; is never the control identity. |

The assignment scope also contains the control plane. Azure RBAC cannot authorize only one property
within a resource, so `Microsoft.Web/sites/write` and NIC write can technically modify more than
the fields changed by this service. Use a dedicated isolation worker identity, a separate
high-privilege deployment pipeline, protected-resource configuration, and the
[organization RBAC deployment](organization-rbac.md). The service rejects configured protected
resources and use conditional ARM writes; these application guards are not Azure RBAC denials.

The control-plane deployment derives the Automation Account, PostgreSQL Flexible Server, and
control App Service resource IDs and writes them to `Isolation:ProtectedResourceIds`. Operators can
add exact resource IDs through `additionalProtectedResourceIds`. A shared protected-resource guard
runs at confirmation, in the Worker before ARM access, and immediately before the ARM PATCH, so a
protected control-plane resource cannot be isolated if configuration changes after preview.

## Entra permissions

The HTTP MCP endpoint retains the existing:

- delegated scope `Mcp.Tools.Basic`, or
- application role `Mcp.Tools.Basic.All`.

Both isolation tools additionally require:

- delegated scope `Mcp.Tools.Isolate`, or
- application role `Mcp.Tools.Isolate.All`.

The control application must also be configured with
`AzureAuth__Strategy=HostingEnvironmentIdentity`. OBO is deliberately rejected for isolation:
the App Service managed identity, not an end user, owns the scoped Azure write and audit record.

Operation ownership uses the validated token's `tid` and `oid`. A delegated token identifies the
human user; an application-only client-credentials token identifies the agent service principal.
All callers behind the same service principal share an operation/query/cancellation namespace.
Use separate agent application registrations and service principals when logical agents require
separate ownership.

## PostgreSQL setup

As the separate database administrator, follow the
[PostgreSQL initialization guide](postgres-control-principal.md) to reach verified schema `008`.
Its recommended catch-up script already includes the VM baseline from `007` and the Application
Gateway type/reconciliation column from `008`; do not apply the numbered migrations on top of it.
The current worker references that compatibility column even when gateway isolation is disabled.
Before enabling the new gateway tool, drain or reconcile old WAF-semantic active operations as
described in the [gateway NSG guide](application-gateway-v2-nsg-isolation.md#postgresql-008复用).

The control principal can read `inventory.generations` and `inventory.mappings`. It can insert
operation records and update only the documented status, queue, lease, and outcome columns in
`isolation.operations`. It can insert `isolation.service_logs` but has no application-level read
or delete privilege on that table.

## App Service configuration

The framework-dependent Windows publish contains a
[`web.config`](../src/Azmcp.Server/web.config) that starts:

```text
dotnet .\azmcp-quar.dll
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
Isolation__ArmApiVersion=2024-04-01
Isolation__ComputeArmApiVersion=2024-07-01
Isolation__NetworkArmApiVersion=2024-05-01
Isolation__GatewayEnabled=false
Isolation__GatewayArmApiVersion=2024-05-01
Isolation__ProtectedResourceIds__0=/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Automation/automationAccounts/<scanner>
Isolation__ProtectedResourceIds__1=/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.DBforPostgreSQL/flexibleServers/<database-server>
Isolation__ProtectedResourceIds__2=/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Web/sites/<control-app>
Isolation__MaxInventoryAgeMinutes=60
Isolation__PreviewLifetimeMinutes=10
Isolation__LogToPostgres=true
Isolation__WorkerEnabled=true
Isolation__WorkerPollIntervalSeconds=2
Isolation__WorkerLeaseDurationSeconds=120
Isolation__WorkerMaxAttempts=3
Isolation__WorkerRetryBaseSeconds=5
Isolation__WorkerRetryMaxSeconds=60
```

Do not put a client secret or database token in App Service settings. `HostingEnvironmentIdentity`
uses the App Service managed identity. Enable HTTPS-only and configure `/health` as the health
probe. Keep the control App Service separate from the test App Service being isolated.

The existing source publishes a framework-dependent package for a Windows App Service running
.NET 10:

```powershell
dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj `
  -c Release `
  --no-self-contained `
  -p:UseAppHost=false `
  -o .\.work\publish
```

## MCP calls

### Preview

Set `target` to an IP address, DNS hostname, or exact Web App, Function App, Virtual Machine, or Application Gateway resource ID.
An IP or hostname must match fresh inventory. A resource ID is read directly from ARM, even when it
is absent from inventory; the preview reports this and remains subject to protected-resource checks,
the hosting identity's Azure RBAC, approval, and baseline verification.

```json
{
  "name": "isolate_web_or_function_app",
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

For direct resource ID lookup, for example:

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "preview",
    "target": "/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Web/sites/<app>",
    "ticket": "INC-0042"
  }
}
```

If `selectedResourceId` is omitted, a single unambiguous supported resource candidate can
produce a plan. Multiple or protected candidates require a different selection and cannot be
confirmed. Deployment slots (`Microsoft.Web/sites/slots`) are intentionally not supported by the
current isolator.

VM isolation attaches one dedicated NSG to every NIC. The optional `networkDirection` preview
argument accepts `inbound`, `outbound`, or `both`; omitting it defaults to `inbound`. The NSG
contains only the requested direction's deny-all rule unless `both` is explicitly selected. Review
the [VM NSG and rollback guide](vm-isolation.md) before enabling it; rollback is manual and is
never executed by the service.

For deployable Web App and Function App targets, see the
[isolation target deployment guide](isolation-target-deployment.md).

Application Gateway preview uses `isolate_application_gateway`. It does not accept `hostname`,
`port`, `path`, or `networkDirection` overrides because isolation affects the entire dedicated
gateway subnet. Review the [gateway NSG and rollback guide](application-gateway-v2-nsg-isolation.md)
before enabling it.

### Confirm and queue

Use only values returned by the preview:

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

`confirm` is idempotent for the same operation ID and plan digest. The first accepted submission
atomically changes `PendingApproval` to `Queued`; repeated submissions return the original task
state without another Azure write. The durable preview operation ID is the idempotency key for
this flow, scoped to the authenticated caller by the stored `actor_id`; a separate Agent-generated
key is not required. The Agent must persist and reuse the operation ID when retrying or resuming.

Idempotency is a server-side duplicate-write safeguard, not permission for an Agent to resend an
uncertain confirmation. If a confirm response times out, the connection closes, or acceptance is
otherwise unknown, use `status` or `query` to reconcile the original operation and do not send
confirm again. The only approval fallback is after the server explicitly returns `ApprovalRequired`
and the human has approved the exact operation and digest.

When `confirmation` is omitted, Copilot clients that support MCP form elicitation receive an MRTR
approval form bound to the operation and digest. If the client does not support elicitation, it
returns `ApprovalRequired`; the Agent can retry with the explicit `confirmation` text above.

The service rejects mismatched confirmation, caller, ticket context, digest, expired evidence,
or a tampered MRTR request state.

### Status

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "status",
    "operationId": "<preview-operation-id>"
  }
}
```

The result exposes:

- `PendingApproval`
- `Queued`
- `Running`
- `Verifying`
- `Expired`
- `Cancelled`
- `Isolated`
- `Failed`
- `ManualRequired`

Querying status performs no Azure or queue write.

### Cancel

Only unexpired `PendingApproval` and `Queued` operations can be cancelled. `Running` and `Verifying`
cannot be cancelled safely because the worker may already have written to ARM. Terminal operations,
including `Expired` and `Isolated`, cannot be cancelled.

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "cancel",
    "operationId": "<operation-id>",
    "reason": "Duplicate request"
  }
}
```

Cancellation is idempotent and bound to the authenticated caller. A successful request returns
`Cancelled` and removes the operation from worker selection without deleting its audit record.

### Query

Query by the exact IP address, normalized DNS hostname, or top-level Web App/Function App resource
ID used for an operation. Results are limited to operations created by the authenticated caller.

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "query",
    "target": "/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Web/sites/<app>",
    "operationStatus": "Queued",
    "limit": 20
  }
}
```

`operationStatus` and `limit` are optional; `limit` defaults to 20 and cannot exceed 100. The
`operations` array contains flat rows suitable for a client table:

| Operation ID | Target | Resource ID | Ticket | Status | Cancellable | Created | Completed |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `<operation-id>` | `<ip-or-hostname-or-resource-id>` | `<site-resource-id>` | `<ticket>` | `<status>` | `true`/`false` | `<timestamp>` | `<timestamp>` |

## PostgreSQL Worker

The App Service hosts a `BackgroundService` that polls PostgreSQL. It does not use Service Bus or
Azure Queue Storage. Before each claim cycle, the worker atomically moves `PendingApproval`
operations whose `expires_at` is in the past to `Expired`. It then claims a ready operation with
`FOR UPDATE SKIP LOCKED`, writes a lease owner and expiry, and increments `attempt_count` in the
same transaction.

An expired preview is a terminal audit record, cannot be confirmed or cancelled, and does not create
an isolation notification. Between the wall-clock expiry and the next worker poll, `status` and
`query` project the operation as `Expired` and `cancellable=false` even if its stored status has
not yet been updated.

The claim query serializes operations for the same `resource_id`, and a partial unique index
prevents more than one active `Running` or `Verifying` lease for that resource. A crashed worker
releases work automatically when its lease expires.

For each claimed operation the worker reuses the App Service, VM, or Application Gateway ARM executor and PostgreSQL
repository used by preview/status:

1. Read ARM and verify that the resource still matches the preview baseline.
2. If already isolated, complete as `Isolated` without duplicate writes.
3. Set `Verifying`, apply the approved resource-specific network change, and read back through ARM.
4. Mark `Isolated` only after all requested state is verified.
5. Requeue a bounded set of transient errors with exponential backoff.
6. Mark `ManualRequired` for drift, ambiguous readback, or unknown write outcome.
7. Mark `Failed` for non-transient errors or exhausted attempts.

Enable **Always On** in App Service so idle starts do not stop the worker. At least one active
instance must be running for queued work to progress; PostgreSQL leases make multiple instances
safe.

## Manual rollback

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

For VMs, the preview returns one NIC restoration command and one isolation-NSG deletion command
per NIC. Follow the [VM-specific rollback guide](vm-isolation.md) and verify each NIC association
before deleting its isolation NSG.

Run restore only under a separate approval and incident procedure. Do not rerun the original
confirmation to recover or roll back an operation.

## ARM transport and throttling

App Service and VM executors share one ARM client for token acquisition, request construction,
conditional headers, and safe HTTP error handling. Only foreground preview `GET` requests use
Polly, with up to two retries for transient connection errors, throttling, and selected 5xx or
408 responses. Each request has a 15-second budget through response headers. Retry delays use
exponential backoff with jitter unless ARM provides `x-ms-retry-after-ms` or `Retry-After`; if
the requested wait exceeds two seconds, the original error is returned without an early retry.

Worker reads and writes do not use this HTTP retry policy. For queued work, the Worker honors
ARM's `x-ms-retry-after-ms` or `Retry-After` value
when scheduling a transient retry; otherwise it uses the configured bounded exponential delay
with jitter. A failed write is retried only after the Worker reads back the resource and confirms
the baseline is unchanged. If the write outcome cannot be determined, the operation requires
manual reconciliation rather than an automatic retry. Synchronous ARM throttling returns HTTP 429
with a safe retry-delay suggestion when ARM provides one.

## Terminal email notification

Terminal operations can enqueue an email notification after `Isolated`, `Failed`, or
`ManualRequired`. Sending is independent from isolation state: a Graph or Exchange failure
updates the notification record but never changes the operation outcome.

The notification flow is:

1. `CompleteAsync` updates the operation terminal state and inserts one
   `isolation.notifications` row in the same PostgreSQL transaction.
2. The `NotificationWorker` claims that row with a database lease.
3. Microsoft Graph sends from the configured mailbox through
   `POST /v1.0/users/{sender}/sendMail`.
4. Graph `202 Accepted` marks the notification `Accepted`; delivery remains subject to Exchange
   Online processing and throttling.

An expired `Sending` lease is treated conservatively as a failed notification with unknown Graph
outcome rather than being resent. This avoids duplicate incident emails when the process crashes
after Graph accepted the message but before PostgreSQL recorded the acknowledgement.

In Azure China the application uses:

```text
Graph endpoint: https://microsoftgraph.chinacloudapi.cn
Token scope:    https://microsoftgraph.chinacloudapi.cn/.default
```

For public Azure it uses `https://graph.microsoft.com` and the corresponding `/.default` scope.
The endpoint is selected from `AzureAuth__Cloud`; do not mix a China ARM token with the global
Graph endpoint.

Configure recipients as actual SMTP addresses:

```text
Isolation__Notification__Enabled=true
Isolation__Notification__SenderUserId=isolation-mailer@example.cn
Isolation__Notification__RecipientAddresses__0=soc@example.cn
Isolation__Notification__RecipientAddresses__1=incident-group@example.cn
Isolation__Notification__ManagedIdentityClientId=<optional-uami-client-id>
Isolation__Notification__SubjectPrefix=[Emergency Isolation]
Isolation__Notification__SaveToSentItems=false
```

The recipient can be:

- a mail-enabled Entra user UPN/email address;
- a mail-enabled Microsoft 365 group;
- a mail-enabled security group or distribution list.

The server does not resolve Entra Object IDs into addresses by default. This avoids requiring
`User.Read.All` or `Group.Read.All`; configure the SMTP address directly.

If `Isolation__Notification__RecipientAddresses` is empty, notification is disabled
regardless of `Enabled`. The service does not create outbox rows, start the notification worker,
or alter the isolation operation. This makes the feature optional without changing runtime
configuration elsewhere.

The sender identity needs Microsoft Graph application permission `Mail.Send`. Restrict that
permission to the designated sender mailbox with the applicable Exchange RBAC/application access
scope. A dedicated notification UAMI is recommended so Graph mail permission is not combined
with the identity that can patch App Service resources. If
`ManagedIdentityClientId` is empty, the hosting credential is reused.

The email includes operation ID, incident ticket, target, App Service resource ID, outcome,
completion time, requested `publicNetworkAccess` change, and manual recovery steps. It does not
include tokens, approval text, database credentials, or automatic restoration commands executed
by the service.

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
- PostgreSQL queue/lease claiming and bounded retry;
- dedicated isolation-tool discovery permission;
- Copilot-compatible MRTR elicitation plus explicit-confirmation fallback;
- Graph notification outbox, recipient-empty skip, sender/recipient validation, and 202 acceptance;
- Serilog source classification and safe structured-property filtering;
- Azure China ARM token scope and ETag transmission;
- shared ARM transport and throttling-header handling;
- VM inbound, outbound, and explicit both-direction rule generation and readback;
- conditional full NIC PUT state preservation and bounded NSG provisioning-state polling;
- HTTP MCP discovery and tool routing.

Application code does not create RBAC definitions or assignments. Deploy authorization only through
the separately governed [organization RBAC templates](organization-rbac.md), and execute database
migrations through the database administration workflow.

## Logging

The HTTP MCP process uses Serilog and keeps console output on stderr. With
`Isolation__LogToPostgres=true`, a bounded in-process queue sends
logs to `isolation.service_logs` in batches using the same managed-identity PostgreSQL principal.
The request path never waits for a database log insert.

The `source_kind` column distinguishes:

| Source kind | Examples |
| --- | --- |
| `mcp-command` | the resource-specific isolation MCP tool |
| `isolation-service` | preview, claim, baseline, and verification orchestration |
| `isolation-worker` | PostgreSQL queue polling, lease processing, retry, and verification |
| `notification-worker` | PostgreSQL notification outbox polling and retry |
| `graph-mail` | Microsoft Graph sendMail requests and sanitized failures |
| `azure-arm` | App Service ARM adapter |
| `postgres` | inventory and operation repository |
| `mcp-framework` | Model Context Protocol handlers |
| `http-framework` | ASP.NET Core authentication and hosting |
| `application` | uncategorized application code |

The table stores source context, operation and invocation IDs, message template, rendered message,
level, environment, exception type, and an allow-listed JSON property set. Tokens, client secrets,
confirmation strings, and backend response bodies are excluded by the sink. Database write
failures go to Serilog SelfLog on stderr and the batch is retried.
