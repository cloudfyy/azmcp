# Changelog

## Unreleased

### Features Added

- Added an authenticated HTTP-only Azure MCP control server for App Service.
- Added Entra delegated-user OBO and explicit hosting-identity authentication strategies.
- Added a disabled-by-default, HTTP-only `isolate` MCP tool for inventory-confirmed App Service targets,
  with PostgreSQL audit state, ARM baseline binding, readback verification, and manual restore commands.
- Replaced the console-only logging provider with Serilog and added batched PostgreSQL audit
  logging with source-kind classification.
- Added framework-dependent Windows App Service packaging.
- Added offline HTTP protocol, isolation safety, ARM transport, and logging tests.

### Removed

- Removed the `resourcegroup_create` tool and its dedicated Azure Resource Manager dependency.
- Removed stdio transport, local stdio installation, and their resource-group live-test infrastructure.
