# Virtual Machine isolation with NIC NSGs

The VM path isolates every network interface by creating a dedicated NSG per NIC and associating
it with the NIC. The preview-only `networkDirection` value accepts `inbound`, `outbound`, or
`both` and defaults to `inbound`. Each NSG has the corresponding priority-100 deny-all rule, or
both rules only when full isolation is explicitly requested. The worker creates these resources
only after explicit preview approval, uses the NIC ETag for a conditional full NIC PUT, preserves
the writable NIC state returned by ARM, waits for each NSG to reach `Succeeded`, and verifies all
associations and requested rules through ARM.

The worker never runs rollback. Preview returns one manual rollback command set per NIC, and the
original NSG association (including the no-NSG case) is saved in `isolation.operations.baseline_state`.
Run the rollback only under separate approval.

## Database support and migration

`inventory.mappings.resource_id` is already `text`, so it can store `Microsoft.Compute/virtualMachines`
resource IDs without an inventory-schema change. The scanner follows a public IP's NIC owner back to
its VM, allowing a fresh IP lookup to include the VM candidate.

The operation table did not have a typed target or a place to persist each NIC's original NSG
association. Apply [`007-vm-isolation-baseline.sql`](../infra/postgres/007-vm-isolation-baseline.sql)
as the database administrator before deploying the VM-capable application:

```powershell
psql '<approved-postgresql-connection-string>' `
  --set ON_ERROR_STOP=on `
  --file .\infra\postgres\007-vm-isolation-baseline.sql
```

The migration adds:

- `target_resource_type`, defaulting existing operations to `AppService`;
- `baseline_state` JSONB containing the VM's NIC IDs, locations, original NSG IDs, ETags, and
  operation-specific isolation NSG IDs.

Fresh environments must first follow the [PostgreSQL initialization guide](postgres-control-principal.md),
then apply `007`. The migration is safe to re-run. No inventory migration is needed.

## NSG Bicep template

[`virtual-machine-deny-all-nsg.bicep`](../infra/isolation/virtual-machine-deny-all-nsg.bicep)
is a manual full-isolation example that creates both inbound and outbound deny rules. The worker
builds the direction-specific NSG directly from the approved MCP plan. Use a unique NSG name per
NIC and the NIC's Azure region when reviewing this standalone template:

```powershell
$SubscriptionId = '<subscription-id>'
$ResourceGroupName = '<nic-resource-group>'
$Location = '<nic-region>'
$NsgName = 'azmcp-vmiso-manual-example'
$OperationId = '<approved-operation-id>'
$DeploymentName = 'vm-isolation-nsg-example'

az deployment group what-if `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $DeploymentName `
  --template-file .\infra\isolation\virtual-machine-deny-all-nsg.bicep `
  --parameters location=$Location networkSecurityGroupName=$NsgName operationId=$OperationId
```

Review the what-if output before deploying. The template creates the NSG only; it does not attach it
to a NIC. The approved `isolate_virtual_machine` flow performs that association after confirmation.

The isolation identity's custom role needs `Microsoft.Compute/virtualMachines/read`,
`Microsoft.Network/networkInterfaces/read/write`,
`Microsoft.Network/networkSecurityGroups/read/write`,
`Microsoft.Network/networkSecurityGroups/join/action`, and
`Microsoft.Network/virtualNetworks/subnets/join/action`. The subnet join action is required because
the conditional full NIC PUT revalidates the NIC's existing subnet reference. Updating the role
definition does not change or remove its assignment. The manual rollback operator separately
needs permission to delete the isolation NSGs; the worker role deliberately excludes NSG delete.

## Direction-specific preview

Set `networkDirection` only on a VM `preview` request. The selected value is persisted in the
baseline and bound into the plan digest; `confirm` reuses that approved plan and does not accept a
new direction.

```json
{
  "name": "isolate_virtual_machine",
  "arguments": {
    "action": "preview",
    "target": "/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Compute/virtualMachines/<vm>",
    "ticket": "<approved-ticket>",
    "networkDirection": "outbound"
  }
}
```

Expected NSG rules per NIC:

| `networkDirection` | Rules |
| --- | --- |
| `inbound` or omitted | `DenyAllInbound`, direction `Inbound`, priority 100 |
| `outbound` | `DenyAllOutbound`, direction `Outbound`, priority 100 |
| `both` | Both rules above |

Use `both` only when the user explicitly requests all traffic or full isolation. Preview, confirm,
status, and query remain separate calls; do not retry a failed write automatically.

## Manual rollback

Use the exact NIC IDs, original NSG IDs, and isolation NSG IDs returned in the operation's
`manualRollbackSteps`. Restore the original association before deleting the dedicated NSG. If the
original NSG ID was `null`, detach the isolation NSG instead:

```powershell
$NicId = '<nic-resource-id>'
$OriginalNsgId = '<original-nsg-resource-id-or-empty>'
$IsolationNsgId = '<isolation-nsg-resource-id>'

if ([string]::IsNullOrWhiteSpace($OriginalNsgId)) {
  az network nic update --ids $NicId --remove networkSecurityGroup
}
else {
  az network nic update --ids $NicId --network-security-group $OriginalNsgId
}

az network nic show `
  --ids $NicId `
  --query 'networkSecurityGroup.id' `
  --output tsv

az network nsg delete --ids $IsolationNsgId
```

Repeat for every NIC. Confirm the association matches the original value before deleting each
isolation NSG. If an association update fails or ARM state is ambiguous, stop and reconcile manually;
do not rerun `confirm`. The service records the result but never executes these rollback commands.

## Azure China acceptance record: 2026-12-24

The approved lab VM `vm-azmcp-c521a8f3` was validated through the full layering sequence: direct
ARM behavior, raw MCP JSON-RPC, and a persistent Copilot session explicitly selecting
`gpt-6.2-sol`. Both AI-driven confirmations used one attempt and reached `Isolated`:

| Ticket | Direction | Operation ID | Verified rule |
| --- | --- | --- | --- |
| `AI-FINAL-VM-INBOUND-20261224-02` | `inbound` | `7dc38368-3c0f-44a2-a6ea-d09acef3916a` | `DenyAllInbound:Inbound:Deny:100` |
| `AI-FINAL-VM-OUTBOUND-20261224-01` | `outbound` | `00781f69-be7c-4dba-b50c-927a2764f19c` | `DenyAllOutbound:Outbound:Deny:100` |

Independent ARM reads verified the NIC association and exact rule after each operation. A separate
approved rollback then restored `nsg-azmcp-vm-baseline-c521a8f3` and deleted each operation-specific
NSG. The final read-only audit reported NIC provisioning `Succeeded`, baseline association matched,
and zero `azmcp-vmiso-*` NSGs remained. Operation history correctly remains `Isolated`; it is an
audit outcome and does not represent the later manual rollback state.

The acceptance run also confirmed three implementation requirements:

- JSON request bodies must use the source-generated/reflection-free path used by the deployed app;
- a newly created NSG must reach provisioning state `Succeeded` before the NIC can reference it;
- the VM custom role must include subnet join because the full NIC PUT revalidates the existing
  subnet association.
