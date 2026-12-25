# Azure public inventory Runbook

[`Scan-AzurePublicInventory.ps1`](../infra/runbooks/Scan-AzurePublicInventory.ps1) performs read-only
Azure discovery and publishes the result to PostgreSQL from one Azure Automation PowerShell job.
It currently targets Azure China and uses an Automation system-assigned managed identity.

## Initialize deployment variables

Run this block once in the PowerShell session. Replace each `<...>` value once:

```powershell
$SubscriptionId = '<subscription-id>'
$ResourceGroupName = '<resource-group-name>'
$Location = '<azure-region>'
$TenantId = '<tenant-id>'
$ControlPlaneDeploymentName = 'azmcp-control-plane'

az cloud set --name AzureChinaCloud
az login --tenant $TenantId
az account set --subscription $SubscriptionId

$ControlOutputs = az deployment sub show `
  --subscription $SubscriptionId `
  --name $ControlPlaneDeploymentName `
  --query 'properties.outputs' `
  --output json | ConvertFrom-Json

$AutomationAccountResourceId = $ControlOutputs.automationAccountResourceId.value
```

## Collection and publication

The Runbook:

1. Validates each requested non-root management group.
2. Enumerates descendant subscriptions through ARM, deduplicates overlapping groups, and compares
  the subscription ID set with `ResourceContainers` returned by Resource Graph on the same MG scope.
  It refuses an empty, mismatched or over-10,000 scope. A verified subscription may have no matching public assets.
3. Queries Azure Resource Graph at management-group scope for public IP allocations,
   public-IP owners, service endpoints, and public DNS zones in descendant subscriptions.
4. Reads DNS zone record sets through ARM.
5. Resolves endpoint hosts through DNS over HTTPS, with a system-DNS fallback.
6. Resolves public-IP NIC owners to attached VMs and retains every IP/host/resource/evidence path
   instead of assuming one IP has one owner.
7. Publishes a generation to PostgreSQL only after all queries and DNS requests complete.

All rows for one scan are written in one PostgreSQL transaction. Coverage and collection failures
occur before the transaction. A verification error after commit does not roll back an already
committed generation; look up that generation before retrying. `subscriptionCoverage` in the
summary records the compared counts; independent acceptance should compare the approved MG hierarchy
against the scan scope. Results remain limited by the scanner's effective Reader access, ARG's
indexing, and the supported asset types, not an inventory of all resource types.

The Runbook never calls an Azure write endpoint and is not an isolation or rollback implementation.

## Parameters

| Parameter | Purpose |
| --- | --- |
| `ManagementGroupIds` | Comma-, space-, or semicolon-separated management group IDs to scan. |
| `PostgresHost` | PostgreSQL Flexible Server FQDN. |
| `PostgresDatabase` | Inventory database; defaults to `inventory`. |
| `IdentityName` | PostgreSQL principal for the Automation identity. |
| `PostgresTokenResource` | OAuth resource for PostgreSQL tokens. The Azure China default is `https://ossrdbms-aad.database.chinacloudapi.cn`. |
| `ArmEndpoint` | ARM endpoint; defaults to Azure China. |
| `DnsOverHttpsUrl` | DoH endpoint; defaults to AliDNS. |
| `DnsParallelism` | Maximum concurrent hostname resolutions; defaults to `12` and accepts `1` to `32`. |
| `MaxHostNames` | Fails safely above the configured host-name limit; defaults to `50000`. |
| `SkipDatabasePublish` | Read-only collection mode for validation; not intended for scheduled operation. |
| `SelfTest` | Runs dependency-free unit checks and exits without Azure access. |

`PostgresTokenResource` is the token audience, not the database host. Azure issues a managed
identity token for that resource and Npgsql supplies the token to PostgreSQL as the password.

## Permissions

Assign the Automation identity the built-in `Reader` role at each explicitly approved non-root
management group. The role is inherited by descendant subscriptions. Use the separately reviewed
[`infra/authorization/assignments/mg.bicep`](../infra/authorization/assignments/mg.bicep)
deployment with Reader role definition ID
`/providers/Microsoft.Authorization/roleDefinitions/acdd72a7-3385-48ef-bd42-f606fba81ae7`.
The scanner has no Azure write, isolation, role-assignment, or network-configuration permission.

The PostgreSQL principal must have:

- `CONNECT` on the inventory database.
- `USAGE` on the `inventory` schema.
- `SELECT` and `INSERT` on generation and mapping rows.
- `INSERT` on log rows.

The database administrator remains a separate Entra identity.

For a fresh database, follow the [PostgreSQL initialization guide](postgres-control-principal.md).
The baseline creates the three inventory tables and grants the scanner identity access.

## Driver

The Runbook downloads Npgsql 10 from NuGet at runtime, verifies its SHA-512 package hash, and
loads the .NET 10 assembly. NuGet.org egress must therefore be available to the Automation
sandbox. If that dependency is replaced by an Automation package, use a valid PowerShell module
package; do not upload the NuGet `.nupkg` directly as a PowerShell module.

## Deploy

For the production migration sequence, management-group Reader assignment, validation, cleanup,
and rollback steps, follow the Chinese
[management-group inventory scan SOP](management-group-inventory-scan-sop.md).

The Runbook infrastructure is part of the unified
[`infra/control-plane/main.bicep`](../infra/control-plane/main.bicep) deployment. Review its
subscription-scoped what-if for the Runbook shell and optional schedule. Review and deploy the
management-group Reader assignment separately. Scheduling is disabled by default.

```powershell
az deployment sub what-if `
  --subscription $SubscriptionId `
  --location $Location `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam
```

Then publish and verify the source:

```powershell
pwsh -NoProfile -File .\scripts\Deploy-InventoryRunbook.ps1 `
  -AutomationAccountResourceId $AutomationAccountResourceId
```

Run a manual job with the parameters above before enabling a schedule. The deployment script
also verifies that the uploaded draft exactly matches the local source before publishing it.

Set `enableScannerSchedule=true` in the control-plane parameter file only after reviewing
successful manual scans, stale-generation handling, and the recurring job cost and frequency.

## Validation

Run:

```powershell
pwsh -NoProfile -File .\tests\inventory-runbook.Tests.ps1
```

Display the built-in parameter and usage help with:

```powershell
Get-Help .\infra\runbooks\Scan-AzurePublicInventory.ps1 -Full
```

Previous live Azure China tests validated these platform components; they do not establish that a
newly published management-group scan covers a particular hierarchy. Verify the approved scope,
runtime source and coverage summary in the target environment before enabling publication or scheduling:

- Resource Graph and ARM access with the managed identity.
- PowerShell 7.6 preview execution.
- Npgsql loading and verified-TLS PostgreSQL authentication.
- A complete generation with multiple candidates for shared addresses.
- Transaction rollback when a scan fails before publication.
- The expected management-group-scoped `Reader` role inherited by descendant subscriptions and
  no Azure write permission.
