# Development guide

Run all commands from the repository root. The server is an HTTP-only ASP.NET Core MCP host
for resource-specific isolation tools and is intended to run on Windows Azure App Service.

## Project layout

```text
src/Azmcp.Core         Models, isolation use cases, contracts, and shared configuration
src/Azmcp.Azure        ARM executors, Entra credentials, and Graph adapter
src/Azmcp.Persistence  PostgreSQL repositories and database logging adapter
src/Azmcp.Server       MCP/HTTP host, composition root, and hosted workers
  Commands             MCP routing and isolation commands
  Hosting              ASP.NET Core HTTP host and MCP registration
  web.config           App Service startup through the shared .NET runtime
infra/postgres       PostgreSQL initialization, optional cleanup, and VM baseline migration
infra/runbooks       Azure public-inventory scanner
tests                HTTP protocol, safety, logging, and inventory-runbook tests
```

Project references are intentionally one-way: Azure and Persistence depend on Core; Server
composes all three. Do not add references from Core or infrastructure projects back to Server.

## Build and offline tests

```powershell
dotnet build .\Azmcp.slnx
dotnet test --project .\tests\Azmcp.Server.Tests\Azmcp.Server.Tests.csproj --no-build --filter-not-trait "TestType=Live"
pwsh -NoProfile -File .\tests\inventory-runbook.Tests.ps1
dotnet format .\Azmcp.slnx --verify-no-changes --no-restore
```

The MCP tests cover authenticated HTTP discovery and invocation, 401/403 responses, OAuth
protected-resource metadata, strict resource-isolation input validation, stale and ambiguous evidence,
protected control resources, confirmation binding, ARM drift/readback, unknown write outcomes,
Serilog source classification, and redaction. No offline test performs an Azure or PostgreSQL
write.

## Publish for App Service

Use the framework-dependent deployment:

```powershell
dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj `
  -c Release `
  --no-self-contained `
  -p:UseAppHost=false `
  -o .\.work\publish
```

The Windows App Service must use the .NET 10 runtime. The publish output includes:

- `azmcp-quar.dll` and its dependency files.
- `azmcp-quar.runtimeconfig.json` and `.deps.json`.
- `appsettings.json`.
- `web.config`, which starts `dotnet .\azmcp-quar.dll` with out-of-process hosting.

Self-contained publishing is unnecessary for App Service because the platform supplies the
runtime. Framework-dependent deployment keeps the package smaller and allows App Service
runtime patching. Use self-contained only for a host that does not provide .NET 10.

The Windows App Service package uses `hostingModel="outofprocess"`. The App Service deployment
for this control plane uses the .NET 10 shared runtime but IIS starts the Kestrel child process
through ANCM instead of loading CoreCLR directly into the IIS worker. This avoids the
in-process initialization timeout seen during Azure China validation.

Run the package locally through the installed .NET 10 runtime:

```powershell
$env:Entra__TenantId = '<tenant-id>'
$env:Entra__ClientId = '<server-application-client-id>'
$env:AzureAuth__Strategy = 'HostingEnvironmentIdentity'
$env:Mcp__Resource = 'http://localhost:5000/mcp'
dotnet .\.work\publish\azmcp-quar.dll
```

The [Windows App Service build workflow](../.github/workflows/build-windows.yml) publishes and
uploads the framework-dependent `azmcp-appservice` artifact.

## Isolation tool

`isolate_web_or_function_app` and `isolate_virtual_machine` support:

- `preview`: read the latest complete inventory generation, resolve candidates, read the ARM
  baseline, and persist a short-lived audit plan;
- `confirm`: bind caller, operation, plan digest, and either MRTR or explicit confirmation;
  atomically move the operation to `Queued` without waiting for Azure;
- `status`: return the PostgreSQL operation state and worker timestamps without performing a write;
- `cancel`: atomically transition caller-owned `PendingApproval` or `Queued` operations to
  `Cancelled`; running, expired, and terminal operations are rejected;
- `query`: return caller-owned operation summaries by exact IP address, hostname, or resource ID,
  with optional status and limit filters.

The App Service BackgroundService first expires `PendingApproval` previews whose deadline passed,
then claims queued operations from PostgreSQL, reads and patches
through the shared ARM executor, verifies readback, and records `Isolated`, `Failed`, or
`ManualRequired`.

The request path and worker intentionally share `IAppServiceIsolationExecutor`,
`IVirtualMachineIsolationExecutor`, `IIsolationRepository`, `PostgresConnectionFactory`, operation models, and settings. The worker
does not contain a second ARM/PostgreSQL implementation. A separate worker project can be
created later without duplicating these interfaces, but the current single App Service process
keeps the dependency and deployment model simple.

Protected control-plane resource IDs are environment configuration, not target allow-list code.
They must include the scanner Automation Account, PostgreSQL server, and control App Service.
Generate a local test settings file without credentials:

```powershell
pwsh -File .\tests\Prepare-IsolateTestEnvironment.ps1 `
  -TargetAppServiceResourceId '<test-site-resource-id>' `
  -ControlAppServiceResourceId '<control-site-resource-id>' `
  -AutomationAccountResourceId '<automation-account-resource-id>' `
  -PostgresServerResourceId '<postgres-server-resource-id>'
```

See the [isolation guide](isolation-mcp.md) for PostgreSQL migrations, Entra scopes, RBAC,
MCP payloads, manual rollback commands, and audit tables. VM-specific NSG behavior is documented
in the [VM isolation guide](vm-isolation.md).

## Authentication and transport

The server has only the HTTP transport:

- MCP: `/mcp`
- health: `/health`
- protected-resource metadata: `/.well-known/oauth-protected-resource/mcp`

Callers require the base MCP scope or role plus the dedicated isolation scope or role. Downstream
Azure and PostgreSQL operations use the App Service managed identity. OBO is not used by
these tools.

## Validation evidence

| Check | Result |
| --- | --- |
| `dotnet build .\Azmcp.slnx --no-restore` | Must pass with zero warnings and errors |
| Offline .NET test suite | Includes queue, lease, retry, MRTR elicitation, and explicit fallback tests |
| Inventory Runbook tests | Runbook parser, self-tests, and Bicep compile |
| `dotnet format .\Azmcp.slnx --verify-no-changes --no-restore` | Must pass |
| Framework-dependent Windows App Service publish | Must pass and include `.dll`, `.runtimeconfig.json`, `appsettings.json`, and `web.config` |
| Live Azure deployment or isolation write | Verified in the approved Azure China 21V lab; see the linked acceptance records |

The live evidence is environment-specific and does not replace the offline gates above. See the
[control-plane and inventory record](acceptance/2026-12-24-21v-control-plane-and-inventory.md) and
[MCP end-to-end record](acceptance/2026-12-24-21v-mcp-end-to-end.md) for the actual scope and exclusions.
