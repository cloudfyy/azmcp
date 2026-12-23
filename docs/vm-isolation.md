# Virtual Machine isolation with NIC NSGs

The VM path isolates every network interface by creating a dedicated NSG per NIC and associating
it with the NIC. Each NSG has priority-100 deny-all rules for both ingress and egress. The worker
creates these resources only after explicit preview approval, uses the NIC ETag for each
association update, and verifies all associations and rules through ARM.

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
creates an NSG with the same inbound and outbound deny rules used by the worker. Use a unique NSG
name per NIC and the NIC's Azure region:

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
`Microsoft.Network/networkInterfaces/read/write`, and
`Microsoft.Network/networkSecurityGroups/read/write` plus `join/action`. Updating the role
definition does not change or remove its assignment. The manual rollback operator separately needs
permission to delete the isolation NSGs; the worker role deliberately excludes NSG delete.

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
