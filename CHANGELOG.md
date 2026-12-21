# Changelog

## Unreleased

### Features Added

- Added an independent Azure MCP server with stdio and authenticated HTTP transports.
- Added Entra delegated-user OBO and explicit hosting-identity authentication strategies.
- Added `resourcegroup_create`, including validation, structured output, and read-only mode.
- Added a disabled-by-default, HTTP-only `isolate` MCP tool for inventory-confirmed App Service targets,
  with PostgreSQL audit state, ARM baseline binding, readback verification, and manual restore commands.
- Replaced the console-only logging provider with Serilog and added batched PostgreSQL audit
  logging with source-kind classification.
- Added offline protocol and Azure transport tests, plus opt-in live-test infrastructure.
