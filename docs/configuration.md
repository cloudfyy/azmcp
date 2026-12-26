# MCP server configuration

This guide covers the HTTP-only MCP server, client setup, Azure cloud selection, and
authentication. For building, publishing, and testing, see the
[development guide](development.md). Run the PowerShell examples from the repository root.

## Configuration sources

The server reads `appsettings.json` from its published assembly directory. Environment variables
override those settings; use double underscores for nested keys, for example
`AzureAuth__Cloud` for `AzureAuth:Cloud`. Set variables in the server process environment,
not only in a separate terminal. Restart the server after changing configuration.

The published directory includes `appsettings.json`; keep it beside `azmcp-quar.dll`. Do not
put client secrets in this file, MCP client configuration, or source control. Inject secrets
through environment variables or a managed secret store.

### Settings reference

Values shown for `appsettings.json` are the committed defaults.

| JSON key | Environment variable | Default | Description |
| --- | --- | --- | --- |
| `AzureAuth:Cloud` | `AzureAuth__Cloud` | `AzureChina` | `AzurePublic` or `AzureChina`; selects Entra, ARM, PostgreSQL, and Graph endpoints. Other values fail startup. |
| `AzureAuth:Strategy` | `AzureAuth__Strategy` | `HostingEnvironmentIdentity` | HTTP downstream identity. Resource-isolation tools require this value. |
| `AzureAuth:ManagedIdentityClientId` | `AzureAuth__ManagedIdentityClientId` | empty | User-assigned managed identity client ID. Empty selects system-assigned identity. Applies to the hosting identity. |
| `Entra:TenantId` | `Entra__TenantId` | empty | Required nonempty tenant UUID for HTTP; optionally restricts the Azure CLI credential to that tenant. |
| `Entra:ClientId` | `Entra__ClientId` | empty | Required nonempty server application client UUID for HTTP. |
| `Entra:ClientSecret` | `Entra__ClientSecret` | not set | Required for HTTP OBO; not required for hosting-identity mode. |
| `Mcp:Resource` | `Mcp__Resource` | `http://localhost:5000/mcp` | HTTP protected-resource identifier advertised to clients; see [HTTP configuration](#http-configuration). |
| `Isolation:Enabled` | `Isolation__Enabled` | `false` | Enables the HTTP-only `isolate_web_or_function_app` and `isolate_virtual_machine` MCP tools after all required isolation settings are configured. |
| `Isolation:PostgresHost` | `Isolation__PostgresHost` | empty | Azure PostgreSQL Flexible Server FQDN used by the control service. |
| `Isolation:PostgresDatabase` | `Isolation__PostgresDatabase` | `inventory` | Inventory and isolation-operation database. |
| `Isolation:PostgresUsername` | `Isolation__PostgresUsername` | empty | PostgreSQL Entra principal for the control App Service identity. |
| `Isolation:ArmApiVersion` | `Isolation__ArmApiVersion` | `2024-04-01` | ARM API version used for Web App and Function App isolation. |
| `Isolation:ComputeArmApiVersion` | `Isolation__ComputeArmApiVersion` | `2024-07-01` | ARM API version used to read VM network profiles. |
| `Isolation:NetworkArmApiVersion` | `Isolation__NetworkArmApiVersion` | `2024-05-01` | ARM API version used for NIC and NSG operations. |
| `Isolation:GatewayEnabled` | `Isolation__GatewayEnabled` | `false` | Enables `isolate_application_gateway` when base isolation is also enabled. Keep false until the [NSG production gate](application-gateway-v2-nsg-isolation.md#azure-china真实验收门禁) passes. |
| `Isolation:GatewayArmApiVersion` | `Isolation__GatewayArmApiVersion` | `2024-05-01` | Independently pinned ARM API version for Application Gateway, subnet, and NSG operations. Validate in the destination cloud before enabling this capability. |
| `Isolation:ProtectedResourceIds` | `Isolation__ProtectedResourceIds__0` | empty array | Configurable exact resource-ID blocklist used to protect control-plane resources from isolation tools. Include the Automation Account, PostgreSQL server, and control App Service. The control-plane Bicep derives all three IDs automatically. |
| `Isolation:LogToPostgres` | `Isolation__LogToPostgres` | `true` | Writes structured Serilog events to `isolation.service_logs` when isolation is enabled. |
| `Isolation:Notification:Enabled` | `Isolation__Notification__Enabled` | `false` | Enables terminal-operation email only when at least one recipient is configured. |
| `Isolation:Notification:SenderUserId` | `Isolation__Notification__SenderUserId` | empty | Microsoft 365 sender mailbox UPN/email or object ID. |
| `Isolation:Notification:RecipientAddresses` | `Isolation__Notification__RecipientAddresses__0` | empty array | User UPN/email or mail-enabled group SMTP addresses. Empty means skip all notification work. |
| `Isolation:Notification:ManagedIdentityClientId` | `Isolation__Notification__ManagedIdentityClientId` | empty | Optional dedicated UAMI client ID for Graph; empty reuses the hosting credential. |
| `Isolation:Notification:SubjectPrefix` | `Isolation__Notification__SubjectPrefix` | `[Emergency Isolation]` | Prefix added to terminal-operation notification subjects. |
| `Isolation:Notification:TerminalStatuses` | `Isolation__Notification__TerminalStatuses__0` | `Isolated`, `Failed`, `ManualRequired` | Terminal operation statuses that create email outbox records. |
| `Isolation:Notification:SaveToSentItems` | `Isolation__Notification__SaveToSentItems` | `false` | Saves Graph-submitted messages in the sender's Sent Items mailbox. |
| `Isolation:Notification:WorkerPollIntervalSeconds` | `Isolation__Notification__WorkerPollIntervalSeconds` | `5` | Delay between empty notification-outbox polls. |
| `Isolation:Notification:WorkerLeaseDurationSeconds` | `Isolation__Notification__WorkerLeaseDurationSeconds` | `120` | Notification outbox lease duration. |
| `Isolation:Notification:WorkerMaxAttempts` | `Isolation__Notification__WorkerMaxAttempts` | `5` | Maximum transient Graph send attempts. |
| `Isolation:Notification:WorkerRetryBaseSeconds` | `Isolation__Notification__WorkerRetryBaseSeconds` | `10` | Initial Graph retry delay. |
| `Isolation:Notification:WorkerRetryMaxSeconds` | `Isolation__Notification__WorkerRetryMaxSeconds` | `600` | Maximum Graph retry delay. |
| `Isolation:WorkerEnabled` | `Isolation__WorkerEnabled` | `true` | Runs the PostgreSQL isolation queue worker in App Service. |
| `Isolation:WorkerPollIntervalSeconds` | `Isolation__WorkerPollIntervalSeconds` | `2` | Delay between empty queue polls. |
| `Isolation:WorkerLeaseDurationSeconds` | `Isolation__WorkerLeaseDurationSeconds` | `120` | PostgreSQL operation lease duration. |
| `Isolation:WorkerMaxAttempts` | `Isolation__WorkerMaxAttempts` | `3` | Maximum bounded attempts for transient failures. |
| `Isolation:WorkerRetryBaseSeconds` | `Isolation__WorkerRetryBaseSeconds` | `5` | Initial local exponential retry delay; retries include up to 20% negative jitter. |
| `Isolation:WorkerRetryMaxSeconds` | `Isolation__WorkerRetryMaxSeconds` | `60` | Maximum local exponential retry delay. An ARM `Retry-After` or `x-ms-retry-after-ms` hint takes precedence and may exceed this value. |
| `Logging:LogLevel:Default` | `Logging__LogLevel__Default` | `Information` | Default log level. |
| `Logging:LogLevel:Microsoft.AspNetCore` | `Logging__LogLevel__Microsoft.AspNetCore` | `Warning` | ASP.NET Core log level. |
| `Logging:LogLevel:Azure` | `Logging__LogLevel__Azure` | `Warning` | Azure SDK log level. |

`Expired` and `Cancelled` are terminal audit states but intentionally do not create isolation email
notifications. Preview expiration is processed by the isolation Worker, so
`Isolation__WorkerEnabled` must remain enabled for persisted cleanup.

Hosting environment credentials use Azure Identity's own variables, such as `AZURE_TENANT_ID`,
`AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET`; `Entra__ClientSecret` is for HTTP OBO and does
not configure `EnvironmentCredential`.

### Logging

Logs use Serilog. Console output is written to stderr, and the server does not write local
log files.

When isolation is enabled and `Isolation__LogToPostgres=true`, Serilog also queues application,
MCP, isolation, ARM, PostgreSQL, and framework events for batched insertion into
`isolation.service_logs`. Queue overflow or PostgreSQL write failure is reported through Serilog
SelfLog on stderr, and database batches are retried. Only a property allow-list is persisted;
tokens, client secrets, confirmation strings, and backend response bodies are not copied.

Each tool invocation logs its start and completion with a generated `InvocationId` and tool
name. Completion logs include duration, action, and sanitized status; failure logs include the
exception type. `isolation-service` records additionally carry the persisted operation ID.
These IDs are local correlation fields, not MCP request IDs or Azure request IDs. Tool
arguments, tokens, confirmation strings, and backend response bodies are not included.
Other framework and SDK categories have their own logging behavior; review their output before
enabling verbose logging in production.

Set `Logging:LogLevel` in `appsettings.json` or use environment variables in the server
process. Supported minimum levels are `Trace`, `Debug`, `Information`, `Warning`, `Error`,
`Critical`, and `None`; more specific categories override `Default`. For example:

```powershell
$env:Logging__LogLevel__Default = "Warning"
$env:Logging__LogLevel__Azmcp = "Information"
dotnet .\.work\publish\azmcp-quar.dll
```

For local runs, set these variables on the `dotnet` process and restart it. For App Service,
set them as application settings. Success, start, and cancellation records are `Information`; expected 4xx tool errors
are `Warning`, and 5xx failures are `Error`. Lowering a category's minimum level increases
output; setting it to `None` disables that category.

### Startup options

```text
dotnet .\azmcp-quar.dll [server start] [--urls <binding>] [--read-only]
```

| Option | Default | Description |
| --- | --- | --- |
| `--urls` | `http://localhost:5000` | One HTTPS origin or HTTP loopback origin, without a path other than `/`, user info, query, or fragment. |
| `--read-only` | off | Hide all isolation tools, reject tool calls, and do not start the PostgreSQL worker. |

Specify each option at most once. `--urls` sets the listener, whereas `Mcp__Resource` is the
externally visible resource identifier advertised to clients.

## Hosting identity

The credential chain tries environment credentials, managed identity, then Azure CLI.
For managed identity, leave `AzureAuth__ManagedIdentityClientId` empty for the system-assigned
identity or set it to the user-assigned identity's client ID. The isolation control identity
requires the resource-specific App Service, VM, or Application Gateway role (as applicable) and the PostgreSQL grants documented in the
[isolation guide](isolation-mcp.md); it must not be granted permission to the protected
control App Service.

## Azure China

Set `AzureAuth__Cloud` to `AzureChina` in the server process. This selects the China Entra
authority, ARM endpoint, and PostgreSQL token audience. The
default is already `AzureChina`; set `AzurePublic` to use the public cloud. The tenant, application registrations, Azure
identity, subscription, and region must belong to or be available in the selected cloud.

For Azure CLI authentication:

```powershell
$TenantId = '<tenant-id>'

az cloud set --name AzureChinaCloud
az login --tenant $TenantId
```

`az cloud set` changes the active cloud for the current CLI profile; coordinate the change if
the profile is shared. The CLI must be signed in to the same cloud selected for the server.
Use a China subscription and a supported China region, for example `chinaeast2`. If using
environment credentials, configure Azure Identity's `AZURE_*` variables for an application
registered in the China tenant. For HTTP, register both server and client applications there.

## HTTP configuration

HTTP requires a valid Microsoft Entra access token; MCP access cannot be anonymous. Only
`/health` and protected-resource metadata are anonymous. The HTTP transport is stateless.

### Prepare Microsoft Entra applications

1. Register a single-tenant **server application** configured to accept v2 access tokens.
2. Set its Application ID URI to `api://<server-client-id>` and expose the delegated scopes
   `Mcp.Tools.Basic` and `Mcp.Tools.Isolate`.
3. Register or configure the **MCP client application** with the correct redirect URI and
   delegated permission to those scopes. Grant the consent required by the tenant. This sample
   does not provide dynamic client registration or a login UI.
4. Define application roles `Mcp.Tools.Basic.All` and `Mcp.Tools.Isolate.All` for
   application callers. Authorization for either isolation tool requires its permission in addition to the
   base MCP permission. See the [isolation guide](isolation-mcp.md).
5. Grant the dedicated isolation identity the organization-approved resource-specific role separately
   through the [organization RBAC deployment](organization-rbac.md), and grant the control
   identity PostgreSQL access. The calling user is authorized by the MCP scopes/roles and incident
   process, not by direct Azure RBAC for the MCP caller.

### Custom agents using client credentials

A custom agent that runs without a signed-in user can call the MCP server as an Entra service
principal using the OAuth 2.0 client-credentials flow. The agent authenticates to Entra with its
own confidential-client credential; it does not send that credential to the MCP server. The
server validates the resulting bearer access token and authorizes the caller from its application
roles.

1. Register a separate single-tenant **agent client application**. Create a certificate or client
   secret for the agent and store it in the agent's secret store.
2. In the agent application's **API permissions**, add the server application's **Application
   permissions** `Mcp.Tools.Basic.All`, then grant tenant admin consent. Grant
   `Mcp.Tools.Isolate.All` in addition to `Mcp.Tools.Basic.All` only if this agent is
   specifically approved to use the isolation tools.
3. Configure the agent to request a token for
   `api://<server-app-client-id>/.default` with its tenant, client ID, and client credential.
   Attach the access token as `Authorization: Bearer <access-token>` on requests to
   `Mcp__Resource`.
4. Verify the token has the server app as its audience, the configured tenant as `tid`, and the
   assigned permission in `roles`. Client-credentials tokens use `roles`, not delegated `scp`.

For example, the token endpoint is
`https://login.microsoftonline.com/<tenant-id>/oauth2/v2.0/token` in Azure Public and
`https://login.chinacloudapi.cn/<tenant-id>/oauth2/v2.0/token` in Azure China. The request uses
`grant_type=client_credentials`, `client_id=<agent-client-id>`,
`client_secret=<agent-client-secret>`, and
`scope=api://<server-app-client-id>/.default`. Prefer a certificate over a long-lived secret
where supported. Never put the client credential in the MCP server configuration, agent prompt,
or source control.

The agent application must be distinct from the server application. Application-role assignment
is the authorization boundary: possession of an agent credential alone does not grant MCP access.
`AzureAuth__Strategy` continues to select the server's identity for downstream Azure operations;
it is independent of the inbound agent authentication flow. Use
`HostingEnvironmentIdentity` for shared server-side Azure access, or `OnBehalfOf` only when
delegated user tokens and OBO behavior are needed.

The server identifies an isolation caller as `<tenant-id>:<oid>`. For a delegated user token, `oid`
is the user object ID. For a client-credentials token, `oid` is the service-principal object ID of
the agent client application. Operations, cancellation, and query results are therefore scoped per
service principal for application callers. Multiple agents using the same application registration
and service principal are the same isolation caller; they can see and cancel each other's
operations. Register separate agent client applications/service principals when those agents need
separate task boundaries. Client credentials have no end-user identity, so an instance name,
machine name, IP address, or caller-supplied header cannot securely provide user-level separation.

For Azure China, create or reconcile the server registration idempotently with:

```powershell
& .\scripts\Configure-McpEntraServerApp.ps1
```

The script preserves unrelated scopes and roles, renames the legacy `Mcp.Tools.ReadWrite`
scope and `Mcp.Tools.ReadWrite.All` role while preserving their IDs. Set the returned Client ID as
`mcpServerClientId` in the control-plane Bicep parameters before deployment.
After running it, update delegated clients to request `Mcp.Tools.Basic`, then obtain a fresh token.
Grant consent again for the renamed delegated scope. Service principals retain their role
assignment when the script can preserve the existing role ID; obtain a fresh token after
reconciliation and verify it contains `Mcp.Tools.Basic.All`.

### Run locally with the hosting identity

For a local listener, use Azure CLI as the local hosting identity after signing in:

```powershell
$env:Entra__TenantId = "<tenant-id>"
$env:Entra__ClientId = "<server-application-client-id>"
$env:AzureAuth__Strategy = "HostingEnvironmentIdentity"
$env:Mcp__Resource = "http://localhost:5000/mcp"
dotnet .\.work\publish\azmcp-quar.dll
```

Set `AzureAuth__Cloud=AzureChina` before startup if using Azure China.

Connect an MCP HTTP client to `http://localhost:5000/mcp`, requesting
`api://<server-client-id>/Mcp.Tools.Basic` and `Mcp.Tools.Isolate`. The token audience must
be the server client ID; its issuer and tenant must match the configured tenant.

### Hosting identity

Set `AzureAuth__Strategy=HostingEnvironmentIdentity` to use the server's environment,
managed, or CLI identity for downstream Azure operations. An OBO client secret is not required.
HTTP callers still need the exact delegated scope `Mcp.Tools.Basic` or application role
`Mcp.Tools.Basic.All`; define and assign that role explicitly for application callers.
All authorized callers share the hosting identity's Azure permissions. OBO mode remains a
generic hosting option, but the isolation tools reject it and it is not used by this application.

### Listener, metadata, and deployment

- The default listener is `http://localhost:5000`; override it with `--urls`.
- Set `Mcp__Resource` to the externally visible URL ending in exactly `/mcp`. It must be
  HTTPS, except that HTTP is allowed for loopback. User info, query, and fragment are rejected.
- MCP is at `/mcp`, health is at `/health`, and protected-resource metadata is at
  `/.well-known/oauth-protected-resource/mcp`. The metadata advertises the resource,
  authorization server, delegated scope, and bearer header method.
- In App Service, rely on the .NET 10 platform runtime and HTTPS endpoint. Terminate TLS at the
  service or a trusted reverse proxy; keep any internal hop protected.
- Enable **Always On** so the PostgreSQL BackgroundService continues polling while the site is idle.
  Keep at least one App Service instance active. The worker uses database leases, so scaling to
  multiple instances remains safe.
- The committed tenant and client IDs are blank. Azure SDK retry defaults are used;
  cancellation propagates throughout tool execution. ARM clients disable automatic redirects.

With the local HTTP server running, inspect its anonymous endpoints:

```powershell
Invoke-WebRequest http://localhost:5000/health
Invoke-RestMethod http://localhost:5000/.well-known/oauth-protected-resource/mcp
```

## Troubleshooting

- **Startup rejects configuration:** check exact cloud and strategy values, HTTP tenant and
  client UUIDs, resource URL, and listener restrictions above.
- **Azure authentication fails:** verify the selected cloud, CLI active cloud, tenant, and
  credential chain. `Entra__TenantId` restricts the Azure CLI credential but does not replace
  Azure Identity's environment-credential settings.
- **HTTP returns 401:** verify the token's audience, issuer, tenant, lifetime, and signature.
  **403:** verify the exact delegated scope or application role and its consent/assignment.
- **Azure returns authorization errors:** check RBAC for the control App Service managed
  identity.
- **PostgreSQL logging fails:** check the control identity's `INSERT` grant on
  `isolation.service_logs`, the isolation migration, and Serilog SelfLog messages on stderr.
- **Tool missing:** check whether `--read-only` was supplied. Isolation tools additionally require
  `Isolation__Enabled=true` and `Mcp.Tools.Isolate` or its application role.

Default offline checks do not perform a real Azure operation. Live isolation permission and
PostgreSQL validation remains necessary before production use.
