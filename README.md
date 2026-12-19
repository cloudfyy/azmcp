# Standalone Azure MCP demo

A small, independently buildable server based on the hosting and dependency-injection design of
[Template.Mcp.Server](https://github.com/microsoft/mcp/tree/main/servers/Template.Mcp.Server).
Copy this entire directory to use it outside the parent repository.

Unlike the repository template, this project uses public NuGet packages directly instead of
referencing repository Core projects. It exposes one tool rather than copying the full CLI
command tree, namespace router, telemetry system, or packaging pipelines.

## Requirements and layout

- .NET 10 SDK.
- Access to NuGet.org for package restore.
- Azure CLI login, environment credentials, or managed identity for real Azure operations.
- Microsoft Entra application registrations for authenticated HTTP.

All source, tests, configuration, and documentation are under this directory:

```text
azmcp
  src\Azmcp.Server
    Authentication     Incoming permission checks and outgoing credential providers
    Commands           MCP resource-group tool
    Hosting            stdio / HTTP host and MCP registration
    Models             Validated input and source-generated JSON contracts
    Services           Azure Resource Manager operations
  tests
    Azmcp.Server.Tests Offline tests and explicitly enabled live test
    test-resources.bicep
    test-resources-post.ps1
  .vscode\mcp.json      stdio client configuration when this directory is the workspace
```

The local MSBuild and NuGet configuration prevents inheritance of parent-repository build
targets and package feeds. No project reference points outside this directory.

## Build and test

Run these commands from this directory:

```powershell
dotnet build .\Azmcp.slnx
dotnet test --project .\tests\Azmcp.Server.Tests\Azmcp.Server.Tests.csproj --no-build --filter-not-trait "TestType=Live"
```

The tests cover actual stdio process startup, authenticated HTTP discovery and invocation,
401/403 responses, OAuth protected-resource metadata, input validation, Azure SDK HTTP
requests, existing-group behavior, and sanitized failures. Offline tests never create Azure
resources. The SDK's native .NET 10 Microsoft Testing Platform syntax does not use a `--`
separator before test filters.

If NuGet.org is blocked by local networking, Microsoft's public .NET feed is an alternative:

```powershell
dotnet restore .\Azmcp.slnx --source https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json
dotnet build .\Azmcp.slnx --no-restore
```

Production code enables AOT analysis and disables reflection-based JSON serialization.
Native publishing additionally requires the platform's .NET Native AOT compiler prerequisites:

```powershell
dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj -c Release -r win-x64 -p:PublishAot=true -o .\.work\native
```

To run the same stdio protocol check against that native executable:

```powershell
$env:AZMCP_TEST_SERVER_PATH = (Resolve-Path .\.work\native\azmcp-demo.exe).Path
dotnet test --project .\tests\Azmcp.Server.Tests\Azmcp.Server.Tests.csproj --no-build --filter-class "*StdioProtocolTests"
Remove-Item Env:\AZMCP_TEST_SERVER_PATH
```

## Local stdio

Sign in to the intended Azure tenant before making real tool calls:

```powershell
az login --tenant <tenant-id>
dotnet .\src\Azmcp.Server\bin\Debug\net10.0\azmcp-demo.dll --transport stdio
```

Open this directory as the VS Code workspace to use [.vscode/mcp.json](.vscode/mcp.json).
Build first: the client launches the built assembly directly so build output cannot corrupt
the MCP stdio channel. Logs go to stderr.

The credential provider tries environment credentials, managed identity, then Azure CLI.
Set `AzureAuth__ManagedIdentityClientId` for a user-assigned managed identity. An optional
`Entra__TenantId` restricts the Azure CLI credential to that tenant.

### Azure China

The default cloud is Azure public. To use Azure China, set the cloud before starting the server:

```powershell
$env:AzureAuth__Cloud = "AzureChina"
az cloud set --name AzureChinaCloud
az login --tenant <china-tenant-id>
dotnet .\src\Azmcp.Server\bin\Debug\net10.0\azmcp-demo.dll --transport stdio
```

`az cloud set` changes the active Azure CLI cloud for the current CLI profile; coordinate this
change if that profile is shared. The CLI must be signed in to the same cloud selected for the
server. Use a China subscription and a supported China region, for example `chinaeast2`.
For environment credentials, use the tenant, client ID, and secret from an application registered
in Azure China. Managed identity must also belong to the selected cloud.

The setting applies to both stdio and HTTP: it selects the Entra authority, ARM endpoint, and
ARM token audience. For HTTP, register the server and client applications in the China tenant,
set `AzureAuth__Cloud` as above, and follow the HTTP setup below. `AzurePublic` restores the
default; other values are rejected at startup.

## The demo tool

`resourcegroup_create` has exactly three required arguments:

```json
{
  "subscription": "<subscription ID or exact display name>",
  "resourceGroup": "rg-mcp-demo",
  "location": "eastus"
}
```

The tool returns both MCP text content and typed `structuredContent`, for example:

```json
{
  "id": "/subscriptions/<subscription-id>/resourceGroups/rg-mcp-demo",
  "name": "rg-mcp-demo",
  "location": "eastus",
  "created": true
}
```

- A group already found in the same region is returned with `created: false`; no update is sent.
- An existing group in a different region is rejected.
- Subscription names must match exactly, ignoring case. Ambiguous names require a subscription ID.
- The identity needs resource-group read/write permissions on the subscription. Name lookup also
  needs permission to list accessible subscriptions.
- This creates a real Azure resource group. It does not create resources inside it or delete anything.
- ARM exposes a create-or-update API, not an atomic create-only API. The read-before-create
  guard is not an atomic ownership guarantee if another actor creates the same name concurrently.
  `created: true` means a creation request followed an initial not-found response.

Pass `--read-only` to hide the tool and reject direct attempts to invoke it.

## Authenticated HTTP and OBO

HTTP always requires a valid Entra access token for this server. There is no anonymous HTTP
switch. Only `/health` and OAuth resource metadata are anonymous. The HTTP transport is
stateless so a singleton never retains a caller's access token or per-user ARM client.

### Entra preparation

1. Register a single-tenant **server application**. Configure it to accept v2 access tokens.
2. Set its Application ID URI to `api://<server-client-id>` and expose the delegated scope
   `Mcp.Tools.ReadWrite`.
3. Register or configure the **MCP client application** with the correct redirect URI and
   delegated permission to that scope. Grant the consent required by your tenant.
   This sample does not implement dynamic client registration or a login UI.
4. For OBO, give the server application delegated **Azure Service Management / user_impersonation**
   permission and obtain the required consent. Create a server client credential and keep it in
   an environment variable or managed secret store, never in source control.
5. Grant the calling user the required Azure RBAC permissions on the target subscription.

Configure and start the server from PowerShell:

```powershell
$env:Entra__TenantId = "<tenant-id>"
$env:Entra__ClientId = "<server-application-client-id>"
$env:Entra__ClientSecret = "<inject-from-your-secret-store>"
$env:AzureAuth__Strategy = "OnBehalfOf"
$env:Mcp__Resource = "http://localhost:5000/mcp"
dotnet .\src\Azmcp.Server\bin\Debug\net10.0\azmcp-demo.dll --transport http
```

Connect an MCP HTTP client to `http://localhost:5000/mcp`, requesting
`api://<server-client-id>/Mcp.Tools.ReadWrite`. Token audience must be the server client ID;
issuer and tenant must match the configured tenant. OAuth discovery metadata is at
`/.well-known/oauth-protected-resource/mcp`.

OBO rejects application-only tokens and exchanges the authenticated user's token for an ARM
token. It does not fall back to the server's identity on failure. User RBAC remains enforced.

### Hosting identity instead of OBO

Set `AzureAuth__Strategy=HostingEnvironmentIdentity` to deliberately use the server's
environment/managed/CLI identity downstream. A server client secret is not needed in this mode.
Incoming callers still need the delegated scope above or the application role
`Mcp.Tools.ReadWrite.All` (define and assign this role explicitly for application callers).
All authorized callers then share the hosting identity's Azure permissions.

### Deployment boundaries

- This demo targets Azure public or Azure China and one Entra tenant at a time.
- Change `Mcp__Resource` to the externally visible HTTPS URL ending in `/mcp`.
- `--urls` accepts one HTTPS origin or an HTTP loopback origin. HTTP defaults to localhost only.
- Terminate TLS at the server or a trusted reverse proxy. Keep proxy-to-server traffic on a
  protected loopback/network path; do not expose the loopback HTTP listener directly.
- The Entra tenant and client IDs are intentionally blank in the committed configuration.
- Azure SDK retry defaults are used. Cancellation propagates throughout tool execution.
- ARM clients use `IHttpClientFactory` and disable automatic redirects.

## Explicit live testing

Live tests are skipped unless `AZMCP_RUN_LIVE_TESTS=true`. They are not part of offline
validation and must only be run in a disposable subscription after reviewing the writes.

[test-resources.bicep](tests/test-resources.bicep) creates a custom role and subscription-level
assignment for an explicitly supplied test identity. The role grants resource-group read,
write, and delete plus subscription read; deploying it requires role-management permission.
It does not itself create the demo resource group.

After an approved deployment, save its `properties.outputs` object as JSON, then run:

```powershell
.\tests\test-resources-post.ps1 -DeploymentOutputPath .\deployment-output.local.json
$env:AZMCP_RUN_LIVE_TESTS = "true"
$env:AZMCP_LIVE_SETTINGS = (Resolve-Path .\tests\Azmcp.Server.Tests\testsettings.local.json).Path
dotnet test --project .\tests\Azmcp.Server.Tests\Azmcp.Server.Tests.csproj --filter-trait "TestType=Live"
```

The live test leaves the explicitly named resource group in place. Review and remove it and
the test role assignment manually after testing. No automatic cleanup can delete a reused group.

No Azure deployment, OBO token exchange, or live recording is performed by the default checks.
`assets.json` reserves the recording tag prefix, but its tag is empty: no recordings have
been generated or published. The parent repository's recorded-test harness is not copied
into this independent demo. Recorded playback and real allowed/denied OBO RBAC validation
remain prerequisites before treating this sample as a production-ready toolset.

## Previous validation evidence

The initial generated project was checked locally with the following results; these do not
constitute live validation of Azure China support:

| Check | Result |
| --- | --- |
| `dotnet build .\Azmcp.slnx --no-restore` | Passed, zero warnings and errors |
| `dotnet test --project .\tests\Azmcp.Server.Tests\Azmcp.Server.Tests.csproj --no-build --no-restore --filter-not-trait "TestType=Live"` | 47 passed |
| `dotnet format .\Azmcp.slnx --verify-no-changes --no-restore` | Passed |
| Native AOT publish for `win-x64` | Passed |
| stdio initialize and tool discovery using the native executable | Passed |
| Native HTTP health, OAuth metadata, and anonymous-request rejection | Passed: 200, 200, and 401 |
| Copy outside the repository, restore, build, and stdio discovery | Passed |
| `az bicep build` on the test infrastructure | Passed; no deployment |
| PowerShell parser check on the post-deployment script | Passed |
| Parent-repository spelling script | Blocked: Node.js executable is missing |
| Real Azure creation, Entra OBO exchange, and live recordings | Not run; require explicit cloud setup and permission |

The parent repository's `Build-Local.ps1 -VerifyNpx` is not a standalone-project validator:
it builds registered repository servers, packages npm artifacts, and clears shared `.work`
build directories. It was not run for this isolated demo.
