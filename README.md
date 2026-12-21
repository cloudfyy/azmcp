# Standalone Azure MCP server

A small, independently buildable Azure MCP server based on the hosting and dependency-injection
design of [Template.Mcp.Server](https://github.com/microsoft/mcp/tree/main/servers/Template.Mcp.Server).
It uses public NuGet packages and exposes a `resourcegroup_create` tool for Azure public cloud
and Azure China.

The repository also contains a separate Azure China inventory Automation Runbook. See the
[inventory Runbook guide](docs/inventory-runbook.md) for deployment, permissions, and validation.
The existing HTTP MCP host can optionally expose a guarded, two-stage App Service `isolate` tool.
See the [isolation integration guide](docs/isolation-mcp.md); it remains disabled until explicitly
configured.

## Requirements

- .NET 10 SDK and access to NuGet.org for building.
- Azure CLI login, environment credentials, or managed identity for Azure operations.
- Resource-group read/write permissions on the target subscription.

## Build

Publish a self-contained Windows x64 executable from the repository root:

```powershell
dotnet publish .\src\Azmcp.Server\Azmcp.Server.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\.work\publish
```

The executable does not require .NET to be installed on the target machine. For tests and other
publishing options, see the [development guide](docs/development.md).

## Install and configure

### Download a build

Alternatively, run **Build Windows executable** in GitHub Actions and download the
`azmcp-windows-x64` artifact from the completed run. Extract its contents into
`<workspace>\.work\publish`, then copy its `mcp.json` to `<workspace>\.vscode\mcp.json`.
If that file already exists, merge the `azmcp-resource-quarantine` server entry instead of overwriting it.
Keep `appsettings.json` beside the executable.

### Install for another MCP client

The Windows artifact includes `package.ps1`. Extract it and run:

```powershell
.\package.ps1 -Destination "$env:LOCALAPPDATA\azmcp-resource-quarantine"
```

The destination must not already exist. The script copies the published files there and
generates `mcp.example.json` with the installed executable's absolute path. It does not modify
any MCP client configuration. Adapt the example to your agent's configuration format and
configure the Azure cloud and credentials as needed. For a local build, run
`.\scripts\package.ps1 -Destination <new-directory>` from the repository root; it uses
`.\.work\publish` by default. Use `-Source <publish-directory>` to choose another build.
Stop any running server before installing a newer version to a different directory.

### Local stdio

Sign in to the intended Azure tenant and start the server:

```powershell
az login --tenant <tenant-id>
.\.work\publish\azmcp-quar.exe --transport stdio
```

To use it with VS Code, open the workspace after publishing or installing the artifact. The included
[.vscode/mcp.json](.vscode/mcp.json) launches the executable directly. Logs go to stderr.
The server tries environment credentials, managed identity, then Azure CLI.

### Azure China

The default cloud is Azure public. To use Azure China, configure the server and sign in to
the China cloud:

```powershell
$env:AzureAuth__Cloud = "AzureChina"
az cloud set --name AzureChinaCloud
az login --tenant <china-tenant-id>
.\.work\publish\azmcp-quar.exe --transport stdio
```

The server process must receive `AzureAuth__Cloud=AzureChina`; when using VS Code, set it in
the MCP server's `env` configuration or the VS Code process environment. `az cloud set` changes
the active cloud for the current CLI profile, so coordinate the change if it is shared. Use a
China subscription and region, such as `chinaeast2`.

### Authenticated HTTP

HTTP requires Microsoft Entra server and client application registrations and a valid access
token; it does not allow anonymous MCP access. Follow the
[HTTP and OBO setup](docs/configuration.md#http-configuration) to configure and start it. For
all server and MCP client options, see the [configuration guide](docs/configuration.md).

## Use the tool

`resourcegroup_create` requires a subscription ID or exact display name, resource group name,
and location:

```json
{
  "subscription": "<subscription ID or exact display name>",
  "resourceGroup": "rg-mcp-demo",
  "location": "eastus"
}
```

This creates a real Azure resource group. For permissions, existing-group behavior, read-only
mode, deployment boundaries, and live testing, see the [development guide](docs/development.md).
To test discovery and optional invocation in VS Code, see the
[GitHub Copilot testing guide](docs/copilot-testing.md).
