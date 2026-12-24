# Production authorization deployment

Use this runbook to deploy the production isolation role definition at the approved management
group and assign it to the dedicated isolation worker identity.

Run all commands from the repository root.

## Prerequisites

- Do not use Tenant Root as the target management group.
- The deployment identity can create role definitions and role assignments at the approved
  management group.
- `$IsolationWorkerPrincipalId` is the Microsoft Entra **object ID** of the dedicated worker
  managed identity or service principal, not its client ID.
- The management group contains the approved subscriptions to which isolation access should apply.

The role definitions are separate:

App Service role:
- `Microsoft.Web/sites/read`
- `Microsoft.Web/sites/write`

VM role:
- `Microsoft.Compute/virtualMachines/read`
- `Microsoft.Network/networkInterfaces/read`
- `Microsoft.Network/networkInterfaces/write`
- `Microsoft.Network/networkSecurityGroups/read`
- `Microsoft.Network/networkSecurityGroups/write`
- `Microsoft.Network/networkSecurityGroups/join/action`
- `Microsoft.Network/virtualNetworks/subnets/join/action`

Manual VM rollback also requires an operator with `Microsoft.Network/networkSecurityGroups/delete`;
that action is intentionally not granted to the isolation worker. Deploy and assign only the
resource-specific role needed for the approved target; do not combine these permissions in one role.

## Initialize variables

```powershell
az cloud set --name AzureChinaCloud

$ManagementGroupId = '<approved-management-group-id>'
$IsolationWorkerPrincipalId = '<dedicated-worker-entra-object-id>'
$DeploymentLocation = 'chinanorth3'
$RoleDeploymentName = 'azmcp-isolation-role-definitions'

az account management-group show `
  --name $ManagementGroupId `
  --output json
```

## Create or update the role definition

Review the management-group scoped template:

```powershell
az bicep build `
  --file .\infra\authorization\roles\mg.bicep `
  --stdout `
  --only-show-errors

az deployment mg what-if `
  --management-group-id $ManagementGroupId `
  --location $DeploymentLocation `
  --name $RoleDeploymentName `
  --template-file .\infra\authorization\roles\mg.bicep `
  --parameters .\infra\authorization\roles\mg.bicepparam
```

Deploy only after confirming the what-if targets the approved management group:

```powershell
az deployment mg create `
  --management-group-id $ManagementGroupId `
  --location $DeploymentLocation `
  --name $RoleDeploymentName `
  --template-file .\infra\authorization\roles\mg.bicep `
  --parameters .\infra\authorization\roles\mg.bicepparam

$RoleOutputs = az deployment mg show `
  --management-group-id $ManagementGroupId `
  --name $RoleDeploymentName `
  --query 'properties.outputs' `
  --output json | ConvertFrom-Json

$AppServiceRoleDefinitionId = $RoleOutputs.appServiceRoleDefinitionId.value
$VmRoleDefinitionId = $RoleOutputs.vmRoleDefinitionId.value
```

## Assign roles separately

The assignment template accepts exactly one role ID, so App Service and VM permissions are
assigned independently. Run `what-if` for both assignments, then create only those approved for
the identity:

```powershell
$RoleAssignments = @(
  @{ Name = 'app-service'; RoleDefinitionId = $AppServiceRoleDefinitionId }
  @{ Name = 'vm'; RoleDefinitionId = $VmRoleDefinitionId }
)
# Remove the VM entry for App Service-only workers, or the App Service entry for VM-only workers.

foreach ($Role in $RoleAssignments) {
  $AssignmentParameters = @(
    "managementGroupId=$ManagementGroupId"
    "roleDefinitionId=$($Role.RoleDefinitionId)"
    "principalId=$IsolationWorkerPrincipalId"
  )
  az deployment mg what-if `
    --management-group-id $ManagementGroupId `
    --location $DeploymentLocation `
    --name "azmcp-isolation-$($Role.Name)-assignment" `
    --template-file .\infra\authorization\assignments\mg.bicep `
    --parameters .\infra\authorization\assignments\mg.bicepparam $AssignmentParameters
}

# After approving each what-if, create only the assignments required by this identity.
foreach ($Role in $RoleAssignments) {
  $AssignmentParameters = @(
    "managementGroupId=$ManagementGroupId"
    "roleDefinitionId=$($Role.RoleDefinitionId)"
    "principalId=$IsolationWorkerPrincipalId"
  )
  az deployment mg create `
    --management-group-id $ManagementGroupId `
    --location $DeploymentLocation `
    --name "azmcp-isolation-$($Role.Name)-assignment" `
    --template-file .\infra\authorization\assignments\mg.bicep `
    --parameters .\infra\authorization\assignments\mg.bicepparam $AssignmentParameters
}
```

## Verify

```powershell
$Scope = "/providers/Microsoft.Management/managementGroups/$ManagementGroupId"
foreach ($RoleDefinitionId in @($AppServiceRoleDefinitionId, $VmRoleDefinitionId)) {
  $RoleDefinitionGuid = ($RoleDefinitionId -split '/')[-1]
  az role definition list `
    --scope $Scope `
    --name $RoleDefinitionGuid `
    --query "[].{roleName:roleName,id:id,assignableScopes:assignableScopes,permissions:permissions}" `
    --output json

  az role assignment list `
    --scope $Scope `
    --assignee-object-id $IsolationWorkerPrincipalId `
    --fill-principal-name false `
    --query "[?ends_with(roleDefinitionId, '$RoleDefinitionGuid')].{role:roleDefinitionName,scope:scope,principalId:principalId}" `
    --output json
}
```

Each role grants only its resource-specific permissions below the management group. Keep the control
plane in the protected-resource configuration and review inherited assignments before rollout.

