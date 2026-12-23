# Changelog

## Unreleased

### Features Added

- Added PostgreSQL initialization and optional cleanup scripts for the inventory and isolation
  schemas and their managed-identity roles, replacing migrations `000` through `006`.
- Added an authenticated HTTP-only Azure MCP control server for App Service.
- Added Entra delegated-user OBO and explicit hosting-identity authentication strategies.
- Split resource isolation into disabled-by-default `isolate_web_or_function_app` and
  `isolate_virtual_machine` MCP tools. Both share the PostgreSQL-backed approval and worker flow,
  while restricting preview and operation management to their respective resource types.
- Kept the former `isolate` tool name callable as an unlisted Web App/Function App compatibility alias.
- Replaced the console-only logging provider with Serilog and added batched PostgreSQL audit
  logging with source-kind classification.
- Added framework-dependent Windows App Service packaging.
- Added offline HTTP protocol, isolation safety, ARM transport, and logging tests.
- Added PostgreSQL-backed asynchronous isolation operations with resource-scoped leases, bounded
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

### Fixed

- Updated the transitive `Microsoft.Bcl.Cryptography` dependency to 10.0.16 so the Windows App
  Service build can pass NuGet security auditing.

### Removed

- Removed the `resourcegroup_create` tool and its dedicated Azure Resource Manager dependency.
- Removed stdio transport, local stdio installation, and their resource-group live-test infrastructure.
