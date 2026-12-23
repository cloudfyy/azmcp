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

The custom role contains only:

- `Microsoft.Web/sites/read`
- `Microsoft.Web/sites/write`
- `Microsoft.Compute/virtualMachines/read`
- `Microsoft.Network/networkInterfaces/read`
- `Microsoft.Network/networkInterfaces/write`
- `Microsoft.Network/networkSecurityGroups/read`
- `Microsoft.Network/networkSecurityGroups/write`
- `Microsoft.Network/networkSecurityGroups/join/action`

Manual VM rollback also requires an operator with `Microsoft.Network/networkSecurityGroups/delete`;
that action is intentionally not granted to the isolation worker.

## Initialize variables

```powershell
az cloud set --name AzureChinaCloud

$ManagementGroupId = '<approved-management-group-id>'
$IsolationWorkerPrincipalId = '<dedicated-worker-entra-object-id>'
$DeploymentLocation = 'chinanorth3'
$RoleDeploymentName = 'azmcp-app-service-isolation-role-definition'
$AssignmentDeploymentName = 'azmcp-app-service-isolation-role-assignment'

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

$RoleDefinitionId = az deployment mg show `
  --management-group-id $ManagementGroupId `
  --name $RoleDeploymentName `
  --query 'properties.outputs.roleDefinitionId.value' `
  --output tsv
```

## Assign the role

The assignment parameter file contains empty defaults. Supply all three values explicitly during
deployment:

```powershell
$AssignmentParameters = @(
  "managementGroupId=$ManagementGroupId"
  "roleDefinitionId=$RoleDefinitionId"
  "principalId=$IsolationWorkerPrincipalId"
)
```

Review the assignment:

```powershell
az deployment mg what-if `
  --management-group-id $ManagementGroupId `
  --location $DeploymentLocation `
  --name $AssignmentDeploymentName `
  --template-file .\infra\authorization\assignments\mg.bicep `
  --parameters .\infra\authorization\assignments\mg.bicepparam $AssignmentParameters
```

The template rejects Tenant Root and a management-group ID mismatch. Create the assignment only
after reviewing the result:

```powershell
az deployment mg create `
  --management-group-id $ManagementGroupId `
  --location $DeploymentLocation `
  --name $AssignmentDeploymentName `
  --template-file .\infra\authorization\assignments\mg.bicep `
  --parameters .\infra\authorization\assignments\mg.bicepparam $AssignmentParameters
```

## Verify

```powershell
$Scope = "/providers/Microsoft.Management/managementGroups/$ManagementGroupId"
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
```

The role grant covers App Services, VMs, NICs, and NSGs below the management group. Keep the control
plane in the protected-resource configuration and review inherited assignments before rollout.

