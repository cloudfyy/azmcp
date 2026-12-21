# MCP server configuration

This guide covers the server's stdio and HTTP transports, client setup, Azure cloud selection,
and authentication. For building, publishing, and testing, see the
[development guide](development.md). Run the PowerShell examples from the repository root.

## Configuration sources

The server reads `appsettings.json` from its executable directory. Environment variables
override those settings; use double underscores for nested keys, for example
`AzureAuth__Cloud` for `AzureAuth:Cloud`. Set variables in the server process environment,
not only in a separate terminal. Restart the server after changing configuration.

The published directory includes `appsettings.json`; keep it with the executable. Do not
put client secrets in this file, MCP client configuration, or source control. Inject secrets
through environment variables or a managed secret store.

### Settings reference

Values shown for `appsettings.json` are the committed defaults.

| JSON key | Environment variable | Default | Description |
| --- | --- | --- | --- |
| `AzureAuth:Cloud` | `AzureAuth__Cloud` | `AzurePublic` | `AzurePublic` or `AzureChina`; selects the Entra authority and ARM environment for both transports. Other values fail startup. |
| `AzureAuth:Strategy` | `AzureAuth__Strategy` | `OnBehalfOf` | HTTP downstream identity: `OnBehalfOf` or `HostingEnvironmentIdentity`. Stdio always uses the hosting identity. |
| `AzureAuth:ManagedIdentityClientId` | `AzureAuth__ManagedIdentityClientId` | empty | User-assigned managed identity client ID. Empty selects system-assigned identity. Applies to the hosting identity. |
| `Entra:TenantId` | `Entra__TenantId` | empty | Required nonempty tenant UUID for HTTP; optionally restricts the Azure CLI credential to that tenant. |
| `Entra:ClientId` | `Entra__ClientId` | empty | Required nonempty server application client UUID for HTTP. |
| `Entra:ClientSecret` | `Entra__ClientSecret` | not set | Required for HTTP OBO; not required for hosting-identity mode. |
| `Mcp:Resource` | `Mcp__Resource` | `http://localhost:5000/mcp` | HTTP protected-resource identifier advertised to clients; see [HTTP configuration](#http-configuration). |
| `Isolation:Enabled` | `Isolation__Enabled` | `false` | Enables the HTTP-only `isolate` MCP tool after all other required isolation settings are configured. |
| `Isolation:PostgresHost` | `Isolation__PostgresHost` | empty | Azure PostgreSQL Flexible Server FQDN used by the control service. |
| `Isolation:PostgresDatabase` | `Isolation__PostgresDatabase` | `inventory` | Inventory and isolation-operation database. |
| `Isolation:PostgresUsername` | `Isolation__PostgresUsername` | empty | PostgreSQL Entra principal for the control App Service identity. |
| `Isolation:ProtectedResourceIds` | `Isolation__ProtectedResourceIds__0` | empty array | Exact control-plane resource IDs that `isolate` must never target. Include the Automation Account, PostgreSQL server, and control App Service. |
| `Isolation:LogToPostgres` | `Isolation__LogToPostgres` | `true` | Writes structured Serilog events to `isolation.service_logs` when isolation is enabled. |
| `Logging:LogLevel:Default` | `Logging__LogLevel__Default` | `Information` | Default log level. |
| `Logging:LogLevel:Microsoft.AspNetCore` | `Logging__LogLevel__Microsoft.AspNetCore` | `Warning` | ASP.NET Core log level. |
| `Logging:LogLevel:Azure` | `Logging__LogLevel__Azure` | `Warning` | Azure SDK log level. |

Hosting environment credentials use Azure Identity's own variables, such as `AZURE_TENANT_ID`,
`AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET`; `Entra__ClientSecret` is for HTTP OBO and does
not configure `EnvironmentCredential`.

### Logging

Logs use Serilog for both transports. Console output is written to stderr; stdout remains
reserved for MCP stdio messages. The server does not write log files.

When isolation is enabled and `Isolation__LogToPostgres=true`, Serilog also queues application,
MCP, isolation, ARM, PostgreSQL, and framework events for batched insertion into
`isolation.service_logs`. Queue overflow or PostgreSQL write failure is reported through Serilog
SelfLog on stderr, and database batches are retried. Only a property allow-list is persisted;
tokens, client secrets, confirmation strings, and backend response bodies are not copied.

Each tool invocation logs its start and completion with a generated `OperationId` and tool
name. Completion logs include duration in milliseconds and either the `Created` flag on
success, or the sanitized tool status, Azure HTTP status when available, and exception type
on failure. Cancellation is logged and propagated. These IDs correlate this server's start and
completion records; they are not MCP request IDs or Azure request IDs. Tool arguments, tokens,
exception messages, and backend response bodies are not included in these application logs.
Other framework and SDK categories have their own logging behavior; review their output before
enabling verbose logging in production.

Set `Logging:LogLevel` in `appsettings.json` or use environment variables in the server
process. Supported minimum levels are `Trace`, `Debug`, `Information`, `Warning`, `Error`,
`Critical`, and `None`; more specific categories override `Default`. For example:

```powershell
$env:Logging__LogLevel__Default = "Warning"
$env:Logging__LogLevel__Azmcp = "Information"
.\.work\publish\azmcp-quar.exe --transport stdio
```

In VS Code, place the same variables in the server entry's `env` object and restart the
server. Success, start, and cancellation records are `Information`; expected 4xx tool errors
are `Warning`, and 5xx failures are `Error`. Lowering a category's minimum level increases
output; setting it to `None` disables that category.

### Startup options

```text
azmcp-quar [server start] [--transport stdio|http] [--urls <binding>] [--read-only]
```

| Option | Default | Description |
| --- | --- | --- |
| `--transport` | `stdio` | Select `stdio` or `http`. |
| `--urls` | `http://localhost:5000` for HTTP | HTTP only. One HTTPS origin or HTTP loopback origin, without a path other than `/`, user info, query, or fragment. |
| `--read-only` | off | Hide mutating MCP tools, including `resourcegroup_create` and `isolate`, and reject direct attempts to invoke them. |

Specify each option at most once. `--urls` sets the listener, whereas `Mcp__Resource` is the
externally visible resource identifier advertised to clients.

## Stdio configuration

Stdio is the default transport. The server uses its hosting environment identity for Azure
operations; `AzureAuth__Strategy` does not switch stdio to OBO.

1. Publish the executable as described in the
   [development guide](development.md#publish-a-windows-executable), or download and install
   the GitHub Actions artifact as described in the [README](../README.md#download-a-build).
2. Authenticate the hosting identity and give it the necessary Azure RBAC permissions. For
   local Azure CLI authentication, run `az login --tenant <tenant-id>`.
3. Configure an MCP client to launch the server. In VS Code, open the repository as the
   workspace and use the included [`.vscode/mcp.json`](../.vscode/mcp.json):

   ```json
   {
     "servers": {
       "azmcp-resource-quarantine": {
         "type": "stdio",
         "command": "${workspaceFolder}\\.work\\publish\\azmcp-quar.exe",
         "args": [
           "--transport",
           "stdio"
         ]
       }
     }
   }
   ```

The published executable is self-contained; do not use `dotnet` as its command. Standard output
is reserved for MCP messages, and logs go to standard error. Add `--read-only` to `args` if
write tools should not be available.

### Hosting identity

The credential chain tries environment credentials, managed identity, then Azure CLI.
For managed identity, leave `AzureAuth__ManagedIdentityClientId` empty for the system-assigned
identity or set it to the user-assigned identity's client ID. Ensure the chosen identity has
resource-group read/write permissions on the target subscription. Subscription name lookup
also requires permission to list accessible subscriptions.

## Azure China

Set `AzureAuth__Cloud` to `AzureChina` in the server process. The setting applies to both
transports and selects the China Entra authority and ARM endpoint and token audience. The
default `AzurePublic` selects the public cloud. The tenant, application registrations, Azure
identity, subscription, and region must belong to or be available in the selected cloud.

For Azure CLI authentication:

```powershell
az cloud set --name AzureChinaCloud
az login --tenant <china-tenant-id>
```

`az cloud set` changes the active cloud for the current CLI profile; coordinate the change if
the profile is shared. The CLI must be signed in to the same cloud selected for the server.
For example, add this property to the VS Code server entry, alongside `command` and `args`:

```json
"env": {
  "AzureAuth__Cloud": "AzureChina"
}
```

Use a China subscription and a supported China region, for example `chinaeast2`. If using
environment credentials, configure Azure Identity's `AZURE_*` variables for an application
registered in the China tenant. For HTTP, register both server and client applications there.

## HTTP configuration

HTTP requires a valid Microsoft Entra access token; MCP access cannot be anonymous. Only
`/health` and protected-resource metadata are anonymous. The HTTP transport is stateless.

### Prepare Microsoft Entra applications

1. Register a single-tenant **server application** configured to accept v2 access tokens.
2. Set its Application ID URI to `api://<server-client-id>` and expose the delegated scope
   `Mcp.Tools.ReadWrite`.
3. Register or configure the **MCP client application** with the correct redirect URI and
   delegated permission to that scope. Grant the consent required by the tenant. This sample
   does not provide dynamic client registration or a login UI.
4. To use `isolate`, expose delegated scope `Mcp.Tools.Isolate` and application role
   `Mcp.Tools.Isolate.All`. Authorization for `isolate` requires this permission in addition to
   the base MCP permission. See the [isolation guide](isolation-mcp.md).
5. For OBO, give the server application delegated **Azure Service Management /
   user_impersonation** permission and obtain the required consent. Create a client credential
   and supply it securely.
6. Grant the calling user the required Azure RBAC permissions on the subscription. Isolation
   instead uses the control App Service managed identity and exact-target Azure RBAC.

### Run with on-behalf-of authentication

For a local listener, after configuring the applications:

```powershell
$env:Entra__TenantId = "<tenant-id>"
$env:Entra__ClientId = "<server-application-client-id>"
$env:Entra__ClientSecret = "<inject-from-your-secret-store>"
$env:AzureAuth__Strategy = "OnBehalfOf"
$env:Mcp__Resource = "http://localhost:5000/mcp"
.\.work\publish\azmcp-quar.exe --transport http
```

Set `AzureAuth__Cloud=AzureChina` before startup if using Azure China.

Connect an MCP HTTP client to `http://localhost:5000/mcp`, requesting
`api://<server-client-id>/Mcp.Tools.ReadWrite`. The token audience must be the server client
ID; its issuer and tenant must match the configured tenant. The server validates the issuer,
audience, lifetime, and signing key. OBO requires an authenticated delegated user token from
that tenant, rejects application-only tokens, and exchanges the user's token for an ARM token.
It does not fall back to the server's identity on failure; user RBAC remains enforced.

### Use the hosting identity instead

Set `AzureAuth__Strategy=HostingEnvironmentIdentity` to use the server's environment,
managed, or CLI identity for downstream Azure operations. An OBO client secret is not required.
HTTP callers still need the exact delegated scope `Mcp.Tools.ReadWrite` or application role
`Mcp.Tools.ReadWrite.All`; define and assign that role explicitly for application callers.
All authorized callers share the hosting identity's Azure permissions.

### Listener, metadata, and deployment

- The default listener is `http://localhost:5000`; override it with `--urls` for HTTP.
- Set `Mcp__Resource` to the externally visible URL ending in exactly `/mcp`. It must be
  HTTPS, except that HTTP is allowed for loopback. User info, query, and fragment are rejected.
- MCP is at `/mcp`, health is at `/health`, and protected-resource metadata is at
  `/.well-known/oauth-protected-resource/mcp`. The metadata advertises the resource,
  authorization server, delegated scope, and bearer header method.
- Terminate TLS at the server or a trusted reverse proxy. Keep proxy-to-server traffic on a
  protected loopback/network path; do not expose the loopback HTTP listener directly.
- The committed tenant and client IDs are blank. Azure SDK retry defaults are used;
  cancellation propagates throughout tool execution. ARM clients disable automatic redirects.

With the local HTTP server running, inspect its anonymous endpoints:

```powershell
Invoke-WebRequest http://localhost:5000/health
Invoke-RestMethod http://localhost:5000/.well-known/oauth-protected-resource/mcp
```

## Troubleshooting

- **Startup rejects configuration:** check exact cloud and strategy values, HTTP tenant and
  client UUIDs, OBO secret, resource URL, and listener restrictions above.
- **Azure authentication fails:** verify the selected cloud, CLI active cloud, tenant, and
  credential chain. `Entra__TenantId` restricts the Azure CLI credential but does not replace
  Azure Identity's environment-credential settings.
- **HTTP returns 401:** verify the token's audience, issuer, tenant, lifetime, and signature.
  **403:** verify the exact delegated scope or application role and its consent/assignment.
- **Azure returns authorization errors:** check RBAC for the actual downstream identity.
  OBO uses the caller; hosting-identity mode and stdio use the server identity.
- **PostgreSQL logging fails:** check the control identity's `INSERT` grant on
  `isolation.service_logs`, the isolation migration, and Serilog SelfLog messages on stderr.
- **Tool missing:** check whether `--read-only` was supplied. `isolate` additionally requires
  `Isolation__Enabled=true`, HTTP transport, and `Mcp.Tools.Isolate` or its application role.

Default offline checks do not perform a real Azure operation or OBO exchange. Real allowed
and denied OBO RBAC validation remains necessary before production use.
