# Development guide

Run the commands below from the repository root. For a quick start, see the
[README](../README.md); for server and client settings, see the
[configuration guide](configuration.md).

## Project layout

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

## Build and offline tests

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

## Publish a Windows executable

To publish a self-contained executable that does not require a separate .NET runtime:

```powershell
dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\.work\publish
```

Distribute the publish directory, including `appsettings.json`. Configure an MCP client to
run `azmcp-quar.exe` with `--transport stdio`; do not prefix the executable with `dotnet`.
Publish separately for other operating systems and architectures.

The [Windows build workflow](../.github/workflows/build-windows.yml) can also be run manually
from GitHub Actions. It publishes and tests the executable, then uploads an
`azmcp-windows-x64` artifact containing the published files and `mcp.json`. The generated
configuration expects the artifact contents in the workspace's `.work\publish` directory;
see the [installation instructions](../README.md#download-a-build).

Production code enables AOT analysis and disables reflection-based JSON serialization.
Native AOT publishing additionally requires the platform's .NET Native AOT compiler prerequisites:

```powershell
dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj -c Release -r win-x64 -p:PublishAot=true -o .\.work\native
```

To run the stdio protocol check against either published executable:

```powershell
$env:AZMCP_TEST_SERVER_PATH = (Resolve-Path .\.work\native\azmcp-quar.exe).Path
dotnet test --project .\tests\Azmcp.Server.Tests\Azmcp.Server.Tests.csproj --no-build --filter-class "*StdioProtocolTests"
Remove-Item Env:\AZMCP_TEST_SERVER_PATH
```

For the self-contained publish, substitute `.\.work\publish\azmcp-quar.exe` in the first command.

## Credentials and Azure China

See [hosting identity](configuration.md#hosting-identity) and
[Azure China](configuration.md#azure-china) in the configuration guide.

## Resource group tool

`resourcegroup_create` requires `subscription`, `resourceGroup`, and `location`. It returns
MCP text content and typed `structuredContent`, for example:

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

See [HTTP configuration](configuration.md#http-configuration) for application registration,
authentication, listener configuration, and deployment boundaries.

## Explicit live testing

Live tests are skipped unless `AZMCP_RUN_LIVE_TESTS=true`. They are not part of offline
validation and must only be run in a disposable subscription after reviewing the writes.

[test-resources.bicep](../tests/test-resources.bicep) creates a custom role and subscription-level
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
| `dotnet test --project .\tests\Azmcp.Server.Tests\Azmcp.Server.Tests.csproj --no-build --no-restore --filter-not-trait "TestType=Live"` | 109 passed, including isolate safety, MCP routing, and Serilog audit/redaction tests |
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
