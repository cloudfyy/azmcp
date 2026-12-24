# Azure resource isolation MCP server

An HTTP-only Azure MCP control service hosted by Windows Azure App Service. The server exposes two
guarded MCP tools, `isolate_web_or_function_app` and `isolate_virtual_machine`, for matching targets identified
by inventory or resource ID. VM isolation attaches deny-all inbound and outbound NSGs to every NIC;
see the [VM NSG and rollback guide](docs/vm-isolation.md).

The repository also contains the Azure China inventory Automation Runbook that supplies those
candidate mappings. See the [inventory Runbook guide](docs/inventory-runbook.md) and the
[isolation integration guide](docs/isolation-mcp.md).
To create approved Web App and Function App lab targets, follow the
[isolation target deployment guide](docs/isolation-target-deployment.md).

For a business and engineering overview of the repository, start with the
[project map](docs/project-map/README.md).

For the verified end-to-end execution order—from identities and infrastructure through PostgreSQL,
Runbook publication, App Service deployment, MCP authentication, and multi-turn AI acceptance—see
the [Chinese deployment and acceptance guide](docs/azmcp-end-to-end-deployment-and-acceptance.zh-CN.md).

For reproducible local GitHub Copilot CLI turns and the caller/managed-identity authentication
model, see the [local multi-turn test guide](docs/copilot-cli-local-multiturn-test.zh-CN.md) and
the [authentication chain and local console guide](docs/mcp-authentication-chain-and-local-console.zh-CN.md).
The companion graphical VS Code client is in
[`tools/vscode-azmcp-local-console`](tools/vscode-azmcp-local-console/README.md).

For the detailed 2026-12-24 Azure China 21V lab evidence, see the
[control-plane and inventory acceptance record](docs/acceptance/2026-12-24-21v-control-plane-and-inventory.md)
and the [MCP end-to-end acceptance record](docs/acceptance/2026-12-24-21v-mcp-end-to-end.md).

For MCP users, start with the Chinese [user getting-started guide](docs/mcp-user-getting-started.md),
then follow the fictional [chat SOP](docs/mcp-chat-sop.md) to exercise tool discovery, preview,
approval, status, cancellation, query, App Service isolation, and VM isolation safely.

## Requirements

- .NET 10 SDK and access to NuGet.org for local builds.
- A Windows Azure App Service configured with the .NET 10 runtime for deployment.
- A server Entra application, an App Service managed identity, PostgreSQL, and explicit RBAC.

## Build

Publish a framework-dependent Windows App Service package:

```powershell
dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj `
  -c Release `
  --no-self-contained `
  -p:UseAppHost=false `
  -o .\.work\publish
```

App Service supplies the shared .NET 10 runtime, so the package does not include the runtime.
This reduces artifact size and keeps runtime patching under the App Service platform. The
published `web.config` starts `dotnet .\azmcp-quar.dll`.

### Azure China

Azure China is the committed default. It can be set explicitly in the server process:

```powershell
$env:AzureAuth__Cloud = "AzureChina"
```

For a local run, Azure CLI can provide the hosting identity after `az login`:

```powershell
az cloud set --name AzureChinaCloud
az login --tenant <china-tenant-id>
dotnet .\.work\publish\azmcp-quar.dll
```

## Deploy and connect

Deploy the publish directory to the Windows App Service using a normal App Service ZIP or package
deployment. Configure:

- App Service managed identity.
- HTTPS-only and a `/health` health check.
- Entra server application and `Mcp.Tools.Basic` plus `Mcp.Tools.Isolate` authorization.
- `Isolation__Enabled` and protected control-plane resource IDs.
- PostgreSQL host, principal, audit tables, and minimum grants.

See the [configuration guide](docs/configuration.md) and
[isolation guide](docs/isolation-mcp.md). Application deployment intentionally does not grant
Azure isolation permissions. Define the organization role and create its assignment separately
through the [organization RBAC guide](docs/organization-rbac.md).

For the direct App Service deployment, reconciliation or creation of the Automation and PostgreSQL
resources, and required post-deployment database steps, see the
[control-plane deployment guide](docs/control-plane-deployment.md).
The guide includes the build, package, ZIP deployment, App Service restart, worker startup
verification, preview-only MCP smoke test, and Runbook publication sequence.
The same control-plane Bicep deployment includes the Automation inventory Scanner Runbook shell,
Reader assignments, optional schedule, and the existing PostgreSQL Flexible Server configuration.
It does not create the App Service isolation role or assign Azure write permission to target
resources.
Before deploying, create or reconcile the MCP server Entra registration with
[`Configure-McpEntraServerApp.ps1`](scripts/Configure-McpEntraServerApp.ps1); it outputs the Client
ID required by the Bicep parameter file.
After deploying the control App Service, configure its managed-identity database role and grants
using the [PostgreSQL control principal guide](docs/postgres-control-principal.md).
For fresh initialization, destructive cleanup, verification, and rebuild procedures in Chinese,
see the [PostgreSQL initialization and cleanup guide](docs/postgres-initialization-cleanup.zh-CN.md).

An MCP HTTP client connects to:

```text
https://<control-app>.azurewebsites.cn/mcp
```

The client configures this URL and completes OAuth. It does not download or start a local EXE.

For a local authenticated listener, the server also accepts `--urls`:

```powershell
dotnet .\.work\publish\azmcp-quar.dll --urls https://localhost:5001
```

Both MCP tools are hidden unless isolation is enabled and the caller has the dedicated isolation
permission. Preview, approval/queue, status, and MRTR elicitation are
described in [the operation contract](docs/isolation-mcp.md#mcp-calls).
