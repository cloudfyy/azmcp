# Standalone Azure MCP demo

A small, independently buildable Azure MCP server based on the hosting and dependency-injection
design of [Template.Mcp.Server](https://github.com/microsoft/mcp/tree/main/servers/Template.Mcp.Server).
It uses public NuGet packages and exposes a `resourcegroup_create` tool for Azure public cloud
and Azure China.

## Requirements

- .NET 10 SDK and access to NuGet.org for building.
- Azure CLI login, environment credentials, or managed identity for Azure operations.
- Resource-group read/write permissions on the target subscription.

## Build

Run from the repository root:

```powershell
dotnet build .\Azmcp.slnx
```

For self-contained executable publishing and tests, see the [development guide](docs/development.md).

## Install and configure

### Local stdio

Sign in to the intended Azure tenant and start the server:

```powershell
az login --tenant <tenant-id>
dotnet .\src\Azmcp.Server\bin\Debug\net10.0\azmcp-demo.dll --transport stdio
```

To use it with VS Code, open this directory as the workspace and build first. The included
[.vscode/mcp.json](.vscode/mcp.json) launches the built assembly directly. Logs go to stderr.
The server tries environment credentials, managed identity, then Azure CLI.

### Azure China

The default cloud is Azure public. To use Azure China, configure the server and sign in to
the China cloud:

```powershell
$env:AzureAuth__Cloud = "AzureChina"
az cloud set --name AzureChinaCloud
az login --tenant <china-tenant-id>
dotnet .\src\Azmcp.Server\bin\Debug\net10.0\azmcp-demo.dll --transport stdio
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
