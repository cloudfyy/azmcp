# Changelog

## Unreleased

### Features Added

- Added the `000-inventory-schema.sql` baseline migration for inventory generations, mappings, and
  scan logs required by a fresh PostgreSQL deployment.
- Added an authenticated HTTP-only Azure MCP control server for App Service.
- Added Entra delegated-user OBO and explicit hosting-identity authentication strategies.
- Added a disabled-by-default, HTTP-only `isolate` MCP tool for inventory-confirmed App Service targets,
  with PostgreSQL audit state, ARM baseline binding, readback verification, and manual restore commands.
- Replaced the console-only logging provider with Serilog and added batched PostgreSQL audit
  logging with source-kind classification.
- Added framework-dependent Windows App Service packaging.
- Added offline HTTP protocol, isolation safety, ARM transport, and logging tests.
- Added PostgreSQL-backed asynchronous isolation operations with App Service leases, bounded
  retries, status queries, MRTR Elicitation approval, and explicit confirmation fallback.
- Added caller-scoped isolation task search by IP address, hostname, or resource ID, plus safe
  cancellation for `PendingApproval` and `Queued` operations.
- Added a background `Expired` transition for unconfirmed previews so expired tasks cannot be
  confirmed or cancelled and remain visible as terminal audit records.
- Added optional Microsoft Graph terminal-operation email notifications using a PostgreSQL
  outbox, Azure China Graph endpoint selection, and configurable sender/recipient addresses.
- Added comment-based `Get-Help` content and operator comments to the Azure inventory Runbook,
  plus expanded Runbook documentation.
- Added standalone Bicep targets for public Web Apps and Function Apps used by the guarded
  isolation flow.

### Removed

- Removed the `resourcegroup_create` tool and its dedicated Azure Resource Manager dependency.
- Removed stdio transport, local stdio installation, and their resource-group live-test infrastructure.
